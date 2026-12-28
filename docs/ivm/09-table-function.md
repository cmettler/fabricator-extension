# 09 — `ivm_delta`: a table function that keeps a dbsp-net view over DuckDB sources

> Designed with the user 2026-12-15 (after [08](08-dbspnet-spike.md)); step 1 of §7 built the same day on
> branch `ivm` (rebased onto v0.2.20 `504ceb3`). Code: [`dotnet/Fabricator.Ivm`](../../dotnet/Fabricator.Ivm),
> gate [`test/verify_ivm_delta.test`](../../test/verify_ivm_delta.test). Labels: **MEASURED** = run here (docker
> rig, one Windows box); **READ** = read in code or docs; **INFERRED** = reasoned, not run.

The input is a SELECT in dbsp-net's own SQL, so the DuckDB → dbsp-net translator (step 4 of
[00-overview.md](00-overview.md) §7) is not needed for this.

## 1. The flow

```sql
-- the caller (a script, a dbt materialization) reads its committed run first:
-- a table function argument cannot be a subquery (MEASURED, "Table function cannot contain subqueries")
SET VARIABLE run = (SELECT run FROM mv_state);
CREATE TEMP TABLE d AS SELECT * FROM ivm_delta(
  'SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
     FROM orders o JOIN customers cu ON o.cust = cu.cust GROUP BY cu.segment, o.region',
  sources := {'orders': 'lake.main.orders', 'customers': 'lake.main.customers'},
  key := 'segment,region', state := 'D:/ivm/sales', committed_run := getvariable('run'));
BEGIN;
DELETE FROM mv WHERE EXISTS (SELECT 1 FROM d WHERE _ivm_op = 'R');        -- 'R': replace the target
MERGE INTO mv t USING (SELECT * FROM d WHERE _ivm_op IN ('U', 'D')) s
  ON t.segment IS NOT DISTINCT FROM s.segment AND t.region IS NOT DISTINCT FROM s.region
  WHEN MATCHED AND s._ivm_op = 'D' THEN DELETE
  WHEN MATCHED THEN UPDATE SET n = s.n, total = s.total
  WHEN NOT MATCHED AND s._ivm_op = 'U' THEN INSERT VALUES (s.segment, s.region, s.n, s.total);
UPDATE mv_state SET run = (SELECT _ivm_run FROM d WHERE _ivm_op IN ('C', 'R'));
COMMIT;
-- 'N' (no source moved): no rows and no new run; write nothing (§11.9)
```

**Bind** (reads nothing that changes, writes nothing: `EXPLAIN` and `PREPARE` bind too):

1. resolve every `sources` entry against the DuckDB catalogs, find its kind, refuse what cannot deliver changes;
2. generate `CREATE TABLE <alias> (...)` for dbsp-net from the columns DuckDB reports (Arrow → `SqlType` via
   `ArrowSchemaBridge.FromArrowType`; unsupported types are refused with the column named);
3. compile `CREATE VIEW ivm_view AS <sql>`; the output schema is the view's columns plus `_ivm_op`, `_ivm_run`,
   `_ivm_cursor`.

**Execute**, once per call, all of it EAGERLY in `Execute` (a batch pull carries no ambient client context, so
no host query could run there):

4. restore the snapshot of `committed_run`, or start from nothing (reset) when there is none, it is missing, or
   it was made by a different definition (SQL, key, source columns: a fingerprint in the snapshot metadata);
5. **pin** every source's cursor now (Delta: `max(version)` of `delta.snapshots`);
6. push each source's change between its old and its pinned cursor (reset: the whole table `AT (VERSION => v)`);
7. **Step once**;
8. consolidate the view's change per key (below);
9. write the new run's snapshot under a new run id, BEFORE any row is handed over;
10. delete the snapshots of runs older than `committed_run`;
11. return the rows and one marker row.

**When Step runs:** once per execution, after the changes of ALL sources up to their pinned cursors are pushed,
never at bind. What is pushed before one step is one simultaneous change to the view, so one step is one
transaction of the view. Large changes could be pushed in chunks with a step each; the view's changes then
telescope and summing them per row before the per-key rule gives the same result (INFERRED, not built).

**Output rows:** `_ivm_op` `U` = the key's whole new row, `D` = the key is gone (the row carries its last values).
The marker row (view columns NULL): `C` = apply, `R` = replace the target with the rows, `N` = no source moved
since the committed run, so there are no rows, no new run, and nothing to write (§11.9). Its `_ivm_run` is the run
to store with the target (for `N` the committed run itself); `_ivm_cursor` is JSON: the run, its base, why it reset, and every source's pinned
cursor. Full rows, never increments, so applying a result twice changes nothing.

## 2. The commit protocol: the caller owns it

The function cannot see whether the caller's MERGE commits. So it never decides which state is current:

- every run writes its own snapshot under its run id (`state/run-<id>`, ids = start milliseconds above 20 random
  bits, always above the committed one);
- the caller stores the run id **with the target's data, in one transaction**, and passes it back next time
  (`committed_run`). That is the user's proposal from 2026-12-15 and it is the base form: the function needs to
  know nothing about the target. A `target :=` overload that reads the marker itself is sugar (step 2);
- a run whose merge rolls back leaves a snapshot nobody names; the next run starts from the committed run again
  (MEASURED, suite §4);
- with a compare-and-set on the stored id (`expected := previous`), of two concurrent runs only one commits;
- a snapshot older than the committed run is deleted: such a run can never commit any more, since its caller's
  compare-and-set expects an older run. A newer one is kept (it may still commit).

The contract for a caller: pass the id that is committed TOGETHER with the data. An older committed id is harmless
(the rows are applied again, MEASURED, suite §5); an id that was never committed would put the state ahead of the
target and lose changes.

### Where the marker lives, per target

| target | marker | atomic with the merge | |
|---|---|---|---|
| DuckDB / DuckLake | a state-table row in the **same catalog** | yes, one transaction | DuckDB lets one transaction write one attached catalog, so not elsewhere |
| Delta (our provider) | `lake.delta.set_transaction_version('s.t', 'ivm:<view>', run, expected := prev)` | yes: the `txn` action lands in the merge's commit (READ, [docs/delta-transactions.md](../delta-transactions.md) §4) | no extra table; MERGE with UPDATE + DELETE needs deletion vectors |
| SQL Server | a state-table row in the same database | yes, one SQL transaction | default |
| SQL Server | an **extended property on the target table** | yes (MEASURED below) | no extra table, but see the lock |

**Extended property, MEASURED 2026-12-15** (SQL Server 2025, `TestDB`, scripts in the session scratchpad
`xp_probe*.sh`):

- `sp_updateextendedproperty` in a transaction **rolls back** with it (value and rows back to the old state) and
  commits with it;
- compare-and-set: `sp_getapplock` (transaction owner) + read + compare + update. Two sessions with the same
  expected value: the first committed, the second waited for the lock and was refused (`current=60`);
- ⚠ **it takes a schema-modification lock (Sch-M) on the target table until commit**. While it was held, a
  `SELECT count(*) ... WITH (NOLOCK)` on the target WAITED (4.2 s, until the commit), where a row update blocks
  only READ COMMITTED readers of the touched rows (the NOLOCK count returned at once). So every reader of the
  target, dirty readers included, waits for the refresh transaction. Acceptable when that transaction is a short
  MERGE from a staged table; not when it is long;
- a `DROP TABLE` drops the property (a full refresh resets the marker by itself);
- Fabric Warehouse: not measured whether extended properties exist there. Capability-gate on the profile (never a
  try/catch probe: a failed statement aborts a Fabric transaction).

A run id **in every target row** (`_ivm_run`) is lineage ("which refresh last wrote this row"), not a cursor: a
run that changes nothing, or only deletes, leaves no row carrying its id.

## 3. Keys: what dbsp-net's own Delta sink uses, and why we need a key

READ in `dbsp-net/src/DbspNet.Connectors.EngineeredWood/DeltaOutputConnector.cs` (upstream `a153274`). Three modes:

- **Truncate**: overwrite the whole table with the view every tick;
- **Changelog**: append each tick's change as rows with `__op` (i/d) and `__ts` (the batch id), one commit per
  batch with a Delta `txn(appId, batch id)`. A change feed, not the view;
- **Incremental**: keep the table equal to the view. Its key is **the whole row** (equal rows are one key) with a
  copy count; a retraction is deleted **by physical position**, a deletion vector at (file, row) taken from an
  in-memory index of the files this sink wrote itself. Neither rowid nor Delta row tracking nor a business key.
  ⚠ The index lives in memory: the first write in every process **truncates the table and rewrites the whole
  view** ("the positions of rows written by an earlier process are unknown"). INFERRED from the design: nobody
  else may write or OPTIMIZE that table while the index is live.

None of the three fits here: each refresh in an Airflow worker is a new process (Incremental = a full rewrite
every time), it writes only through engineered-wood (no SQL Server, not our catalog's MERGE), and dbt cannot
drive it.

**Why no identity type:** in a Z-set a row IS its identity. Two equal rows are one element with weight 2 and
cannot be told apart, so no engine can hand out stable distinct ids for them. Row tracking would need the
target's row ids inside the view's state, i.e. the circular mapping dbsp-net's sink keeps in memory. What works:

- a **keyed view** (GROUP BY keys, or a join of primary keys): upsert by the key. Step 1 requires `key :=` and
  refuses a view with two rows for one key (MEASURED, suite §8);
- a **bag view** (no key): the identity is derivable without state, `(row value, copy number 1..w)`, or the
  target keeps each distinct row once with a count column. Matching on all columns is wide and float equality is
  a hazard. Not built.

## 4. Sources

| source | cursor | changes | initial load / verification | status |
|---|---|---|---|---|
| Delta, our provider | version | with change data feed `<cat>.delta.changes(..., starting_version, ending_version)` (insert / postimage +1, delete / preimage −1); without it `<cat>.delta.diff(...)`, the rows that differ between the two versions (insert +1, delete −1; §11.13) | `AT (VERSION => v)` | **built (step 1; without change data feed §11.13)** |
| SQL Server temporal | sealed time | the three-branch query of [08](08-dbspnet-spike.md) | `AT (TIMESTAMP => t)` | **built (step 3, §9)** |
| SQL Server CDC | LSN (10 bytes) | **`db.cdc.changes(...)`** (our reader), `images := 'both'`, `ending_position` pinned to `db.cdc.max_position()` first | `include := 'snapshot+changes'`, `exactly_once := true` | **built (step 3, §9)** |
| DuckLake | snapshot id | `ducklake_table_changes` | `AT (VERSION => s)` | later |
| native DuckDB table | — | none | — | refused |

For CDC the spike called `cdc.fn_cdc_get_all_changes_*` directly because it ran outside DuckDB; `ivm_delta` reads
every source through DuckDB SQL, so it uses `db.cdc.changes`, which brings the retention pre-check, the two
capture instances read as one stream and the schema-change check. Two things to respect there:

- `images := 'both'`: with the default `'after'` an UPDATE has no before-image and the view could not retract the
  old row;
- ⚠ the snapshot handoff is **at-least-once while the capture job runs** (README, `cdc.changes`). Harmless for an
  idempotent sink, **wrong for a Z-set**: a row delivered twice counts twice in the view. The adapter must refuse a
  handoff that was not exactly-once (or fall back to a temporal source); a Z-set mode of `cdc.changes` with an
  exact handoff is step 5 of [00-overview.md](00-overview.md) §7.

**One base table in several views** (the user's question, 2026-12-16): no conflict. A CDC snapshot is not consumed
(nothing on the server records that one was taken, README `cdc.changes`), and neither is the change table: SQL Server
CDC has no reader registration (no replication slot, no consumer group); only the cleanup job removes changes, by age.
Every `ivm_delta` takes its own snapshot with its own handoff and keeps its own cursor in its own state. The costs: one
read of the change table per view and run, and the slowest view must refresh within the retention (3 days by
default), or its cursor falls below the floor and the run is refused (a reset then re-snapshots). A temporal source is
read the same way: every view keeps its own sealed instant.

There is no instant common to SQL Server and OneLake. The view's state is "the view over A at version 12 and B at
time t", which is the cursor vector in `_ivm_cursor`; time travel to that vector recomputes the view for a check
(the suite does exactly that after every run).

## 5. dbt

dbt resolves the dependencies when an ivm model's sources are `ref()`s:

- a custom materialization `ivm` (or an incremental strategy): read the committed run with `run_query`, render
  it as a literal (an argument cannot be a subquery), `CREATE TEMP TABLE` from `ivm_delta`, then MERGE + marker in
  one transaction; `--full-refresh` passes `committed_run := NULL`;
- `sources := {'orders': '{{ ref("orders") }}'}` registers the dependency; `ref()` renders quoted parts, which
  `ivm_delta` splits (`"lake"."main"."orders"`);
- materialize first, then merge: DuckDB can bind a table function again when it copies a plan, and this one has a
  side effect (it writes a snapshot), so it must not sit inside `MERGE ... USING` directly;
- chaining: the target of one model is the source of the next, so it must deliver changes itself: a Delta target
  with change data feed (our MERGE writes the feed) or a temporal SQL Server table. A native DuckDB target can only
  be the last model.

## 6. Step 1 as built (2026-12-15)

- `dotnet/Fabricator.Ivm` (net10.0 + net11.0): `IvmProvider` (global functions only), `IvmDeltaFunction`,
  `IvmSource` (Delta), `HostSql` (host queries in a neutral session, so a caller's Arrow settings cannot change the
  types the view is compiled against). `publish-managed.ps1 -IncludeIvm` publishes it last (refused for net8.0).
- Signature: `ivm_delta(sql, sources := STRUCT|MAP, key := 'a,b', state := '<local dir>', committed_run :=
  BIGINT)`. State on an object store is refused (step 4).
- **Clast.DatabaseDecimal**: dbsp-net needs 0.4.0, engineered-wood is built against 0.3.0. The payload carries
  0.4.0.0 while the root `deps.json` still names 0.3.0; MEASURED: dbsp-net and engineered-wood both run on it in
  one bridge process (the suite reads Delta tables through EW and computes DECIMAL sums in dbsp-net), and the
  hermetic tier on this payload is green (§6.1).
- Gate `test/verify_ivm_delta.test` (gated `FABRICATOR_IVM`, **130 assertions**, ~4 s): reset, an incremental
  run over an insert / update / delete / a customer moving segment, a run without change, a rolled-back merge, a
  result applied twice, a missing snapshot, a changed definition, refusals (key not unique, unknown key column,
  no change data feed, a non-Delta source, an object-store state, no key). After every applied run the target
  equals the view recomputed by DuckDB at the reported versions, both ways (`EXCEPT ALL`). Mutants caught: a
  preimage weighing +1; dropping the D rows.

### 6.1 Hermetic tier on the ivm payload

MEASURED 2026-12-15: `run-suites.sh hermetic` with `build/release-v2` (v0.2.20 C++) and the payload published
from this branch with `-IncludeIvm` (`build/scratch/ivm`, DatabaseDecimal 0.4.0.0 on disk): **107/107, 14000
assertions**, identical to the v0.2.20 floor. So engineered-wood runs unchanged on 0.4.0 in every hermetic Delta
path. The service tier was not run (no service path uses DatabaseDecimal outside engineered-wood; the S3 and
PolyBase Delta suites would be the ones to run before shipping). The default payload is untouched: without
`-IncludeIvm` it still carries 0.3.0.

### 6.2 Found on the way

- **dbsp-net keeps a restored snapshot's files open** (MEASURED on Windows). Restore is lazy: cold blocks are
  faulted in from the snapshot files later, and the process-wide `BlockCache` (a static ring of `LazyTraceBlock`)
  keeps blocks of dead circuits; `LocalRandomAccessFile` opens with `FileShare.Read` (no `Delete`). So the base
  snapshot of the previous run cannot be deleted in the same process, not even after a collection with finalizers:
  the delete stops part-way (`current.txt` gone, the `.arrows` files left). Harmless for correctness (nothing reads
  a snapshot older than the committed run, and a directory without `current.txt` is not restorable), but the
  leftovers stay for the life of the process. On Linux an open file can be unlinked (INFERRED, not run). For the
  dbsp-net author, beside the data-dependent first step after restore ([08](08-dbspnet-spike.md)): release a dead
  circuit's files, or open them with `FileShare.Delete`.
- An `AT (VERSION => ...)` clause cannot take a macro parameter ("AT clause cannot contain column names"), and a
  macro body is bound when it is created, with the variables' current values.
- Side finding, fabricator: `AT (VERSION => NULL)` on a Delta table fails with "The input string 'NULL' was not in
  a correct format." rather than a message that names the clause. Not fixed.

## 7. Next (the order agreed 2026-12-15)

| # | step | status |
|---|---|---|
| 1 | in-process run: `Fabricator.Ivm` loads dbsp-net in the bridge (DatabaseDecimal check), `ivm_delta` over Delta with change data feed into a native DuckDB target, checked against time travel | **built** (§6) |
| 2 | commit protocol: `target :=` overload reading and writing the marker (DuckDB state row; Delta `set_transaction_version`; SQL Server state row or extended property), compare-and-set; tests with rollback, crash and two concurrent runs | **built** (§8): Delta, DuckDB and SQL Server targets; the SQL Server one needed a fabricator fix first (§8.2, §8.3) |
| 3 | more sources: SQL Server temporal and CDC (`db.cdc.changes`), then a mixed view (Delta ⋈ SQL Server) | **built** (§9) |
| 4 | state on S3 / OneLake through an adapter from dbsp-net's `ITableFileSystem` to the host file system | **built** (§10), as a local cache that is fetched from and published to the remote root, not as an adapter dbsp-net reads through (§10.1 says why) |
| 5 | dbt materialization with a chain of two models | **built** (§11): the `ivm` materialization in [`dbt/fabricator_ivm`](../../dbt/fabricator_ivm), a chain Delta → DuckDB, plus a source identity check in `ivm_delta` |

## 8. Step 2 as built (2026-12-15): the marker read by the function

`target := 'cat.schema.table'` (instead of `committed_run`) makes the function read the committed run itself, at
EXECUTION (committed state; never at bind). `IvmMarker` picks the kind:

- a Delta target of the fabricator provider: Delta's application transaction under app id `fabricator.ivm`
  (`get_transaction_version` answers `version` NULL when nothing is recorded);
- any other target: the row `target = 'cat.schema.table'` of a marker table in the target's catalog, by default
  `<cat>.<schema>.ivm_state`, or `marker := 'cat.schema.table'` (refused outside the target's catalog: one DuckDB
  transaction writes one attached catalog). A missing marker table is refused at execution with the CREATE to run.

The result gains `_ivm_base` (the run it was computed from = the compare-and-set's expected value), and
`_ivm_cursor.marker` says how to write it (`kind`, `target`, `table`, `app_id`). The caller's commit, MEASURED in
`test/verify_ivm_delta_commit.test` (gated FABRICATOR_IVM, **173 assertions**, two mutants caught: a marker ignored,
a marker row looked up under the wrong key):

```sql
-- Delta target: compared at COMMIT; expected := NULL means "nothing recorded yet"
SELECT * FROM lake.delta.set_transaction_version('main.mv', 'fabricator.ivm', getvariable('new'), expected := getvariable('base'));
-- marker table: insert on the first run, otherwise move it from base, then check
INSERT INTO ivm_state SELECT 'memory.main.mvn', getvariable('new') WHERE getvariable('base') IS NULL;
UPDATE ivm_state SET run = getvariable('new') WHERE target = 'memory.main.mvn' AND run = getvariable('base');
SELECT CASE WHEN (SELECT run FROM ivm_state WHERE target = 'memory.main.mvn') IS DISTINCT FROM getvariable('new')
            THEN error('ivm: the committed run moved') END;
```

MEASURED for both kinds: a rolled-back merge leaves the marker and the next run carries its changes too; of two
runs computed from the same committed run only the first commits (Delta: "transaction version conflict" at
COMMIT; table: the check fails and the caller rolls back), and the next run brings what only the loser had seen.
DuckDB refuses a second concurrent update of the same marker row at once ("Conflict"), and a second first run
violates the primary key. ⚠ A Delta run without change commits a Delta version that carries only the `txn` action
(one empty version per refresh on the target).

Neither the run id nor the base can be a subquery argument (`set_transaction_version` refuses one like
`ivm_delta` does): read them into variables first.

### 8.1 Not built

The extended property as a SQL Server marker (§2: transactional, but Sch-M on the target until commit); a helper
that writes the marker for the caller (DuckDB has no dynamic DML, so a dbt macro will do it, step 5).

### 8.2 Found: UPDATE / DELETE / MERGE on a SQL Server table with a COMPOUND primary key change nothing

MEASURED 2026-12-15 on the released v0.2.20 payload (`build/release-v2`), docker SQL Server 2025. A table with
`PRIMARY KEY (segment, region)`: `UPDATE db.dbo.t SET ... FROM s WHERE t.segment = s.segment AND t.region =
s.region` with a two-row DuckDB temp table `s` changes NOTHING and reports no error; `DELETE ... USING` and
`MERGE INTO` (single or several actions) behave the same; a MERGE INTO still inserts its NOT MATCHED rows.
`EXPLAIN ANALYZE`: the target scan returns the matching row (`rows=1`, with the dynamic join filter pushed into it),
the hash join above it emits 0 rows, so the DML operator receives nothing (`rowid DML complete rows=0`).
`SET disabled_optimizers = 'join_filter_pushdown'` makes the same UPDATE correct, and a single-column primary key
is not affected.

**Cause (found the same day; it is a READ defect too).** On the DuckDB 2.0 line a vector carries its own row count.
The scan builds a compound rowid as a STRUCT whose children reference the key columns, and never set the STRUCT's
own count, which stayed 0. On the join-filter path the hash join evidently takes the count of its probe payload from
the first payload column (inferred from which select lists fail; the DuckDB line was not located), and with the rowid
first that is 0: no rows. So `SELECT t.rowid, t.n FROM db.dbo.t JOIN s ...`
returned nothing as well, while `SELECT t.rowid, t.segment ...` (a key column first in scan order) or a query without
the rowid were right. A DML statement has the rowid first unless it also reads a key column of the target. The 1.5 line (0.0.16, DuckDB 1.5.6) answers right.
The first version of this section said a SELECT of `t.rowid` through the join was correct: that probe had selected
the key columns beside it. Fix (one line in `BuildRowId`, sizing the struct as DuckDB's own `struct_pack` does) and
the gate `test/verify_compound_rowid_join_mssql.test` (service, 132; fails on 0.2.20 at the read and, on its own,
at the UPDATE) are on `v2.0-cyanoptera` as `fa2c5f0` (local, not released). It is wider than this case: without any
join filter, an UPDATE ... FROM that matches EVERY row of a compound-key table changed nothing on 0.2.20 either
(measured), because then too every probe row of the chunk matches. Record:
`docs/duckdb-2.0-port.md` §Found after the port.

### 8.3 The SQL Server target (on the fix)

`test/verify_ivm_delta_mssql.test` (gated FABRICATOR_IVM + MSSQL_TESTDB_DSN, **101 assertions**): Delta sources, the
view merged into a SQL Server table `db.dbo.ivm_mv` (primary key `(segment, region)`) and the run moved in the marker
table `db.dbo.ivm_state` next to it, both in ONE DuckDB transaction (one pinned SQL Server connection). First run,
incremental run (the base read from the server), a rolled-back merge (nothing on the server, marker unchanged), and
two runs from the same committed run: the first commits; the second's marker UPDATE finds no row with its base, the
check fails, its merge is rolled back on the server, and the target equals the truth (time travel on the sources).
MEASURED on the fix, with the committed `Fabricator.Ivm` freshly built; on the 0.2.20 binary with the same payload it
fails at line 189 (the first incremental merge changed nothing). Not measured: two such transactions OPEN at once on
SQL Server (the second's marker UPDATE should wait for the first's row lock and then find no row; the suite runs them
one after the other).

## 9. Step 3 as built (2026-12-16): SQL Server sources, temporal and CDC

A `sources` entry on a SQL Server catalog resolves to a **temporal** source when the table is system-versioned and to
a **CDC** source when it is captured (temporal wins when both: its initial load is exact without stopping anything).
A table that is neither is refused with both ways to make it a source. Code: `IvmSqlServerSources.cs`
(`TemporalSource`, `CdcSource`, `IvmPins`), `IvmSource.cs` (now the base class, `DeltaSource`). Cursors are strings in
the snapshot (a Delta version, a sealed instant, a CDC position; a snapshot written by step 1/2 with numbers still
restores). `_ivm_cursor.sources.<alias>` gains `kind` and the cursor under `version` / `time` / `position`, plus
`note` when a temporal cursor was held back.

**Temporal.** Cursor = a sealed UTC instant, `min(now, begin of the oldest open user transaction) − 1 s`, one per
catalog and run (`IvmPins`), from `sys.dm_tran_active_transactions` (needs `VIEW SERVER PERFORMANCE STATE`; the begin
time is server-local and shifted by the server's offset). Reset: `FOR SYSTEM_TIME AS OF` the bound; change: the
three-branch query of [08](08-dbspnet-spike.md) §2.2 over the table and its history, one statement. The period columns
are left out of the view's columns (the end column of a version reads differently before and after it ends, so a
row pushed +1 and later −1 would not cancel). Every read goes through `fabricator_query` with the T-SQL inside
`EXEC sp_executesql N'SET TRANSACTION ISOLATION LEVEL SNAPSHOT; ...'`, and the rows are cast to the types the catalog
reports (the circuit's tables are declared from those). Needs `ALLOW_SNAPSHOT_ISOLATION` (refused with the
`ALTER DATABASE` otherwise).

**CDC.** Reset: `cdc.changes(include := 'snapshot+changes', images := 'both', exactly_once := true)`; the cursor is
the largest `_position` read (the handoff, or the last change after it); no row at all leaves the cursor NULL and the
table is snapshotted again next run (exact: it contributed nothing). Change: from the cursor (exclusive) to the
catalog's pinned `max_position()`, `images := 'both'`. Tables with `varchar(max)` / `nvarchar(max)` /
`varbinary(max)` / xml / text columns are refused (the before image omits such a column when the update did not touch
it, so the −1 would not cancel). **New in fabricator:** `cdc.changes(..., exactly_once := true)` refuses the
snapshot when the capture log scan cannot run under the lock (the at-least-once case, until now only a WARNING in the
log), before any row is read; refused at bind without a snapshot. README §`cdc.changes`.

### 9.1 MEASURED

- **The isolation level leaks into the connection pool** (docker SQL Server 2025, `sys.dm_exec_requests` of the
  running request): `fabricator_query(db, 'SET TRANSACTION ISOLATION LEVEL SNAPSHOT; SELECT ...')` ran at level 5,
  and the NEXT, unrelated `fabricator_query` on the pooled connection also at 5, and the one after. Inside
  `sp_executesql` the level was 5 during the call and 2 again afterwards; a trailing `SET ... READ COMMITTED` also
  restores it, but not when the read stops part-way. ⚠ `sys.dm_exec_sessions` showed 2 inside both: it reports the
  level at the start of the batch, so it cannot measure this. Side finding for fabricator, FIXED 2026-12-16 as `506da4c`
  on `v2.0-cyanoptera` (known-limitations 1.39): a user's own `SET TRANSACTION ISOLATION LEVEL` in `fabricator_query`
  / `fabricator_exec` changed later statements of others (also a transaction at `mssql_read_isolation` and a lateral
  TVF at `mssql_isolation_level`); the connection is now reset to READ COMMITTED before the pool gets it back.
- **A temporal row carries its transaction's BEGIN time, and the DMV lists the transaction before its first write:**
  a session ran `BEGIN TRAN`, waited 4 s, inserted, committed; the row's `vf` was the BEGIN instant (11:30:13.010),
  not the insert (11:30:17.013), and a second session saw the transaction in `sys.dm_tran_active_transactions` at
  +2 s with that begin time. So the bound holds such a transaction back. (The rig runs in UTC: the offset shift is not
  exercised.)
- (Until 2026-12-17, superseded by the log-end handoff:) **While the capture job runs, the exact initial load is refused** (22903, the job holds `sp_replcmds`), nothing read;
  with the job stopped, the same call is exact.
- Gate `test/verify_ivm_sqlserver_sources.test` (gated FABRICATOR_IVM + MSSQL_TESTDB_DSN, **171 assertions**, ~37 s):
  a view over two temporal tables (reset; insert / update / delete / a customer moving segment; a transaction held open
  by a second connection: the run reports `held back by a transaction open since ...`, the row arrives in the run
  after the commit; a run without change), each applied run compared with the view recomputed by fabricator
  `AT (TIMESTAMP => cursor)`, both ways; a view over a CDC table (refused while the capture job runs, exact after
  stopping it, then an insert / update / delete / an update of the group column, captured with `capture_now()`,
  compared with the live table); a mixed view, a Delta table joined to a temporal SQL Server table, compared with
  `AT (VERSION)` + `AT (TIMESTAMP)`; refusals (large-value column under CDC, a table that delivers no changes,
  `exactly_once` without a snapshot). It enables CDC on the test database and disables it at the end.
  **Mutants caught:** the bound ignoring open transactions (the held row never arrives: 0 rows instead of 1), CDC with
  `images := 'after'` (the old group is not retracted), the temporal retraction weighing +1, the exactly-once refusal
  switched off.
- `verify_mssql_cdc` 735 → **736** (the bind refusal). Unchanged on the new payload: `verify_ivm_delta` 130 (one
  expected message updated: a native table now "delivers no changes"), `verify_ivm_delta_commit` 173,
  `verify_ivm_delta_mssql` 101. C++: the shared 0.2.21 build; payload `build/scratch/ivm` (`-IncludeIvm`).

### 9.2 Not built / not measured

- ~~The initial load of a CDC source needs the capture job stopped~~ **BUILT 2026-12-17** in fabricator's `cdc.changes`
  (`9c60e38` on `v2.0-cyanoptera`, docs/mssql-cdc.md §30): the snapshot is handed over at the LOG END read under the
  lock. The planned wait for the watermark is not needed and would not end: MEASURED, the watermark never reaches the
  log end (it is the last captured commit) and does not move when idle; a read from the handoff is empty until the
  capture passes it, and the CDC source keeps its cursor meanwhile. `exactly_once` now refuses only where the log end
  is unreadable. Gate: `verify_ivm_sqlserver_sources` §2.1 (the initial load with the job running and a row inserted
  inside the capture lag, counted once).
- A large-value column under CDC could take its unrecorded before-image value from the paired after image (an
  untouched column did not change). Not built: refused.
- ~~A CDC table empty at its reset (the NULL cursor path)~~ **MEASURED + FIXED 2026-12-17**, §11.7 (the log end read
  before the snapshot is its cursor now).
- ~~The temporal bound on a server that does not run in UTC~~ **MEASURED + FIXED 2026-12-17**, §11.8 (each
  transaction's begin is converted with the server's time zone at that time).
- ~~Concurrent writers during a CDC run~~ **MEASURED 2026-12-18**, §11.12: every incremental run is a consistent cut;
  the reset run of a view over several CDC tables is not (the next bullet, now measured).
- A temporal source and the truth check share fabricator's `AT (TIMESTAMP)`, which reads at READ COMMITTED: with
  concurrent writers that read can see a version in both the table and its history (INFERRED from the same race
  `TemporalSource` avoids with snapshot isolation; not measured for `AT`).
- ~~After a reset, the sources of one view can sit at different positions (each CDC table has its own handoff)~~
  **BUILT 2026-12-19**, §11.14: the CDC sources of one catalog are brought to the largest of those positions once the
  capture has passed it. MEASURED under concurrent writers: the reset run exact in 5 of 5 executions (before: off in 4
  of 4, and the run after it in 2 of them).

## 10. Step 4 as built (2026-12-16): state on S3 / OneLake

```sql
SELECT * FROM ivm_delta('<sql>', sources := {...}, key := '...',
  state := 's3://bucket/ivm/sales',          -- or abfss://..., onelake://..., any path DuckDB's file system serves
  state_cache := 'D:/ivm-cache/sales',       -- optional; default <temp>/fabricator-ivm/<16 hex of the state URL>
  committed_run := getvariable('run'));
```

`state` may now be a URL. dbsp-net still reads and writes a **local** directory, the cache; the remote root holds a
copy of every run directory (`run-<id>/`, the same layout as a local state):

- **restore**: the committed run's directory is used from the cache when it holds a complete snapshot there
  (dbsp-net's own `Snapshot.ExistsAsync`: pointer + manifest); otherwise every file under `run-<id>/` on the remote
  root is downloaded (8 at a time, ranged reads of 8 MB) into `run-<id>.fetch-<guid>` and moved into place. A run
  without its pointer (`current.txt`) on the remote root is not fetched: no snapshot, so the run resets, as for a
  local state.
- **write**: dbsp-net writes the new run into the cache, then every file is uploaded (8 at a time), the pointer
  **last**, all before any row is returned. So a run id the caller can store always names a complete remote run.
- **cleanup**: runs older than the committed one are deleted in the cache and on the remote root (each file, then
  the directory where the store has real directories: ADLS Gen2 / OneLake; `DuckDbTableFileSystem.TryRemoveDirectory`,
  new, internal). A cache directory of an abandoned state is never cleaned up (not built).
- **reach**: the remote root goes through the Delta provider's host file system (`DuckDbTableFileSystem`: DuckDB's
  secrets, httpfs, the azure extension, our `onelake://` forwarder). `Fabricator.Ivm` now references
  `Fabricator.Bridge` + `Fabricator.Delta`, which grants it `InternalsVisibleTo` (as it does `Fabricator.Iceberg`).
  No named-secret option: whatever secret DuckDB resolves for the URL is used.
- **consistency**: run ids are unique (time plus random bits), so no two runs write one key and no put-if-absent is
  needed; the store only has to make a written object visible whole. A local copy of run N is the same bytes as the
  remote one (written here then uploaded, or downloaded whole then moved).
- the result's `_ivm_cursor` gains `state`: `{root, cache, fetched: null|"cache"|"remote", fetched_files,
  fetched_bytes, published_files, published_bytes, fetch_ms, publish_ms, delete_ms}` (absent for a local state).

### 10.1 Why a cache and not an `ITableFileSystem` adapter

Planned (§7) was an adapter dbsp-net reads through. Two things argue against it, both **READ**:

- dbsp-net restores a snapshot **lazily**: a block's body is read when the circuit first touches it, and on any store
  that is not its own `LocalTableFileSystem` it **opens the file again for every such fault** and reads one range
  (`BlockedTraceCheckpoint`, the non-local branch). Remote, that is an open plus a ranged GET per block, during
  `Step`, which is exactly where the first step after a restore spends its time (doc [08](08-dbspnet-spike.md): it
  grows with the data).
- those faults run on whatever thread dbsp-net runs the operator on, while the host file system needs the calling
  query's client context, valid only during `Bind`/`Execute` (`AmbientOpener`: "it must not capture the opener for a
  later, lazy read").

Fetching whole files once in `Execute` keeps every remote call on the calling flow and leaves the lazy reads local.
The interfaces would also not have matched: dbsp-net's `ITableFileSystem` is an older copy of engineered-wood's
(`RenameAsync`; engineered-wood has `TryWriteAllBytesAsync` and `PathConstraints` instead).

### 10.2 MEASURED

- **The calling query's context is gone by the time a run publishes, and using it crashed the process.** The run's
  host queries (source reads, the marker) run nested queries on the same thread; their fabricator scans set
  `AmbientOpener` to THEIR client context and leave it there, and it is freed with the nested query's connection.
  The first build used the ambient and failed in `fs_create_dir` ("Attempted to dereference unique_ptr that is
  NULL!"), then ended the process (0xC0000005); a counter showed the ambient differing from the context captured at
  the start of `Execute` at 1-2 of a run's remote calls. Fix: `Execute` captures the opener first and the store sets
  it again before every remote call. (The first crash looked like a concurrency problem; it was not: sequential
  transfers failed the same way, and 8 parallel ones work since the fix.)
- Gate `verify_ivm_delta_remote_state` (113, gated `FABRICATOR_IVM` + `FABRICATOR_S3_ENDPOINT`, ~12 s, the docker
  rig's RustFS): the step-1 view with its state on `s3://fabricator/ivmstate_fixed/remote_state`; after each applied
  run the target equals the view recomputed `AT (VERSION)`, both ways; a run fetched into an empty cache (all the
  files the previous run published), a run served from the cache, an uncommitted run, the next run from the committed
  one in a fresh cache, remote cleanup (old runs, the uncommitted one, and what earlier executions of the file left:
  a fixed root stays bounded, 2 runs after two executions), a remote run without its pointer (reset), one with a
  damaged pointer (refused, as for a local state: dbsp-net seals the pointer with checksums), `state_cache` beside a
  local state refused. **Mutants caught:** uploading only the top-level files (the fetched run is incomplete),
  ignoring the cache (`fetched` = remote instead of cache), no remote cleanup (run counts), the opener not set again
  (the process ends, 0xC0000005).
- Unchanged on the new payload: `verify_ivm_delta` 130 (the "only a local directory" refusal replaced by the
  `state_cache` one), `verify_ivm_delta_commit` 173, `verify_ivm_delta_mssql` 101, `verify_ivm_sqlserver_sources` 171.
- **Cost**, the step-1 view (join + GROUP BY) over Delta with change data feed, one Windows box, 8 parallel
  transfers, results identical to the local state (EXCEPT ALL, 0 rows):

  | two runs of the probe | 200k orders | 2M orders |
  |---|---|---|
  | state (one run) | 640 KB, 7 files | 5.4 MB, 7 files |
  | reset, local state | 1.5-1.6 s | 4.9-6.9 s |
  | reset, OneLake | 2.9-3.5 s (publish 2.8 s) | 6.2-9.1 s (publish 2.2 s) |
  | change, local state | 0.5-1.0 s | 0.6-1.0 s |
  | change, OneLake, from the cache | 1.5-2.5 s (publish 1.1 s) | 1.4-1.9 s (publish 0.9 s) |
  | change, OneLake, empty cache | 2.0-2.5 s (fetch 0.9 s, publish 0.8 s) | 2.2-2.3 s (fetch 0.8 s, publish 0.85 s) |

  (fetch/publish times from the second of the two runs; the first had no timings yet.)

  OneLake through `onelake://` with the service principal, in `Test/LH.Lakehouse/Files/ivm_probe` (deleted after the
  measurement). On the rig's S3 (localhost) the remote state costs nothing measurable (a fetch run 0.49 s against
  0.50 s local). The OneLake cost is per request, not per byte: 8x the bytes in the same time. The first publish to a
  new root took 2.2-2.8 s (directories created), later ones 0.8-1.1 s.

### 10.3 Side finding in fabricator: nested host queries leave their context behind

FIXED 2026-12-16 as `f50943a` on `v2.0-cyanoptera` (known-limitations 1.38; every native step of a host query now puts
the three ambients back; gate: `verify_plugin`'s `plug_host_ambient`). `Fabricator.Ivm` keeps capturing the opener at
`Execute` start, which is no longer needed but harmless. The record as found: a host query (`Host.Query`, the plugin service `IHostQuery`) runs its SQL on a new
connection on the calling thread; when that SQL reads a fabricator catalog or table function, the scan sets
`AmbientOpener` (and the settings session and transaction ambients) to the nested query's context via
`set_active_opener`, which never restores them, and the nested connection is closed afterwards. So in one call:

- `IHostFileSystem` / `IHostHttp` after an `IHostQuery` read through a freed client context (**MEASURED** in
  `Fabricator.Ivm` with `DuckDbTableFileSystem`, which reads the same ambient: §10.2);
- an `IHostQuery` with `inheritSession: true` (the contract's default) after one that ran a fabricator scan passes
  the freed context as `client_context`, and the host copies the time zone and search path from it (**READ**:
  `Host.SessionHandle` → `CaptureSession`; not measured).

`CallScope` already solves the same problem for scalar crossings (save, set, restore). A fix: `Host.Query` /
`HostConnection.Query` restore the three ambients after the native call and after every batch read of the returned
stream (the nested query runs as the stream is read). `Fabricator.Ivm` does not depend on it (it captures the opener
and passes `inheritSession: false`).

### 10.4 Not built / not measured

- `abfss://` through DuckDB's azure extension (only `onelake://` and `s3://` measured), and a named-secret option
  (the SDK file systems of the Delta provider with their atomic commits are not needed here).
- Two runs of one view writing to one remote root at the same time (distinct run ids, so distinct keys: INFERRED
  safe; the caller's compare-and-set decides which commits).
- Pruning cache directories of abandoned states; a size cap on the cache.
- A state too large for the local disk (the cache holds the base run and the new one).

## 11. Step 5 as built (2026-12-16): the dbt materialization

A dbt package, [`dbt/fabricator_ivm`](../../dbt/fabricator_ivm) (dbt-duckdb), with the materialization `ivm` and two
macros. The model body is the view in dbsp-net's SQL; each source is written with a macro that registers the
dependency with dbt and leaves a plain alias for dbsp-net:

```sql
{{ config(materialized='ivm', database='lake', key='segment,region', state='s3://bucket/ivm/seg_region') }}
SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
FROM {{ fabricator_ivm.ivm_source('lake', 'orders') }} o
JOIN {{ fabricator_ivm.ivm_ref('customers') }} cu ON o.cust = cu.cust
GROUP BY cu.segment, o.region
```

`ivm_ref` / `ivm_source` render `/*ivm:<alias>=<relation>*/<alias>`; the materialization collects the marks into
`sources := {...}` and strips them. (Package macros need the package prefix; `alias := '...'` when two sources share an
identifier.) config: `key`, `state` (directory or URL, §10), `state_cache`.

**A run** (statement order checked in dbt's log):

1. `describe select * from ivm_delta(..., committed_run := NULL)`: the view's columns (bind only, no snapshot);
2. the target's columns with `describe <target>` through `run_query`. The target is created (`create or replace
   table`) when it is new, when its columns differ from the view's, and on `--full-refresh` of a non-Delta target;
3. `create or replace temp table ivm_delta__<model> as select * from ivm_delta(...)`, with `target := '<this>'`
   (the function reads the committed run from the marker) or, after a (re)creation or on `--full-refresh`,
   `committed_run := NULL`;
4. then ONE transaction: on `R` `delete from <target>`; the `MERGE` per key; the marker. A Delta target of the
   fabricator provider: `<cat>.delta.set_transaction_version('<schema.table>', 'fabricator.ivm', run, expected :=
   base)`, compared at COMMIT. Any other target: a row in `<cat>.<schema>.ivm_state` (insert on the first run, else
   `update ... where run = base`, then an `error()` if the row does not hold the new run);
5. the temp table is dropped; one log line `ivm <target>: <op> run <id> base <id> changed <n> cursor <json>`.

**`--full-refresh` of a Delta target keeps the table** when its columns did not change and replaces its rows in one
commit (`R`), with `expected :=` the run recorded before. Creating it again would start a new log (below), and a model
that reads its change data feed would then have to start from nothing as well.

**Chaining.** A model whose target is a Delta table with change data feed (a catalog attached with
`change_data_feed true`) can be the source of the next ivm model: the MERGE writes the feed (insert, delete, update
pre/postimage) and the next model reads it like any Delta source. A DuckDB target can only be the last model.

### 11.1 `ivm_delta`: a Delta source dropped and created again

MEASURED: `CREATE OR REPLACE TABLE t (...)` on a Delta table of our provider starts a NEW log at version 0 (it is not a
new version of the old log), and a plain `DROP` + `CREATE` does the same. The version numbers then start over, so a
committed cursor "version 3" can name a version of the old table or of the new one. Before this step a model reading
such a table either refused (`is at version 1, the state of run ... at 3`, measured in the chain) or, once the new log
had passed the old version number, would have read the new table's changes after a version of the old one: wrong rows,
no error.

Now a Delta source's cursor is `version@commit time` (the `timestamp` of `delta.snapshots` for that version). Before a
run restores its state, `IvmSource.Invalidated` checks that the cursor's version still exists with that commit time; if
not, the run starts from nothing (`R`) and `reset` says why: `source 'x' = 'cat.s.t' was created again (its version 2
was committed at ..., the table's version 2 now at ...)` or `... has no version 8 any more (the table was created again,
or its log was cleaned up past it)`. `_ivm_cursor` still reports the version as a number. Cursors of runs made before
hold the version only and are not checked. Cost: one `delta.snapshots` query per Delta source per run.

### 11.2 MEASURED

- Driver [`test/dbt_ivm/run_dbt_ivm.py`](../../test/dbt_ivm/run_dbt_ivm.py) (**100 checks**, ~100 s; with
  `IVM_DBT_S3=1` the second model's state is on the rig's S3, ~130 s, also 100). The chain `seg_region` (orders ⋈
  customers by segment and region, a Delta target with change data feed) → `seg_totals` (by segment, over
  `seg_region`'s changes, a DuckDB target). After every `dbt run`: both targets equal their views recomputed over the
  current sources, both ways; the Delta marker and the marker row hold the runs the materialization logged; each model
  took the expected path. Steps: first run (`R`, `R`); changes in both sources (`C`, `C`); no change (`C` with 0 rows);
  `--full-refresh -s seg_region` (`R`), then `seg_totals` alone **incremental** (`C`) across it; changes with 4
  threads; `seg_totals` with a new column (`--vars`: recreated, `R`); `--full-refresh` of both; changes; a change only
  the first model sees (`C` with rows, `C` with 0); `seg_region`'s table **dropped outside dbt** (`R`, and `seg_totals`
  `R` with the reason "has no version 8 any more"); a run after that (`C`, `C`).
- `verify_ivm_delta` 130 → **153** (§7b: a source dropped, created again and brought to the same version number →
  `R` "was created again"; created again with fewer versions → `R` "has no version 2 any more").
- 2026-12-17, on the fabricator fixes (ivm rebased onto `0b7540c`): `verify_ivm_delta` 153 → **175** (§7c: a source
  replaced in its own log; the same columns → `C` with the replace's delete and insert, other columns → `R` "different
  definition"), `verify_ivm_delta_commit` 173, `verify_ivm_delta_mssql` 101, `verify_ivm_sqlserver_sources` 171,
  `verify_ivm_delta_remote_state` 113, the dbt driver all 100 checks. No code change was needed for the replace: the
  identity check passes for a replace in the same log, and a column change resets through the definition fingerprint.
- **Mutants caught:** the identity check off (`verify_ivm_delta` at the "created again" assertion; the driver at step
  10, where dbt fails with the old "is at version" refusal); a Delta target created again on every `--full-refresh`
  (the driver at step 4b: `seg_totals` starts from nothing, "has no version 3 any more", instead of `C`).
- Unchanged on the final payload: `verify_ivm_delta_commit` 173, `verify_ivm_delta_mssql` 101,
  `verify_ivm_sqlserver_sources` 171, `verify_ivm_delta_remote_state` 113.
- Environment: a scratch venv with `duckdb==2.0.1`, `dbt-duckdb==1.11.1` (dbt-core 1.12.8), the shared 0.2.21
  loadable, payload `build/scratch/ivm`.

### 11.3 Found on the way

- **dbt opens the transaction earlier than it looks.** `adapter.get_columns_in_relation` issues its query with
  `auto_begin`, so every later `statement(..., auto_begin=False)` ran INSIDE that transaction (dbt's log showed `BEGIN`
  before the `create or replace table`). The materialization now reads the target's columns with `run_query` and
  nothing before the merge opens a transaction.
- **Side finding in fabricator's Delta provider (released 0.2.21), FIXED 2026-12-16 as `661afc9` on `v2.0-cyanoptera`
  (ABI v104, known-limitations 1.36): `CREATE OR REPLACE TABLE t (columns)` is now a new version in the same log, like
  the AS SELECT form, ROLLBACK leaves the replaced table, and a transaction reads its own replace. Consequence here: a
  source replaced in its own log keeps its identity; a replace with the same columns is read incrementally, one with
  other columns resets through the definition fingerprint (`verify_ivm_delta` §7c). Found with it: across a replace
  that changes the columns of a column-mapped table the change data feed read older rows as NULL; delta.changes now
  refuses that range (known-limitations 1.37). The record as found:**
  - `BEGIN; CREATE OR REPLACE TABLE t (...); ROLLBACK;` on an EXISTING Delta table leaves NO table: the replace is
    immediate (documented: [delta-transactions.md](../delta-transactions.md) lists CREATE OR REPLACE as "not undone
    by ROLLBACK", so the old rows are gone by design), and the rollback then drops the new table as one "created in
    the transaction" (delta-transaction-hoist slice 5). MEASURED in the DuckDB shell, with and without a read of `t`
    before; the table directory is empty afterwards. The documented behaviour would leave an empty table.
  - A read of `t` in the transaction BEFORE the `CREATE OR REPLACE` pins the old snapshot, and the next DML on `t` in
    the same transaction fails: `Delta log is incomplete: version 1 is missing or unreadable ... Building a snapshot at
    version N requires every version in [0..N]`.
  - Through dbt both together: a materialization whose replace ran inside dbt's implicit transaction failed at the
    DELETE, the ROLLBACK dropped the target, and the next model could not find it.
- dbt: `log-path` / `target-path` in `dbt_project.yml` are deprecated and do NOT render `env_var` (dbt created a
  directory literally named `{{ env_var('IVM_DBT_WORK') }}` in the project); the driver sets `DBT_LOG_PATH` /
  `DBT_TARGET_PATH`. A `schema` config is appended to the target schema (`main_main`).

### 11.4 Not built / not measured

- ~~A SQL Server target through dbt, and a temporal or CDC source in a dbt model~~ **BUILT 2026-12-17**, §11.5.
- ~~The identity of a SQL Server source dropped and created again~~ **BUILT 2026-12-17:** every run records each SQL
  Server source's `object_id@create_date` (a temporal source also its history table's) in the snapshot metadata
  (`identities`), and the next run resets when it changed (`IvmSource.Identity`; a run made before has none and is not
  checked). MEASURED without the check: a temporal source dropped and created again left 4 rows of the old table's
  segments in the view, no error (their retractions went with the old history); a CDC source fails at the new capture
  instance's retention floor instead. Gate: `verify_ivm_sqlserver_sources` §1.5 (174 -> 196; the reset, the view equal to
  the truth, and the next run incremental again), mutant (identities not compared) caught.
  ~~Not seen: SYSTEM_VERSIONING switched off and on over the same history table~~ **BUILT 2026-12-17**, §11.6 (the
  history table's `modify_date` is part of the identity).
- ~~Two dbt runs of one model at the same time~~ **MEASURED 2026-12-17**, §11.6: exactly one commits.
- ~~Column names are compared and keyed case-insensitively, but quoted mixed-case names are not tested~~ **BUILT
  2026-12-18**, §11.11 (a view reaches a name in any spelling, as in DuckDB). ~~Types of an existing target are not
  compared~~ **BUILT 2026-12-18**, §11.10.
- Hooks run at the usual points; grants, docs persistence and contracts are not handled.
- The driver is in no CI tier (it needs a dbt-duckdb environment).

### 11.5 SQL Server through dbt (2026-12-17)

A chain over a SQL Server database (`test/dbt_ivm_mssql/`, driver `run_dbt_ivm_mssql.py`, 132 checks, ~2 min): sources
`orders` (system-versioned, created with fabricator's new `CREATE TABLE ... WITH (system_versioning = true,
history_table_type = 'clustered columnstore')`) and `customers` (CDC, the capture job running), model `sql_seg` with a
SQL Server target that is itself system-versioned, and `seg_totals` with a DuckDB target reading `sql_seg`'s history.
The driver creates the database `IvmDbtTest` and drops it at the end (CDC disabled first).

What the materialization needed (fabricator side: `0c9b57a`, fabricator's known-limitations 1.40):
- `table_options` (a dict) becomes the target's `CREATE TABLE ... WITH (...)`; that is how a model's SQL Server target
  becomes system-versioned, and so a source for the next model.
- A SQL Server target gets `PRIMARY KEY (key)`: SQL Server updates and deletes rows by a key (without one the MERGE is
  refused). Its text key columns used to map to `nvarchar(max)`, which SQL Server refuses as a key (1919); fabricator
  now gives a key column `nvarchar(450)`.
- A system-versioned target is KEPT on a full refresh, like a Delta target (rows replaced in one transaction): created
  again it is a new table (`object_id@create_date`, §11.4), and the model reading it starts from nothing. Measured: the
  full refresh keeps the table and the next model stays incremental.
- `DROP TABLE` (and `CREATE OR REPLACE`) of a system-versioned table failed on every release (13552); fabricator now
  drops it with its history. A target dropped outside dbt is created again by the next run, and the model reading it
  resets with the reason ("was created again").

MEASURED: after every run `sql_seg` equals its view over the current sources (both ways), and `seg_totals` equals its
view over `sql_seg AT (TIMESTAMP => <its cursor>)`. A temporal source is read up to min(now, oldest open transaction)
- 1 s, so in one `dbt run` the second model misses what the first committed in the second before; the next run starting
more than a second later reads it (asserted after each catch-up run: `seg_totals` equals its view over `sql_seg` as it
is). Also with 4 threads. Mutants caught: no PRIMARY KEY (run 1 fails), `table_options` not applied (run 1 fails: the
second model's source delivers no changes), a system-versioned target recreated on a full refresh (the identity check
of step 4a fails). The Delta driver (100) and all IVM suites unchanged.

Not measured here: a SQL Server CDC target (a target is never captured by us; CDC on a target would need `cdc.enable`
after the create). Two runs of one model at the same time: §11.6.

### 11.6 Two runs of one model at once; SYSTEM_VERSIONING switched off and on (2026-12-17)

**Two dbt runs of one model at the same time.** Both drivers have rounds in which two dbt processes run the first model
together. Each process has its own DuckDB file (`IVM_DBT_DB`, new in both profiles). The target, its marker and the
state directory are shared, as in a real setup with two workers. A test hook in the model (`IVM_DBT_BARRIER_MS`: an
in-transaction pre-hook, `fabricator_wait`) holds each run after `ivm_delta` and before its transaction, so both
compute from the same committed run. The materialization logs `ivm <target>: computed <op> run <n> base <m> ...`
before its transaction, so a run that loses still says which base it had.

MEASURED, in every round both runs computed from the same base and exactly one committed. The target equals its view
and its marker holds the winner's run. The next run is incremental and finds nothing left to do.
- SQL Server target (2 rounds: after a temporal change, after a CDC change): the loser's MERGE waits on the
  winner's row locks until the winner commits. Its marker UPDATE (`WHERE run = base`) then finds no row, and the
  check fails with "the committed run of sql.dbo.sql_seg moved while this run was computed". No deadlock was seen;
  both processes end together (~16 s with an 8 s hold).
- Delta target (3 rounds): after an update, and after an insert plus a delete, Delta's own check refuses the loser
  first ("delta transaction conflict"): both rewrote the same files. After no change, neither commit touches a data
  file, Delta lets both through, and the marker's compare-and-set (`expected :=` the base run) refuses the second:
  "transaction version conflict … for app 'fabricator.ivm'".

The loser's snapshot stays in the state directory until a later committed run is newer than it; it is never read.

**SYSTEM_VERSIONING switched off and on again over the same history table** (MEASURED, SQL Server 2025):
- The objects stay the same (`object_id@create_date` of both tables unchanged), so the identity check of §11.4 did
  not see it.
- What changed in between is not in the history at all: an UPDATE leaves no old version, a DELETE leaves no trace.
- MEASURED without a check, a run reading on keeps the old version's contribution: the view is one row off.
- What sets the history table's `modify_date`:

  | operation | sets it |
  |---|---|
  | switching SYSTEM_VERSIONING (on both tables) | yes |
  | a column change | yes |
  | `ALTER INDEX … REBUILD` on the history table | yes |
  | `REORGANIZE` (also with `COMPRESS_ALL_ROW_GROUPS`) | no |
  | `UPDATE STATISTICS` | no |
  | a new retention period | no |
  | a REBUILD of the current table | no (sets the current table's `modify_date`) |

So the identity of a temporal source now carries the history table's `modify_date` (`…#<modify_date>`), and the run
resets with its own reason: "had its history table … altered (at …, server time …): SYSTEM_VERSIONING switched off
and on again leaves what changed in between out of the history". A REBUILD of the history table resets too, although
nothing was lost: that is the price, and the suite pins it.

A run recorded before has no `modify_date` and is compared by its objects only, so the change makes no existing
state reset.

Gate: `verify_ivm_sqlserver_sources` §1.6 (196 -> 245): REORGANIZE and statistics as the control (the run reads on),
then off/update/delete/on (the reset, the view equal to the truth, the next run incremental), then a REBUILD (reset,
pinned). The mutant that ignores the `modify_date` fails at the reset check; without that check the view is one row
off.

Drivers: SQL Server 132 -> 155 checks, Delta 100 -> 139. Mutant: the marker UPDATE without `AND run = base` lets both runs commit (exits [0, 0] in both SQL Server rounds). The target still equalled its view there, because both runs applied the same change as absolute values. What the compare-and-set prevents is a run computed from a superseded state committing over a newer one, with its marker and its state.

**2026-12-18, a third way to lose (SQL Server driver, step 8b):** both runs inserted the same NEW key. The loser
read the target before the winner committed, took the key as not matched, and the target's primary key refused its
insert (2627). As with the other two reasons, the loser's whole transaction fails, its marker write included, and
exactly one run commits. The driver accepts it now.

### 11.7 A CDC table empty at its reset (2026-12-17)

A CDC source starts with a snapshot (`cdc.changes(include := 'snapshot+changes', exactly_once := true)`), and its
cursor was the largest position read. An empty table gives no row, so the cursor stayed NULL, and every later run took
the whole table again: a snapshot and a table lock per run while it stayed empty. That was meant to be exact, because
the table had contributed nothing.

MEASURED, it was not exact for a view over more than one table. Gate: `verify_ivm_sqlserver_sources` §2.6, a join of
an empty CDC table with one that has rows, capture job stopped. In the run in which rows first arrived:
- the formerly empty table was taken as it was NOW (its snapshot);
- the other table was read only up to the catalog's pinned watermark, which did not include that table's change made
  at the same time (not captured yet).

The view of that run joined two different instants: 2 rows too many and 1 missing against the tables. The next run,
after the capture, put it right.

Fixed in `CdcSource.ReadAll`: the log end of the database (`sys.dm_db_log_stats.log_end_lsn` as a 10-byte LSN) is read
BEFORE the snapshot. When the snapshot then has no row, that log end is the cursor (note "empty at its snapshot: read
on from the log end before it"), and from then on the table is read by its changes up to the same pinned watermark as
every other table of the database. This is exact: a transaction that committed at or below that point committed before
the snapshot, so the empty snapshot shows that it left the table empty; whatever commits later is a change after the
cursor. Until the capture passes the cursor, the table delivers nothing and keeps it, like the other tables. Where the
log end cannot be read (no VIEW DATABASE STATE, SQL Server before 2016 SP2), the cursor stays NULL as before. The
snapshot itself is refused there anyway (`exactly_once`).

Gate: §2.6 (245 -> 299). It checks:
- the first run: an empty view, a 10-byte cursor with the note;
- a run while the table is still empty;
- rows and a change of the other table, not captured: the run sees neither, and the view stays the view at the
  watermark;
- after the capture: the view equals the truth, and the run after it finds nothing;
- the table emptied again: the deletes retract everything.

Mutants:
- the old NULL cursor fails at the first run's check;
- without that check, the old code fails at the uncaptured run, because it delivered the new rows from its snapshot.

Not changed: a NON-empty snapshot still hands over at its own position, so after a reset the tables of one view can
still sit at different positions for that one run (§9.2).

### 11.8 The temporal bound on a server that does not run in UTC (2026-12-17)

A temporal source's cursor is sealed at min(now, begin of the oldest open user transaction) - 1 s in UTC (the period
columns are UTC). `sys.dm_tran_active_transactions.transaction_begin_time` is SERVER-LOCAL. It was shifted to UTC by
the server's CURRENT offset, which is exact only while the offset has not changed since the transaction began.

Analysis for a transaction open across the autumn daylight-saving change (CEST +02:00 -> CET +01:00): it began at
02:59 local = 00:59 UTC, and the current-offset shift put it at 01:59 UTC, an hour late. The bound passes its begin, so
its rows, stamped with that begin, land behind the cursor and are never read: a silent loss. The spring change errs
the other way (an hour early): it only holds the cursor back further.

Fixed: each begin time is converted with the zone as it was at that local time,
`CAST(transaction_begin_time AS datetime2) AT TIME ZONE CURRENT_TIMEZONE_ID() AT TIME ZONE 'UTC'`. This applies to
SQL Server 2022+, Azure SQL Database (always UTC) and Managed Instance; older servers have no zone name to ask for and
keep the current-offset shift.

MEASURED on a throwaway SQL Server 2025 container with `TZ=Europe/Zurich`:
- `SYSDATETIMEOFFSET()` = +01:00, `transaction_begin_time` local, `CURRENT_TIMEZONE_ID()` = `W. Europe Standard Time`.
- `AT TIME ZONE` gives 01:30 -> +02:00 and 03:30 -> +01:00 on 2026-10-25. The repeated hour, 02:30, gets +02:00:
  the earlier of its two instants, which can only hold the cursor back further.

Gate: `verify_ivm_sqlserver_sources` §1.3 now also checks that the instant the cursor was held back to (from the
note) equals the open transaction's row stamp (`vf`, UTC) to within 50 ms. On a non-UTC server a conversion error
shows there as whole hours; on the UTC rig the conversion is invisible.

The whole suite (301) passes on both the UTC rig and the Zurich container. The Zurich run uses that container's own
TestDB, with snapshot isolation, CDC and SQL Server Agent. Mutants on the Zurich container: no conversion (local time read as UTC) and the conversion reversed both put the open transaction an hour late. The cursor is then not held back (the note check fails), and its row would be lost. An hour too early holds the cursor back too far, and only the new 50 ms check sees it. Control: the old current-offset shift passes there (the offset did not change).

Not gated: the daylight-saving change itself (the clock of a container cannot be moved). The new form rests on the
measured `AT TIME ZONE` values above. Before SQL Server 2022, a transaction open across the autumn change is still
read an hour late.

### 11.9 A run without change writes nothing: 'N' (2026-12-18)

Every run used to make a new run id and snapshot, and a caller then wrote the marker. On a Delta target that write
is a commit carrying only the `txn` action, so a model refreshed on a schedule over idle sources added one empty
Delta version per refresh (§8).

Now, when every source's cursor equals the committed run's and the step produced no row, `ivm_delta` returns one
marker row `N`: `_ivm_run` = `_ivm_base` = the committed run, `$.unchanged` true in the cursor JSON, no snapshot
written (older runs are still pruned, as by a new run). The caller writes nothing; the dbt materialization runs its
hooks and a `main` statement that reads nothing, and commits no change.

Which views get `N`, by source kind:
- Delta and Iceberg: whenever no source has a new commit (cursor = version / snapshot id).
- CDC: when the capture found nothing in the whole database (the cursor is the database-wide watermark).
- Temporal: practically never (the cursor is a time).

A run whose cursors moved but whose view did not change still makes a run (`C` with no rows) and still writes the
marker. Keeping a cursor back to save that commit would let it fall behind the source's retention (CDC cleanup,
Delta log cleanup, temporal history retention) while the source is idle; the next run would then have to reset. With
`N` the cursors are the committed run's, so nothing falls behind that was not behind before.

Both conditions are checked, not only the cursors: a run that produced rows is never turned into `N`.

Gates:
- `verify_ivm_delta` §3, `verify_ivm_delta_commit` A5 (`N`; then a value-preserving UPDATE gives `C` with no rows from
  the same base), `verify_ivm_iceberg` §4, `verify_ivm_delta_remote_state` §5 (`N` prunes: only the committed run is
  left) and §6, `verify_ivm_sqlserver_sources` §2.6 (CDC with nothing captured).
- The Delta dbt driver: steps 3, 11, 13 and seg_region in 12d take `N`; step 3 checks that the Delta target gets no
  new version. The no-change race 12c now runs after a value-preserving UPDATE, so both runs compute `C` with no rows
  and the marker's compare-and-set still refuses the second. The SQL Server driver is unchanged: its views read
  temporal tables.

### 11.10 The target's column types (2026-12-18)

The materialization created a target again only when its column NAMES differed from the view's. A view whose names
stayed and whose types changed (a cast in the SQL, a source column widened) kept the old table: the reset that
followed (`ivm_delta` resets on a changed definition) merged its rows into the old types, so a DOUBLE landed in a
DECIMAL(18,2) column, rounded, with no error.

Now the types are compared too. A target does not always read back the type it was created with, so each view type
is first turned into the type it reads back as on that kind of target. MEASURED on fabricator 0.2.22 (create a table
per type, DESCRIBE it):

| declared | DuckDB | Delta | SQL Server |
|---|---|---|---|
| TINYINT | = | = | SMALLINT |
| HUGEINT | = | DECIMAL(38,0) | DECIMAL(38,0) |
| USMALLINT / UINTEGER / UBIGINT | = | refused | INTEGER / BIGINT / DECIMAL(20,0) |
| TIME | = | refused | TIME_NS |
| TIMESTAMP | = | = | TIMESTAMP_NS |
| TIMESTAMP_MS | = | TIMESTAMP | TIMESTAMP_NS |
| INTERVAL | = | refused | VARCHAR |
| UUID, JSON | = | VARCHAR | VARCHAR |
| BIT | = | BLOB | BLOB |
| LIST / STRUCT / MAP | = | = | VARCHAR |

BOOLEAN, SMALLINT, INTEGER, BIGINT, FLOAT, DOUBLE, DECIMAL(p,s), VARCHAR, BLOB, DATE and TIMESTAMP WITH TIME ZONE read
back as declared everywhere. Delta's substitutions are applied word by word, so they reach inside nested types too.
Catalogs of other kinds (DuckLake, plugin providers) are not compared: their read-back is not measured, and a wrong
entry would make every run start from nothing. That is also what a type missing from the table does on Delta or SQL
Server (the log says `column types changed ... created again` and `computed R` on every run); extend the table then.

**Found on the way, a fabricator defect (docs/known-limitations.md 1.42, fixed on `fix/delta-replace-retype`):** the
recreated Delta target still read the OLD type. `CREATE OR REPLACE` that kept the column names and changed a type
kept the old schema on a column-mapped table with the native engine and wrote the data files with the new type, so
the table read cast values or could not be read at all. Every release had it for the `AS SELECT` form, 0.2.22 also
for the column-list form the materialization uses. Fixed in fabricator 0.2.23 (`1450ffb`); before it, a type change
of a Delta target recreates it every run and its values keep the old type.

Gates: the Delta driver's steps 14-17 (total as DOUBLE: both targets created again with DOUBLE, both views from
nothing; the next run `N`; back to DECIMAL; a change after that), needing the Delta fix. The SQL Server driver is the
control against false recreation: a wrong read-back entry for one of its types would turn its `C` runs into `R`.

### 11.11 Names as DuckDB reads them (2026-12-18)

DuckDB compares every name case-insensitively, quoted or not. dbsp-net folds an unquoted name to lower case and
compares a quoted one exactly (`Lexer.cs:245`, `Schema.cs:81`). `ivm_delta` registered each source column quoted in
its own spelling, so a column that is not all lower case was reachable only in exactly that spelling, quoted.
MEASURED on a Delta source with the columns `"OrderId"`, `"Customer Name"` and `"AMOUNT"`: `OrderId`, `orderid` and
`"orderid"` were all "unknown column 'orderid'"; a source registered as `'Orders'` was "unknown table 'orders'" for
`FROM Orders`. The failures were loud (at bind), never a wrong answer. SQL Server tables, whose columns are usually
PascalCase, hit it first.

Now (`Fabricator.Ivm/IvmNames.cs`):
- every source and column is registered with dbsp-net under its lower-case name;
- every quoted name in the view is folded the same way before dbsp-net compiles it. The view is tokenized by
  dbsp-net's own lexer (`Lexer.Tokenize`, which marks a quoted name), so a double quote inside a string literal is
  left alone;
- the output columns are spelled as DuckDB spells them (MEASURED in DuckDB 2.0.1): a name after AS as written, quoted
  or not (`AS OrderKey` -> `OrderKey`, before: `orderkey`), a column as its table spells it (`orderid` ->
  `OrderId`); any other output keeps dbsp-net's name;
- a source whose columns differ only in case is refused (the view could not tell them apart; DuckDB cannot create
  such a table, a SQL Server database with a case-sensitive collation could);
- a view whose program changed with this (a source with a name that is not all lower case, or a quoted name in the
  view that is not) resets once: its definition fingerprint gains `names=folded`, so no snapshot taken before is
  restored into the new program. Other views keep their fingerprint.

The materialization needed no change: it quotes every column it names and compares names case-insensitively.

Gates:
- `verify_ivm_delta` §7d (176 -> 230): a Delta source `"KundenId"`, `"Kunden Name"`, `"UMSATZ"`, `"Region"` under
  the alias `'Kunden'`, a view naming them `KUNDENID`, `Umsatz`, `"kunden name"`, `k."Kunden Name"`, `"REGION"`,
  `FROM Kunden k`, and a literal `'say "EU"'` (the row of that region must stay out). The result's columns are
  `Kunden Name, Total, N, Last_Id`; merged into a DuckDB table it equals the same view run by DuckDB, after the first
  run and after an incremental one. Mutants caught: quoted names not folded, output names not restored, a naive
  folding of every `"..."` (it folds the literal: the excluded row comes in), the dbsp-net table looked up by the
  unfolded alias.
- the Delta driver's steps 18-20 (210 checks): the same view as two models with a DuckDB and a Delta target (key
  `Kunden Name` / `kunden name`): R, C, N, each target equal to the view and spelled `Kunden Name, Total, N, Last_Id`.
- the SQL Server driver's steps 10-12: the same over a system-versioned SQL Server source with a SQL Server target
  (primary key named in another case than the column).

Not measured: a SQL Server database with a case-sensitive collation (a target's primary key is named as the config
spells the key, so there it must be spelled as the column).

### 11.12 Concurrent writers during CDC runs (2026-12-18)

MEASURED with `test/repro/ivm_cdc_race.py` (payload `ivm14`, the docker SQL Server 2025 with the capture job
running): two CDC tables `a` and `b` of one database, two writers committing about 250 transactions a second, each a
transfer between two accounts (two updates in ONE transaction, within a table or across the two), some also inserting
an empty account or closing one (its balance moved, the row deleted). The total over both tables never changes. The
view keeps the total and the row count per table; 15 `ivm_delta` runs, 0.3 s apart, are merged into a DuckDB target
while the writers run; after they stop and the capture caught up, three more runs, then the target is compared with
the same view over the live tables.

Four executions, about 14,700 transactions, 60 runs during the writes:
- every incremental run (`C`) was a consistent cut: the target's total equalled the invariant (0 runs off), and the
  last run equalled the live tables exactly, both ways;
- most runs were `N`: the capture job publishes its watermark in steps (its polling interval), and between steps the
  pinned watermark does not move, so a run then has nothing to read;
- the reset run (`R`) was NOT a consistent cut in 3 of 4 executions (off by 30 to 51 of 80,000): each table is
  snapshotted at its own log end, so a transfer committed between the two snapshots is in one table only. The `N`
  runs after it keep that state; the first `C` run (when the watermark moved, 1 to 4 runs or 1 to 2 s later) brings
  both tables to the same watermark, and the target was exact from then on. A view over one table is exact at its
  reset too.

Found on the way:
- **fabricator, not IVM:** a host query (`HostSql`, `Host.Query`) runs on the DuckDB instance that LOADED fabricator
  LAST in the process, not on the caller's (`src/fabricator_host_query.cpp`, `g_host_db`). With the writers in DuckDB
  instances of their own (`RACE_SEPARATE=1`, each loading fabricator), `ivm_delta`'s reads ran on a writer's instance
  (right only because it attached the same catalog under the same name), and once those instances closed every
  `ivm_delta` failed with "host database not available". Fixed in fabricator 0.2.24 (known-limitations 1.43): a host
  query runs on its caller's instance; re-measured with `RACE_SEPARATE=1`, the runs and the final runs after the
  writers' instances closed all completed (§11.13 has the crash the first form of that fix caused).
- the probe's first writer broke its own invariant: two writers closing the same account both read its balance under
  READ COMMITTED and both credited it. It showed as a drift of the LIVE total, and made `C` runs look off; the read
  now takes `UPDLOCK, HOLDLOCK`, and a run whose live total drifted reports itself VOID.

~~Not built: a consistent reset over several CDC tables.~~ **BUILT 2026-12-19**, §11.14.

### 11.13 A Delta source without change data feed; Fabric Warehouse as a source (2026-12-18)

The open item from [07](07-fabric-warehouse-delta-time-travel.md) §9, design 2: a Fabric Warehouse publishes each
transaction to OneLake as one Delta version, with no change data feed, no row tracking and no commitInfo. Since
fabricator 0.2.20 its `Tables` area attaches through `onelake://` (07 §1). What was missing was a change read without a
change data feed.

**fabricator: `<cat>.delta.diff('schema.table', starting_version := s [, ending_version := e])`** (fabricator `ace3b99`,
after 0.2.24): the rows that differ between the table before version `s` and at
version `e`, each with `_change_type` `insert` or `delete`. Exact as a bag by construction: a file in both versions
with the same deletion vector holds the same live rows in both, so only the files that changed (added, removed, or
re-added with another deletion vector) are read, each at its own version through the ordinary native scan, and DuckDB
takes `EXCEPT ALL` both ways. Rows a copy-on-write DML or OPTIMIZE rewrote unchanged are on both sides and cancel. Not a
replay: no `_commit_version`, and a row deleted and inserted again inside the range is not there. Refused when the
columns (names or types) differ between the two versions. Same bounds as `delta.changes` (versions or timestamps).
Gate `test/verify_delta_diff.test` (244, hermetic: merge-on-read and copy-on-write DML, OPTIMIZE, duplicates and NULLs,
a partitioned table with a struct column, replaces that change the column mapping ids, a column added inside the
range); every check compares the diff both ways with `AT (VERSION => e) EXCEPT ALL AT (VERSION => s - 1)`. Mutants
caught: a changed deletion vector not counted as a change, `EXCEPT` for `EXCEPT ALL`, removed files not read, no
column check. Its last section calls `delta.diff` 40 times under `fabricator_host_query`, the probabilistic gate of
the crash below (4 of 8 runs crashed with the host reading the pointer again).

**IVM:** the Delta source reads `delta.changes` when the table has a change data feed and `delta.diff` when it does not;
the refusal is gone. A diff reads the changed files at both versions, so a big rewrite (OPTIMIZE) costs a read of the
rewritten files although it changes no row; such a run is `C` with nothing to write. Gate `verify_ivm_delta` §7e
(230 → 284): merge-on-read UPDATE, DELETE, INSERT, OPTIMIZE, a group emptied; after every run the target equals the
view computed directly.

**MEASURED live** (2026-12-18, workspace `Test`, "Test Warehouse", table `dbo.fx_ivmwh_a`, dropped afterwards, its
files gone from OneLake a few seconds after the DROP): the table written through the SQL endpoint, the view
`SELECT grp, SUM(bal), COUNT(*) … GROUP BY grp` kept by `ivm_delta` over `onelake://<ws>/<item>/Tables`
(`schemas 'onelevel'`, READ_ONLY, the `fabric_sp` secret) into a DuckDB table:

| run | warehouse change before it | op | rows | time |
|---|---|---|---|---|
| 1 | CREATE, INSERT 30 rows | R | 3 groups | 5.2 s |
| 2 | UPDATE 2 rows, DELETE 1, INSERT 1, a transaction of an UPDATE and an INSERT (4 versions; the diff: 4 deletes, 5 inserts) | C | 4 groups U | 4.6 s |
| 3 | none | N | 0 | 2.0 s |
| 4 | UPDATE 1 row, then its whole group deleted (2 versions) | C | 1 group D | 5.9 s |

After every run the target equalled the warehouse's own `GROUP BY` over the SQL endpoint. Publishing took 16 to 24 s
after the commits (07 §4: a ~30 s cycle). The source lags the warehouse by that much; a run never reads a version
the warehouse has not published, and an unpublished commit simply arrives at a later run.

**Found on the way, fabricator (the release candidate 0.2.24):** the first form of the instance fix (`4d0f1e3`) made the
host READ the context pointer the bridge passes with a host query, and the bridge can pass one whose context is gone
(a task started during a call inherits it and can run after the call). `delta.diff` under a host query hit that: the
native read's per-file pump outlived the host connection that started it, and the process died (0xC0000005 in
`HostFs.Query` from `DeltaNativeReader.ProbeFileNodes`; about one call in eight; `verify_ivm_delta` §7e crashed the
same way). Fixed before the release: the host records each context's instance when it hands the context to the bridge
and only looks the pointer up (known-limitations 1.43). Not attributed: one run of the CDC race crashed in its first
11 s once on the first form; 16 repeats did not.

**A file whose deletion vector only grew is read by position** (fabricator `d6f0816`; the user's question was
whether the warehouse needs two scans to find deletes: over the SQL endpoint it does, a delete leaves no trace in
the current state and T-SQL shows no change trail; over OneLake the Delta log names the rows). The warehouse deletes
and updates by deletion vector (07 §5), so the rows a DELETE or UPDATE removed are exactly the positions the new
vector adds: `delta.diff` now reads only those, once, at the earlier version, instead of the whole file at both
versions. MEASURED: a 2,000,000-row file, 10 rows deleted / 10 updated: 2.0 s / 1.7 s → 0.09 s / 0.10 s locally,
about 2 s → 0.3 s on S3, same rows; live on the warehouse the four-version step read 1 file by position (4 rows),
the run results unchanged (R, C, N, C, each equal to the warehouse).

Not built: the Warehouse's own time travel as a source (07 §9 design 1: two full scans per run in warehouse CU).

### 11.14 A consistent reset over several CDC tables (2026-12-19)

The open item of §11.12: a reset snapshots each CDC table at its own log end, one table after the other, so a
transaction that commits between two snapshots is in the later table only, and the reset run's view joins the tables
at different instants.

**Built:** after the reads of a run, the CDC sources of one catalog that ended at different positions are brought to
the largest of them, P (its 10-byte LSN): each source behind is read by its changes from its cursor up to P, and every
cursor becomes P (`CdcSource.Align`, called from the run after the loop over the sources). In a run that reads by
changes every source ends at the pinned watermark, and nothing is done; so the step acts on a reset, and on a run in
which one CDC table was read whole (a cursor that stayed NULL).

That read is exact only once the capture has processed every transaction committed at or below P. The watermark alone
cannot show it: it is the last CAPTURED commit, and on an idle database it stays below a log end for good (§9.2).
MEASURED on the rig, a throwaway database each (dropped):
- capture job running, idle: an empty scan about every 5 s, counted in `sys.dm_cdc_log_scan_sessions.empty_scan_count`
  of one row with no position; the log end moves (by 8 per sample) while the watermark stays; after an insert a
  session of its own, the watermark moves to that commit;
- capture job stopped, `sp_cdc_scan` on request: a scan that captured two transactions records a session whose
  `end_lsn` is where it stopped reading, PAST the last commit and at the log end when it began (`...0728001A` against
  the log end `...07280001`); a scan with nothing to capture records an empty scan (a new row, then +1 on it).

So the run takes the capture as past P when the watermark reached P, or a finished scan session's `end_lsn` is at or
past P, or an empty scan began after P was read: two more empty scans on the newest session than when P was read (the
first may have been under way), or a newer session with two. Before waiting it asks for one scan (`cdc.capture_now()`),
as the snapshot of `cdc.changes` does: where the capture job does not run continuously (stopped, a server without SQL
Server Agent) that scan runs at once and settles it; where the job runs it fails at once (22903) and the run waits for
the job. After 120 s without a sign (the job stopped and the scan refused, or the capture far behind) the sources stay
at their own positions for that run, as before, with the note `not aligned: ...`. Reading the scan sessions needs VIEW
DATABASE STATE, which the reset needs anyway (the log end); without it only the watermark counts.

MEASURED with `test/repro/ivm_cdc_race.py` (payload `ivm20`, capture job running, two writers): the reset run exact in
5 of 5 executions; table `a` was brought to `b`'s handoff after 1.6 to 2.6 s (the watermark reached it: the writers keep
committing). Control, the payload before (`ivm18`): the reset run off in 4 of 4 (by 3 to 15 of 80,000), the run after it
in 2 of them. The probe now fails on any run off the invariant, a reset run included, unless its note says
`not aligned`. Mutants, 3 executions each: cursors moved to P without reading the changes (M2) off in 3 of 3, the read
taken without waiting for the capture (M3) off in 3 of 3; in both the run after the reset was off too (the lost
changes do not come back).

Gate: `verify_ivm_sqlserver_sources` §2.6 (capture job stopped): the table snapshotted first is brought to the empty
table's position, both cursors are that LSN, its note says `aligned to ...: a scan on request found nothing left`;
the payload before fails there (its cursor stays the 21-byte snapshot position). A deterministic check of the catch-up
READ is not possible in sqllogictest (a write between two snapshots of one call cannot be placed); the race probe
measures it.

Not built: the same for temporal sources (a reset reads each temporal table at the one sealed bound of its catalog, so
they are consistent among themselves already) or across catalogs and source kinds (a CDC table and a temporal table of
one database are read to different kinds of position; a run never promised one instant across them).

**Moved into fabricator's catalog functions (2026-12-19, user: "the CDC functionality from ivm into the catalog cdc
functions").** `ivm_delta` wrote its own T-SQL for the log end and the scan sessions; both are catalog functions now
(fabricator docs/mssql-cdc.md §31): the cursor of an empty snapshot is `cdc.log_end_position()`, and `Align` calls
`cdc.wait_for_capture(P, timeout_seconds := 120)` (same signs, same details) and then reads each source behind with
`cdc.changes(..., ending_position := P)`, which the catalog accepts above the watermark once it has seen the capture
pass P (before, ivm clamped the end to the watermark itself). `CapturePassed`, `LastScan`, `CaptureNow` and the
watermark clamp are gone from `IvmSqlServerSources.cs` (-122 lines). The change reads always went through
`cdc.changes` by table name, so a table with two capture instances was read across the boundary by the catalog
already. ⚠ The wait is a host query of its own: cancelling a run takes effect when it returns (at most 120 s).

### 11.15 A change data feed switched off and on again (2026-12-28)

A Delta table can have its change data feed switched off for some versions and on again (`set_tblproperties` allows
that since fabricator 0.2.22, Spark too). Up to fabricator 0.2.28 `delta.changes` read such a range by inferring the
changes of the versions without a feed from the files: right as a bag of rows, so the view stayed exact (a copy-on-write
UPDATE came out as every row of the rewritten file deleted and inserted again, and the pairs of unchanged rows cancel),
but misleading for a consumer that reads row by row. fabricator now refuses such a range (known-limitations 1.49, found by
the inversion pass of 2026-12-28). The Delta source decides between `delta.changes` and `delta.diff` by the table's
property NOW, so every run from a cursor before the gap would have failed and the view stayed where it was.

Now `DeltaSource.ReadChanges` reads that range by `delta.diff` when `delta.changes` refuses it with "the change data feed
was not enabled at version", and the run's cursor carries a note (`$.sources.<alias>.note`: "the change data feed was off
for a version in s..e: read by delta.diff"); the next range after the gap reads by the feed again. Gate:
`verify_ivm_delta` §7f (284 -> 339: copy-on-write UPDATE and DELETE in the gap, an INSERT after it, the control that
`delta.changes` itself refuses the range, a third run by the feed without a note; the target equals the view after each
run); a mutant without the fallback fails at the run over the gap. `delta.diff` refuses a range across which the columns
changed, so a gap with a column change still stops the run (with its message); a reset reads it.
