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
The marker row (view columns NULL): `C` = apply, `R` = replace the target with the rows. Its `_ivm_run` is the run
to store with the target; `_ivm_cursor` is JSON: the run, its base, why it reset, and every source's pinned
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
| Delta, our provider | version | `<cat>.delta.changes(..., starting_version, ending_version)`; insert / postimage +1, delete / preimage −1 | `AT (VERSION => v)` | **built (step 1)**, needs change data feed |
| SQL Server temporal | sealed time | the three-branch query of [08](08-dbspnet-spike.md) | `AT (TIMESTAMP => t)` | step 3 |
| SQL Server CDC | LSN (10 bytes) | **`db.cdc.changes(...)`** (our reader), `images := 'both'`, `ending_position` pinned to `db.cdc.max_position()` first | `include := 'snapshot'` + its handoff position | step 3 |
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
| 2 | commit protocol: `target :=` overload reading and writing the marker (DuckDB state row; Delta `set_transaction_version`; SQL Server state row or extended property), compare-and-set; tests with rollback, crash and two concurrent runs | |
| 3 | more sources: SQL Server temporal and CDC (`db.cdc.changes`), then a mixed view (Delta ⋈ SQL Server) | |
| 4 | state on S3 / OneLake through an adapter from dbsp-net's `ITableFileSystem` to the host file system | |
| 5 | dbt materialization with a chain of two models | |
