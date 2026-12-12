# openivm: source-grounded analysis, and what it would take to use it with fabricator

Analysed: `D:\repos\openivm`, branch `main`, head `7dfe65b6` (2026-12-12). Read only; nothing was built,
run or changed in openivm, ivm-bench or fabricator-extension.

- openivm's `duckdb` submodule is pinned to `8d78114` (DuckDB v2.0.1) but is not initialised. DuckDB
  source quoted here is read from fabricator's `duckdb` submodule, which is at the same commit
  (`duckdb@8d78114/...`).
- openivm's `third_party/lpts` submodule is empty locally. LPTS at the pinned commit `d3b87b90` was
  fetched into a scratch directory outside all repos to read it (`lpts@d3b87b90/...`).
- `fabricator/...` means `D:\repos\fabricator-extension` (branch `v2.0-cyanoptera`).

Every claim carries a tag:

- **[READ]**: seen in source at the cited lines.
- **[DOC]**: stated only in openivm's documentation.
- **[INF]**: inferred from the cited code, not run. Each [INF] that matters for a decision is listed
  in the open questions (section 10).

---

## 0. Summary

**How openivm works.**

- It is a SQL-to-SQL compiler inside DuckDB.
  - `CREATE MATERIALIZED VIEW` is parsed by a grammar extension and expanded into ordinary DuckDB DDL.
  - Each refresh plans a marker scan, `ComputeDelta(...)`. An optimizer rule replaces that scan with a
    delta plan (DBSP-style Z-sets with a signed `openivm_multiplicity` of +1/-1).
  - LPTS turns the delta plan back into SQL text.
  - The result is a SQL program that DuckDB executes: an INSERT into the MV's delta table, a
    MERGE/DELETE/INSERT/UPDATE upsert into the MV backing table, publication, watermarks and cleanup.
- **Changes come from exactly two hard-coded source kinds.**
  - **Native DuckDB tables:** an optimizer rule wraps every INSERT/DELETE/UPDATE/MERGE on a tracked
    table with a capture operator. The operator appends ±1 rows into `openivm_delta_<table>` through
    DuckDB's internal storage (`DataTable`, `LocalStorage`) in the writer's transaction.
  - **DuckLake tables:** openivm builds DuckLake's internal insertion/deletion change scans between two
    snapshot ids. To do so it compiles against DuckLake's C++ headers.
- **There is no abstraction for "where deltas come from" or "where the MV is stored".**
  - The source kind is the string `catalog_type` (`'duckdb'` or `'ducklake'`), tested in about 30
    places.
  - DuckLake is mentioned in 39 of 108 source files.
  - There are 48 sites that use native storage internals (`IsDuckCatalog`, `IsDuckTable`,
    `DuckTableEntry`, `DuckTransaction`, `LocalStorage`).

**What this means for fabricator.**

- **Fabricator tables are seen as base tables.** Our scans implement `get_table_entry`, so
  `CREATE MATERIALIZED VIEW ... FROM fab.dbo.t` very likely gets through creation.
- **Changes to them are never captured.**
  - The capture rule skips every non-`duckdb` catalog.
  - Writes from outside DuckDB are invisible by design.
  - Result: an incremental view over a fabricator table has an empty delta for ever. Refresh is then
    skipped (empty-delta skip, default on), and the view stays stale with no error.
  - FULL_REFRESH views, or `SET openivm_refresh_mode='full'`, do recompute.
- **An MV stored in a fabricator catalog fails today.**
  - openivm always creates a DuckDB `CREATE VIEW` in the MV's catalog, and fabricator refuses
    `CREATE VIEW`.
  - CREATE and refresh also disagree on where the internal tables of such a "third kind" of catalog
    live.
- **The realistic paths** (section 9):
  1. A change-feed backend in openivm, following the DuckLake pattern but going through SQL-visible
     table functions (fabricator's Delta CDF and SQL Server CDC).
  2. A cheap prototype that feeds openivm's own delta-table format from CDF/CDC before each refresh,
     with no openivm change.
  3. Publishing a native MV to fabricator through an `after` refresh hook.

---

## 1. Entry points

### 1.1 What the extension registers at load

All of this is in `openivm/src/openivm_extension.cpp` `LoadInternal`.

| Hook | What | Where |
|---|---|---|
| Parser override | Sets `AllowParserOverrideExtensionSetting = "fallback"` for the whole database. Statements openivm does not recognise go to DuckDB's own parser. | `:91-94` [READ] |
| PEG grammar | `RegisterMaterializedViewGrammar(instance)`. Adds CREATE / CREATE OR REPLACE / ALTER MATERIALIZED VIEW. | `:357` [READ]; rules described in `docs/internals/parser.md:3` [DOC] |
| Parser extensions | Two `MaterializedViewParserExtension`s, one for CREATE and one for ALTER. | `:358-363` [READ] |
| Planner extension | `post_bind_function = BindMaterializedViewLifecycle`. | `:364-366` [READ] |
| Optimizer extensions | `IncrementalRewriteRule` (refresh) and `RefreshInsertRule` (delta capture, DDL sync). Both run on every optimized plan. | `:367-368` [READ] |
| Table functions | `SourceWatermarkFunction`, `SourceColumnsFunction`, `CandidateValueKeyFunction`, `NegativeSignFunction`, `CreateDeltaFromDataFunction`, three `DropEntryFunction`s, `ComputeDelta(cat, schema, view[, mode])`, `openivm_compile_with_facts(view, facts_json)`. | `:370-398` [READ] |
| Pragmas | `refresh`, `refresh_options`, `refresh_cross_system`, `refresh_pipeline`, `refresh_cost`, `refresh_history`, `openivm_files`, `refresh_status`, `refresh_start_daemon`. | `:400-535` [READ] |
| Daemon | One background refresh thread per database, started at load unless `openivm_disable_daemon` is set. | `:537-541` [READ] |

`BindMaterializedViewLifecycle` (`openivm/src/core/parser.cpp:3406-3434`) does three things [READ]:

- It expands an internal transactional-DDL marker scan into the CREATE/ALTER lifecycle program.
- It rejects plain `CREATE OR REPLACE VIEW` and `ALTER VIEW` on an MV (`:3370-3402`).
- It routes every `LOGICAL_DROP` that has a drop executor (VIEW, TABLE, SCHEMA) through
  `BuildMaterializedViewDropProgram`.
  - The cheap exit for "this table feeds no MV" is taken only for native catalogs (`:3104-3112`).
  - So, inferred: with openivm loaded, `DROP TABLE fab.dbo.x` runs openivm's tracked-drop program
    (metadata reads, lease acquisition) even when no MV uses the table. [INF]

### 1.2 Syntax

From `openivm/README.md:90-103` [DOC]:

```sql
CREATE [OR REPLACE] MATERIALIZED VIEW [catalog.][schema.]name [REFRESH EVERY '<interval>'] AS <query>;
ALTER MATERIALIZED VIEW [catalog.][schema.]name SET REFRESH EVERY '<interval>';
ALTER MATERIALIZED VIEW [catalog.][schema.]name SET REFRESH MANUAL;
DROP MATERIALIZED VIEW [IF EXISTS] [catalog.][schema.]name [CASCADE];   -- alias of DROP VIEW
```

- `REFRESH EVERY` accepts minutes, hours or days, with a minimum of 1 minute
  (`docs/internals/parser.md:44-53`, `docs/refresh/automatic-refresh.md:19`). [DOC]
- `CREATE MATERIALIZED VIEW IF NOT EXISTS` is not supported (`docs/limitations.md:198`). [DOC]
- `openivm_input_dialect = 'spark'` translates Spark bodies, including `VERSION AS OF`, through LPTS
  before parsing (`docs/internals/parser.md:55-79`). [DOC]

### 1.3 Manual and automatic refresh

- **Manual:** `PRAGMA refresh('[cat.][schema.]view')`. [DOC] `README.md:194`
- **Automatic:** the daemon wakes every `openivm_daemon_wake_seconds` (default 30). It looks for views
  whose `refresh_interval` has elapsed since `MIN(last_update)` over their sources, and calls
  `PRAGMA refresh_options(...)` for them.
  - It only runs while a process has the database open with openivm loaded
    (`docs/refresh/automatic-refresh.md:33-46`, `docs/concurrency.md:68-87`). [DOC]
  - There are no table triggers: "OpenIVM may support trigger-based refresh in the future"
    (`README.md:82-84`). [DOC]
- **Cascades:** `openivm_cascade_refresh` takes `off`, `upstream`, `downstream` (default) or `both`.
  Dependency edges come from `openivm_delta_tables` (`docs/refresh/pipelines.md:25-45`). [DOC]
- **Hooks:** rows in `openivm_refresh_hooks(view_name, hook_sql, mode)` with mode `before`, `after`
  or `replace` (`docs/refresh_hooks.md:5-35`). [DOC]
  - An `after` hook that writes another database runs after commit and is retried until it succeeds,
    flagged by `pending_after_hook` (`:49-54`). [DOC]

### 1.4 How a refresh executes

`RefreshQuery`, `openivm/src/upsert/refresh.cpp:1703-1842` [READ]:

- **Autocommit:** takes the mutation gate and runs `RefreshViewsLocked` on a locked helper
  connection, which executes the compiled program itself. The pragma then returns
  `SELECT true AS Success` (`:1709-1722`).
  - The comment explains why: query-pragma expansion ends the caller's transaction early. A native
    refresh operator is a TODO.
- **Explicit transaction:** the pragma returns the whole refresh program as a SQL string, which DuckDB
  runs in the caller's transaction (`:1776-1841`).
- **Cross-system** (the view's catalog is not the current database, e.g. DuckLake): always the staged
  helper path (`:1769-1775`).
  - With separately placed metadata this is a three-commit protocol: interruption marker, MV data,
    then watermarks with the marker cleared (`:287-291`).

---

## 2. Metadata: what openivm creates, where, and who writes it

### 2.1 Control tables

The default location is schema `main` of the native view catalog. For DuckLake views it is the
native frontend's default database (`docs/internals/parser.md:121`,
`docs/internals/metadata-placement.md:1-40`). [DOC]

| Table | Content | Created / written by |
|---|---|---|
| `openivm_views` | One row per MV: internal key (`__openivm_mv_<hex cat>_<hex schema>_<hex name>_`, `docs/refresh_hooks.md:18-20`), SQL name, catalog, schema, stored SQL, refresh type, group columns, aux-state JSON, published query, interval, `refresh_in_progress`, collation. | CREATE program; refresh; schema evolution (`schema_evolution.cpp:603-647`, updated directly through `DataTable::Update` on the caller's storage). [READ/DOC] |
| `openivm_delta_tables` | One row per (view, source): `table_name` key, `last_update` watermark, `catalog_type` (`duckdb` or `ducklake`), `last_snapshot_id`, `last_refresh_ts`, `source_catalog`, `source_schema`, `source_table_id`, `delta_schema`, `delta_table_name`. | CREATE (`parser.cpp:2055-2137`); refresh watermark `UPDATE ... SET last_update=..., last_refresh_ts=...` (`parser_ddl.cpp:1016-1026`). [READ] Columns from `docs/internals/parser.md:189-207`. [DOC] |
| `openivm_mv_dependencies` | Populated only when experimental view matching is on (`docs/refresh/pipelines.md:39-41`). | Created at LOAD (`openivm_extension.cpp:340-343`). [READ/DOC] |
| `openivm_refresh_hooks` | User hook SQL. | User. [DOC] |
| `openivm_refresh_history`, `openivm_refresh_profile`, `openivm_match_log` | Cost model, profiling, matcher log. | Created at LOAD (`openivm_extension.cpp:340-343`). [READ] |
| `openivm_compiled_programs`, `openivm_compiled_statements` | Archive of executed SQL (opt-in). | Refresh. [DOC] |
| `openivm_refresh_leases` | Per-view lease when metadata lives in PostgreSQL. | Refresh. [DOC] `docs/internals/concurrency.md:102-106` |
| Metadata marker table | `(metadata_catalog, metadata_schema)` in `main` of each native data catalog. | CREATE, native catalogs only (`metadata_location.cpp:283-293`). [READ] |
| `openivm_source_delta_map` | `(source_schema, table_name) -> (delta_schema, delta_table_name)`, in `<source catalog>.main`. | CREATE, native sources only (`parser.cpp:2464-2470`, `refresh_metadata.cpp:1277-1300`). Removed by direct storage-level deletes (`refresh_metadata.cpp:1226-1275`). [READ] |

**Allowed metadata catalogs.** Only an attached native DuckDB database or a PostgreSQL database
(`TYPE postgres`). Anything else throws (`metadata_location.cpp:83-92`). [READ]

**Remote metadata writes.** For PostgreSQL, openivm avoids `INSERT OR REPLACE` and uses
DELETE + INSERT (`metadata_location.cpp:295-305`, `refresh_insert_rule.cpp:91-137`). [READ] This is
the only existing "write through a non-native catalog via SQL" path in openivm, and it covers metadata
only.

### 2.2 Per-view and per-source objects

From the CREATE program, `parser.cpp:2337-2523` [READ]:

| Object | Location | Notes |
|---|---|---|
| `openivm_data_<key>` | Internal catalog and schema of the MV, beside the view unless `openivm_internal_schema` is set (`parser.cpp:443-447`). | Backing table, made by CTAS of the normalised query. Includes hidden `openivm_*` helper columns (AVG/STDDEV decomposition, outer-join keys, counts). |
| `openivm_visible_<key>` | Same. | Published visible rows plus `openivm_ordinal`. CREATE TABLE AS at `:2352-2357`. |
| `openivm_delta_openivm_visible_<key>` | Same. | Signed changes of the visible output, consumed by chained views (`:2363-2367`). |
| `openivm_delta_<key>` | Same. | The MV's own delta, written by each refresh (`:2397-2399`). |
| `<view_name>` | The view's catalog and schema. | A **DuckDB SQL VIEW**: `CREATE VIEW qvn AS SELECT * EXCLUDE (openivm_ordinal) FROM openivm_visible_<key>` (`:2389-2391`). |
| unique index `openivm_data_<key>openivm_index` | Native MVs of type AGGREGATE_GROUP or AGGREGATE_HAVING only (`:2511-2523`). | Not created for DuckLake or other qualified non-native targets. |
| `openivm_delta_<source>` | **Beside the source, in the source's catalog** (`:2023-2046`, `:2431`, `:2456-2460`). | `create table if not exists <cat>.<schema>.openivm_delta_<t> as select *, 1::INTEGER as openivm_multiplicity, <utc now> as openivm_timestamp from <source> limit 0`. One per source, shared by all MVs that read it. Not created for DuckLake sources. |

Note on `parser.cpp:2024-2026` [READ]. A source whose catalog type is not `"duckdb"` is classed as an
"internal relation": its delta goes into the source's own schema, ignoring `openivm_internal_schema`.
For a DuckLake source no delta is made (`:2004-2006`). Any other catalog type falls through this
branch, so a fabricator source gets a delta table **inside the fabricator catalog**.

---

## 3. Delta capture

### 3.1 Native DuckDB tables: DML interception

**The rule.** `RefreshInsertRule` is an optimizer extension that runs on every plan
(`openivm/src/rules/refresh_insert_rule.cpp:530-822`) [READ]:

1. It walks from the root to the DML operator (`:725-739`).
2. `GetNativeDMLTable` (`:207-214`) returns null when the target is a maintenance table or
   `!table->catalog.IsDuckCatalog()`. Then nothing is captured (`:744-747`).
3. It looks up the source's delta table (`:748-751`), then wraps the DML input:

| DML | Capture | Lines |
|---|---|---|
| INSERT | `LogicalTransactionalDeltaCapture(INSERT)` around the insert's child; defaults resolved first. | `:754-760` |
| DELETE | Capture with the row-id column, around the delete's child. Preimages come either from the scan (when the input is a plain target scan, `CaptureScannedPreimages` at `:437-477`) or by row-id fetch. | `:762-777` |
| UPDATE | Capture with the update expressions and columns. For joins and values whose equality can hide identity, a postimage capture wraps the sink instead. | `:778-807` |
| MERGE INTO, ON CONFLICT, INSERT OR REPLACE | `LogicalTransactionalActionDeltaCapture` wraps each physical action op of `PhysicalMergeInto`. | `:808-814`; `transactional_delta_capture.cpp:1292-1331` |

It always adds an execution marker before the native sink (`:819-821`). It also handles
`CREATE OR REPLACE TABLE` of a tracked source (`:534-576`, native only), and ALTER of a tracked source
(`:579-708`): delta schema sync for ADD, DROP and RENAME COLUMN; rejection of `RENAME TABLE` and
`ALTER COLUMN TYPE`.

**The physical capture operator** (`openivm/src/rules/transactional_delta_capture.cpp`) [READ]:

- **Write path into the delta table:** it appends through `DataTable` optimistic collections and
  `OptimisticDataWriter`. At finalize it does `storage.LocalAppend` or `storage.LocalMerge` with
  `delta_table.Cast<DuckTableEntry>()` (`:153-227`). So the delta rows commit or roll back with the
  writer's transaction (`docs/internals/delta-tables.md:20-22`).
- **Preimages:** `base_table.GetStorage().Fetch(transaction, rows, column_ids, row_ids, ...)`, plus
  `transaction.GetLocalStorage().CanFetch(...)` for uncommitted rows (`:294-328`).
- **Row ids:** deduplicated as `row_t` (BIGINT) in sharded sets (`:330-369`).
- **Action capture:** expects `PhysicalUpdate`, `PhysicalDelete` or `PhysicalMergeInto` as children
  and casts to them (`:1301-1331`, `:1150-1170`).
- **Timestamp:** `openivm_timestamp = Timestamp::GetCurrentTimestamp()` (UTC) (`:167-169`).

**Semantics** (`docs/internals/delta-tables.md:24-29`) [DOC]:

- INSERT gives +1, DELETE gives -1, UPDATE gives -1 old and +1 new.
- MERGE and ON CONFLICT capture only the rows actually changed.
- "Writes through a DuckDB process without OpenIVM loaded are not captured."

**Reading the delta.** `CreateDeltaGetNode` (`openivm/src/delta/delta_helpers.cpp:458-594`) [READ]
replaces the base `LogicalGet` with a `LogicalGet` over the **delta table's own
`GetScanFunction`**:

- Columns are mapped by name.
- Virtual columns such as rowid are mapped to the multiplicity column.
- A table filter `openivm_timestamp >= last_update` is added.
- With `openivm_compact_deltas` (default true) a compaction step consolidates raw ±1 rows into a net
  Z-set (`:590-593`).

This read side does not depend on the delta table being native.

**Watermark.** `last_update := MAX(openivm_timestamp)+1µs` over the rows visible to the refresh, not
`now()` (`docs/internals/delta-tables.md:44-46`, `docs/internals/concurrency.md:41-66`). [DOC]

**Cleanup.** After refresh, delete delta rows older than the minimum `last_update` of all consumers
(`openivm/src/core/refresh_metadata.cpp:2159-2190`). [READ]

- If the delta table is in a different catalog than the metadata table, or outside the data
  transaction's catalog, the DELETE is **deferred** until after commit (`:2176-2187`).
- A failed deferred cleanup is reported, not fatal (`docs/internals/concurrency.md:89-93`). [DOC]

### 3.2 DuckLake: snapshot change scans

- **No source delta tables** (`docs/ducklake.md:179-182`). [DOC]
- **Detection** [READ]:
  - `catalog.GetCatalogType() == "ducklake"` (`delta_helpers.cpp:463-467`;
    `RefreshMetadata::IsDuckLakeCatalog`, `refresh_metadata.cpp:2202-2204`).
  - Scan function name `"ducklake_scan"` plus `function_info->Cast<DuckLakeFunctionInfo>()`
    (`parser_plan_helpers.cpp:1502-1516`).
  - Recorded as `catalog_type='ducklake'`, with `last_snapshot_id` and `source_table_id`
    (`parser.cpp:2078-2092`).
- **Delta** (`delta_helpers.cpp:298-418`) [READ]:
  1. Copy the source scan.
  2. Set `DuckLakeFunctionInfo.scan_type = SCAN_INSERTIONS` or `SCAN_DELETIONS`, and
     `start_snapshot = last_snapshot_id + 1`. The upper bound is the current scan's snapshot.
  3. Append constant multiplicity +1 or -1.
  4. UNION ALL, then compact.
  - LPTS recognises these scans and renders `ducklake_table_insertions(...)` /
    `ducklake_table_deletions(...)` (`lpts@d3b87b90/src/lpts_ast_builder.cpp:1289-1334`). [READ]
- **Expired snapshots** in the range cause one recompute and then resume (`docs/ducklake.md:226-229`).
  [DOC]
- **N-term telescoping join** (N terms instead of 2^N-1; `docs/ducklake.md:231-263`) [DOC]. Leaves
  after the delta leaf are pinned to their old snapshot by **mutating
  `DuckLakeFunctionInfo.snapshot.snapshot_id` in the bound scan** (`ducklake_join.cpp:288-301`) [READ].
  LPTS then renders `AT VERSION` for scans whose snapshot differs from the current one
  (`lpts_ast_builder.cpp:1300-1315`). [READ]
- **Empty-delta probing** through `ducklake_snapshots()` or `ducklake_table_insertions/deletions`
  (`docs/delta-skipping-rules.md:10-26`). [DOC]
- **Concurrency:** pin the current snapshot of every attached DuckLake catalog before compiling,
  verify after, and retry up to 3 times (`docs/concurrency.md:49-66`; `refresh.cpp:66`,
  `PinDuckLakeSources` / `RequireUnchangedSources` at `:84-155`). [DOC/READ]
- **Coupling:** openivm compiles against DuckLake's internal headers `storage/ducklake_scan.hpp` and
  `storage/ducklake_table_entry.hpp` (`delta_helpers.cpp:32-33`, `parser_plan_helpers.cpp:82-83`,
  `ducklake_join.cpp:15`, `topk.cpp:23`). [READ]
  - The include path is LPTS's vendored DuckLake (`openivm/CMakeLists.txt:11-12`). [READ]
  - Tests load DuckLake at a pinned git tag (`extension_config.cmake:17-30`). [READ]
  - Inferred: this is a C++ layout coupling across two separately built extension binaries. [INF]

### 3.3 DuckLake with PostgreSQL

Here PostgreSQL holds **openivm's control metadata**; it is not a data source.

- Setup: `ATTACH ... (TYPE postgres)` plus `SET openivm_metadata_catalog/_schema`
  (`docs/ducklake.md:96-118`, `docs/refresh/cross-system-refresh.md:9-51`). [DOC]
- Data stays in the lake. Refresh uses the three-step protocol, explicit transactions are rejected,
  and per-view leases come from PostgreSQL's server clock (`docs/internals/concurrency.md:95-106`,
  `docs/limitations.md:228-256`). [DOC]
- The integration test uses a **SQLite**-catalogued DuckLake (`ducklake:sqlite:`) plus PostgreSQL
  for metadata (`test/integration/test_remote_metadata.py:24,42`). [READ]
- No test or doc covers DuckLake whose own catalog is in PostgreSQL. Since openivm only talks to the
  attached `ducklake` catalog object, it should not depend on DuckLake's metadata backend. [INF]

### 3.4 Internal delta representation

- A Z-set: `openivm_multiplicity INTEGER` with +1 or -1 per physical row. A multiplicity above 1 is
  encoded as repeated rows (`CLAUDE.md:115`). [DOC]
- Joins multiply weights with a Möbius inclusion–exclusion sign, because "current base" scans read
  `R_now = R_old + ΔR` (`CLAUDE.md:84-90`). [DOC]
- `openivm_compact_deltas` consolidates raw rows into net weights before the upsert
  (`openivm_extension.cpp:133-134`). [READ]

---

## 4. Rewrite pipeline

### 4.1 At CREATE

`parser.cpp` and `parser_plan_helpers.cpp` do the following [READ/DOC]:

1. Plan the query and collect sources. A source is any `LogicalGet` whose `GetTable()` resolves,
   whatever the catalog (`parser_plan_helpers.cpp:1480-1500`). [READ]
2. Normalise the plan: DISTINCT becomes a grouped count; AVG and STDDEV are decomposed; outer-join key
   columns are added (`docs/internals/parser.md:32-42`). [DOC]
3. Classify into a `RefreshType`: AGGREGATE_GROUP, SIMPLE_AGGREGATE, SIMPLE_PROJECTION, FULL_REFRESH,
   AGGREGATE_HAVING, WINDOW_PARTITION, GROUP_RECOMPUTE, DISTINCT_INCREMENTAL, SEMI_ANTI_RECOMPUTE or
   COUNT_DISTINCT_INCREMENTAL (`docs/internals/parser.md:87-107`). [DOC]
4. Store the normalised SQL, which LPTS renders.
5. Emit the DDL program of section 2.2.

### 4.2 At refresh

1. `GenerateRefreshSQL` (`refresh_sql.cpp:753+`) plans
   `select * from ComputeDelta('<cat>','<schema>','<view>')` and optimises it
   (`refresh_sql.cpp:1814-1833`). [READ]
2. `IncrementalRewriteRule` sees the `ComputeDelta` leaf (`incremental_rewrite_rule.cpp:122-136`),
   loads and plans the stored view SQL, optimises it with some optimizers disabled, and compiles the
   delta plan per operator through `DeltaCompiler`. It then puts a `LogicalInsert` into
   `openivm_delta_<view>` on top (`:32-53`, `:255-277`). [READ]
   - Operators live in `src/delta/operators/*.cpp`: scan, filter, projection, aggregate, join (2,194
     lines), ducklake_join, delim_join, distinct, union, window, topk, unnest, cte, nonlocal,
     constant. Dispatch is in `dispatch.cpp`. [READ]
   - The project's own `CLAUDE.md:65-80` still names `src/rules/*.cpp` files that no longer exist.
     The docs lag the code.
3. **LPTS** serialises the finished delta plan to SQL text, also for the DuckDB dialect:
   `LogicalPlanToAst` → `AstToCteList` → `ToQuery` (`refresh_sql.cpp:2620-2658`). The text becomes
   the `INSERT INTO openivm_delta_<view> ...` statement of the program. [READ]
4. The **upsert** is SQL text produced by `src/upsert/refresh_compiler*.cpp` [READ]:
   - **Grouped aggregates:** `WITH refresh_cte ... MERGE INTO <data> v USING ...`
     (`refresh_compiler.cpp:2586`). The DuckLake target has a rowid-staging variant
     (`:2593-2610`).
   - **Projections:** counting consolidation. It deletes `|_net|` copies by
     `DELETE FROM <data> WHERE rowid IN (SELECT rowid ... ROW_NUMBER() OVER (... ORDER BY rowid))`
     and inserts copies with `generate_series` (`:2905-2952`).
   - **Group or window recompute:** DELETE the affected keys and re-INSERT them, with TEMP tables
     (`:2971-2972`).
5. **Publication** writes the visible diff into `openivm_visible_<key>` and
   `openivm_delta_openivm_visible_<key>`. Then come the watermark UPDATE and cleanup
   (`docs/internals/delta-tables.md:35-47`). [DOC]

### 4.3 Supported and unsupported operators

`README.md:121-143` [DOC] lists projection, filter, grouped and ungrouped aggregates (SUM, COUNT,
AVG, STDDEV/VARIANCE, MIN/MAX, LIST, BOOL_*, ARG_*), HAVING, inner/cross/left/right/full joins,
semi/anti and EXISTS, UNION ALL, DISTINCT, top-k, windows (partition recompute), CTEs and
decorrelated subqueries.

`docs/limitations.md` [DOC]:

- These fall back to FULL_REFRESH: unsupported aggregates (STRING_AGG, MEDIAN, quantiles, APPROX_*),
  GROUPING SETS without visible keys, non-deterministic functions, SAMPLE, POSITIONAL JOIN.
- At most 16 join tables for delta joins (`:64`).
- A view reading `rowid` is rejected at CREATE (`:204-211`).
- TEMP-table sources are rejected (`:213-217`).
- ALTER of a tracked source is limited (`:219-222`).

`docs/delta-skipping-rules.md` lists the empty-delta and key-domain skip rules with their status.
[DOC]

### 4.4 LPTS

LPTS is "LogicalPlanToString", CWI, MIT; its source is compiled into openivm
(`openivm/CMakeLists.txt:84-97`). [READ] openivm uses it:

- (a) to store the normalised view SQL;
- (b) to serialise every delta plan into SQL text that DuckDB re-parses and re-binds (`refresh_sql.cpp:2627`);
- (c) for non-DuckDB targets in compile-only mode.

**Dialects.** LPTS knows DUCKDB, POSTGRES, FELDERA, SPARK, HIVE, TRINO_PRESTO, SNOWFLAKE, BIGQUERY,
REDSHIFT and MYSQL_MARIADB. **There is no T-SQL** (`lpts@d3b87b90/src/include/sql_dialect.hpp:13-25`).
[READ]

**Compile-only.** `openivm_compile_with_facts(view, '{"target_dialect":...,"compile_only":true,...}')`
returns `meta_pre`, `data` and `meta_post` statements for an external executor
(`compile_facts.cpp:140-214`; `docs/spark.md:52-92`). [READ/DOC]

- openivm "does not run Spark, connect to a Spark cluster, or apply the compiled statements"
  (`docs/spark.md:5`). [DOC]
- The Spark executor is a separate project, `mdrakiburrahman/openivm-spark` (`docs/spark.md:3`).
  [DOC]

**How LPTS renders a scan** (`lpts@d3b87b90/src/lpts_ast_builder.cpp:1251-1385`) [READ]:

- If `get.GetTable()` resolves, it renders `catalog.<schema path>.table`, using
  `schema.GetSchemaPath()` (`:1337-1344`).
- Otherwise it renders a table-function call `name(args, named = value)` (`:1345-1408`).
- Only `ducklake_scan` gets special handling (change scans, AT VERSION).
- Consequence: a fabricator catalog scan is rendered as `fab.dbo.t`. That works because DuckDB
  re-binds it through our catalog. A pin set inside our bind data (an `AT` clause) would be lost in
  the rendering. [INF]

---

## 5. Catalog assumptions: the key question

### 5.1 Every native-only or DuckLake-only site that matters

| Site | Assumption | Effect on a fabricator **source** | Effect on an MV **in** fabricator |
|---|---|---|---|
| `refresh_insert_rule.cpp:207-214`, `:744-747` | Capture only for `catalog.IsDuckCatalog()` | **No capture**, silently | — |
| `refresh_insert_rule.cpp:537`, `:608` | CREATE OR REPLACE / ALTER lifecycle wrap only for native | No source lifecycle tracking | — |
| `transactional_delta_capture.cpp:153-227` | Delta append via `DataTable`, `LocalAppend`, `Cast<DuckTableEntry>` | Would throw if the capture gate were lifted and the delta were not native [INF] | — |
| `transactional_delta_capture.cpp:294-328`, `:330-369` | Preimage fetch via `DataTable::Fetch` by `row_t`; `LocalStorage::CanFetch` | Fabricator rowids are PK values or STRUCTs (SQL Server) or file+position (Delta); not fetchable this way [INF] | — |
| `transactional_delta_capture.cpp:1301-1331` | Child is `PhysicalUpdate` / `PhysicalMergeInto` | Fabricator plans its own physical DML (`fabricator_catalog.hpp:234-251`); the casts would be wrong [INF] | — |
| `parser.cpp:2024-2026`, `:2061` | Any catalog type other than `duckdb` and not DuckLake is an "internal relation" with `catalog_type='duckdb'` | A delta table **is created inside the fabricator catalog** by CTAS; no mapping row (`:2464-2470`) | — |
| `parser_create_mv_helpers.cpp:367-380` | Source delta DDL on a helper connection in autocommit; joins the caller's program inside BEGIN | Autocommit: separate transaction, fine. Explicit transaction: fabricator DDL plus native metadata writes in one transaction hit DuckDB's single-writer rule [INF] | — |
| `refresh.cpp:1113-1165` + `incremental_checker.cpp:296-317`, `:340-343` | Skip refresh when all deltas are empty; the full-refresh plan signature needs `IsDuckTable` sources | Incremental views over fabricator: **refresh skipped for ever**. FULL_REFRESH views recompute every time (signature is empty) | — |
| `delta_helpers.cpp:463-467`, `parser_plan_helpers.cpp:1502-1516`, `ducklake_join.cpp`, `topk.cpp:117-119`, ~30 `catalog_type` string compares | Exactly two source kinds; DuckLake via internal C++ types | No third kind to plug into without code | — |
| `refresh_locks.cpp:332-350`, `:413-425`, `:568-606` | Snapshot-race checks, source-delta cache and publication checks only for native | Skipped (graceful); no race detection for foreign sources | — |
| `sql_utils.cpp:1319-1324`, `parser_plan_helpers.cpp:713-735` | Row counts and PK proofs only for `IsDuckTable` | Graceful: no statistics, no top-k order proof | — |
| `parser.cpp:2389-2391` | User-facing **DuckDB `CREATE VIEW`** in the MV's catalog | — | **Fails**: fabricator refuses CREATE VIEW (`fabricator/src/catalog/fabricator_schema_entry.cpp:5014-5016`) [READ] |
| `parser.cpp:443-447` vs `refresh_sql.cpp:858-869`, `refresh.cpp:1089-1111` | CREATE puts internal tables in the view's catalog. Refresh relocates them to the physical default DB for "external, not DuckLake, not native" catalogs | — | **CREATE and refresh disagree** on where the backing tables are [INF; no test attaches a third catalog type] |
| `refresh_compiler.cpp:2905-2952` | Projection upsert deletes by `rowid` with `ORDER BY rowid` | — | Fabricator SQL Server tables made by CTAS have no rowid unless `hidden_rowid` or a PK; Delta has file+position. [INF] |
| `parser.cpp:2511-2523` | Unique group index only for native targets | — | Not emitted for fabricator, fine |
| `refresh.cpp:1709-1775`, `metadata_location.cpp:267-281` | Writes to two attached databases cannot commit together, so cross-system is staged | Feeder and refresh must be separate transactions | The data step would be one fabricator transaction; the staged protocol exists already (DuckLake) |
| `refresh_metadata.cpp:1226-1275`, `parser_create_mv_helpers.cpp:52-73`, `schema_evolution.cpp:603-647`, `refresh.cpp:1432-1471`, `parser_ddl.cpp:1475-1499` | Storage-level reads and writes of metadata and native deltas | Metadata stays native, unaffected. `refresh.cpp:1438-1442` returns "" for a non-DuckDB delta (conservative) | — |

### 5.2 The underlying DuckDB rule

A transaction may write only one attached database: "a single transaction can only write to a single
attached database" (`duckdb@8d78114/src/transaction/meta_transaction.cpp:259-283`). [READ] DuckDB
registers each statement's written catalogs (`client_context.cpp:437`). [READ] This rule shapes every
option in section 9.

### 5.3 (a) Base tables in a fabricator catalog

**Creation.** This very likely succeeds. [INF]

- Fabricator sets `get_table_entry` on both scan functions:
  `fabricator/src/catalog/fabricator_table_entry.cpp:1548`,
  `fabricator/src/fabricator/fabricator_file_scan.cpp:1214`. [READ]
- So `LogicalGet::GetTable()` resolves (`duckdb@8d78114/src/planner/operator/logical_get.cpp:78-83`),
  and the table is collected as a source.
- The catalog type is `"fabricator"` (`fabricator/src/include/catalog/fabricator_catalog.hpp:194`).
  [READ]
- openivm creates `fab.<schema>.openivm_delta_<t>` by CTAS (SQL Server table or Delta table) and
  records `catalog_type='duckdb'`.

**Maintenance.** It does not work.

- DML through DuckDB is not captured (`GetNativeDMLTable`). [READ]
- Writes by SQL Server applications, Spark or Fabric are invisible by design. [DOC]
- So the delta stays empty, and each refresh of an incremental view is skipped as "all delta tables
  empty" (`refresh.cpp:1135-1164`). The MV goes stale with no error. [INF from READ]
- Workarounds today: `SET openivm_refresh_mode='full'` (`refresh.cpp:1119-1121`), or a definition
  that classifies as FULL_REFRESH.

**Load side effects** for fabricator users even without an MV [READ/INF]:

- The global parser override is set to `fallback` (`openivm_extension.cpp:94`).
- Two optimizer rules walk every plan.
- `DROP TABLE` on any catalog goes through openivm's drop program (`parser.cpp:3104-3112`).
- One CREATE path queries `information_schema.tables` (`parser_create_mv_helpers.cpp:409-423`). That
  enumerates every attached catalog, which for fabricator materialises every table (known cost in
  fabricator's CLAUDE.md, "Lazy table-enumeration is INFEASIBLE").

### 5.4 (b) The MV stored in a fabricator catalog

Blocking today:

1. `CREATE VIEW <fab>.<schema>.<name>` is refused by fabricator. [READ]
2. The internal-table placement mismatch between CREATE and refresh for a third catalog type. [INF]
3. The projection upsert needs a usable `rowid` on `openivm_data_<key>`.
   - SQL Server: only with `hidden_rowid` (fabricator's DuckLake work) or a PK; CTAS tables have
     neither.
   - Delta: file+position rowid exists.
   - Aggregate upserts use MERGE INTO, which fabricator supports (rowid-lowered,
     `fabricator_catalog.hpp:247-251`). [READ]
4. TEMP tables and `generate_series` are DuckDB-local and fine.

What would carry over:

- The staged cross-catalog refresh protocol (intent, data, watermark) already exists for DuckLake
  targets (`refresh.cpp:287-291`, `docs/internals/concurrency.md:95-106`).
- The data step would be one fabricator transaction: SQL Server pinned connection, or Delta buffered
  transaction. [INF]

### 5.5 Is there an abstraction a new backend could implement?

**No.** [READ]

- "Where deltas come from" is decided inline: `if catalog type == "ducklake" -> DuckLake change scan,
  else -> physical delta table`. Examples: `delta_helpers.cpp:458-467`; the `catalog_type` branches in
  `refresh_sql.cpp:624,1301,1483,1933,2781`; `refresh.cpp:1539,1599`; `parser.cpp:2078-2092,2896`.
- "Where the MV is stored" is `target_is_ducklake` / `target_is_native` flags threaded through
  `parser.cpp`, `refresh_sql.cpp`, `refresh.cpp` and `published_view.cpp`.
- **How DuckLake was added**, as the precedent:
  - String detection of the catalog type and scan-function name.
  - Direct use of DuckLake's internal C++ types.
  - Extra metadata columns (`catalog_type`, `last_snapshot_id`, `source_table_id`).
  - A delta-node branch.
  - An N-term join rule that mutates the scan's bind info.
  - LPTS special cases for rendering.
  - Snapshot pin, verify and retry at refresh.
  - A staged cross-catalog protocol for DuckLake targets.
  - The result touches 39 of 108 source files.
  - A fabricator backend following this pattern would be a second diffuse integration, unless it is
    built as (or together with upstream into) a small provider interface.

---

## 6. Transactions and concurrency

- **One mutation gate per database** serialises tracked writes, refreshes, CREATE/DROP of MVs and
  ALTER of tracked tables. Ordinary reads never wait. An explicit transaction holds the gate from its
  first tracked write to commit (`docs/concurrency.md:34-47`, `docs/internals/concurrency.md:6-16,
  68-87`; `MutationGate` in `refresh_locks.cpp`). [DOC/READ]
  - The gate does not cover writers outside the process, or fabricator writes, which are not tracked.
- **Native refresh atomicity:** one transaction, so readers see before or after
  (`docs/concurrency.md:11`). [DOC]
- **Explicit transactions:** the refresh program runs in the caller's transaction and sees its
  uncommitted writes (`docs/internals/concurrency.md:18-36`). [DOC]
- **Cross-catalog** (DuckLake target, or separately placed metadata): three autocommit steps. A crash
  in between leaves an interruption marker, and the next refresh recomputes. These operations are
  rejected inside explicit transactions (`docs/internals/concurrency.md:95-106`,
  `docs/limitations.md:228-235`). [DOC]
- **Watermark race-safety:** `MAX(ts)+1µs`, not `now()` (`docs/internals/concurrency.md:41-66`).
  [DOC]
- **External sources (DuckLake):** pin the snapshot before compiling, verify after; retry up to 3
  times; the third failure is an error (`docs/concurrency.md:49-66`). [DOC]
- **Cascades:** `openivm_cascade_refresh` orders ancestors and descendants. A diamond refreshed node
  by node can recompute a shared child twice, once with stale inputs; `refresh_pipeline` avoids that
  (`docs/refresh/pipelines.md:25-45`). [DOC]
  - An explicit-transaction refresh cannot include a cross-catalog dependent view
    (`refresh.cpp:1800-1804`). [READ]
- **Known issues:** refresh planning disables optimizers at database scope, which can change
  concurrent plans (#89); a long transaction blocks tracked writers (#90) (`docs/concurrency.md:26-32`).
  [DOC]

---

## 7. Build, licence, size and activity

- **Type:** a C++ DuckDB extension built with `extension-ci-tools` (`Makefile:4-6`,
  `extension_config.cmake:4-7,35`). [READ]
  - Statically links ICU for tests; DuckLake comes from git for tests (`extension_config.cmake:9-30`).
    [READ]
  - Distributed as a community extension: `INSTALL openivm FROM community` (`README.md:16`). [DOC]
- **DuckDB pin:** submodule at `8d78114` (v2.0.1; `git ls-tree`). `OVERRIDE_GIT_DESCRIBE?=v2.0.1`
  (`Makefile:6`). CI uses DuckDB v2.0.1 and ci-tools `v2.0-cyanoptera`
  (`.github/workflows/MainDistributionPipeline.yml:14-30`). [READ]
  - `.gitmodules` says `branch = main`, which is not what is pinned.
- **Licence:** MIT (`README.md:9`). The `LICENSE` file is the DuckDB extension template's MIT text,
  "Copyright 2018-2025 Stichting DuckDB Foundation" (`LICENSE:1`). LPTS is the same. [READ] Who the
  intended copyright holder is should be confirmed.
- **Windows:** the stock distribution workflow, with no `exclude_archs` (`MainDistributionPipeline.yml`).
  "Integration tests run on all native platforms, including Windows" (`CMakeLists.txt:130`). The
  TPC-C benchmark tools are Unix-only (`:165-166`). [READ] So Windows builds are expected; not verified
  here.
- **Size:** 56,732 lines of C++ in `src/` (108 files), plus about 14,166 lines of LPTS `.cpp` compiled
  in. 167 sqllogictest files in `test/sql`. [READ]
- **Activity:**
  - 1,799 commits.
  - Visible history runs from 2026-03-05 to 2026-12-12, although the paper is from SIGMOD 2024, so the
    history was likely restarted or squashed.
  - 940 non-merge commits in the last 90 days; 419 in November 2026 alone.
  - 13 author names. `ila` (Ilaria Battiston, CWI) wrote about 92% of the non-merge commits. Others:
    Md Rakibur "Raki" Rahman (about 92 under several aliases; the openivm-spark and ivm-bench author),
    Anand Kumar Sankaran (16).
  - Very active and essentially single-maintainer. The README asks for production feedback and plans
    a bug-fix release by the end of 2026 (`README.md:9-10`). [READ/DOC]

---

## 8. ivm-bench

`D:\repos\ivm-bench` (66 commits) is a Docker-based harness that benchmarks IVM engines on a TPC-DI
dbt project, deliberately without dbt incremental models (`README.md:1-27`). [READ]

- Engines include Spark, DuckDB (full refresh over DuckLake), DuckDB-OpenIVM (DuckLake-backed MVs plus
  `PRAGMA refresh`, validated with EXCEPT ALL), Feldera, Spark-OpenIVM (the openivm-spark SQL
  extension) and Databricks Enzyme (`README.md:84-92`).
- "Add Fabric" (commit `bc2bac0`, 2026-07-07) means **Microsoft Fabric**. It adds two engines,
  `fabric-jvm-35` and `fabric-openivm-jvm-35`, which run dbt-fabricspark over Livy on Fabric Spark
  (runtime environment "35").
  - The openivm-spark JAR is uploaded into a Fabric Environment.
  - Raw TPC-DI Delta data is staged into a cache lakehouse on OneLake.
  - The openivm-spark state lives under `Files/_openivm`, using RocksDB
    (`src/containers/dbt-server/services/fabric.py:1-20`; compose files
    `docker/docker-compose.benchmark.fabric-*.yml`). [READ]
- It exercises openivm-**spark** on Fabric, not the DuckDB extension.

---

## 9. Implications for fabricator

The options are ordered from cheapest to most invasive. Effort is a rough person-time estimate.

### Option 0: use openivm as-is, full recompute only

- **What:** MVs over `fab.*` sources stored natively, with `SET GLOBAL openivm_refresh_mode='full'`
  or FULL_REFRESH-classified views. openivm then contributes scheduling (`REFRESH EVERY`), cascades,
  hooks and atomic publication.
- **openivm changes:** none.
- **Caveats:**
  - No incrementality.
  - A per-source delta table is still created inside SQL Server or Delta.
  - Forgetting the full mode gives silently stale views.
- **Effort:** none, but verify (section 10, Q1-Q2).

### Option 1: feeder prototype, no openivm change

- **What:** before `PRAGMA refresh`, a fabricator-side step converts Delta CDF or SQL Server CDC into
  the delta table openivm created in the source catalog (`fab.<schema>.openivm_delta_<t>`).
  - Columns: the source columns, plus `openivm_multiplicity` (insert +1, delete -1,
    update_preimage -1, update_postimage +1), plus `openivm_timestamp` = UTC now.
  - Then refresh runs the normal native pipeline: it reads that table through `fabricator_scan` with
    the timestamp filter (`delta_helpers.cpp:495-566`), and cleanup is deferred after commit
    (`refresh_metadata.cpp:2176-2187`).
  - The feeder keeps its own cursor (Delta version or CDC LSN).
- **Requirements and risks:**
  - The cleanup DELETE needs a rowid on the delta table: fine for Delta; SQL Server needs
    `hidden_rowid` or a PK.
  - Feed and refresh must be separate transactions (single-writer rule).
  - **Consistency:** the join and recompute terms read `R_now`. If a source changes between the feed
    and the refresh's scan, inclusion–exclusion double-counts and the error does not self-correct.
    [INF, by the Z-set algebra in `CLAUDE.md:84-90`] So sources must be quiescent during
    feed+refresh, or the feeder must verify after refresh and force `openivm_refresh_mode='full'` on
    a mismatch (the DuckLake verify-and-retry idea).
  - It relies on undocumented behaviour (`catalog_type='duckdb'` for foreign sources), so upstream may
    break it.
- **Effort:** a few days for a measured prototype (SQL plus perhaps a helper table function). Good to
  learn whether openivm's planner and LPTS cope with fabricator scans before investing more.

### Option 2: a fabricator change-feed backend in openivm, the proper route

- **What:** a third source kind modelled on DuckLake, but driven through **SQL-visible table
  functions**, not C++ type coupling.
  - At CREATE: register a fabricator source with no delta table, and a cursor column (generalise
    `last_snapshot_id` to an opaque version or LSN).
  - In `CreateDeltaGetNode`: emit a `LogicalGet` over a fabricator change function returning
    `(cols..., openivm_multiplicity)`. Fabricator already has `fabricator_delta_changes(catalog,
    'schema.table', from, to)` for Delta and `db.cdc.*` functions for SQL Server.
  - LPTS renders such table functions generically (`lpts_ast_builder.cpp:1345-1408`), so no LPTS
    special case is needed for the delta itself.
  - At refresh: record the source version before compiling, verify after, and retry or recompute on
    change (reusing the DuckLake pin logic in `refresh.cpp:84-155`); advance the cursor with the
    watermark.
  - Optional N-term joins: these need "rebind this scan at version X". Today it is done by mutating
    `DuckLakeFunctionInfo`; for fabricator Delta it would be `AT (VERSION => n)`, which LPTS does not
    emit for non-DuckLake scans.
  - SQL Server has no general "old state" scan except temporal tables, so inclusion–exclusion
    (2^N-1, current state only) stays the default there.
- **openivm changes:** touch roughly the DuckLake set of files. Better: introduce a small provider
  interface, keyed by catalog type, with operations `ListSources`, `CurrentVersion`, `ChangeScan(from,
  to)`, `PinScan(version)?` and `Verify`. DuckLake and fabricator would both implement it. This needs
  upstream agreement; otherwise we maintain a fork of a fast-moving single-maintainer codebase.
- **Fabricator changes:**
  - Stable change-function contracts per provider (column names identical to the table, change-type
    column, version/LSN bounds, an "unchanged" probe).
  - CDC must be enabled per SQL Server table (docs/mssql-cdc.md).
- **Effort:** several weeks in openivm (plus review), and about a week in fabricator.

### Option 3: MV stored in a fabricator catalog

- **What:** backing and published tables in SQL Server or Delta, maintained by openivm's MERGE,
  DELETE and INSERT through fabricator.
- **openivm changes:**
  - Treat `fabricator` targets like DuckLake targets (staged protocol, no index, one data transaction).
  - Fix the CREATE/refresh placement mismatch.
  - Allow the user-facing DuckDB view to live in a native catalog, apart from the backing tables.
- **Fabricator changes:**
  - Either support `CREATE VIEW`, which means persisting DuckDB view SQL in a side table, since SQL
    Server or Delta cannot hold it natively; or have openivm put the view elsewhere.
  - Guarantee a rowid on CTAS-created tables (`hidden_rowid` default for openivm tables).
- **Effort:** medium on both sides.
- **Cheaper alternative (3b):** keep the MV native and publish to fabricator with an `after` refresh
  hook that MERGEs `openivm_delta_openivm_visible_<key>` (signed visible changes) into a `fab.*`
  table.
  - Hooks writing another database run after commit with retry (`docs/refresh_hooks.md:49-54`).
  - The hook needs its own cursor (`openivm_timestamp`) and idempotent SQL.
  - No openivm change; days of work.

### Option 4: capture fabricator DML by interception. Not recommended.

- **Changes it would need:**
  - Lift the `IsDuckCatalog` gate.
  - Replace the `DataTable`/`LocalStorage` appender and the `row_t` preimage fetch with
    catalog-neutral ones.
  - Handle fabricator's own physical DML: its **plan-less DELETE/UPDATE shortcut runs one provider
    statement with no rows flowing through DuckDB** (`fabricator_catalog.hpp:236-246`), so a capture
    operator would see nothing.
- **Cost of the single-writer rule:** the delta would have to live in the same fabricator catalog and
  be written inside our transaction.
- **And it would still miss every writer outside DuckDB**, which is the normal case for SQL Server
  and lakehouse tables.

### Option 5: compile-only

- `openivm_compile_with_facts(..., '{"target_dialect":"duckdb","compile_only":true}')` returns the
  program for our own executor. This is the openivm-spark model.
- It suits an orchestrator (dbt-like) that runs feed, data and meta steps itself and wants explicit
  control.
- Without a T-SQL dialect in LPTS, a program cannot be emitted to run inside SQL Server. It still runs
  in DuckDB against fabricator catalogs, where fabricator's own pushdown applies.
- Effort is similar to Option 1, plus orchestration.

**Recommendation.** Measure Options 0 and 1 first: days, no upstream dependency. If incremental
maintenance over SQL Server and Delta sources is wanted for real, pursue Option 2 together with
upstream, as a provider interface rather than a second DuckLake-style integration. For "MV lands in
SQL Server or Delta", Option 3b is the cheap bridge.

---

## 10. Open questions (to measure, not guess)

1. Does `CREATE MATERIALIZED VIEW mv AS SELECT ... FROM fab.dbo.t` succeed end to end, including the
   delta CTAS in SQL Server and in Delta? Does `PRAGMA refresh` then silently skip it (section 5.3)?
2. With the feeder (Option 1), check three things: LPTS rendering of fabricator scans (nested schema
   paths, pushed filters), the deferred cleanup DELETE on a keyless SQL Server delta table, and
   `EXCEPT ALL` equality over a batch of mixed DML.
3. How large is the drift when a source changes between feed and refresh, and does a post-refresh
   version check catch it reliably?
4. Do openivm's global hooks (parser override `fallback`, two optimizer rules on every plan, DROP
   interception, `information_schema` scans) change behaviour or cost for fabricator workloads when
   both extensions are loaded?
5. Is the openivm maintainer open to a source/target provider interface? Is openivm-spark (Delta CDF
   on Fabric Spark) a closer collaborator for the Delta case?
6. Who holds the copyright on openivm's MIT licence (the template's DuckDB Foundation line)?
