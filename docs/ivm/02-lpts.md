# lpts — what it is, how openivm uses it, and whether SQL Server needs it

Analysis date: 2026-12-12. Read-only: nothing was built, run or changed in any repository.

| repo | where | state read |
|---|---|---|
| lpts | `D:\repos\lpts`, branch `main` | HEAD `d3b87b9` (2026-12-11) |
| lpts (vendored) | `D:\repos\openivm\third_party\lpts` | gitlink pinned to the same `d3b87b90` (`git submodule status` in openivm); the directory is not checked out here, so every lpts citation below is from `D:\repos\lpts` |
| openivm | `D:\repos\openivm`, branch `main` | HEAD `7dfe65b6` (2026-12-12) |
| fabricator | `D:\repos\fabricator-extension`, branch `v2.0-cyanoptera` | HEAD `be6ebfc` (0.2.18) |

Every claim is marked:
- **READ**: I read the code at the cited `file:line`.
- **DOCUMENTED**: a README or doc says so; I did not check it in code.
- **INFERRED**: my conclusion from what I read, or general knowledge of T-SQL. Not measured.

## TL;DR

- lpts takes a **bound, optimized DuckDB logical plan** and writes it back out as **one SQL statement made of CTEs**
  (`WITH t0_scan AS (...), ... SELECT ...`, or `WITH ... INSERT INTO t SELECT * FROM <cte>`). It supports ten output
  dialects (DuckDB, Postgres, Feldera, Spark, Hive, Trino/Presto, Snowflake, BigQuery, Redshift, MySQL/MariaDB).
  **There is no T-SQL dialect.** Only the DuckDB dialect is checked by executing the round trip; the other
  dialects are checked by asserting on the generated text.
- **openivm cannot run without lpts, not even in plain DuckDB.** lpts is compiled into the openivm binary. It
  writes the stored view query at `CREATE MATERIALIZED VIEW`, and at every refresh it writes the delta query
  (`INSERT INTO <delta> SELECT ...`) as DuckDB SQL text, which openivm then runs with `Connection::Query`. The
  statements that apply the delta (`MERGE INTO`, `DELETE`, metadata updates) are **not** lpts output: openivm
  builds them from string templates.
- **For SQL Server, fabricator's existing path is the better basis.** If openivm keeps writing DuckDB SQL over
  tables in a fabricator catalog, DuckDB binds that SQL again, and fabricator already pushes `SELECT` parts,
  `INSERT … SELECT`, `CREATE TABLE … AS`, `DELETE`/`UPDATE` and `MERGE` to SQL Server as single statements,
  with the exactness rules this needs (binary collation, trailing spaces, BIT values versus predicates, typed
  function allowlist). An lpts T-SQL dialect would add no statement kind fabricator cannot run today: lpts itself
  refuses DELETE, UPDATE and MERGE. It would be worth building only for a different product: a refresh program
  that runs **natively on SQL Server without DuckDB** (openivm's Spark "compile-only" model). That would be a
  large project, and correctness depends on rules that fabricator's C# emitter already has and lpts does not.
- **One interaction to measure first:** when openivm plans the delta, it runs DuckDB's full optimizer with
  extension optimizers enabled. fabricator's subtree pushdown is such an extension, so the plan lpts
  serializes may already contain `fabricator_query('<catalog>', '<T-SQL>')` scans (INFERRED, see §5.5).

---

## 1. What lpts does end to end

### 1.1 Entry points

| entry | form | source |
|---|---|---|
| `PRAGMA lpts('<query>')` | returns the generated SQL (`SELECT '<sql>' AS sql`) | READ `src/lpts_extension.cpp:518-535` |
| `lpts_query('<query>')` | the same SQL, as a one-row table function | READ `src/lpts_extension.cpp:564-606` |
| `EXPLAIN (FORMAT SQL) <query>` | a parser override plus an optimizer hook; prints the same SQL as `PRAGMA lpts` | READ `src/lpts_extension.cpp:700-911`; DOCUMENTED `README.md` |
| `PRAGMA print_ast` / `print_ast_query` | debug view of the AST | READ `src/lpts_extension.cpp:608-650` |
| `lpts_normalize_query` + `SET lpts_input_dialect` | rewrites the *input* SQL of another dialect into DuckDB SQL before DuckDB parses it | READ `src/lpts_parser.cpp`, `src/lpts_extension.cpp:475` |
| `SET lpts_check = true` | an optimizer extension: every top-level SELECT runs both as written and as lpts rewrote it, and the two result bags are compared by hash | READ `src/lpts_extension.cpp:1358-1560` |
| **C++ API** (what openivm uses) | `LogicalPlanToAst(context, plan, dialect, snapshot_resolver, reuse_policy)` → `AstToCteList(ast, dialect, emit_spark_hints, merge_pipeline)` → `CteList::ToQuery(use_newlines, output_names, layout)`, plus `CompactCommonSubplans(...)` and `LptsExpressionRenderer` | READ `src/include/lpts_pipeline.hpp:30-46`, `src/include/cte_nodes.hpp:643` |

### 1.2 Input: which plan, and how it is obtained

- The pragma and the table function call `PlanQuery` (READ `src/lpts_extension.cpp:473-509`). It normalizes the
  input dialect, parses, runs `Planner::CreatePlan`, and then optimizes in one of two ways:
  - **by default, a conservative list** of DuckDB optimizers run by hand (`LptsOptimizeConservative`,
    `:242-437`). Optimizers that depend on the data are switched off: `JOIN_ORDER`, `STATISTICS_PROPAGATION`,
    `ROW_GROUP_PRUNER`, `TOP_N`, `TOP_N_WINDOW_ELIMINATION`, `BUILD_SIDE_PROBE_SIDE`,
    `COMPRESSED_MATERIALIZATION`, `JOIN_FILTER_PUSHDOWN`, **`EXTENSION`** and `COMMON_SUBPLAN`
    (`:178-191`). This keeps the SQL independent of the current data. For example, statistics cannot fold a
    predicate to `WHERE false`.
  - DuckDB's full `Optimizer` when `lpts_enable_data_dependent_optimizers = true` (`:439-446`).
- C++ callers hand over **any** `LogicalOperator` they planned themselves. openivm does this, and it runs
  DuckDB's full `Optimizer` (see §3.3).

### 1.3 The three phases (READ, `CLAUDE.md` architecture section confirmed in code)

1. **Plan → AST** (`src/lpts_ast_builder.cpp`, `BuildNode()`): one `AstNode` per logical operator.
   Expressions are rendered to SQL text here by `LptsExpressionRenderer` (`src/lpts_expression_renderer.cpp`).
   Correlated subqueries are represented with delim join/get nodes.
2. **AST → CTE list** (`src/lpts_ast_flattener.cpp`, `FlattenNode()`): a post-order walk produces `CteNode`s.
   With `lpts_merge_pipeline` (the default), chains of filter, project, aggregate, order and limit are fused into
   one `MergedSelectNode`, so a query block becomes one CTE instead of one CTE per operator. Fusion is off for
   Spark, because openivm-spark's rewriter depends on the per-operator layout (READ
   `src/lpts_ast_flattener.cpp:1432-1440`).
3. **CTE list → SQL** (`src/cte_nodes.cpp`, `CteList::ToQuery`, `:1860-2132`). It removes duplicate CTEs, prunes
   CTEs nothing reads, may inline the last CTE as the final SELECT, and drops the `t{N}_` prefix from column
   names where that leaves no ambiguity. Two layouts exist: `FLAT` (one top-level `WITH` list) and `SCOPED`
   (`WITH` scopes nested in subqueries). **SCOPED, duplicate removal and the derived-table compaction run only
   for the DuckDB dialect** (READ `:1886`, `:1985-1986`, `:2026-2028`). Every other dialect gets a single
   top-level `WITH` list. `MATERIALIZED` is written only for DuckDB and Postgres (READ `:299-301`).

### 1.4 Output

- A single SQL string. The final statement is either a `SELECT` that renames the CTE columns back to the user's
  names (`FinalReadNode`, READ `cte_nodes.cpp:1152-1172`) or an `INSERT` (`InsertNode`).
- `INSERT` is rendered as `INSERT [OR REPLACE|OR IGNORE] INTO <table> SELECT * FROM <cte>`, behind the `WITH`
  list (READ `cte_nodes.cpp:1174-1210`). Only the bare table name is emitted (`insert_op.table.name`, READ
  `lpts_ast_builder.cpp:2599-2603`); openivm overwrites that name with its qualified target
  (`openivm/src/upsert/refresh_sql.cpp:2630-2635`).
- `LOGICAL_DELETE`, `LOGICAL_UPDATE`, `LOGICAL_MERGE_INTO`, `LOGICAL_PIVOT` and `LOGICAL_JOIN` are **refused**
  with `LPTS_UNSUPPORTED_OPERATOR` (READ `lpts_ast_builder.cpp:2981-2992`). `UpdateNode` and `DeleteNode` are
  declared but not implemented (DOCUMENTED `lpts/CLAUDE.md`, CTE node hierarchy).
- Anything lpts cannot reproduce faithfully must fail with `LPTS_<CODE>: …` (a `NotImplementedException`),
  never with wrong SQL. This is the project's rule, enforced by its coverage gate (DOCUMENTED `README.md`,
  `lpts/CLAUDE.md`; examples READ throughout, e.g. `ThrowLptsNotImplemented` in `src/lpts_helpers.cpp`).

### 1.5 Dialects

| dialect | values | notes |
|---|---|---|
| DuckDB | `duckdb` | the default; the only dialect verified by execution |
| PostgreSQL | `postgres`, `postgresql` | unqualified table names; refuses `arg_min`/`arg_max` |
| Feldera | `feldera` | **not in the README**, but accepted (READ `src/sql_dialect.cpp:16-18`, `src/include/sql_dialect.hpp:16`) |
| Spark SQL | `spark` | the most worked-out non-DuckDB dialect: `<=>`, `min_by`/`max_by`, `explode`, lambdas, broadcast hints for `openivm_delta_*` tables |
| Hive | `hive` | |
| Trino / Presto | `trino`, `presto` | |
| Snowflake | `snowflake` | |
| BigQuery | `bigquery`, `bq` | |
| Redshift | `redshift` | |
| MySQL / MariaDB | `mysql`, `mariadb` | refuses FULL OUTER JOIN |

READ `src/sql_dialect.cpp:8-44`. What a dialect consists of, as far as I can see:
- **identifier quoting**: `"x"` (only where DuckDB's `SQLIdentifier` would quote) or backticks
  (`sql_dialect.cpp:165-189`);
- **table qualification**: catalog.schema.table, schema.table, unqualified, or one quoted BigQuery path
  (`sql_dialect.cpp:77-92`, `lpts_helpers.cpp:232-…`);
- **string literal escaping**: doubled quote or backslash; a NUL character is refused except in Spark and
  BigQuery (`sql_dialect.cpp:99-131`);
- **a function rename table that matches on the name only** (`src/dialect_function_map.cpp:229-256`). Its
  header says the mapping is "intentionally conservative — only functions OpenIVM-emitted plans actually
  exercise are remapped. Unsupported functions surface as a target-side error"
  (`src/include/dialect_function_map.hpp:22-30`). So a function without a rename passes through under its
  DuckDB name;
- **cast target type names** (`lpts_expression_renderer.cpp:324-399`; types without a mapping are refused);
- **per-dialect checks** for lambdas, list functions, `TRY_CAST`, SEMI/ANTI joins and window frames
  (`lpts_expression_renderer.cpp:184-215`, `:625-631`; `lpts_ast_builder.cpp:497-520`).

There are about 170 `SqlDialect::` branches across the sources. 55 of them are in the expression renderer
(READ, `grep -c`).

**Verification asymmetry.** `lpts_check`, the SQLStorm corpus of 17k queries and DuckDB's own sqllogic corpus
("zero wrong translations") verify the **DuckDB dialect** round trip only. The dialect test files say they use
"lpts_query (LIKE pattern checks) for assertions on syntax that differs from DuckDB, and lpts_check for queries
whose POSTGRES output is still valid in DuckDB" (READ `test/sql/dialect_postgres.test:1-10`). No workflow or
script in the repository runs the output against a real Postgres, Spark or other engine (READ:
`.github/workflows/MainDistributionPipeline.yml`, `scripts/`, `test/` contain no such step). Spark output is
exercised by the external openivm-spark project (DOCUMENTED `openivm/docs/spark.md:3`).

### 1.6 Is there a T-SQL dialect, and what would one cost?

**No T-SQL or SQL Server dialect exists** (READ: the enum at `sql_dialect.hpp:13-25` and the parser at
`sql_dialect.cpp:8-44`). A T-SQL dialect would need more than a function table. Below are the places where
today's non-DuckDB output is not valid T-SQL, or is valid but means something else:

| area | what lpts emits today (all non-DuckDB dialects) | T-SQL needs | kind of risk |
|---|---|---|---|
| LIMIT/OFFSET | `LIMIT n` / `OFFSET m` hard-coded (READ `cte_nodes.cpp:170-175`, `:286-292`) | `TOP (n)` or `ORDER BY … OFFSET … FETCH`; a `TOP` with zero rows; an `OFFSET` without `ORDER BY` is not allowed | syntax |
| NULL ordering | `ASC/DESC NULLS FIRST/LAST` for every dialect (READ `lpts_expression_renderer.cpp:1069-1075`) | no `NULLS FIRST/LAST` in T-SQL; needs a `CASE WHEN x IS NULL` key | syntax |
| booleans as values | `CAST(… AS BOOLEAN)` (READ `lpts_expression_renderer.cpp:345`); `THEN TRUE … ELSE FALSE` in mark joins (READ `cte_nodes.cpp:1468`, `:1490`); `TRUE AS _lpts_matched` and `(x._lpts_matched IS NOT NULL)` in a select list (READ `:1508`, `:1564`); `ON TRUE` (READ `lpts_ast_flattener.cpp:243`) | T-SQL has no boolean type: values must be `BIT`, predicates stay predicates, and every place a predicate is projected needs a CASE. fabricator's emitter keeps exactly this split (READ `TSqlEmitter.cs:1467`, `:1473`, `:2425`; `TSqlSyntax.cs:58`) | syntax, everywhere |
| SEMI/ANTI joins | refused for every dialect except DuckDB and Spark (READ `lpts_ast_builder.cpp:512-519`) | `EXISTS` / `NOT EXISTS`. DuckDB plans `IN`/`EXISTS` as semi/anti joins, and openivm has semi/anti view shapes (`openivm/docs/operators/semi-anti-join.md`) | refusals, i.e. no incremental maintenance |
| NULL-safe equality | `(a) IS NOT DISTINCT FROM (b)` (READ `lpts_expression_renderer.cpp:614-623`); openivm's key predicates use it everywhere (READ `openivm/src/core/sql_utils.cpp:1435-1441`) | only SQL Server 2022 and later accept it (INFERRED, general knowledge); fabricator pushes to 2019+ (DOCUMENTED `sql-server-pushdown.md:162`) | syntax on older servers |
| cast type names | `VARCHAR` without a length, `DOUBLE`, `TIMESTAMP`, `BOOLEAN` (READ `lpts_expression_renderer.cpp:345-386`) | `CAST(x AS varchar)` means **varchar(30)** in T-SQL, which truncates silently; `TIMESTAMP` is a synonym for `rowversion`; there is no `DOUBLE` or `BOOLEAN` (INFERRED, general T-SQL knowledge) | **silent wrong values** for VARCHAR |
| string literals | `'…'` with `''` doubling | `N'…'`, or non-ASCII characters are lost in a non-UTF-8 code page (INFERRED) | silent wrong values |
| identifiers | `"x"`, quoted only where DuckDB would quote | always `[x]`: T-SQL reserves different words (e.g. `KEY`, `USER`, `FILE`) (INFERRED) | syntax |
| collations | the DuckDB collation is carried only for DuckDB (`COLLATE nocase` …, READ `cte_nodes.cpp:1682-1690`, `lpts_ast_builder.cpp:2058-2069`) | SQL Server's default collation is case-insensitive and ignores trailing spaces (`'a' = 'a '` is true even under a BIN2 collation). fabricator wraps string keys in a binary collation plus a padding marker (READ `TSqlEmitter.cs:26`, `:1883`, `:1950`) | **silent wrong results**: groups and keys merge. For IVM this means a wrong materialized view |
| set operations | `EXCEPT ALL` / `INTERSECT ALL` (READ `cte_nodes.cpp:1661-1700`) | T-SQL has no `ALL` forms (INFERRED) | syntax |
| window frames | ROWS/RANGE/GROUPS, EXCLUDE (refused only for Spark, READ `lpts_expression_renderer.cpp:1436-1478`) | T-SQL has no RANGE frame with an offset, no GROUPS, no EXCLUDE; `IGNORE NULLS` only from 2022 (INFERRED) | syntax |
| CTE rules | FLAT layout (one top-level `WITH`) for non-DuckDB dialects (READ `cte_nodes.cpp:1985-1986`) | compatible: T-SQL allows CTEs only at the top of a statement. `WITH RECURSIVE` would have to become `WITH`, and the recursive member has extra restrictions; a statement starting with `WITH` must be separated from the previous one by `;` | small |
| functions | renamed by name, unknown names passed through | every function that exists in both engines with different meaning would need an override (e.g. `length` versus `LEN`, which ignores trailing spaces). fabricator instead has an allowlist of functions with an exact T-SQL form (READ `TSqlFunctionCatalog.cs`) | **silent wrong values** wherever the names match but the semantics differ |
| DML | only `INSERT`; `OR REPLACE` / `OR IGNORE` | no `INSERT OR …` in T-SQL; DELETE/UPDATE/MERGE are refused by lpts anyway | — |

**Estimate (INFERRED):** a usable T-SQL dialect means changes in all three phases, not one new file. The parts
that cannot be added after the fact are the collation/padding rules and the value/predicate split for
booleans. A wrong answer there is silent, and lpts' own verification (`lpts_check`) cannot see it, because it
only executes DuckDB SQL. For comparison, Spark, the most complete non-DuckDB dialect, needed about 45
`SqlDialect::SPARK` branches in lpts and about 54 in openivm (READ, `grep`), and it is still checked only through
text assertions plus an external project.

## 2. Operator and expression coverage, known gaps

**Operators handled** (READ, `lpts_ast_builder.cpp` dispatch from `:1251` on): GET (tables, table functions,
DuckLake scans and change scans), FILTER, PROJECTION, WINDOW, UNNEST, AGGREGATE (incl. grouping sets and
quantiles), COMPARISON/ASOF/ANY join, CROSS PRODUCT, POSITIONAL JOIN, SAMPLE, UNION, EXCEPT/INTERSECT, ORDER BY,
LIMIT, TOP_N, DISTINCT (incl. `DISTINCT ON` as a `row_number()` filter), INSERT, DUMMY_SCAN, EMPTY_RESULT,
CHUNK_GET, EXPRESSION_GET, CTE_REF, MATERIALIZED_CTE, DELIM_GET, DELIM/DEPENDENT JOIN.

**Refused:** DELETE, UPDATE, MERGE_INTO, PIVOT, LOGICAL_JOIN (`:2981-2992`); `query()`, `query_table()` and
`sniff_csv()` as table functions (`:1259-1271`); `LIMIT … PERCENT` (`:2518`); WITH ORDINALITY row numbers
(`lpts_expression_renderer.cpp:1345-1352`). ASOF and POSITIONAL joins only in the DuckDB dialect
(`cte_nodes.cpp:1420-1426`, `:1605-1607`). SEMI/ANTI joins only in DuckDB and Spark (§1.6). Per-dialect type
and function refusals as listed in §1.6.

**Types.** For the DuckDB dialect, casts print `type.ToString()`. Other dialects use a short mapping table; a type
without an entry (HUGEINT, UUID, BLOB, nested types …) raises `LPTS_UNSUPPORTED_TYPE` (READ
`lpts_expression_renderer.cpp:324-399`). Typed NULLs: `NULL::<type>` in DuckDB, `CAST(NULL AS …)` elsewhere
(READ `lpts_ast_builder.cpp:522-…`).

**NULL semantics.** These get careful handling. A MARK join becomes DuckDB's native `JOIN BY (TYPE MARK)` in the
DuckDB dialect. Elsewhere it is rebuilt as a three-valued `CASE WHEN EXISTS … THEN TRUE WHEN <indeterminate>
THEN NULL ELSE FALSE END` that follows `PhysicalJoin::ConstructMarkJoinResult` (READ `cte_nodes.cpp:1427-1492`).
A non-null match sentinel is used instead of `key IS NOT NULL`, so a NULL key that legitimately matched is not
misread (READ `:1498-1510`). Tests: `test/sql/correlated_subquery_null.test`, `single_join.test` (DOCUMENTED
`lpts/CLAUDE.md`).

**Collations.** These are carried only as DuckDB `COLLATE` clauses in the DuckDB dialect (§1.6). openivm adds
`PreserveBinaryCollationsForSerialization` before it serializes (READ `openivm/src/core/parser.cpp:742`,
`refresh_sql.cpp:2623-2625`).

**Window functions.** Partition, order and frames (ROWS/RANGE/GROUPS with offsets, EXCLUDE) are rendered. RANGE
offsets have a dedicated renderer (READ `lpts_expression_renderer.cpp:1155-1490`). GROUPS and EXCLUDE are
refused only for Spark.

**Set operations.** UNION [ALL], EXCEPT [ALL], INTERSECT [ALL]. The `ALL` forms are emitted for every dialect
(READ `cte_nodes.cpp:1651-1700`).

**Time travel.** Snapshots are recovered from the plan only for DuckLake (scan snapshot versus current
snapshot). For any other catalog, the caller must pass a `SnapshotResolver` (READ
`lpts_ast_builder.cpp:1682-1687`). openivm passes no resolver at refresh when the target is DuckDB
(`refresh_sql.cpp:476-477`, `:2627-2629`).

**DuckDB-only helpers in DuckDB output.** For example, a scalar-join guard built on `system.main.stats(...)`
and `TRY_CAST` (READ `lpts_ast_builder.cpp:436-443`), and `TRY(...)`. These are correct DuckDB SQL. On the
fabricator path, an expression that fabricator cannot translate keeps that part local (§5.5).

## 3. How openivm uses lpts

### 3.1 Linked in, not loaded

openivm compiles lpts' sources (all except `lpts_extension.cpp`) directly into its own extension, and adds the
lpts and DuckLake include directories (READ `openivm/CMakeLists.txt:10-12`, `:74-86`). The submodule pin is
`d3b87b90`, the same commit as lpts `main` HEAD. The coupling also runs the other way: lpts has openivm-specific
code, such as the `openivm_delta_` table-prefix check for Spark broadcast hints (READ
`lpts_ast_flattener.cpp:63-65`, `:1190`) and openivm's multiplicity column (READ `lpts_ast_builder.cpp:1775`).

### 3.2 At `CREATE MATERIALIZED VIEW`

openivm plans the view's SELECT, applies its IVM rewrites to the plan (DISTINCT → GROUP BY + COUNT, AVG → SUM +
COUNT, hidden keys, sign counts …), and serializes the rewritten plan with lpts. The result becomes the stored
view query. This always uses the **DuckDB dialect**: "CREATE MATERIALIZED VIEW always stores the view body in
DuckDB's own dialect. Refresh-time target dialects are selected per CompileFacts" (READ
`openivm/src/core/parser.cpp:741-760`). It first tries common-subplan compaction, then the unchanged plan. If
both fail, or the plan is unsupported (`PlanNeedsOriginalSqlForLpts`), openivm **falls back to the user's
original SQL** and sets `lpts_fallback = true` (READ `parser.cpp:766-807`). Many later decisions depend on that
flag (`parser.cpp:836-2259`).

### 3.3 At refresh: lpts writes the SQL DuckDB executes

`GenerateRefreshSQL` (READ `openivm/src/upsert/refresh_sql.cpp`):
1. The target dialect comes from `CompileFacts`. **The default is DuckDB** ("preserves native PRAGMA refresh
   behaviour", READ `:771-781`).
2. `plan_compute_delta` plans `select * from ComputeDelta('<cat>','<schema>','<view>')` and runs **DuckDB's
   full `Optimizer`**. openivm's own optimizer rule replaces the placeholder with the delta plan, typically an
   INSERT into the view's delta table over source delta tables and base tables (READ `:1817-1840`). The only
   optimizers disabled are `deliminator,join_filter_pushdown` plus the data-dependent template set
   `statistics_propagation,partial_aggregate_pushdown,late_materialization` (READ
   `include/core/openivm_constants.hpp:120-121`, `:137`; `include/core/scoped_optimizer_settings.hpp:15-20`).
   **Extension optimizers stay enabled.**
3. lpts serializes that plan **in the target dialect**:
   `LogicalPlanToAst(...)` → `AstToCteList(...)` → `ToQuery(false)` (READ `:2617-2650`). **If lpts fails here,
   refresh throws** "IVM: failed to serialize incremental delta plan" (READ `:2651-2656`).
   `docs/limitations.md:33` says such a plan "falls back to full recompute". That is probably decided at CREATE
   time through the strategy choice; at refresh time the code throws. Not resolved here.
4. The program text is assembled: `meta_pre + split_storage + transient_delta_preamble + pre_companion +
   delta_query (lpts) + companion_query + upsert (template) + post_companion + publication + … + meta_post`
   (READ `:2953-2963`).
5. `refresh.cpp` runs it with `exec_con.Query(program)`, either as a batch or statement by statement (READ
   `openivm/src/upsert/refresh.cpp:610`, `:645`, `:677`).

Other lpts uses: `RenderStoredViewQueryForDialect` plans the stored view query again and renders it for a
target dialect (READ `refresh_sql.cpp:442-488`). Partition-key queries for windows over top-k use it too
(`:1842-1856`). `LptsExpressionRenderer` renders single expressions, such as pushed scan filters in delta key
probes (READ `src/delta/operators/join.cpp:52-55`), and is also used in `parser_plan_helpers.cpp:2191-2268` and
`plan_rewrite.cpp:2311`. `NormalizeInputSqlToDuckDB` handles `openivm_input_dialect = 'spark'` (READ
`src/core/parser_parse.cpp:261`).

### 3.4 What lpts does *not* write

The statements that apply a delta are hand-written string templates with a dialect parameter. Examples:
`WITH refresh_cte AS (...) MERGE INTO <data> v USING ... WHEN MATCHED THEN UPDATE ... WHEN NOT MATCHED THEN INSERT
... [RETURNING ...]` (READ `openivm/src/upsert/refresh_compiler.cpp:2586-2590`), and the keyed upsert. For the
DuckDB dialect, that upsert matches on `rowid`, sorted by `rowid` (READ `openivm/src/core/sql_utils.cpp:1443-1480`).
openivm emits `MERGE INTO` in 12 places, `DELETE FROM` in about 50, and `CREATE [OR REPLACE] TEMP TABLE` in about
45 (READ, `grep` counts over `src/upsert` and `src/core`). Remote catalogs already avoid
`INSERT OR REPLACE` / `ON CONFLICT` (READ `src/rules/refresh_insert_rule.cpp:92`,
`src/core/metadata_location.cpp:302`).

### 3.5 Spark: export only

With Spark as the target, openivm only **compiles** the program
(`openivm_compile_with_facts(view, '{"target_dialect":"spark","compile_only":true}')`). "OpenIVM does not run
Spark, connect to a Spark cluster, or apply the compiled statements for you" (DOCUMENTED
`openivm/docs/spark.md:5`, `:50-66`). The dialect name is parsed with lpts' `ParseSqlDialect` (READ
`src/compile_facts.cpp:24-37`).

### 3.6 Answer to "does openivm work without lpts?"

No. lpts is openivm's SQL code generator for **every** target, DuckDB included. At CREATE there is a fallback
to the original SQL. At refresh, the incremental delta query only exists as lpts output (READ, §3.3).

## 4. Branches `origin/delta-lake` and `origin/upgrade/duckdb-2.0-20261028`

| branch | commits | DuckDB | state |
|---|---|---|---|
| `origin/upgrade/duckdb-2.0-20261028` | 4 commits from 2026-11-03: `c076576` "Upgrade LPTS to DuckDB 2.0 and stabilize recursive checks" (35 files, +3498/−1242; the DuckDB API port touches the builder, renderer, extension and CTE nodes, plus +730 lines of `cte.test`), `da86613`, `61c8e13` "Deduplicate generated CTE SQL…", `a376261` "Harden strict checking…" | gitlink `d54cbbe3`, `OVERRIDE_GIT_DESCRIBE=v2.0.0` (READ `git show …:Makefile`) | **merged** into `main` by PR #20 (`1ce2284`, 2026-11-05); 0 commits ahead of `main`. `main` later moved to v2.0.1 (`536f13e`, 2026-12-03) |
| `origin/delta-lake` | 2 commits from 2026-05-08: `c0f5da7` adds the `duckdb-delta` submodule (DuckDB's **own** delta extension, `third_party/duckdb-delta` @ `eeefdd31`); `97a4080` "Add Delta Lake scan support" (13 files, +187/−8) | DuckDB 1.5 era (gitlink `8a585197`) | **not merged and stale**: 196 commits behind `main`. It edits `src/lpts_pipeline.cpp`, which `main` split into modules on 2026-05-29 (`6c07c02`) |

What `97a4080` does (READ `git show 97a4080 -- src/lpts_pipeline.cpp`): it recognizes a GET of the
`delta_scan` table function that carries a `DeltaFunctionInfo` with a snapshot, i.e. a table of a catalog
attached with DuckDB's delta extension. It renders that GET as the attached table name, and adds
`AT (VERSION => n)` when the scan's version differs from the current version. It also adds
`test/sql/delta.test` plus a two-commit test table.

**Relevance to fabricator: none needed.** Both of fabricator's scan paths set `get_table_entry` (READ
`fabricator-extension/src/catalog/fabricator_table_entry.cpp:1547-1548`,
`src/fabricator/fabricator_file_scan.cpp:1213-1214`). `LogicalGet::GetTable()` therefore returns the catalog
entry (READ `duckdb/src/planner/operator/logical_get.cpp:78-83`), and lpts `main` renders fabricator tables
(SQL Server and Delta) as `catalog.schema.table` through its generic catalog path (READ
`lpts_ast_builder.cpp:1327-1334`). That last step is INFERRED, since I did not run it. The delta-lake branch only
helps DuckDB's own `delta` extension.

Other remote branches: `origin/simplify-lpts` (1 commit ahead of `main`, 2026-12-12, "Share SELECT construction
and dialect date format conversion") and `origin/diagnose/lpts-30-windows-runner` (a CI diagnosis branch).

## 5. Comparison with fabricator's path (Substrait → T-SQL)

### 5.1 What fabricator already runs on SQL Server as one statement

DOCUMENTED `fabricator-extension/docs/sql-server-pushdown.md:11-26`. Each example there is pinned by
`test/verify_pushdown_guide_mssql.test`.

| statement | pushed as one T-SQL statement when | otherwise |
|---|---|---|
| `SELECT` (S1) and any maximal part that reads one catalog alone (S5–S9: subqueries, CTEs, scalar subqueries, correlated subqueries, materialized CTEs, `CROSS APPLY` TVFs) | it translates exactly | `Fabricator Scan` with filter, columns and `TOP` still pushed, plus DuckDB operators |
| `INSERT … SELECT` (I1) | the SELECT reads the same catalog | bulk copy, with the SELECT still pushed when worth it |
| `CREATE TABLE … AS` (C1) | its query is pushed | bulk copy |
| `DELETE` / `UPDATE` (D1–D3, U1) | WHERE and SET translate exactly, incl. subqueries and `USING` | key path (scan the keys, change by key); `UPDATE … FROM` always takes the key path |
| `WITH moved AS (DELETE … RETURNING) INSERT …` (R4) | both tables are in the same catalog | DELETE … RETURNING, then insert |
| `MERGE INTO` (M1) | conditions and values translate; any number of `WHEN` clauses | merge by key (M2), always for `RETURNING` |

How the emitter works (READ): `TSqlEmitter.cs` and `TSqlFunctionCatalog.cs`, about 7.7k lines of C#. It emits
**no `WITH` clauses**. CTEs are inlined or moved down into the pushed part (DOCUMENTED
`docs/duckdb-2.0-remote-execution.md` §4.14, lines 1373-1393), so T-SQL's CTE restrictions never come into
play. It uses `TOP` / `OFFSET … FETCH` (READ `TSqlEmitter.cs:1730-1780`), EXISTS for semi and anti joins
(`:1441`, `:1512-1521`), BIT values versus predicates (`:1467`, `:2425`), and binary collation with a
padding-safe key for strings (`:26`, `:1883`, `:1950`). Its function catalog is a typed allowlist: a function
not in the list keeps that part of the plan local (DOCUMENTED `sql-server-pushdown.md:40-64`).

### 5.2 The path openivm-over-fabricator would take

If the source tables and the materialized view live in a fabricator-attached SQL Server catalog, and openivm
keeps the DuckDB dialect (INFERRED; not measured):

1. lpts writes the delta query as DuckDB SQL, typically `WITH … INSERT INTO <delta table> SELECT …`.
2. openivm runs the program through DuckDB. DuckDB parses and binds every statement again; DuckDB's syntax is
   irrelevant from this point on, and only the re-bound plan matters.
3. fabricator decides per statement: delta `INSERT … SELECT` → I1 if every table is in the same SQL Server
   catalog and every expression translates, otherwise subtree pushdown. Template `MERGE` → M1, or the key path
   when it has `RETURNING` (openivm's non-finite repair guard) or untranslatable parts. `DELETE … WHERE key IN
   (…)` → D1–D3. `CREATE TEMP TABLE` → a local DuckDB temp table. A statement that mixes temp tables with SQL
   Server tables gets only its SQL Server parts pushed.

### 5.3 Would an lpts T-SQL dialect add anything?

- **No statement kind.** lpts refuses DELETE, UPDATE and MERGE (§1.4). openivm writes those itself from
  templates (§3.4). fabricator already runs DML with CTEs in front (`WITH … INSERT`, the moved-rows CTE) and
  MERGE as single statements (§5.1). A T-SQL dialect would therefore not let openivm express anything that
  fabricator cannot already execute.
- **A different deployment model.** The one real use is a **compile-only** refresh program that SQL Server runs
  natively, without DuckDB at refresh time (e.g. as an Agent job or stored procedure). That is the Spark model in
  §3.5. It would need, besides the lpts dialect, a T-SQL branch in every openivm template (MERGE, DELETE,
  metadata, temp tables). Spark took about 54 openivm branches (§1.6), and a native program loses fabricator's
  exactness rules unless they are ported to C++.
- **Correctness.** An lpts T-SQL dialect would have to add the same exactness rules fabricator has. Without them
  the failures are silent (§1.6: collation, padding, `varchar(30)`), and IVM is particularly exposed, because
  every maintenance step matches keys by equality. lpts' only end-to-end verification is the DuckDB round trip.

**Verdict (INFERRED):** for running IVM maintenance on SQL Server, the better basis is **openivm's DuckDB-dialect
program plus fabricator's Substrait → T-SQL pushdown**. lpts matters because of the *shape* of the DuckDB SQL it
writes, not because of a missing dialect. Using lpts as a replacement for `to_substrait` in fabricator
(plan → SQL directly) is not recommended: lpts' dialect layer renames by name, while fabricator's C# emitter
carries the semantics.

### 5.4 Where lpts' DuckDB output may reduce pushdown (INFERRED)

lpts' DuckDB dialect uses constructs that are correct in DuckDB but that fabricator may not translate. Each
costs pushdown, not correctness, because fabricator keeps untranslatable parts local:
- `system.main.stats(...)` scalar-join guards (`lpts_ast_builder.cpp:440-443`), `TRY(...)` and `TRY_CAST`
  (refused by fabricator, `sql-server-pushdown.md:45`);
- openivm's DuckDB-dialect keyed MERGE matches `ON v.rowid = d.openivm_target_rowid` over an
  `ORDER BY rowid` source (`openivm/src/core/sql_utils.cpp:1470-1480`). fabricator's rowid is the primary key,
  a unique index or an IDENTITY column, and a STRUCT for compound keys. Whether M1 pushes that form, or it takes
  the key path, is open;
- `WITH refresh_cte AS (…) MERGE INTO …`: whether fabricator's MERGE pushdown accepts a source that reads a
  statement-level CTE is open. The guide only says DuckDB does not take a MERGE *as* a CTE body
  (`sql-server-pushdown.md:653`).

### 5.5 Two interactions to check before any build (INFERRED)

1. **fabricator's optimizer extensions run inside openivm's delta planning.** openivm runs DuckDB's full
   `Optimizer` on the `ComputeDelta` plan with extension optimizers enabled (§3.3). fabricator registers its
   subtree pushdown as both a pre-optimize and an optimize extension (READ
   `fabricator-extension/src/catalog/fabricator_remote_select.cpp:2746-2756`), and it replaces pushable parts
   with `fabricator_query('<catalog>', '<T-SQL>')` scans (`:713`). The order of the two extensions depends on
   load order. If fabricator's runs after openivm's rewrite, the plan lpts serializes contains those scans.
   lpts renders a GET without a catalog entry as a table-function call with its parameters (READ
   `lpts_ast_builder.cpp:1335-1395`). The refresh program would then carry T-SQL that was generated at planning
   time. That might even work, since `fabricator_query` is a public function, but nobody has tested it, and
   lpts' own pragma path disables extension optimizers for exactly this kind of reason
   (`lpts_extension.cpp:188`). **Mitigation to measure:** `SET fabricator_subtree_pushdown = false` (and
   `fabricator_dml_pushdown`) while openivm compiles, or openivm disabling `extension` during template
   planning, so that pushdown happens only when the generated program executes.
2. **Time-travel pins.** lpts recovers snapshots only for DuckLake scans and otherwise needs a resolver, which
   openivm does not pass for DuckDB targets (§2). A view over a fabricator table read `AT (TIMESTAMP => …)` or
   `AT (VERSION => …)` (SQL Server temporal tables, Delta) needs a check that its pin survives
   serialization. Open.

## 6. Licence, activity, DuckDB pin

- **Licence:** MIT (READ `lpts/LICENSE`). The copyright line is the extension template's ("Stichting DuckDB
  Foundation"). openivm's `LICENSE` uses the same template text (READ).
- **Activity:** 627 commits since 2023-02-02. 144 since 2026-06-01, 77 since 2026-11-01, the last on
  2026-12-11. The maintainer is Ilaria Battiston (`ila`, cwida/CWI); the early history comes from the extension
  template (READ `git shortlog`). Tags `v0.9.0` … `v1.2.1` (`v1.2.1` = 2026-12-03). The README installs it with
  `INSTALL lpts FROM community` (DOCUMENTED). There is a research report PDF in the repository
  (`LPTS_Research_Project_Report.pdf`, not read).
- **DuckDB pin:** gitlink `8d78114e`, `OVERRIDE_GIT_DESCRIBE?=v2.0.1` (READ `Makefile:6`, `git ls-tree`). This
  is **the same DuckDB as fabricator's `v2.0-cyanoptera`** (v2.0.1, `8d78114`). `.gitmodules` says
  `branch = main`, but the sha is pinned. openivm pins `duckdb` at `8d78114e` too (READ
  `git submodule status`). lpts also compiles against DuckLake internals (`third_party/ducklake` headers; it
  casts `DuckLakeFunctionInfo`, `lpts_ast_builder.cpp:1294`), so DuckLake is part of its pin.

## Implications for fabricator

1. **No lpts T-SQL dialect is needed to run openivm maintenance on SQL Server.** Keep openivm on the DuckDB
   dialect and let fabricator push. Statement kinds and exactness are already covered (§5.1). lpts would add a
   second, weaker T-SQL generator.
2. **lpts still matters indirectly.** It is openivm's code generator, so the *shape* of its DuckDB SQL decides how
   much fabricator can push. The first measurement worth doing: create a few views over `mssql.*` tables (a
   projection/filter, an inner join, a grouped SUM/COUNT, a LEFT JOIN, a semi join), generate the programs
   (`openivm_compile_with_facts(..., '{"target_dialect":"duckdb","compile_only":true}')`), run them with
   `CALL enable_logging(['Fabricator.Remote','Fabricator.Dml','Fabricator.Sql'], storage := 'memory')`, and
   read what was pushed and why not (`sql-server-pushdown.md:73-145`).
3. **Check the optimizer-extension interaction first (§5.5).** It decides whether lpts sees plain catalog scans
   or `fabricator_query(...)` scans.
4. **If a native SQL Server refresh program is ever wanted** (refresh without DuckDB at run time), building it
   on fabricator's C# emitter for the SELECT parts is cheaper and safer than an lpts T-SQL dialect. The lpts
   route would have to rebuild collation/padding handling, the boolean value/predicate split, TOP/OFFSET and a
   function allowlist in C++, with no execution-based check (§1.6). That is a product decision, not a gap.
5. **The delta-lake branch is irrelevant to fabricator** (§4): fabricator's scans already expose their table
   entry.

## Open questions

- Which optimizer extension runs first during openivm's `ComputeDelta` planning when both are loaded, and does
  the serialized program then contain `fabricator_query(...)` (§5.5.1)?
- Does fabricator push openivm's MERGE forms: rowid-keyed, a CTE in front of `MERGE`, `RETURNING` for the
  non-finite guard, and `WHEN MATCHED AND … THEN DELETE` clauses (§5.4)?
- At refresh time, does an lpts failure really throw, as the code says (`refresh_sql.cpp:2651-2656`), or fall
  back to full recompute, as `docs/limitations.md:33` says?
- Do time-travel pins on fabricator tables survive lpts serialization (§5.5.2)?
- Outside lpts' scope, but these decide the overall design: where openivm's `openivm_delta_*` tables and
  metadata live for a fabricator source; how changes made directly on SQL Server, which DuckDB never sees,
  reach openivm (fabricator's `db.cdc.*` reader is a candidate); and DuckDB's one-writer-per-transaction rule
  across metadata and view catalogs (openivm's cross-system mode, `openivm/docs/refresh/cross-system-refresh.md`).
