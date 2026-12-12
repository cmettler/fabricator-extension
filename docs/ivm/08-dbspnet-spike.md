# 08 — Spike: dbsp-net keeps a view over SQL Server, fed by CDC or temporal tables

> Step 3 of [00-overview.md](00-overview.md) §7, built 2026-12-13 on branch `ivm`. Code: [`spikes/`](../../spikes/README.md).
> dbsp-net is a submodule of this branch (`dbsp-net/`, upstream main `a153274`, .NET 10); the view is
> written in dbsp-net's own SQL (the DuckDB → dbsp-net translator is step 4). Labels: **MEASURED** = run
> here on the docker rig (SQL Server 2025 CU10, one Windows box); **READ** = read in code or docs;
> **INFERRED** = reasoned, not run.

## 1. What was built

```
CREATE VIEW sales AS
SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
FROM orders o JOIN customers cu ON o.cust = cu.cust
GROUP BY cu.segment, o.region
```

Two copies of the same source data in one database, written by the same transactions:

- schema `c`: plain rowstore tables, **CDC** (`cdc.fn_cdc_get_all_changes_*`, `all update old`);
- schema `t`: **system-versioned temporal tables**; `t.orders` is a **clustered columnstore** table (the shape
  CDC refuses, §3).

One view per schema, target tables `ivm.mv_c` / `ivm.mv_t` keyed by `(segment, region)`, and one cursor row
per view in `ivm.mv_state`. A refresh is one process run (`IvmSpike refresh --mode c|t`), as a scheduler task
would run it:

1. compile the program (`SqlProgram.Compile`, with `ArrowSqlSnapshotCodecs`);
2. restore the circuit from the state directory (`Snapshot.ReadAsync`) and its cursor from the snapshot
   metadata; refuse when the target's cursor is behind the state's;
3. read the source changes after the cursor up to a new exact position, as Arrow batches with a weight per
   row (§2); the first refresh reads both tables in full at one exact position instead;
4. `PushArrow` per table, `Step`;
5. turn the output delta into upserts (the key's new row) and deletes (keys with only a −row), through
   `ArrowExtensions.ToArrowChanges` (§5.3);
6. **one SQL transaction**: bulk-load a `#temp`, `MERGE` into the target, write the new cursor;
7. `Snapshot.WriteAsync` with the new cursor in the metadata (`retainCount: 2`).

The target commits before the state. A crash between 6 and 7 leaves the target ahead of the state; the next
run restores the older state, reads from **its** cursor and re-applies. That is idempotent because every
output row states its key's whole row (MEASURED, §4.4).

## 2. The two sources

### 2.1 CDC

- Position = commit LSN (`binary(10)`, compared as hex). The read is
  `fn_cdc_get_all_changes_c_<t>(fn_cdc_increment_lsn(@cursor), @to, N'all update old')` per table with **one**
  `@to = fn_cdc_get_max_lsn()` for both tables, so a refresh is one cut across the tables.
- Weights: `__$operation` 2 (insert) and 4 (update after) → +1, 1 (delete) and 3 (update before) → −1.
- Before reading, the cursor is checked against `fn_cdc_get_min_lsn` of each capture instance: a purged
  window and a malformed call are both error 313 (docs/mssql-cdc.md §2.1), so the floor check is the only
  thing that tells a lost window apart. Written, not run (no cleanup ran).
- Initial load: the snapshot→stream handoff of `docs/mssql-cdc.md` §5 — `TABLOCK, HOLDLOCK` on both
  tables, `sp_cdc_scan`, `P0 = fn_cdc_get_max_lsn()`, a SNAPSHOT transaction reads one row to pin its view,
  release the lock, read the snapshot in full, cursor = P0. MEASURED exact (§4).
- **The spike stops the capture job and runs `sp_cdc_scan` itself before each read.** With the job running,
  the two race for the database's single log-scan session (**error 22903**, met here: the stop at setup had
  been refused because the job had not started yet; the spike now retries until msdb shows it stopped).
  For fabricator this is an open design point (§6): the handoff needs a scan under the lock, and a scan
  cannot run next to the job.

### 2.2 Temporal tables (the user's question: what does a delete look like?)

No comparison with the base table is needed. A DELETE moves the row's last version into the history table
with `vt` = the delete time, and no new version starts. For a window `(t1, t2]` (docs/ivm/04 §2.2):

```sql
SELECT cols, +1 FROM t.<t>      WHERE vf > @t1 AND vf <= @t2                    -- alive at t2, not at t1
UNION ALL SELECT cols, +1 FROM t.<t>_hist WHERE vt > @t2 AND vf > @t1 AND vf <= @t2
UNION ALL SELECT cols, -1 FROM t.<t>_hist WHERE vt > @t1 AND vt <= @t2 AND vf <= @t1   -- alive at t1, not at t2
```

A delete is a −1 without a matching +1, an update a −1/+1 pair, an insert a +1; dbsp-net needs exactly these
weights and no insert/update/delete label. MEASURED: a group whose last rows are deleted disappears from the
temporal MV as from the CDC one (§4.2).

- Position = a **sealed** `datetime2(7)` bound: `min(now, begin time of the oldest open user transaction) − 1 s`
  (docs/ivm/04 §2.5), read in a SNAPSHOT transaction that starts after the bound. One bound for both tables.
- Initial load: `FOR SYSTEM_TIME AS OF bound`, all +1.
- The net form drops versions born and dead inside the window, and the zero-length versions two updates of
  one row in one transaction leave. So the temporal source hands dbsp-net fewer rows than CDC for the same
  writes (MEASURED: 222 vs 340, 156 vs 264, … per round), with the same result.
- The current table needs an index on `vf` for the first branch; the history table's default clustered
  index `(vt, vf)` serves the other two (READ, docs/ivm/04).

## 3. CDC and clustered columnstore — MEASURED (SQL Server 2025 CU10)

| table | CDC | temporal |
|---|---|---|
| clustered columnstore, no PK | **refused**: 35353 *"Change Data Capture cannot be enabled on a table with a clustered columnstore index"* | refused: 13553 (a temporal table needs a primary key) |
| clustered columnstore + nonclustered PK | **refused**: 35353 | **works**; history table gets a clustered rowstore index `(vt, vf)`; a DELETE leaves its version in the history with `vt` = delete time |
| rowstore + nonclustered columnstore | works | (not tried) |

So for a columnstore fact table the temporal table is the way, and it needs a (nonclustered) primary key —
which a CDC-less IVM source wants anyway.

## 4. Correctness — MEASURED

200,000 orders / 2,000 customers (40 groups) unless stated. Every check compares the target with the view
recomputed in SQL Server (`EXCEPT` both ways); for the temporal source also with the view
`FOR SYSTEM_TIME AS OF` the cursor, which holds even while writers run. `scripts/all.sh` on a fresh database:

| scenario | checks | result |
|---|---|---|
| initial load (handoff P0 / sealed bound) | target = view (c, t), = view AS OF cursor (t), mv_c = mv_t | all 0 differences |
| 5 cold rounds: 100 transactions × 5 random ops each (inserts, deletes, amount/cust/region updates, customer segment changes, customer inserts and deletes, two updates of one row in a transaction, insert + delete in one transaction), then a refresh per source in a fresh process | after each round: the 4 checks above | all 0 |
| a group appears, moves to another segment, disappears | upserts/deletes counted, the 4 checks | `add` 2/0, `move` 1 upsert / 2 deletes, `drop` 0/1 — same for c and t; all 0 |
| writers (8 × 40 transactions) and **one transaction open for 15 s**, 10 refreshes per source during it | temporal MV = view AS OF its cursor after **every** refresh | 10/10 = 0; the temporal bound stayed at the long transaction's begin − 1 s for 15 s (`held back by a transaction open since …`), then took the whole backlog in one window (352 rows); CDC advanced throughout; at the end all 4 checks 0 |
| refresh killed after the MERGE committed, before the snapshot; more writes; next refresh | `target_ahead_of_state: true` reported, then the checks | c and t: 0 |
| **mutant**: after such a crash, read from the TARGET's cursor instead of the state's | the same checks | **caught**: `verify c: missing=30 extra=30` (the state never saw the crashed window) |
| warm: one process, 5 rounds of write + refresh per source | check after each | all 0 |

The tally of `all.sh`: 10/10 target checks per source, 7/7 AS-OF-cursor checks, 11/11 cross-checks.

## 5. Cost — MEASURED (one box, indicative)

### 5.1 200,000 orders, 2,000 customers

| | initial load (202,000 rows) | cold refresh (fresh process, ~150–350 changed rows) | warm refresh (same process) |
|---|---|---|---|
| compile | 140–160 ms | 140–165 ms | — |
| restore | — | 75–90 ms | — |
| read source | 0.7–1.1 s | 140–510 ms | 125–180 ms |
| push | 0.22–0.30 s | ~15 ms | < 3 ms |
| step | 1.13–1.27 s | **180–450 ms** | **7–90 ms** |
| apply (bulk + MERGE + cursor, unpooled connection) | 0.16–0.24 s | 130–160 ms | 105–150 ms |
| snapshot | 0.32 s | ~105 ms | (off) |
| state on disk | 3.1 MB | 3.1 MB | |
| whole process | 3.2–3.5 s | **1.1–1.8 s** | |

### 5.2 2,000,000 orders, 20,000 customers

| | initial load (2.02 M rows) | cold refresh (500–750 changed rows) | warm |
|---|---|---|---|
| read / push / step | 2.1 s / 1.85 s / **6.6 s** | 0.17–0.40 s / 15 ms / **1.8–2.0 s** | first step after restore ~2.0 s, then 40–340 ms |
| restore / snapshot | — / 1.2 s | 72–87 ms / 115–138 ms | |
| state on disk | 28.6 MB | 28.8 MB | |
| peak working set | **1.33 GB** | 0.26–0.28 GB | |
| whole process | 12.3 s | **2.8–3.1 s** | |

**The first step after a restore grows with the data, not only with the change** (0.2–0.45 s at 200 k,
1.8–2.0 s at 2 M, for similar change counts). dbsp-net's docs put the cold-batch cost on JIT ("code running
below tier 1, not restored state", docs/ivm/03 §5.5); JIT does not grow 10× with the data. Forcing an eager
restore (`DBSPNET_STATE_LAYOUT=stream`) moved part of it into the restore and made everything else worse:

| at 2 M rows | restore | first step | snapshot | per snapshot on disk | peak |
|---|---|---|---|---|---|
| runs layout (default, lazy restore) | 77–80 ms | 1.2–2.0 s | 105–150 ms | ~29 MB | 0.2–0.3 GB |
| stream layout (eager restore) | 3.7 s | 0.8–1.1 s | 2.9–3.2 s | ~200 MB | 2.2 GB |

So the lazy default is right, and the data-dependent first step is a question for dbsp-net's author (§6),
not something fabricator can tune.

### 5.3 Boundary details found by building it

- **A DECIMAL in a dbsp-net output row (`StructuralRow`) is a `Decimal128` whose `ToString()` is the
  UNSCALED integer** — the scale lives in the schema only. The first run wrote every total 100× too large
  (all 40 groups wrong). Read output through `ArrowExtensions.ToArrowChanges` (typed Arrow, scale applied),
  never through the boxed row values. Same family as fabricator's value-crossing rules
  (docs/value-crossings.md).
- `Microsoft.Data.SqlClient` refuses `InvariantGlobalization` (*"Globalization Invariant Mode is not
  supported"*) — irrelevant inside fabricator, a trap for a standalone sidecar.
- `PushArrow` maps columns by **position** and checks each Arrow type against the declared one
  (input contract rows D/G, READ); the batch must be built in the circuit table's column order.
- dbsp-net's default input contract assumes no row's integrated weight ever goes negative (row A, READ
  `docs/input-contract.md`). The handoff makes that hold here: a −1 only ever retracts a row that was pushed
  before. A source that cannot guarantee it needs `DBSPNET_SIGNED_INPUTS=on` (slower operators).

## 6. What this changes, and what is still open

**Confirmed (MEASURED):**
- Variant C works end to end: exact delta from either source, atomic apply with the cursor in the target,
  restart from a snapshot, crash between apply and snapshot recovered, both sources agreeing row for row.
- The temporal source is a full alternative to CDC, also on columnstore tables, with no base-table
  comparison for deletes; its only price is the sealed bound (an open transaction holds the MV back, and the
  bound needs `VIEW SERVER PERFORMANCE STATE`).
- A cold refresh costs ~1–3 s of process time at these sizes, most of it fixed (compile, JIT, connections)
  plus the data-dependent first step. A warm process (a long-lived host, or several refreshes per process)
  is 10–50× cheaper per step.

**engineered-wood vs dbsp-net (the user's fork question) — MEASURED compile, not behaviour:** only dbsp-net's
Delta connector depends on engineered-wood (the 0.4.0 package). Built from source against the engineered-wood
fabricator pins (`5921d7f9`, 917 commits after the 0.4.0 tag, but still `<Version>0.4.0</Version>` — two
different builds with one assembly identity, which is why mixing package and source is unsafe, docs/ivm/06),
it compiles with **one** change: `RowDeleteMode` moved to `EngineeredWood.TableFormat`, absorbed by a global
`using` in the probe project, no edit of dbsp-net's source (`spikes/EwConnectorProbe`). ⇒ No fork of either
project is needed: fabricator does its own IO and needs only dbsp-net's Core/Sql/Arrow/Persistence; if the
connector is ever wanted (their exactly-once Delta changelog), a build switch in dbsp-net (ProjectReference to
an engineered-wood source directory instead of the package) is a small upstream change in the same
organisation.

**Open:**
1. **CDC handoff with the capture job running.** The exact handoff needs `sp_cdc_scan` under the table lock,
   and the scan races the job (22903). Options: stop/start the job around the handoff (needs msdb rights),
   or, under the lock, wait until the capture watermark passes the log position of the lock instead of
   scanning (not built, not measured).
2. **The data-dependent first step after restore** (§5.2): ask dbsp-net's author what is read or rebuilt.
3. **In-process inside fabricator** (the bridge's load context, our payload, net11): not tried; the spike is
   a standalone process. docs/ivm/06 measured the assemblies together, not a circuit under the bridge.
4. **Shapes beyond join + GROUP BY**: outer joins, DISTINCT, MIN/MAX over updatable tables (they keep their
   input), NULL group keys (the MERGE needs `IS NOT DISTINCT FROM`-style matching; the spike's keys are
   NOT NULL), views without a key (a bag target needs counts, not upserts).
5. Mixed sources in one view (a CDC table joined to a temporal table) have two cursors with no common cut;
   each refresh is still `Q(A@lsn, B@t)`, consistent per source but not one instant across them (INFERRED).
6. Source DDL, CDC cleanup purging behind the cursor (the floor check is written, not run), and parallel
   compile (`TryCompileParallel`) were not exercised.
