# 05 — Fabricator integration points for incremental view maintenance

Scope: what fabricator (DuckDB extension, C++ host + C# bridge, branch `v2.0-cyanoptera`, HEAD `be6ebfc`
= v0.2.18, DuckDB submodule `duckdb/` at `8d78114e90a` = v2.0.1, ABI v103) already offers, and what is
missing, for two IVM directions:

1. **openivm** (`D:\repos\openivm`, C++ DuckDB extension) with fabricator catalogs as base-table sources
   and/or MV storage;
2. a **fabricator-native IVM** built on **dbsp-net** (`D:\repos\dbsp-net`, C# DBSP engine), fed with captured
   deltas, its output deltas MERGEd into a SQL Server or Delta target.

Other reports cover openivm, lpts, dbsp-net and SQL Server delta capture in depth; this one is fabricator's
side. Read only — nothing was built or run.

Confidence labels: **READ** = I read the code at the cited line; **DOCUMENTED** = stated in the repo's docs
(which record measurements), not re-checked in code; **INFERRED** = my conclusion from what I read, not
measured. Paths without a drive are relative to the fabricator repo root (identical in `D:\repos\fx-ivm`,
same commit). `duckdb/...` paths are the v2.0.1 submodule.

---

## 1. Syntax hooks in DuckDB v2.0.1

### 1.1 DuckDB 2.0.1 has no libpg_query any more — it is a PEG parser

- `duckdb/third_party/libpg_query` does not exist; the parser is `duckdb/src/parser/peg/` with `.gram`
  grammar files (READ).
- `CREATE MATERIALIZED VIEW` is **not** in the grammar: `create_view.gram:1` is
  `CreateViewStmt <- CreateSecure? CreateRecursive? 'VIEW' ...` (no MATERIALIZED). So the PEG match fails
  with a `ParserException` (READ).
- `REFRESH` is only an unreserved keyword (`grammar/keywords/unreserved_keyword.list:230`); there is no
  REFRESH statement, so `REFRESH MATERIALIZED VIEW x` also fails the PEG match (READ).
- `DROP MATERIALIZED VIEW` **does parse**: `drop.gram:31-32` (`TableOrView <- ... / MaterializedViewEntry`,
  `MaterializedViewEntry <- 'MATERIALIZED' 'VIEW'`), and its transform throws
  `NotImplementedException("Cannot drop MATERIALIZED VIEW yet")` (`peg/transformer/transform_drop.cpp:36-38`).
  ⚠ That is NOT a `ParserException`, so it is **not** handed to `parse_function` extensions (see 1.2) — a
  plain ParserExtension cannot claim `DROP MATERIALIZED VIEW`; only a GrammarExtension that replaces the
  transform (openivm does exactly that, `openivm/src/core/parser_parse.cpp:158`) or a parser_override can
  (READ).

### 1.2 ParserExtension in 2.0.1 (changed from 1.x)

`duckdb/src/include/duckdb/parser/parser_extension.hpp` (READ):

- `parse_function_t` is now **token-based**:
  `ParserExtensionParseResult (*)(ParserExtensionInfo *info, const vector<SimpleToken> &tokens)` (line 113),
  not the 1.x `const string &query`. The result reports `consumed_tokens` (>0 claim, 0 pass, <0 error)
  (lines 96-104). ⚠ No `ClientContext` is available at parse time.
- `plan_function_t` (line 130) gets `ClientContext&` and returns `ParserExtensionPlanResult` (lines
  117-128): a `TableFunction function`, `vector<Value> parameters`, `modified_databases`,
  `requires_valid_transaction`, `return_type`.
- `parser_override` (line 150, 167) replaces the whole parse, but is **skipped unless**
  `allow_parser_override_extension` is not `default` (`duckdb/src/parser/parser.cpp:262-264`,
  `src/main/parse_iterator.cpp:83-85`).
- Registration: `ParserExtension::Register(DBConfig&, ParserExtension)` →
  `ExtensionCallbackManager::Register` does `parser_extensions.push_back` (`src/main/extension_callback_manager.cpp:65-69, 245-247`)
  — i.e. **registration order = extension load order**.

Dispatch (`duckdb/src/parser/parser.cpp:293-367`, READ): the PEG parser peels one top-level statement at a
time; on a `ParserException` it calls `TryParseExtensionStatement`, which offers the **remaining tokens from
the start of the failed statement** to each extension's `parse_function` **in registration order**; the
first one with `consumed_tokens > 0` wins and becomes an `ExtensionStatement`. (The PEG matcher does not
advance the caller's iterator on failure — `peg_transformer_factory.cpp:51-91` — so the tail starts at
`CREATE`, READ.)

Plan: `Binder::Bind(ExtensionStatement&)` (`duckdb/src/planner/binder/statement/bind_extension.cpp:7-27`,
READ) calls `plan_function`, copies `modified_databases` / `requires_valid_transaction` / `return_type`
into the statement properties, then binds `function` with `parameters` as a **plain table-function scan**
(`BindTableFunction`). So the statement executes as that table function, inside the caller's transaction.
Setting `modified_databases` to the target catalog makes the one-writer rule and READ_ONLY attaches see the
write (READ, line 14).

### 1.3 Other 2.0.1 hooks relevant to MV DDL

| hook | API (READ) | use for IVM |
|---|---|---|
| **GrammarExtension** (new in 2.0) | `duckdb/src/include/duckdb/parser/grammar_extension.hpp`, `GrammarChange::AddRule/PrependChoice/SetTransformProcess/...` (`grammar_change.hpp`); active only when named in `SET active_grammar_extensions = [...]` (`src/main/settings/custom_settings.cpp:~1985-2010`, `src/main/parser_context.cpp:68-90`) | real grammar rules for `CREATE/ALTER/DROP MATERIALIZED VIEW`; openivm registers one called `"openivm"` (`openivm/src/core/parser_parse.cpp:151-185`) |
| **PlannerExtension** | `planner/planner_extension.hpp`: `pre_bind_function`, `post_bind_function`, `get_sql_value_function` | openivm replaces its placeholder `LogicalGet` with a bound "lifecycle program" in `post_bind` (`openivm/src/core/parser.cpp:3404-3418`) — runs the real DDL/DML in the caller's binder/transaction |
| **PRAGMA with a query function** | `PragmaFunction::PragmaCall(name, pragma_query_t, ...)` (`function/pragma_function.hpp:19,49`); `StatementPreprocessor::TryReparsePragma` reparses the returned SQL into **several statements that "run as one query in one transaction"**, refusing transaction statements among them (`src/planner/statement_preprocessor.cpp:22-61`) | a `PRAGMA x_refresh('mv')` that expands to `INSERT ...; MERGE ...; UPDATE state ...` executed atomically in the caller's transaction (openivm's `PRAGMA refresh` uses this) |
| **OptimizerExtension** | `optimizer/optimizer_extension.hpp`: `pre_optimize_function` / `optimize_function`, called in registration order (`src/optimizer/optimizer.cpp:597-610`) | plan rewrites (openivm registers two: `IncrementalRewriteRule`, `RefreshInsertRule`, `openivm/src/openivm_extension.cpp:368-369`) |
| **OperatorExtension** | `planner/operator_extension.hpp`: a `Bind` for statements + `LogicalExtensionOperator` deserialization | custom logical/physical operators; not needed |
| **Remote pushdown optimizer** (2.0) | `Catalog::Supports(RemoteCapability)` + `SupportsPushdown(...)` + `RemoteExecute(QueryNode)`; runs **on the parsed statement, pre-bind** (`src/optimizer/optimizer.cpp:216-227`); only when every referenced catalog resolves to ONE remote catalog (`src/optimizer/remote_pushdown_optimizer.cpp:210-211`) | how fabricator pushes whole SELECT/INSERT…SELECT/DELETE/UPDATE/MERGE to SQL Server (§7) |

### 1.4 What fabricator registers today (READ)

`src/fabricator_extension.cpp:683-731`: a StorageExtension (`TYPE fabricator`), COPY function, secrets,
settings, global functions, and **four OptimizerExtensions** — `RegisterFabricatorOptimizer`
(`src/fabricator_optimizer.cpp:254`, TopN/LIMIT pushdown into scans), `RegisterFabricatorInOutFinalizer`
(`src/catalog/fabricator_schema_entry.cpp:3792`), `RegisterFabricatorLateralOptimizer`
(`src/catalog/fabricator_lateral.cpp:1131`), `RegisterFabricatorSubtreePushdown`
(`src/catalog/fabricator_remote_select.cpp:2746`, pre- and post-optimize). Plus the catalog-level remote
pushdown (`FabricatorCatalog::Supports/SupportsPushdown/RemoteExecute`,
`src/catalog/fabricator_remote_select.cpp:2589-2700`).

**No ParserExtension, no PlannerExtension, no OperatorExtension, no GrammarExtension, no PRAGMA** is
registered (grep over `src/` for those names finds only the four optimizer registrations; READ). Plugins
(C#) have no SPI to register any of them — every parser/planner hook would be C++ in this repo (DOCUMENTED:
C++ owns registration, `CLAUDE.md` §Architecture; INFERRED that no managed path exists, none found).

### 1.5 Would openivm and a fabricator extension conflict on `CREATE MATERIALIZED VIEW`?

openivm is already ported to DuckDB 2.0.1 (its `duckdb` gitlink is `8d78114e90a`, same as ours; READ
`git ls-tree`). It registers (READ, `openivm/src/openivm_extension.cpp:357-369`,
`src/core/parser_parse.cpp:151-266`):

- a GrammarExtension `"openivm"` (CREATE/ALTER MATERIALIZED VIEW rules prepended to `Statement`, and a
  replacement transform for `MaterializedViewEntry` so `DROP MATERIALIZED VIEW` becomes a view drop), active
  when `active_grammar_extensions` contains `openivm` or `allow_parser_override_extension` is not default;
- a `parser_override` that only swaps in the openivm grammar (returns "not handled");
- two `parse_function`s (CREATE, ALTER) that re-parse the token tail with the standalone openivm grammar and
  claim any statement it accepts — this is the path taken with default settings.

Consequences (INFERRED from 1.2 + the above):

- With the openivm grammar active, the PEG parser matches `CREATE MATERIALIZED VIEW` itself; **no
  parse_function of ours would ever see it.**
- With default settings, both extensions' `parse_function`s are tried **in load order** and the first to
  claim wins silently. Because `parse_function` has **no ClientContext**, a fabricator handler cannot decide
  by target catalog type ("is `x` in a fabricator catalog?") whether to claim or defer; it can only decide
  syntactically. Two handlers of the same syntax therefore produce load-order-dependent behaviour.
- `REFRESH MATERIALIZED VIEW` is free (openivm uses `PRAGMA refresh('mv')`), `DROP MATERIALIZED VIEW` is not
  claimable by a parse_function at all (1.1).
- Recommendation: give a fabricator IVM **its own surface** — table functions / catalog-bound functions /
  a PRAGMA (`SELECT * FROM fabricator_ivm_create(...)`, `PRAGMA fabricator_ivm_refresh('mv')`) — and add
  sugar only with a syntax openivm does not accept (e.g. a distinguishing `WITH (engine 'dbsp')` clause or a
  separate keyword). A thin C++ ParserExtension can map syntax onto an **existing** registered table function:
  `plan_function` returns that `TableFunction` + parameters, so no new ABI entry is needed for the mapping
  itself (INFERRED).

---

## 2. Catalog side: DDL on fabricator catalogs

### 2.1 What each statement does today (READ, `src/catalog/fabricator_schema_entry.cpp`)

| statement | SQL Server provider | Delta provider |
|---|---|---|
| `CREATE TABLE` (4826-5006) | real DDL via provider; NOT NULL, PRIMARY KEY, UNIQUE (→ index groups), **literal** DEFAULTs, `PARTITIONED BY`/`SORTED BY` args, `WITH (...)` options JSON, GENERATED column misused as IDENTITY marker. ⚠ a **non-literal DEFAULT is silently dropped** unless the provider declares `strict_defaults` (4915-4930; only ewiceberg does) | same entry point; PK/UNIQUE/DEFAULT **ignored** — "Delta has no such constraints" (`dotnet/Fabricator.Delta/DeltaCatalog.cs:3853`) |
| `CREATE TABLE AS` | streaming bulk (SqlBulkCopy) or, if the query reads the same catalog, `Fabricator Remote Ctas` (one server INSERT…SELECT) (DOCUMENTED, `docs/sql-server-pushdown.md` C1/C2) | streaming write of parquet + one commit (DOCUMENTED) |
| `CREATE VIEW` (5014-5016) | **refused**: `"fabricator: CREATE VIEW is not supported (read-only catalog in Phase 1)"` (`ReadOnly`, 4822-4824) | same |
| `CREATE INDEX` / `SEQUENCE` / `FUNCTION` / `TYPE` / macros | refused (5007-5034) | same |
| `DROP` (5035-5045) | `DROP TABLE` only; anything else `NotImplementedException` | same |
| `ALTER` (5177-5442) | ALTER TABLE (rename, add/drop column, type, NOT NULL, literal default) + COMMENT ON | same set, provider-dependent |
| `INSERT … ON CONFLICT` | not supported — no unique constraint is advertised (README:66, 996-999, DOCUMENTED; `test/verify_merge_into.test:347-362`) | not supported (and Delta has no uniqueness) |

**Catalog-bound views** (`docs/macros-and-sqlgen-functions.md` §5, ABI v77, DOCUMENTED) are
**provider-declared** (`IProvider.CatalogViews`, `dotnet/Fabricator.Abstractions/IProvider.cs:120`): one
`CREATE VIEW` text per view, bound lazily into the catalog's schema; "nothing lets SQL create, alter or drop a
declared view" (§5.6). They are DuckDB views (bound by DuckDB, body anchored to the catalog), not SQL Server
views. A plugin provider could declare views computed at ATTACH, but not create them at runtime from SQL.

### 2.2 Can a fabricator catalog hold IVM metadata tables and the MV table?

**Yes for plain tables, with these constraints** (READ unless noted):

- **SQL Server types** — `MapArrowToSqlType` (`dotnet/Fabricator.SqlServer/SqlServerBackend.cs:6330-6395`):
  scalar types map (BIT, SMALLINT/TINYINT/INT/BIGINT, UBIGINT→DECIMAL(20,0), REAL/FLOAT, DECIMAL(p,s), DATE,
  TIME/DATETIME2/DATETIMEOFFSET, VARBINARY(MAX)); everything else falls to the text default. VARIANT →
  `sql_variant` (not on warehouses). Nested LIST/STRUCT/MAP have no native column type (INFERRED from the
  `default:` branch).
- ⚠ **Text defaults to `NVARCHAR(MAX)`/`VARCHAR(MAX)`**, which SQL Server cannot index, so a VARCHAR column in
  a PRIMARY KEY fails unless the table is created `WITH (varchar_length = n)` or under
  `SET mssql_default_varchar_length = n` (README:4317, 4416-4424, DOCUMENTED). Relevant for MV group keys
  and for a metadata table keyed by view name.
- **Row identity**: MERGE / UPDATE / DELETE need a rowid — on SQL Server a PRIMARY KEY, smallest unique index,
  or an IDENTITY column (compound keys become a STRUCT rowid); on Fabric Warehouse IDENTITY is preferred and
  PK/UNIQUE are `NOT ENFORCED` hints (DOCUMENTED, `CLAUDE.md` §Implementation status). Delta tables always have
  a **virtual, transient** rowid (`(fileOrdinal << 40) | position`, `docs/delta-transactions.md` §5), which is
  not stable across rewrites/OPTIMIZE (DOCUMENTED, `docs/rowid-concepts.md`).
- **Fabric Warehouse**: a best-effort statement that fails inside a transaction aborts it — never issue
  statements whose failure is swallowed (DOCUMENTED, `docs/warehouse-support.md` §6.5).
- An openivm-managed MV **cannot** live in a fabricator catalog as-is (INFERRED, see §Options B): openivm
  issues `CREATE VIEW` in the view's catalog (`openivm/src/core/parser.cpp:2202, 2389`,
  `src/core/published_view.cpp:108`), plus `INSERT OR REPLACE`/`ON CONFLICT` (16 occurrences) and
  `CREATE INDEX` (3) in `src/` (READ grep counts) — all refused by fabricator catalogs. openivm also restricts
  its metadata catalog to native DuckDB or `TYPE postgres` (`openivm/docs/internals/metadata-placement.md`,
  DOCUMENTED there).

---

## 3. Applying deltas to a target

### 3.1 MERGE INTO — how it is executed (READ, `src/catalog/fabricator_catalog.cpp` + `src/catalog/fabricator_merge_into.cpp`)

Two routes:

1. **Pushed as ONE T-SQL `MERGE`** (SQL Server, not warehouses): the remote pushdown optimizer hands the
   parsed `MergeQueryNode` to `FabricatorCatalog::RemoteExecute` → `SubstraitMerge`
   (`src/catalog/fabricator_remote_select.cpp:1074-…`, 2696). Gates read there: no `RETURNING`, **no `WITH`
   CTE** (`cte_map` must be empty), target is a base table with a **non-virtual** rowid (key), source has an
   alias distinct from the target, and every condition/value translates exactly (Substrait → T-SQL). It
   rewrites to a fixed `MERGE … ON <key> WHEN MATCHED AND op = 1 … op = 2 … NOT MATCHED AND op = 3` driven by
   one query that decides each row's action, so any number of DuckDB `WHEN` clauses works and a target row
   matched twice is refused as DuckDB refuses it (DOCUMENTED, `docs/sql-server-pushdown.md` "MERGE", M1).
   It runs on the transaction's pinned provider connection (the `fabricator_remote_dml` table function,
   `src/fabricator_extension.cpp:440-498`: `BeginWrite`, `RegisterDBModify`, CHANGED_ROWS). Declines listed in
   M2: RETURNING, untranslatable expressions, `THEN ERROR`, DEFAULT, triggers, IDENTITY in the INSERT list,
   constants-only source, external tables, warehouses. **The source must read only that SQL Server catalog**
   — a local table, another catalog or a table function (`cdc.changes`, `fabricator_scan(token)`) keeps the
   whole statement local (`SupportsPushdown(TableRef)` accepts only BASE_TABLE / JOIN / SUBQUERY /
   EMPTY_FROM / EXPRESSION_LIST, `fabricator_remote_select.cpp:2618-2630`).
2. **Lowered by DuckDB** (all providers): `FabricatorCatalog::PlanMergeInto` (`fabricator_merge_into.cpp:145-280`)
   reuses upstream `PhysicalMergeInto`, which joins source with a scan of the target and drives one
   fabricator DML operator per action as a manual sink: UPDATE/DELETE by rowid, INSERT via the bulk path.
   - **A rowid is required even for an insert-only MERGE** (159-163).
   - `RETURNING` requires capability `dml_returning` (149-151). ⚠ `CLAUDE.md` says "Not supported: MERGE …
     RETURNING" and `docs/delta-transactions.md` §4 says "RETURNING rejected"; **both are stale**: SQL Server
     declares `dml_returning` (non-warehouse, or warehouse with read-back; `SqlServerBackend.cs:3733`), Delta
     declares it (`DeltaCatalog.cs:1649`), ABI v98.
   - `force_buffered` (220-221): ≥2 UPDATE/DELETE actions on a **virtual-rowid** (Delta) table are fused into
     one commit (correctness: copy-on-write renumbers rows); `merge_single_commit` providers (ewiceberg only)
     get it for ≥2 writing actions.
   - `serialize_actions` (274-275): actions run one after another unless the provider declares
     `concurrent_merge_actions` (Delta does, `DeltaCatalog.cs:1652`; SQL Server does not — one pinned
     connection). Serialization buffers all but the first action (measured cost in the comment at 263-269).
   - On SQL Server the key path batches: UPDATE 500 rows per round trip (`SqlBatch`), DELETE 500 keys per
     statement, INSERT via `SqlBulkCopy` (DOCUMENTED, `docs/ducklake-catalog.md` §6).

### 3.2 INSERT / DELETE / UPDATE / bulk (DOCUMENTED, `docs/sql-server-pushdown.md`; READ for the planner entry points)

- **INSERT / CTAS / COPY** stream to the provider through `begin_bulk`/`push_batch`/`complete_bulk`
  (C# `BulkSession`, bounded channel; `CLAUDE.md` §Streaming bulk write). INSERT passes `CheckConstraints`.
  `BulkSession` is `internal` (`dotnet/Fabricator.Bridge/BulkSession.cs:20`) — not reachable from a plugin.
- **INSERT … SELECT** reading the same SQL Server catalog → one server statement (I1); otherwise bulk copy.
- **DELETE / UPDATE** whose WHERE (and SET) translate → one server statement (D1-D3, U1; `DELETE … USING` too);
  otherwise the plan-less shortcut for simple integer/decimal/bit/date predicates
  (`FabricatorCatalog::PlanDelete/PlanUpdate` → `TryPlanDeleteWhere/TryPlanUpdateWhere`,
  `src/catalog/fabricator_catalog.cpp:1031-1037, 1140-1146`), else rowid key path. **`UPDATE … FROM` is never
  pushed** (U2) — prefer MERGE for "add the delta to the stored aggregate".
- **Data-modifying CTE** `WITH moved AS (DELETE … RETURNING *) INSERT INTO … SELECT * FROM moved` within one
  SQL Server catalog → one `DELETE … OUTPUT … INTO` (R4). DuckDB does not take a MERGE as a CTE body.
- **RETURNING** comes from T-SQL `OUTPUT` (not on Fabric Warehouse, which reads back).

### 3.3 What a MERGE / UPDATE costs on Delta (DOCUMENTED, `docs/delta-transactions.md` §1, §4; README:960-1000, 5419)

- `deletion_vectors` defaults to **true**: DELETE writes deletion vectors; UPDATE is merge-on-read (DV on the
  old rows + a new file with post-images); `deletion_vectors=false` → copy-on-write (rewrites touched files).
- Autocommit: one Delta commit per action (unless fused as in 3.1). Explicit `BEGIN … COMMIT`: everything is
  buffered and **fused into one commit per table**; buffered DELETE/UPDATE need DVs (or copy-on-write in the
  same commit since 2026-10-26); UPDATE of rows inserted in the same transaction is refused; a statement error
  aborts the transaction.
- Every refresh adds files + DVs; the measured S3 read cost is dominated by **active file count** (~85 ms per
  active file vs ~10 ms per dead commit, `CLAUDE.md` §Build & test, S3 entry) — an MV refreshed often needs
  periodic `OPTIMIZE` (INFERRED from the measurement).
- CDF tables also write `_change_data` files on every DML (so a Delta MV can itself be a CDF source for
  downstream MVs).
- A fused merge reports `operation = 'TRANSACTION'` in history, not `MERGE`.

---

## 4. Delta sources already present: "changes of T between p1 and p2"

| source | function / mechanism | position type & bounds | notes |
|---|---|---|---|
| **SQL Server CDC** (box / Azure SQL only — not Fabric Warehouse, Lakehouse SQL endpoint, Synapse; `docs/mssql-cdc.md` §0.1, DOCUMENTED) | `db.cdc.changes('<schema>.<table>', starting_position := p1, ending_position := p2 [, images := 'both'] [, include := 'snapshot+changes'] …)` (README:1470-1700, DOCUMENTED; implemented in `dotnet/Fabricator.SqlServer/SqlServerCdc*.cs`) | `_position` BLOB(21) = `start_lsn‖seqval‖operation`, byte order = change order; start **exclusive**, end **inclusive**; also `starting/ending_timestamp` (inclusive) | `_change_type` uses Delta's spellings (`insert`/`update_preimage`/`update_postimage`/`delete`). Retention-floor and in-window DDL are refused loudly. Window end must be taken **before** the read (`SET VARIABLE e = (SELECT db.cdc.max_position())`); `getvariable()` is the only binding spelling (subqueries are refused as table-function args). Multi-table: `UNION ALL` + `ORDER BY _position` gives a correct total order, but a window can split a multi-table transaction (§6 of that doc). `include := 'snapshot+changes'` gives a **measured exactly-once initial snapshot → stream handoff** (§5: short `TABLOCK, HOLDLOCK`, `sp_cdc_scan`, `max_lsn`, a SNAPSHOT-isolation pin; needs `ALLOW_SNAPSHOT_ISOLATION ON`). Capture is asynchronous (one polling interval) and needs SQL Server Agent |
| **Delta CDF** | `<cat>.delta.changes('<schema.>table', starting_version := v1 [, ending_version := v2] | starting_timestamp/ending_timestamp)` (README:4995-5013; `DeltaReader.GetChanges/GetChangesBounded`, `dotnet/Fabricator.Delta/DeltaReader.cs:1959-2049`, READ) | Delta version (BIGINT), **both bounds inclusive**, ending omitted ⇒ latest; timestamps resolve to first-at-or-after / last-at-or-before | needs `change_data_feed true` (ATTACH) or the table property; streams lazily. Columns: table columns + `_change_type`, `_commit_version`, `_commit_timestamp`. Window end: `SELECT max(version) FROM cat.delta.snapshots('t')`. (The old `fabricator_delta_changes(...)` global is gone since ABI v70; `CLAUDE.md`'s "TIMESTAMP BOUNDS — AGREED, NOT BUILT" entry is stale — timestamp bounds exist.) Known file-level gap: a buffered append's change file carries NULL row-tracking ids (known-limitations 1.7, invisible from SQL) |
| **Delta time travel** | `FROM cat.s.t AT (VERSION => n)` / `AT (TIMESTAMP => ts)` (README:4995-4997) | version | lets a SQL-rewrite IVM read base tables **consistently at p2** (`T AT (VERSION => v2)`); snapshot diff via `EXCEPT ALL` of two AT reads also works but scans twice |
| **SQL Server temporal** | `AT (TIMESTAMP => ts)` → `FOR SYSTEM_TIME AS OF @__at` (box/Azure, system-versioned tables only) or `OPTION (FOR TIMESTAMP AS OF '…')` (Fabric Warehouse, any table, ms precision, UTC); `AT (VERSION => …)` refused (`SqlServerBackend.cs:4524-4553`, READ) | wall-clock time | no LSN-based AS OF exists. Changes between t1 and t2 can be read from the discovered **history table** (`ValidFrom`/`ValidTo` predicates push down) — INFERRED, nothing specific built. On Fabric Warehouse this (snapshot diff) is the **only** delta source |
| **SQL Server Change Tracking** | not supported (no `CHANGETABLE` anywhere in `dotnet/`, READ grep) | — | reachable only as raw SQL via `fabricator_query('db', 'SELECT … FROM CHANGETABLE(CHANGES …)')` (INFERRED) |
| **DuckLake with metadata in SQL Server** (`ATTACH 'ducklake:fabricator:<connstr>' AS lake (DATA_PATH …, META_HIDDEN_ROWID true)`, `docs/ducklake-catalog.md` §1, §6, DOCUMENTED) | DuckLake's own `ducklake_table_changes(lake, schema, table, s1, s2)` (used by `dotnet/Fabricator.Delta/DuckLakeDeltaSync.cs:1145-1180`, READ) | DuckLake snapshot id | works on box SQL Server and Fabric SQL database; refused on Fabric Warehouse (no enforced PK for DuckLake's conflict detection; `SqlServerDuckLakeGuard`). Concurrent writers measured (§7). `ducklake_delta_sync(..., change_data_feed := true)` mirrors DuckLake snapshots as Delta versions with CDF (README:590-615) |

Consistency of base-table reads (relevant for SQL-rewrite IVM such as openivm, not for stateful DBSP):

- SQL Server reads in a DuckDB transaction are **not** snapshot-consistent by default — each scan before the
  first write takes a pooled connection in its own implicit transaction (`docs/transactions.md` §5.2,
  DOCUMENTED, measured 3 → 4). Opt-in `read_isolation 'snapshot'` / `SET mssql_read_isolation` pins one
  SNAPSHOT transaction for the DuckDB transaction (§5.8; holds a connection + version store; on no-MARS
  engines reads are drained and serialized).
- Even with snapshot reads there is **no way to read a SQL Server table "as of LSN p2"**, so `ΔR ⋈ S` with S at
  "now" and ΔR bounded at p2 is not aligned (INFERRED). The CDC snapshot handoff solves the alignment for ONE
  table. A DBSP circuit that integrates every input itself does not need base-table reads at all.
- Delta can align exactly via `AT (VERSION => v2)`.

---

## 5. Hosting a C# IVM engine (dbsp-net) in fabricator

### 5.1 Extension points available to managed code

| point | contract (READ) | fit for IVM |
|---|---|---|
| **Provider / plugin SPI** | `IProvider` (`dotnet/Fabricator.Abstractions/IProvider.cs`): `Global{Scalar,InOut,Collector,Lateral,Table,Aggregate,SqlTable}Functions`, `GlobalMacros`, `CatalogMacros`, `CatalogViews`, `HostsCatalog` (163), `OpenCatalog` (172). A provider catalog (`IProviderCatalog`) gets `BeginTransaction(bool isExplicit)` / `CommitTransaction` / `RollbackTransaction` (838-844) and `BulkInsert`/`ExecuteDelete`/`ExecuteUpdate` for writes into ITS OWN tables | an `ivm` provider (`ATTACH '' AS ivm (TYPE fabricator, PROVIDER 'ivm')`) can expose catalog-bound functions (`ivm.main.refresh('mv')`), MV metadata as tables, and receive DuckDB transaction callbacks |
| **Global functions** | registered only at extension load (DuckDB allows global registration only in `Extension::Load`; `CLAUDE.md` §Target architecture, DOCUMENTED). Plugins are discovered at load from `FABRICATOR_PLUGIN_DIR` / `~/.duckdb/fabricator/plugins` (`docs/plugin-system.md` header) | `fabricator_ivm_create(...)`, `fabricator_ivm_refresh(...)` as global table functions. A plugin installed mid-session via `fabricator_install_plugin` makes its provider usable at once; its globals presumably need a restart (INFERRED) |
| **Collector functions** (pipeline breaker) | `ICollectorFunction.Bind(args, inputSchema)` → `ICollectorFunctionBinding.Collect(IAsyncEnumerable<RecordBatch> allInput, …)` returns the full output after all input (`ICollectorFunction.cs:19-95`); input is buffered whole (no streaming memory bound) | natural "feed the delta batch into the circuit, emit the output delta": `MERGE INTO tgt USING (FROM ivm_step((FROM db.cdc.changes(...)))) s ON …`. ⚠ the circuit state advances when the collector runs, even if the surrounding transaction later rolls back (INFERRED) |
| **In-out / lateral / table functions** | `IInOutFunction` (streaming per chunk), `ILateralFunction` (correlated, ABI v79), `ITableFunction` (execute-time) | streaming variants; the table function is where execute-time side effects belong (bind repeats and runs on EXPLAIN) |
| **`IHostQuery`** (`dotnet/Fabricator.Abstractions/IHostQuery.cs`) | `Query` / `ExecuteNonQuery` on a **fresh host DuckDB connection** (36-90); `OpenConnection()` = a pinned host connection that keeps one transaction context and TEMP catalog (126; `IHostConnection`, 208); `RegisterRows(RecordBatch)` → token scannable as `fabricator_scan('<token>')` on any connection including pinned ones (160-183); `IHostConnection.Publish…` to stream a staged relation back (221-260) | the C# engine can run `BEGIN; MERGE INTO mssql.dbo.mv USING fabricator_scan('<tok>') …; UPDATE mssql.dbo.ivm_state …; COMMIT` on its own pinned connection, getting fabricator's full write path (pushdown is not possible for a `fabricator_scan` source; key path + bulk). ⚠ It **never joins the caller's transaction** and reads COMMITTED state (20-26, 106-107); it does not refuse writes, so a caller at BIND must (28-33). ⚠ Predicted (not observed) SQL Server lock-wait cycle if invoked from inside a transaction that already holds locks on the same tables (`docs/host-query.md` 63-76) |
| **Host file system** (`IHostFileSystem`) | DuckDB's FS incl. httpfs/s3/onelake | circuit checkpoints next to the data (dbsp-net `Persistence`) |
| **`BulkSession`** | `internal` (`BulkSession.cs:20`); reachable only for code inside `Fabricator.Bridge`/first-party assemblies with `InternalsVisibleTo` | a first-party IVM assembly could bulk-write directly; a plugin cannot (use `IHostQuery`) |

### 5.2 Constraints a dbsp-net plugin must meet

- **One Apache.Arrow** in the host load context, shared with every plugin; plugins are loaded into the
  **bridge's own (non-default) context, not isolated** (`docs/plugin-system.md` header + "The crux", DOCUMENTED).
  dbsp-net pins Apache.Arrow **23.0.0** (`D:\repos\dbsp-net\Directory.Packages.props`), same as fabricator —
  compatible (READ).
- **Target framework**: a plugin must target **net8.0** to load on the framework-dependent (Standard, .NET 8)
  payload — Fabric notebooks have .NET 8 only (`CLAUDE.md` §Sibling repos and §Fabric notebook, DOCUMENTED).
  dbsp-net is **net10.0 only** (`dbsp-net/Directory.Build.props:3`, READ) → today it would load only on the
  self-contained net10/net11 payloads (`publish-managed.ps1`, `-net11sc` artifact) (INFERRED).
- **Shared transitive assemblies** (no ALC isolation; the loader skips assemblies already loaded in the host
  context): the shipped payload carries `Clast.DatabaseDecimal` (EW pins **0.3.0**), `Clast.BloomFilter`
  0.2.0 and `EngineeredWood.*` built from the in-tree submodule (`build/release-v2/extension/fabricator/fabricator/`,
  `engineered-wood/Directory.Packages.props`, READ). dbsp-net's Core/Sql reference **`Clast.DatabaseDecimal`
  0.4.0** and its `DbspNet.Connectors.EngineeredWood` references **`EngineeredWood.*` 0.4.0 NuGet packages**
  (READ csproj). One version wins per process → version-mismatch risk (INFERRED). Do not ship
  `DbspNet.Connectors.EngineeredWood` in the plugin; do IO through fabricator.
- **Keep Arrow and `Fabricator.Abstractions` out of the plugin's `bin/`**; reference the vendored
  `Fabricator.Abstractions` package with `ExcludeAssets="runtime"` (`CLAUDE.md` §Sibling repos, DOCUMENTED).
- **ABI**: a plugin built on the existing SPI needs no ABI change. A new vtable entry or signature change
  requires bumping BOTH `FABRICATOR_ABI_VERSION` (`src/include/fabricator/abi.h:1545`, now 103) and
  `vtable->AbiVersion` in `Bootstrap.Initialize` (`CLAUDE.md` §C ABI contract, DOCUMENTED). A C++
  ParserExtension/PRAGMA that only maps syntax to an existing registered table function needs no ABI change
  (INFERRED, §1.5).
- **Threading**: calls arrive on DuckDB worker threads; the convention is a sync ABI wrapper that blocks once
  on an async core (`CLAUDE.md` §Sync-over-async, DOCUMENTED). A circuit shared across calls must be
  thread-safe or serialized per MV (INFERRED).
- **State lifetime**: plugin objects live for the process (non-collectible, `docs/plugin-system.md`
  "Lifetime"). A circuit's integrated state is lost on restart unless checkpointed (dbsp-net has a
  `Persistence` project; analysis belongs to the dbsp-net report).

---

## 6. Transactions and atomicity of a refresh

### 6.1 DuckDB's rules (READ)

- **One writer per transaction**: `MetaTransaction::ModifyDatabase` throws *"a single transaction can only
  write to a single attached database"* on the second written attached database; the system and TEMP
  databases are exempt (`duckdb/src/transaction/meta_transaction.cpp:259-284`). Fabricator's pushed DML
  registers its write (`RegisterDBModify`, `src/fabricator_extension.cpp:477`), so it is subject to the rule.
- **Commit fan-out**: `MetaTransaction::Commit` commits participating transactions in **reverse order of first
  touch**, and after the first failure rolls back the rest — but those already committed stay committed
  (`meta_transaction.cpp:119-165`). Read-only participants are committed too.
- A PRAGMA's expansion runs as one query in one transaction and may not contain transaction statements
  (`src/planner/statement_preprocessor.cpp:52-60`).

### 6.2 Per target

| target | MV delta + watermark atomic? | how (DOCUMENTED unless marked) |
|---|---|---|
| **SQL Server** (box/Azure SQL/Fabric SQL DB) | **Yes, if both live in the same SQL Server catalog.** | The provider pins ONE `SqlConnection` + `SqlTransaction` per DuckDB transaction on the first write; bulk inserts, rowid DML, pushed DML (`fabricator_remote_dml`) and `fabricator_exec` (join-only) all run on it; DuckDB COMMIT commits it (`docs/transactions.md` §2-§4; `SqlServerBackend.cs:1421-1450`, READ). So `BEGIN; INSERT INTO mssql.dbo.stage …; MERGE INTO mssql.dbo.mv …; UPDATE mssql.dbo.ivm_state …; COMMIT;` is one SQL Server transaction. ⚠ `fabricator_exec` joins only if a DuckDB-managed write already pinned the connection; as the first statement it runs autocommit on its own connection (READ, 1425-1444). ⚠ MARS is required for read-your-writes in the transaction (§5) |
| **Fabric Warehouse** | Yes (transactional DDL/DML), with the "never swallow a failing statement" rule; no query pushdown, PK not enforced | `docs/warehouse-support.md` §6.5 |
| **Delta, one table** | **Yes**: `<cat>.delta.set_transaction_version('mv', app_id, v2, expected := v1)` inside `BEGIN … COMMIT` parks a Delta `txn` action that is compare-and-swapped and committed **in the same Delta commit** as the MERGE (README:5138-5175; `docs/delta-transactions.md` §4 row `delta.set_transaction_version`). A replay fails the CAS instead of duplicating rows. ⚠ The version is a BIGINT — natural for a Delta source version or a refresh counter; a 10/21-byte SQL Server LSN does not fit (INFERRED: store a counter and keep counter→position in a write-ahead table) |
| **Delta, several tables** (MV + separate state table, or several MVs) | **No.** One fused commit **per table**, flushed sequentially; a crash between flushes leaves some committed (`docs/delta-transactions.md` §10.7) | per-table `set_transaction_version` makes each table idempotent on its own (INFERRED) |
| **Read from catalog A, write to catalog B** | Allowed (reads are not writes). Watermark must live in **B**. Writing the MV to SQL Server and the cursor to the local DuckDB file (or to a Delta catalog) in one transaction is refused by the one-writer rule | |
| **C# engine via `IHostQuery`** | Its own pinned host connection has its own DuckDB transaction, so it can run its own `BEGIN … COMMIT` (atomic per the rows above), independent of the caller's statement | `IHostQuery.cs:93-129`. The caller's transaction does not see it until commit |
| **Engine state vs. MV commit** | Not atomic by construction (managed memory vs. storage). Options (INFERRED): (a) the stored watermark in the target is the authority and the circuit re-derives/replays from it after a crash; (b) an `ivm` provider catalog touched FIRST in the transaction is committed LAST (reverse order), i.e. after the target committed, and gets `RollbackTransaction` if the target's commit failed — usable to advance in-memory circuit state only on success; a crash between the two still needs (a) | `meta_transaction.cpp:124-162` (READ) |

---

## 7. Pushdown of maintenance SQL over SQL Server tables

If an IVM layer generated plain DuckDB SQL (delta joins, GROUP BY, MERGE) over SQL Server tables:

**Runs server-side today** (DOCUMENTED `docs/sql-server-pushdown.md`, gates READ in
`src/catalog/fabricator_remote_select.cpp`):

- A whole SELECT / INSERT…SELECT / DELETE / UPDATE / MERGE whose every reference is a base table (or join /
  subquery / VALUES) of **one** SQL Server catalog and whose expressions translate exactly
  (`SupportsPushdown(QueryNode)`, 2636-2672; `RemoteExecute`, 2674-2700). Joins, GROUP BY, windows, TopN,
  `DELETE … USING`, `EXISTS`/`NOT IN` subqueries, MERGE with any number of WHEN clauses.
- **Parts** of a SELECT that read only the catalog beside local data (subqueries/CTEs that aggregate or join,
  S5-S9) — the subtree pushdown, **but not in a statement that writes a fabricator catalog** (see below).
- For plain scans: projection, renderable WHERE, TOP, and a **hash join's keys** (`WHERE key IN (…)` after the
  local side is read, J1) when the server table is large enough for DuckDB to plan a join filter.

**Streams through DuckDB** (READ unless noted):

- Any statement that also references local data, another catalog, an `AT` clause, or a table function
  (`cdc.changes`, `delta.changes`, `fabricator_scan`, `fabricator_query`) — the 2.0 remote optimizer needs a
  single remote catalog (`duckdb/src/optimizer/remote_pushdown_optimizer.cpp:210-211`) and fabricator accepts
  only BASE_TABLE (without AT) / JOIN / SUBQUERY / EMPTY_FROM / EXPRESSION_LIST refs (2618-2630).
- ⚠ **A statement that writes a fabricator catalog gets no subtree pushdown at all**: `WritesFabricatorCatalog`
  (1723-1752) makes `SubtreePushdownPass` return early ("its reads keep the catalog's own scans", 2453-2459).
  So `MERGE INTO mssql.dbo.mv USING (SELECT g, sum(d.x) FROM local_delta d JOIN mssql.dbo.dim … GROUP BY g)`
  scans `dim` through DuckDB (with filter/projection and possibly join-key pushdown), aggregates in DuckDB, then
  applies by key.
- `UPDATE … FROM` (U2), anything with `RETURNING` (key path, rows from `OUTPUT`), MERGE with a `WITH` CTE,
  untranslatable functions (regex, `now()`, `random()`, ROLLUP/CUBE/grouping sets with `()`, unsigned/HUGEINT
  casts, `DISTINCT ON` a subset, float division that may hit 0 under default `ieee_floating_point_ops`, …),
  catalog-bound C# functions.
- Fabric Warehouse / Synapse: no query pushdown at all (`remote_select` false, `SqlServerBackend.cs:3743`);
  only scan pushdown + key path.
- Whether the target scan inside a key-path MERGE receives the join filter (J1) is **not established** — J1 is
  documented for joins; MERGE's join shape was not checked (open).

**Design consequence** (INFERRED): to keep maintenance on the server, **stage the delta into a SQL Server table
first** (bulk insert, same transaction), then issue maintenance statements whose sources read only that
catalog — they are pushed as single T-SQL statements and run on the same pinned SqlTransaction (pushed DML
uses `BeginWrite`, `src/fabricator_extension.cpp:440-498`), so stage + MERGE + watermark update + stage cleanup
commit atomically. For dbsp-net the circuit already produced the output delta, so only the "apply" MERGE
matters, and staging makes it one pushed T-SQL MERGE instead of the 500-row key-path batches.

DuckDB MERGE semantics to respect: a target row matched by two source rows is refused (DuckDB and the pushed
form alike). A DBSP output Z-set (`-old`, `+new` per changed row) must be **consolidated per MV key** into one
upsert/delete row before the MERGE; an MV without a key (bag semantics) needs a multiplicity column or a
surrogate key (INFERRED).

---

## 8. Integration options

### (A) openivm, fabricator catalogs as base sources, MVs in DuckLake

- **Exists (fabricator side):** scans of SQL Server/Delta with filter/projection/join-key pushdown and
  subtree pushdown for read-only statements; SQL Server CDC reader with resumable positions and the
  snapshot→stream handoff; Delta CDF + `AT (VERSION)`; DuckLake with its metadata in SQL Server through
  fabricator (box, Fabric SQL DB) plus `ducklake_table_changes` and the DuckLake→Delta mirror with CDF.
- **Missing / risks:** openivm captures changes from DML executed through DuckDB; writes made directly on SQL
  Server or by Spark on Delta are invisible to it unless openivm can consume `db.cdc.changes` /
  `delta.changes` as delta sources (an adapter, openivm-side). SQL Server base reads cannot be aligned to a CDC
  position (no AS-OF-LSN), and are not snapshot-consistent unless `read_isolation 'snapshot'`. openivm's
  metadata placement accepts native DuckDB or Postgres catalogs only, and the one-writer rule forbids writing
  the DuckLake MV and native metadata in one transaction (openivm's report should confirm how it handles
  DuckLake). Optimizer-extension interplay (openivm's rewrites vs. our subtree pushdown) is untested.
- **Effort (fabricator side): small** — probably none for a first trial; a CDC/CDF-to-openivm adapter is
  openivm work (medium).

### (B) openivm with MVs stored in SQL Server through fabricator

- **Exists:** CREATE TABLE with PK/UNIQUE/NOT NULL/literal defaults, MERGE (pushed or key path), DML
  RETURNING, atomic multi-statement transactions in one SQL Server catalog, `hidden_rowid` for keyless tables.
- **Missing:** `CREATE VIEW` in a fabricator catalog (openivm creates views in the view's catalog) — needs a new
  catalog feature (DuckDB-side view entries that persist somewhere, or translation to T-SQL views); `INSERT OR
  REPLACE` / `ON CONFLICT` (16 uses in openivm) — needs advertised unique constraints; `CREATE INDEX` (3 uses);
  non-literal DEFAULTs are silently dropped; text keys need `varchar_length`; rowid is the key value (a STRUCT
  for compound keys), not DuckDB's positional rowid (98 `rowid` uses in openivm, semantics unchecked); openivm
  rejects non-native metadata catalogs.
- **Effort: large**, on both sides; the CREATE VIEW + ON CONFLICT work in fabricator alone is a feature each.

### (C) fabricator-native IVM with dbsp-net, writing into SQL Server

- **Exists:** delta capture (`db.cdc.changes` with exactly-once positions and initial snapshot; Delta CDF;
  DuckLake changes), plugin SPI with global/catalog table and collector functions, `IHostQuery` with pinned
  connections + `RegisterRows`, MERGE (pushed when the source is a staged SQL Server table), bulk insert, atomic
  MV + watermark + staging in one SqlTransaction, Arrow 23.0.0 shared with dbsp-net, DuckDB 2.0.1 hooks for
  syntax (ParserExtension / PRAGMA / PlannerExtension) mappable to existing table functions without ABI change.
- **Missing:** dbsp-net on net8.0 (or accept self-contained SKUs only); dependency alignment
  (`Clast.DatabaseDecimal` 0.4.0 vs 0.3.0, no EW NuGet connector in-process); circuit state persistence and
  recovery keyed by the stored watermark; Arrow ↔ dbsp type mapping for the SQL Server/DuckDB types used;
  Z-set → per-key upsert/delete consolidation; the refresh driver (staging table, generated pushed MERGE,
  watermark table, scheduling); a DDL surface (functions first, C++ syntax sugar later); multi-source
  consistency (aligning windows of several CDC tables on commit LSNs, `cdc.lsn_time_mapping`); not available on
  Fabric Warehouse sources (no CDC).
- **Effort: medium to large** (plugin + driver medium; persistence/recovery and multi-table consistency are
  the large part).

### (D) the same, writing into Delta

- **Exists:** as (C) for capture and hosting; MERGE with deletion vectors / merge-on-read, `concurrent_merge_actions`,
  fused per-table commit in `BEGIN … COMMIT`, **`delta.set_transaction_version`** giving an exactly-once
  watermark in the MV's own commit, CDF on the MV for downstream consumers, `OPTIMIZE`/`VACUUM`/checkpoint,
  `AT (VERSION)` for consistent reads.
- **Missing:** everything dbsp-side from (C); a BIGINT watermark mapping for non-Delta sources; no atomicity
  across several Delta tables (one MV per commit unit; a separate state table is not atomic with it);
  compaction policy for frequently refreshed MVs (small files + DVs); MERGE is always local (no pushdown on
  Delta), so the apply cost is DuckDB join + rowid DML; UPDATE of rows inserted in the same transaction is
  refused (one MERGE per refresh per table is fine).
- **Effort: medium** — the Delta write side is the most complete piece for exactly-once apply.

---

## 9. Open questions

1. Does the target scan of a key-path MERGE on SQL Server receive the source's keys as a join filter (J1)? If
   not, applying a small delta to a large MV scans the whole MV table.
2. How should SQL-rewrite IVM read SQL Server base tables consistently with a CDC window (no AS-OF-LSN)? DBSP's
   stateful circuit avoids the question; openivm does not.
3. Where does circuit state live, and is "the target's watermark is the authority, replay from there" enough
   for dbsp-net's operators (joins/aggregates need integrated state, not just the last window)?
4. Should IVM write through `IHostQuery` (separate transaction, plugin-friendly) or through first-party
   access to `BulkSession`/catalog handles (needs `InternalsVisibleTo` or an ABI addition to resolve a catalog
   name to its handle)?
5. Is a DDL syntax needed at all, given the load-order conflict with openivm? A PRAGMA/table-function surface
   is conflict-free; syntax needs a distinguishing form.
6. dbsp-net target framework (net8.0 multi-target) and the `Clast.DatabaseDecimal` version are decisions for
   the dbsp-net side before any plugin can load on the Standard SKU.
7. Stale project docs found on the way: `CLAUDE.md` ("Not supported: `MERGE … RETURNING`"; Delta CDF timestamp
   bounds "AGREED, NOT BUILT") and `docs/delta-transactions.md` §4 ("RETURNING rejected") contradict the code.
