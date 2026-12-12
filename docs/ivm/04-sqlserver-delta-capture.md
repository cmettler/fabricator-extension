# 04 — Capturing base-table deltas on SQL Server for IVM

> **Question.** How do we get exact Z-set deltas (rows with weight +1 / −1) for a window `(p1, p2]` from
> SQL Server tables, as input to openivm (which on DuckLake reads `table_insertions/deletions` between two
> snapshots and pins old states with `AT VERSION`, see `D:\repos\openivm\docs\ducklake.md`) or to dbsp-net
> (an `IInputConnector` with offsets, see `D:\repos\dbsp-net\docs\design-connectors.md:113-165`)? The user's
> idea: system-versioned temporal tables used like DuckLake snapshots, so that `AS OF t2` minus `AS OF t1`
> is the delta.
>
> **Short answer.** The idea works only with a *sealed* upper bound. A temporal row version is stamped
> with the **begin time** of its transaction, not its commit time. A transaction that began before `t2`
> and commits after a reader has consumed `t2` changes `AS OF t2` after the fact. This was MEASURED here,
> and the change was then lost in every window. With the bound
> `min(SYSUTCDATETIME(), oldest active user transaction begin) − margin` the windows were exact and
> every snapshot read stayed unchanged when read again (MEASURED). CDC, Change Tracking, rowversion
> (bounded by `MIN_ACTIVE_ROWVERSION()`) and ledger tables are all ordered by commit and were exact in the
> same race without any extra bound (MEASURED).

## Evidence legend

| tag | meaning |
|---|---|
| **MEASURED** | run on 2026-12-12 against the local rig: container `mssql-fabricator`, *Microsoft SQL Server 2025 (RTM-CU10) 17.0.5035.5, Enterprise Developer Edition on Linux*, server clock = UTC. Everything was done in a fresh database `IvmProbe`. Afterwards CDC was disabled, the database and the probe login were dropped, and the rig was checked: the same 15 databases as before, no `cdc.*` job, no CDC-enabled database. fabricator probes ran the shared `build/release-v2/duckdb.exe` (0.2.18 / DuckDB v2.0.1) unchanged. |
| **READ** | read in fabricator / openivm / dbsp-net source or docs (file:line given) |
| **DOCUMENTED** | Microsoft documentation, **cited from memory, not fetched in this session**. The URLs are given so the claims can be checked |
| **INFERRED** | my reasoning, not measured |

---

## 1. What an IVM consumer needs from a source

Three properties, and they are what decide between the mechanisms below:

1. **A delta per window.** For `(p1, p2]`, a bag of rows with weights such that applying them to
   `D(p1)` gives `D(p2)`. A net delta is enough. Intermediate versions may cancel or be left out, because
   Z-set arithmetic consolidates them.
2. **Sealing.** Once a consumer has used position `p` (as an upper bound or as a snapshot), nothing may
   *later* appear at a position `≤ p`. Without sealing, a change that becomes visible afterwards at a
   position the consumer has already passed is never delivered. That is a silent and permanent drift of
   the view.
3. **Old states at the same positions** (openivm only). openivm's DuckLake path reads `T_old` with
   `AT VERSION <snapshot>` for the N-term telescoping rule (`ducklake.md`, "N-term telescoping join rule").
   Its standard 2^N−1 rule reads current base states, which must also be the state at exactly `p2`. So
   the positions of the delta and of the snapshot reads must be **one domain**. dbsp-net keeps the
   integrated state in its own traces and needs only the delta stream plus one exact initial snapshot
   (READ: `design-connectors.md:28-31,151-165`).

openivm met the sealing problem for its own native delta tables (write-time timestamps) by *serializing*
writers with refresh: a mutation gate is held for the whole writing transaction (READ:
`openivm/docs/internals/concurrency.md`, "Refresh cursor advance", "Locking"). For SQL Server the writers
are outside our process, so a gate is not available. Sealing has to come from the source.

---

## 2. System-versioned temporal tables (the user's idea)

### 2.1 What it yields

Every UPDATE or DELETE moves the old row version into the history table with a period `[vf, vt)`. The
current table holds the live version with `vt = 9999-12-31 23:59:59.9999999`. `FOR SYSTEM_TIME AS OF t`
returns the versions with `vf ≤ t < vt`. `BETWEEN a AND b` returns `vf ≤ b AND vt > a`, `FROM a TO b`
returns `vf < b AND vt > a`, `CONTAINED IN (a, b)` returns `vf ≥ a AND vt ≤ b`, and `ALL` returns
everything (DOCUMENTED,
https://learn.microsoft.com/sql/relational-databases/tables/querying-data-in-a-system-versioned-temporal-table).

- **Full replay or net, your choice.** Each version is an event pair: +1 at `vf` and −1 at `vt`. Reading
  all events in a window is a full replay. Reading only versions that cross a bound is the net delta.
- **Several updates of one row inside one transaction leave zero-length versions** (`vf = vt`). MEASURED:
  `UPDATE … id=4` twice in one transaction gave a history row `41 [45.8973488, 45.8973488)`. No `AS OF`
  sees it, and `CONTAINED IN` did not return it either (0 rows for a window that held two zero-length
  versions, MEASURED).
- **Separate transactions can share a stamp.** MEASURED: two autocommit statements in one batch (update
  id 2, delete id 3) both got `45.8891653`, and an insert and a delete of id 9 got `vf = vt = 45.8932646`.
  See §2.4d for why this matters.
- Before and after images are both there, with every column (LOB columns included), because the history
  row is a full copy. CDC does not keep LOB columns in an update's before image (§3).

### 2.2 The Z-set delta for `(t1, t2]`

Over current ∪ history, with `AS OF` meaning `vf ≤ t < vt`:

```
+1 :  t1 < vf ≤ t2  AND  vt > t2       -- version alive at t2, not at t1
−1 :  vf ≤ t1       AND  t1 < vt ≤ t2  -- version alive at t1, not at t2
```

Versions born and dead inside the window drop out, so this is exactly `D(t2) − D(t1)` before
consolidation. The current table always has `vt = max`, so it never contributes a −1. Writing the query per
table makes it index-friendly:

```sql
SELECT cols, +1 AS weight FROM dbo.t      WHERE vf > @t1 AND vf <= @t2                 -- needs an index on t(vf)
UNION ALL SELECT cols, +1 FROM dbo.t_hist WHERE vt > @t2 AND vf > @t1 AND vf <= @t2    -- history is clustered (vt, vf)
UNION ALL SELECT cols, -1 FROM dbo.t_hist WHERE vt > @t1 AND vt <= @t2 AND vf <= @t1
OPTION (RECOMPILE)
```

**MEASURED — the period form and the bag difference of two `AS OF` reads agree.** Two windows over a
5-row table with inserts, updates, deletes, insert-and-delete inside the window, two updates in one
transaction, and an update back to the original value:

- period predicates over `FOR SYSTEM_TIME ALL` (T-SQL),
- `AS OF t2` minus `AS OF t1` as a bag in T-SQL (`GROUP BY … HAVING SUM(m) <> 0`; **T-SQL has no
  `EXCEPT ALL`**),
- the same difference through fabricator:
  `SELECT … FROM iv.dbo.acct AT (TIMESTAMP => t2) EXCEPT ALL SELECT … AT (TIMESTAMP => t1)`, both
  directions.

All three gave the same rows (w1: `−(2,b,20) +(2,b,21) −(3,c,30) −(4,d,40) +(4,d,42) +(6,f,60)`). The one
expected difference: the period form also emits `−(5,e,50) +(5,e,50)` for an update chain 50→55→50, a pair
that cancels as a Z-set, while the bag difference drops it.

### 2.3 Which time is stamped — MEASURED

| probe | BEGIN TRAN (clock) | DML issued | COMMIT | `vf` of the new version |
|---|---|---|---|---|
| (a) BEGIN TRAN, first statement right after it, wait 2 s, UPDATE, wait 2 s, COMMIT | 14:59:22.0583323 | 14:59:24.059 | 14:59:26.062 | **14:59:22.0583323** |
| (c) BEGIN TRAN, *no data access*, wait 2 s, UPDATE, COMMIT | 14:59:26.0748115 | 14:59:28.0724 | — | **14:59:26.0748115** |
| (d) BEGIN TRAN, read the temporal table, wait 2 s, UPDATE | 14:59:28.0846869 | 14:59:30.0849 | — | **14:59:28.0846869** |

⇒ The period start is the time the transaction **began**. That is up to the transaction's whole duration
before the change is made and before it commits (DOCUMENTED as "the begin time of the transaction",
https://learn.microsoft.com/sql/relational-databases/tables/temporal-tables). The CDC mapping of the same
kind of transaction records `tran_begin_time` = its **first log record**, which is a different instant
(MEASURED in §2.4: 15:01:10.807 for CDC against 15:01:06.807 for temporal, same transaction).

### 2.4 The exactness question — MEASURED with three concurrent sessions

**Run 1.** Session A: `BEGIN TRAN`; wait 4 s; update one row in each of five tables (temporal `acct`, a
Change Tracking table, a rowversion table, a CDC table, an updatable ledger table); wait 10 s; `COMMIT`.
Session B: after 1.5 s, the same updates on other rows, autocommit. Reader R: takes bounds and reads
snapshots at R0, R1 (A begun but not written, B committed), R2 (A written, not committed) and R3 (A
committed). All times UTC, 2026-12-12:

| time | event |
|---|---|
| 15:01:06.8071711 | **A: BEGIN TRAN** (later `vf` of A's version = this exact value) |
| 15:01:06.8445356 | R0: `s1 = SYSUTCDATETIME()`; `AS OF s1` read live: id 5 = **50** |
| 15:01:08.3079168 | B: autocommit updates (temporal stamp 08.3079168; CT commit_ts 2; CDC commit 08.313) |
| 15:01:09.3500717 | R1: `s2`; DMV oldest active user transaction = session 59 (A), `transaction_begin_time` 06.803; `AS OF s2` read live: id 2 = 2222, id 5 = **50** |
| 15:01:10.8084443 | A: the five UPDATEs |
| 15:01:13.36 / 14.37 | R2: under locking READ COMMITTED, `AS OF s2` **blocked**: `1222 Lock request time out` (LOCK_TIMEOUT 1000), also on the rowversion table. Under SNAPSHOT isolation: id 5 = 50 |
| 15:01:20.8124965 | **A: committed** |
| 15:01:31.3949439 | R3: `s3`; `AS OF s2` read **again**: id 5 = **5000**; `AS OF s3`: id 5 = 5000 |

Consequences, all MEASURED:

- **`AS OF s2` changed after it was read** (50 → 5000). The window `(s1, s2]` read at R1 had no change
  for id 5. The window `(s2, s3]` read at R3 has none either, because both of its sides now show 5000.
  **A's change was lost.** Computed afterwards with the period predicates, `(s1,s2]` holds only B's change
  and `(s2,s3]` is empty.
- It is worse than "one window late". A's stamp `06.8071711` is **before s1** (`06.8445356`), so the
  change belongs to a window that ended *before* A had written anything. In that window `AS OF s1` had
  been read at R0 with id 5 = 50. Re-reading `AS OF s1` today gives 5000.
- **Locking does not save it.** A locking reader blocks only once A holds locks, here from 10.8 s. The
  hazard starts at `BEGIN TRAN` (06.8 s). Any reader between those two times reads without blocking and
  is later contradicted.
- **The same race in the other mechanisms was exact**:
  - Change Tracking: version at R1 and R2 = 2 (B). A got version **3**, and
    `sys.dm_tran_commit_table` shows commit_ts 3 at `15:01:20.807` = A's commit. So the window `(2, 3]`
    delivers A.
  - rowversion: B wrote `0x7D7`, A wrote `0x7D8`. At R2, `MIN_ACTIVE_ROWVERSION()` = `0x7D8` = A's
    uncommitted value, while `@@DBTS` was already `0x7D9`. A snapshot read of `rv > 0x7D6` at R2 returned
    only B's row. So a consumer that moves its cursor to `@@DBTS` skips A, and a consumer bounded by
    `MIN_ACTIVE_ROWVERSION()` does not.
  - CDC: B `__$start_lsn` `0x0000002D00000A780003`, A `0x0000002D00000CF00001` (A's `lsn_time_mapping`:
    begin 10.807, end 20.807). The capture watermark `fn_cdc_get_max_lsn()` was `…06C00001` at R1 (B not
    yet captured: the capture lag), `…0A780003` at R2 and `…0CF00001` at R3. Ordered by commit.
  - Ledger: B `transaction_ordinal` 2 (commit 08.3166667), A ordinal **3** (commit 20.8066667), block 0.
    Ordered by commit although A began first.

**(c) An `AS OF` state may never have existed — MEASURED.** Two temporal tables with a foreign key,
`line.hdr_id → hdr.id`. Session FA begins at 15:06:48.145. Session FB inserts and commits header 1 at
15:06:49.167. FA then inserts line 10 referencing it and commits at 15:06:51.150. `AS OF 15:06:48.645`
shows **one line and zero headers** (an orphan). In reality the header committed first. For IVM this is
not a correctness bug in itself (the view equals `Q(D AS OF t)` for a well-defined, sealed `t`), but the
snapshots are not transaction-consistent: an inner join drops the line for a while, and a constraint
that crosses rows can appear violated.

**(d) Clock granularity and ties — MEASURED.** 200 autocommit inserts in a loop got **191 distinct
stamps**, in steps of about 4.08 ms (4079 / 4078 / 4082 / 4083 / 4117 µs). `SYSUTCDATETIME()` advances in
the same steps. In **97** pairs, a *later* transaction got a stamp `≤` an *earlier* `SYSUTCDATETIME()`
reading. ⇒ Even without long transactions, a bound taken as plain `SYSUTCDATETIME()` is not sealed: a
transaction that begins in the same tick right after the read is stamped at or below the bound.

### 2.5 Making temporal windows exact — the sealed bound, MEASURED

```
bound = min( SYSUTCDATETIME(),
             min(transaction_begin_time) over sys.dm_tran_active_transactions
                 ⋈ sys.dm_tran_session_transactions  (is_user_transaction = 1, session_id <> @@SPID) )
        − margin
```

then read `AS OF bound` (or the period delta up to `bound`) in a **SNAPSHOT-isolation** transaction that
starts *after* the bound was computed.

Why this is sealed (INFERRED, then measured): every transaction with a begin time `≤ bound` had already
ended when the DMV was read, so its effects are final and visible to the snapshot. Every transaction that
begins later is stamped later than `now − margin`. The margin covers clock ticks and the DMV's `datetime`
rounding.

**Run 2** (MEASURED): A begins at 15:03:08.9746, updates id 1 at 11.97 and commits at 17.98. B commits
updates at 10.00 and 14.01 and an insert at 18.02. The reader opened 8 windows about every 1.7 s, using
both the sealed bound (`margin = 20 ms`) and a naive bound (`now`):

- the sealed bound **stopped at `08.9533333`** for windows k1…k5 (6 s, while A was open) and then jumped
  to `18.2495` (k6). All changes arrived in window k6. The sum of all window deltas equals
  `AS OF last − AS OF first`. **All 8 sealed snapshots read the same when read again afterwards**
  (0 differing rows).
- **5 of the 8 naive snapshots changed after the fact** (k1…k5: id 1 was 310 when read live, 311 when
  read again).

Note about run 2: the naive deltas happen to add up correctly *if each window is diffed against the stored
copy of the previous snapshot*. Run 1 shows that the approach that matters for openivm — reading
`AS OF old` again at refresh time — loses the change. Keeping a full copy of each source is exactly the
cost IVM wants to avoid.

Caveats on the bound, all MEASURED unless marked:

- **Permission.** Without `VIEW SERVER PERFORMANCE STATE` (SQL Server 2022+ naming; older: VIEW SERVER
  STATE), `sys.dm_tran_active_transactions` and `sys.dm_tran_session_transactions` fail with **Msg 300**.
  That is a loud failure, which is good. **`sys.dm_exec_sessions` is the trap:** for the same low-privilege
  login it returned **0** sessions with open transactions while another session had one open. It is
  silently filtered to the caller's own session, so it must never be used for the bound.
- **The DMV time is not the stamp.** `transaction_begin_time` is `datetime` (3.33 ms steps) and was
  −4.2 ms, −1.6 ms and **+2.9 ms** away from the period stamp in three samples (06.803 / 06.8071711;
  08.973 / 08.9746469; 18.637 / 18.6341381). The margin must be larger than that. Use ≥ 1 s: it costs
  nothing but freshness. A `BEGIN TRAN` with no data access is listed in the DMV (state 2, measured), so
  a transaction that has not written yet is not missed.
- `transaction_begin_time` is in the server's **local** time. On this rig local time = UTC. On a box with
  a different time zone (and daylight saving time) it must be converted (INFERRED).
- **Liveness.** One session left idle in an open transaction (an IDE, a BI tool with implicit
  transactions, an orphaned connection) stops IVM progress for as long as it stays open. The DMV is
  server-wide (other databases count too) (INFERRED). A sealed-bound reader should report its lag and
  the session that holds it back.
- **Locking readers block on writers** (1222, measured). Read in SNAPSHOT isolation, which needs
  `ALLOW_SNAPSHOT_ISOLATION ON`. With a sealed bound, snapshot isolation is safe.

### 2.6 Cost — MEASURED (indicative: one box, one statement shape)

**Write.** One `UPDATE` of all 200,000 rows (int key, int, `char(100)`), 3 runs:

| table kind | elapsed min/max ms | log KB | side storage after 1 load + 3 full updates |
|---|---|---|---|
| plain | 346 / 469 | 28,221 | — |
| rowversion column | 427 / 448 | 32,127 | +8 B/row |
| CDC (user transaction only) | 426 / 542 | 70,408 | change table **1.4 M rows, 406 MB**, written asynchronously by the capture job |
| Change Tracking | 892 / 1,227 | 58,411 | side table 800 k rows, 35 MB |
| **temporal** | **1,217 / 1,560** | 58,698 | history 600 k rows, **15 MB** (the default history table is PAGE-compressed, DOCUMENTED) |
| updatable ledger | 2,022 / 2,679 | 59,184 | history 600 k rows, 21 MB |

**Read**, 200 k-row temporal table, 10 rows changed in the window (`SET STATISTICS IO`):

| query | logical reads (current + history) |
|---|---|
| bag difference of two `AS OF` reads | 7,674 + 12 |
| period predicates over `FOR SYSTEM_TIME ALL`, no index on `vf` | 7,674 + 12 |
| same, index on `vf`, `OPTION (RECOMPILE)` | 3,685 + 7 (the −1 branch scans the current table: `vt` cannot be sought there) |
| **split per table (§2.2), index on `vf`, RECOMPILE** | **3 + 7** |
| one full `AS OF` read, for scale | 3,652 + 3 |

Through fabricator: `AT … EXCEPT ALL AT …` took **0.47–0.54 s**. The split period delta via
`fabricator_query` took **0.011–0.019 s**. The diff grows with the table size, the period delta with the
number of changes.

### 2.7 Prerequisites, schema changes, retention, availability

- **Columnstore (MEASURED 2026-12-13, [08](08-dbspnet-spike.md) §3):** CDC is refused on any table with a clustered
  columnstore index (35353, also with a nonclustered primary key); a temporal table with a clustered columnstore
  index works (it needs a primary key, nonclustered). For columnstore fact tables the temporal table is the source.

- **Prerequisites.** A PRIMARY KEY on the current table; two `datetime2` period columns (`HIDDEN` is
  optional); `SYSTEM_VERSIONING = ON`. Available in every edition since SQL Server 2016 (DOCUMENTED,
  https://learn.microsoft.com/sql/relational-databases/tables/temporal-table-considerations-and-limitations).
  Reading needs only SELECT. The sealed bound needs VIEW SERVER PERFORMANCE STATE (§2.5). The precision
  of the period columns sets the tick: with `datetime2(0)` the margin must be ≥ 1 s (INFERRED).
- **Schema change.** `ALTER TABLE … ADD note varchar(10) NULL` on a versioned table was applied to the
  history table too. `AS OF` an old time returned `note = NULL` (MEASURED). So every `AS OF` read uses the
  *current* schema, which keeps a diff consistent. Some ALTERs need `SYSTEM_VERSIONING = OFF`, and while it
  is off the history can be edited by hand, which breaks immutability (DOCUMENTED). A DROP COLUMN removes
  the history of that column (DOCUMENTED).
- **Retention.** `HISTORY_RETENTION_PERIOD` (SQL Server 2017+, Azure SQL) removes aged history rows in a
  background task (DOCUMENTED,
  https://learn.microsoft.com/sql/relational-databases/tables/manage-retention-of-historical-data-in-system-versioned-temporal-tables).
  Whether rows that are aged but not yet removed are filtered out is not settled here. Either way, a
  cursor older than the retention period gives an **incomplete `AS OF` with no error**. CDC raises 313
  for a cursor below its floor (mssql-cdc.md §2.1), and Change Tracking has
  `CHANGE_TRACKING_MIN_VALID_VERSION`. A temporal reader must compare its cursor with
  `sys.tables.history_retention_period` itself and fall back to a full recompute, as openivm does for
  expired DuckLake snapshots (READ: `ducklake.md`, "Source delta detection").
- **Writer conflicts.** A transaction that updates a row which another transaction changed after the
  first one began fails with **Msg 13535** ("transaction time was earlier than period start time")
  (DOCUMENTED). This is the begin-time stamping showing up for writers.

### 2.8 Ledger tables (the related variant)

An updatable ledger table (`WITH (SYSTEM_VERSIONING = ON, LEDGER = ON)`, SQL Server 2022+ / Azure SQL) has
a history table and a ledger view `<t>_Ledger` with one row per INSERT or DELETE (an update is DELETE old
+ INSERT new) and its `ledger_transaction_id`. Join it to `sys.database_ledger_transactions` for
`(block_id, transaction_ordinal, commit_time)`. That is **the Z-set shape directly, in commit order**
(MEASURED: ordinals 1, 2 (B), 3 (A) in block 0 although A began first. In this probe the ordinals within
the block had no gaps, so a reader can detect a gap and wait (INFERRED)). Caveats: the ledger
`transaction_id` itself is **not** the order (A 1348, B 1339, MEASURED). Use `(block_id,
transaction_ordinal)`. Whether a committed transaction is always visible in
`sys.database_ledger_transactions` before a higher ordinal is visible is **not measured**. Costs: the
slowest writer here (≈6× plain), history is append-only and cannot be cleaned up, and ledger cannot be
turned off again (DOCUMENTED,
https://learn.microsoft.com/sql/relational-databases/security/ledger/ledger-overview). It is a strong
option where an auditable ledger is wanted anyway, not as a capture mechanism of its own.

### 2.9 fabricator specifics for temporal tables

- **The AT clause is never pushed down** (READ: `src/catalog/fabricator_remote_select.cpp:1601`,
  `:2629`). Each `AT` reference is its own statement,
  `SELECT cols FROM t FOR SYSTEM_TIME AS OF @__at` with `@__at datetime2(7)` (READ:
  `dotnet/Fabricator.SqlServer/SqlServerBackend.cs:4523-4553`). MEASURED: `EXPLAIN` shows two
  `FABRICATOR_SCAN` under a local `HASH_JOIN ANTI` with `row_number()` windows (that is how DuckDB builds
  `EXCEPT ALL`). `sys.dm_exec_query_stats` shows the 8 AS OF statements of a 4-diff query and repeated
  per-reference schema probes (`… FOR SYSTEM_TIME AS OF @__at WHERE 1 = 0`). Pushing it down would not
  help much anyway: T-SQL has no `EXCEPT ALL`, and on Fabric the AS OF hint is statement-wide (§6).
- **Filters and dynamic join filters ARE pushed into an AS OF scan** (MEASURED):
  `WHERE id IN (…)` → `… FOR SYSTEM_TIME AS OF @__at WHERE [id] IN (@p0, @p1, @p2)` (13 logical reads).
  A hash join of 10 delta keys against `(SELECT * FROM t AT (…))` sent
  `… WHERE [id] IN (@p0 … @p9)` (34 logical reads instead of 3,655). ⇒ For openivm's N-term terms
  (`delta ⋈ T_old`), the `T_old` read is cheap when the delta is small.
- **`HIDDEN` period columns are not part of the catalog table** (MEASURED: `DESCRIBE iv.dbo.acct` shows
  `id, owner, bal, note`). The period delta must therefore go through `fabricator_query`. This works
  (MEASURED, §2.6) and returns the same rows as the T-SQL run.
- **⚠ DEFECT — `AT (TIMESTAMP => <TIMESTAMPTZ>)` is shifted by the client's UTC offset** (MEASURED,
  session `Europe/Berlin`, process time zone W. Europe):
  `AT (TIMESTAMP => TIMESTAMPTZ '2026-12-12 14:57:45.670451+00')` returned the state of one hour later
  (4 rows, sum 122). The same instant as `TIMESTAMP '… 14:57:45.670451'` returned 5 rows, sum 150.
  Cause (READ): `DateTime.Parse(at.Value)` turns an offset string into *local* time, and that value is
  sent as a zone-less `datetime2`, which SQL Server reads as UTC (temporal stamps are UTC). The Fabric
  branch formats the same parsed value. So a bound taken as `now()` or as any `TIMESTAMPTZ` is wrong by
  the offset, and silently. Fix: normalize to UTC
  (`DateTimeStyles.AdjustToUniversal | AssumeUniversal`) on both paths. Until then, take bounds from the
  server (`SYSUTCDATETIME()`), as mssql-cdc.md §21.1 already advises for CDC.
- **Precision.** A `datetime2(7)` read through the catalog arrives as `TIMESTAMP_NS`, and passing it back
  to `AT` kept all 7 digits (MEASURED: the windows matched T-SQL). A plain DuckDB `TIMESTAMP` (µs) cuts
  the last digit. A bound stored at µs while the deltas are computed in T-SQL at 100 ns can put a version
  stamped inside the cut-off 100 ns on the wrong side (INFERRED). Keep bounds as server `datetime2(7)`
  values, or use µs consistently on both sides.
- `AT` on a non-temporal table fails cleanly: `13544: Temporal FOR SYSTEM_TIME clause can only be used
  with system-versioned tables` (MEASURED). `AT (VERSION => …)` is refused
  (READ: `test/verify_time_travel.test`).

---

## 3. CDC — fabricator's existing reader

**What it yields.** A full replay in commit order: `__$start_lsn` is the **commit** LSN of the transaction
(DOCUMENTED,
https://learn.microsoft.com/sql/relational-databases/track-changes/about-change-data-capture-sql-server;
MEASURED in §2.4, A ordered after B). fabricator's `db.cdc.changes('dbo.t', …)` returns
`insert / delete / update_preimage / update_postimage` (the Delta CDF spellings) with a 21-byte
`_position` = `start_lsn ‖ seqval ‖ operation`, whose order as bytes is the change order
(READ: `docs/mssql-cdc.md` §2.4, §3.2–§3.3). Net changes are deliberately not offered (§1.7d). For IVM
that does not matter: a Z-set consolidates the replay itself.

**Z-set.** MEASURED through fabricator:

```sql
SELECT CASE WHEN _change_type IN ('insert','update_postimage') THEN 1 ELSE -1 END AS weight, id, bal, _position
FROM iv.cdc.changes('dbo.cdc_t', images := 'both')
-- update_preimage -1 (2,20) / update_postimage +1 (2,2000) / update_preimage -1 (3,30) / update_postimage +1 (3,3000)
```

`images := 'both'` is required: the default `'after'` has no −1 rows for updates.

**Exactness.**

- Windows are exact when the upper bound is `≤ fn_cdc_get_max_lsn()` (the capture watermark). The reader
  defaults to that (READ: §3.4, §16.2). Use `ending_position := cdc.max_position()`, not a row `LIMIT`. A
  limit can split a transaction, and a view refreshed in the middle of a transaction is fine for the
  arithmetic but shows a state that never existed (INFERRED).
- **⚠ The LOB trap breaks Z-sets.** In an update's before image, a `(max)` column that the update did not
  touch is **NULL** (READ: §1.5, §21.3; fabricator deliberately does not substitute a value). As a −1 row,
  that NULL does not cancel the earlier +1 row that had the real value, so the view drifts. The fix is
  exact and simple: if the column's bit in `_update_mask` is not set, the before value equals the after
  value, so copy it from the paired `update_postimage`. This should be done by a Z-set mode of the
  reader, not by every consumer.
- **⚠ The snapshot→stream handoff is at-least-once under a continuous capture job** (READ: §20.2:
  `sp_cdc_scan` cannot run while the job holds `sp_replcmds`, measured 0/150). Duplicates are harmless for
  an idempotent upsert sink, but **for Z-sets a duplicate is a wrong count**. Options: stop the capture
  job for the handoff (exactly-once, measured in §20.2), use Azure SQL DB (no agent), or a heartbeat
  handoff (INFERRED, not built): under the `TABLOCK, HOLDLOCK` lock, pin the snapshot, then commit one row
  into a small CDC-enabled heartbeat table, then release the lock. The heartbeat's commit LSN `H` is above
  every change in the snapshot and below every later change to the table, because those were blocked.
  Stream from `H` once `fn_cdc_get_max_lsn() ≥ H`. The lock is held for milliseconds, not for the capture
  lag.
- **CDC has no `AS OF`.** LSN positions cannot address base-table snapshots. `lsn_time_mapping` maps an
  LSN to the *commit* time, while temporal tables stamp the *begin* time, so the two domains cannot be
  aligned. ⇒ CDC fits dbsp-net (state lives in the engine). openivm's rules that read base tables at
  `p_old`/`p_new` would need snapshot reads pinned to LSNs, which only the handoff protocol provides, and
  doing that on every refresh is heavy (INFERRED).

**Cost.** Asynchronous capture with a latency of one polling interval (5 s, READ §1.8). The user
transaction wrote 2.5× the log of the plain table (MEASURED). The change table was 406 MB for 1.4 M rows
(MEASURED). Log truncation waits for capture. Default retention 3 days (cleanup job 4320 min, MEASURED
here too).

**Prerequisites.** `sysadmin` for `sp_cdc_enable_db`, `db_owner` for each table; no PK needed (READ
§1.7d). SQL Server Agent on box and MI. CDC is in Standard since 2016 SP1, and in Azure SQL DB on S3+ or
vCore (DOCUMENTED). Schema changes: a capture instance has a fixed column list; fabricator handles the
two-instance transition (READ §15.6, §19).

---

## 4. Change Tracking

**What it yields.** Net changes per key since a version: `CHANGETABLE(CHANGES t, @v)` →
`(pk, SYS_CHANGE_OPERATION I/U/D, SYS_CHANGE_VERSION, …)`. **Keys only, no values.** MEASURED from version
3: id 4 inserted then updated → `I` (the join to the current table gives 41); id 1 → `U` (current value
only); id 2 updated earlier and now deleted → `D` with no values.

**Exactness.** Versions follow commit order (MEASURED §2.4: A got version 3 after B's 2; commit table
commit_ts 3 = A's commit time). The documented consistent read is: in a SNAPSHOT transaction, read
`CHANGE_TRACKING_CURRENT_VERSION()`, check `CHANGE_TRACKING_MIN_VALID_VERSION(table) ≤ last`, read
`CHANGETABLE(CHANGES t, last)` joined to `t`, and keep only `SYS_CHANGE_VERSION ≤ current` (DOCUMENTED,
https://learn.microsoft.com/sql/relational-databases/track-changes/work-with-change-tracking-sql-server).

**Z-set.** A −1 needs the *old* values, which CT does not keep. The consumer must keep a keyed shadow copy
of every source table (or its own MV state keyed by the source PK): `I` → +1 new; `U` → −1 shadow, +1 new;
`D` → −1 shadow. That copy of the whole base table is the cost IVM normally avoids.

**Cost.** Synchronous side table: 2.6× elapsed for a full-table update, 800 k rows / 35 MB (MEASURED). A
PK is required. Readers need `VIEW CHANGE TRACKING` on the table. `CHANGE_TRACKING_CURRENT_VERSION()` worked
for a login with only SELECT (MEASURED).

---

## 5. rowversion

**What it yields.** The current row and a database-wide counter assigned **at write time**. No deletes, no
old values.

**Exactness.** Read `rv > @last AND rv < MIN_ACTIVE_ROWVERSION()`. MEASURED: while A was open after
writing, `MIN_ACTIVE_ROWVERSION()` = A's own uncommitted value, so A is held back until it commits, and
it worked for a login with only SELECT. `@@DBTS` as the bound is unsafe: it was past A's value while a
snapshot read could not see A (MEASURED, §2.4) (DOCUMENTED,
https://learn.microsoft.com/sql/t-sql/functions/min-active-rowversion-transact-sql).

**Z-set.** Like CT, a shadow copy is needed for −1 rows, and deletes need tombstones (a soft-delete
column or a trigger-written table).

**Cost.** The cheapest writer here (+0–25% elapsed, +14% log, 8 B/row, MEASURED). It is the right tool
for append-mostly tables with an idempotent sink. It is weak for Z-sets.

---

## 6. Fabric Warehouse time travel (`OPTION (FOR TIMESTAMP AS OF …)`) — NOT measured

- Fabric Warehouse has **no CDC, no Change Tracking, no system-versioned temporal tables, no ledger** (no
  `rowversion` either, DOCUMENTED from memory; CDC scope: mssql-cdc.md §0.1). The only built-in way to see
  the past is time travel: `OPTION (FOR TIMESTAMP AS OF 'yyyy-MM-ddTHH:mm:ss[.fff]')`, UTC, at most 3
  fractional digits (fabricator truncates; a 4th digit gives error 22440, READ: `SqlServerBackend.cs:4541`),
  **for the whole statement**, with about 30 days of retention (DOCUMENTED,
  https://learn.microsoft.com/fabric/data-warehouse/time-travel).
- **Can a diff of two AS OF reads be a delta?** Yes, as a bag difference, with conditions:
  1. One statement cannot read two different times, because the hint applies to the statement. And T-SQL
     has no `EXCEPT ALL`. So the diff must be done in DuckDB, as fabricator does today: each catalog table
     scan is its own server query with its own hint (READ: CLAUDE.md "Time travel"). That is **two full
     table scans plus their transfer per table per refresh**, billed in CU. Filter and join-filter pushdown
     still applies per scan (READ: the WHERE is rendered before the OPTION clause), so `T_old` reads for
     a small delta can be cheap, like §2.9.
  2. Sealing: Warehouse time travel resolves to committed table versions. I expect commit-time semantics
     like Delta, so a past time would not change after the fact (**INFERRED, not measured**). The open
     risk is how commit time relates to when a commit becomes visible. Until that is measured, keep a lag
     of seconds and do not trust `now`.
  3. The TIMESTAMPTZ defect of §2.9 applies to this path too (it shares the parse).
- **The cheaper path is probably OneLake, not T-SQL** (INFERRED, not built): Warehouse tables are published
  as Delta in OneLake. fabricator's Delta provider can read them at a version. A delta between two
  versions = rows of the added files as +1, rows of the removed files as −1 (plus deletion-vector changes
  if the Warehouse writes them, not checked). That is exact by version and reads only the touched files.
  `delta.changes` refuses tables without CDF (READ: `test/verify_delta_catalog_changes.test:170-182`), so
  this would be a new function.
- **Fabric SQL database** is a SQL Server engine. mssql-cdc.md §0.1 records that it supports CDC
  (user-stated, not measured). Temporal tables, CT and the DMV permission there are **not verified**. The
  cheap check needs no DDL: `SELECT SERVERPROPERTY('EngineEdition')`,
  `OBJECT_ID('sys.sp_cdc_enable_db')`, and a test table with `SYSTEM_VERSIONING` in a scratch schema.
- **Synapse dedicated pool**: no temporal tables, no CDC, no CT (DOCUMENTED from memory). Only full
  recompute or watermark columns that the application maintains.

---

## 7. For comparison: Delta CDF and DuckLake

| | position | Z-set rows | sealing | old state |
|---|---|---|---|---|
| **Delta CDF** (`cat.delta.changes('<schema.>t', starting_version := …, ending_version := …)`, READ `test/verify_delta_catalog_changes.test`) | commit version (atomic log entry) | `insert`/`delete`/`update_preimage`/`update_postimage` → ±1 directly | yes, by construction: a version is either committed or not | `AT (VERSION => v)` |
| **DuckLake** (`table_insertions`/`table_deletions`, READ `openivm/docs/ducklake.md`) | snapshot id (commit) | +1 / −1 directly | yes | `AT (VERSION => s)` |
| **SQL Server temporal** | `datetime2` UTC, **begin** time | period predicates ±1 | **only with the sealed bound** (§2.5) | `AT (TIMESTAMP => bound)` |

Both lakehouse formats are versioned *at commit*. That is why the "AS OF t2 minus AS OF t1" idea is exact
there and is not exact on temporal tables without a sealed bound.

---

## 8. Summary matrix

| | temporal (+sealed bound) | ledger | CDC | Change Tracking | rowversion | Fabric WH time travel |
|---|---|---|---|---|---|---|
| order | transaction begin | commit (ordinal) | commit LSN | commit version | write (bound by `MIN_ACTIVE_ROWVERSION`) | commit (INFERRED) |
| exact windows | **only with sealed bound** (MEASURED) | yes (1 race measured) | yes (MEASURED) | yes (MEASURED) | yes with `MIN_ACTIVE_ROWVERSION` (MEASURED) | INFERRED yes after a lag |
| −1 values | yes | yes | yes (`images := 'both'`, LOB fix needed) | **no** (shadow copy) | **no** + no deletes | yes (diff) |
| replay | full or net | full | full | net only | net only | net only |
| AS OF base reads | **yes** | via hidden columns (INFERRED) | no | no | no | yes |
| PK required | yes | no (INFERRED) | no | yes | no | no |
| delta read cost | O(changes) with index on `vf` | O(changes) | O(changes) | O(changes) + join | O(changes) | **2 full scans** |
| write cost (full update, measured) | 3.5× | 6× | 1.2× + async capture | 2.6× | 1.2× | n/a |
| retention | `HISTORY_RETENTION_PERIOD`, **silent** | none (forever) | 3 d default, 313 on stale | `MIN_VALID_VERSION` check | n/a | ~30 d |
| SQL Server box | ✔ (2016+) | ✔ (2022+) | ✔ + Agent | ✔ | ✔ | — |
| Azure SQL DB | ✔ | ✔ | ✔ S3+/vCore, scheduler | ✔ | ✔ | — |
| Azure SQL MI | ✔ | ✔ | ✔ + Agent | ✔ | ✔ | — |
| Fabric SQL database | unverified | unverified | claimed (mssql-cdc §0.1) | unverified | ✔ (INFERRED) | — |
| Fabric Warehouse | — | — | — | — | — | ✔ |
| Synapse dedicated | — | — | — | — | — | — |

(Availability rows: DOCUMENTED from memory unless marked.)

---

## 9. Recommendation for fabricator IVM

### 9.1 Which mechanism per engine

| engine | for dbsp-net (state in the engine) | for openivm (needs `T_old` / `T_new` at the window positions) |
|---|---|---|
| SQL Server box / MI | **CDC** (`cdc.changes`, `images := 'both'`, Z-set mode), offset = `_position`, exact initial handoff (§3) | **temporal + sealed bound**: delta *and* `AS OF` reads in one time domain; join-filter pushdown makes `T_old` reads cheap (§2.9) |
| Azure SQL DB | CDC; `sp_cdc_scan` likely allowed (no agent), so an exact handoff is possible (unmeasured) | temporal + sealed bound; the DMV permission model there is unverified |
| Fabric SQL database | verify first (§6) | verify first |
| Fabric Warehouse | Delta log diff over OneLake (to build), or `FOR TIMESTAMP AS OF` diff for small tables | same; `AT (TIMESTAMP => …)` already reads `T_old` |
| Lakehouse SQL endpoint / Delta | read the Delta table itself: `delta.changes` (CDF) | `AT (VERSION => …)` |
| Synapse dedicated | full recompute | full recompute |

Change Tracking and rowversion should be fallbacks only: Z-sets need a shadow copy for them.

### 9.2 Making windows exact

- **Temporal:** `bound = min(SYSUTCDATETIME(), oldest active user transaction begin) − margin` with
  margin ≥ 1 s. Read in SNAPSHOT isolation after computing the bound. Fail loudly when the DMV permission is
  missing (Msg 300). Never use `dm_exec_sessions`. Report the lag and the session holding it back. Refuse
  a cursor older than `history_retention_period` and fall back to a full recompute. The stored cursor is
  the bound itself, as a server `datetime2(7)` string.
- **CDC:** upper bound = `cdc.max_position()` (commit-boundary aligned), exclusive 21-byte cursor, exact
  handoff (job stopped, Azure SQL DB, or the heartbeat protocol), LOB before images filled from the after
  image when the mask bit is not set.
- **rowversion:** `(last, MIN_ACTIVE_ROWVERSION())`, exclusive.
- **CT:** the documented snapshot pattern plus `MIN_VALID_VERSION`.

### 9.3 How a refresh maps (base table, last applied position) → (delta rows, weight)

| source | stored position | delta query | weight |
|---|---|---|---|
| temporal | sealed `datetime2(7)` bound `b_prev` | §2.2 split query for `(b_prev, b_new]` via `fabricator_query`, `b_new` = new sealed bound | +1 / −1 from the branch |
| CDC | 21-byte `_position` (or 10-byte commit LSN) | `cdc.changes(t, starting_position := p_prev, ending_position := cdc.max_position(), images := 'both')` | `insert`, `update_postimage` +1; `delete`, `update_preimage` −1 (LOB-filled) |
| CT | CT version | `CHANGETABLE` ⋈ current ⋈ shadow, in a SNAPSHOT transaction | I +1; U −1 shadow / +1 new; D −1 shadow |
| rowversion | rv | `rv > last AND rv < MIN_ACTIVE_ROWVERSION()` ⋈ shadow | +1 new / −1 shadow (no deletes) |
| Delta CDF | version | `delta.changes(t, starting_version := v+1, ending_version := v_new)` | as CDC |
| DuckLake | snapshot id | `table_insertions` / `table_deletions` | +1 / −1 |

The new position is committed in the same transaction as the view update, as dbsp-net already plans
(`design-connectors.md:76-78`) and openivm does with its watermark.

### 9.4 Proposed fabricator work (nothing built)

1. **Fix the `AT` TIMESTAMPTZ shift** (§2.9) on both the box and the Fabric path. It is a silent
   wrong-time read today.
2. **`db.temporal.changes('dbo.t', starting_position := …, ending_position := …)`** returning
   `_weight` plus the source columns from the §2.2 split query. Also **`db.temporal.sealed_position()`**
   for the bound with margin, its permission check and lag report, and a retention guard. With these,
   hidden period columns no longer need to be exposed.
3. **A Z-set mode for `cdc.changes`** (for example `images := 'zset'`): adds `_weight` and fills LOB before
   images from the after image when the mask bit is unset. Plus the heartbeat handoff, so
   `include := 'snapshot+changes'` is exactly-once under a continuous capture job.
4. Keep `AT (TIMESTAMP => …)` precise to 100 ns (accept a `datetime2` string), so bounds round-trip.
5. For Fabric Warehouse: a version-diff change function over OneLake Delta logs (add/remove/DV), and a
   measurement of the time-travel semantics (§6.2), before anyone relies on time-travel diffs.

---

## 10. Open / not measured

- Fabric Warehouse: commit-time semantics of `FOR TIMESTAMP AS OF`, cost, whether DVs are used in the
  published Delta logs.
- Fabric SQL database: support for temporal tables, CT and CDC, and the DMV permission.
- Azure SQL DB: what `sys.dm_tran_active_transactions` shows and which permission it needs; `sp_cdc_scan`
  without an agent.
- Distributed or cross-database transactions and the sealed bound; clock steps backwards (NTP) and period
  stamps.
- Ledger: gap-free visibility of `transaction_ordinal`.
- The CDC heartbeat handoff (§3) is a design sketch.
- The cost numbers come from one machine and one statement shape.

## Appendix — probe scripts

The scripts are in the session scratchpad, folder `ivm`
(they hold the rig's test password, so they are not copied here; the scratchpad may be cleared):
`a.sql`/`b.sql`/`r.sql` (run 1), `a2.sql`/`b2.sql`/`r2.sql` (run 2, sealed vs naive bound),
`x.sql`/`y.sql`/`lp.sql` (DMV visibility and permissions), `fa.sql`/`fb.sql` (FK orphan), `bench.sql`
(write cost), `p1.sql`…`p6.sql` (fabricator probes). Sessions were started together from bash
(`sqlcmd … < a.sql & sqlcmd … < b.sql & sqlcmd … < r.sql`) and timed with `WAITFOR DELAY`. Every reported
time was read back from the server, not from client clocks.
