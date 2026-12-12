# 03 — dbsp-net as an IVM engine for fabricator

Analysis date 2026-12-12. Subject: `D:\repos\dbsp-net`, checked out on branch `feature/pit-operator`
(`df57304`, 6 commits ahead of local `main` = `aad745c`). Read only: nothing in dbsp-net or fabricator was
changed. One build probe ran on a **copy** of four projects in the session scratchpad (§8.2).

Evidence tags: **READ** (source read, cited `file:line`), **DOCUMENTED** (the repo's own docs say so),
**MEASURED** (I ran something), **INFERRED** (my conclusion, not checked by running it).

> ⚠ **The local checkout is behind upstream.** `origin/main` (fetched, last commit 2026-12-12) is **129 commits
> ahead** of local `main`, and the PIT branch is **local only** (`git branch -a --contains df57304` lists only
> `feature/pit-operator`; `PointInTimeOp.cs` does not exist on `origin/main`). Everything below describes the
> local tree unless marked "origin/main". The upstream delta is mostly robustness work (content checksums,
> crash loops, mutation testing), a `NumericDialect` → `SqlDialect` rename, and — relevant here — a **DuckDB
> v2.0.1 reference oracle** in the tests (§2.6).

---

## 1. Architecture: core runtime

### 1.1 Layering (READ, `ARCHITECTURE.md:13-36`)

```
DbspNet.Core            Z-sets, circuits, operators, parallel runtime, trace state, Core/IO file abstraction
DbspNet.Sql             parser, resolver, logical plan, optimizer, plan→circuit compilers, programs, batch oracle
DbspNet.Arrow           RecordBatch ↔ Z-set delta, IPC
DbspNet.Persistence     snapshots, WAL, tick journal, parallel checkpoints, re-shard, run files, block cache, spill
DbspNet.Connectors.Abstractions   IInputConnector / IOutputConnector, PipelineRunner, ProgramRunner, checkpoint stores
DbspNet.Connectors.EngineeredWood Delta in/out + Parquet in (engineered-wood from NuGet)
DbspNet.Server          ASP.NET control service (ivm-bench engine)
```

Code size (READ, `find … | wc -l`): Core 40.1k lines / 169 files, Sql 46.6k / 91, Persistence 13.1k / 55,
Arrow 1.5k, Connectors.Abstractions 2.9k, Connectors.EngineeredWood 1.0k, Server 0.9k, tests 87.6k.

### 1.2 Z-sets and rows

- `ZSet<TKey, TWeight>` (`DbspNet.Core/Collections/ZSet.cs:15`) is a multiset with ring weights; `Plus`,
  `Minus`, `Negate`, `Filter`, `MapKeys`, operators `+`/`-` (`ZSet.cs:274-886`). Weight type in the SQL layer
  is `Z64` (a `long`, `Algebra/Z64.cs`). Positive = insert, negative = retraction; a row whose weight reaches 0
  is removed (DOCUMENTED, `docs/design-stored-output.md:30-36`). READ.
- Rows on the canonical ("structural") path are `StructuralRow` (`Collections/StructuralRow.cs:28`): a boxed
  `object?[]` with a cached hash; NULL = `null`. Cell representations: `int`, `long`, `float`, `double`,
  `Decimal128` (Clast.DatabaseDecimal), `Utf8String` (UTF-8 bytes), `bool`, Date32/Time64/Timestamp as
  Arrow-aligned ints, `Interval` (DOCUMENTED, `docs/skipped.md:602-700`; `README.md:107-115`).
- A typed fast path (`TypedPlanCompiler`) emits a struct per schema with `System.Reflection.Emit`
  (`Sql/Compiler/TypedRowEmitter.cs:57`, `AssemblyBuilderAccess.Run` at :59) and falls back to structural for
  anything it does not cover. **Program views compile structurally** (DOCUMENTED, `ARCHITECTURE.md:124-136`).

### 1.3 Circuits, operators, scheduler (READ)

- `RootCircuit.Build(builder => …)` builds a frozen DAG (`Core/Circuit/RootCircuit.cs:266`). Operators
  implement the **internal** `IOperator { void Step(); }` (`Circuit/IOperator.cs:9-12`) and fire once per tick
  in registration order, which is topological by construction (`ARCHITECTURE.md:149-161`).
- `Step()` (`RootCircuit.cs:289-311`) takes `SyncRoot`, commits every queued input push, runs the operators
  (stream values released after their last reader, memory-pressure relief at operator boundaries), bumps
  `TickCount`. No scheduler, no async: one tick = one synchronous call on the calling thread.
- `InputHandle<T>.Push` (`Circuit/InputHandle.cs:48-61`) may be called from any thread; it locks the same
  `SyncRoot`. Several pushes in one tick are merged (many-way merge at commit, `InputHandle.cs:63-77`).
- Stateful operators (`Core/Operators/Stateful/`, table in `ARCHITECTURE.md:226-250`) each keep an integral
  (trace): `DistinctOp`, `IncrementalAggregateOp`, `LinearAggregateOp` (trace-free SUM/COUNT/AVG),
  `IncrementalJoinOp` (`ΔL⋈R + L⋈ΔR + ΔL⋈ΔR`), left/full outer joins, `TopKOp`, partitioned rank/TOP-K, window
  aggregate/offset, `TemporalFilterOp`, `LatenessOperator`, `IntegrateOp` (stored output), `PointInTimeOp`.
  Recursion uses nested fixpoint operators (semi-naive inserts, DRED deletes) (`ARCHITECTURE.md:252-255`).

### 1.4 Trace / state representation (DOCUMENTED, `ARCHITECTURE.md:270-303`)

Three families behind the same operator contracts:
- **Blocks (default)**: reference-free byte blocks, sorted hash-ordered runs merged geometrically; the GC sees
  bytes, a checkpoint writes the blocks directly. Structural path only. The block format is installed into Core
  by a `[ModuleInitializer]` in Persistence (`Persistence/Blocks/BlockFormatRegistration.cs:16-20`, READ) — so
  **DbspNet.Persistence must be loaded before a circuit compiles** or the block family is not available.
- **Flat managed** (`ChunkedMap`), the typed path's state.
- **Spine** (LSM-style, opt-in `TraceFamily.Spine`).

Bounded memory: stream release + pressure levels on by default, block cache / spilling opt-in via env vars
(`DBSPNET_MEMORY_LIMIT_MIB`, `DBSPNET_SPILL`, …). The pressure monitor measures the **whole managed heap**
against `DBSPNET_MEMORY_LIMIT_MIB` or the GC's `TotalAvailableMemoryBytes`
(`Stateful/Blocks/MemoryPressure.cs:26-60`, READ).

### 1.5 Data parallelism (READ / DOCUMENTED)

`ParallelCircuit.Build(workers, …)` replicates the circuit W times; each replica runs on its **own dedicated
background thread** (`new Thread(...) { IsBackground = true, Name = "DbspWorker-n" }`,
`Core/Circuit/ParallelCircuit.cs:92-103`), lock-stepped with the controller by a `Barrier`
(`ParallelCircuit.cs:80-91`). Inputs are hash-sharded, exchanges repartition at keyed operators, small
dimensions broadcast. `ParallelCircuit` / `ParallelCompiledProgram` are `IDisposable`
(`ParallelCircuit.cs:42,542`; `Sql/Compiler/ParallelStructuralCompiledQuery.cs:83`). Parallel compile can
refuse (recursive CTEs, some semi-join/difference shapes, the PIT node) → serial fallback
(`ARCHITECTURE.md:195-205`). Within one replica operators run serially (`docs/skipped.md:986`). The docs say
Server GC is "effectively required" for the parallel ingest/egest to scale (`docs/skipped.md:1005-1008`).

### 1.6 How a step works (READ)

1. Host pushes deltas into `TableInput`s (row arrays or Arrow batches with signed weights).
2. Host calls `Step()` → one tick.
3. Host reads the output delta (`CompiledQuery.Current`, or `ProgramOutput.View.LastDelta` for a program view;
   `IntegratedViewHandle.cs:64`) and, if the view is integrated, the full view (`View.Current`).
4. Optionally advance the logical clock (`AdvanceClock`) for `NOW()` views, and checkpoint.

Every output delta is valid only until the next `Step` (`IntegratedViewHandle.cs:17-18`).

---

## 2. SQL frontend

### 2.1 Parser and planner (READ)

- **Own hand-written lexer + recursive-descent parser** (`Sql/Parser/Lexer.cs`, `Parser.cs`), not Calcite, not
  a port. The AST mirrors the SQL surface (`ARCHITECTURE.md:84-87`). A `Resolver` binds names against a
  `Catalog` and produces a `LogicalPlan` record algebra (`Sql/Plan/LogicalPlan.cs:15-537`); `PlanOptimizer`
  rewrites to a fixed point (predicate pushdown, projection composition, aggregate-input narrowing, join column
  pruning, CSE, rank→TOP-K); `PlanToCircuit` compiles. No cost model, no statistics, no rule framework
  (DOCUMENTED, `docs/design-sql-frontend-split.md:56-77`).
- Dialect: PostgreSQL by default with switches for Feldera/Spark behaviour (`README.md:96-97`):
  `numericStringCoercion`, `NullCollation`, `NumericDialect` (`Sql/Compiler/SqlProgram.cs:25-35`;
  `TypeSystem/NumericDialect.cs:28-35`). These are applied through `[ThreadStatic]` mode switches set and
  reset around `Resolve` (`SqlProgram.cs:95-122`, `TypeSystem/NumericStringCoercionMode.cs:26-35`) — safe for
  concurrent compiles on different threads.

### 2.2 Accepted DDL (READ)

- Statements: `CREATE TABLE`, `CREATE VIEW`, and a bare query (`Parser.cs:56-62, 82-92`). **No
  `CREATE MATERIALIZED VIEW`** (P1 in `docs/skipped.md:17`; "every view is materialized"), no
  `CREATE OR REPLACE`, no `ALTER`/`DROP`, no DML, no transactions, no bind parameters
  (`docs/skipped.md:27-46`). Data enters only through `TableInput.Push` or connectors.
- `CREATE TABLE t (col TYPE [NOT NULL] [PRIMARY KEY] [LATENESS n], …) [WITH ('append_only'='true')]`
  (`Parser.cs:94-130`; `Parser/Ast/SqlStatements.cs:23-47`). **`PRIMARY KEY` is parsed but ignored**
  (`README.md:100-101`).
- **Names are single identifiers only.** `ExpectIdentifier` takes one token (`Parser.cs:2467-2476`);
  identifier characters are letters, digits, `_` (`Lexer.cs:509-511`); unquoted names fold to lower case
  (`Lexer.cs:245`); only `"double-quoted"` identifiers exist (`Lexer.cs:254`, `docs/skipped.md:828-830`). So
  `FROM db.dbo.orders` or `main.orders` does not parse as a qualified name.

### 2.3 Types (READ, `Sql/TypeSystem/SqlType.cs:10-160`; `DbspNet.Arrow/ArrowSchemaBridge.cs:42-110`)

Supported: INTEGER (TINYINT/SMALLINT widened), BIGINT, REAL, DOUBLE, DECIMAL(p≤38,s) as `Decimal128`,
VARCHAR/CHAR/TEXT (UTF-8), BOOLEAN, DATE, TIME, TIMESTAMP (µs, naive), INTERVAL (intermediate only, not as a
stored/Arrow column). `ROW(...)` columns are **flattened** to dotted leaf columns (no runtime struct).

Missing (DOCUMENTED, `docs/skipped.md:621, 690, 705, 707`): TIMESTAMP WITH TIME ZONE, unsigned integers,
HUGEINT, ARRAY/LIST, MAP, real STRUCT values, BINARY/VARBINARY/BLOB, UUID, VARIANT/JSON type, ENUM. At the
Arrow boundary `FromArrowType` rejects UInt*, Binary, Decimal256, Struct/List/Map/Union, Dictionary, Date64,
Interval (`ArrowSchemaBridge.cs:91-110`); any Timestamp unit/timezone becomes the naive µs TIMESTAMP.

### 2.4 Query coverage (DOCUMENTED, `README.md:117-178`)

SELECT [DISTINCT], WHERE, GROUP BY any expression, HAVING, derived tables, CTEs (WITH RECURSIVE incremental),
INNER/LEFT/RIGHT/FULL/CROSS/comma joins with equi, computed-key or non-equi ON, USING; UNION [ALL],
INTERSECT, EXCEPT; scalar / [NOT] IN / [NOT] EXISTS subqueries, uncorrelated and single-level correlated;
ORDER BY … LIMIT/OFFSET as incremental TOP-K; ROW_NUMBER/RANK/DENSE_RANK (as column or `rn <= k`);
SUM/COUNT/AVG/MIN/MAX OVER whole-partition, running or bounded RANGE frames; LAG/LEAD/FIRST_VALUE/LAST_VALUE;
TUMBLE/HOP; `NOW()` temporal filters; aggregates COUNT/SUM/AVG/MIN/MAX/COUNT(DISTINCT)/STDDEV/VARIANCE/
APPROX_COUNT_DISTINCT/percentiles with FILTER; and (this branch) `ASOF [LEFT] JOIN` — but **only** in the
point-in-time shape `hub CROSS JOIN snapshots ASOF JOIN sat …`; any other ASOF JOIN is refused
(`Sql/Plan/Resolver.cs` diff; `README.md:124-128`).

### 2.5 Gaps that matter for DuckDB view definitions

From `docs/skipped.md` / `README.md:180-196` (DOCUMENTED) plus my greps of the parser/resolver (READ):

| DuckDB construct | dbsp-net |
|---|---|
| `catalog.schema.table` references | not parsed (single identifier) |
| `x::TYPE` casts | not parsed (`skipped.md:831`), only `CAST(x AS T)` |
| `[bracket]` / backtick quoting | not parsed (`skipped.md:828`) |
| ROWS / GROUPS frames, FOLLOWING bounds | no (`README.md:184`) |
| NATURAL JOIN, INTERSECT ALL, EXCEPT ALL | no (`README.md:186`) |
| correlation > 1 level, LATERAL | no (`README.md:187`, `skipped.md:906`) |
| `SELECT *` with GROUP BY | refused (`skipped.md:852`) |
| QUALIFY, GROUP BY ALL, `* EXCLUDE`, DISTINCT ON, PIVOT, UNNEST, list/struct functions | not found in parser/resolver (grep, READ) |
| STRING_AGG / LIST / ARRAY_AGG / BOOL_AND / ARG_MAX / ANY_VALUE | not found (grep, READ) |
| MOD, trig functions, `SUBSTRING(s FROM a FOR b)`, `TRIM(LEADING … FROM …)` | no (`README.md:189-190`) |
| `CURRENT_TIME` | rejected (`README.md:194`) |
| UDFs | no (P2, `skipped.md:813`); the `IScalarFunction` registry is **internal** (`Sql/Expressions/ScalarFunctionRegistry.cs:25,85`) |

**Semantic differences** that pass the parser silently (worse than a parse error):
- `INTEGER / INTEGER` is an INTEGER (truncating), DuckDB's `/` gives DOUBLE: the arithmetic result type is
  `CommonNumericType(a, b)` (`Sql/Plan/TypeInference.cs:101-104`, READ); confirmed by origin/main's DuckDB
  oracle, which must rewrite `/` to `//` (`origin/main:docs/design-robustness.md:359-360`, DOCUMENTED).
- `AVG(DECIMAL)` and `DECIMAL / DECIMAL` return DECIMAL (Feldera's rule) where DuckDB returns DOUBLE; DOUBLE
  text formatting differs; BOOLEAN text is `TRUE`/`FALSE` (origin/main `design-robustness.md:361-386`).
- `CAST(bigint AS TIMESTAMP)` reads µs (Default) or ms (Feldera dialect) (`NumericDialect.cs:12-15`).
- Numeric↔string comparison is an error by default (PostgreSQL), coerced only with the opt-in switch
  (`skipped.md` "Type system edge cases").

### 2.6 DuckDB proximity — what upstream already knows (DOCUMENTED, origin/main only)

On origin/main (2026-12-08) the test suite loads every random program's final tables into an in-process
DuckDB v2.0.1 (`DuckDB.NET.Data.Full 2.0.1-preview.1`, test-only) and compares each view
(`RandomProgramTests.BatchOracleEqualsDuckDb`, `RandomPrograms/DuckDbReference.cs`). It keeps a checked-in list
of **rewrites** (dbsp-net SQL → DuckDB SQL: `append-only` dropped, `REGEXP_LIKE`→`regexp_matches`,
`SIMILAR TO`→`regexp_full_match`, integer `/`→`//`, BOOLEAN text, SIGN/-0.0 rules) and **declared
differences** (`decimal-avg`, `decimal-division`, `double-text`, `decimal-multiply-int64`)
(`origin/main:docs/design-robustness.md:322-390`). That list is the best available map of the dialect gap,
in the direction **dbsp-net → DuckDB**; fabricator needs the reverse direction.

### 2.7 Can fabricator hand it a DuckDB view definition directly?

**No, not in general** (INFERRED from 2.2–2.6):
- DuckDB's stored view SQL (`duckdb_views().sql`) names tables with catalog/schema qualifiers and may use
  `::`, QUALIFY, list/struct functions, DuckDB function names (`strftime`, `date_diff`, `epoch_ms`, …) and
  types (HUGEINT, UUID, BLOB, TIMESTAMPTZ, LIST) that dbsp-net does not have.
- Worse, a view that *does* parse can **compute something else** (integer division, DECIMAL AVG).

Three translation routes, in order of robustness:
1. **Plan-level via Substrait (recommended to prototype).** The plan language is public: `LogicalPlan` and all
   node records (`LogicalPlan.cs:15-537`), `ResolvedExpression` records (`Plan/ResolvedExpression.cs:16-112`),
   `Schema`/`Catalog` (`Plan/Schema.cs:130`), and `PlanToCircuit.CompileProgram(tables, views, …)` /
   `PlanToCircuit.Compile(plan, …)` (`Sql/Compiler/PlanToCircuit.cs:33, 401, 673`) are public, so a host can
   build plans without SQL text. fabricator already has a C# Substrait decoder for its SQL Server pushdown
   (`fabricator-extension/dotnet/Fabricator.SqlServer/Substrait/SubstraitPlanDecoder.cs`, `SubstraitModel.cs`,
   consumer `TSqlEmitter.cs`) and a DuckDB→Substrait producer, so a "Substrait → dbsp-net LogicalPlan" emitter
   is the natural sibling of `TSqlEmitter`. Caveats (INFERRED): the resolver normally produces specific shapes
   the compilers recognise (aggregate splitting, window/rank/TOP-K/temporal-filter shapes, PIT fusion,
   `ResolvedFunctionCall` names that the internal function registry must know), so a direct plan builder has
   to reproduce those invariants; the frontend-split doc says Substrait conversion is a "phase 4"
   consideration, nothing built (`docs/design-sql-frontend-split.md:104-110`). Semantics still have to be
   DuckDB's: e.g. map DuckDB's `/` on integers to a DOUBLE cast.
2. **SQL-to-SQL translation** (DuckDB's parsed AST → dbsp-net SQL text; rename qualified tables to flat
   aliases, rewrite casts/functions, insert explicit casts for division/AVG). Simpler, but brittle.
3. **Restrict the MV surface** to a documented subset and pass the user's SQL through after a table-name
   rewrite. Cheapest; silent-semantics risk remains (2.5) unless the translator rejects `/` on integers and
   AVG/`/` on DECIMAL.

There is **no Substrait or other non-SQL plan entry point built** today besides the public `LogicalPlan` API
(READ; `grep -i substrait src` finds only comments about decimal type rules).

---

## 3. Public embedding API

### 3.1 Calls (READ)

| step | API |
|---|---|
| compile a program | `SqlProgram.Compile(IReadOnlyList<string> statements, ISet<string> outputViews, ISqlSnapshotCodecs? snapshotCodecs, CompileOptions? options, bool numericStringCoercion, NullCollation, NumericDialect)` → `CompiledProgram` (`Sql/Compiler/SqlProgram.cs:25-35`) |
| parallel | `SqlProgram.TryCompileParallel(…, workers, out ParallelCompiledProgram?)` (`SqlProgram.cs:49-61`); why not: `SqlProgram.ParallelBlockers` (`:71-81`) |
| inspect without compiling | `SqlProgram.Resolve(…)` → `ResolvedProgram(Tables, Views)` (`:95, :159`) |
| single query | `PlanToCircuit.Compile(PlanOptimizer.Optimize(plan) [, codecs, options])` → `CompiledQuery` (`README.md:53-59`) |
| inputs | `program.Table(name)` → `TableInput` (`CompiledProgram.cs:62`); `Insert(params object?[])`, `Delete(…)`, `Push(IEnumerable<(object?[] Values, long Weight)>)` (`CompiledQuery.cs:195-217`) |
| Arrow input | `TableInput.PushArrow(RecordBatch batch, ReadOnlySpan<long> weights, StringDecoding?)` (`DbspNet.Arrow/ArrowExtensions.cs:223-230`), `DecodeArrowDeltas` for off-thread decode (`:256`), sharded overload for parallel programs (`:283`) |
| step | `program.Step()` (`CompiledProgram.cs:43`); clock `AdvanceClock(µs)` (`:50`) |
| outputs | `program.Outputs[view]` → `ProgramOutput(Schema, IntegratedViewHandle<StructuralRow> View)`; `View.LastDelta` (tick delta), `View.Current` (full view, throws if delta-only), `View.EnumerateCurrent()`, `RowCount` (`CompiledProgram.cs:76-89`; `Core/Circuit/IntegratedViewHandle.cs:31-64`) |
| Arrow output | `ArrowExtensions.ToArrowChanges(schema, zset)` → `ArrowChanges(Inserts RecordBatch, InsertKeys, Deletes (row, count))` (`ArrowExtensions.cs:88-127`); `ToArrowView(schema, zset)` (full view, rows expanded by weight, `:72-80`); for a `CompiledQuery` `ToArrowDelta()` → `ArrowDelta(RecordBatch Rows, long[] Weights)` (`:44-49`); IPC with a trailing `__weight` Int64 column (`docs/skipped.md:636-660`) |
| persistence | `Snapshot.WriteAsync(circuit, ITableFileSystem fs, IReadOnlyDictionary<string,string>? metadata, retainCount)` (`DbspNet.Persistence/Snapshot.cs:75-80`), `Snapshot.ReadAsync(circuit, fs)` (`:428`), `Snapshot.ReadMetadataAsync(fs)` (`:699`); program must be compiled with `ArrowSqlSnapshotCodecs.Instance` (`Persistence/SnapshotCodecs.cs:20`) |
| runner (optional) | `ProgramRunner.CreateAsync(program, inputs, outputs, ICheckpointStore?, CheckpointPolicy?, ProgramClock?)` → `RestoreAsync`, `RunBatchAsync`, `DrainAsync`, `WriteOutputsAsync`, `CheckpointAsync` (`Connectors.Abstractions/ProgramRunner.cs:175-268, 369-756`) |

### 3.2 Sketch (assembled from `README.md:47-89`, `ArrowExtensions.cs`, `Snapshot.cs`; INFERRED as a whole, every call READ)

```csharp
using DbspNet.Arrow; using DbspNet.Persistence; using DbspNet.Sql.Compiler;

var program = SqlProgram.Compile(
    [
        "CREATE TABLE orders (id BIGINT NOT NULL, cust INT NOT NULL, amount DECIMAL(18,2) NOT NULL)",
        "CREATE VIEW totals AS SELECT cust, SUM(amount) AS total FROM orders GROUP BY cust",
    ],
    outputViews: new HashSet<string> { "totals" },
    snapshotCodecs: ArrowSqlSnapshotCodecs.Instance,                       // persistable state
    options: new CompileOptions { DeltaOnlyOutputs = new HashSet<string> { "totals" } }); // do not hold the view

if (await Snapshot.ExistsAsync(fs)) await Snapshot.ReadAsync(program.Circuit, fs);   // previous REFRESH
var offsets = await Snapshot.ReadMetadataAsync(fs);                                    // e.g. last LSN / version

foreach (var (batch, weights) in changesSinceOffsets)        // +1 insert, -1 delete, update = -1 pre / +1 post
    program.Table("orders").PushArrow(batch, weights);
program.Step();

var o = program.Outputs["totals"];
var changes = ArrowExtensions.ToArrowChanges(o.Schema, o.View.LastDelta);   // inserts + deletes → MERGE target
await Snapshot.WriteAsync(program.Circuit, fs, newOffsets, retainCount: 2);  // state + offsets, one commit
```

### 3.3 Data types at the boundary

- Input: `object?[]` rows (strings auto-encoded to `Utf8String`/`Decimal128`, `CompiledQuery.cs:133-160`) or
  Arrow `RecordBatch` + `long[]` weights. String decoding defaults to **Copy** (the batch may be disposed after
  the call); `Alias` keeps slices of the batch's buffers (`ArrowExtensions.cs:24-36, 213-222`).
- Output: `ZSet<StructuralRow, Z64>` (boxed rows + `long` weights) or Arrow via the helpers above.
- Weights: `Z64` in Z-sets; in Arrow either a parallel `long[]` (`ArrowDelta.Weights`), a trailing `__weight`
  column (IPC), or the split form `ArrowChanges` (inserts expanded to one row per copy, deletes as
  `(StructuralRow key, count)` — **not** an Arrow batch) (`ArrowExtensions.cs:82-127`). The Upsert path turns a
  summed delta into two Arrow batches: one current row per changed key, and one row per deleted key
  (`Connectors.Abstractions/UpsertOutput.cs:84-126`, internal class).

---

## 4. Connectors

### 4.1 `DbspNet.Connectors.Abstractions` (READ)

- `IInputConnector` (`IInputConnector.cs:20-60`): `Name`, `ResolveSchemaAsync(declared)`, `InitialOffset`,
  `ParseOffset`, `LatestOffsetAsync`, `NextAsync(from)` → `InputBatch(IAsyncEnumerable<VersionBatch>
  Content, IConnectorOffset Offset, bool Completed)`; `VersionBatch(RecordBatch Batch, long[] Weights)`
  (`:64-71`). Pull-based, **replayable** source, **one tick per source version**; weights insert +1, delete
  −1, update −1/+1 (`:5-17`).
- `IOutputConnector` (`IOutputConnector.cs:43-100`): `ViewName`, `Mode`, `BindSchemaAsync`,
  `WriteViewAsync` (Truncate), `WriteDeltaAsync` (Changelog), `ApplyChangesAsync` (Incremental),
  `KeyColumns` + `UpsertAsync(upserts, deletes, truncateFirst, tick)` (Upsert). `OutputMode` = Truncate,
  Changelog, Incremental, Upsert (`:9-35`). `IBlockOutputConnector` is internal (`:104`).
- `ProgramRunner`: per batch, drains every available source version one tick at a time, then writes each
  output once (`RunnerProgram.cs:7-14`); Upsert sums every drained tick's delta (`ProgramRunner.cs:652-660`)
  and writes one MERGE-shaped change per key. For programs only Truncate/Incremental/Upsert are dispatched
  (`ProgramRunner.cs:606-648`; a Changelog connector would receive `WriteViewAsync`, INFERRED from that code).
- Checkpoints: `ICheckpointStore` / `SnapshotCheckpointStore(ITableFileSystem fs, retainCount = 2)`
  (`ICheckpointStore.cs:23, 71-86`); `CheckpointPolicy.EveryBatch` / `Default` (journal every batch, snapshot
  every 60 s) / `Parse("batch"|"none"|secs)` (`CheckpointPolicy.cs`).
- Exactly-once model: engine snapshot + source offsets in one commit; replayable source needs no input WAL;
  idempotent sink (`docs/design-connectors.md:308-332`, DOCUMENTED). Multi-source batches become several
  ticks, all covered by the next checkpoint (`:326-332`).
- `ITableFileSystem` used by persistence is **dbsp-net's own** `DbspNet.Core.IO.ITableFileSystem`
  (`Core/IO/ITableFileSystem.cs:10-66`), a sibling of EW's, not EW's type. fabricator would need an adapter
  (host FS / s3 / onelake). Object stores must make `WriteAllBytesAsync` atomic (`docs/persistence.md:187-200`).

### 4.2 `DbspNet.Connectors.EngineeredWood` (READ)

- EW version: **NuGet `EngineeredWood.DeltaLake.Table` 0.4.0 and `EngineeredWood.Parquet` 0.4.0**
  (`Directory.Packages.props`; csproj comment). fabricator's submodule is `5921d7f9` = `v0.4.0-917-g5921d7f9`,
  i.e. **917 commits after the v0.4.0 tag but with the same assembly version 0.4.0.0** (MEASURED:
  `git describe`, `AssemblyName.GetAssemblyName` on the payload and on the NuGet package). Consequences in §8.
- `DeltaInputConnector` (`DeltaInputConnector.cs:29-119`): opens the table on an EW `ITableFileSystem`
  (string-path ctor → `LocalTableFileSystem`, `:49`), offset = Delta version, `NextAsync` returns the next
  version, `StreamVersion` reads **CDF** with `table.ReadChangesAsync(new DeltaChangeReadOptions { StartVersion
  = v, EndVersion = v })` (`:100-107`). Follows CDF **from version 0**; there is no snapshot-then-follow mode
  (the server ignores `InputSpec.Mode`, `Server/ProgramSpec.cs:37-41`). Needs CDF on from the first version.
- `DeltaOutputConnector` (`DeltaOutputConnector.cs:36-569`) writes Delta in four modes:
  - Truncate: `WriteAsync(Overwrite)` per batch (`:420`).
  - Incremental: keeps an **in-memory row index** (row → file position) and deletes by position with deletion
    vectors (`StageRowDeletesAsync(RowSelection.ByPath(...), RowDeleteMode.DeletionVector)`, `:285`), appends
    with `WriteDataFilesAsync` (`:296`). **On its first write in a process it truncates and rewrites the whole
    view** (`:248-255`), because positions from an earlier process are unknown.
  - Upsert (this branch): one keyed `MERGE` per batch via EW `DeltaTransaction.MergeAsync` with a
    `__dbspnet_delete` marker column (`:460-541`); creates the table with deletion vectors (`:162-166`). After a
    restart from a checkpoint the sink is kept; only a fresh start truncates (DOCUMENTED,
    `docs/design-pit.md:216-232`). Refuses programs that use the clock (`:232-233`).
- `ParquetInputConnector` reads a file once.

### 4.3 Stored output (`docs/design-stored-output.md`, DOCUMENTED)

`IntegrateOp` + `CompileOptions.StoredOutput` integrate the output inside the circuit and persist it with the
snapshot; built 2026-07-16 (`:1-11`). The full view is retained without GC ("No GC by design", `:134-138`).
`DeltaOnlyOutputs` (this branch) keeps only the delta and a persisted row count (`docs/design-pit.md:191-200`):
measured on the 7.3M-row PIT, 23 MB live vs 2,181 MB integrated (`design-pit.md:247-249`). So: **yes, dbsp-net
already writes MV outputs to Delta**, with a keyed MERGE (Upsert) as the mode that matches fabricator's plan.

---

## 5. State and persistence

### 5.1 Where state lives

Between steps: in the operators' traces, in process memory (managed byte blocks by default). Across restarts:
only if the host checkpoints. What is in a snapshot (DOCUMENTED, `docs/persistence.md:159-260`):
- per stateful operator `op-{i}/` files (Arrow IPC or run files), a `manifest.json` with **plan fingerprint**,
  **schema fingerprint**, tick, logical clock, optional host metadata (offsets) committed atomically by a
  `current.txt` pointer;
- run layout (default since 2026-11-27): incremental checkpoints, consecutive snapshots share run files,
  **lazy restore reads cold state from the run files until each key is touched — keep the directory in place
  while the process runs; a snapshot is not self-contained** (`persistence.md:177-185`).
- Order-sensitive aggregates (DOUBLE SUM/AVG, STDDEV) persist their state verbatim; exact ones re-fold
  (`persistence.md:229-260`).

### 5.2 Fingerprint brittleness (READ + INFERRED)

`ComputeCircuitFingerprint` hashes `i:Type.FullName` of every operator
(`Persistence/SnapshotManifest.cs:107-122`) and the restore refuses a mismatch (`Snapshot.cs:512-519`). For
generic operators `FullName` carries **assembly-qualified type arguments including `Version=`**
(DOCUMENTED, `docs/design-sql-frontend-split.md:184-200`). INFERRED consequences for fabricator:
- the same SQL must compile to the same operator sequence: any dbsp-net upgrade that changes compilation
  (optimizer, operator types) invalidates every persisted MV state → full rebuild from the base tables;
- a type argument from another assembly with a version (e.g. `Decimal128` from Clast.DatabaseDecimal, or a BCL
  type such as `Nullable<long>` from `System.Private.CoreLib, Version=8.0.0.0` vs `10.0.0.0`) may make a
  snapshot written by the .NET 10 payload unloadable by the .NET 8 payload and vice versa. Not measured.

### 5.3 Memory bounds

Joins keep both inputs (projected) as traces; aggregates keep their input trace unless linear; DISTINCT keeps
its input; an integrated output keeps the whole view. `LATENESS` / `NOW()` frontiers GC keyed state; otherwise
state grows with the base tables (DOCUMENTED, `ARCHITECTURE.md:305-351`). The bounded-memory machinery (block
cache, spilling to zstd run files) is opt-in and process-global via env vars (`ARCHITECTURE.md:291-303`).
There are **91 distinct `DBSPNET_*` environment switches** read by the library projects (59 files)
(MEASURED by grep) — process-wide configuration, not per program.

### 5.4 What a fabricator-hosted MV needs between two REFRESH calls (INFERRED)

1. The **program definition** (normalised dbsp-net SQL or the plan) and compile options, so a later session
   recompiles to the identical circuit (fingerprints).
2. The **state directory** on durable storage (local, s3, OneLake) through a `DbspNet.Core.IO.ITableFileSystem`
   adapter, written with `Snapshot.WriteAsync` after each REFRESH (`CheckpointPolicy.EveryBatch` semantics; a
   journal-only policy needs replayable sources at the journaled offsets).
3. The **source cursors** (SQL Server CDC LSN / temporal `ValidTo` high-water mark, Delta version, DuckLake
   snapshot id) in the snapshot's metadata, so state and cursor commit atomically (`Snapshot.cs:67-80`).
4. Nothing for the target if the sink is Upsert/MERGE: each change states the key's row as of the write, so a
   batch re-run after a crash is idempotent (`docs/design-pit.md:216-232`). With an Incremental Delta sink a
   new process would truncate and rewrite the whole target on its first write (§4.2).
5. dbsp-net version + runtime version recorded next to the state, so a mismatch triggers a rebuild instead of
   a restore error.

### 5.5 Cold restart cost (DOCUMENTED, `docs/design-durable-state.md:1346-1407`, `docs/restart-tiering-w12-20261115.txt`)

TPC-DI SF=3, W=12, 1.4 GiB snapshot: **restore 123–188 ms** (lazy), but the **first batch after restart is
2.5–5× slower** than the same batch in a warm process (460 vs 92 ms drain, shipped IL build), and the cost is
"code running below tier 1", not restored state; `DOTNET_TC_CallCountingDelayMs=0` and R2R help
(`design-durable-state.md:1377-1395`). In Incremental mode the first write after a restore is a full rewrite
(2.9 s there). For fabricator's model (a DuckDB process per Airflow task, REFRESH, exit) **every REFRESH is a
cold start**: JIT of the compile pipeline + the emitted code + lazy fault-in of touched state, in addition to
reading the CDC deltas. Compile time itself is not quantified in the docs for a single view (the server
reports it per deploy, `ProgramSpec.cs:69-81`).

---

## 6. Server mode (`DbspNet.Server`)

READ (`Server/Program.cs`, `ProgramSpec.cs`, `DbspNetEngine.cs`): an ASP.NET minimal API, one program per
process, playing Feldera's pipeline-manager role for ivm-bench. Endpoints `/healthz`, `/compile`, `/deploy`
(`ProgramSpec(Program, Inputs, Outputs, SnapshotDir?, StoredViews?)`), `/resume` (starts a batch on
`Task.Run`, `DbspNetEngine.cs:339-352`), `/wait`, `/pause` (no-op), `/stats`. Inputs/outputs are **Delta
tables by local path** (`new DeltaInputConnector(i.Table, i.Uri)` → `LocalTableFileSystem`,
`DbspNetEngine.cs:279-284`; snapshot store `LocalTableFileSystem`, `:162`); configuration by `DBSPNET_*`
env vars; Dockerfile provided.

Is a separate process a better fit? (INFERRED)
- **For**: isolates dbsp-net's dependency set (net10-only, Clast.DatabaseDecimal 0.4.0, EW 0.4.0 NuGet) from
  fabricator's single ALC; can use Server GC and dedicated cores; long-lived warm process avoids the cold-start
  tier-up cost per REFRESH; state stays in memory between refreshes.
- **Against**: the server today only speaks Delta-by-local-path; fabricator's sources (SQL Server CDC/temporal,
  DuckLake, OneLake/S3 Delta) would need either new connectors inside the server or a new "push Arrow IPC
  deltas" endpoint; process management (where it runs in Airflow/Fabric, lifetime, auth) is new operational
  surface; a second copy of EW writing the same Delta targets.
- A middle ground: fabricator keeps capture + MERGE and talks to a sidecar over Arrow IPC (`ArrowIpc.cs`
  already writes/reads delta streams with `__weight`).

---

## 7. Custom operators — how the T-PIT was added (READ, `git diff --stat main..HEAD`)

Commits `6b25f2b` (phase 1 operator), `01bab61` (Upsert/delta-only output), `dbdbaf1` (T-PIT validity
matching), `26d171f` (SQL: ASOF JOIN + fused range joins), `df57304` (incremental checkpoints), all by
Christoph Mettler, 2026-11-29 … 12-02; 47 files, +5,118/−35.

Core (runtime):
- `Operators/Stateful/PointInTimeOp.cs` (+1,047): `internal sealed class PointInTimeOp<TKey,THub,TSnap,TSat,TOut>
  : IOperator, ISnapshotable, IIntrospectable` (`PointInTimeOp.cs:158`) — holds only its inputs and
  recomputes-and-diffs affected (key, snapshot) pairs.
- `Operators/Stateful/PointInTimeOperators.cs` (+55): public `CircuitBuilder` extension `PointInTime(...)` that
  calls the **internal** `builder.AddRawOperator(...)`; `PitSatellite<TKey,TSat>.AsOf/Interval` factories.
- `Circuit/CircuitBuilder.cs` (+13, `DeltaOnlyIntegrate`), `IntegrateOp.cs`, `IntegratedViewHandle.cs`,
  `RowTrace.cs` (`DeltaOnlyRowTrace`) for delta-only outputs; incremental checkpoint support via the internal
  `ICheckpointTracked` family (`Stateful/CheckpointTracking.cs:11-123`).

Sql (frontend + compiler):
- Parser: `ASOF` as a contextual keyword, `JoinClause.AsOf` flag (`Parser.cs` +35, `SqlStatements.cs` +6).
- Plan: `PointInTimePlan`, `PitSatelliteInput`, `PitMatch` (`LogicalPlan.cs:497-560`, +78); `PitFusion.cs`
  (+349) recognises `hub CROSS JOIN snapshots` + ASOF/range join chains; hook in `Resolver.cs` (+19).
- Optimizer arms: `PlanOptimizer.cs` (+50), `PlanCse.cs`, `PlanColumnLiveness.cs`, `PlanWeightPositivity.cs`,
  `RankTopK.cs` (1–8 lines each).
- Compiler: `PlanToCircuit.cs` (+154: `CompilePointInTime`, parallel blocker), `BatchPlanEvaluator.cs` (+122,
  the oracle), `CompileOptions.cs` (`DeltaOnlyOutputs`), `CompiledProgram.cs`, `StateAttribution.cs`.

Connectors/Server: `IOutputConnector` Upsert members, `UpsertOutput.cs` (+142), `ProgramRunner.cs`,
`DeltaOutputConnector.cs` (+148), `ProgramSpec.cs`/`DbspNetEngine.cs`. Tests: operator, SQL, persistence
conformance (+ its coverage guard over every `ISnapshotable`), Upsert Delta output.

This matches the extension checklist in `ARCHITECTURE.md:430-456` (plan node: record + resolver + optimizer
arms incl. `PlanCse`/`PlanColumnLiveness` + both compilers + `BatchPlanEvaluator` + parallel blockers;
operator: `IOperator` + `ISnapshotable` + `IIntrospectable` + builder extension + persistence conformance case).

**Template lesson for fabricator:** `IOperator`, `AddRawOperator`, `ISnapshotable` codecs, the checkpoint-
tracking interfaces and the function registry are **internal** (`DbspNet.Core.csproj` `InternalsVisibleTo`
lists only dbsp-net's own assemblies). A custom stateful operator or SQL function therefore has to live
**inside dbsp-net** (a fork/branch, as the PIT does) or get an `InternalsVisibleTo` for a fabricator assembly.
The public escape hatch is `CircuitBuilder.Apply` / `Delay` / `Input` / `Output` / `Integrate`
(`CircuitBuilder.cs:77-234`) — stateless transforms only, no snapshot participation (INFERRED).

---

## 8. Compatibility with embedding in fabricator

### 8.1 Packages per project (READ, csproj + `Directory.Packages.props`)

| project | packages | project refs |
|---|---|---|
| Core | Clast.BloomFilter 0.2.0, Clast.DatabaseDecimal 0.4.0 | — |
| Sql | Clast.DatabaseDecimal 0.4.0, System.IO.Hashing 9.0.0 | Core |
| Arrow | Apache.Arrow 23.0.0 | Sql |
| Persistence | K4os.Compression.LZ4.Streams 1.3.8, ZstdSharp.Port 0.8.8 | Sql, Arrow |
| Connectors.Abstractions | Apache.Arrow 23.0.0 | Arrow, Persistence |
| Connectors.EngineeredWood | EngineeredWood.DeltaLake.Table 0.4.0, EngineeredWood.Parquet 0.4.0, Apache.Arrow | Abstractions |
| Server | ASP.NET Core (Microsoft.NET.Sdk.Web) | both connector projects |

No native dependencies (all managed; ZstdSharp is a managed port). Runtime codegen: `Reflection.Emit`
dynamic assemblies with `AssemblyBuilderAccess.Run` (never unloaded) for typed rows and emitted equality
codecs (`TypedRowEmitter.cs:57-59`, `EmittedEqualityCodec.cs:34-36`) plus compiled expression trees → not
NativeAOT-compatible (fine for CoreCLR). Size: the four core assemblies are ~2.2 MB (Core 786 KB, Sql 1,020 KB,
Persistence 431 KB, Arrow 32 KB) (MEASURED, net8 probe build).

### 8.2 Target framework (MEASURED)

All projects target **net10.0 only** (`Directory.Build.props:3`). fabricator plugins must target **net8.0**
(they run on the framework-dependent .NET 8 payload too). Probe: copied Core/Sql/Arrow/Persistence to the
scratchpad, retargeted to net8.0 (analyzers and warnings-as-errors off), built. It compiles after **four
one-line shims** for .NET 9+ APIs:
1. `BinaryReader.ReadExactly(Span)` — `Core/Operators/Stateful/Blocks/OrderedPartitionStore.cs:1405`;
2. `System.Threading.Lock` — `Sql/Compiler/TypedRowEmitter.cs:51`;
3. `JsonMarshal.GetRawUtf8Value` — `Sql/Expressions/JsonExtractStringFunction.cs:105`;
4. `File.WriteAllBytes(string, ReadOnlySpan<byte>)` — `Persistence/IO/LocalTableFileSystem.cs:170,240`.

So multi-targeting `net8.0;net10.0` is cheap (polyfills or `#if`). Not run: the test suite on net8, and the
connector/server projects.

### 8.3 Single AssemblyLoadContext conflicts (MEASURED on `build/release-v2` payload, READ in EW)

| dependency | fabricator payload | dbsp-net needs | effect (INFERRED unless noted) |
|---|---|---|---|
| Apache.Arrow | 23.0.0.0 | 23.0.0 | **compatible** |
| Clast.BloomFilter | 0.2.0.0 | 0.2.0 | compatible |
| **Clast.DatabaseDecimal** | **0.3.0.0** (EW pin uses 0.3.0, `engineered-wood/Directory.Packages.props`) | **0.4.0** | **conflict**: a reference to 0.4.0.0 cannot bind to the 0.3.0.0 the host already provides in the default ALC; fabricator must move EW/host to 0.4.0 (API compatibility 0.3→0.4 not checked) or dbsp-net must build against 0.3.0 |
| System.IO.Hashing | 11.0.0.0 | 9.0.0 | compatible (higher) |
| ZstdSharp | 0.9.1.0 | 0.8.8 | likely compatible (higher; pre-1.0, not checked) |
| K4os.Compression.LZ4 | 1.3.9.0 | 1.3.8 (via Streams) | compatible; **K4os.Compression.LZ4.Streams is not in the payload** → must ship it |
| EngineeredWood.* | 0.4.0.0 built from `5921d7f9` (917 commits after v0.4.0) | NuGet 0.4.0 (connector project only) | same identity, different code: **binary breaks** — `RowDeleteMode`, `MergeOptions` and `MergeAction` moved from `EngineeredWood.DeltaLake.Table` (namespace and assembly) in v0.4.0 to `EngineeredWood.TableFormat` at the pin, no type forwarders (READ: `git show v0.4.0:…/RowDeleteMode.cs`, `engineered-wood/src/EngineeredWood.TableFormat/RowDeleteMode.cs:4,16`, `MergeOptions.cs:197`; grep finds no `TypeForwardedTo`). The connector's Incremental and Upsert paths would throw `TypeLoadException` under fabricator's EW. Other used APIs (`CreateAsync(... enableDeletionVectors ...)`, `ReadChangesAsync`, `WriteDataFilesAsync`, `StageRowDeletesAsync`, `RowSelection.ByPath`, `StageDataFiles`, `MergeAsync`) still exist. |

⇒ **Do not load `DbspNet.Connectors.EngineeredWood` in fabricator**; use fabricator's own Delta CDF reader and
MERGE writer and give dbsp-net only Core + Sql + Arrow (+ Persistence, + Abstractions if `ProgramRunner` is
used). The Clast.DatabaseDecimal version must still be aligned. Also note `Decimal128` would then be the
**same type** in EW, fabricator and dbsp-net — a plus once versions agree.

### 8.4 Threading and GC (READ + INFERRED)

- Serial programs run entirely on the thread that calls `Step()`, guarded by one lock per circuit
  (`RootCircuit.cs:19-21, 289-311`): callable from a DuckDB worker thread, but a long `Step` blocks that thread
  (no cancellation token on `Step`; fabricator's interrupt check cannot stop a tick) (INFERRED).
- Parallel programs spawn W dedicated threads per program for its lifetime and need `Dispose`
  (`ParallelCircuit.cs:92-103, 542`); several MVs × W threads inside DuckDB compete with DuckDB's own pool.
- Persistence and connectors are async (`ValueTask`); fabricator's convention (block once at the ABI wrapper)
  applies.
- fabricator runs **workstation GC** (`Fabricator.*.runtimeconfig.json` sets no `gcServer`, MEASURED by
  reading the payload); dbsp-net's docs want Server GC for parallel ingest/egest (`skipped.md:1005`). The
  structural path allocates a boxed `object?[]` per row plus boxed cells; block-held traces keep long-lived
  state out of the object graph.
- Process-global knobs: 91 env vars, `MemoryPressure` static state measured against the whole managed heap
  (shared with fabricator's own allocations), `Snapshot.Durable` static. Two MVs in one process share them.
- Emitted dynamic assemblies are never collected; compiling many distinct schemas in a long-lived DuckDB
  process grows memory (bounded by distinct schemas, INFERRED).

---

## 9. Licence, size, activity

- **MIT**, `Copyright (c) 2026 Curt Hagenlocher` (`LICENSE:1-3`). Repo `clast-project/dbsp-net`, **public**,
  2 stars (MEASURED, `gh repo view`). Same author and org as engineered-wood; Curt Hagenlocher also maintains
  Apache Arrow .NET.
- Commits: local `main` 868, this branch 874; `--all` 1,014 (MEASURED). Authors: Curt Hagenlocher 861,
  ila (Ilaria Battiston) 7, Christoph Mettler 6 (all on this branch). First commit 2026-04-26; local `main`
  last 2026-11-29; `origin/main` last 2026-12-12 (129 commits ahead). Monthly (`--all`): May 107, Jun 103,
  Jul 98, Aug 32, Sep 3, Oct 142, **Nov 404**, Dec (to 12th) 124 — very active, single main author.
- Self-description: "a research project. It is not production software, and it does not aim for full parity
  with Feldera" (`README.md:14-15`). ~2,300 tests incl. CsCheck property tests "incremental ≡ batch" over ~70
  query templates (`ARCHITECTURE.md:458-478`). Performance claims: Nexmark 10M events beats Feldera 1.1–20× on
  all 13 shared queries at 14 workers; TPC-DI SF10 batch 1 ties Feldera (1:31), incremental batches 1 s vs
  7–8 s (`README.md:18-24`, DOCUMENTED).

---

## Implications for fabricator

### A. Integration shapes

**A1. In-process provider (recommended to prototype).** A fabricator assembly (built-in like Delta, not a
plugin, because it needs to share EW/Decimal128 and can then also reach internals by `InternalsVisibleTo` in a
fork) that references dbsp-net Core + Sql + Arrow + Persistence (+ Connectors.Abstractions if `ProgramRunner`
is reused), multi-targeted net8.0/net10.0.
- Deltas in: fabricator already captures them — SQL Server CDC (`db.cdc.*`, per-row `__$operation`), temporal
  tables (`FOR SYSTEM_TIME`), Delta CDF (`fabricator_delta_changes`), DuckLake `table_changes`. Each becomes
  Arrow batches + weights (insert +1, delete −1, update −1 pre / +1 post) pushed with `TableInput.PushArrow`.
  The initial load is the base table at a pinned version/LSN pushed as +1 rows in one tick (dbsp-net's own Delta
  connector only follows CDF from version 0, so this "snapshot then follow" logic is fabricator's).
- Deltas out: compile output views **delta-only** and apply each REFRESH's summed delta as a keyed MERGE —
  exactly dbsp-net's Upsert contract (`UpsertOutput.cs:84-126`; the class is internal, so either use
  `ProgramRunner` with a fabricator `IOutputConnector` in Upsert mode, or reimplement the 40-line
  key-collapse). fabricator already has both MERGE writers (SQL Server MERGE/bulk, Delta `MergeAsync` through
  its EW).
- Persistence: `Snapshot.WriteAsync/ReadAsync` over a `DbspNet.Core.IO.ITableFileSystem` adapter on
  fabricator's host FS (local / s3 / onelake), source cursors in the snapshot metadata. Or wire
  `ProgramRunner` + `SnapshotCheckpointStore` + `CheckpointPolicy.EveryBatch`.
- Surface idea: `fabricator_mv_create(name, sql, target, keys)` + `fabricator_mv_refresh(name)` (or a
  `REFRESH` via `fabricator_exec`), not DuckDB's `CREATE MATERIALIZED VIEW` (DuckDB has none).

**A2. Out-of-process sidecar (DbspNet.Server, extended).** Better if the MV must stay warm between refreshes
or dependency alignment fails. Needs a new input path (Arrow IPC push or connectors for SQL Server/DuckLake/
object-store Delta), auth, lifecycle management; the server today is a single-program Delta-by-local-path
benchmark harness.

### B. What is missing / must be built

1. **A view translator** (DuckDB → dbsp-net): either Substrait → `LogicalPlan` (reuse fabricator's
   `SubstraitPlanDecoder`) or SQL rewriting; must rename qualified tables, map types, and fix the semantic
   traps (integer `/`, DECIMAL AVG and division). Plus a refusal list for unsupported constructs (§2.5).
2. **Type coverage**: TIMESTAMPTZ, HUGEINT/unsigned, BLOB, UUID, LIST/STRUCT/MAP, ENUM (dictionary) all
   rejected at the Arrow boundary — base tables with such columns need projection/casting before push.
3. **net8.0 target** (4 shims) and **Clast.DatabaseDecimal 0.3 vs 0.4** alignment; ship
   `K4os.Compression.LZ4.Streams`. Do not load the EW connector (binary break vs the 5921d7f9 pin).
4. **Key declaration**: PRIMARY KEY is ignored; the MERGE key must come from the MV definition.
5. **Cold-start cost per REFRESH** in short-lived processes (Airflow tasks): JIT tiering (first batch 2.5–5×),
   compile time, lazy state fault-in; consider R2R and `DOTNET_TC_CallCountingDelayMs=0`.
6. **State lifecycle**: snapshot fingerprint ties state to the exact dbsp-net build/operator graph; record
   versions and rebuild on mismatch. Snapshots share run files and must stay readable during the process.
7. **Concurrency of writers**: one process must own each MV (no cross-process lock in dbsp-net; design-pit
   §6 names EW's `RequireAppTransaction` as the missing piece).
8. **Custom operators/functions** require changes inside dbsp-net (internals).

### C. Open questions

- Will upstream accept net8.0 multi-targeting and a configurable Clast.DatabaseDecimal/EW version, or does
  fabricator carry a fork (the PIT branch is already an unmerged local fork, 129 commits behind origin/main)?
- Does a snapshot survive a .NET major change (net8 FDD vs net10 SC payload) given assembly-qualified type
  names in the fingerprint? Measure before relying on it.
- How expensive is compile + restore + first step for one modest view in a fresh process (the docs measure
  only the 50-view TPC-DI program)? This decides in-process vs sidecar.
- Consistency across sources: dbsp-net processes one tick per source version, so intermediate ticks can show
  a state no source snapshot ever had; the view after a full drain equals the view of the summed inputs
  (DBSP is linear in its integral). The MERGE therefore must run only after the drain (as `ProgramRunner`
  does). Should fabricator cut a REFRESH at one consistent point across tables (one SQL Server LSN for all
  CDC instances, one DuckLake snapshot), or accept per-table cursors? Decide and test.
- Which semantics does fabricator promise for an MV: DuckDB's (then the translator must enforce them) or
  dbsp-net's Feldera-leaning dialect (then document the differences, using origin/main's DuckDB-oracle list)?
