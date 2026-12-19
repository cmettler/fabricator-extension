# Delta Lake catalog (folder-as-root) + write-back — design idea, DEFERRED

## Provider strategy + findings (2026-06-29)

Two Delta providers are emerging — keep them distinct:
- **`engineeredwooddelta`** (rename of the current Bridge-resident `DeltaBackend`/`DeltaCatalog`, built on
  Curt Hagenlocher's engineered-wood + the host-FS bridge). Read DONE (local); write via engineered-wood.
- **`delta-rs`** (future, production) — a wrapper over **delta-dotnet** (`D:\repos\delta-dotnet`: a C# wrapper
  around delta-rs `rust-v0.17.0` + delta-kernel-rs via a Rust FFI bridge, with DataFusion → a SQL layer for
  read/merge). It has its OWN object store, so we'd grab the DuckDB azure/etc. secrets and pass them through.
  It can't use DuckDB dynamic (join/TopN) filters directly; the alternative is a **C# MultiFileReader** like
  DuckDB's own delta extension (which manages dynamic filters) — i.e. delta-dotnet as a snapshot/file-list +
  Arrow source, dynamic filters applied in our scan loop. Native build is Rust (Linux-oriented README; Windows
  via WSL or a native toolchain — feasibility TBD).

**OneLake table discovery — via the Fabric REST API (DONE; the upstream glob bug is duckdb-azure #174, not ours).**
A mid-path-wildcard glob (`<root>/*/_delta_log/…`) throws `type must be string, but is null` recursing a OneLake
listing, so a OneLake root discovers its tables via the **Fabric REST API** instead of `HostFs.Glob`
(`FabricLakehouse`, Bridge): `TablesClient.ListTables(workspaceId, lakehouseId)` (`Microsoft.Fabric.Api` 2.14.0)
returns each `Table { Name, Location, Format }`. **Local and S3 roots keep the glob**;
`DeltaCatalog.DiscoverTables` branches on `FabricLakehouse.IsOneLake(_root)` (host contains `onelake.`).

> **⚠ Updated 2026-08-02 — "plain ADLS keeps the glob" is no longer true, and the sentence it appeared in
> conflated two questions.** A plain (non-OneLake) ADLS Gen2 account now discovers via an Azure DataLake
> **directory walk** (`AdlsTableDiscovery`) when the ATTACH names an azure secret. The predicate was split:
> `AdlsPath.IsAdlsGen2` decides the TRANSPORT (filesystem, directory ops, commit primitive — every abfss
> root, OneLake included), `FabricLakehouse.IsOneLake` decides the CATALOG (Unity Catalog discovery, the
> schema-enabled flag, the `fabric_*` functions). Note the glob *does* work on a plain account — the
> duckdb-azure mid-path-wildcard bug below is OneLake-specific — so this is a cost change (O(tables) rather
> than O(commit files)), not a correctness fix. What WAS a correctness fix is the commit guard and
> `RENAME`/`DROP`, which the host-FS path cannot serve: [delta-transactions.md](delta-transactions.md) §8.4.

> **Added 2026-12-12 — an `onelake://` root, the route to items that are not lakehouses.** The `abfss://`
> OneLake form resolves its item through the Lakehouse API, so a Warehouse, a mirrored database or a SQL
> database answered `ItemNotFound`. An `onelake://<ws>/<item>/Tables` root takes neither that API nor the Unity
> Catalog listing: with a NAMED azure secret it discovers through the same `AdlsTableDiscovery` walk as a plain
> account (the root re-spelled as `abfss://<ws>@onelake.dfs.fabric.microsoft.com/…`; `BuildConnectionString`
> carries the secret's marker for `onelake://` roots now, and every other consumer of that credential stays
> gated on an `abfss://` root), and without one through `HostFs.Glob`. That glob had never worked there:
> `OneLakeForwardFs` served ONE `*`, so both discovery's `*/*/_delta_log/*.json` and EW's `_delta_log/**`
> listing came back empty. `OneLakeGlob` now walks such patterns with DuckDB's semantics, one listing per
> wildcard segment, and a literal path (the native reader's data files) is still echoed with no IO.
> Measured live on a Fabric Warehouse (84 tables): ATTACH 4 s with a named secret, 22 s through the glob;
> `AT (VERSION => n)` exact. On a lakehouse the `abfss://` form stays faster (2.9 s against 6.5 s ATTACH).
> User-facing form: the README's "Fabric Warehouse, mirrored and SQL databases".
Workspace + lakehouse are parsed from `abfss://<ws>@onelake…/<lh>[.Lakehouse]/Tables`: GUID segments are used
directly, display names are resolved via `WorkspacesClient`/`ItemsClient`. Auth = a `TokenCredential` minted from
the **ATTACH'd azure SP secret** — `ATTACH '…OneLake…/Tables' (TYPE fabricator, PROVIDER 'delta', SECRET <azure_sp>,
READ_ONLY false)` flows the secret through the v39 foreign-secret path → `DeltaBackend.BuildConnectionString`
appends a base64 cred marker on the root → `DeltaCatalog` extracts it into a `ClientSecretCredential` (mirrors
DAX). **Schema-enabled lakehouses** (`GetLakehouse.DefaultSchema` set; tables at `Tables/<schema>/<table>`) can't
be listed by `ListTables` (400) nor glob, so they're discovered via the lakehouse **SQL analytics endpoint**
(`SqlEndpointProperties.ConnectionString` + INFORMATION_SCHEMA, an Entra SQL token from the same SP —
`Microsoft.Data.SqlClient`); `DeltaCatalog` is multi-schema (schema-aware `TablePath`). The Fabric API / SQL
endpoint are used ONLY to list tables; data files go through DuckDB's FileSystem (the opener + a DuckDB azure
secret). **VALIDATED LIVE (2026-06-29)** on a schema-enabled lakehouse: ATTACH → CTAS `lake.dbo.t` → `DELETE
WHERE` → correct read-back. Catalog tables are written as **PLAIN Delta (no table features)** with **copy-on-write
DELETE** + a **transient `(file,position)` rowid** — NOT row tracking / deletion vectors, which Fabric/Spark
could not read (engineered-wood's DV byte format isn't Spark-decodable; see §3 below for the full trail).
**`READ_ONLY false` is required** — DuckDB force-bumps
remote (`abfss://`) attaches to read-only unless the access mode is explicit (`database_manager.cpp:105`); Delta
supports remote writes. **Caveat:** `duckdb_tables()` over OneLake is slow (materializes every table's columns);
use targeted `lake.<schema>.<t>`. The Unity Catalog API is an alternative but read-only.

**Write quality:** the engineered-wood write path emits one parquet file per input `RecordBatch` (TargetFileSize
is compaction-only). Row-group size IS controllable (`ParquetWriteOptions.RowGroupMaxRows` — now set to DuckDB's
default **122880** in `DeltaWriter`). To avoid the small-files problem on real writes, coalesce input batches.
The **catalog streaming write is now implemented** (`CREATE TABLE`/`INSERT`/CTAS/COPY stream straight to
engineered-wood via the standard bulk path, like the SQL/DAX backends) — so for the catalog case the global
`fabricator_delta_write` collector is no longer needed (it remains as the connection-free, no-ATTACH function form).

## engineered-wood interop caveats (Parquet + Delta on write) — reviewed 2026-07-02

engineered-wood is a from-scratch C# Delta/Parquet stack (`D:\repos\engineered-wood`, doc
`doc/known-issues.md`), so the write path diverges from Spark/parquet-mr in a few subtle, interop-relevant ways.
None is a show-stopper (Fabric + DuckDB + arrow-rs read our output — validated live), but these are the ones
that could make a stricter/legacy reader in the Spark ecosystem zicken:

- **Writes DataPage V2 by default (NOT V1).** `ParquetWriteOptions.DataPageVersion` defaults to `V2`, and our
  `DeltaWriter.Options()` doesn't override it → **every Delta write is DataPage V2**. Note this is *newer* than
  Spark/parquet-mr, which default to DataPage **V1** for max compatibility; V2 is still marked "experimental" in
  parts of the ecosystem. `FileMetaData.version` is `2`. **A V1 pin is a one-liner** if we want to match Spark's
  default and maximize reader reach: `DeltaWriter.Options()` → `DataPageVersion = DataPageVersion.V1` (engineered-
  wood has both `WriteDataPageV1`/`WriteDataPageV2` paths). Deferred — flip it only if a real reader rejects V2.
- **Deprecated `min`/`max` always emitted with SIGNED byte ordering, and `column_orders` (field 7) never
  written.** For UTF-8 and unsigned-int columns the deprecated stats have the wrong ordering; a *legacy* reader
  that falls back to them (because `column_orders` is absent) can prune a string min/max range wrongly. Modern
  readers use `min_value`/`max_value` (correct) → low risk for our stack, but it's exactly the kind of subtle
  interop gap that surfaces under "does Spark read it cleanly".
- **Nanosecond timestamp/time on write set `ConvertedType = micros`** (the spec has no ns converted-type). Tools
  that trust `converted_type` read ns values as micros. Only bites if ns precision reaches the writer through the
  SQL/DAX path (our mappings are µs-oriented, so normally N/A).
- **Delta stats: no string min/max truncation** (unbounded min/max in the `_delta_log` → bloated commits for wide
  text columns) and **stats only for top-level primitives** (no nested struct/list/map leaves → coarser file
  skipping on nested schemas).
- **Deletion vectors: inline (`i`) / UUID-relative (`u`) only, one DV file per delete** (no absolute-path `p`, no
  DV packing). Known; the `deletion_vectors true` path is Fabric-read-validated regardless.
- **No post-create protocol upgrades** — features (`deletionVectors`/`rowTracking`/`inCommitTimestamps`/
  `changeDataFeed`) are only settable at `CreateAsync`. This matches our design (ATTACH options act at create), so
  it's a confirmation, not a gap.

Bottom line: for our workload (read + append/CTAS + moderate rowid DML + Fabric round-trip) these are acceptable.
The two "Spark-ecosystem-friendliness" candidates worth a cheap defensive fix are the **DataPage V2 default**
(pin V1) and the **signed deprecated min/max** (write `column_orders` / drop the deprecated fields) — both small,
targeted engineered-wood/write-option changes, deferred until a concrete reader complains.

---
# (original) Delta Lake catalog (folder-as-root) + write-back — design idea

> Status: **design note only — nothing built.** Captures exposing a Delta Lake **folder** as an ATTACH-able
> catalog (each `_delta_log` subdir = a table), reusing the existing multi-provider architecture so a Delta
> table is read/written like any other catalog table. Write-back (INSERT / DELETE / UPDATE) is backed by
> **engineered-wood**'s read-write Delta implementation. Builds on the validated filesystem bridge
> ([docs/filesystem-bridge.md](filesystem-bridge.md)), the existing read-only `fabricator_delta_scan`
> ([docs/multifile-delta.md](multifile-delta.md)), and the provider model
> ([docs/provider-extensibility.md](provider-extensibility.md)).

## Why

Today Delta is a single **read-only global table function**, `fabricator_delta_scan(path)` (bespoke
`fabricator_delta.cpp`, materialized C# read). There is **no write target** — a SQL `DELETE FROM <delta>` /
`INSERT` has nothing to bind to. engineered-wood, however, is **full read-write** (see the capability survey
below), so the missing piece is a *catalog* that turns a Delta location into addressable, writable table
entries.

A Delta "database" has no server and no namespace — it's just a **directory tree of tables**. So the natural
catalog root is a **folder path**: `ATTACH '/lake/root' AS lake (TYPE fabricator, PROVIDER 'delta')`. Subdirs
containing a `_delta_log/` are the tables.

## It drops into the existing provider architecture (almost no new C++)

A Delta catalog is the **3rd `IBackend`** (after SqlServer and DAX) — `DeltaBackend` / `DeltaCatalog`,
registered in `BackendRegistry`, connstr = the folder path. The C++ core is already provider-agnostic: ATTACH,
the catalog/schema/table entries, the scan operator, and the INSERT/CTAS/DML operators all dispatch to the
handle's C# catalog. So a Delta catalog is **a C# `IBackendCatalog` + engineered-wood calls, with ~zero new
C++**.

- **Open** — `open_catalog(provider='delta', conn='/lake/root', options_json)` → a `DeltaCatalog` rooted at the
  folder. (Provider selection + ATTACH options already exist, ABI v17/v37.)
- **Discovery** — `get_metadata(Tables)`: list subdirs of the root containing `_delta_log/` via the FS bridge
  **`fs_glob`** (ABI v41), so it works for local + `az://` / `s3://` / `https://` + DuckDB secrets, exactly
  like the scan. `get_metadata(Columns)`: engineered-wood's snapshot schema (no data read), same path the
  current scan binds with.
- **Namespace** — Delta has none. Simplest: **flat** — every `_delta_log` dir under the root is a table in a
  single `main` schema. Alternative: one subdir level = schema, next = table (a 2-level namespace). The folder
  root gives a 1-/2-level namespace for free; start flat.
- **Scan** — reuse the engineered-wood `DeltaReader` already wired for `fabricator_delta_scan`, now per
  table-entry (projection/filter applied by DuckDB above the scan, as today; pushdown into the snapshot is a
  later optimization — see [docs/multifile-delta.md](multifile-delta.md)).

## engineered-wood write capability (surveyed)

`src/EngineeredWood.DeltaLake` is genuinely read-write, not a reader:

| Op | engineered-wood API | Notes |
|---|---|---|
| INSERT / APPEND | `DeltaTable.WriteAsync(batches, DeltaWriteMode.Append)` | clean — no rowid needed |
| OVERWRITE | `WriteAsync(batches, DeltaWriteMode.Overwrite)` | replace all data |
| CREATE | `DeltaTable.CreateAsync(...)` | writes protocol + metadata |
| DELETE | `DeltaTable.DeleteAsync(Func<RecordBatch,BooleanArray> predicate)` | **predicate-driven** (deletion vectors) |
| UPDATE | `DeltaTable.UpdateAsync(predicate, Func<RecordBatch,RecordBatch> updater)` | file rewrite; **updater is a batch transform**, not SET-expressions |
| MERGE / UPSERT | — | **not implemented** |

Plus: transaction-log commit writing (`TransactionLog.WriteCommitAsync(version, actions)`, atomic
temp-then-rename + version-conflict detection — no `OptimisticTransaction` type, the atomic version check is
the concurrency control), `ActionSerializer` (add/remove/metaData/protocol/commitInfo/txn/cdc/domainMetadata),
deletion-vector **read and write** (`DeletionVectorReader` / `DeletionVectorWriter`), CDC, Vacuum, Compaction.
All IO routes through the host `FileSystem` over the bridge callbacks (so secrets/remote work).

## The clean first slice — read + INSERT + CREATE (no rowid)

These map directly onto the existing DML operators and need no row identity:
- **INSERT / INSERT…SELECT / COPY** → `WriteAsync(Append)` (reuse the streaming bulk path's batches).
- **CTAS** → `CreateAsync` + `WriteAsync`.
- **CREATE TABLE** → `CreateAsync` with the column schema.
- (OVERWRITE / replace → `WriteAsync(Overwrite)`.)

This alone makes a Delta lakehouse a read+append target via the SQL surface — useful on its own (e.g. the
DirectLake-write idea in [docs/dax-provider.md](dax-provider.md): write the warehouse via SQL, the lakehouse
via this Delta catalog).

## Scan, data-skipping, and dynamic filters

engineered-wood does stats-driven skipping, but at different levels — and there's one plumbing gap + one
runtime-filter opportunity worth recording.

**File-level skipping — works (wired into the read scan).** `DeltaTable.ReadAllAsync(columns, filter)` builds a
`DeltaFilePruner` and drops each `add` file whose stats prove no match —
`StatisticsEvaluator.Evaluate(filter, stats, accessor) != AlwaysFalse` (`DeltaFilePruner.cs:37-44`) over the
Delta `add`-action **per-file column stats** (`MinValues`/`MaxValues`/`NullCount`/`NumRecords`) **+ partition
values**. So if we pass our predicate (`FilterNode → engineered-wood Predicate`) to `ReadAllAsync`, whole files
are pruned before any page is read — the big lever on partitioned/clustered tables.

**Row-group + bloom skipping — capability exists, NOT engaged for the Delta query filter (a plumbing gap).**
`ParquetFileReader.ReadAllAsync` can skip row groups when `_options.Filter` is set —
`StatisticsEvaluator.Evaluate(filter, RowGroups[i], accessor)` → skip `AlwaysFalse`, with an optional bloom
check on `Unknown` (`ParquetFileReader.cs:187-205`). **But** the Delta layer's `ReadFileAsync` opens the reader
with the *table-level* `_options.ParquetReadOptions` (`DeltaTable.cs:1086-1087`) and uses the per-query `filter`
only for the file-level pruner — so within an included file **every row group is read**. Closing this is a
small engineered-wood change: thread the per-query filter into the parquet reader's options inside
`ReadFileAsync` (the evaluator + bloom code is already there). Worth it for big files / selective predicates.
Correctness is unaffected either way — our pushdown never erases and DuckDB re-applies every predicate above the
scan; this is purely I/O+decode avoidance.

**Dynamic filters (join / TopN) — applicable via the live `TableFilterSet`.** The high-value case for a Delta
fact table is a *join* with no static predicate on the fact (`SELECT … FROM delta_fact f JOIN small_dim d ON
f.k = d.k`): at runtime DuckDB's **join-filter-pushdown** (`join_filter_pushdown.hpp`) has the hash-join build
side (the small dim) compute a min/max (and sometimes an IN set) over the key and attach it to the probe-side
scan as a **dynamic `TableFilter`** (TopN does the same with a threshold). These reach a table-function scan via
`TableFunctionInitInput.filters` (`optional_ptr<TableFilterSet>`, `table_function.hpp:144`) — the *live* set,
which for a hash-join probe is **resolved by the time the probe-side scan executes** (build completes first).

The hook: our static pushdown runs at bind (`pushdown_complex_filter` → `FilterNode`), *before* dynamic filters
exist. To use them, the Delta scan reads `init.filters` at **execute time** (`init_global` / the per-execution
stream factory), translates the resolved dynamic `ConstantFilter`/min-max (and IN) for the relevant columns
into our `FilterNode`/`Predicate`, **merges it with the static predicate**, and hands the combined predicate to
`ReadAllAsync` for file pruning (and, once the gap above is closed, row-group pruning). A min/max dynamic filter
maps exactly onto what `DeltaFilePruner` already evaluates against `MinValues`/`MaxValues`, so star-schema
queries skip files whose key-range doesn't overlap the dim — a big win with no static WHERE.

A nice property of the Delta scan specifically: it **iterates files in a C# loop**, so it can **re-read the
(updating) dynamic filter set before opening each file** — catching late-resolving filters and giving per-file
late-binding skipping, rather than snapshotting once at init. Dynamic filters are always safe
over-approximations (min/max), so this never drops rows, and DuckDB re-applies above the scan regardless.

**Caveat / to verify:** whether DuckDB's join-filter-pushdown optimizer actually *targets* our catalog scan
(it's designed for base-table scans that support filter pushdown + report stats — which our catalog tables do;
the Delta catalog would need to present the same way). Confirm the dynamic filter reaches
`TableFunctionInitInput.filters` for a Delta catalog scan before relying on it. This is additive on top of the
static file-pruning slice — build static first, add dynamic when the join-skipping win is wanted.

## The one real design decision — DELETE / UPDATE: rowid vs predicate

Our existing DML is **rowid-driven**: DuckDB scans with the filter, collects the **rowids** of matching rows,
and hands them to the catalog's delete (for SQL Server: `DELETE WHERE rowid IN (...)`). engineered-wood is
**predicate-/rewrite-driven**. Two ways to bridge, pulling the design differently:

1. **rowid = (file, row-index)** — the natural Delta address. Reuses our **entire** rowid-based DML path:
   DuckDB gives a rowid set → group by file → write **deletion vectors** for those positions → add/remove
   actions. Best fit for the existing machinery, but engineered-wood's public delete is predicate-only (the
   `DeletionVectorWriter` is internal to `DeleteAsync`), so this needs a **small engineered-wood addition**: a
   position-based delete ("apply a DV to these (file, rowindex) sets"). A scan must also surface a stable
   (file, rowindex) rowid (engineered-wood already addresses rows this way for DVs).

2. **predicate-based** — map the DELETE **filter** (`FilterNode → engineered-wood Predicate`, see below) and
   call `DeleteAsync` directly; engineered-wood owns the file rewrite / DV. No rowid, but it means **bypassing
   DuckDB's default rowid-driven delete** for this catalog (a more divergent DML path than SQL/DAX use).

**`FilterNode → Predicate` is clean and gap-free in the direction we need.** engineered-wood
(`EngineeredWood.Expressions`) has a real predicate model + an Arrow row evaluator
(`IRowEvaluator.EvaluatePredicate(Predicate, RecordBatch) → BooleanArray`), so a `Predicate` adapts to
`DeleteAsync`'s lambda in one line: `batch => evaluator.EvaluatePredicate(pred, batch)`. The map:

| our `FilterNode` | engineered-wood |
|---|---|
| `and` / `or` | `AndPredicate` / `OrPredicate` (both N-ary) |
| `compare` `=,<>,<,<=,>,>=` | `ComparisonPredicate` |
| `is_null` / `is_not_null` | `UnaryPredicate(IsNull/IsNotNull)` |
| `in` | `SetPredicate(In)` |
| `is_distinct` / `is_not_distinct` | `NullSafeEqual` (± a `NotPredicate` for polarity) |

The gaps a naive comparison surfaces (`StartsWith`, `IsNaN`, `True/False`, field-id binding) all live in the
*other* direction (engineered-wood features SQL can't represent) and don't bite us — `FilterNode` is the
subset. Our constants are indices into a separate Arrow value batch → resolve via `ArrowValueReader.ReadScalar`
→ `LiteralValue.Of(...)`. So the predicate path is a ~60-line tree walk regardless of which delete strategy
wins (it's also reusable for the UPDATE WHERE).

**UPDATE's SET clause** is the genuinely open part: engineered-wood's updater is `Func<RecordBatch,RecordBatch>`
(not per-column SET expressions). The WHERE reuses the predicate map; the SET needs either a **value**-expression
evaluator (confirm engineered-wood exposes `Expression → column`, not just `Predicate → bool`) or a
batch-transform we build from the bound SET assignments. DELETE is the cleaner target first.

## DML … RETURNING — BUILT (2026-10-31)

`DELETE` / `UPDATE` / `INSERT` / `MERGE … RETURNING` on Delta (`DeltaCatalog.Returning.cs`, capability
`dml_returning`; MERGE needs nothing of its own — each action operator runs in RETURNING mode and DuckDB appends
`merge_action`). The ABI is v98's `execute_modify_returning` and `insert_returning`; no ABI change.

- **The rows come from the READ-BACK, not from the change feed.** A DELETE reads the rows its row ids name at the
  scanned version (`ReadRowsByRowIds`, the read the buffered UPDATE already does), then deletes as before; an
  UPDATE reads the same way and substitutes the SET values (`MergeSetValues`, factored out of the buffered UPDATE, so
  the returned post-image and the one a buffered UPDATE writes are one computation); an INSERT returns its input in
  table order (a copy — the writer disposes the input). All of it before anything is written: a statement that
  cannot return its rows changes nothing.
- **Why not the change feed** (user-raised alternative): inside `BEGIN … COMMIT` the commit — and so the version to
  read — exists only at COMMIT; CDF would become a precondition with its write cost; and the change files would be
  an extra read of rows already in memory.
- **Refused, before writing:** rows written earlier in the same transaction (in files the scanned version does not
  hold — the read-back returns fewer rows than the row ids, `EnsureEveryRowRead`); an UPDATE after an ALTER in the
  same transaction; `INSERT … RETURNING` into a table with an IDENTITY column (assigned at commit).
- Costs one extra read of the affected rows (DELETE / UPDATE); without RETURNING nothing changes.
- Gate `verify_delta_returning` (hermetic, 164, on both engines): every statement also on a DuckDB table with the
  same expected rows, merge-on-read and copy-on-write tables, autocommit, ROLLBACK, COMMIT, RETURNING inside a CTE
  (`WITH u AS (UPDATE … RETURNING v) SELECT sum(v) FROM u`, and the "moved" `WITH m AS (DELETE … RETURNING *)
  INSERT INTO … SELECT * FROM m` — a DML statement may feed a query only from a CTE), the refusals. Mutants killed:
  an UPDATE returning the pre-image, a DELETE returning nothing, the row-count check removed.
  `verify_merge_into` §9 asserted the old refusal of MERGE … RETURNING and now asserts the returned row.
- engineered-wood's predicate DELETE / MERGE (#562 / #563, tracking #569) would not help: RETURNING forces reading
  the rows, and our MERGE is DuckDB's, lowered to the rowid operators.

## Transaction semantics caveat

engineered-wood commits **per write** (atomic version-N + conflict detection). A DuckDB multi-statement
`BEGIN…COMMIT` spanning several Delta writes is therefore **not** one atomic Delta transaction — Delta is
per-commit, no cross-table ACID. State this up front; it's a provider property, not a bug. (A single
INSERT/DELETE = one Delta commit = atomic, which covers the common case.)

## Host-FS write capability — probe findings (the commit-primitive blocker)

Before building any Delta write-back, `fabricator_fs_write_probe(base_path)` (a C++ spike in `fabricator_fs_spike.cpp`,
no ABI) exercises DuckDB's `FileSystem` write surface directly — the managed reverse-callbacks would forward to
these same calls, and the opener/secret path is identical, so it faithfully answers "is DuckDB's FileSystem
capable?" for local AND (when pointed at an `az://`/`s3://` prefix with a secret) object stores.

**Result on Windows local (`build/release/duckdb.exe`):** write / read-back / `FileExists` / `MoveFile`-to-new /
`RemoveFile` / `TryRemoveFile` / `CreateDirectory` all **work**. The blocker is the **commit primitive**:

- **`EXCLUSIVE_CREATE` is IGNORED on Windows local.** `WRITE|FILE_CREATE|EXCLUSIVE_CREATE` on an *existing* file
  **succeeded** (it should fail = put-if-absent). Root cause (`local_file_system.cpp`, Windows `OpenFile`):
  `FILE_CREATE → OPEN_ALWAYS`, `FILE_CREATE_NEW → CREATE_ALWAYS` (overwrite), and `flags.ExclusiveCreate()` is
  **not consulted** — there is no `CREATE_NEW` disposition. (The POSIX branch *does* map `FILE_CREATE | EXCLUSIVE_CREATE`
  → `O_CREAT | O_EXCL` = a real put-if-absent, so this is a Windows-local gap, not universal.)
- **`MoveFile` OVERWRITES the target** on every platform (POSIX `rename()` — with a source `//! FIXME: rename does
  not guarantee atomicity or overwriting target`; Windows `MoveFileExW`). So it is **not** a fail-if-exists commit
  primitive either.

**Implication.** engineered-wood's commit is `write temp → RenameAsync(temp, N.json)` and keys conflict detection
off the rename/target-exists check. On DuckDB's FileSystem that check **does not hold** (rename overwrites;
EXCLUSIVE_CREATE unreliable), so a Delta write-back through the host-FS bridge is **last-writer-wins on the version
file → silent lost commits** under concurrency. **So "fully implement the host filesystem" is necessary for the
data-file I/O but NOT sufficient for safe *concurrent* commits** — DuckDB's `FileSystem` abstraction does not expose
a portable put-if-absent / atomic-no-overwrite.

**Consequences for sequencing:**
- **Single-writer Delta write-back is fine** on this foundation (one committer, no race) — the realistic first target.
- **Safe concurrent commits need a primitive DuckDB FS doesn't give.** Options: (a) an external commit lock /
  coordinator (Delta-on-S3's historical DynamoDB pattern); (b) a dedicated put-if-absent **host callback that
  bypasses `FileSystem`** and uses the store's native conditional create (Azure `If-None-Match: *`, S3 conditional
  PUT, POSIX `O_CREAT|O_EXCL`) — i.e. don't route the commit through DuckDB's `MoveFile`; (c) accept single-writer.
**OneLake (`abfss://Test@onelake.dfs.fabric.microsoft.com/LH.Lakehouse/Files/test`) — full probe, validated
live (`azure`+`httpfs` autoloaded; service-principal azure secret):**
- write / read-back / `FileExists` / `RemoveFile` / `TryRemoveFile` / `CreateDirectory` all **work**.
- **`EXCLUSIVE_CREATE` IS HONORED on OneLake/ADLS DFS** — exclusive create on an existing file threw
  *"AzureDfsStorageFileSystem will not open file: … ExclusiveCreate specified while file already exists."*, and
  on a new path it succeeded. So the **put-if-absent commit primitive EXISTS on the real cloud target** (unlike
  Windows local, which ignores the flag). This is the key positive result.
- **`MoveFile` is NOT IMPLEMENTED on Azure DFS** — *"AzureDfsStorageFileSystem: MoveFile is not implemented!"*.
- Azure DFS writes are **sequential or at location=0 only** (no random mid-file writes) — fine for Parquet/JSON
  which are written sequentially.

**Conclusion (flips positive): safe concurrent Delta commits ARE achievable on OneLake through DuckDB's
FileSystem — but the commit must write `N.json` DIRECTLY with `EXCLUSIVE_CREATE`, never via temp+rename**
(MoveFile throws there). engineered-wood's `TransactionLog.WriteCommitAsync` hardcodes temp+rename, so a
write-back needs the commit routed through a direct exclusive-create instead — either a small engineered-wood
addition (a put-if-absent commit-write) or our own commit step that calls a put-if-absent host-FS write
(`WRITE|FILE_CREATE|EXCLUSIVE_CREATE`) and maps the throw to `DeltaConflictException` → reopen → retry.
- Caveat — the matrix is FS-specific: Windows local ignores `EXCLUSIVE_CREATE` (no guard) and `MoveFile`
  overwrites; POSIX local has `O_CREAT|O_EXCL` but `MoveFile` overwrites (FIXME); OneLake/ADLS honors
  `EXCLUSIVE_CREATE` but has no `MoveFile`. So the **commit path must be exclusive-create everywhere** (the one
  primitive that's safe on the cloud target), with local-Windows treated as single-writer/dev-only.
- The SP used was the Fabric-Warehouse service principal; it has OneLake Files read+write here, so one secret
  serves SQL endpoint + OneLake (matches the v39 foreign-secret reuse).

## Recommendation (sequenced; build on demand)

0. **Host-FS WRITE surface — DONE (ABI v48).** `FabricatorHostServices` gained `fs_open_write`(exclusive) /
   `fs_write` / `fs_close_write` / `fs_remove` / `fs_create_dir`(recursive); `DuckDbTableFileSystem` implements
   the write side (`CreateAsync`/`WriteAllBytesAsync`/`RenameAsync`/`DeleteAsync` + `DuckDbSequentialFile`). The
   commit's put-if-absent rides `EXCLUSIVE_CREATE` (since DuckDB `MoveFile` overwrites on local + is unimplemented
   on Azure DFS, `RenameAsync` is emulated as exclusive-create-copy → returns false on an existing target →
   engineered-wood maps to `DeltaConflictException`). `HostFsGlob` normalizes object-store 404 to empty.
   **Validated end-to-end on local AND a live OneLake lakehouse** by the `fabricator_delta_write_demo(path)` global
   host-FS table fn (writes a 5-row Delta table via engineered-wood, idempotent Overwrite, round-trips with
   `fabricator_delta_scan`) — `test/verify_delta_write.test`. Single-writer; concurrent commits are safe where
   `EXCLUSIVE_CREATE` is honored (OneLake/POSIX).
   - **Portability of engineered-wood output (validated with the REFERENCE reader, delta-kernel-rs via DuckDB's
     official `delta` extension).** engineered-wood's defaults are NOT readable by standard Delta/parquet tooling
     (incl. Microsoft Fabric); three fixes were required so a written table reads in delta-kernel-rs / DuckDB
     native / Fabric:
     1. **`metaData.format.options`** — engineered-wood omitted it when empty; it's non-nullable for strict
        readers. Fixed in engineered-wood `ActionSerializer` (always emit `"options":{}`).
     2. **`metaData.configuration`** — same (omitted when null). Fixed (always emit `{}`).
     3. **parquet `path_in_schema`** — engineered-wood's `ParquetWriteOptions.OmitPathInSchema` defaults `true`,
        dropping this REQUIRED column-chunk field → standard parquet readers throw `TProtocolException: Invalid
        data` (Apache-Thrift "required field missing"). Fixed on our side: write with
        `ParquetWriteOptions { OmitPathInSchema = false }`.
     With all three, delta-kernel-rs reads the table locally. (#1/#2 are engineered-wood-repo patches alongside
     the existing `ActionSerializer` fix; #3 is our write option.) NOTE: DuckDB's official `delta_scan` can't
     LIST a OneLake `_delta_log` (delta-kernel azure object_store + DuckDB-secret quirk: "No files in log
     segment") so it can't validate on OneLake — but our own reader does, and the local delta-kernel read proves
     the format. A table written before these fixes stays broken on its version-0 `metaData`; write a FRESH
     table.
1. **Folder-root `DeltaCatalog` + read — DONE (local; OneLake discovery caveat below).** `DeltaBackend` (3rd
   `IBackend`, name `"engineeredwooddelta"` + its one alias `"delta"` (the redundant `"deltalake"` was removed
   2026-07-29). **The two spellings are not interchangeable any more**: the requested name selects a
   default PROFILE via `DeltaBackend.NativeDefaultsFor` — `"delta"` ⇒ `native_read`/`native_write` both
   **on**, `"engineeredwooddelta"` ⇒ both **off** — which is why the name reaches the backend at all (the
   3-arg `IBackend.OpenCatalog` overload, a default-implementation interface method so the other backends
   are untouched). Registered explicitly in `BackendRegistry.Discover` since it lives
   in the Bridge alongside `DeltaReader`) + `DeltaCatalog : IBackendCatalog` (read-only this slice; writes
   throw). `ATTACH '/lake' AS lake (TYPE fabricator, PROVIDER 'delta')` → tables = immediate subdirs with a
   `_delta_log/` (globbed `<root>/*/_delta_log/*.json`), flat `main` schema; columns via `DeltaReader.GetSchema`;
   scan via `DeltaReader.Stream` with filter pushdown (projection left to DuckDB above). The host-FS **opener**
   is threaded into the catalog metadata path: `LoadCatalog`/`RefreshCache` now call `FabricatorSetActiveTxn`
   (which also sets the opener) before discovery, and `FetchTableColumns` already did. Validated on a LOCAL
   Delta root: `test/verify_delta_catalog.test` (17 — discovery, filter pushdown, aggregate, cross-table join).
   **OneLake table discovery uses the Fabric REST API** (the DuckDB azure glob can't recurse a OneLake
   `_delta_log` tree — duckdb-azure #174 — `<root>/*/_delta_log/…` throws `type must be string, but is null`).
   `DeltaCatalog.DiscoverTables` branches on `FabricLakehouse.IsOneLake(_root)`: OneLake →
   `TablesClient.ListTables`; **local / S3 keep the glob** (plain ADLS moved to a DFS directory walk on
   2026-08-02 — see the ⚠ note under "OneLake table discovery"). See the "OneLake table discovery" note
   near the top of this doc for auth (the ATTACH'd azure SP secret) + workspace/lakehouse resolution. Live Fabric
   validation pending.
2. **Write arbitrary data — DONE, both the function form AND the catalog (streaming) form.**
   - **Function form** (`fabricator_delta_write(<input>, path := '…')`): a connection-free GLOBAL host-FS
     **collector** (`DeltaWriteCollectorFunction`) that writes ANY input table (a DuckDB query result) to a Delta
     table at `path` (Overwrite), returning `(version, rows_written)`. It buffers the input (copying it out via an
     Arrow IPC round-trip — the operator frees each batch after consumption), then commits one Delta version
     through the shared `DeltaWriter` (OmitPathInSchema=false → Fabric-readable). The opener is threaded through
     the collector operator's Source `GetDataInternal` (where the C# `Collect` actually runs, sync-over-async on
     the pull thread — setting it only in Finalize was racy). Cost args ride as NAMED params (`Parameters` added
     to `IInOutFunction`/`ICollectorFunction`, surfaced via the handle-0 `GlobalFunctions.ParamSchema`).
     Validated local (`test/verify_delta_write.test`, official delta-kernel read-back) + a live OneLake managed
     table (`Tables/dbo/fabricator_query`, 20-row query result).
   - **Catalog (streaming) form — DONE** (`ATTACH … (TYPE fabricator, PROVIDER 'delta')`; `CREATE TABLE` / `INSERT
     INTO lake.t` / CTAS / COPY): the catalog INSERT/CTAS/COPY operators now stream straight to engineered-wood
     via the **existing streaming bulk path** (`begin_bulk`/`push_batch`/`complete_bulk` → `BulkSession` →
     `DeltaCatalog.BulkInsert`), exactly like the SQL Server / DAX backends — no separate global collector needed
     for the catalog case. **Opener threading:** the host-FS opener (`ClientContext*`) is set via
     `SetActiveOpener` immediately before `BeginBulk` in the insert/CTAS/COPY operators; `BulkSession` captures it
     at `begin_bulk` and **re-establishes `AmbientOpener.Current` on its background consumer thread** (alongside
     the txn id) — the opener stays valid until `complete_bulk`, which blocks on the consumer. `DeltaCatalog`:
     `createTable`/`replace` ⇒ `DeltaWriteMode.Overwrite` (CTAS/REPLACE: the table becomes exactly the query
     result), plain INSERT ⇒ `Append`; one Delta commit per statement. `CreateTable` writes an empty commit-0
     (schema only; PK/UNIQUE/DEFAULT ignored — Delta has no such constraints). `DeltaWriter.Materialize` does the
     Arrow IPC round-trip from the streamed `ChannelArrowStream` into retained batches for the single commit.
     Validated local: `test/verify_delta_catalog_write.test` (31 — CREATE/INSERT/append/CTAS/aggregate + DROP
     TABLE + detach/re-attach durability). **DROP TABLE** recursively deletes the table's `<root>/<table>/` folder.
     **Local/S3** use the host-FS callback `fs_remove_dir` (ABI v49 — DuckDB's `FileSystem::RemoveDirectory`,
     idempotent). **OneLake** uses a **direct ADLS Gen2 / OneLake DFS recursive delete** instead
     (`DropTable` branches on `FabricLakehouse.IsOneLake` → `FabricLakehouse.DeleteDirectory` →
     `DataLakeDirectoryClient.DeleteIfExistsAsync`, the Azure SDK, idempotent) — because DuckDB's azure FileSystem
     throws `AzureDfsStorageFileSystem: RemoveDirectory is not implemented!` (no recursive delete on the DFS
     endpoint), and the glob-files-then-`fs_remove` fallback is dead (the duckdb-azure mid-path-wildcard glob bug,
     PR #174, returns 0 rows at every OneLake level). The DFS delete uses the same SP `ClientSecretCredential` the
     catalog mints (the data files are still read/written through DuckDB's FileSystem; the DFS endpoint is used for
     listing + delete only). Validated live 2026-06-30 on `LH` (schema-enabled) and `LH_no_schema` (flat) — DROP
     succeeds and the table directory is confirmed gone via a DFS re-list. **ADD COLUMN — DONE**: a metadata-only
     commit (`DeltaTable.AddColumnAsync`) + read-side NULL backfill of old files (`BackfillMissingColumns`);
     validated local (`verify_delta_catalog_alter.test`, 81) + live on `LH`. **RENAME TABLE — DONE (OneLake only)**:
     the table is its folder + Delta logs are table-relative, so rename = move the folder; OneLake uses the DFS
     atomic native rename (`FabricLakehouse.RenameDirectory` → `DataLakeDirectoryClient.RenameAsync`, destination
     filesystem-relative without the workspace prefix). **local/S3 RENAME — DONE (ABI v50)** via a new host
     `fs_move_dir` → `FileSystem::MoveFile` (atomic dir rename on local; object stores throw cleanly if MoveFile
     is unimplemented). Validated live on `LH` + local (`verify_delta_catalog_schemas.test`). DROP/RENAME COLUMN + ALTER COLUMN TYPE stay unsupported (column mapping /
     rewrite). *(Superseded: RENAME/DROP COLUMN work on column-mapped tables, and since 2026-11-08 ALTER COLUMN TYPE
     is Delta type widening — metadata-only, `type_widening = true`; gate `verify_delta_type_widening`.)* **Multi-schema for local/S3 — `schemas true` ATTACH option (DONE)**: default is a FLAT main-only
     catalog (schema ignored → `db.staging.t` and `db.main.t` would collide at `<root>/t`); `schemas true` switches
     to the two-level `<root>/<schema>/<table>` layout (`SchemaLayout` drives `TablePath`/discovery/`CreateSchema`/
     `DropSchema`; globs `<root>/*/*/_delta_log/*.json`). OneLake ignores it (layout from the lakehouse flag). No
     ABI change (rides the v37 options-JSON forwarding). `verify_delta_catalog_schemas.test` (23). **Still
     unsupported** (clean error): raw exec; DROP SCHEMA outside `schemas` mode.
     **TIME TRAVEL — `FROM t AT (VERSION => n)` DONE** (C#-only; `SupportsTimeTravel` + the `AT`-clause→`spec.At`
     plumbing already existed for the SQL backend). `DeltaCatalog.ScanTable` honors `spec.At` →
     `DeltaReader.StreamAt`/`GetSchemaAt` (engineered-wood `ReadAtVersionAsync`), advertising the schema as of
     that version, with filter pushdown. DuckDB's `count(*)`-via-rowid on a time-travel scan routes to a
     version-aware rowid stream (`ReadAtVersionWithRowIdsAsync`). `AT (TIMESTAMP => ts)` is **opt-in via the
     `in_commit_timestamps true` ATTACH option** — engineered-wood resolves timestamps via the Delta
     inCommitTimestamps writer feature (not commit-file mtime, which is unreliable on object stores), so tables
     created with the option carry a per-commit timestamp and TIMESTAMP travel resolves; plain tables give a
     clean error and VERSION travel always works. delta-rs/delta-kernel (`delta_scan`) reads it. **Fabric OneLake
     conversion is GATED on a Fabric time-travel setting** (validated live): without it the writer-v7 table shows
     "Unable to identify these objects as tables or views"; with the workspace/lakehouse time-travel setting
     enabled (`LH2`) the converter accepts + registers the table. So `in_commit_timestamps` works on Fabric
     lakehouses with time-travel on, plus local/S3 + delta-rs/Spark; on a Fabric lakehouse without the setting use
     plain tables (VERSION travel). A commit-file mtime path (timestamp travel on plain tables, no writer-v7) is a
     lower-priority option. VERSION travel is universal. `verify_delta_catalog_time_travel.test` (47).
     **SNAPSHOTS / history — DONE: `<catalog>.delta.snapshots('<schema.>table')`** (DuckLake-style
     view). Catalog NAME (not a path; resolved to its handle, reusing the catalog's `TablePath`) + schema-qualified
     table (schema mandatory on schema-enabled, defaults to `main` flat). Returns `(version, timestamp, operation,
     operation_parameters)` from the `_delta_log` (engineered-wood `GetHistoryAsync`). New `MetadataKind.Snapshots`
     (additive, no ABI bump); C++ `SnapshotsBind` mirrors `ServerInfoBind`. **commitInfo is written on every
     commit by default** (engineered-wood `EnsureCommitInfo` always prepends operation + timestamp — standard,
     no protocol bump), so plain tables show a full operation/timestamp history (CREATE TABLE/WRITE per version),
     not just versions. **`AT (TIMESTAMP)` travel now works on plain tables too** — `GetTimestamp(CommitInfo)`
     reads `inCommitTimestamp ?? commitInfo.timestamp`, so the always-on commitInfo timestamp resolves a snapshot;
     the `in_commit_timestamps` feature is now only for the in-protocol monotonic guarantee (Spark/Fabric interop).
     Validated local + live Fabric (`LH2` ICT + a plain table on `LH_no_schema`).
     `verify_delta_catalog_snapshots.test` (28), `verify_delta_catalog_time_travel.test` (48).
     **Not built:** a per-row commit-version virtual column (needs Delta row tracking).

     **CHANGE DATA FEED (CDF) — DONE + VALIDATED LIVE ON FABRIC (2026-06-30).** ATTACH option
     **`change_data_feed true`** → tables CREATEd in the catalog declare the Delta `changeDataFeed` writer feature
     (writer-v7). INSERT/DELETE/UPDATE capture CDC change files: blind appends infer naturally; the rowid
     copy-on-write DELETE/UPDATE + DV-delete paths emit `_change_data/*.parquet` (Delete / UpdatePreimage /
     UpdatePostimage) — they already read the changed rows for the rewrite, so capture is essentially free.
     **Read** via **`<catalog>.delta.changes('<schema.>table', starting_version := n [, ending_version := m])`**
     (or `starting_timestamp`/`ending_timestamp`; the ending bound
     omitted/-1 ⇒ latest): the row-level feed with `_change_type` ++ `_commit_version BIGINT` ++
     `_commit_timestamp BIGINT` (epoch ms). New `MetadataKind.Changes=9` (additive, **no ABI bump**); C++
     `ChangesBind` mirrors `SnapshotsBind` (arg2 = `"from:to"`). **Two read-path fixes:** (1) the rowid-DML CDC
     capture must drop the VIRTUAL `_metadata.row_id` trailing column (`DeltaTable.DropVirtualRowId`, NOT
     `RowTrackingWriter.StripRowIdColumn` which targets the *physical* `__delta_row_id`) before writing the change
     file — otherwise the update_preimage batch carries 6 cols vs 5 elsewhere → schema mismatch across change
     batches → `arrow_ingest` SIGSEGV; (2) `DeltaReader.GetChanges` streams lazily (peek-first-batch for the
     schema; the table stays open for the whole enumeration — materializing then disposing it frees the batches'
     Arrow buffers, a use-after-free). **CDF-enabled guard:** engineered-wood's `CdfReader` silently INFERS
     changes from add/remove on a non-CDF table (misleading for copy-on-write), so `GetChanges` requires
     `CdfConfig.IsEnabled(config)` and throws "Change Data Feed is not enabled" otherwise (Spark
     `DELTA_CHANGE_DATA_FEED_NOT_ENABLED` parity). `verify_delta_catalog_changes.test` (45); live Fabric on
     `Test`/`LH` (`lake.dbo.fabricator_cdftest`: CTAS → DELETE → UPDATE → correct feed + snapshot operations).

     **CHANGES WITHOUT A FEED — `<catalog>.delta.diff` (2026-12-18).** Same bounds as `delta.changes`; returns the
     table's columns ++ `_change_type` (`insert` / `delete`): the rows that differ between the table before
     `starting_version` and at `ending_version`. `DeltaNativeReader.ReadDiff` lists both versions, takes the files
     that are on one side only or on both with another deletion vector, reads each side through the ordinary native
     scan at its own version (deletion vectors, column mapping, partition values; the two streams are inputs of one
     host query) and lets DuckDB take `EXCEPT ALL` both ways, so rows rewritten unchanged cancel. A file whose
     deletion vector only grew (merge-on-read DELETE/UPDATE) is read once, by its newly deleted positions (a semi-join
     on a bound `(fn, pos)` input + a `file_row_number` range), and those rows still go through the EXCEPT ALL;
     measured 2.0 s → 0.09 s locally and ~2 s → 0.3 s on S3 for 10 rows of a 2,000,000-row file. Refused when the
     columns differ between the two versions. For tables without a change data feed: a Fabric Warehouse's published
     tables (docs/ivm/07, the IVM Delta source uses it) or any table another engine wrote without the feature.
     `verify_delta_diff.test` (244; its last section, 40 calls under `fabricator_host_query`, is the
     probabilistic gate of known-limitations 1.43).

     **ROW TRACKING — DONE (STANDALONE ATTACH option).** ATTACH option **`row_tracking true`** → tables CREATEd
     in the catalog declare the Delta **`delta.enableRowTracking`** WRITER feature (writer-v7 + `domainMetadata`),
     **independent of `deletion_vectors`** and — unlike DV mode — WITHOUT a reader-v3 bump (`minReaderVersion`
     stays 1). Materializes stable per-row ids: each `add` carries `baseRowId` + `defaultRowCommitVersion`, so
     external consumers (Spark/Fabric) get stable ids + row-commit-versions. `DeltaCatalog._rowTrackingOnCreate`
     (parsed from the ATTACH options JSON like `deletion_vectors`) → `DeltaWriter.Create`/`Write(rowTracking:)`
     → `CreateConfig` adds a standalone `delta.enableRowTracking=true` branch (the existing DV→RT coupling is
     unchanged). **Our own DELETE/UPDATE still use the transient `(file,position)` rowid**, NOT the stable
     row-tracking id — see the note below — so DML behaves exactly as on a plain table (copy-on-write rewrite).
     `verify_delta_catalog_row_tracking.test` (33 — create declares the feature, CTAS materializes baseRowId,
     DELETE/UPDATE/INSERT unaffected). Regression: DV/write/delete/update suites unchanged.

     **Can the stable row-tracking id be used as the DML rowid?** Technically yes, but it is counterproductive
     and not done. Delta DELETE/UPDATE are ultimately **physical** — the copy-on-write rewrite (and the DV path)
     both need the row's `(file, position)` to know which file to rewrite and which positions to drop. The
     transient rowid IS that physical locator, computed at scan time for free. A stable row-tracking id would
     have to be **resolved back** to `(file, position)` via the per-file `baseRowId` ranges (extra bookkeeping)
     before any delete could act — buying nothing for DuckDB's model, where a single DML statement scans and
     mutates one atomic snapshot (the transient rowid is valid for exactly that window). The stable id only pays
     off for **cross-snapshot** identity (retry a delete after a concurrent writer changed the file set), which
     DuckDB's single-statement atomic scan→delete never needs. Recommendation kept: transient rowid for DML;
     `row_tracking true` is a **write-side interop feature** for external readers, not a DML mechanism.

     **NATIVE READ — DONE (`native_read true` ATTACH option, C#-only, NO ABI/C++; docs/multifile-delta.md
     slice 1e).** *(It was opt-in when built; since 2026-07-29 `PROVIDER 'delta'` defaults it ON — see the
     provider-profile note under slice 1 above.)* A plain `SELECT … FROM lake.main.t` sources its bytes through **DuckDB's own parquet reader**
     instead of engineered-wood's C# reader: `DeltaCatalog.ScanTable`'s plain-read branch runs
     `Host.Query("SELECT * FROM read_parquet([<exact active files>])")` (files via
     `DeltaReader.GetActiveFileUrisWithDv`; tuned decode + cross-file parallelism + `ExternalFileCache`, over
     `onelake://` for OneLake — the `fabricator_delta_native_scan` mechanism reused from the catalog). It is a pure
     **byte-source switch** — all catalog plumbing (three-part names, stats, DML, time travel) is untouched — and
     deliberately NOT the C++ `MultiFileReader`-from-the-catalog fold (that would need a pre-bound parquet scan out
     of `GetScanFunction`, and `TableFunctionBindInput` wants a live `Binder`+`TableFunctionRef` the catalog entry
     doesn't have → fragile/DuckDB-coupled). **Opt-in (default off) + read-only fallbacks:** a scan needing the
     transient rowid (UPDATE/DELETE), a time-travel scan (`AT`), or a table carrying **deletion vectors**
     transparently falls back to the C# reader (the native path has no DeleteFilter / rowid / snapshot logic). The
     pushed FILTER is not yet translated into the host SQL (no Delta-log/row-group pruning on this path — the C#
     reader still prunes), projection is left to DuckDB above the scan, and the bind-time COLUMNS schema must match
     `read_parquet` BY NAME (holds for engineered-wood/Spark plain tables; decimals align at `Decimal128`). The
     **full MultiFileReader-in-catalog fold** (native DeleteFilter for DV, dynamic join/TopN filter pushdown into
     row-groups, native rowid via `file_row_number`+path-sorted ordinal for DML, native time travel) is the heavier
     follow-up. `test/verify_delta_catalog_native_read.test` (53).

     **PARTITIONING + WRITE TUNING — DONE + VALIDATED LIVE ON FABRIC (ABI v51).** Two ways to declare partition
     columns: (1) the **native `CREATE TABLE [t] PARTITIONED BY (cols) [AS …]`** clause (DuckDB v1.5.4 parses it
     into `CreateTableInfo::partition_keys`; the clause precedes `AS` for CTAS) — the base
     `Catalog::SupportsCreateTable` rejects any partition_keys, so `FabricatorCatalog::SupportsCreateTable` is
     overridden to permit them (SORTED BY + WITH-options stay unsupported); C++ extracts the names
     (`fabricator::PartitionColumnsArg`, column-refs only) in the DDL `CreateTable` + CTAS (`FabricatorCtasInfo`) and
     passes a comma-separated `partition_columns` arg through **`create_table` + `begin_bulk`** (the ABI v51 bump —
     a signature change on both, provider-agnostic: SQL Server / DAX ignore it); (2) the session
     **`delta_write_options`** JSON setting's `partition_by` (used when there's no native clause). engineered-wood's
     `WriteAsync` lays out `<table>/<col>=<value>/*.parquet` + records `add.partitionValues`, and reads
     `Metadata.PartitionColumns` so a later INSERT/Append preserves the layout (partition columns take effect only
     at CREATE/CTAS). **Write tuning** (compression / row_group_size / bloom_filter_columns) is a per-catalog ATTACH
     default overlaid by the same `delta_write_options` JSON setting (setting wins per key); resolved by
     `DeltaCatalog.ResolveWriteSpec` → `DeltaWriteSpec` → `DeltaWriter.Options` → `ParquetWriteOptions`.
     engineered-wood's `ParquetWriteOptions` is delta-rs-class (per-column codec/encoding overrides, bloom filters,
     page version/size, float column order, KV metadata); our defaults auto-enable dictionary encoding + always
     collect min/max stats (driving file + row-group pruning), Snappy compression, bloom filters off — good
     defaults, nothing required. Validated: `verify_delta_catalog_partition.test` (54); native partitioning live on
     Fabric OneLake (`LH.dbo.fabricator_parttest`, `region=US/EU/APAC`).

     **ATOMIC PARTITION-OVERWRITE (`replace_where`) + SCHEMA MERGE (`merge_schema`) — DONE.** Two more
     `delta_write_options` keys (C#-only, no ABI). **`replace_where` = `{partcol:val,…}`**: an INSERT becomes an
     ATOMIC partition overwrite — engineered-wood `OverwritePartitionsAsync` (a new public entry over the private
     `WriteCoreAsync` core; `WriteAsync` is now a thin wrapper) removes exactly the files whose partition values
     match every entry + adds the new data, in **one Delta commit** (delta-rs static partition overwrite; delivers
     the atomic "truncate partition + insert" the two-statement `BEGIN; …; END` cannot — the Delta provider's
     BEGIN/COMMIT are no-ops, so multi-statement isn't atomic, but a single overwrite commit is). Guards: keys MUST
     be partition columns (`DeltaFormatException` otherwise — file-level removal is only exact for partition
     predicates, never a data-column predicate that could partially match a file), and the input must fall within
     the target partitions (else it errors rather than silently appending to an uncleared partition).
     `DeltaCatalog` applies it only to a plain INSERT (dropped for CREATE/CTAS/REPLACE, which rewrite the whole
     table).

     **SCHEMA EVOLUTION (`SCHEMA_MODE` COPY option) + true CREATE OR REPLACE — ABI v54.** DuckDB's INSERT binder
     rejects wider-than-table data *before* the provider (a front-end constraint), so schema evolution lives on
     **COPY** — COPY-TO isn't schema-checked, so arbitrary source schemas reach the provider. A `SCHEMA_MODE` COPY
     option threads through `begin_bulk` (the v54 `schema_mode` arg; SQL Server / DAX ignore it): **`merge`** =
     append + UNION (engineered-wood `AddColumnAsync` per incoming-new column, then Append; old rows NULL);
     **`overwrite`** = replace data + adopt the incoming source schema (drop/add/retype) via the new
     `DeltaTable.SetSchemaAsync` (a metadata-only `metaData` commit adopting the Arrow schema; no-op if identical;
     rejects column-mapping tables) then an Overwrite. **CREATE OR REPLACE / CTAS-replace is now a TRUE replace** —
     the Overwrite path always `SetSchemaAsync(incoming)`, so the table adopts EXACTLY the new schema (a dropped
     column is GONE, not a lingering NULL; a new column appears), matching DuckDB's drop+create + the SQL Server
     provider. This replaced the earlier confusing `merge_schema`-on-CREATE-OR-REPLACE band-aid. History-preserving
     (old versions keep their schema for time-travel). `DeltaSchemaMode` (None/Merge/Overwrite) on `DeltaWriteSpec`,
     resolved by `ResolveWriteSpec` (COPY `SCHEMA_MODE` > `delta_write_options` `schema_mode`/`merge_schema` > the
     `merge_schema` ATTACH option → Merge for append). Append-time evolution via INSERT stays `ALTER TABLE ADD
     COLUMN` (what dbt's `on_schema_change` uses). Validated: `verify_delta_catalog_overwrite_merge.test` (47); full
     Delta + SqlServer suites unregressed.

     **DECIMAL read + rowid-DML corruption — FIXED at the source (engineered-wood, no Bridge widening).** Two
     bugs, both in engineered-wood: (1) the parquet reader mapped a decimal to its physical width (INT32 → narrow
     Arrow `Decimal32`, INT64 → `Decimal64`); the VALUES are correct in C#, but the narrow Arrow decimal types are
     mishandled crossing the C-data-interface to DuckDB (read as 128-bit over the 4/8-byte buffer → e.g.
     `CAST(1.5 AS DECIMAL(2,1))` → `10.4`). DuckDB's native `read_parquet` reads the same files correctly, so only
     the read handoff was wrong → **`ArrowSchemaConverter.MakeDecimalType` now always emits the classic
     `Decimal128` (≤38) / `Decimal256` (>38)** regardless of physical width (the int32/int64 builders already
     sign-extend to any byteWidth, so it's lossless). (2) the copy-on-write survivor filter
     `DeletionVectorFilter.TakeRows` had no decimal case → `default: return source` passed the decimal column
     through UNFILTERED (all rows) → a row-count mismatch in the rewritten file (mispaired reads + a
     `ReserveValues` buffer overrun) → **`DELETE`/`UPDATE` on a decimal-column table corrupted/crashed**. Fixed by
     handling `Decimal128Array`/`Decimal256Array` in `TakeRows` via a byte-slice copy of the fixed-width value
     buffer (avoids `System.Decimal`'s 28-digit cap). With (1) the Bridge-side `DecimalWidening` is redundant and
     **removed**. Verified: `verify_delta_catalog_decimal.test` (47 — scan, filter/aggregate, INSERT, time-travel,
     DELETE, UPDATE, re-attach durability).
3. **DELETE — FINAL: copy-on-write + transient `(file,position)` rowid, PLAIN Delta (no features).** The
   detailed design below (row tracking + deletion vectors) is the SUPERSEDED first attempt — kept as the trail.
   Why it changed: Fabric's OneLake converter / Spark could not read our row-tracking + DV commits (first from
   missing protocol feature declarations — `domainMetadata` dep, `deletionVectors` reader-v3 — and then, even
   with a compliant protocol, because engineered-wood's inline DV byte format isn't Spark-decodable). Final
   design: write **plain Delta** (minReader 1 / minWriter 2, no features); the DuckDB rowid is a TRANSIENT
   `(fileOrdinal << 40) | rowPosition` (file ordinal in the path-sorted active set) computed at scan
   (`ReadAllWithRowIdsAsync`), and `DeleteByRowIdsAsync` decodes it → **copy-on-write** rewrite of each affected
   file (plain `remove`+`add`, no DV). Validated live on the schema-enabled `LH` lakehouse (`fabricator_deltest4`:
   v0 protocol minReader 1/minWriter 2/no features, DELETE = plain remove+add). The virtual-rowid C++ threading +
   `DeltaCatalog.ExecuteDelete` wiring are unchanged from the SUPERSEDED notes — only the rowid *meaning*
   (transient, not stable) and the delete *mechanism* (rewrite, not DV) changed. **(SUPERSEDED below:)** the rowid
   pattern via Delta row tracking (mirrors the SQL Server
   backend — reuses Fabricator's existing rowid DML operators wholesale, no OptimizerExtension / custom operator).
   **Key finding that drove this:** DuckDB does NOT expose the WHERE predicate at the catalog's `PlanDelete`/
   `PlanUpdate` hook (`LogicalDelete` retains only the table + a rowid-producing child plan), so a "capture the
   FilterNode" predicate-delete is unsafe (the pushdown filter is a superset; a residual filter would over-delete)
   AND would need a custom operator. The rowid pattern sidesteps all of that.
   - **engineered-wood additions — DONE** (`D:\repos\engineered-wood`, local working changes; the repo's
     row-tracking was write-only): (a) `DeltaTable.ReadAllWithRowIdsAsync(columns, filter)` — appends a trailing
     non-null Int64 `_metadata.row_id` column (the stable row-tracking id, captured after DV filtering,
     re-appended after transforms; `ReadFileAsync` gained an `includeRowId` flag that reads the materialized
     `__delta_row_id` physical column); (b) `DeltaTable.DeleteByRowIdsAsync(IReadOnlyCollection<long> rowIds)` —
     deletes by stable id via deletion vectors (reads each file's `__delta_row_id`, maps ids→positions, writes a
     DV + RemoveFile/add). Both require `delta.enableRowTracking=true`. Builds clean.
   - **Fabricator wiring — DELETE DONE** (`test/verify_delta_catalog_delete.test`, 28): (1) `DeltaCatalog.CreateTable`/
     `BulkInsert` enable `delta.enableRowTracking=true` (catalog-created tables only; the global write
     collector/demo leave it OFF for max delta-kernel compatibility); (2) `DeltaCatalog.GetMetadata(RowId)` returns
     `_metadata.row_id` IFF the table has row tracking (external/legacy tables → no rowid → DML cleanly disabled);
     (3) **virtual-rowid threading in C++** — the rowid machinery resolved rowid names to INDICES into the user
     column list (`fabricator_schema_entry.cpp`), but `_metadata.row_id` is NOT a user column (surfacing it as one
     would break INSERT). So when `FetchRowIdColumns` returns names absent from the schema, they're a **virtual
     rowid**: `FabricatorTableEntry` + `ArrowStreamBindData` carry the NAMES (not indices) in `virtual_rowid_columns`,
     `HasRowId()`/`GetVirtualColumns()`/`GetRowIdColumns()` honor them, `BuildScanSpec` adds them to the fetch list
     when rowid is requested, `arrow_ingest` resolves their result positions BY NAME for `BuildRowId`
     (rowid_type=BIGINT for a single virtual col), and `BuildModifyTarget` uses the virtual names + BIGINT. SQL
     Server is unaffected (its rowid names always resolve to real columns; the virtual branch never fires —
     `verify_proc_inout`/`verify_time_travel`/`verify_columnstore` green); (4) `DeltaCatalog.ScanTable` streams via
     `StreamWithRowIds`/`ReadAllWithRowIdsAsync` (advertising `_metadata.row_id`) when the spec requests it;
     (5) `DeltaCatalog.ExecuteDelete` collects the `_metadata.row_id` keys → `DeleteByRowIdsAsync`. NO ABI change.
   - **UPDATE — REMAINING** (next): `DeltaCatalog.ExecuteUpdate` → an engineered-wood `UpdateByRowIdsAsync(ids,
     newValuesByRowId)` that rewrites affected files substituting the SET columns (the `updater` analog keyed by
     row id; the SET values arrive via the existing rowid-UPDATE operator as the leading `set_count` columns).
4. MERGE/UPSERT — out of scope (engineered-wood doesn't implement it; could be composed delete+append,
   non-atomic).

**Net:** the folder-as-catalog-root + read + INSERT + CREATE is a small, well-fitting slice that reuses the
provider architecture wholesale; DELETE/UPDATE is where the one real choice (rowid→DV vs predicate, + UPDATE
SET) lives. Build when a Delta write-back need is concrete (the DirectLake-write path is the likely driver).

## Appendix — records moved verbatim from CLAUDE.md (2026-09-18)

CLAUDE.md carried these as-built records inline until it grew to 10,776 lines — a file loaded into every
session's context. They are moved here VERBATIM; CLAUDE.md keeps each entry's summary head plus a pointer to
this section. The one edit made on the way: a link that pointed into the docs directory is rewritten relative
to this directory, so it still resolves from here.

- **EVERY DELTA TABLE WAS PLANNED WITH NO CARDINALITY — FIXED 2026-08-17 (C#-only, no ABI; user-flagged).**
  `DeltaTableBinding.ApproximateRowCount()` returned `null`, so `FabricatorScanCardinality` returned
  `nullptr` and `EXPLAIN` showed **no `~N rows` line at all** on any Delta scan (verified by mutation — the
  estimates vanish from the plan entirely). It now sums the LOG: `add.GetNumRecords()` per active file minus
  `add.DeletionVector?.Cardinality`, so it opens **no data file and no DV file**, and it is **EXACT** despite
  the interface's name because the log is the authority on which rows are live. Gate
  `verify_delta_statistics` **27** (hermetic), two mutants each killed at its own section.
  - **⚠⚠ IT SHIPPED A SIGSEGV AND ITS OWN GREEN TIER RUN WAS LUCK — FIXED 2026-08-17 (C++, one call).**
    Making this crossing DO IO exposed that `FabricatorTableEntry::BuildScanFunction` called
    `FetchTableStats` with **NO ambient established**, which was correct while the answer came from
    provider state alone (SQL Server reads DMVs over the txn's CONNECTION; Delta reported nothing). Opening
    the table reaches the host FileSystem through the OPENER, and with none set the managed side falls back
    to the last `ClientContext *` it saw — a DANGLING POINTER once that connection is gone. MEASURED:
    `verify_delta_catalog_transactions` on the CODEC leg crashed **5 runs in 6** with `0xC0000005` inside
    `HostFs.Glob`; **0 in 6** with `ApproximateRowCount` reverted to `null`, which is what attributes the
    crash to the IO rather than to the statistic. Fixed with `FabricatorSetActiveTxn` (the pair — the crash
    proves only the opener, but `table_stats` is CONNECTION-using on SQL Server, so a leftover txn ambient
    is the same latent class). Exactly the hazard `DuckDbTableFileSystem`'s own comment predicts about its
    cached-opener fallback, and the one that made `RollbackTransaction` set an opener once rollback did IO.
    - ⚠ **No deterministic gate exists** — the failure needs an ambient that is provably stale, which no
      statement can arrange. The transactions suite is the empirical backstop (5-in-6); the guarantee is
      structural.
    - **⚠ AND THE DIAGNOSIS COST TWO SELF-INFLICTED WRONG ANSWERS, both worth remembering.** (1) The
      attribution experiment PUBLISHES a mutant bridge; I restored the SOURCE and did not REPUBLISH, so the
      next three results — including an 8-of-8 I read as proof the fix worked, and a tier failure I read as
      a regression the fix caused — all measured the mutant. **A managed change is not in effect until
      `publish-managed.ps1` has run; the binary, not the file, is what the test loads.** (2) From that
      contaminated failure I concluded the txn ambient made stats read PENDING (statless) files and wrote a
      detailed explanation into a permanent code comment. Tested afterwards: false — statistics passes at
      27 either way. **Deleted rather than softened.**
  - **⚠ THE STUB'S COMMENT WAS WRONG IN BOTH HALVES, and that is the transferable part.** It read: *"No
    row-count statistics surfaced (a snapshot COULD sum file stats, but nothing consumes it yet and
    enumeration must stay cheap — §3 item 5)."* (a) The CONSUMER had existed all along —
    `FabricatorScanCardinality` → `NodeStatistics`, and **SQL Server had been feeding it** from
    `sys.dm_db_partition_stats` since the callback was written. (b) Enumeration never asks: the host fetches
    stats LAZILY in `BuildScanFunction`, i.e. only for a table about to be SCANNED, whose open the
    transaction's shared cache then serves — §3 item 5 is about entry materialization, which this is
    deliberately kept off. **A stub whose comment says "nothing consumes this yet" is a claim about a
    consumer, and it ages the moment somebody wires one. Check the consumer, not the comment.**
  - **The arithmetic is the SAME one `DeltaNativeReader.LiveRowCount` already used** for the partition-only
    batched form, where it was measured against ground truth on live Fabric tables (89 files ⇒ 659,278; a
    200-file table with DVs ⇒ 9,968). What is trusted is `numRecords`, the writer's declared count — the same
    contract Delta's own log-answered `count(*)` rests on; the DV term is a cardinality the descriptor
    STATES, so the vector's positions are never decoded.
  - **NULL IS ALL-OR-NOTHING**: one active file whose writer declared no `numRecords` makes the whole answer
    unknown rather than a silent under-count. Delta's own rule for its `count(*)` optimization, and the right
    one here because the consumer is the PLANNER — an estimate wrong by an unknown amount steers join
    ordering worse than the absence DuckDB already handles. ⚠ NOT gated: constructing a stats-less file from
    SQL is not possible (`AddFile.GetNumRecords`'s own doc names the shape — a checkpoint written with
    `delta.checkpoint.writeStatsAsJson=false`).
  - **⚠ THE ESTIMATE IS FETCHED ONCE PER CATALOG ENTRY AND A DML DOES NOT EVICT IT**, so within one session
    it stays at its first value (measured: 1500 → DELETE 200 → still 1500; a fresh ATTACH reports 1300).
    Same as SQL Server, harmless because this feeds costing only — but a gate written without the re-attach
    asserts the STALE number and passes for the wrong reason, which is why §2 detaches.
  - **NDV stays EMPTY and that is a genuine ABSENCE, not an omission**: a Delta `add`'s stats carry
    min/max/nullCount per column but NO distinct count, so there is nothing in the log to report. Pinned
    INDIRECTLY (§5) — an equality filter falls to DuckDB's DEFAULT 20% selectivity, so 20 000 rows estimate
    4 000; the day someone reports NDV that becomes 400 and the section fails.
  - **⛔ MIN/MAX IS DECIDED AND CLOSED — WE REPORT THE APPROXIMATE ROW COUNT ONLY (user, 2026-08-17: "we
    should only return approx row count as the other are too dangerous"). Do NOT re-open it as "the obvious
    next one"; read the three reasons below first, because two of them were only found by trying to justify
    building it.** The decision needed no code change — the row count is what ships and min/max was already
    `CreateUnknown` — so what was done instead is DURABILITY: `FabricatorScanStatistics`'s comment used to
    justify withholding bounds with a SQL-SERVER-SPECIFIC reason ("sampled, possibly-stale stats are not
    exact bounds"), which invites precisely the wrong inference — that a provider whose stats ARE exact may
    report them. It now carries the real, provider-agnostic reasons (comment-only, proven by the masking
    check, no rebuild). **NDV STAYS on SQL Server**: it feeds `cardinality_estimator.cpp`'s join-order
    denominators, i.e. the same estimation-only class as the row count, so dropping it would cost plan
    quality for no safety gain.
    - **⚠ The history of how the risk was mis-priced, kept because each step was wrong in a different way.
      My first write-up (in this entry and in commit `199b850`'s message) OVERSTATED it ON A FALSE PREMISE —
      user-corrected with "yes but we still prune the files with EW", which is decisive: the trust is ALREADY
      EXTENDED.**
    `DeltaFilePruner` SKIPS files on exactly these stats, and skipping a file that does contain matches is a
    wrong ANSWER — so reporting them to DuckDB extends no new trust, it re-uses an existing one.
    - **The claim that was wrong: "string stats are TRUNCATED (32 chars) ⇒ a truncated max is NOT an upper
      bound".** Read the writer: `StatsCollector.TruncateMaxString` returns *the prefix with its last
      incrementable char bumped by one* and **returns null — omitting the stat — when no char can be
      incremented**; `TruncateMinString` backs off a surrogate pair so the prefix stays a lower bound. EW's
      own evaluator states the invariant: *"Truncated bounds are still safe (stored_min ≤ actual_min,
      stored_max ≥ actual_max)"*. They are WIDENED bounds, not raw truncations.
    - **Verified in DuckDB before conceding, because the two uses are not obviously equivalent** — and all
      three checks came out safe: (a) outward widening is sound for BOTH filter directions (`ALWAYS_FALSE`
      needs `v ∉ [min',max']`, which widening only makes rarer; `ALWAYS_TRUE` for `x > 5` needs `min' > 5`
      and `min' ≤ true_min`, which implies it) — widening can only make the optimizer conclude LESS;
      (b) `compressed_materialization.cpp` also reads min/max, to pick a NARROWER physical type, where the
      dangerous direction is a bound too NARROW (values overflow) — widening never does that; (c) **strings
      are fine too**: DuckDB keeps only an **8-byte prefix** (`MAX_STRING_MINMAX_SIZE`) and `CheckZonemap`
      compares `MinValue(max_len, size)` bytes, i.e. a PREFIX comparison — which is what makes DuckDB's own
      truncation sound and composes correctly with an already-incremented bound.
    - **⚠ A CONSTRAINT THAT SURVIVES: EW prunes PER FILE, DuckDB needs an AGGREGATE.** Min-of-mins /
      max-of-maxes is a bound only if EVERY active file carries the stat — one stats-less file and the
      table-wide range bounds nothing, which is exactly where `compressed_materialization` would then choose
      an overflowing type. Same all-or-nothing rule the row count already uses, from the same walk.
    - **⚠⚠ AND THAT WAS NOWHERE NEAR SUFFICIENT — the user asked "could explicit txn + DML +
      read-your-own-writes make these statistics produce a false result set?" and the answer for min/max is
      YES, by TWO routes, both MEASURED 2026-08-17. This is the objection that actually holds, and it is not
      the one I first raised.** The reason "we already prune with EW" does not transfer: **EW's pruner is
      immune because its BOUNDS and its ROWS come from the SAME snapshot** — pending rows never reach it —
      while DuckDB's filter pruning would sit **ABOVE our read-your-own-writes overlay**, so its bounds must
      be sound for the OVERLAID result, not for the snapshot they were read from.
      - **ROUTE A — buffered DML inside a transaction.** Committed `x ∈ [1,100]`; `BEGIN; INSERT VALUES
        (1000); SELECT count(*) WHERE x > 500;` correctly returns **1** (the overlay), while the log-derived
        stats describe only the committed files (`Estimated Cardinality: 100`). Reported bounds `[1,100]`
        ⇒ `FILTER_ALWAYS_FALSE` ⇒ **0 rows instead of 1**, silently.
      - **ROUTE B — no transaction at all, and WORSE for that reason: the ENTRY STATS LATCH.** Stats are
        fetched ONCE per catalog entry (`stats_fetched_` in `BuildScanFunction`) and a DML never evicts the
        entry. MEASURED: after a fully COMMITTED autocommit `INSERT VALUES (1000)`, the entry still reports
        100. Stale bounds outlive the write that invalidated them. ⚠ **This is the same latch documented one
        commit earlier as "harmless because this feeds costing only" — true of the row count, correctness-
        fatal the moment min/max joins it.**
      - ⇒ the gate list for the slice is (1) WITHHOLD bounds for any table with pending buffered writes in
        this transaction (or widen over the pending files, which we would have to stat ourselves), (2)
        INVALIDATE the entry's cached stats on DML — nothing does that today, deliberately — and only then
        (3) the all-files-have-stats rule.
      - **⚠ AND THE SHARPEST CONSUMER IS NOT FILTER PRUNING — it is `CanUsePerfectHashAggregate`**
        (`plan_aggregate.cpp:117`), which requires `NumericStats::HasMinMax` and SIZES A HASH TABLE from
        `Max - Min`. Reporting min/max puts EVERY integer GROUP BY column on that path, where a too-narrow
        bound is worse than a wrong filter decision. `CreateUnknown` — what we report today — is the
        `return false` that keeps us out (`if (!NumericStats::HasMinMax(nstats)) return false;`).
      - **⚠⚠ THE LATCH IS A SQL SERVER PROBLEM TOO — user-observed 2026-08-17, and their framing is SHARPER
        than the Delta one: "an other external process could invalidate the sql server stats and the duckdb
        catalog is then stale".** Correct, and it generalises the finding out of Delta entirely.
        `stats_fetched_` is a ONE-SHOT latch on an entry that lives for the SESSION
        (`fabricator_table_entry.hpp:99`, whose own comment says "Cached for the entry's lifetime").
        - **Today: plan quality, NOT correctness, on BOTH providers** — and for the same structural reason as
          the Delta row count: only `estimated_cardinality` (never `max_cardinality`) and
          `SetDistinctCount` (never min/max) are reported, and every consumer of those is estimation
          (`cardinality_estimator.cpp` uses distinct counts for join-order denominators).
        - **Three ways the SQL Server case is WORSE than ours:** (a) the staleness driver is a THIRD PARTY,
          so the window is unbounded AND unobservable — another process loading 100M rows leaves us costing
          against the first scan's numbers and nothing here can notice; (b) the existing invalidation covers
          **DDL, not DML** by construction (`mssql_exec_invalidate_cache` is a DDL heuristic); (c) a stats
          fetch there is 2 round trips, which is exactly WHY it was latched — so the fix is not simply
          "re-read per bind".
        - **Escape hatch that already exists and was undocumented for this purpose:**
          `fabricator_refresh_cache('<cat>')` / `fabricator_invalidate_cache('<cat>','<regex>')` rebuild the
          entry, so `stats_fetched_` resets and the next scan re-reads. Added to the README, because a user
          hitting bad plans after an external load had no way to know statistics were cached at all.
        - ⇒ **stats invalidation is a PROVIDER-AGNOSTIC PREREQUISITE of the min/max slice, not a nicety.**
          Shapes worth weighing: report bounds only when provably current (fetched within the SAME statement
          — abandoning the latch for bounds specifically, which is always safe since withholding is safe); a
          provider-declared "stats are cheap" capability on the v71 capability JSON, letting Delta re-read
          per bind (free-ish — it is opening the table anyway and the per-txn cache serves it) while SQL
          Server keeps the latch; or a TTL. **The general lesson, third time in this thread: the latch was
          designed against a payload that could not be wrong, and every argument for it silently assumed
          that property.**
      - **The row count is UNEXPOSED, and now shown structurally rather than asserted**: `FabricatorScan
        Cardinality` uses the ONE-ARG `NodeStatistics(idx_t)`, which sets `has_max_cardinality = false`, so
        we supply only the ESTIMATE and never the hard upper bound that IS correctness-bearing
        (`read_file.cpp` sets that one; `propagate_join` multiplies maxima). Corroborated by the most extreme
        wrong estimate reachable: a table CREATED INSIDE THE TRANSACTION reports **cardinality 0** while
        `count(*)` returns **5**, right answer.
    - Incidentally: `DeltaFilePruner.IsMinExact`/`IsMaxExact` are hardcoded `true` with NO comment against a
      writer that widens. Checked for unsoundness — the only two rules consulting exactness are the
      `min == max == v` shapes, and outward widening forces `min' = max' = v ⇒ true min = max = v`. Sound
      but undocumented; NOT a defect to report.
    - What the build still costs (why it is a slice, not a follow-on line): typed bounds have to cross the
      `table_stats` JSON faithfully per type family and be rebuilt into `BaseStatistics` C++-side
      (`NumericStats::SetMin/SetMax`, `StringStats::SetMin/SetMax` — both `DUCKDB_API`), plus the null flags
      (never claim no-nulls unless every file reports `nullCount = 0`), plus a gate whose job is proving no
      row is dropped. **The generalisable lesson: I priced a risk from ONE side of a boundary. The other
      side — our own pruner — had been paying it for months.**
  - Observable only through `EXPLAIN (FORMAT json)`'s `"Estimated Cardinality"`: it never changes an ANSWER,
    so no row assertion can see it. ⚠ `EXPLAIN` cannot be used as a subquery source (`Parser Error`), so the
    gate uses the sqllogictest `<REGEX>:` form on the `physical_plan` row, as DuckDB's own explain tests do.
