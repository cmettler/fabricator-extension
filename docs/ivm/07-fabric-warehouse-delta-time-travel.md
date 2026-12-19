# 07 — Fabric Warehouse tables as Delta on OneLake: time travel through fabricator (measured)

> **Claim under test** (made earlier without a measurement): *"Fabric Warehouse tables are also published to
> OneLake as Delta, so through fabricator's Delta provider both `AT (VERSION => n)` and `AT (TIMESTAMP => …)`
> work as time travel over warehouse changes."* The user doubted it: the Warehouse publishes its Delta logs
> asynchronously, warehouse changes used to map to Delta with limits, and row tracking was missing.
>
> **Short answer — the claim is wrong in two of its three parts.**
>
> 1. **fabricator's Delta provider cannot attach a Warehouse's OneLake `Tables` area at all** (MEASURED: all
>    three root spellings fail; READ: the OneLake root is resolved through the *Lakehouse* API only). Only
>    `fabricator_delta_scan(path)` reads a warehouse table, and only its latest *published* state, without `AT`.
> 2. **`AT (VERSION => n)` on the published log is exact.** Every warehouse transaction became exactly one Delta
>    version — a two-statement explicit transaction too, and three commits within 3 s did not coalesce. Read by
>    fabricator's Delta provider (from a byte-identical local copy of the log and data), version *n* equals the
>    warehouse's *n*-th committed state for all 9 versions (MEASURED).
> 3. **`AT (TIMESTAMP => t)` on the Delta side does NOT match the warehouse's time.** The published log has no
>    `commitInfo` and no in-commit timestamps, so a Delta commit's time is its log file's modification time =
>    the *publish* time, which came 2–28 s after the warehouse commit; publication runs on a ~30 s cycle. For
>    the same `t`, Delta and the warehouse's own time travel returned different states in 15 of 26 probes —
>    every probe taken just after a commit. This is permanent, not a transient lag (MEASURED).
>
> The Warehouse's **own** time travel (`wh.dbo.t AT (TIMESTAMP => …)` → `OPTION (FOR TIMESTAMP AS OF …)`) was
> exact in 25/25 probes, has commit-time semantics and was **sealed** (30 instants during and around a 33 s
> transaction read back exactly what a live reader saw at that instant). The TIMESTAMPTZ fix (`37f22d2`) works on
> both paths; the 0.2.18 control shows the one-hour error on both.

## Evidence legend

| tag | meaning |
|---|---|
| **MEASURED** | run on 2026-12-12 between 16:55 and 17:16 UTC against Microsoft Fabric, workspace `Test` (`6dede267-a842-49d0-9956-3dcc9f7cecef`), warehouse `Test Warehouse` (item `486cd767-9ea3-4e40-be6c-49824d91d841`; `@@VERSION` = *Microsoft Azure SQL Data Warehouse 12.0.2000.8, Dec 2 2026*; `engine_edition` 11; collation `Latin1_General_100_BIN2_UTF8`). Service principal from the `fabric_sp` azure secret. Client clock UTC+1; the server clock (`SYSUTCDATETIME()`) and the client's UTC clock agreed within ~40 ms. Only the tables `dbo.fx_whtt_a` and `dbo.fx_whtt_b` were created, and both were dropped (§10). |
| **READ** | read in fabricator / engineered-wood source (file:line given) or in the published `_delta_log` JSON |
| **DOCUMENTED** | Microsoft documentation **cited from memory, not fetched in this session**; URLs given so it can be checked |
| **INFERRED** | my reasoning, not measured |

Builds:

- **fixed**: `D:\repos\fx-v2-pick\build\release-v2\duckdb.exe` with its own managed payload. Its C++ part reports
  `fabricator_version() = 0.2.17` (C++ not rebuilt since), but the managed payload is from `37f22d2` and contains the
  fix: the string `AtTimestamp` occurs in its `Fabricator.Bridge.dll` and not in the 0.2.18 one (MEASURED, `grep -ac`).
  Its behaviour below matches the fix.
- **0.2.18**: the shared `D:\repos\fabricator-extension\build\release-v2` (only run, not rebuilt).

Scripts and raw outputs are in the session scratchpad, folder `whtt`
(`drive.sh`, `s0..s6.sql`, `poll_*.sql`, `run.log`, `run6.log`, `logdump.csv`, `mirror\`, `*_probes*.out`,
`b_*.sql/out`). A scratchpad can be cleared; the numbers that matter are copied here.

---

## 1. Attaching a Warehouse's OneLake area with the Delta provider — fails

> **Update 2026-12-12 — fixed on branch `feat/onelake-glob` (fabricator, not yet merged).** The `onelake://`
> root now works: `OneLakeGlob` serves patterns with more than one `*` (DuckDB's semantics, one listing per
> wildcard segment), and with a named secret discovery walks directories (`AdlsTableDiscovery`). Measured live
> on "Test Warehouse": `ATTACH 'onelake://<wsGuid>/<itemGuid>/Tables' (…, SECRET fabric_sp, schemas 'onelevel',
> READ_ONLY)` in 4 s, 84 tables, `dbo.Date` 5844 rows equal to `fabricator_delta_scan` both ways,
> `AT (VERSION => 0|1)` = 0 | 5844 rows. The section below is the state before the fix.

| ATTACH root (all with `TYPE fabricator, PROVIDER 'delta', SECRET fabric_sp`) | result (MEASURED) |
|---|---|
| `abfss://<wsGuid>@onelake.dfs.fabric.microsoft.com/<itemGuid>/Tables` | `catalog_schemas failed: … 404 … "errorCode":"ItemNotFound"` |
| `abfss://Test@onelake.dfs.fabric.microsoft.com/Test%20Warehouse.Warehouse/Tables` | `delta(onelake): lakehouse 'Test%20Warehouse.Warehouse' not found in the workspace via the Fabric API.` |
| `abfss://Test@onelake.dfs.fabric.microsoft.com/Test Warehouse.Warehouse/Tables` | same, `'Test Warehouse.Warehouse'` |
| (mixed) workspace name + item GUID | `400 FriendlyNameSupportDisabled` — OneLake wants both GUIDs or both names |

**Cause (READ):** `DeltaCatalog.OneLake()` (`dotnet/Fabricator.Delta/DeltaCatalog.cs:1555`) calls
`FabricLakehouse.Resolve` for every root containing `onelake.dfs.fabric.microsoft.com`
(`FabricLakehouse.cs:45`), which resolves the item with `Microsoft.Fabric.Api.Lakehouse.ItemsClient.GetLakehouse`
and lists tables through the OneLake Unity Catalog endpoint with catalog name `<name>.Lakehouse`
(`FabricLakehouse.cs:113-146`). A Warehouse item is not a Lakehouse, hence the 404.

**Workaround attempts (MEASURED):**

- A root over fabricator's own VFS, `onelake://<wsGuid>/<itemGuid>/Tables` (`schemas 'onelevel'`) or
  `…/Tables/dbo` (flat), is not treated as OneLake and attaches — but discovers nothing, and a by-name lookup
  fails with `No Delta table found (no commits in _delta_log/)`. The debug log shows why: the table file system
  lists `…/_delta_log/**` through `onelake glob` and gets **0 entries**; `onelake://` globbing handles a trailing
  `*` / `*.json` (3 files found) but not `**` and not a wildcard in a middle segment.
- `fabricator_delta_scan('abfss://<wsGuid>@onelake.dfs.fabric.microsoft.com/<itemGuid>/Tables/dbo/<t>')` works: it
  read the warehouse table's latest published state (inline deletion vectors and column mapping applied). It
  takes no version or timestamp (READ: `DeltaGlobalTableFunction.cs:35-48`, path only).
- Raw log access works: `glob`/`read_text`/`read_blob` over `onelake://<wsGuid>/<itemGuid>/Tables/dbo/<t>/_delta_log/*`
  (and over `abfss://…` through DuckDB's azure extension). `read_blob` reports `last_modified` at second resolution.

**Therefore the Delta-side measurements below (§6) were made on a local byte-identical copy** of the table
(all 9 `_delta_log/*.json` files and the 8 referenced data files, downloaded with `read_blob`, file modification
times set to OneLake's `Last-Modified`), attached with `PROVIDER 'delta', schemas 'onelevel'`. The deletion vectors
are inline (`storageType "i"`), so there were no DV files to copy. INFERRED: a direct OneLake read would see the
same bytes and the same (second-resolution) modification times, so the same answers — except for the live
"not yet published" case, which was measured live (§4.2).

Layout (MEASURED): `Tables/dbo/<table>/_delta_log/…`; data files at
`Tables/dbo/<table>/<metadata-id>/0/<warehouse-seq>/<uuid>.parquet` (relative `add.path`). A recursive `**` glob over
`abfss://` lists only the `_delta_log` files, not the data directories, although the data files are readable by path.

---

## 2. The history built on the warehouse (SQL attach)

Table `dbo.fx_whtt_a (id INT NOT NULL, v VARCHAR(20))` + `PRIMARY KEY NONCLUSTERED (id) NOT ENFORCED`. Single-statement
steps ran through `fabricator_exec('wh', '<T-SQL>')` (one autocommit transaction each); step 5 was a DuckDB explicit
transaction through the attach (`BEGIN; INSERT INTO wh.dbo.fx_whtt_a …; UPDATE wh.dbo.fx_whtt_a …; COMMIT`). Times
are `SYSUTCDATETIME()` read just before / just after; "stmt end" is `queryinsights.exec_requests_history.end_time`.

| state | statement | before (UTC) | after (UTC) | stmt end | state after commit (MEASURED) |
|---|---|---|---|---|---|
| S0 | CREATE TABLE (+ ADD CONSTRAINT) | 17:01:01.875 | 17:01:02.991 | 17:01:02.848 / .942 | empty |
| S1 | INSERT 1..5 `b1` | 17:01:54.379 | 17:02:24.553 | 17:02:24.502 (ran 30 s) | `1:b1,2:b1,3:b1,4:b1,5:b1` |
| S2 | INSERT 6..10 `b2` | 17:03:16.041 | 17:03:16.670 | 17:03:16.608 | + `6:b2 … 10:b2` |
| S3 | UPDATE v='u3' WHERE id IN (2,7) | 17:04:06.929 | 17:04:08.074 | 17:04:08.021 | `2:u3`, `7:u3` |
| S4 | DELETE WHERE id IN (3,8) | 17:04:57.817 | 17:04:58.321 | — | without 3, 8 |
| S5 | BEGIN; INSERT 11,12 `tx`; UPDATE id 5 → `tx5`; COMMIT | 17:05:47.941 | 17:05:51.074 | — | `…5:tx5…11:tx,12:tx` |
| S6 | INSERT 13 `c1` | 17:08:04.939 | 17:08:05.669 | — | + `13:c1` |
| S7 | INSERT 14 `c2` (right after S6) | — | 17:08:06.671 | — | + `14:c2` |
| S8 | UPDATE id 13 → `c3` (right after S7) | — | 17:08:07.873 | — | `13:c3` |

S6–S8 were a second run added to test coalescing: three commits within 3 s.

---

## 3. The Warehouse's own time travel (`wh.dbo.t AT (TIMESTAMP => …)`)

### 3.1 Every recorded instant (MEASURED, fixed build)

26 probes: for each commit the instant before, the instant after, and the midpoint to the next commit, plus one
instant before the table existed. Expected = the state that the live read after each step returned.

- **25/25 match, 1 expected error.** `before_i` → state *i−1*, `after_i` → state *i*, midpoints → state *i*.
- Before creation: `12515: The TIMESTAMP in the query (2026-12-12T17:01:01.873) is before the object was created.
  Specify a TIMESTAMP at or after the object creation time (2026-12-12T17:01:01.897).` The creation time equals the
  CREATE statement's `start_time` in query insights (`17:01:01.897050`).
- The two-statement transaction S5 is atomic in time travel: no instant showed the INSERT without the UPDATE.
- The 0.2.18 build gives the same 25/25 with plain `TIMESTAMP '…'` literals (MEASURED); its defect is only in the
  TIMESTAMPTZ forms (§7).
- Precision: an input `…01.874` appears in the server's message as `…01.873`, and `…58.321` as `…58.320`. INFERRED:
  Fabric evaluates `FOR TIMESTAMP AS OF` at SQL Server `datetime` precision (1/300 s), so instants within ~3 ms of a
  commit are not reliable. fabricator already truncates to milliseconds (READ: `SqlServerBackend.cs:4546-4547`).

### 3.2 Sealing: commit-time semantics, measured with a long transaction

Question from 04 §6: does `AS OF t` change after the fact (begin-time stamping), as it does for SQL Server temporal
tables? Test on `dbo.fx_whtt_b`: process A ran a DuckDB explicit transaction from 17:15:48.72 to 17:16:21.81 (INSERT,
15 s wait, UPDATE, 15 s wait, COMMIT); process B read `SYSUTCDATETIME()` and the table in one statement every ~1.6 s
(30 reads, 17:15:42 → 17:16:29). After the commit, every B instant was read again with `AT (TIMESTAMP => …)`.

**30/30 identical** (MEASURED): B saw the old state up to 17:16:21.103 and the new one from 17:16:22.714; time travel
returned exactly that at every instant, including the 25 instants inside the open transaction. So warehouse time travel
is stamped at **commit (visibility)**, not at begin or statement time, and a past instant did not change after the
fact — the property an IVM consumer needs (04 §1, "sealing"). INFERRED limit: shown for one writer and one reader;
not shown under many concurrent writers.

---

## 4. Publishing to OneLake: delay and granularity

### 4.1 Delay (MEASURED)

`_delta_log/*.json` was polled every ~2.5 s (`glob` over `onelake://`). "Published" = the file's `Last-Modified`
(second resolution); "seen" = first poll that listed it.

| Delta version | warehouse commit (after / stmt end) | log file Last-Modified | first seen (prev. poll → poll) | lag commit → publish |
|---|---|---|---|---|
| 0 (CREATE) | 17:01:02.85 | 17:01:**27** | 17:01:26.72 → 29.29 | ~24 s |
| 1 (INSERT) | 17:02:24.50 | 17:02:**27** | (before) → 17:02:27.10 | ~2.5 s |
| 2 (INSERT) | 17:03:16.61 | 17:03:**27** | 17:03:26.09 → 28.82 | ~10 s |
| 3 (UPDATE) | 17:04:08.02 | 17:04:**26** | 17:04:25.33 → 27.87 | ~18 s |
| 4 (DELETE) | 17:04:58.32 | 17:05:**26** | 17:05:25.47 → 28.02 | ~28 s |
| 5 (2-stmt txn) | 17:05:51.07 | 17:05:**56** | 17:05:55.31 → 58.84 | ~5 s |
| 6, 7, 8 | 17:08:05.67 / 06.67 / 07.87 | 17:08:**27** (all three) | 17:08:26.42 → 28.99 | 19–21 s |
| fx_whtt_b 0, 1 | 17:15:19 / 17:15:20 | 17:15:**27** (both) | — | ~7 s |
| fx_whtt_b 2 (33 s txn) | ~17:16:21.5 | 17:16:**26** | — | ~4.5 s |

All 12 publish instants fall on hh:mm:26–27 or hh:mm:56. INFERRED: the Warehouse publishes on a fixed ~30 s cycle, so
the lag is anything from ~2 s to ~30 s depending on where in the cycle the commit lands (max observed 27.7 s). This is
one sample on one warehouse on one day; a busier warehouse may differ (not measured).

### 4.2 Committed but not yet published — measured live

Right after S5 committed (17:05:51.07), the same session listed the log and read the OneLake table:
5 log files (v0–v4), and `fabricator_delta_scan(…)` returned **S4** (`…5:b1…`, no 11/12) while the warehouse already
returned **S5** (MEASURED). After publishing, the live `fabricator_delta_scan` returned exactly the warehouse's current
state (`…13:c3,14:c2`, MEASURED before the drop).

### 4.3 Granularity: one warehouse transaction = one Delta version (MEASURED)

- 9 warehouse transactions → 9 versions (v0–v8); 3 transactions on `fx_whtt_b` → 3 versions.
- The ALTER … ADD CONSTRAINT produced **no** version (the constraint is not in the Delta metadata).
- The two-statement transaction S5 → **one** version (v5: the INSERT's file and the UPDATE's file and DV in one commit).
  The 33 s transaction on `fx_whtt_b` → one version.
- Three commits within 3 s (S6–S8) were published **in the same second as three separate versions**, not coalesced.
  Versions appeared in commit order. INFERRED: coalescing was not observed; that it never happens is not proven.
- AT (VERSION => n) is therefore 1:1 with the warehouse's committed states (§6.1).

---

## 5. What the published log contains (READ from `_delta_log`, MEASURED by reading it)

```json
{"txn":{"appId":"424c3456-c3dc-e5f8-530f-135019cd5974","version":109823}}
{"protocol":{"minReaderVersion":3,"minWriterVersion":7,"readerFeatures":["columnMapping"],"writerFeatures":["columnMapping","invariants"]}}
{"metaData":{"id":"62D36E39-…","name":"fx_whtt_a", … "configuration":{"delta.columnMapping.mode":"name","delta.columnMapping.maxColumnId":"2"}}}
```

| question | answer |
|---|---|
| protocol | reader 3 / writer 7 |
| `columnMapping` | yes, mode `name` (physical names `col-<uuid>`) |
| `deletionVectors` | **yes, added to the protocol by the first UPDATE** (v3 carries a new `protocol` action with `deletionVectors` in reader and writer features). The table property `delta.enableDeletionVectors` is never set |
| `rowTracking` / `domainMetadata` | **no** — no row ids, no row commit versions |
| `changeDataFeed` | **no** — no `delta.enableChangeDataFeed`, no `_change_data` files |
| `inCommitTimestamps` | **no** |
| `commitInfo` | **absent in every commit** → no operation, no timestamp in the log |
| `txn` action | in every commit: one `appId` shared by all tables of this warehouse (also seen on an older table `arrownet_tt`), `version` = an increasing warehouse-wide sequence (109823, 109830, 109832, 109854, 109856, 109858, 109862, 109864, 109866) |
| statistics | `numRecords`, `tightBounds:false`, **empty `minValues`/`maxValues`**, `nullCount` only for the nullable column, plus a private `msFabricEx` block → no min/max data skipping possible on these files |
| file tags | `vorder:"true"`, `cell:"<n>"` |
| `remove` | no `deletionTimestamp`; `extendedFileMetadata:true` |
| `add.modificationTime` | the data file's write time ≈ the statement's time (seconds): e.g. S1's file 17:02:24, S5's two files 17:05:49 and 17:05:50 — **not** the commit or publish time, and absent from a DV-only commit |

How each DML kind is represented (MEASURED):

| warehouse change | Delta actions |
|---|---|
| INSERT | `add` of a new file |
| UPDATE of rows in multi-row files (S3) | per touched file `remove` + re-`add` of the **same path with an inline deletion vector**, plus `add` of a new file with the new row images (merge-on-read) |
| DELETE (S4) | `remove` + re-`add` of the same files with a larger inline DV (cardinality 1 → 2); nothing else |
| UPDATE of the only row of a file (S8) | `remove` of the whole file + `add` of a new file (copy-on-write) |
| 2-statement transaction (S5) | DV update on the old file + two new files, one commit |
| DROP TABLE | the `_delta_log` listing was empty at the first poll 0.1 s after the DROP, and a data file of the table returned 404 two minutes later — the Delta history disappears with the table |

How far back (READ / MEASURED where stated):

- No checkpoint and no `_last_checkpoint` in our 9-commit log, nor in 9 other tables of the warehouse listed read-only
  (each has 1–2 commits) — so the checkpoint interval was not observable.
- `arrownet_tt`'s commit files from 2026-07-01 are still there (MEASURED), so commit files are not deleted by age, at
  least on that table.
- `sys.databases.is_data_retention_enabled = true` (MEASURED). DOCUMENTED (from memory): warehouse time travel reaches
  back about 30 days (https://learn.microsoft.com/fabric/data-warehouse/time-travel). Whether the data files of old
  Delta versions are garbage-collected after that window (which would make an old `AT (VERSION => n)` fail even though
  its commit file exists) was **not measured**.

---

## 6. Delta time travel over the published log (fabricator's Delta provider, local byte-identical copy)

### 6.1 `AT (VERSION => n)` — exact (MEASURED, fixed and 0.2.18 alike)

`AT (VERSION => n)` returned state **S*n*** for n = 0…8, 9/9 (including the inline-DV versions and the copy-on-write
v8). `md.delta.snapshots('dbo.fx_whtt_a')`:

| version | timestamp | operation |
|---|---|---|
| 0 | 2026-12-12 17:01:27 | NULL |
| 1 | 17:02:27 | NULL |
| 2 | 17:03:27 | NULL |
| 3 | 17:04:26 | NULL |
| 4 | 17:05:26 | NULL |
| 5 | 17:05:56 | NULL |
| 6 | 17:08:27 | NULL |
| 7 | 17:08:27.001 | NULL |
| 8 | 17:08:27.002 | NULL |

The timestamps are the log files' modification times (= publish times, §4.1); ties are raised by 1 ms each, as
engineered-wood documents for commits without `commitInfo` or in-commit timestamps (READ:
`engineered-wood/src/EngineeredWood.DeltaLake.Table/DeltaTable.cs:2997-3002, 3049-3056`). `operation` is NULL because
there is no `commitInfo`.

### 6.2 `AT (TIMESTAMP => t)` — the same 26 instants as §3.1 (MEASURED, fixed build)

| instants | Delta result | warehouse result |
|---|---|---|
| before creation (17:01:01.874) | error `No commit found at or before the specified timestamp` | error 12515 — agree |
| just after CREATE (17:01:02.990) | **error** (v0 published 17:01:27) | empty table |
| every `before_i` (S1…S6) and the midpoints S1/S2/S3/S5 | same state as the warehouse | — 10 agree |
| every `after_i` (S1…S8), S4_mid, S6/S7/S8 mid and before | **the previous published state** (e.g. S4_after 17:04:58.321 → S3; S4_mid 17:05:23.130 → S3; S8_after → **S5**) | the new state — **15 differ** |

The rule (MEASURED in all 26 cases, INFERRED as a rule): **Delta at `t` = the state of the last commit *published* by
`t`.** It equals the warehouse at `t` only if no warehouse commit happened in the ~2–30 s before `t`. Because the publish
time is what the log records, the difference does not go away later: a Delta reader asking for `t = S4_after` gets S3
forever. Note also that S6, S7 and S8 can never be reached by any Delta timestamp between their commits (they all carry
17:08:27.00x).

---

## 7. The TIMESTAMPTZ fix, both paths (MEASURED)

Instant: S4_after = 17:04:58.321 UTC. Warehouse truth there: **S4**. Delta truth there (§6.2): **S3**. Client time
zone UTC+1.

| `AT (TIMESTAMP => …)` form | warehouse, fixed | warehouse, 0.2.18 | Delta copy, fixed | Delta copy, 0.2.18 |
|---|---|---|---|---|
| `TIMESTAMP '2026-12-12 17:04:58.321'` | S4 | S4 | S3 | **error** `No commit found …` (read as 16:04:58 UTC) |
| `TIMESTAMPTZ '2026-12-12 17:04:58.321+00'` | S4 | **error 12514** `The TIMESTAMP in the query (2026-12-12T18:04:58.320) is in the future` | S3 | S3 |
| `TIMESTAMPTZ '2026-12-12 18:04:58.321+01'` (same instant) | S4 | **error 12514**, same | S3 | S3 |
| `'2026-12-12 17:04:58.321'` (VARCHAR, no offset) | S4 | S4 | S3 | **error** `No commit found …` |
| `'2026-12-12 17:04:58.321+00'` (VARCHAR) | S4 | **error 12514**, same | S3 | S3 |

- Fixed build: every form names the same instant on both paths.
- 0.2.18, warehouse: a value with an offset was turned into the client's local time and sent one hour **later**
  (`18:04:58.320` in the server's message). Here that is in the future, so Fabric refuses it. INFERRED (READ: 0.2.18
  parsed with `DateTime.Parse`, see `37f22d2`'s message and `dotnet/Fabricator.Bridge/AtTimestamp.cs`): for an instant
  more than one hour old it would not fail but silently return the state one hour later.
- 0.2.18, Delta: a value **without** offset was read as local time, i.e. one hour **earlier**; here that is before the
  first commit, so it fails. For an older table it would silently return an older state (INFERRED, same source).

---

## 8. Change feed, row tracking, version diffs

- **No CDF.** `md.delta.changes('dbo.fx_whtt_a', starting_version := 0)` → `Change Data Feed is not enabled on this
  Delta table (delta.enableChangeDataFeed)…` (MEASURED). The warehouse writes no `_change_data` (READ, §5).
- **No row tracking**: no `rowTracking` feature, no `domainMetadata` (READ). An UPDATE appears as "row gone from old
  file (DV) + row in new file" with nothing that pairs them.
- **Version diffs work** (MEASURED on the copy):
  `AT (VERSION => 4) EXCEPT ALL AT (VERSION => 5)` = `{5:b1}`; the reverse = `{5:tx5, 11:tx, 12:tx}`.
  `v2 → v3`: deleted `{2:b1, 7:b2}`, inserted `{2:u3, 7:u3}`. That is an exact Z-set delta (−1 / +1) per version step,
  but it scans both versions fully.
- A cheaper log-based diff is possible in principle (INFERRED): +1 for the rows of files added in the step, −1 for rows
  newly covered by a DV (the DV grew on a re-added path), −1 for the live rows of files removed without re-add. All three
  shapes occur (§5). fabricator has no such function today (READ: 04 §9 item 5).
- The `txn` sequence is readable: `md.delta.get_transaction_version('dbo.fx_whtt_a', '424c3456-…')` → `109866`
  (MEASURED), the sequence of the latest published commit. Whether T-SQL exposes the same sequence (to map warehouse
  commits to Delta versions) was not measured.

---

## 9. Verdict for fabricator

> **Update 2026-12-18 — design 2 below is BUILT** ([09](09-table-function.md) §11.13): the OneLake attach works since
> fabricator 0.2.20, and `<cat>.delta.diff` gives the change between two versions without a change data feed; the IVM
> Delta source uses it when a table has no change data feed. Measured live on this warehouse: four runs (R, C, N, C),
> the target equal to the warehouse's own result after each.

**What can be promised today**

- Warehouse time travel through the **SQL attach**: `FROM wh.dbo.t AT (TIMESTAMP => ts)` is exact at commit granularity
  (to within the ~3 ms `datetime` rounding), commit-time stamped and sealed (§3) — with the fixed build for any
  TIMESTAMPTZ or offset-bearing value; with 0.2.18 only plain `TIMESTAMP` / offset-free strings are safe on a non-UTC
  client. `AT (VERSION => n)` stays refused on the warehouse (READ: `SqlServerBackend.cs:4534-4539`).
- `fabricator_delta_scan('abfss://<wsGuid>@onelake…/<itemGuid>/Tables/dbo/<t>')` reads a warehouse table's latest
  **published** state, which is 2–30 s behind the warehouse.

**What cannot be promised**

- "Through fabricator's Delta provider": the provider does not attach a Warehouse's OneLake area (§1). Neither
  `AT (VERSION => …)` nor `AT (TIMESTAMP => …)` is reachable on warehouse tables through fabricator today.
- Even once it attaches: `AT (TIMESTAMP => t)` on the Delta side is **publish-time travel**, not warehouse-time travel.
  It must never be used to line up with warehouse instants, with `FOR TIMESTAMP AS OF`, or with another catalog's
  `AT (TIMESTAMP => t)`; it disagrees in the 2–30 s after every commit, permanently (§6.2).
- No CDF, no row tracking, no `commitInfo` (so no operation names in `delta.snapshots`), no min/max statistics.

**What `AT (VERSION => n)` would give** once the attach works: an exact, ordered, sealed history — one version per
warehouse transaction, no coalescing observed, states identical to the warehouse's (§4.3, §6.1). How far back it reaches
is open (data-file retention, §5).

**For IVM (corrects 04 §6, which said "fabricator's Delta provider can read them at a version")**

- Two usable sources for a Fabric Warehouse table:
  1. **Warehouse time travel diff** over the SQL attach: `AT (TIMESTAMP => t1)` vs `AT (TIMESTAMP => t2)` in DuckDB
     (`EXCEPT ALL` both ways). Sealed (§3.2), works today, costs two scans per refresh in CU. Bound `t2` by the server's
     `SYSUTCDATETIME()` minus a few milliseconds of margin for the `datetime` rounding.
  2. **Delta version diff** over OneLake: positions are Delta versions, never timestamps. Exact and sealed per version
     (versions are immutable and published in commit order — observed, INFERRED in general), and readable without
     warehouse compute. It lags the warehouse by ≤ ~30 s, which only delays a refresh. Needs, in this order:
     (a) the Delta provider to accept a Warehouse item as a OneLake root (resolve the item type, and list tables without
     the Lakehouse API — whether the OneLake Unity Catalog endpoint serves warehouses was not measured; a DFS listing of
     `Tables/<schema>/` is the fallback);
     (b) a version-diff change function, since there is no CDF: log-based (added files, DV growth, removed files) for
     cost, or `EXCEPT ALL` between two versions as the simple first form (§8).
- Do not mix the two: a consumer that takes `t2` from the warehouse and reads Delta "as of `t2`" silently misses the
  commits of the last ~30 s **and never gets them**, if it then advances its cursor to `t2`.

---

## 10. Cleanup (MEASURED)

`DROP TABLE dbo.fx_whtt_a` (17:12:38.80) and `DROP TABLE dbo.fx_whtt_b` through `fabricator_exec`. Afterwards:
`sys.tables` and `sys.objects` have no `fx_whtt%` object; `glob` over both tables' `_delta_log/*` (onelake://) and
`**` (abfss://) returns 0; a data file path of `fx_whtt_a` returns 404. No database or workspace setting was changed;
no other table was written (other tables were only listed: their `_delta_log` file names, and `arrownet_tt`'s log was
read). The local copy of the test table stays in the scratchpad.

## 11. Open / not measured

- Publishing under load: many concurrent writers, large transactions; whether versions are ever coalesced or published
  out of commit order; whether the ~30 s cycle holds on other warehouses or capacities.
- Checkpoints and log/data retention for long histories; reach of `AT (VERSION => n)` after the warehouse's retention
  window.
- Whether the OneLake Unity Catalog endpoint lists Warehouse tables; whether a Lakehouse shortcut to a warehouse table
  would make it attachable with today's provider (INFERRED plausible, not tried — it would change the workspace).
- Whether T-SQL exposes the `txn.version` sequence, so warehouse commits and Delta versions can be joined without a diff.
- DOCUMENTED from memory only, not fetched: publishing can be paused with
  `ALTER DATABASE … SET DATA_LAKE_LOG_PUBLISHING = PAUSED` (https://learn.microsoft.com/fabric/data-warehouse/query-delta-lake-logs);
  while paused the OneLake history would not advance (INFERRED). Not tried, by rule.
