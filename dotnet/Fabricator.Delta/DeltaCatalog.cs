// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using EngineeredWood.DeltaLake.Table;
using EngineeredWood.TableFormat;
using Microsoft.Extensions.Logging;

namespace Fabricator.Bridge;

/// <summary>
/// The Delta Lake provider backed by <b>engineered-wood</b> (the 3rd <see cref="IProvider"/>, after SQL Server
/// and DAX): a Delta <b>folder</b> is an ATTACH-able catalog root —
/// <c>ATTACH '/lake' AS lake (TYPE fabricator, PROVIDER 'engineeredwooddelta')</c> (or an <c>abfss://…</c>
/// OneLake/ADLS prefix). The provider name is <c>engineeredwooddelta</c> to distinguish it from a future
/// delta-rs/delta-kernel-backed provider; <c>delta</c> and <c>deltalake</c> remain aliases. Tables = subdirs
/// with a <c>_delta_log/</c> (flat <c>main</c> schema, or per-lakehouse schemas on a schema-enabled OneLake
/// lakehouse). Connection-free: all IO goes through DuckDB's FileSystem via the host callbacks (local / az:// /
/// s3:// + DuckDB secrets), reusing <see cref="DeltaReader"/>. Full read + write DML — CREATE/INSERT/CTAS/COPY/
/// DROP, DELETE (copy-on-write or opt-in deletion vectors), UPDATE (copy-on-write), OCC retry for concurrent
/// writers — all reuse the provider-agnostic C++ catalog machinery. See docs/delta-catalog.md.
/// </summary>
public sealed class DeltaBackend : IProvider
{
    public string Name => "engineeredwooddelta";

    // `delta` is an alias for RESOLUTION only — the two names select different DEFAULT PROFILES (see
    // NativeDefaultsFor). The primary name distinguishes this engineered-wood-backed provider from a future
    // delta-rs production provider.
    public IEnumerable<string> Aliases => new[] { "delta" };

    /// <summary>
    /// The name → DEFAULT PROFILE table. Both names reach the same catalog; they differ only in what
    /// <c>native_read</c> / <c>native_write</c> default to when the ATTACH does not say.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>PROVIDER 'delta'</c> ⇒ <b>native on</b>: DuckDB's parquet reader and writer move the bytes while
    /// engineered-wood owns the <c>_delta_log</c>. This is the production path — it is the one with bounded-memory
    /// streaming writes, and it is the ONLY one that can recluster a liquid-clustered table, because that rewrite's
    /// global ORDER BY relies on DuckDB's SPILLING sort (engineered-wood has no external sort).
    /// </para>
    /// <para>
    /// <c>PROVIDER 'engineeredwooddelta'</c> ⇒ <b>native off</b>: pure engineered-wood, its own parquet codec on
    /// both sides. Keeps a single-dependency path for driver-level testing and for exercising the codec itself.
    /// </para>
    /// <para>
    /// An explicit ATTACH option always wins, in either direction — <c>PROVIDER 'delta', native_write false</c>
    /// and <c>PROVIDER 'engineeredwooddelta', native_read true</c> both do what they say. An ATTACH that names
    /// NO provider (the default backend) gets the conservative profile, since nothing asked for the hybrid.
    /// </para>
    /// </remarks>
    internal static (bool Read, bool Write) NativeDefaultsFor(string? requestedProvider) =>
        string.Equals(requestedProvider?.Trim(), "delta", System.StringComparison.OrdinalIgnoreCase)
            ? (true, true)
            : (false, false);

    // Session-level write tuning applied just before each CREATE/INSERT/CTAS/COPY, modeled as a JSON object so a
    // single setting carries several knobs (and is easy to extend). Keys: "compression" (snappy|zstd|gzip|brotli|
    // lz4|uncompressed|…), "row_group_size" (int rows), "bloom_filter_columns" (string[] dotted paths),
    // "partition_by" (string[] — applied at CREATE/CTAS; a native PARTITIONED BY clause overrides it),
    // "replace_where" ({partcol:val,…} — an INSERT becomes an ATOMIC partition-overwrite of the matching
    // partition(s)), "schema_mode" ("merge"|"overwrite" — append+union / replace+adopt-schema; also the COPY
    // SCHEMA_MODE option) / "merge_schema" (bool, legacy alias for schema_mode=merge on append).
    // Overlays the per-catalog ATTACH defaults (compression / row_group_size / bloom_filter_columns / merge_schema).
    // Read by DeltaCatalog from ProviderSettingsStore at write time — see docs/delta-catalog.md "Write tuning".
    public const string WriteOptionsSetting = "delta_write_options";

    public IEnumerable<ProviderSetting> Settings => new[]
    {
        new ProviderSetting(WriteOptionsSetting, ProviderSettingType.Varchar, Default: null,
            Description: "Delta write options as JSON (compression, row_group_size, bloom_filter_columns, partition_by, replace_where, merge_schema), applied to CREATE/INSERT/CTAS."),
    };

    // CATALOG-BOUND macros: bound into every discovered schema of an attached catalog, so they resolve as
    // db.<schema>.fab_*(…). Static because the declaration is a compile-time property of the provider, and
    // read by DeltaCatalog.GetMetadata(CatalogMacros) — never assembled into SQL, so a Delta catalog (which has
    // no SQL engine at all) can declare them, and declaring them touches no storage.
    //
    // Every body here is deliberately SELF-CONTAINED — pure expressions, or a query over a DuckDB built-in.
    // That is not decoration: DuckDB captures no search path when it expands a macro, so an unqualified table
    // reference would resolve against the CALLER's catalog/schema rather than this one. A body that must read
    // its own catalog's tables belongs in an ISqlTableFunction, which is handed the ATTACH alias.
    internal static readonly IReadOnlyList<CatalogMacroDefinition> DeclaredCatalogMacros = new[]
    {
        // Plain scalar. The case nothing else in the stack serves cheaply: a catalog-scoped SCALAR helper.
        // sqlgen (ISqlTableFunction) is table-valued only, and a catalog scalar function (ICatalogScalarFunction)
        // marshals every call across the ABI — this crosses NOTHING at runtime, the binder just expands it.
        new CatalogMacroDefinition("__all__", "fab_pct",
            "CREATE MACRO fab_pct(part, whole) AS "
            + "CASE WHEN whole IS NULL OR whole = 0 THEN NULL ELSE round(100.0 * part / whole, 2) END"),
        // Named parameter with a DEFAULT — proves the full CREATE MACRO grammar survives the catalog path, not
        // just the simple form (and per §1.3, a defaulted parameter also accepts a POSITIONAL argument).
        new CatalogMacroDefinition("__all__", "fab_clamp",
            "CREATE MACRO fab_clamp(v, lo := 0, hi := 100) AS least(greatest(v, lo), hi)"),
        // TABLE macro (AS TABLE …) — a different DuckDB catalog type (TABLE_MACRO_ENTRY) reached through the
        // TABLE_FUNCTION_ENTRY lookup, so it exercises the other half of the host's dispatch.
        new CatalogMacroDefinition("__all__", "fab_numbers",
            "CREATE MACRO fab_numbers(n) AS TABLE SELECT i AS n FROM range(n) t(i)"),
    };

    // Catalog-bound VIEWS (ABI v77). Same local-declaration mechanism as the macros above — and the reason
    // they are worth having beside them is the one thing a macro cannot do: DuckDB binds a view body against
    // the VIEW's own catalog and schema, so an UNQUALIFIED reference in a body below resolves HERE. That is
    // exactly what the macro comment above says a macro body must never rely on.
    internal static readonly IReadOnlyList<ViewDefinition> DeclaredCatalogViews = new[]
    {
        // Self-contained: the always-valid case, and the one that proves a declared view is a RELATION
        // (enumerable in duckdb_views(), selectable, usable wherever a table is).
        new ViewDefinition("__all__", "fab_view_info",
            "CREATE VIEW fab_view_info AS SELECT 'fabricator' AS provider, 'delta' AS kind"),
        // Reaches a CATALOG-BOUND MACRO declared into the same schema — i.e. the body resolves a name that
        // exists only inside this catalog. It works because the view binder re-points the entry retriever at
        // this catalog+schema, which is the whole §5.2 claim, demonstrated on something always present.
        new ViewDefinition("__all__", "fab_view_numbers",
            "CREATE VIEW fab_view_numbers AS SELECT n, n * n AS squared FROM fab_numbers(10)"),
        // ⚠ DELIBERATELY references a table that need not exist. Nothing is bound until the view is USED, so
        // this declaration is fine at ATTACH, is enumerable, and resolves the moment a table of that name
        // appears in this catalog's schema — which is both the declaration-order contract and the proof that
        // an unqualified TABLE reference lands in this catalog rather than the caller's. Until then, using it
        // is an ordinary binder error naming the missing table.
        new ViewDefinition("__all__", "fab_view_probe",
            "CREATE VIEW fab_view_probe AS SELECT * FROM fab_view_source"),
    };

    /// <summary>
    /// The provider's catalog views. Same <c>__all__</c> sentinel and the same reason as the macros: a Delta
    /// root's schema names are folder names, unknown until ATTACH.
    /// </summary>
    public IEnumerable<ViewDefinition> CatalogViews => DeclaredCatalogViews;

    /// <summary>
    /// The provider's catalog macros. The declarations use the sentinel schema <c>__all__</c>, which
    /// <see cref="DeltaCatalog"/> expands to every schema it discovered — a Delta root's schema names are not
    /// known until ATTACH (they are folder names), so a static declaration cannot name them.
    /// </summary>
    public IEnumerable<CatalogMacroDefinition> CatalogMacros => DeclaredCatalogMacros;

    // Catalog-bound custom FUNCTIONS (as opposed to the macros above): real C# that runs per call, marshaled
    // over the ABI. Same `__all__` sentinel, same reason. Unlike the SQL-Server catalog these are not
    // discovered from a server — the provider declares them — so the kind-6 stream is built in memory
    // (see FunctionsMetadata).
    //
    // Deliberately NOT a static list: every function here exists BECAUSE it needs catalog context (the
    // attach root, and on OneLake the workspace/item + credential resolved at ATTACH). A static registry
    // would force that context into every call's arguments, which is precisely the ergonomics the
    // catalog-bound form buys us. Built per catalog by DeltaCatalog.BuildFunctionSet.

    // The connstr IS the folder root. Data-file IO is via DuckDB FS secrets (the opener). An azure SP secret on
    // a OneLake ATTACH additionally authenticates the Fabric REST API used to list tables (the glob bug
    // workaround) — carry its fields to the catalog as a credential marker on the root (mirrors the DAX provider).
    public string BuildConnectionString(
        string secretType, IReadOnlyDictionary<string, string> fields, string baseConnString)
    {
        // ANY abfss:// root, not just OneLake. The fields carry the STORAGE credential, which is what selects
        // the direct-SDK filesystem — and with it the only commit primitive that is actually atomic on ADLS
        // (duckdb-azure's ExclusiveCreate is a client-side existence check; measured losing 7 of 48 concurrent
        // commits, mostly silently). On a OneLake root the same fields additionally authenticate the Fabric
        // REST + Unity-Catalog endpoints used to enumerate tables.
        // An onelake:// root takes the same marker: there it authenticates the directory-walk discovery
        // (AdlsTableDiscovery over the OneLake DFS endpoint), the only consumer on such a root, since every
        // other use of the storage credential is gated on an abfss:// root. Without it discovery falls back to
        // globbing every commit file of every table (measured: 23,383 files per ATTACH on a Warehouse).
        if (secretType.Equals("azure", System.StringComparison.OrdinalIgnoreCase)
            && (AdlsPath.IsAdlsGen2(baseConnString) || FabricLakehouse.IsOneLakeScheme(baseConnString)))
        {
            return FabricLakehouse.AppendCredMarker(baseConnString, fields);
        }
        // An s3 secret on an s3:// ATTACH: carry its fields so the commit rename runs a REAL
        // conditional PUT through the AWS SDK (httpfs never passes If-None-Match — without this,
        // S3 catalogs are single-writer). Data IO stays on the host-FS/opener path.
        if (secretType.Equals("s3", System.StringComparison.OrdinalIgnoreCase)
            && baseConnString.TrimStart().StartsWith("s3://", System.StringComparison.OrdinalIgnoreCase))
        {
            return S3CommitCredential.AppendMarker(baseConnString, fields);
        }
        return baseConnString;
    }

    // The two-argument form cannot know which name was written, so it takes the conservative profile. Reached
    // only by a caller that predates the three-argument overload (the host always passes the name).
    public IProviderCatalog OpenCatalog(string connectionString, string optionsJson) =>
        new DeltaCatalog(connectionString, optionsJson, (false, false));

    public IProviderCatalog OpenCatalog(string connectionString, string optionsJson, string requestedProvider) =>
        new DeltaCatalog(connectionString, optionsJson, NativeDefaultsFor(requestedProvider));
}

/// <summary>An ATTACH'd Delta folder catalog. Lazy: holds the root path; all FS access happens during metadata
/// discovery / scan, using the active host-FS opener (<see cref="AmbientOpener"/>, set by the host before each
/// catalog metadata + scan + bulk-write call).</summary>
public sealed partial class DeltaCatalog : IProviderCatalog
{
    internal const string MainSchema = "main";
    // The stable row-tracking id surfaced as the DuckDB rowid for UPDATE/DELETE (a VIRTUAL column — not part
    // of the user schema). Matches EngineeredWood.DeltaLake.RowTracking.RowTrackingConfig.VirtualRowIdColumn.
    // OUR DuckDB-facing virtual rowid column. Deliberately NOT engineered-wood's
    // TransientRowAddress.ColumnName ("_ew_row_address"): the two were the same string until upstream
    // separated them, because EW's trailing column carried a snapshot-scoped ADDRESS under Spark's name for
    // the STABLE row id. This name is the one DuckDB binds (and the one _metadata.row_id means to Spark, which
    // is what our virtual columns surface); EW's is an internal encoding we decode on this side.
    internal const string RowIdColumn = "_metadata.row_id";
    // Transient rowid packing. We do NOT define the split: engineered-wood's TransientRowAddress owns it, and
    // we must agree with it rather than merely match a literal — the codec read path renames EW's
    // `_ew_row_address` to RowIdColumn and passes ITS packed value straight through to DuckDB, so decoding
    // with our own copy of "40" would silently mis-read if the split ever moved. Our own pending-file
    // ordinals (PendingOrdinalBase and up) live in the same space for the same reason.
    private readonly string _root; // normalized (forward slashes), no trailing slash
    // For a OneLake root: the Fabric REST API credential (from the ATTACH'd azure SP secret) used to list
    // tables (and, for a schema-enabled lakehouse, an Entra SQL token). Null for local/S3/ADLS (glob discovery)
    // or when no secret was supplied.
    private readonly Azure.Core.TokenCredential? _fabricCredential;
    // For an abfss:// root ATTACHed with an azure SECRET: the STORAGE credential (Entra token OR shared key).
    // Distinct from _fabricCredential above, which is the Entra-only REST/Unity-Catalog credential and is null
    // for a shared-key account. Non-null => IO takes the direct-SDK AdlsGen2TableFileSystem, whose commit
    // rename is a real conditional PUT; null => the host-FS path, where the commit guard does NOT hold
    // (measured — see WarnIfUnguardedRemoteWrite).
    private readonly AdlsCredential? _adlsCredential;
    // For an s3:// root ATTACHed with an s3 SECRET: the commit-rename conditional-PUT credential
    // (multi-writer safety). Null => host-FS rename (single-writer, the documented httpfs caveat).
    private readonly S3CommitCredential? _s3Credential;

    // The open catalogs that hold a storage credential, so a component with no ATTACH of its own (ducklake_delta_sync)
    // can commit through the same conditional-PUT filesystem for a path under one of their roots. See
    // CredentialsFor.
    private static readonly List<DeltaCatalog> _withCredentials = new();

    /// <summary>
    /// The storage credentials of the open Delta catalog whose root is the longest prefix of <paramref name="path"/>,
    /// or null when no catalog with a credential covers it. A credential belongs to an account, so a root that
    /// contains the path is enough; the longest one wins when several do.
    /// </summary>
    internal static (AdlsCredential? Adls, S3CommitCredential? S3)? CredentialsFor(string path)
    {
        string p = Normalize(path).TrimEnd('/') + "/";
        DeltaCatalog? best = null;
        lock (_withCredentials)
        {
            foreach (var c in _withCredentials)
            {
                if (p.StartsWith(c._root + "/", System.StringComparison.OrdinalIgnoreCase)
                    && (best is null || c._root.Length > best._root.Length))
                {
                    best = c;
                }
            }
        }
        return best is null ? null : (best._adlsCredential, best._s3Credential);
    }
    // Lazily-resolved OneLake shape (schema-enabled flag + discovered tables); null for non-OneLake roots.
    private FabricLakehouse.OneLakeInfo? _oneLake;
    private bool _oneLakeResolved;
    // ATTACH option `deletion_vectors true`: tables CREATED in this catalog enable DV + row tracking (so their
    // DELETEs use deletion vectors). DELETE on ANY table still follows that table's own delta.enableDeletionVectors
    // config, so external DV tables are honored regardless of this flag.
    private readonly bool _deletionVectorsOnCreate;
    // ATTACH option `row_tracking true`: tables CREATED here enable the Delta delta.enableRowTracking WRITER
    // feature standalone (independent of deletion_vectors). Stable row ids + row_commit_version for external
    // consumers (Spark/Fabric). NOTE: our own DELETE/UPDATE still use the transient (file,position) rowid — the
    // physical locator the DV/copy-on-write delete needs — NOT the stable id (see docs/delta-catalog.md).
    private readonly bool _rowTrackingOnCreate;
    // ATTACH option `in_commit_timestamps true`: tables CREATED in this catalog enable the Delta
    // delta.enableInCommitTimestamps WRITER feature, so AT (TIMESTAMP => ts) time travel can resolve a timestamp
    // to a version (engineered-wood reads inCommitTimestamp, not commit-file mtime). VERSION travel works without it.
    private readonly bool _inCommitTimestampsOnCreate;
    // ATTACH option `change_data_feed true`: tables CREATED here enable delta.enableChangeDataFeed, so DELETE/UPDATE
    // write _change_data files and delta.changes(...) returns a correct row-level change feed.
    private readonly bool _changeDataFeedOnCreate;
    // ATTACH option `variant_shredding` (default TRUE): tables CREATED here with a VARIANT column enable
    // delta.enableVariantShredding, so DuckDB may shred their variant files. `false` opts the catalog out; the
    // per-table WITH (variant_shredding = …) overrides either way.
    private readonly bool _variantShreddingOnCreate;
    // ⚠ BOTH FLAGS BELOW COME FROM ONE ATTACH OPTION, `schemas` = 'none' | 'onelevel' | 'nested' (see
    // ParseSchemasOption). It used to be two booleans, `schemas` and `nested_schemas`, which spelled three
    // states with four combinations — `nested` silently won when both were set. They stay two fields because
    // every layout test reads them as such; what changed is that they can no longer both be true.
    //
    // `schemas 'onelevel'` (= `schemas true`): a NON-OneLake root (local/S3/plain-ADLS) uses a two-level
    // <root>/<schema>/<table> layout so DuckDB schemas other than "main" map to subfolders (discovery, CREATE,
    // DROP all schema-aware). Default 'none' = the flat <root>/<table>, "main"-only layout. Ignored for OneLake
    // (its layout is driven by the lakehouse's schema-enabled flag, not this option).
    private readonly bool _schemas;
    // `schemas 'nested'`: the directory tree UNDER the root IS the schema tree, to any
    // depth — a directory holding a `_delta_log` is a TABLE, anything else is one more schema level. This is
    // what makes DuckDB 2.0's `cat.a.b.t` resolve (docs/nested-schemas.md); the host only offers that syntax
    // when the capability doc below declares `supports_nested_schemas`, which this option is what turns on.
    //
    // ⚠ It GENERALISES 'onelevel' rather than replacing it: a one-level layout discovers at depth 1 exactly as
    // 'onelevel' does. 'onelevel' stays its own value because the two are NOT equivalent at depth 1 — this one
    // declares `supports_nested_schemas`, which changes how DuckDB resolves a dotted name, and its discovery
    // walks the whole tree where 'onelevel' globs exactly two levels.
    // ⚠ OPT-IN, and it must stay so. Recursing by DEFAULT would reclassify any non-table directory sitting
    // beside the tables of an EXISTING two-level lakehouse as a schema, which is a catalog-shape change
    // nobody asked for.
    // ⚠ REFUSED on a OneLake root: Fabric's Tables/ area is defined as exactly two levels, so offering a
    // syntax that resolves to nothing there would be worse than not offering it.
    private readonly bool _nestedSchemas;
    // Per-catalog write-tuning DEFAULTS from the ATTACH options (overlaid by the session delta_write_options
    // setting at write time). Null => engineered-wood's default. See ResolveWriteSpec.
    private readonly string? _defaultCompression;
    private readonly int? _defaultRowGroupSize;
    private readonly IReadOnlyList<string>? _defaultBloomColumns;
    private readonly long? _defaultRowGroupSizeBytes;
    private readonly long? _defaultRowGroupsPerFile;
    private readonly long? _defaultDictionarySizeLimit;
    private readonly long? _defaultFileSizeBytes;
    private readonly DeltaParquetVersion _defaultParquetVersion;
    private readonly int? _defaultCompressionLevel;
    private readonly double? _defaultBloomFilterFpp;
    // ATTACH option `merge_schema true`: an append whose incoming data has columns absent from the table
    // auto-evolves the schema (nullable AddColumn) before writing. Overridable per statement via the
    // delta_write_options setting's "merge_schema". (replace_where is per-statement only — the setting.)
    private readonly bool _mergeSchemaOnWrite;
    // ATTACH option `native_read true` (docs/multifile-delta.md slice 1e): a plain SELECT reads the table's data
    // files through DuckDB's NATIVE parquet reader (read_parquet over the exact active file set, run on the host
    // engine via Host.Query — tuned decode + cross-file parallelism + ExternalFileCache, over onelake:// for
    // OneLake) instead of engineered-wood's C# parquet reader. Opt-in (default off). Read-only: a scan that needs
    // the transient rowid (UPDATE/DELETE), a time-travel scan, or a table carrying deletion vectors transparently
    // falls back to the C# reader (the native path has no DeleteFilter / rowid / snapshot logic — those are
    // follow-ups). Purely a byte-source switch inside ScanTable — no C++/ABI change.
    private readonly bool _nativeRead;
    // ATTACH `snapshot_cache` (default true): see DeltaCatalog.SnapshotStore.cs.
    private readonly bool _snapshotCache;
    // ATTACH `scan_units` (default true): the native read answers a scan as units when the host offers threads
    // (SET fabricator_scan_units); `scan_unit_min_bytes` is the smallest unit (default 32 MiB) — DeltaNativeReader.Units.
    private readonly bool _scanUnits;
    private readonly long? _scanUnitMinBytes;

    /// <summary>Whether this catalog reads natively (read_parquet) — consulted by the bound table's
    /// virtual-columns answer, which only exists under the native reader.</summary>
    internal bool NativeRead => _nativeRead;
    // ATTACH option `native_write true` (docs/native-delta-write.md): INSERT/CTAS/append data files are produced
    // by DuckDB's native parquet writer (COPY … TO … FORMAT parquet) instead of engineered-wood's codec; the
    // _delta_log commit stays in engineered-wood. Opt-in (default off); DELETE/UPDATE rewrites are a later slice.
    private readonly bool _nativeWrite;
    // ATTACH `delete_trusts_statistics` (default false, engineered-wood's DeleteTrustsStatistics): a predicate
    // DELETE may remove a file UNREAD when its statistics prove every row matches. Off by default, as in Spark:
    // a wrong bound costs a skipped read when pruning but DELETED ROWS here.
    private readonly bool _deleteTrustsStatistics;
    // ATTACH option `column_mapping 'name'|'id'|'none'` (default NAME — Fabric-T-SQL-endpoint-compatible;
    // the endpoint rejects id-mode tables): tables CREATED in this catalog enable Delta
    // column mapping — physical column names (col-<guid>) decoupled from logical names, so a later RENAME/DROP
    // COLUMN is a metadata-only commit. engineered-wood's CreateAsync assigns the physical names + bumps the
    // protocol (reader v2 / writer v5). Our read (physical→logical alias / EW RenameByFieldId) + write (EW codec
    // RenameToPhysical / SetParquetFieldIds) already handle mapped tables. Only affects table CREATION.
    private readonly EngineeredWood.DeltaLake.Schema.ColumnMappingMode _columnMappingMode;

    // ATTACH option `pushdown_filters 'none'|'static'|'dynamic'|'all'` (duckdb-delta parity) — how much of
    // the query's filters this catalog's scans consume:
    //   none    — no pushdown at all (pure fallback: DuckDB filters everything above the scan).
    //   static  — the bind-time filter is pushed BEST-EFFORT for engineered-wood file/row-group/bloom
    //             pruning (superset-safe; DuckDB re-applies). The codec default.
    //   dynamic/all — the scan declares filter_pushdown=true: DuckDB hands the live TableFilterSet (static +
    //             dynamic JOIN filters) and ERASES the statics from the plan. native_read applies it EXACTLY inside
    //             read_parquet (spec.native_filter; capability exact_filter_pushdown). The codec engine prunes with
    //             it (files, row groups, bloom filters) and the HOST re-applies every filter per chunk, natively and
    //             on every scan thread (capability superset_filter_pushdown, as SQL Server and ADBC) — it used to
    //             apply the SQL per batch through a host query (HostBatchFilter), which MEASURED 62.2 s against
    //             43.0 s on TPC-H SF10 on MinIO, the per-batch query alone 10 s of Q1. 'dynamic' is accepted as an
    //             alias of 'all' on this provider. The native_read default. native_read downgrades to 'static'
    //             when host queries are unavailable.
    private enum PushdownMode { None, Static, Exact }

    /// <summary>The <c>schemas</c> ATTACH option: how the directory tree under a non-OneLake root maps to
    /// DuckDB schemas.</summary>
    private enum SchemaMode { None, OneLevel, Nested }
    private readonly PushdownMode _pushdownMode;

    // THIS CATALOG's transactions (slices 4b/4c): one DeltaTransaction per DuckDB transaction that touched
    // this catalog, holding one DeltaTableBinding per table — the append/DML buffers, the explicit-BEGIN
    // mark, the snapshot pin and the open-table reuse in ONE object per (txn, table) (was: the txn buffer's
    // outer map + the process-global static DeltaTxnScope registry). Buffers flush as ONE Delta commit per
    // table at CommitTransaction; RollbackTransaction discards. In autocommit the flush fires at statement
    // end = today's per-statement commit. PER CATALOG on purpose: a transient catalog
    // (ExternalTableRouting) committing under the user's ambient id can no longer release an ATTACHED
    // catalog's pins for the same DuckDB transaction. Initialized in the constructor because the factory
    // captures `this` (a bound table reaches the opener/scan core through its owner's catalog).
    private readonly TransactionManager<DeltaTransaction> _txns;

    /// <summary>The transaction object for <paramref name="txnId"/> IF it exists — read-only consultation
    /// (never creates; txn 0 = "no transaction" is never tracked).</summary>
    private DeltaTransaction? TryTxn(long txnId) => txnId != 0 ? _txns.TryGet(txnId) : null;

    /// <summary>Is <paramref name="txnId"/> an explicit user BEGIN..COMMIT transaction? False for
    /// autocommit (including txn 0). Reads the flag off the live transaction object.</summary>
    private bool IsExplicitTxn(long txnId) => txnId != 0 && _txns.TryGet(txnId) is { IsExplicit: true };

    /// <summary>The ambient transaction object, CREATED if absent (like the old static registry's For():
    /// the first read-path crossing is a legitimate creator, or an autocommit statement's schema open would
    /// never cache and the 195-of-291-seconds redundant-replay shape would return). Null when no
    /// transaction is ambient.</summary>
    private DeltaTransaction? AmbientTxn()
    {
        long t = AmbientTransaction.Current;
        return t != 0 ? _txns.GetOrCreate(t) : null;
    }

    /// <summary>The ambient transaction's BOUND TABLE for <paramref name="path"/> — what the catalog
    /// threads into the static DeltaReader/DeltaNativeReader entry points for pin + open-table reuse
    /// (replacing 4b's scope threading; the bound table IS the read scope since 4c). Null when no
    /// transaction is ambient — the callee then opens untracked and the caller owns the disposal.</summary>
    internal DeltaTableBinding? ReadBound(string path) => AmbientTxn()?.GetOrCreate(path);

    /// <summary>
    /// Per-file statistics for the snapshot the SCAN of <paramref name="path"/> would read (ABI v95), or null
    /// when they cannot stand in for it. Resolves the version the way <see cref="ScanNative"/> does — an
    /// explicit AT, else the transaction's pin, else latest (and SEEDS the pin, so every later reference in
    /// the statement or transaction reads the version these statistics describe).
    /// </summary>
    /// <remarks>⚠ NULL WHILE THE TRANSACTION HAS ANYTHING PENDING ON THE TABLE. A scan overlays buffered
    /// appends, deletes and a pending ALTER; the log knows none of them, and a COUNT answered from it would
    /// silently miss this transaction's own writes.</remarks>
    internal IReadOnlyList<FileStatistics>? PartitionStatistics(string path, TableAt? at)
    {
        long txn = AmbientTransaction.Current;
        if (!TryResolveMetadataRead(path, at, "partition stats", out var unit, out var value, out bool seed))
        {
            return null;
        }
        var (files, version) = DeltaReader.GetFileStatistics(Opener(), path, unit, value, ReadBound(path));
        if (files is null)
        {
            return null;
        }
        if (seed && !SeedPin(txn, path, version))
        {
            // A concurrent reference pinned a different version first; these describe the wrong one.
            return null;
        }
        _log.LogDebug("delta partition stats {Path} v{Version}: {Count} files", path, version, files.Count);
        return files;
    }

    /// <summary>
    /// The scan plan for <paramref name="path"/> (<see cref="ITableBinding.PlanScan"/>, ABI v101): the active data
    /// files of the snapshot the scan would read as <see cref="FilePart"/>s — deleted positions, partition values as
    /// constants, the row id and row tracking as virtual columns — so the host reads them with DuckDB's own parquet
    /// reader instead of this provider's scan. Resolves and seeds the version exactly as
    /// <see cref="PartitionStatistics"/> does.
    /// </summary>
    /// <remarks>Declines (the host then scans as before) for what the plan cannot express yet: a pending write in
    /// the transaction, the codec engine, a mapped struct inside a list or map, a binary partition column, nested timestamps (a naive file timestamp
    /// would be cast in the session zone) and VARIANT.</remarks>
    internal ScanPlan PlanScan(string path, TableAt? at)
    {
        static ScanPlan Declined(string reason) => ScanPlan.Decline(reason);
        if (!_nativeRead)
        {
            return Declined("native_read is off");
        }
        long txn = AmbientTransaction.Current;
        if (IsExplicitTxn(txn))
        {
            // the scan records its pushed predicate as the read set; a plan does not know it yet and would read the
            // WHOLE table, which turns a concurrent append the predicate excludes into a conflict
            // (verify_delta_catalog_transactions:517 under serializable)
            return Declined("explicit transaction");
        }
        if (!TryResolveMetadataRead(path, at, "file plan", out var unit, out var value, out bool seed))
        {
            return Declined("the transaction has pending writes on the table");
        }
        var listing = DeltaReader.ListNativeScanFiles(Opener(), path, unit, value, prune: null, _log,
                                                      bound: ReadBound(path));
        if (listing.LogicalToFieldId is not null && listing.TableSchema is { } idTable
            && idTable.Fields.Any(f => MappedInsideCollection(f.Type, false)))
        {
            // id mode: the element of a list or map has its own field id (delta.columnMapping.nested.ids), not said yet
            return Declined("column mapping 'id' with a struct inside a list or map");
        }
        // partition columns are not in the data files: each file's values come from the log (as text; the host casts
        // them to the column type). A binary partition value's text form is not its bytes.
        foreach (var column in listing.PartitionColumns)
        {
            if (listing.TableSchema?.Fields.FirstOrDefault(f => f.Name == column)?.Type is
                EngineeredWood.DeltaLake.Schema.PrimitiveType { TypeName: "binary" })
            {
                return Declined("binary partition column");
            }
        }
        if (listing.TableSchema is { } schema
            && schema.Fields.Select(f => UnsupportedForFilePlan(f.Type, topLevel: true)).FirstOrDefault(t => t is not null)
                is { } type)
        {
            return Declined("column type " + type);
        }
        if (seed && !SeedPin(txn, path, listing.Version))
        {
            return Declined("a concurrent reference pinned another version");
        }
        // where each column is stored, when it is not under its own name (column mapping 'name'), struct members too
        Dictionary<string, StoredColumn>? stored = null;
        if (listing.LogicalToFieldId is not null && listing.TableSchema is { } idSchema)
        {
            // id mode: the parts are matched by field id, members included — what survives a rename and a foreign
            // writer's own physical names (as the native reader's id-keyed map)
            stored = new Dictionary<string, StoredColumn>(StringComparer.Ordinal);
            foreach (var field in idSchema.Fields)
            {
                stored[field.Name] = FieldIds(field);
            }
        }
        else if (listing.LogicalToPhysical is not null || listing.MappedSchema is not null)
        {
            stored = new Dictionary<string, StoredColumn>(StringComparer.Ordinal);
            foreach (var field in (listing.MappedSchema ?? listing.TableSchema)?.Fields
                                  ?? (IReadOnlyList<EngineeredWood.DeltaLake.Schema.StructField>)System.Array.Empty<EngineeredWood.DeltaLake.Schema.StructField>())
            {
                stored[field.Name] = StoredNames(field, listing.LogicalToPhysical?.GetValueOrDefault(field.Name));
            }
        }
        // the row id (the file's first row id + its position, engineered-wood's encoding) and row tracking (the
        // materialized column where a file stores one and the row has a value, else baseRowId + position / the default
        // commit version — DeltaNativeReader.RowTrackingExpr)
        var virtualColumns = new Dictionary<string, ScanVirtualColumn>(StringComparer.Ordinal)
        {
            ["rowid"] = new ScanVirtualColumn(AddRowNumber: true),
            [DeltaNativeReader.RowTrackingIdColumn] = new ScanVirtualColumn(listing.MaterializedRowIdName, AddRowNumber: true),
            [DeltaNativeReader.RowTrackingVersionColumn] = new ScanVirtualColumn(listing.MaterializedRowCommitVersionName),
        };
        // the key a partition value is stored under in the log: the PHYSICAL name under column mapping — in id mode too,
        // where LogicalToPhysical is not set (a NULL for every partition, measured, until it came from the schema)
        var partitionKeys = listing.PartitionColumns.ToDictionary(
            c => c,
            c => listing.LogicalToPhysical?.GetValueOrDefault(c)
                 ?? listing.TableSchema?.Fields.FirstOrDefault(f => f.Name == c)?.Metadata
                     ?.GetValueOrDefault("delta.columnMapping.physicalName")
                 ?? c,
            StringComparer.Ordinal);
        bool hasTimestamp = listing.TableSchema?.Fields.Any(f => f.Type is
            EngineeredWood.DeltaLake.Schema.PrimitiveType { TypeName: "timestamp" }) == true;
        var parts = new List<ScanPart>(listing.Files.Count);
        long rows = 0;
        bool rowsKnown = true;
        foreach (var f in listing.Files)
        {
            // the live row count from the log (records minus deleted), when every file states its records
            if (f.NumRecords is { } n)
            {
                rows += Math.Max(0, n - f.Dv.Length);
                if (n > 0 && f.Dv.Length >= n)
                {
                    continue; // every row deleted: the file contributes nothing (as in the native reader)
                }
            }
            else
            {
                rowsKnown = false;
            }
            Dictionary<string, string?>? constants = null;
            if (listing.PartitionColumns.Count > 0)
            {
                // partition columns are not in the data files: the file's values from the log
                constants = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var column in listing.PartitionColumns)
                {
                    constants[column] = DeltaNativeReader.LookupPartitionValue(f.PartitionValues, column,
                                                                                partitionKeys[column]);
                }
            }
            var values = new Dictionary<string, long?>(StringComparer.Ordinal)
            {
                ["rowid"] = TransientRowAddress.Pack(f.Ordinal, 0),
                [DeltaNativeReader.RowTrackingIdColumn] = f.BaseRowId,
                [DeltaNativeReader.RowTrackingVersionColumn] = f.CommitVersion,
            };
            // ⚠ SPIKE (FABRICATOR_FILE_SCAN_STREAM_PARTS=1): every other DV-free file of an unmapped table is a stream
            // part, read by this provider (ReadPart) instead of by DuckDB — the stand-in for a format DuckDB cannot read.
            // Unmapped means no stored names at all: id mode sets no LogicalToPhysical, and ScanFilePart reads by
            // logical name. Nor a `timestamp` column: ScanFilePart returns the file's type, and a naive file under it
            // (a DuckLake 'utc' mirror) needs the UTC reading the file scan gives a file part.
            ScanPart part = StreamPartsSpike && f.Dv.Length == 0 && stored is null && !hasTimestamp && f.Ordinal % 2 == 1
                ? new StreamPart(f.Uri)
                : new FilePart(f.Uri) { Size = f.SizeBytes is > 0 ? f.SizeBytes : null, DeletedRows = f.Dv };
            parts.Add(part with { Constants = constants, VirtualValues = values });
        }
        _log.LogDebug("delta scan plan {Path} v{Version}: {Count} parts", path, listing.Version, parts.Count);
        return new ScanPlan
        {
            Parts = parts,
            RowCount = rowsKnown ? rows : null,
            StoredColumns = stored,
            VirtualColumns = virtualColumns,
        };
    }

    /// <summary>The parts of <see cref="PlanScan"/> that may hold a row matching <paramref name="filter"/>
    /// (<see cref="ITableBinding.PartsMatching"/>): the same snapshot, listed with the filter as engineered-wood's file
    /// pruner — the log's statistics and partition values, with the native reader's rules (a millisecond Spark
    /// timestamp max widened, a column widened from float unbounded). Null when it cannot tell.</summary>
    internal IReadOnlyCollection<string>? PartsMatching(string path, TableAt? at, FilterNode filter,
                                                        IArrowArrayStream? filterValues)
    {
        if (!_nativeRead || IsExplicitTxn(AmbientTransaction.Current))
        {
            return null;
        }
        EngineeredWood.Expressions.Predicate? prune;
        try
        {
            prune = new DeltaFilterBuilder(ReadFilterValues(filterValues)).Build(filter);
        }
        catch
        {
            return null; // a shape the pruner cannot take: read every part
        }
        if (prune is null)
        {
            return null;
        }
        // the version the plan was made at: its pin (an autocommit statement pins at bind) or the AT clause
        if (!TryResolveMetadataRead(path, at, "file prune", out var unit, out var value, out _) || unit is null)
        {
            return null;
        }
        var listing = DeltaReader.ListNativeScanFiles(Opener(), path, unit, value, prune, _log, bound: ReadBound(path));
        _log.LogDebug("delta file prune {Path} v{Version}: {Count} files may match", path, listing.Version,
                      listing.Files.Count);
        return listing.Files.Select(f => f.Uri).ToList();
    }

    private static readonly bool StreamPartsSpike =
        Environment.GetEnvironmentVariable("FABRICATOR_FILE_SCAN_STREAM_PARTS") == "1";

    /// <summary>The rows of a stream part (<see cref="ITableBinding.ReadPart"/>): here a data file read through a
    /// host query — the spike's stand-in for a format DuckDB cannot read itself.</summary>
    internal IArrowArrayStream ScanFilePart(string part, IReadOnlyList<string?> columns)
    {
        // a null column is the row's position in the file
        string projection = columns.Count == 0
            ? "1 AS \"__no_columns\""
            : string.Join(", ", columns.Select(c => c is null ? "file_row_number" : "\"" + c.Replace("\"", "\"\"") + "\""));
        string sql = $"SELECT {projection} FROM read_parquet('{part.Replace("'", "''")}', file_row_number = true)";
        _log.LogDebug("delta file part: {Sql}", sql);
        return Host.Query(sql, HostSession.Neutral);
    }

    /// <summary>Whether a struct sits inside a list or map anywhere under <paramref name="type"/>.</summary>
    private static bool MappedInsideCollection(EngineeredWood.DeltaLake.Schema.DeltaDataType type, bool inCollection) =>
        type switch
        {
            EngineeredWood.DeltaLake.Schema.StructType s => inCollection
                || s.Fields.Any(f => MappedInsideCollection(f.Type, false)),
            EngineeredWood.DeltaLake.Schema.ArrayType a => MappedInsideCollection(a.ElementType, true),
            EngineeredWood.DeltaLake.Schema.MapType m => MappedInsideCollection(m.KeyType, true)
                || MappedInsideCollection(m.ValueType, true),
            _ => false,
        };

    /// <summary>A column's field id and, for a struct, its members' (column mapping 'id').</summary>
    private static StoredColumn FieldIds(EngineeredWood.DeltaLake.Schema.StructField field)
    {
        int? id = field.Metadata?.GetValueOrDefault("delta.columnMapping.id") is { } text
                  && int.TryParse(text, System.Globalization.NumberStyles.Integer,
                                  System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
        if (id is null)
        {
            throw new InvalidOperationException($"delta scan plan: column mapping 'id' but '{field.Name}' has no id");
        }
        Dictionary<string, StoredColumn>? members = null;
        if (field.Type is EngineeredWood.DeltaLake.Schema.StructType s)
        {
            members = new Dictionary<string, StoredColumn>(StringComparer.Ordinal);
            foreach (var member in s.Fields)
            {
                members[member.Name] = FieldIds(member);
            }
        }
        return new StoredColumn(null, members, id);
    }

    /// <summary>A column's stored name and its members' — a struct's, also inside a list (<c>element</c>) or a map
    /// (<c>key</c>, <c>value</c>) — under column mapping 'name'.</summary>
    private static StoredColumn StoredNames(EngineeredWood.DeltaLake.Schema.StructField field, string? stored)
    {
        stored ??= field.Metadata?.GetValueOrDefault("delta.columnMapping.physicalName");
        return new StoredColumn(stored is { Length: > 0 } && stored != field.Name ? stored : null,
                                StoredMembers(field.Type));
    }

    private static Dictionary<string, StoredColumn>? StoredMembers(EngineeredWood.DeltaLake.Schema.DeltaDataType type) =>
        type switch
        {
            EngineeredWood.DeltaLake.Schema.StructType s =>
                s.Fields.ToDictionary(m => m.Name, m => StoredNames(m, null), StringComparer.Ordinal),
            EngineeredWood.DeltaLake.Schema.ArrayType a when StoredMembers(a.ElementType) is { } element =>
                new Dictionary<string, StoredColumn>(StringComparer.Ordinal) { ["element"] = new(null, element) },
            EngineeredWood.DeltaLake.Schema.MapType m when (StoredMembers(m.KeyType), StoredMembers(m.ValueType)) is var kv
                                                           && (kv.Item1 is not null || kv.Item2 is not null) =>
                new Dictionary<string, StoredColumn>(StringComparer.Ordinal)
                {
                    ["key"] = new(null, kv.Item1),
                    ["value"] = new(null, kv.Item2),
                },
            _ => null,
        };

    /// <summary>The first column type a file plan cannot read faithfully yet, or null. A top-level timestamp is
    /// fine — the host refuses a file whose timestamp kind differs from the column's (naive vs UTC-adjusted), since
    /// that cast would depend on the session's time zone — but a nested one would be cast inside a struct where the
    /// host cannot see it.</summary>
    private static string? UnsupportedForFilePlan(EngineeredWood.DeltaLake.Schema.DeltaDataType type,
                                                  bool topLevel = false) => type switch
    {
        EngineeredWood.DeltaLake.Schema.PrimitiveType { TypeName: "variant" } => "variant",
        EngineeredWood.DeltaLake.Schema.PrimitiveType p
            when !topLevel && p.TypeName is "timestamp" or "timestamp_ntz" => "nested " + p.TypeName,
        EngineeredWood.DeltaLake.Schema.StructType s => s.Fields.Select(f => UnsupportedForFilePlan(f.Type))
                                                               .FirstOrDefault(t => t is not null),
        EngineeredWood.DeltaLake.Schema.ArrayType a => UnsupportedForFilePlan(a.ElementType),
        EngineeredWood.DeltaLake.Schema.MapType m => UnsupportedForFilePlan(m.KeyType) ?? UnsupportedForFilePlan(m.ValueType),
        _ => null,
    };

    /// <summary>Seeds the autocommit/transaction pin with the version a metadata answer read; false when another
    /// reference pinned a different version first (the answer then describes the wrong snapshot).</summary>
    private bool SeedPin(long txn, string path, long version) =>
        _txns.GetOrCreate(txn).GetOrCreate(path).PinVersion(_ => version, System.DateTime.UtcNow) == version;

    /// <summary>
    /// Resolves the version a metadata answer that REPLACES the scan must describe — an explicit AT, else the
    /// transaction's pin, else latest (<paramref name="seed"/>: the caller pins what it read). False while the
    /// transaction has anything pending on the table: a scan overlays buffered writes the log does not know.
    /// </summary>
    private bool TryResolveMetadataRead(string path, TableAt? at, string what, out string? unit, out string? value,
                                        out bool seed)
    {
        long txn = AmbientTransaction.Current;
        unit = null;
        value = null;
        seed = false;
        if (at is { } a)
        {
            unit = a.Unit;
            value = a.Value;
        }
        else
        {
            var entry = TryTxn(txn)?.Peek(path);
            if (entry is not null && (entry.HasAny || entry.Files.Count > 0 || entry.Batches.Count > 0
                                      || entry.HeldTxn is not null))
            {
                _log.LogDebug("delta {What} {Path}: none — the transaction has pending writes", what, path);
                return false;
            }
            if (IsExplicitTxn(txn))
            {
                // EXACTLY what ScanCore does for an explicit transaction's data read, and both halves matter.
                // (1) It IS a read: an answer from the log replaces the scan but not its meaning, so the
                // whole table joins the read set — without it `INSERT INTO t SELECT max(id) + 1 FROM t`
                // commits as a blind append (MEASURED: verify_delta_catalog_transactions §42a answered
                // isBlindAppend=true for exactly that statement) and a concurrent append can no longer
                // conflict with it. Whole-table is a superset of whatever the aggregate's filter narrowed,
                // which costs availability (more conflicts), never correctness.
                // (2) The pin is the one the scan would use: the table's existing pin (normally seeded at
                // LATEST by the bind-time schema probe, which runs before this), else the transaction's
                // instant resolved for this table — ScanCore's own call, so the two cannot disagree.
                var read = _txns.GetOrCreate(txn).GetOrCreate(path);
                read.ReadWholeTable = true;
                var opener = Opener();
                long pin = read.PinVersion(
                    inst => DeltaReader.ResolveVersionAsOf(opener, path, inst, _log), System.DateTime.UtcNow);
                unit = "version";
                value = pin.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (entry?.PinnedVersion is { } pin)
            {
                unit = "version";
                value = pin.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                seed = txn != 0;
            }
        }
        return true;
    }

    /// <summary>The Delta <see cref="ITable"/> — transient in the current transport (see the
    /// interface remarks); <see cref="DeltaTableDefinition.Bind"/> memoizes on the transaction.</summary>
    public ITable GetTable(string schemaName, string tableName) =>
        new DeltaTableDefinition(this, schemaName, tableName);

    /// <summary>The path-addressed form (ABI v91). Overridden rather than left to the interface's
    /// leaf-taking default because this provider CAN nest: with the default, <c>cat.a.b.t</c> would resolve
    /// to whatever <c>b.t</c> means — a different table, reported as success.</summary>
    public ITable GetTable(IReadOnlyList<string> schemaPath, string tableName) =>
        new DeltaTableDefinition(this, schemaPath, tableName);

    /// <summary>Binds (schema, table) against the AMBIENT transaction — the metadata/scan adapters' path
    /// onto the object model. Ambient txn 0 (a genuinely transaction-free context) yields a transient
    /// caller-owned binding, matching the old null-scope behaviour.</summary>
    private DeltaTableBinding BindAmbient(string schemaName, string tableName) =>
        (DeltaTableBinding)GetTable(schemaName, tableName).Bind(AmbientTxn(), at: null);

    // Append-only transactions (slice 1): any non-append operation on a table that already has buffered
    // inserts in the CURRENT transaction is rejected — its snapshot-coupled actions (rowid DML, replace,
    // DDL, maintenance) would not see / would misorder against the pending rows.
    private void ThrowIfPendingAppends(string tablePath, string operation)
    {
        if (TryTxn(AmbientTransaction.Current)?.HasPending(tablePath) == true)
        {
            throw new System.NotSupportedException(
                $"delta: {operation} on a table with uncommitted buffered changes in this transaction is "
                + "not supported — COMMIT first.");
        }
    }

    private static readonly Microsoft.Extensions.Logging.ILogger _log = FabricatorLog.CreateLogger("Fabricator.Delta");

    public DeltaCatalog(string root) : this(root, "{}") { }

    public DeltaCatalog(string root, string? optionsJson) : this(root, optionsJson, (false, false)) { }

    /// <param name="nativeDefaults">What <c>native_read</c>/<c>native_write</c> default to when the ATTACH does
    /// not say — chosen by the PROVIDER NAME the user wrote (see <see cref="DeltaBackend.NativeDefaultsFor"/>).
    /// An explicit ATTACH option overrides either way.</param>
    public DeltaCatalog(string root, string? optionsJson, (bool Read, bool Write) nativeDefaults)
    {
        _txns = new TransactionManager<DeltaTransaction>(id => new DeltaTransaction(id, this));
        var (clean, credential, storage) = FabricLakehouse.Extract(root);
        (clean, _s3Credential) = S3CommitCredential.Extract(clean);
        _root = Normalize(clean).TrimEnd('/');
        _fabricCredential = credential;
        _adlsCredential = storage;
        // ⚠ ON FABRIC COMPUTE THE AMBIENT TOKEN IS THE CREDENTIAL, AND WITHOUT THIS THE COMMIT GUARD WAS OFF
        // FOR EVERY SECRET-LESS NOTEBOOK ATTACH. `storage` comes ONLY from the base64 marker that
        // DeltaBackend.BuildConnectionString appends from the secret the ATTACH *names*, so a notebook that
        // relies on the ambient identity — the documented, credential-free Fabric story — arrived here with
        // null and fell through to the host FS, i.e. duckdb-azure, whose ExclusiveCreate is a client-side
        // existence check rather than a conditional PUT (measured: 6 writers x 8 commits landed 41 of 48, six
        // losses silent). Reads were fine, because DeltaReader.ToReadableRoot rewrites the root to
        // `onelake://` for DuckDB's native reader — but that rewrite is READER-ONLY, and TablePath() hands the
        // commit path the root exactly as attached. So reads went one way and commits the other.
        //
        // ⚠ SCOPED TO `IsAvailable`, NOT TO abfss:// GENERALLY, and the narrowness is the point: for a plain
        // ADLS account the status quo is that duckdb-azure does the IO using whatever azure secret is in
        // SCOPE, so adopting an ambient credential there could turn a working attach into an auth failure if
        // the ambient identity has no RBAC on that account. On Fabric compute the ambient token IS the
        // documented credential and there is no in-scope-secret story to break.
        //
        // An explicitly NAMED secret still wins: this only fills the gap where there was nothing at all.
        if (_adlsCredential is null && FabricLakehouse.IsOneLake(_root) && FabricNotebookCredential.IsAvailable)
        {
            _adlsCredential = AdlsCredential.FromToken(FabricCredentialResolver.AmbientChain());
        }
        if (_adlsCredential is not null || _s3Credential is not null)
        {
            lock (_withCredentials)
            {
                _withCredentials.Add(this);
            }
        }
        // Deletion vectors are the DEFAULT DML mode (the modern Delta standard: DELETE marks rows in a DV bitmap
        // instead of rewriting the whole file — cheap, and it preserves row-tracking ids/versions for free).
        // Opt OUT with `deletion_vectors false` for the maximally-compatible plain copy-on-write table (minReader
        // 1, no reader-v3 bump) — e.g. a consumer that can't read reader-v3 DV tables. DV enables reader-v3 +
        // the deletionVectors + rowTracking features; validated live on Fabric (SQL-endpoint-queryable).
        _deletionVectorsOnCreate = ParseBoolOption(optionsJson, "deletion_vectors", defaultValue: true);
        _rowTrackingOnCreate = ParseBoolOption(optionsJson, "row_tracking");
        _inCommitTimestampsOnCreate = ParseBoolOption(optionsJson, "in_commit_timestamps");
        _changeDataFeedOnCreate = ParseBoolOption(optionsJson, "change_data_feed");
        _variantShreddingOnCreate = ParseBoolOption(optionsJson, "variant_shredding", defaultValue: true);
        var schemaMode = ParseSchemasOption(optionsJson);
        _schemas = schemaMode == SchemaMode.OneLevel;
        _nestedSchemas = schemaMode == SchemaMode.Nested;
        _defaultCompression = ParseStringOption(optionsJson, "compression");
        _defaultRowGroupSize = ParseIntOption(optionsJson, "row_group_size");
        _defaultBloomColumns = ParseListOption(optionsJson, "bloom_filter_columns");
        _defaultRowGroupSizeBytes = ParseLongOption(optionsJson, "row_group_size_bytes");
        _defaultRowGroupsPerFile = ParseLongOption(optionsJson, "row_groups_per_file");
        _defaultDictionarySizeLimit = ParseLongOption(optionsJson, "dictionary_size_limit");
        _defaultFileSizeBytes = ParseLongOption(optionsJson, "file_size_bytes");
        _defaultCompressionLevel = (int?)ParseLongOption(optionsJson, "compression_level");
        _defaultBloomFilterFpp = ParseDoubleOption(optionsJson, "bloom_filter_false_positive_ratio");
        _defaultParquetVersion = ParseParquetVersion(ParseStringOption(optionsJson, "parquet_version"))
                                 ?? DeltaParquetVersion.Default;
        _mergeSchemaOnWrite = ParseBoolOption(optionsJson, "merge_schema");
        _nativeRead = ParseBoolOption(optionsJson, "native_read", nativeDefaults.Read);
        _snapshotCache = ParseBoolOption(optionsJson, "snapshot_cache", true);
        _scanUnits = ParseBoolOption(optionsJson, "scan_units", true);
        _scanUnitMinBytes = ParseLongOption(optionsJson, "scan_unit_min_bytes");
        _nativeWrite = ParseBoolOption(optionsJson, "native_write", nativeDefaults.Write);
        _deleteTrustsStatistics = ParseBoolOption(optionsJson, "delete_trusts_statistics");
        _columnMappingMode = ParseColumnMappingOption(optionsJson);
        _pushdownMode = ParsePushdownFiltersOption(optionsJson, _nativeRead);
        _copyDisposition = ParseStringOption(optionsJson, "copy_disposition");
        var isolation = ParseStringOption(optionsJson, "isolation_level");
        // DEFAULT = write_serializable (restored 2026-08-11 by user decision, reversing the 2026-08-01 flip
        // to serializable). Explicit options still win, and a table's own delta.isolationLevel still
        // overrides the catalog (PendingSerializable).
        //
        // ⚠ WHAT THE FLIP TO `serializable` WAS FOR, kept because the finding stands and the trade-off is
        // now taken the other way: `write_serializable` is DATABRICKS' default, NOT Spark's. Fabric Spark
        // 4.1.1 records `Serializable` for its own commits and its DDL validator REJECTS
        // `delta.isolationLevel='WriteSerializable'` outright. So on a shared table that DECLARES NO LEVEL we
        // are again the more permissive writer, and which engine wrote last decides the effective guarantee.
        // Attach `isolation_level 'serializable'` to match Fabric Spark.
        //
        // ⚠ WHAT IT BUYS, and why it is a defensible default rather than merely looser: ROW-LEVEL CONCURRENCY
        // is a WriteSerializable-ONLY relaxation, so concurrent disjoint-row DML on one file COMPOSES here and
        // CONFLICTS under serializable. That is the property `verify_delta_row_level_concurrency` exists for.
        //
        // ⚠ AND IT MAKES A KNOWN OVER-BROAD OPT-IN LIVE. The Bridge sets
        // `ExemptRowLevelFromWholeTableRead` UNCONDITIONALLY while the departure it licenses is justified by
        // ROW-LOCALITY; EW's gate is `exempt && rowLevel && isolationLevel != Serializable`, so under the
        // 2026-08-01 default the flag was IGNORED and the looseness was unreachable. It is reachable again:
        // `BEGIN; SELECT avg(x) FROM t; DELETE FROM t WHERE x > 42; COMMIT;` is exempted although the
        // row-level validation covers only the REMOVED rows, not a threshold derived from a whole-table read.
        // Fixing it needs provenance on `ReadWholeTable` (DML's own scan vs an arbitrary SELECT), which the
        // buffer does not carry. Reasoned, not measured, and no longer inert.
        _serializable = isolation?.Replace("_", "").ToLowerInvariant() switch
        {
            "serializable" => true,
            null or "" or "writeserializable" => false,
            _ => throw new System.ArgumentException(
                $"delta: unknown isolation_level '{isolation}' — expected 'serializable' or 'write_serializable'."),
        };
        WarnIfUnguardedRemoteWrite(ParseStringOption(optionsJson, "access_mode"));
    }

    /// <summary>
    /// Warns when a remote root — <c>s3://</c> or <c>abfss://</c> — is attached READ_WRITE with no NAMED
    /// secret, the configuration that loses concurrent commits SILENTLY. Both are MEASURED, not inferred:
    /// s3 at 6 writers × 8 commits landed 8 of 48 with zero errors (§8.3); abfss at the same shape landed 41
    /// of 48, six of the seven losses silent and one surfacing as an unrelated-looking Azure
    /// <c>InvalidFlushPosition</c> (§8.4). Naming the secret ⇒ 48/48 on both.
    ///
    /// <para><b>Why a warning is worth its noise here.</b> The unsafe configuration authenticates, writes,
    /// reads and passes every single-writer test — the host filesystem (httpfs / duckdb-azure) uses the
    /// ambient secret for DATA IO, and only the COMMIT guard is missing, because the credential marker rides
    /// on the secret the ATTACH NAMES. So nothing about the setup looks wrong, the remedy is one option, and
    /// the failure is invisible. That asymmetry — silent, severe, one-line fix — is the case a warning exists
    /// for.</para>
    ///
    /// <para>The two backends fail for DIFFERENT reasons and it is worth keeping both in mind: httpfs cannot
    /// send <c>If-None-Match</c> at all, while duckdb-azure's <c>ExclusiveCreate</c> looks correct
    /// single-threadedly (<c>fabricator_fs_write_probe</c> reports it throwing on an existing file) and is a
    /// client-side existence CHECK, so it races. A capability probe cannot distinguish those; only a
    /// concurrent run can.</para>
    ///
    /// <para><b>⚠⚠ GATED ON "NOT READ-ONLY", AND IT USED TO BE GATED ON READ_WRITE ALONE — DuckDB 2.0
    /// REMOVED THE REASON FOR THE NARROWER TEST AND TURNED IT INTO A HOLE.</b> On 1.5 a remote <c>s3://</c>
    /// attach with no <c>READ_ONLY</c> clause was BUMPED to read-only by DuckDB, so an AUTOMATIC catalog
    /// could never reach the unguarded commit path and warning about it would have trained the warning
    /// away for nothing. MEASURED on both builds, same ATTACH, reading
    /// <c>duckdb_databases().readonly</c>: 1.5.6 reports <c>true</c>, 2.0 reports <c>false</c>.
    /// ⇒ on 2.0 the plainest spelling of all — <c>ATTACH 's3://…' AS x (TYPE fabricator, PROVIDER
    /// 'delta')</c> — is a WRITABLE, secret-less S3 catalog, which is exactly the configuration that loses
    /// commits in silence; under the old gate it was also the one spelling that got no warning.
    /// ⚠ READ_ONLY is still exempt, and that is the whole of the original argument that survives: a
    /// catalog that cannot write cannot reach the commit path.</para>
    /// </summary>
    private void WarnIfUnguardedRemoteWrite(string? accessMode)
    {
        if (string.Equals(accessMode, "read_only", System.StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (_s3Credential is null && S3CommitFileSystem.IsS3(_root))
        {
            _log.LogWarning(
                "delta attach {Root}: s3 root attached READ_WRITE with no named SECRET — the commit guard is "
                + "OFF, so concurrent writers LOSE COMMITS SILENTLY (httpfs cannot send If-None-Match; a "
                + "measured 6-writer run landed 8 of 48 commits with no error). Single-writer use is unaffected. "
                + "Add SECRET <name> to the ATTACH to route commits through the conditional-PUT path — an s3 "
                + "secret merely being in scope is NOT enough, since only the NAMED one reaches the commit path.",
                _root);
        }
        else if (_adlsCredential is null && AdlsPath.IsAdlsGen2(_root))
        {
            _log.LogWarning(
                "delta attach {Root}: abfss root attached READ_WRITE with no named SECRET — the commit guard is "
                + "OFF, so concurrent writers LOSE COMMITS SILENTLY (duckdb-azure's ExclusiveCreate is a "
                + "client-side existence check, not a conditional PUT; a measured 6-writer run landed 41 of 48 "
                + "commits, six losses with no error). Table RENAME and DROP are also unavailable on that path "
                + "(MoveFile/RemoveDirectory are unimplemented there). Single-writer append-only use is "
                + "unaffected. Add SECRET <name> to the ATTACH to route IO through the Azure DataLake SDK — an "
                + "azure secret merely being in scope is NOT enough, since only the NAMED one reaches us.",
                _root);
        }
    }

    // ATTACH option `isolation_level 'write_serializable'|'serializable'` (Spark's delta.isolationLevel):
    // how explicit transactions treat CONCURRENT BLIND APPENDS at COMMIT. write_serializable (the default)
    // lets the COMMIT logically reorder before them (they pass the rebase even when
    // they match the transaction's reads); serializable makes commit order the logical order — a concurrent
    // append matching the transaction's read predicates conflict-aborts. All other checks (metadata /
    // protocol / delete-delete / delete-read) are identical at both levels.
    //
    // ⚠ write_serializable is DATABRICKS' default, NOT Spark's — this comment used to claim "Spark's default
    // too" and that is MEASURED FALSE (2026-07-31, Fabric Spark 4.1.1): Fabric/OSS Spark records Serializable
    // for its own commits, and its DDL validator REJECTS the value outright ("delta.isolationLevel must be
    // Serializable") at CREATE and at ALTER SET TBLPROPERTIES. So on a shared table with the property ABSENT,
    // we apply WriteSerializable while Fabric Spark applies Serializable — we are the more permissive of the
    // two. ATTACH with isolation_level 'serializable' to match Fabric Spark. (A property we STAMP is still
    // honored by Spark on read/write — it just cannot set it itself.) docs/delta-transactions.md §10.6.
    //
    // NOTE: this ATTACH option is now only the CREATE-TIME DEFAULT semantics reference. The EFFECTIVE
    // isolation for an EXISTING table's conflict check is the table's OWN delta.isolationLevel property
    // (see PendingSerializable) — so our writer conforms to the guarantee the table advertises, uniform with
    // Spark/other writers (the whole reason Delta makes isolation a TABLE property). Change a table's level
    // with delta.set_tblproperties. Autocommit single-statement DML still uses this catalog default
    // for its row-level-retry resilience knob (a documented minor divergence; multi-statement serializability
    // — where it matters — is honored per-table below).
    private readonly bool _serializable;

    /// <summary>
    /// The effective isolation for <paramref name="path"/>: the TABLE's <c>delta.isolationLevel</c> property
    /// WINS, and the catalog's ATTACH <c>isolation_level</c> is the DEFAULT used only when the table declares
    /// nothing.
    /// </summary>
    /// <remarks>
    /// That precedence is the whole point of Delta making isolation a TABLE property: the guarantee has to
    /// hold whoever attaches the table and with whatever options, or it is worthless as a cross-engine
    /// contract. This is the ONE place the rule is expressed — every isolation decision goes through here, so
    /// there is no path on which an attach-time flag can outrank a table's declaration.
    /// </remarks>
    private bool EffectiveSerializable(string path)
        => EffectiveSerializable(DeltaReader.GetTableProperties(Opener(), path));

    /// <summary>As above, against an already-read configuration (one table open serving several properties).
    /// The rule itself lives in <see cref="DeltaReader.EffectiveSerializable"/> so that the merge-on-read UPDATE
    /// — which resolves it from the configuration it already holds, inside the reader — cannot express it
    /// differently. Property absent => the catalog's ATTACH <c>isolation_level</c> default.</summary>
    private bool EffectiveSerializable(IReadOnlyDictionary<string, string> config)
        => DeltaReader.EffectiveSerializable(config, _serializable);

    // As EffectiveSerializable, read once and cached on the buffer (isolation is stable within a
    // transaction). Used by the flush's OCC check + row-level relaxation.
    private bool PendingSerializable(DeltaTableBinding pending, string path)
    {
        if (pending.Serializable is { } cached)
        {
            return cached;
        }
        bool ser = EffectiveSerializable(path);
        pending.Serializable = ser;
        return ser;
    }

    // COPY (FORMAT delta) MODE 'error'|'ignore' — set only on the COPY's TRANSIENT catalog (which serves
    // exactly one statement, so a per-statement disposition may ride the catalog options): a create-shaped
    // bulk onto an EXISTING target fails ('error', Spark's default save mode) or silently no-ops ('ignore').
    private readonly string? _copyDisposition;

    /// <summary>Returns the host-FS opener for this thread and, in the same breath, publishes this catalog's
    /// storage credential to <see cref="AmbientAdlsCredential"/> so the filesystem factory
    /// (<see cref="TableFileSystems.Create"/>) picks the direct-SDK <see cref="AdlsGen2TableFileSystem"/> for
    /// <c>abfss://</c> roots (bypassing duckdb-azure). Without a credential — no secret NAMED on the ATTACH —
    /// it is null and the factory falls back to <see cref="DuckDbTableFileSystem"/>. Setting it every time also
    /// clears any stale credential left on a reused execution thread by another catalog. The bulk write path runs
    /// on a background thread, so <c>BulkSession</c> re-establishes both ambients there.</summary>
    internal nint Opener()
    {
        AmbientAdlsCredential.Current = _adlsCredential;
        AmbientS3Credential.Current = _s3Credential;
        return AmbientOpener.Current;
    }

    /// <summary>True when DIRECTORY operations (recursive DROP, table RENAME) go through the ADLS Gen2 DFS SDK
    /// instead of the host filesystem. Requires an <c>abfss://</c> root AND a storage credential.</summary>
    /// <remarks>
    /// Not an optimization — DuckDB's azure FileSystem implements NEITHER of these
    /// (<c>AzureDfsStorageFileSystem: MoveFile is not implemented!</c>, and no <c>RemoveDirectory</c> at all),
    /// so without this a plain ADLS catalog cannot rename a table, which is what a dbt table model does on
    /// every re-deploy. Previously gated on <c>IsOneLake</c>, which is why only Fabric had working DDL.
    /// </remarks>
    private bool UseAdlsDirectoryOps => _adlsCredential is not null && AdlsPath.IsAdlsGen2(_root);

    /// <summary>True when this catalog uses the two-level <c>&lt;root&gt;/&lt;schema&gt;/&lt;table&gt;</c> layout:
    /// a schema-enabled OneLake lakehouse, OR a non-OneLake root with the <c>schemas true</c> ATTACH option.
    /// (<see cref="OneLake"/> is null for non-OneLake roots, so the two arms are mutually exclusive.)</summary>
    private bool SchemaLayout => OneLake()?.SchemaEnabled == true || (OneLake() is null && (_schemas || _nestedSchemas));

    /// <summary>True when this catalog discovers a schema TREE (<c>schemas 'nested'</c> on a
    /// non-OneLake root). Checked here rather than at the option read because <see cref="OneLake"/> resolves
    /// lazily — the root's shape is not known in the constructor.</summary>
    private bool NestedLayout
    {
        get
        {
            if (!_nestedSchemas)
            {
                return false;
            }
            if (OneLake() is not null)
            {
                throw Unsupported("ATTACH option schemas 'nested' on a OneLake root (Fabric's Tables/ area is "
                                  + "exactly two levels — use the lakehouse's own schema-enabled flag)");
            }
            return true;
        }
    }

    private static bool ParseBoolOption(string? optionsJson, string key) =>
        ParseBoolOption(optionsJson, key, defaultValue: false);

    /// <summary>Parses a boolean ATTACH option. Returns <paramref name="defaultValue"/> when the key is ABSENT
    /// (so a default-on option like <c>deletion_vectors</c> can be opted OUT with an explicit <c>false</c>).</summary>
    private static bool ParseBoolOption(string? optionsJson, string key, bool defaultValue)
    {
        if (string.IsNullOrEmpty(optionsJson))
        {
            return defaultValue;
        }
        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(key, out var el))
            {
                var s = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
                return string.Equals(s, "true", System.StringComparison.OrdinalIgnoreCase) || s == "1";
            }
        }
        catch (JsonException)
        {
        }
        return defaultValue;
    }

    /// <summary>Parses the <c>column_mapping</c> ATTACH option for tables CREATED in this catalog (<c>'id'</c> /
    /// <c>'name'</c> / <c>'none'</c>, case-insensitive; default <c>name</c>). <c>'id'</c> maps columns by the Delta
    /// <c>delta.columnMapping.id</c> (== the parquet <c>field_id</c>) — the standard identity, stable across a
    /// RENAME, and what the native reader resolves via <c>parquet_schema</c> (see
    /// <see cref="DeltaNativeReader"/>). <c>'name'</c> maps by <c>physicalName</c> (col-&lt;guid&gt;). READING an
    /// external (Spark/Databricks) id- or name-mode table works regardless of this option (the mode is a table
    /// property). Throws on any other value.</summary>
    private static EngineeredWood.DeltaLake.Schema.ColumnMappingMode ParseColumnMappingOption(string? optionsJson)
    {
        var s = ParseStringOption(optionsJson, "column_mapping");
        // Default (option absent) = NAME mode: a later RENAME/DROP COLUMN is a metadata-only commit (no
        // rewrite) out of the box, AND the table stays readable by the Fabric T-SQL endpoint — which does not
        // read id-mode tables at all while Spark/kernel/DuckDB read both modes. Measured twice: 2026-07-06 it
        // refused with "Unsupported column mapping mode: id"; 2026-10-24 (Fabric runtime 2.0) it SILENTLY
        // SKIPS the table — never listed in sys.tables, "Invalid object name" when queried — while name- and
        // none-mode twins written at the same moment synced within ~90 s (docs/known-limitations.md §3). Id mode remains opt-in (`column_mapping 'id'`) for its
        // field-id-based resolution; `column_mapping 'none'` gives a plain table (logical == physical name,
        // no protocol bump — e.g. a consumer that can't read a writer-v7 table).
        if (string.IsNullOrWhiteSpace(s)) { return EngineeredWood.DeltaLake.Schema.ColumnMappingMode.Name; }
        return s.Trim().ToLowerInvariant() switch
        {
            "none" or "" => EngineeredWood.DeltaLake.Schema.ColumnMappingMode.None,
            "name" => EngineeredWood.DeltaLake.Schema.ColumnMappingMode.Name,
            "id" => EngineeredWood.DeltaLake.Schema.ColumnMappingMode.Id,
            _ => throw new System.ArgumentException(
                $"column_mapping: unknown mode '{s}' (expected 'id', 'name', or 'none')."),
        };
    }

    /// <summary>Parses the <c>schemas</c> ATTACH option: <c>'none'</c> (default; flat <c>&lt;root&gt;/&lt;table&gt;</c>),
    /// <c>'onelevel'</c> (<c>&lt;root&gt;/&lt;schema&gt;/&lt;table&gt;</c>) or <c>'nested'</c> (the directory tree is the
    /// schema tree, to any depth). Throws on any other value.</summary>
    /// <remarks>
    /// ⚠ <c>true</c>/<c>false</c> are PERMANENT spellings of 'onelevel'/'none', not deprecated aliases:
    /// <c>schemas true</c> predates the three-way option and is in every existing two-level ATTACH.
    /// ⚠ An unknown value THROWS, where the old boolean read silently took anything but "true" as false —
    /// so <c>schemas 'nested'</c> against that parser attached a FLAT catalog with no message at all.
    /// ⚠ The retired <c>nested_schemas</c> key is REFUSED BY NAME rather than ignored: ATTACH options are
    /// free-form, so a leftover <c>nested_schemas true</c> would otherwise attach flat and every nested table
    /// would simply be missing. It never shipped in a published release, so it gets no alias.
    /// </remarks>
    private static SchemaMode ParseSchemasOption(string? optionsJson)
    {
        if (ParseStringOption(optionsJson, "nested_schemas") is not null)
        {
            throw new System.ArgumentException(
                "nested_schemas: this ATTACH option is gone — use schemas 'nested' "
                + "(schemas = 'none' | 'onelevel' | 'nested').");
        }
        var s = ParseStringOption(optionsJson, "schemas");
        if (s is null) { return SchemaMode.None; }
        return s.Trim().ToLowerInvariant() switch
        {
            "none" or "false" or "0" => SchemaMode.None,
            "onelevel" or "true" or "1" => SchemaMode.OneLevel,
            "nested" => SchemaMode.Nested,
            _ => throw new System.ArgumentException(
                $"schemas: unknown value '{s}' (expected 'none', 'onelevel' or 'nested'; true = 'onelevel', "
                + "false = 'none')."),
        };
    }

    private static PushdownMode ParsePushdownFiltersOption(string? optionsJson, bool nativeRead)
    {
        var s = ParseStringOption(optionsJson, "pushdown_filters");
        PushdownMode mode;
        if (string.IsNullOrWhiteSpace(s))
        {
            // Defaults preserve prior behavior: exact under native_read, best-effort static otherwise.
            mode = nativeRead ? PushdownMode.Exact : PushdownMode.Static;
        }
        else
        {
            mode = s.Trim().ToLowerInvariant() switch
            {
                "none" => PushdownMode.None,
                "static" => PushdownMode.Static,
                "dynamic" or "all" => PushdownMode.Exact,
                _ => throw new System.ArgumentException(
                    $"pushdown_filters: unknown mode '{s}' (expected 'none', 'static', 'dynamic', or 'all')."),
            };
        }
        // native_read's exact application needs the host engine (read_parquet WHERE); the codec engine's filters
        // are re-applied by the host's scan itself, which needs nothing more.
        if (mode == PushdownMode.Exact && nativeRead && !Host.CanQuery)
        {
            mode = PushdownMode.Static;
        }
        return mode;
    }

    /// <summary>Reads a string ATTACH option (null if absent/blank/unparseable).</summary>
    private static string? ParseStringOption(string? optionsJson, string key)
    {
        if (string.IsNullOrEmpty(optionsJson)) { return null; }
        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(key, out var el))
            {
                var s = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
                return string.IsNullOrWhiteSpace(s) ? null : s;
            }
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>Reads an int ATTACH option (accepts a JSON number or numeric string; null if absent/unparseable).</summary>
    private static int? ParseIntOption(string? optionsJson, string key)
    {
        var s = ParseStringOption(optionsJson, key);
        return int.TryParse(s, out var v) ? v : (int?)null;
    }

    /// <summary>Refuses a write option the CONFIGURED ENGINE cannot honour. ⚠ The engine must be read from
    /// the catalog's own <c>native_write</c>, NOT inferred from whether an <c>IDataFileWriter</c> was passed:
    /// a native CTAS writes its files through DuckDB's COPY on a separate route and still opens
    /// engineered-wood with no writer, so that inference refuses valid options on the DEFAULT provider
    /// (measured — it did exactly that). Refusing beats accepting-and-dropping: a write option that silently
    /// does nothing leaves the user believing the file was written as asked.</summary>
    private DeltaWriteSpec? ValidateSpecForEngine(DeltaWriteSpec? spec)
    {
        if (spec is null)
        {
            return spec;
        }
        // ⚠ FILE-ROTATING OPTIONS ARE REFUSED ON EVERY PATH, and each path has its OWN measured reason —
        // this is not one guess applied three times:
        //   • native, NOT partitioned — DuckDB treats the target as a DIRECTORY and writes
        //     `<name>.parquet/data_0.parquet` into it while the Delta `add` records `<name>.parquet`. The
        //     commit SUCCEEDS and the table's data file is a directory: SILENT CORRUPTION.
        //   • native, PARTITIONED — DuckDB refuses outright: "Can't combine file rotation (e.g.,
        //     ROW_GROUPS_PER_FILE) and PARTITION_BY for COPY". (Worth stating because the partitioned write
        //     ALREADY targets a directory and ReadFileStats already registers one `add` per RETURN_STATS row,
        //     so our side would have coped — the limit is upstream's, not ours.)
        //   • engineered-wood codec — no equivalent at all.
        // ⇒ there is no path on which these can be honoured today. Refusing beats accepting-and-dropping: a
        // write option that silently does nothing leaves the user believing the file was written as asked.
        if (spec.RowGroupsPerFile is not null || spec.FileSizeBytes is not null)
        {
            throw new System.ArgumentException(
                (spec.RowGroupsPerFile is not null ? "parquet_row_groups_per_file" : "parquet_file_size_bytes")
                + " is not supported: DuckDB cannot rotate files together with PARTITION_BY, and without "
                + "partitioning it writes a DIRECTORY where a Delta `add` action must name one file. Use "
                + "parquet_row_group_size / parquet_row_group_size_bytes to control row-group size instead.");
        }
        if (_nativeWrite)
        {
            return spec;
        }
        // Engine-specific: no engineered-wood equivalent, so refuse rather than accept-and-drop — a write
        // option that silently does nothing leaves the user believing the file was written as asked.
        if (spec.DictionarySizeLimit is not null)
        {
            throw new System.ArgumentException(
                "parquet_dictionary_size_limit is only supported with native_write (DuckDB's parquet "
                + "writer); this catalog uses the engineered-wood codec, which has no equivalent (its "
                + "DictionaryPageSizeLimit is a BYTE limit, not a distinct-value cap). Attach with "
                + "PROVIDER 'delta' (native_write is its default), or drop the option.");
        }
        return spec;
    }

    /// <summary>Reads a DOUBLE option (the bloom false-positive rate). ⚠ Parsed with the invariant culture
    /// like every other option here — a machine-readable JSON/ATTACH value must not depend on the host's
    /// decimal separator.</summary>
    private static double? ParseDoubleOption(string? optionsJson, string key)
    {
        var s = ParseStringOption(optionsJson, key);
        return double.TryParse(s, System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var v)
               && v > 0 && v < 1
            ? v
            : (double?)null;
    }

    private static long? ParseLongOption(string? optionsJson, string key)
    {
        var s = ParseStringOption(optionsJson, key);
        return long.TryParse(s, out var v) ? v : (long?)null;
    }

    /// <summary>Parses a PARQUET_VERSION option value; null when absent so the caller keeps its fallback.
    /// ⚠ An unrecognised value THROWS rather than falling back to a default — a silently ignored write option
    /// is the failure mode this whole surface exists to avoid.</summary>
    private static DeltaParquetVersion? ParseParquetVersion(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim().ToLowerInvariant() switch
            {
                "v1" or "1" => DeltaParquetVersion.V1,
                "v2" or "2" => DeltaParquetVersion.V2,
                _ => throw new System.ArgumentException(
                    $"parquet_version: unknown version '{value}' (expected 'V1' or 'V2')."),
            };

    /// <summary>Reads a list ATTACH option — a JSON array OR a comma-separated string (null if absent/empty).</summary>
    private static IReadOnlyList<string>? ParseListOption(string? optionsJson, string key)
    {
        if (string.IsNullOrEmpty(optionsJson)) { return null; }
        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(key, out var el))
            {
                return ReadStringList(el);
            }
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>A JSON array of strings, or a single comma-separated string, → a trimmed non-empty list (null if none).</summary>
    private static IReadOnlyList<string>? ReadStringList(JsonElement el)
    {
        var list = new List<string>();
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                var s = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                if (!string.IsNullOrWhiteSpace(s)) { list.Add(s!.Trim()); }
            }
        }
        else
        {
            var raw = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
            foreach (var part in (raw ?? string.Empty).Split(','))
            {
                if (!string.IsNullOrWhiteSpace(part)) { list.Add(part.Trim()); }
            }
        }
        return list.Count > 0 ? list : null;
    }

    /// <summary>Maps a compression name (case-insensitive) to engineered-wood's codec; null if unset/unknown
    /// (=> engineered-wood's Snappy default).</summary>
    private static EngineeredWood.Compression.CompressionCodec? ParseCompression(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) { return null; }
        return name.Trim().ToLowerInvariant() switch
        {
            "snappy" => EngineeredWood.Compression.CompressionCodec.Snappy,
            "zstd" => EngineeredWood.Compression.CompressionCodec.Zstd,
            "gzip" => EngineeredWood.Compression.CompressionCodec.Gzip,
            "brotli" => EngineeredWood.Compression.CompressionCodec.Brotli,
            "lz4" => EngineeredWood.Compression.CompressionCodec.Lz4,
            "lz4_hadoop" or "lz4hadoop" => EngineeredWood.Compression.CompressionCodec.Lz4Hadoop,
            "deflate" => EngineeredWood.Compression.CompressionCodec.Deflate,
            "lzo" => EngineeredWood.Compression.CompressionCodec.Lzo,
            "none" or "uncompressed" => EngineeredWood.Compression.CompressionCodec.Uncompressed,
            _ => null,
        };
    }

    /// <summary>Resolves the effective write tuning for one write against ONE TABLE. Precedence, lowest first:
    /// <b>ATTACH defaults &lt; <c>SET delta_write_options</c> &lt; the table's persisted
    /// <c>fabricator.parquet.*</c> properties &lt; the statement's <c>WITH</c></b> (the last applied by
    /// <c>ApplyWithOptions</c> on the returned spec). Partition columns come from
    /// <paramref name="nativePartitionColumns"/> (a native <c>PARTITIONED BY</c> clause) when present, else the
    /// setting's <c>partition_by</c>. Returns null only when nothing is specified (=> engineered-wood defaults).</summary>
    /// <param name="tablePath">The table being written, or null where there genuinely is no table yet (a CREATE
    /// resolving the spec that will CREATE it). ⚠ REQUIRED — not optional — deliberately: this method used to be
    /// table-AGNOSTIC, and the persisted layer is invisible from its result, so a call site that forgot to say
    /// which table would silently write at the wrong settings. Making the compiler ask the question is the whole
    /// mechanism; the same omission on the rewrite paths is what let OPTIMIZE undo its own configuration for
    /// months.</param>
    private DeltaWriteSpec? ResolveWriteSpec(IReadOnlyList<string>? nativePartitionColumns, string? schemaModeArg,
                                             string? tablePath)
    {
        var sessionJson = ProviderSettingsStore.Instance.GetString(
            DeltaBackendName, DeltaBackend.WriteOptionsSetting);

        string? compression = _defaultCompression;
        int? rowGroup = _defaultRowGroupSize;
        IReadOnlyList<string>? bloom = _defaultBloomColumns;
        // The further parquet knobs, same precedence chain as the three above: ATTACH default <
        // delta_write_options < the per-table WITH (applied by ApplyWithOptions).
        long? rowGroupBytes = _defaultRowGroupSizeBytes;
        long? rowGroupsPerFile = _defaultRowGroupsPerFile;
        long? dictLimit = _defaultDictionarySizeLimit;
        long? fileBytes = _defaultFileSizeBytes;
        var parquetVersion = _defaultParquetVersion;
        int? compressionLevel = _defaultCompressionLevel;
        double? bloomFpp = _defaultBloomFilterFpp;
        IReadOnlyList<string>? settingPartition = null;
        IReadOnlyDictionary<string, string>? replaceWhere = null;
        // schema_mode precedence: per-catalog merge_schema default < delta_write_options (merge_schema / schema_mode)
        // < the per-statement COPY SCHEMA_MODE arg.
        var schemaMode = _mergeSchemaOnWrite ? DeltaSchemaMode.Merge : DeltaSchemaMode.None;
        // (the engine check runs on the assembled spec at the end — see ValidateSpecForEngine)

        if (!string.IsNullOrWhiteSpace(sessionJson))
        {
            compression = ParseStringOption(sessionJson, "compression") ?? compression;
            rowGroup = ParseIntOption(sessionJson, "row_group_size") ?? rowGroup;
            rowGroupBytes = ParseLongOption(sessionJson, "row_group_size_bytes") ?? rowGroupBytes;
            rowGroupsPerFile = ParseLongOption(sessionJson, "row_groups_per_file") ?? rowGroupsPerFile;
            dictLimit = ParseLongOption(sessionJson, "dictionary_size_limit") ?? dictLimit;
            fileBytes = ParseLongOption(sessionJson, "file_size_bytes") ?? fileBytes;
            compressionLevel = (int?)ParseLongOption(sessionJson, "compression_level") ?? compressionLevel;
            bloomFpp = ParseDoubleOption(sessionJson, "bloom_filter_false_positive_ratio") ?? bloomFpp;
            parquetVersion = ParseParquetVersion(ParseStringOption(sessionJson, "parquet_version"))
                             ?? parquetVersion;
            bloom = ParseListOption(sessionJson, "bloom_filter_columns") ?? bloom;
            settingPartition = ParseListOption(sessionJson, "partition_by");
            replaceWhere = ParseMapOption(sessionJson, "replace_where"); // partition col -> value (per-statement)
            if (ParseStringOption(sessionJson, "schema_mode") is { } sm) { schemaMode = ParseSchemaMode(sm); }
            else if (ParseBoolOption(sessionJson, "merge_schema")) { schemaMode = DeltaSchemaMode.Merge; }
        }
        if (!string.IsNullOrWhiteSpace(schemaModeArg)) { schemaMode = ParseSchemaMode(schemaModeArg); }

        // ── The PERSISTED layer: the table's own fabricator.parquet.* declaration, which OUTRANKS the session
        // setting. That ordering is deliberate rather than incidental: the property is a property OF THE TABLE,
        // so a stray `SET delta_write_options` in someone's session must not silently change a table's storage
        // format; the per-statement WITH stays the escape hatch above it. Only the FILE-FORMAT knobs are read —
        // partitioning/replace_where/schema_mode are statement semantics and are never persisted.
        if (tablePath is not null)
        {
            var persisted = ParquetTuning.Parse(TableConfig(Opener(), tablePath));
            if (!persisted.IsEmpty)
            {
                // ⚠ APPLY WHAT FITS, IGNORE THE REST — do NOT route this through ValidateSpecForEngine, which
                // THROWS. A declaration made once by whoever created the table may name a knob THIS engine
                // cannot honour, and failing would make the table unwritable by the codec engine because
                // someone once set a native-only option. (An unparseable value is different and still throws —
                // ParquetTuning.Parse raises it above.) See DeltaParquetProperties for the full distinction.
                var dropped = new List<string>();
                compression = persisted.Compression ?? compression;
                rowGroup = persisted.RowGroupSize ?? rowGroup;
                rowGroupBytes = persisted.RowGroupSizeBytes ?? rowGroupBytes;
                parquetVersion = ParseParquetVersion(persisted.ParquetVersion) ?? parquetVersion;
                bloom = persisted.BloomFilterColumns ?? bloom;
                compressionLevel = persisted.CompressionLevel ?? compressionLevel;
                bloomFpp = persisted.BloomFilterFpp ?? bloomFpp;
                // Native-only, and unhonourable by the codec: DuckDB's DICTIONARY_SIZE_LIMIT is a cap on
                // DISTINCT VALUES while engineered-wood's DictionaryPageSizeLimit is BYTES, so there is nothing
                // to map it onto.
                if (persisted.DictionarySizeLimit is { } dsl)
                {
                    if (_nativeWrite) { dictLimit = dsl; }
                    else { dropped.Add(ParquetTuning.DictionarySizeLimitKey); }
                }
                // The two file-ROTATING knobs cannot be honoured on ANY path today (DuckDB refuses them with
                // PARTITION_BY, and without it writes a directory where a Delta `add` must name one file), so a
                // persisted one is always dropped. Persisting it is still right: the declaration outlives the
                // limitation, and when upstream lifts it the property starts being honoured with no migration.
                if (persisted.RowGroupsPerFile is not null) { dropped.Add(ParquetTuning.RowGroupsPerFileKey); }
                if (persisted.FileSizeBytes is not null) { dropped.Add(ParquetTuning.FileSizeBytesKey); }
                if (dropped.Count > 0)
                {
                    // Debug, not Warning: ignoring here is CORRECT rather than degraded. It is still logged
                    // because the choice is otherwise invisible from SQL.
                    _log.LogDebug(
                        "delta write {Path}: table declares {Count} parquet propert(ies) this engine cannot "
                        + "honour ({Keys}) — ignored (engine: {Engine})",
                        tablePath, dropped.Count, string.Join(", ", dropped),
                        _nativeWrite ? "native_write" : "engineered-wood codec");
                }
            }
        }

        var partition = nativePartitionColumns is { Count: > 0 } ? nativePartitionColumns : settingPartition;
        var codec = ParseCompression(compression);

        if (codec is null && rowGroup is null && bloom is null && (partition is null || partition.Count == 0)
            && (replaceWhere is null || replaceWhere.Count == 0) && schemaMode == DeltaSchemaMode.None
            && rowGroupBytes is null && rowGroupsPerFile is null && dictLimit is null && fileBytes is null
            && parquetVersion == DeltaParquetVersion.Default && compressionLevel is null
            && bloomFpp is null)
        {
            return null;
        }
        return ValidateSpecForEngine(new DeltaWriteSpec(codec, rowGroup, bloom, partition, replaceWhere,
                                                        schemaMode)
        {
            RowGroupSizeBytes = rowGroupBytes,
            RowGroupsPerFile = rowGroupsPerFile,
            DictionarySizeLimit = dictLimit,
            FileSizeBytes = fileBytes,
            ParquetVersion = parquetVersion,
            CompressionLevel = compressionLevel,
            BloomFilterFpp = bloomFpp,
        });
    }

    /// <summary>Maps a SCHEMA_MODE string (case-insensitive) to <see cref="DeltaSchemaMode"/>; unknown => None.</summary>
    private static DeltaSchemaMode ParseSchemaMode(string? s) => (s ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "merge" => DeltaSchemaMode.Merge,
        "overwrite" => DeltaSchemaMode.Overwrite,
        _ => DeltaSchemaMode.None,
    };

    /// <summary>Reads a JSON OBJECT option (e.g. <c>replace_where</c>) as a string→string map — a partition
    /// column→value equality set. A JSON string value is stringified. Null when absent/empty/not an object.</summary>
    private static IReadOnlyDictionary<string, string>? ParseMapOption(string? optionsJson, string key)
    {
        if (string.IsNullOrEmpty(optionsJson)) { return null; }
        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(key, out var el)
                && el.ValueKind == JsonValueKind.Object)
            {
                var map = new Dictionary<string, string>(System.StringComparer.Ordinal);
                foreach (var p in el.EnumerateObject())
                {
                    map[p.Name] = p.Value.ValueKind == JsonValueKind.String ? (p.Value.GetString() ?? "") : p.Value.ToString();
                }
                return map.Count > 0 ? map : null;
            }
        }
        catch (JsonException) { }
        return null;
    }

    private const string DeltaBackendName = "engineeredwooddelta";

    private static string Normalize(string p) => p.Replace('\\', '/');

    /// <summary>Resolves (once) the OneLake lakehouse shape via the Fabric API + (schema-enabled) SQL endpoint.
    /// Null for non-OneLake roots. Network calls; cached for the catalog's lifetime (refreshed on re-ATTACH).</summary>
    private FabricLakehouse.OneLakeInfo? OneLake()
    {
        if (!_oneLakeResolved)
        {
            _oneLake = FabricLakehouse.IsOneLake(_root) ? FabricLakehouse.Resolve(_root, _fabricCredential) : null;
            _oneLakeResolved = true;
        }
        return _oneLake;
    }

    /// <summary>The Delta table folder for a (schema, table). A schema-enabled OneLake lakehouse stores tables at
    /// <c>&lt;root&gt;/&lt;schema&gt;/&lt;table&gt;</c>; everything else is flat <c>&lt;root&gt;/&lt;table&gt;</c>
    /// (the DuckDB schema is then the single "main", ignored).</summary>
    /// <summary>The LAST element of a schema path — the name a log line, an error message or the
    /// function-namespace guard wants. ⚠ NEVER the thing to resolve a DIRECTORY with: that is TablePath's
    /// job, and taking the leaf there is precisely the nested-write bug ABI v92 exists to end.</summary>
    internal static string SchemaLeaf(IReadOnlyList<string> schemaPath) =>
        schemaPath.Count == 0 ? string.Empty : schemaPath[schemaPath.Count - 1];

    internal string TablePath(string schema, string table) =>
        SchemaLayout ? _root + "/" + schema + "/" + table : _root + "/" + table;

    /// <summary>The storage directory of a table addressed by its full SCHEMA PATH (outermost first) — the
    /// nested-layout form of <see cref="TablePath(string,string)"/>.</summary>
    /// <remarks>
    /// ⚠⚠ EVERY SEGMENT IS A REAL DIRECTORY, "main" INCLUDED, which makes nested mode exactly the
    /// <c>schemas</c> layout generalised to any depth — at depth 1 the two produce the identical path.
    /// An earlier version gave a ROOT-LEVEL table the synthetic schema "main" (the FLAT layout's rule) and
    /// resolved <c>["main"]</c> to the root; a smoke test killed it, because <c>CREATE TABLE
    /// cat.main.t</c> under <c>schemas true</c> makes a REAL <c>&lt;root&gt;/main/</c> folder — so the
    /// commonest existing layout would have collided with the synthetic name on the very first ATTACH.
    /// Root-level tables are skipped instead (see DiscoverNestedTables), exactly as <c>schemas true</c>
    /// already skips them — but LOUDLY.
    /// </remarks>
    internal string TablePath(IReadOnlyList<string> schemaPath, string table) =>
        // ⚠⚠ A DEPTH-1 PATH DELEGATES TO THE NAME OVERLOAD RATHER THAN JOINING. Since ABI v91 the host
        // calls THIS one for every table, nested or not, so joining unconditionally put a FLAT catalog's
        // tables at <root>/main/<table> — MEASURED as exactly that: a plain `PROVIDER 'delta'` attach wrote
        // <root>/loose and then looked for <root>/main/loose, so the table vanished on re-attach. Depth 1
        // is the layout question the name overload already answers (flat vs schemas vs OneLake); only a
        // deeper path, which no layout but schemas 'nested' can produce, is a literal directory chain.
        schemaPath.Count <= 1
            ? TablePath(schemaPath.Count == 0 ? MainSchema : schemaPath[0], table)
            : _root + "/" + string.Join("/", schemaPath) + "/" + table;

    // The host-consumed capability doc (ABI v71, read once at ATTACH). `exact_filter_pushdown` is derived
    // from the SAME _pushdownMode the diagnostic ServerInfo row reads, so the two surfaces cannot drift.
    //
    // The two SORT capabilities are declared UNCONDITIONALLY, and for one reason that covers both: this
    // provider's ORDER BY is rendered into SQL that DuckDB itself executes (the native reader's
    // read_parquet queries), so the comparator picking a pushed top-n IS the comparator of the TopN DuckDB
    // keeps above the scan. There is no second engine whose sort could disagree.
    //   • `is_binary_collation` — a SQL-Server-shaped NAME for a provider-agnostic question ("does this
    //     source order strings as DuckDB does"). For a foreign engine the answer is conditional on its
    //     collation; here it is unconditionally yes, for every type. Delta corroborates rather than
    //     decides it: the protocol carries no per-column collation, and the stats a pruner compares are
    //     binary-truncated UTF-8 — which is also what DeltaFilterBuilder's own doc has always ASSUMED,
    //     while this doc withheld the flag that makes it true.
    //   • `null_order_expressible` — DuckDB spells NULLS FIRST/LAST, so the reader renders the resolved
    //     placement per key instead of being held to one fixed convention. Without it the shape people
    //     actually write does not push at all: DuckDB's default is NULLS LAST for ASC, which is the exact
    //     case the host's SQL-Server-shaped gate rejects on a nullable column.
    //
    // ⚠ Declared for the CODEC engine too, and that is safe by the standing pushdown contract rather than
    // by luck: the codec path consumes neither `top` nor `order_by`, and ignoring a pushed hint is always
    // correct because DuckDB re-applies its own TopN. What must never happen is a provider honouring the
    // LIMIT while dropping the ORDER BY — the reader's own gate is what prevents that (see
    // DeltaNativeReader's suffix construction), not this declaration.
    //
    // `supports_nested_schemas` rides the `schemas 'nested'` ATTACH option and nothing else. It is the switch
    // that makes DuckDB offer `cat.a.b.t` at all, so declaring it without the depth-aware discovery below
    // would offer a syntax that resolves to nothing — which is why the option drives both.
    public string CapabilitiesJson
    {
        get
        {
            var caps = "\"is_binary_collation\":true,\"null_order_expressible\":true";
            if (_pushdownMode == PushdownMode.Exact)
            {
                // native_read applies the filters exactly; the codec engine prunes with them and the host re-applies
                caps = (_nativeRead ? "\"exact_filter_pushdown\":true," : "\"superset_filter_pushdown\":true,") + caps;
                // the codec engine asks a hash join's filter itself, inside engineered-wood's row-group reads
                // (DeltaReadOptions.RowMasks), so the other columns of rejected rows go undecoded (EW #502).
                // FABRICATOR_JOIN_FILTER_MASKS=0 turns it off (A/B).
                if (!_nativeRead && DeltaJoinFilter.Enabled)
                {
                    caps += ",\"join_filter_lookup\":true";
                }
            }
            if (NestedLayout)
            {
                caps += ",\"supports_nested_schemas\":true";
            }
            // DELETE / UPDATE / MERGE … RETURNING (DeltaCatalog.Returning.cs)
            caps += ",\"dml_returning\":true";
            // `concurrent_merge_actions`: a MERGE's INSERT may run beside one UPDATE or DELETE action — every change
            // to a table's buffered state in a transaction is taken under DeltaTableBinding.Gate.
            caps += ",\"concurrent_merge_actions\":true";
            // `parallel_table_open`: table_open / table_schema / table_info for DIFFERENT tables may run at once
            // (per-transaction state is a ConcurrentDictionary of bindings, each pin behind its own lock), so a
            // catalog enumeration opens its tables in parallel. On OneLake each open is a log listing plus a few
            // reads (~1.5 s); dbt's information_schema scan over 29 tables took 43 s one after another.
            caps += ",\"parallel_table_open\":true";
            // `file_scan` (ABI v101 table_file_plan): the host may ask for a file plan and read the files itself.
            // Declared only where a plan can come back — asking is a crossing that BINDS the table in the
            // transaction, so a provider that would decline anyway must not be asked
            // (verify_delta_partition_stats:288 on the codec engine).
            if (_nativeRead)
            {
                caps += ",\"file_scan\":true";
            }
            // `cache_local_files`: the native reader opens a OneLake table through our onelake:// filesystem,
            // and DuckDB 2.0's file cache only caches the remote prefixes it knows (upstream 8ff69049cd0), so
            // without this every read refetches every byte (TPC-H SF1 on OneLake: 81 s -> 39 s). The host sets
            // the GLOBAL setting unless the user set it. The codec engine reads its data files through onelake://
            // too (AdlsGen2TableFileSystem.OpenReadAsync) unless FABRICATOR_ONELAKE_HOST_READS=0.
            if ((_nativeRead || AdlsGen2TableFileSystem.HostDataReads) && (FabricLakehouse.IsOneLake(_root)
                                || _root.StartsWith("onelake://", StringComparison.OrdinalIgnoreCase)))
            {
                caps += ",\"cache_local_files\":true";
            }
            return "{" + caps + "}";
        }
    }

    // ── catalog discovery (the five dedicated list members — ABI v72; the kind multiplexer is gone). The
    // per-TABLE questions live on the typed ITableBinding members (DeltaTableBinding), reached through the host's
    // table_* session — the 4c re-encoding arms died with the transport they encoded for.

    // CatalogSchemaNames, not SchemaNames: the advertised set includes the `delta` (and, on a OneLake root,
    // `fabric`) function namespace. See CatalogSchemaNames for why the two lists must stay separate.
    public IArrowArrayStream GetSchemas() => SingleColumn("schema_name", CatalogSchemaNames());

    public IArrowArrayStream GetTables() => DiscoverTables();

    // ── the PATH-shaped discovery (ABI v90). Overridden ONLY because this provider can nest: without
    // schemas 'nested' both members fall back to the interface default, which widens the flat streams above
    // into depth-1 paths — byte-identical to what they emitted before paths existed.
    public IArrowArrayStream GetSchemaPaths() => NestedLayout
        ? SchemaPathAdapter.PathTable("schema_path", NestedSchemaPaths())
        : SchemaPathAdapter.WidenFirstColumn(GetSchemas(), "schema_path");

    public IArrowArrayStream GetTablePaths()
    {
        if (!NestedLayout)
        {
            return SchemaPathAdapter.WidenFirstColumn(GetTables(), "schema_path");
        }
        var tables = DiscoverNestedTables();
        var paths = new List<IReadOnlyList<string>>(tables.Count);
        var names = new List<string>(tables.Count);
        var types = new List<string>(tables.Count);
        foreach (var (path, table) in tables)
        {
            paths.Add(path);
            names.Add(table);
            types.Add("BASE TABLE");
        }
        return SchemaPathAdapter.PathTable("schema_path", paths, ("table_name", names), ("table_type", types));
    }

    /// <summary>Every schema PATH a nested root advertises: the synthetic "main", each discovered table's
    /// own path AND every PREFIX of it, plus the <c>delta</c> function namespace.</summary>
    /// <remarks>⚠ The PREFIXES matter: <c>a/b/t</c> makes <c>a.b</c> a schema, but it also makes <c>a</c>
    /// one, and a level the provider does not advertise would exist only because the host happens to create
    /// intermediate entries while registering the table. Advertising them keeps `duckdb_schemas()` honest
    /// about a level that holds nothing but other levels.
    /// ⚠ An EMPTY directory level is still not discovered, for the same reason an empty schema is not in
    /// the flat layout: nothing under it carries a `_delta_log` to find.</remarks>
    private List<IReadOnlyList<string>> NestedSchemaPaths()
    {
        var seen = new SortedSet<string>(System.StringComparer.Ordinal) { MainSchema };
        var paths = new List<IReadOnlyList<string>>();
        foreach (var (path, _) in DiscoverNestedTables())
        {
            for (int depth = 1; depth <= path.Length; depth++)
            {
                seen.Add(string.Join("/", path[..depth]));
            }
        }
        // The function namespace is FLAT by construction — delta.checkpoint() and friends are declared, not
        // discovered, so they can never sit under a nested level.
        seen.Add(DeltaFunctions.SchemaName);
        foreach (var key in seen)
        {
            paths.Add(key.Split('/'));
        }
        return paths;
    }

    // Provider-declared CATALOG-BOUND custom functions (schema_name, name, kind). Built IN MEMORY —
    // unlike SqlServerCatalog, this provider has no SQL engine to assemble a discovery query with, and
    // nothing here is discovered anyway: the set is what the provider declares. `__all__` expands across
    // discovered schemas (lazily — an empty set costs no schema enumeration, which on OneLake is I/O).
    public IEnumerable<FunctionDeclaration> GetFunctions() => Functions.Declarations(DataSchemaPaths);

    // Provider-declared CATALOG-BOUND macros (schema, name, create_sql), bound by the host into this
    // catalog's schemas as db.schema.m(...). Local declarations — nothing here touches storage, which is
    // exactly why they ride their own discovery entry instead of a SQL discovery stream.
    public IEnumerable<CatalogMacroDefinition> GetMacros() => ExpandCatalogMacroSchemas();
    public IEnumerable<ViewDefinition> GetViews() => ExpandCatalogViewSchemas();

    // DIAGNOSTIC capability rows (property, value) for fabricator_server_info() — since ABI v71 the HOST
    // reads CapabilitiesJson instead (same _pushdownMode source, so the two cannot drift).
    // `exact_filter_pushdown` / `superset_filter_pushdown` = which way the host sets filter_pushdown=true on this
    // catalog's scans, governed by the pushdown_filters mode: native_read applies the erased TableFilterSet 1:1
    // (read_parquet WHERE), the codec engine prunes with it and the host re-applies it; None/Static keep
    // filter_pushdown=false so DuckDB re-applies everything above the scan.
    public IArrowArrayStream GetServerInfo() => TwoColumn(
        "property", new[] { "exact_filter_pushdown", "superset_filter_pushdown" },
        "value", new[]
        {
            _pushdownMode == PushdownMode.Exact && _nativeRead ? "true" : "false",
            _pushdownMode == PushdownMode.Exact && !_nativeRead ? "true" : "false",
        });

    /// <summary>Ambient-transaction resolution for a table BIND: GET-OR-CREATE (the <see cref="AmbientTxn"/>
    /// semantics — the first read-path crossing is a legitimate creator, or an autocommit schema open would
    /// never share its pin/open and the 195-of-291-seconds redundant-replay shape would return).</summary>
    public ITransaction? ResolveTransaction(long txnId) => txnId != 0 ? _txns.GetOrCreate(txnId) : null;

    /// <summary>The commit history behind <c>cat.delta.snapshots('schema.table')</c>
    /// (version, timestamp, operation, operation_parameters).</summary>
    private IArrowArrayStream SnapshotsCore(string tableRef) =>
        DeltaReader.GetSnapshots(Opener(), ResolveTableRefPath(tableRef, "delta.snapshots"));

    /// <summary>The Change Data Feed behind <c>cat.delta.changes('schema.table', from := …)</c>. Bound
    /// mutual-exclusion is validated by the function surface; timestamp bounds resolve in
    /// <see cref="DeltaReader.GetChangesBounded"/> (from_ts = first version at-or-after, to_ts = last
    /// at-or-before, empty feed past either end of the history).</summary>
    private IArrowArrayStream ChangesCore(
        string tableRef, long? from, long? to, System.DateTime? fromTs, System.DateTime? toTs) =>
        DeltaReader.GetChangesBounded(
            Opener(), ResolveTableRefPath(tableRef, "delta.changes"), from, to, fromTs, toTs);

    // cat.delta.diff('schema.table', starting_version := …): the rows that differ between two versions, from the
    // log and the data files, for a table without a change data feed (DeltaNativeReader.ReadDiff).
    private IArrowArrayStream DiffCore(
        string tableRef, long? from, long? to, System.DateTime? fromTs, System.DateTime? toTs) =>
        DeltaReader.GetDiffBounded(
            Opener(), ResolveTableRefPath(tableRef, "delta.diff"), from, to, fromTs, toTs);

    // Resolve a '<schema>.<table>' reference (schema mandatory on a schema-enabled lakehouse, defaults to
    // "main" on a flat catalog) to the table's folder path. Shared by the txn-version functions.
    private string ResolveTableRefPath(string? tableRef, string context)
    {
        if (string.IsNullOrEmpty(tableRef))
        {
            throw new System.ArgumentException($"{context}: a table is required ('schema.table').");
        }
        string? schema = null;
        string table = tableRef!;
        int dot = tableRef!.IndexOf('.');
        if (dot >= 0)
        {
            schema = tableRef.Substring(0, dot);
            table = tableRef.Substring(dot + 1);
        }
        string resolvedSchema;
        if (!string.IsNullOrEmpty(schema))
        {
            resolvedSchema = schema!;
        }
        else if (SchemaLayout)
        {
            throw new System.InvalidOperationException(
                $"{context}: a schema is required on a schema-enabled lakehouse — use 'schema.table'.");
        }
        else
        {
            resolvedSchema = MainSchema;
        }
        return TablePath(resolvedSchema, table);
    }

    // cat.delta.get_transaction_version('schema.table', 'app'): the latest `txn`-action version for an app id —
    // the Delta idempotent-append high-water mark. 1 row: (app_id, version — NULL when the app never committed
    // one).
    private IArrowArrayStream GetTxnVersionCore(string tableRef, string appId)
    {
        var path = ResolveTableRefPath(tableRef, "delta.get_transaction_version");
        long? version = DeltaReader.GetAppTransactionVersion(Opener(), path, appId);
        return AppTxnRow(appId, version);
    }

    // cat.delta.set_transaction_version('schema.table', 'app', version [, expected := …]): PARK an
    // application-transaction version on the current explicit transaction. At COMMIT the flush
    // compares-and-swaps it against the LATEST snapshot's AppTransactions (expected null = "must not exist
    // yet" — never "do not check") and emits the `txn` action ATOMICALLY with the transaction's fused commit —
    // a retried batch whose first attempt landed then FAILS the CAS instead of duplicating data (Delta's
    // exactly-once mechanism; duckdb-delta / Spark txnAppId parity). Runs at EXECUTION, where
    // ArrowStreamInitGlobal has established the ambient transaction id.
    private IArrowArrayStream SetTxnVersionCore(string tableRef, string appId, long version, long? expected)
    {
        var path = ResolveTableRefPath(tableRef, "delta.set_transaction_version");
        long txnId = AmbientTransaction.Current;
        if (!IsExplicitTxn(txnId))
        {
            throw new System.InvalidOperationException(
                "delta.set_transaction_version: requires an explicit transaction (BEGIN … COMMIT) — the "
                + "version is compared-and-swapped atomically with the transaction's commit.");
        }
        var txn = _txns.GetOrCreate(txnId);
        var pending = txn.GetOrCreate(path);
        // Pin the transaction's base version (like any read) so the flush has a rebase base even for an
        // otherwise append-only transaction.
        pending.PinVersion(
            inst => DeltaReader.ResolveVersionAsOf(Opener(), path, inst, _log), System.DateTime.UtcNow);
        pending.AppTxnVersions[appId] = (version, expected);
        _log.LogInformation(
            "delta txn {Txn} set app-transaction {Path}: app='{App}' version={Version} expected={Expected}",
            txnId, path, appId, version, expected?.ToString() ?? "<none>");
        return AppTxnRow(appId, version);
    }

    // The (app_id, version) row both transaction-version functions return — built against the SAME schema the
    // function surface declares (DeltaFunctions.AppTxnSchema), so declaration and batches cannot drift.
    private static IArrowArrayStream AppTxnRow(string appId, long? version) =>
        new InMemoryArrayStream(DeltaFunctions.AppTxnSchema, new[] { DeltaFunctions.AppTxnRow(appId, version) });

    // cat.delta.tblproperties('schema.table'): the table's delta.* properties as (property, value) rows,
    // sorted by key.
    private IArrowArrayStream TblPropertiesCore(string tableRef)
    {
        var path = ResolveTableRefPath(tableRef, "delta.tblproperties");
        var props = DeltaReader.GetTableProperties(Opener(), path);
        var keys = props.Keys.OrderBy(k => k, System.StringComparer.Ordinal).ToArray();
        var vals = keys.Select(k => props[k]).ToArray();
        return PropertiesRows(keys, vals);
    }

    // (property, value) rows against the schema the delta.tblproperties/set_tblproperties surface declares
    // (DeltaFunctions.PropertiesSchema) — one schema instance for declaration and batches.
    private static IArrowArrayStream PropertiesRows(IReadOnlyList<string> keys, IReadOnlyList<string?> vals)
    {
        var k = new StringArray.Builder();
        var v = new StringArray.Builder();
        for (int i = 0; i < keys.Count; i++)
        {
            k.Append(keys[i]);
            if (vals[i] is { } s) { v.Append(s); } else { v.AppendNull(); }
        }
        return new InMemoryArrayStream(DeltaFunctions.PropertiesSchema, new[]
        {
            new RecordBatch(DeltaFunctions.PropertiesSchema, new IArrowArray[] { k.Build(), v.Build() }, keys.Count),
        });
    }

    // cat.delta.checkpoint('schema.table'): write a checkpoint for the table's CURRENT version now, instead
    // of waiting for a commit to land on a checkpointInterval multiple — the direct lever on the next
    // reader's log-replay cost (the profiled OneLake table's dominant span). Immediate and administrative
    // (like OPTIMIZE/VACUUM); engineered-wood also runs log cleanup after it, exactly as on an automatic
    // checkpoint. Runs at EXECUTION, never at bind (the binding defers the core — see StreamTableBinding).
    private IArrowArrayStream CheckpointCore(string tableRef)
    {
        var path = ResolveTableRefPath(tableRef, "delta.checkpoint");
        long version = DeltaReader.Checkpoint(Opener(), path);
        _log.LogInformation("delta checkpoint {Path}: v{Version}", path, version);
        var v = new Int64Array.Builder();
        v.Append(version);
        return new InMemoryArrayStream(DeltaFunctions.CheckpointSchema, new[]
        {
            new RecordBatch(DeltaFunctions.CheckpointSchema, new IArrowArray[] { v.Build() }, 1),
        });
    }

    // cat.delta.restore('schema.table', version := n | timestamp := ts): RESTORE TABLE, as engineered-wood's
    // DeltaTable.RestoreAsync does it (a new commit; no data file read or written). Immediate and administrative,
    // like OPTIMIZE. The cached table entry is stale afterwards (other files, possibly another schema): the binding
    // reports SchemaMayChange, and the per-transaction caches are dropped here like after a DDL.
    private IArrowArrayStream RestoreCore(string tableRef, long? version, DateTime? timestamp, bool ignoreMissingFiles)
    {
        var path = ResolveTableRefPath(tableRef, "delta.restore");
        var r = DeltaReader.Restore(Opener(), path, version, timestamp, ignoreMissingFiles);
        _tableConfigCache.TryRemove(path, out _);
        InvalidateReadCache();
        _log.LogInformation("delta restore {Path}: v{Restored} -> v{Version} (committed={Committed}, +{Restored2} -{Removed} files)",
            path, r.RestoredVersion, r.Version, r.Committed, r.NumRestoredFiles, r.NumRemovedFiles);
        var s = DeltaFunctions.RestoreSchema;
        IArrowArray I(long v) => new Int64Array.Builder().Append(v).Build();
        var committed = new BooleanArray.Builder().Append(r.Committed).Build();
        return new InMemoryArrayStream(s, new[]
        {
            new RecordBatch(s, new IArrowArray[]
            {
                I(r.Version), I(r.RestoredVersion), committed, I(r.TableSizeAfterRestore), I(r.NumOfFilesAfterRestore),
                I(r.NumRemovedFiles), I(r.NumRestoredFiles), I(r.RemovedFilesSize), I(r.RestoredFilesSize),
            }, 1),
        });
    }

    // cat.delta.set_tblproperties('schema.table', properties): SET/UNSET properties in ONE commit through
    // engineered-wood's AlterTablePropertiesAsync (DeltaReader.SetTableProperties), Spark's ALTER TABLE … SET/UNSET
    // TBLPROPERTIES: `properties` is a JSON object {"delta.isolationLevel":"Serializable", …} (a null value UNSETs);
    // a property that enables a table FEATURE declares it in the protocol in the same commit, and what Spark refuses
    // (column mapping off, row tracking on files without row ids, …) is refused. A delta.constraints.<name> key is a
    // CHECK constraint (checked against the rows, in a call of its own). Commits IMMEDIATELY (like OPTIMIZE/VACUUM)
    // — an administrative metadata change, not part of a surrounding DuckDB transaction. Runs at EXECUTION, never at
    // bind (the binding defers the core — see StreamTableBinding).
    private IArrowArrayStream SetTblPropertiesCore(string tableRef, string propsJson)
    {
        var path = ResolveTableRefPath(tableRef, "delta.set_tblproperties");
        if (string.IsNullOrWhiteSpace(propsJson))
        {
            throw new System.ArgumentException(
                "delta.set_tblproperties: a JSON object of property->value is required, e.g. "
                + "'{\"delta.isolationLevel\":\"Serializable\"}'.");
        }
        var updates = new List<KeyValuePair<string, string?>>();
        using (var doc = System.Text.Json.JsonDocument.Parse(propsJson))
        {
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                throw new System.ArgumentException("delta.set_tblproperties: properties must be a JSON object.");
            }
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                string? val = p.Value.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.Null => null,
                    System.Text.Json.JsonValueKind.String => p.Value.GetString(),
                    _ => p.Value.GetRawText(), // numbers/booleans -> their literal text (Delta config is string-typed)
                };
                updates.Add(new KeyValuePair<string, string?>(p.Name, val));
            }
        }
        if (updates.Count == 0)
        {
            throw new System.ArgumentException("delta.set_tblproperties: no properties given.");
        }
        long version = DeltaReader.SetTableProperties(Opener(), path, updates);
        // Any config-derived property may have changed — fabricator.sortedBy AND the fabricator.parquet.*
        // tuning both come from here, so one eviction covers both.
        _tableConfigCache.TryRemove(path, out _);
        _log.LogInformation("delta set tblproperties {Path}: {Count} propertie(s) -> v{Version}",
            path, updates.Count, version);
        var keys = updates.Select(u => u.Key).ToArray();
        var vals = updates.Select(u => u.Value ?? "<unset>").ToArray();
        return PropertiesRows(keys, vals);
    }

    // The table's WHOLE Delta configuration per table path, read ONCE per catalog instance (every read is a
    // `_delta_log` LIST — an extra table open per append otherwise); invalidated on set_tblproperties / DROP /
    // RENAME through this catalog. ⚠ ONE cache for every config-derived property (fabricator.sortedBy AND the
    // fabricator.parquet.* tuning) on purpose: two caches would mean two opens per append and two sets of
    // invalidation sites to keep in sync. A property changed by ANOTHER writer takes effect here on re-attach —
    // acceptable for BOTH consumers, and for the same reason: each governs advisory LAYOUT / storage format,
    // never correctness. Nothing keyed on this may ever decide what a query RETURNS.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        string, IReadOnlyDictionary<string, string>?> _tableConfigCache = new();

    /// <summary>The table's Delta configuration, cached per path. ⚠ A MISS IS NEVER CACHED, and that is
    /// correctness rather than thrift: the spec for a write is resolved BEFORE the write runs, so a CTAS asks
    /// for the configuration of a table that does not exist yet. Caching that "absent" would make the CREATE's
    /// own persisted declaration invisible to every later statement in the session — measured exactly that way
    /// (the property landed in the table, and the next plain INSERT still wrote SNAPPY). Note it would have
    /// silently broken <c>fabricator.sortedBy</c> too, which shares this cache and never used to be read on a
    /// create path: an ordered table would have quietly stopped ordering its appends.</summary>
    private IReadOnlyDictionary<string, string>? TableConfig(nint opener, string path)
    {
        if (_tableConfigCache.TryGetValue(path, out var cached))
        {
            return cached;
        }
        var cfg = DeltaReader.GetTableConfigAll(opener, path);
        if (cfg is not null)
        {
            _tableConfigCache[path] = cfg;
        }
        return cfg;
    }

    private IReadOnlyList<string>? SortedByFromConfig(nint opener, string path, Schema schema)
    {
        var cols = DeltaWriter.ParseSortedBy(
            TableConfig(opener, path) is { } cfg && cfg.TryGetValue(DeltaWriter.SortedByKey, out var v) ? v : null);
        if (cols is not { Count: > 0 })
        {
            return null;
        }
        // Tolerate schema drift: order only by the persisted columns PRESENT in this write's schema.
        var present = new List<string>(cols.Count);
        foreach (var c in cols)
        {
            foreach (var f in schema.FieldsList)
            {
                if (string.Equals(f.Name, c, System.StringComparison.OrdinalIgnoreCase))
                {
                    present.Add(c);
                    break;
                }
            }
        }
        return present.Count > 0 ? present : null;
    }

    // The ordered-write wrap: run the live input stream through the HOST engine's ORDER BY — DuckDB's
    // EXTERNAL (disk-spilling) sort absorbs the global reorder, so the bridge pipeline stays streaming
    // (channel backpressure feeds the sort; the sorted stream feeds whichever write path runs next).
    private static IArrowArrayStream SortStream(IArrowArrayStream data, IReadOnlyList<string> cols)
    {
        // A FIXED name, and no cleanup even though this returns a LAZY stream: the bound input is a
        // TEMPORARY view on this call's own fresh connection, so it lives exactly as long as the stream that
        // needs it and dies with it. See RegisterArrowInputView.
        const string sortInput = "__fabricator_sort_input";
        var sb = new System.Text.StringBuilder("SELECT * FROM \"" + sortInput + "\" ORDER BY ");
        for (int i = 0; i < cols.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }
            sb.Append('"').Append(cols[i].Replace("\"", "\"\"")).Append('"');
        }
        return Host.Query(sb.ToString(), new (string, IArrowArrayStream)[] { (sortInput, data) }, HostSession.Neutral);
    }

    /// <summary>The catalog's schemas: the lakehouse schemas for a schema-enabled OneLake lakehouse; for a
    /// non-OneLake <c>schemas true</c> catalog the distinct subfolders discovered as schemas (+ always "main", the
    /// default); else the single flat "main".</summary>
    private IReadOnlyList<string> SchemaNames()
    {
        var ol = OneLake();
        if (ol?.SchemaEnabled == true)
        {
            var schemas = new SortedSet<string>(System.StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(ol.DefaultSchema))
            {
                schemas.Add(ol.DefaultSchema!); // always expose the default schema (so CREATE works when empty)
            }
            foreach (var (s, _) in ol.Tables)
            {
                schemas.Add(s);
            }
            if (schemas.Count == 0)
            {
                schemas.Add(MainSchema);
            }
            return new List<string>(schemas);
        }
        if (NestedLayout)
        {
            // TOP-LEVEL names only: this flat list feeds GetSchemas, which a nested root does not answer
            // (GetSchemaPaths does). The `__all__` expansion reads DataSchemaPaths, which covers every level.
            var top = new SortedSet<string>(System.StringComparer.Ordinal) { MainSchema };
            foreach (var (path, _) in DiscoverNestedTables())
            {
                top.Add(path[0]);
            }
            return new List<string>(top);
        }
        if (ol is null && _schemas)
        {
            // schemas-mode local/S3: schemas = the <root>/<schema>/ subfolders that contain a table, plus "main"
            // (the default, so the catalog always has a schema). An EMPTY created schema with no tables yet does
            // not survive a re-attach (it has no _delta_log to glob) — a documented limitation.
            var schemas = new SortedSet<string>(System.StringComparer.Ordinal) { MainSchema };
            foreach (var (s, _) in DiscoverTablePairs())
            {
                schemas.Add(s);
            }
            return new List<string>(schemas);
        }
        return new[] { MainSchema };
    }

    /// <summary>
    /// Refuses DDL that would put a TABLE into a FUNCTION namespace (<c>delta</c> everywhere; <c>fabric</c> on
    /// a OneLake root).
    /// </summary>
    /// <remarks>
    /// <para>The schemas are synthetic — declared by this provider to host functions, backed by no storage —
    /// but the host cannot know that and will happily route <c>CREATE TABLE cat.delta.t</c> here, which would
    /// create a real Delta table in a <c>delta/</c> folder. Nothing would break immediately; the damage is that
    /// on the next ATTACH the name is ALSO discovered as a data schema, so a namespace deliberately separated
    /// from the user's tables quietly stops being separate, and the folder now has to be cleaned up by
    /// hand.</para>
    /// <para>Refusing costs one comparison and names the fix. Each refusal applies only where its synthetic
    /// schema exists — elsewhere the name is an ordinary one a user is entitled to use for their own data, and
    /// forbidding it there would be inventing a reserved word (which is why <c>fabric</c> stays
    /// OneLake-gated while <c>delta</c>, registered on every attach, is refused on every attach).</para>
    /// </remarks>
    private void RejectFunctionSchemaDdl(string schemaName, string what)
    {
        // `delta` exists on EVERY Delta catalog (the delta.* functions are registered unconditionally);
        // `fabric` only on a OneLake root — each refusal gated on the SAME condition as its registration,
        // because where the synthetic schema does not exist the name is an ordinary one a user may take.
        if (string.Equals(schemaName, DeltaFunctions.SchemaName, System.StringComparison.OrdinalIgnoreCase))
        {
            throw new System.NotSupportedException(
                $"{what}: '{DeltaFunctions.SchemaName}' is this catalog's Delta FUNCTION namespace "
                + "(delta.snapshots / delta.changes / …), not a storage schema — it holds no tables and is "
                + "backed by no folder. Create the table in a data schema instead.");
        }
        if (FabricLakehouse.IsOneLake(_root)
            && string.Equals(schemaName, FabricApiFunctions.SchemaName, System.StringComparison.OrdinalIgnoreCase))
        {
            throw new System.NotSupportedException(
                $"{what}: '{FabricApiFunctions.SchemaName}' is this catalog's Fabric FUNCTION namespace, not a "
                + "storage schema — it holds no tables and is backed by no folder. Create the table in a data "
                + "schema instead.");
        }
    }

    /// <summary>
    /// The schemas this catalog ADVERTISES: the discovered DATA schemas plus the <c>delta</c> function
    /// namespace (every attach) and, on a OneLake root, the <c>fabric</c> one.
    /// </summary>
    /// <remarks>
    /// <para>Deliberately distinct from <see cref="SchemaNames"/>, and the split is load-bearing in BOTH
    /// directions:</para>
    /// <list type="bullet">
    ///   <item>The host drops a declared function whose schema it did not register
    ///   (<c>FabricatorCatalog::LoadCatalog</c>), so WITHOUT this the delta/Fabric function sets would silently
    ///   cease to exist — no error, just missing functions.</item>
    ///   <item>Conversely <see cref="SchemaNames"/> must NOT include them, because that list is what the
    ///   <c>__all__</c> sentinel expands over: adding <c>delta</c>/<c>fabric</c> there would re-declare the
    ///   provider's macros and <c>fab_delta_info</c> inside them, which is the per-schema duplication that
    ///   moving the Fabric functions out of <c>__all__</c> exists to remove.</item>
    /// </list>
    /// <para>Each name is gated on the SAME condition as its registration in <see cref="BuildFunctionSet"/> —
    /// the delta.* functions exist on every attach, the Fabric ones only on OneLake (a local or S3 attach
    /// registering no Fabric functions must advertise no <c>fabric</c> schema, or it would gain a permanently
    /// empty one).</para>
    /// </remarks>
    /// <summary>The DATA schemas as paths — what the <c>__all__</c> sentinel expands over. Under
    /// <c>schemas 'nested'</c> that is every level, prefixes included, so a function, macro or view declared
    /// everywhere also lands in a nested schema. Never the function namespaces (see
    /// <see cref="CatalogSchemaNames"/>).</summary>
    private IReadOnlyList<SchemaPath> DataSchemaPaths()
    {
        if (!NestedLayout)
        {
            return SchemaNames().Select(s => (SchemaPath)s).ToList();
        }
        return NestedSchemaPaths()
            .Where(p => !(p.Count == 1 && p[0] == DeltaFunctions.SchemaName))
            .Select(p => new SchemaPath(p))
            .ToList();
    }

    private IReadOnlyList<string> CatalogSchemaNames()
    {
        var data = SchemaNames();
        var all = new List<string>(data.Count + 2);
        all.AddRange(data);
        // Defensive: a DATA schema literally called "delta"/"fabric" would otherwise be listed twice, and a
        // duplicate schema name is a host-side ensure_schema collision rather than a merge. Case-INSENSITIVE on
        // purpose: DuckDB resolves schema names that way, so a lakehouse schema named "Fabric" collides just as
        // hard (and this matches RejectFunctionSchemaDdl and the SqlServer side, which must agree on the answer).
        if (!all.Contains(DeltaFunctions.SchemaName, System.StringComparer.OrdinalIgnoreCase))
        {
            all.Add(DeltaFunctions.SchemaName);
        }
        if (FabricLakehouse.IsOneLake(_root)
            && !all.Contains(FabricApiFunctions.SchemaName, System.StringComparer.OrdinalIgnoreCase))
        {
            all.Add(FabricApiFunctions.SchemaName);
        }
        return all;
    }

    /// <summary>
    /// Resolves the provider's catalog-macro declarations against THIS catalog's discovered schemas, expanding
    /// the <c>__all__</c> sentinel to one declaration per schema.
    /// </summary>
    /// <remarks>
    /// A Delta root's schema names are folder names, not known until ATTACH, so a static declaration cannot
    /// name them — hence the sentinel. A declaration naming a real schema is passed through untouched (and the
    /// host drops any whose schema it did not register, which is what makes an ATTACH <c>schema_filter</c> gate
    /// macros too).
    /// </remarks>
    /// <summary>Same <c>__all__</c> expansion for catalog VIEWS — see <see cref="ExpandCatalogMacroSchemas"/>
    /// for why the sentinel exists at all.</summary>
    private IReadOnlyList<ViewDefinition> ExpandCatalogViewSchemas()
    {
        var outList = new List<ViewDefinition>();
        IReadOnlyList<SchemaPath>? schemas = null;
        foreach (var v in DeltaBackend.DeclaredCatalogViews)
        {
            if (v.SchemaPath != CatalogFunctionSet.AllSchemas)
            {
                outList.Add(v);
                continue;
            }
            schemas ??= DataSchemaPaths();
            foreach (var s in schemas)
            {
                outList.Add(v with { SchemaPath = s });
            }
        }
        return outList;
    }

    private IReadOnlyList<CatalogMacroDefinition> ExpandCatalogMacroSchemas()
    {
        var declared = DeltaBackend.DeclaredCatalogMacros;
        var outList = new List<CatalogMacroDefinition>();
        IReadOnlyList<SchemaPath>? schemas = null;
        foreach (var m in declared)
        {
            if (m.SchemaPath != CatalogFunctionSet.AllSchemas)
            {
                outList.Add(m);
                continue;
            }
            schemas ??= DataSchemaPaths();
            foreach (var s in schemas)
            {
                outList.Add(m with { SchemaPath = s });
            }
        }
        return outList;
    }

    /// <summary>The deepest schema nesting <c>schemas 'nested'</c> will walk. A guard against a runaway
    /// recursion over a tree that is not a lakehouse at all (an ATTACH pointed at a home directory), not a
    /// protocol limit — it REFUSES rather than truncates, because silently not discovering a table is the
    /// failure mode this whole feature exists to avoid.</summary>
    private const int MaxNestedDepth = 16;

    /// <summary>Discovers (schema PATH, table) pairs under a <c>schemas 'nested'</c> root: the directory tree
    /// IS the schema tree, and a directory holding a <c>_delta_log</c> is a TABLE rather than one more
    /// level. Nested mode is the <c>schemas</c> layout generalised: every segment is a real directory, so
    /// at depth 1 the two discover exactly the same thing.</summary>
    /// <remarks>
    /// <para>⚠⚠ A DELTA TABLE SITTING DIRECTLY UNDER THE ROOT IS SKIPPED, WITH A WARNING NAMING IT. Every
    /// schema segment here is a real directory, so a root-level table has no directory to name its schema
    /// — and <c>schemas true</c>, which nested mode generalises, does not discover one either (its glob is
    /// two levels deep). Giving it the synthetic "main" instead was tried and is WRONG: <c>schemas</c>
    /// mode creates a real <c>&lt;root&gt;/main/</c> folder for <c>cat.main.t</c>, so the synthetic name
    /// would collide with the commonest existing layout and one of the two sets of tables would read from
    /// the wrong directory with nothing failing. Skipping is the honest answer; the warning is what keeps
    /// it from being silent.</para>
    /// <para>⚠ The local walk is O(dirs) syscalls; the object-store leg is ONE recursive glob
    /// (<c>**</c>), which is O(commit files) and therefore the expensive shape this repo already records
    /// (~85 ms per active file on S3). One listing rather than one per level is the cheaper of the two
    /// available spellings. ⚠ <c>**</c> is MEASURED against DuckDB's LOCAL glob (it matches zero or more
    /// levels, so a depth-1 table is found too); the httpfs/azure implementations are a different code path
    /// and are NOT measured here.</para>
    /// <para>⚠ The plain-ADLS SDK fast path (AdlsTableDiscovery) is deliberately NOT used: its walk is
    /// fixed at one or two levels. Nested ADLS therefore pays the glob — correct, and slower.</para>
    /// <para>⚠ UNCACHED, and called several times per ATTACH (the schema paths, the table paths, and
    /// SchemaNames for the function / macro / view expansions) — exactly as <see cref="DiscoverTablePairs"/>
    /// already is, so this is not a new rule being broken. It costs more HERE than there on an object
    /// store, because each call is a recursive glob rather than a fixed-depth one. A per-ATTACH memo is
    /// the obvious fix and is deliberately not in this slice: it needs the same invalidation the rest of
    /// the discovery path does not have yet.</para>
    /// </remarks>
    private List<(string[] Path, string Table)> DiscoverNestedTables()
    {
        var found = new List<(string[] Path, string Table)>();
        if (System.IO.Directory.Exists(_root))
        {
            WalkNested(_root, new List<string>(), found);
        }
        else
        {
            // ⚠ duckdb-azure refuses `**` anywhere but at the END of a pattern (MEASURED 2026-11-01 on a plain
            // ADLS Gen2 account: "abfss do not manage recursive lookup patterns … only pattern ending by ** are
            // allowed"), which failed every nested ATTACH on Azure — OneLake included. There the whole tree is
            // listed and the filter below keeps the _delta_log entries; S3 lists the whole prefix for a `**`
            // pattern anyway (an object store matches client-side), so the cost is the same shape.
            bool azure = _root.StartsWith("abfss://", System.StringComparison.OrdinalIgnoreCase)
                         || _root.StartsWith("az://", System.StringComparison.OrdinalIgnoreCase)
                         || _root.StartsWith("azure://", System.StringComparison.OrdinalIgnoreCase);
            var json = HostFs.Glob(Opener(), _root + (azure ? "/**" : "/**/_delta_log/*.json"));
            // ⚠ duckdb-azure answers in ANOTHER spelling of the same location — `abfss://<host>/<filesystem>/<path>`
            // for a root written `abfss://<filesystem>@<host>/<path>` (measured) — so both are brought to the former
            // before the prefix comparison, or no table is ever found.
            var rootPrefix = AzureHostFirst(Normalize(_root)) + "/";
            var seen = new HashSet<string>(System.StringComparer.Ordinal);
            using var doc = JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var path = AzureHostFirst(Normalize(el.GetProperty("path").GetString() ?? string.Empty));
                int marker = path.IndexOf("/_delta_log/", System.StringComparison.Ordinal);
                if (marker < 0 || !path.StartsWith(rootPrefix, System.StringComparison.Ordinal))
                {
                    continue;
                }
                // <root>/<seg>/…/<table>/_delta_log/… — everything between the root and _delta_log, split.
                var relative = path.Substring(rootPrefix.Length, marker - rootPrefix.Length);
                var segments = relative.Split('/');
                if (segments[segments.Length - 1].Length == 0)
                {
                    continue;
                }
                if (!seen.Add(relative))
                {
                    continue; // one entry per TABLE, not per commit file
                }
                if (segments.Length == 1)
                {
                    WarnRootTable(segments[0]);
                    continue;
                }
                found.Add((segments[..^1], segments[segments.Length - 1]));
            }
        }

        foreach (var (schemaPath, table) in found)
        {
            if (schemaPath.Length > MaxNestedDepth)
            {
                throw Unsupported($"a schema nested {schemaPath.Length} levels deep (table '{table}'); "
                                  + $"schemas 'nested' walks at most {MaxNestedDepth}");
            }
        }
        found.Sort((x, y) =>
        {
            int c = string.CompareOrdinal(string.Join("/", x.Path), string.Join("/", y.Path));
            return c != 0 ? c : string.CompareOrdinal(x.Table, y.Table);
        });
        return found;
    }

    /// <summary><c>abfss://&lt;filesystem&gt;@&lt;host&gt;/&lt;path&gt;</c> as <c>abfss://&lt;host&gt;/&lt;filesystem&gt;/&lt;path&gt;</c>,
    /// the spelling duckdb-azure's glob returns; any other path unchanged.</summary>
    private static string AzureHostFirst(string path)
    {
        int scheme = path.IndexOf("://", System.StringComparison.Ordinal);
        if (scheme < 0)
        {
            return path;
        }
        string prefix = path.Substring(0, scheme);
        if (!prefix.Equals("abfss", System.StringComparison.OrdinalIgnoreCase)
            && !prefix.Equals("az", System.StringComparison.OrdinalIgnoreCase)
            && !prefix.Equals("azure", System.StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }
        int start = scheme + 3;
        int slash = path.IndexOf('/', start);
        string authority = slash < 0 ? path.Substring(start) : path.Substring(start, slash - start);
        int at = authority.IndexOf('@');
        if (at <= 0)
        {
            return path;
        }
        string rest = slash < 0 ? string.Empty : path.Substring(slash);
        return prefix + "://" + authority.Substring(at + 1) + "/" + authority.Substring(0, at) + rest;
    }

    private void WarnRootTable(string table) =>
        _log.LogWarning(
            "delta schemas 'nested': the Delta table '{Table}' sits directly under the root and is NOT "
            + "discovered — every schema level is a real directory here, so a table needs at least one. "
            + "Move it under a schema folder, or attach with schemas 'onelevel' or 'none'.", table);

    private void WalkNested(string dir, List<string> prefix, List<(string[] Path, string Table)> found)
    {
        if (prefix.Count > MaxNestedDepth)
        {
            throw Unsupported($"a directory nested more than {MaxNestedDepth} levels under the root "
                              + "(schemas 'nested' stops there rather than walking an arbitrary tree)");
        }
        foreach (var child in System.IO.Directory.EnumerateDirectories(dir))
        {
            var name = System.IO.Path.GetFileName(child);
            if (string.Equals(name, "_delta_log", System.StringComparison.Ordinal))
            {
                continue;
            }
            if (System.IO.Directory.Exists(System.IO.Path.Combine(child, "_delta_log")))
            {
                // A table's own subdirectories are its data / partition folders, never schemas: stop here.
                if (prefix.Count == 0)
                {
                    WarnRootTable(name);
                    continue;
                }
                found.Add((prefix.ToArray(), name));
                continue;
            }
            prefix.Add(name);
            WalkNested(child, prefix, found);
            prefix.RemoveAt(prefix.Count - 1);
        }
    }

    /// <summary><c>onelake://&lt;workspace&gt;/&lt;path&gt;</c> as the <c>abfss://</c> URI of the same place on the
    /// OneLake DFS endpoint (the host the onelake:// file system talks to).</summary>
    internal static bool TryOneLakeAsAbfss(string root, out string abfss)
    {
        abfss = string.Empty;
        if (!FabricLakehouse.IsOneLakeScheme(root))
        {
            return false;
        }
        var rest = root.Substring(FabricLakehouse.OneLakeScheme.Length);
        int slash = rest.IndexOf('/');
        string workspace = slash < 0 ? rest : rest.Substring(0, slash);
        if (workspace.Length == 0)
        {
            return false;
        }
        abfss = "abfss://" + workspace + "@onelake.dfs.fabric.microsoft.com/" + (slash < 0 ? string.Empty : rest.Substring(slash + 1));
        return true;
    }

    /// <summary>Discovers (schema, table) pairs. OneLake → the DFS-resolved list. Non-OneLake → globs the Delta
    /// commit files: flat <c>&lt;root&gt;/*/_delta_log/*.json</c> (schema "main") or, in <c>schemas</c> mode, the
    /// two-level <c>&lt;root&gt;/*/*/_delta_log/*.json</c> (the segment before <c>_delta_log</c> = table, the one
    /// before that = schema).</summary>
    private SortedSet<(string Schema, string Table)> DiscoverTablePairs()
    {
        var pairs = new SortedSet<(string Schema, string Table)>();
        var ol = OneLake();
        if (ol is not null)
        {
            // OneLake: DuckDB's azure glob can't recurse a _delta_log tree (PR #174), so tables are listed via the
            // OneLake DFS endpoint directly (GetPaths) — flat (Tables/<table>, schema "main") or schema-enabled
            // (Tables/<schema>/<table>); the schema-enabled flag is from the Fabric API. Resolved in OneLake().
            foreach (var (s, t) in ol.Tables)
            {
                pairs.Add((s, t));
            }
            return pairs;
        }

        // Plain (non-OneLake) ADLS Gen2 with a credential: walk DFS DIRECTORIES through the SDK. There is no
        // Unity Catalog to ask — that is a Fabric service — so the list comes from the filesystem either way;
        // this shape is O(tables) where the glob below is O(commit files). See AdlsTableDiscovery.
        if (_adlsCredential is not null && AdlsPath.IsAdlsGen2(_root))
        {
            return AdlsTableDiscovery.Discover(_root, _adlsCredential, _schemas, MainSchema);
        }

        // An onelake:// root — the way to a Fabric item that is not a lakehouse (a warehouse, a mirrored database),
        // since an abfss:// OneLake root is resolved through the LAKEHOUSE API: the same directory walk over the
        // OneLake DFS endpoint, when the ATTACH named a secret. The glob below would list every commit of every
        // table (measured on a warehouse of 89 tables: 23,383 files per discovery, ~4.5 s each, five per ATTACH).
        // Without a secret the glob still works (onelake:// globs with several '*' since 2026-12-12).
        if (_adlsCredential is not null && TryOneLakeAsAbfss(_root, out var oneLakeAbfss))
        {
            return AdlsTableDiscovery.Discover(oneLakeAbfss, _adlsCredential, _schemas, MainSchema);
        }

        // PLAIN LOCAL root (incl. the Fabric notebook fuse mount /lakehouse/default/Tables): discover via
        // direct System.IO enumeration — schema dirs → table dirs → Directory.Exists(_delta_log). O(dirs)
        // syscalls instead of the host glob, whose commit-file matching + per-match stat is minutes over a
        // fuse mount (measured: 258 s ATTACH on a populated lakehouse → ~1 s with this path).
        if (System.IO.Directory.Exists(_root))
        {
            foreach (var schemaDir in _schemas
                         ? System.IO.Directory.EnumerateDirectories(_root)
                         : new[] { _root })
            {
                string schemaName2 = _schemas ? System.IO.Path.GetFileName(schemaDir) : MainSchema;
                foreach (var tableDir in System.IO.Directory.EnumerateDirectories(schemaDir))
                {
                    if (System.IO.Directory.Exists(System.IO.Path.Combine(tableDir, "_delta_log")))
                    {
                        pairs.Add((schemaName2, System.IO.Path.GetFileName(tableDir)));
                    }
                }
            }
            return pairs;
        }

        // Object stores (S3 / plain ADLS): glob the commit files. schemas mode = two levels deep, else one.
        var glob = _schemas ? _root + "/*/*/_delta_log/*.json" : _root + "/*/_delta_log/*.json";
        var json = HostFs.Glob(Opener(), glob);
        using var doc = JsonDocument.Parse(json);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var path = Normalize(el.GetProperty("path").GetString() ?? string.Empty);
            int marker = path.IndexOf("/_delta_log/", System.StringComparison.Ordinal);
            if (marker < 0)
            {
                continue;
            }
            // …/<table>/_delta_log/…  → the segment before "/_delta_log/" is the table.
            int tblSlash = path.LastIndexOf('/', marker - 1);
            var table = tblSlash < 0 ? path.Substring(0, marker) : path.Substring(tblSlash + 1, marker - tblSlash - 1);
            if (table.Length == 0)
            {
                continue;
            }
            string schema = MainSchema;
            if (_schemas && tblSlash > 0)
            {
                // …/<schema>/<table>/_delta_log/…  → the segment before <table> is the schema.
                int schSlash = path.LastIndexOf('/', tblSlash - 1);
                if (schSlash >= 0)
                {
                    schema = path.Substring(schSlash + 1, tblSlash - schSlash - 1);
                }
            }
            pairs.Add((schema, table));
        }
        return pairs;
    }

    /// <summary>Discovers tables as an Arrow metadata stream (schema_name, table_name, table_type).</summary>
    private IArrowArrayStream DiscoverTables()
    {
        var pairs = DiscoverTablePairs();
        var schemaCol = new List<string>();
        var nameCol = new List<string>();
        var typeCol = new List<string>();
        foreach (var (s, t) in pairs)
        {
            schemaCol.Add(s);
            nameCol.Add(t);
            typeCol.Add("BASE TABLE");
        }
        return ThreeColumn("schema_name", schemaCol, "table_name", nameCol, "table_type", typeCol);
    }

    // Slice 4c: ScanTable is the transport ADAPTER onto the object model — the scan itself is
    // ITableBinding.Scan on the ambient-bound table (which delegates to ScanCore below; the catalog keeps the
    // body because it owns the opener, the engine flags and the overlays). One binding serves N scans
    // with different specs — BIND IS STATE, SCAN IS REQUEST, so the spec/filters stay per-call.
    public IArrowArrayStream ScanTable(string schemaName, string tableName, string? specJson,
                                       IArrowArrayStream? filterValues) =>
        BindAmbient(schemaName, tableName).Scan(specJson, filterValues);

    /// <param name="resolvedPath">The table's storage directory when the CALLER already has it — a bound
    /// table does, and on a nested root it is the only correct source: re-deriving from the LEAF schema
    /// name lands one or more levels too shallow. MEASURED as exactly that before this parameter existed:
    /// `cat.a.b.t1` opened and described `&lt;root&gt;/a/b/t1` and then SCANNED `&lt;root&gt;/b/t1`, which
    /// reported "No Delta table found". Null = derive from the names, which is right everywhere else.</param>
    internal IArrowArrayStream ScanCore(string schemaName, string tableName, string? specJson,
                                        IArrowArrayStream? filterValues, string? resolvedPath = null)
    {
        var opener = Opener();
        var path = resolvedPath ?? TablePath(schemaName, tableName);
        // Push the FILTER into engineered-wood file/row-group skipping (superset-safe; DuckDB re-applies).
        // Projection is left to DuckDB above the scan (the full schema is returned, mapped by name) — same as
        // the global fabricator_delta_scan; column-pruning into parquet would need a projected-schema stream.
        var spec = ScanSpec.Parse(specJson);
        _log.LogDebug("delta scan {Schema}.{Table}: mode={Mode} native_filter={NF} spec={Spec}",
            schemaName, tableName, _pushdownMode, spec?.NativeFilter ?? "<none>",
            spec is null ? "<null>" : (spec.Columns is null ? "no-cols" : $"cols={spec.Columns.Count}"));
        var filterVals = ReadFilterValues(filterValues);
        // THE BIND-TIME SCHEMA PROBE reads no rows, so it must not pay for any: it describes the table and
        // returns an EMPTY stream. `PopulateReturnSchema` calls get_schema and releases without ever pulling
        // a batch, so the body below is never enumerated.
        //
        // ⚠ MEASURED on a Fabric lakehouse table at v1850 (89 active files, 1851 commits, 18 checkpoints at
        // interval 100): the probe cost 85 s of a 291 s `SELECT three columns … LIMIT 1` that reads its row
        // in 2 — 47 s LISTING every active file and 38 s BUILDING a `read_parquet` over all 24 columns, for
        // a stream nobody reads. The schema open it KEEPS (26 s here) is not waste: it is the pin seed.
        //
        // ⚠ IT STILL SEEDS THE SNAPSHOT PIN, and that is load-bearing rather than leftover. The probe runs in
        // the statement's own transaction, so whichever open happens first decides the version; if the probe
        // described the table at latest and seeded nothing, a concurrent ALTER landing between bind and
        // execute would give the plan one schema and the scan another — the shape arrow_ingest reads past the
        // end of. Seeding here keeps schema and rows on ONE version exactly as before (the real scan then
        // consults the pin instead of opening at latest), which is the invariant
        // `verify_delta_autocommit_pin` exists to hold and the reason fabricator_table_entry.cpp routes this
        // through the scan at all.
        // ⚠ `spec.SchemaOnly` ONLY — deliberately NOT `spec is null`, although the pin/read-set block below
        // treats a null spec as a probe too. Those are different claims: skipping the read set is harmless
        // for a caller that turns out to want rows, whereas returning an EMPTY stream to one would silently
        // lose them. The host's probe always says `{"schema_only":true}` (fabricator_table_entry.cpp), so
        // nothing is given up by refusing to infer.
        if (spec?.SchemaOnly == true)
        {
            return SchemaProbe(opener, path, spec);
        }
        if (_pushdownMode == PushdownMode.None && spec is not null)
        {
            // Pure fallback: consume no filters at all — DuckDB applies everything above the scan.
            spec.Filter = null;
            spec.NativeFilter = null;
        }
        EngineeredWood.Expressions.Predicate? filter = spec?.Filter is { } node
            ? new DeltaFilterBuilder(filterVals).Build(node)
            : null;

        // READ-SET recording (explicit transactions; Spark ConflictChecker parity): the pushed predicate —
        // a superset of the rows this scan consumes (unpushed residue filters ABOVE the scan, so the files
        // it can touch are exactly those the pushed part matches) — or whole-table when nothing pushed.
        // Feeds the logical rebase's concurrentAppend/concurrentDeleteRead checks at COMMIT. Explicit AT
        // scans read committed history, not the transaction's snapshot — excluded. Under SERIALIZABLE the
        // first read also pins the transaction's base version (the rebase walks pin+1..latest; without a
        // pin an append-only transaction's reads would have no base to check against).
        // ⚠ THE BIND-TIME SCHEMA PROBE IS ALREADY GONE by the time we get here (it returned above) — it asks
        // what the columns are, it does not read rows, and recording it would both pollute the read set and
        // (via PinVersion below) cost an extra `_delta_log` open through ResolveVersionAsOf.
        //
        // It used to be identified IMPLICITLY as `spec == null`, on the reasoning that "every real scan
        // carries a spec with at least its projected columns". That was fragile in both directions and it
        // BROKE the moment the host had anything else to say about a probe: giving the probe a spec of its
        // own (`schema_only`) made it look like a data read here, and `verify_delta_autocommit_pin` caught
        // it as the retired as-of resolver reappearing. The test is now EXPLICIT — a probe says so — and a
        // null spec still counts as one for callers that send none.
        long scanTxn = AmbientTransaction.Current;
        if (spec is not null && scanTxn != 0 && spec.At is null && IsExplicitTxn(scanTxn))
        {
            var scanTxnObj = _txns.GetOrCreate(scanTxn);
            var readPending = scanTxnObj.GetOrCreate(path);
            if (filter is null)
            {
                readPending.ReadWholeTable = true;
            }
            else
            {
                readPending.ReadPredicates.Add(filter);
            }
            // SNAPSHOT ISOLATION for reads (default): the transaction's FIRST scan captures one UTC
            // instant (DeltaTransaction.InstantFor) and each table resolves it to a version on first touch —
            // every scan in the transaction then reads that consistent cut (the codec branch below routes
            // through the AT-version streams; the native path already did). Also the rebase base for the
            // COMMIT conflict check. Since hoist slice 5 a table created in
            // this transaction is on storage like any other, so there is no create case to exclude.
            readPending.PinVersion(
                inst => DeltaReader.ResolveVersionAsOf(opener, path, inst, _log), System.DateTime.UtcNow);
        }

        // Opt-in native read (native_read true): DuckDB's own read_parquet decodes the files. A per-file loop
        // pushes projection + the static filter + Delta-log FILE pruning, excludes each file's deletion vector,
        // and computes the transient _metadata.row_id — so plain SELECT, DELETE/UPDATE (rowid) and time travel
        // ALL run natively (no fallback). Snapshot pinning gives a consistent cut across a multi-table query.
        // See DeltaNativeReader + docs/multifile-delta.md §"Concrete plan".
        if (_nativeRead)
        {
            return ScanNative(opener, path, spec, filterVals);
        }

        // ---- engineered-wood C# reader (default: native_read off) ----
        // Time travel: `FROM t AT (VERSION => n)` / `AT (TIMESTAMP => ts)` — a read-only snapshot, so it uses
        // the plain stream (no rowid) and advertises the schema AS OF that version (which can differ from the
        // latest, e.g. before an ADD COLUMN). Delta supports BOTH version and timestamp (unlike the SQL provider,
        // which only does timestamp via FOR SYSTEM_TIME AS OF).
        if (spec?.At is { } at)
        {
            var atSchema = DeltaReader.GetSchemaAt(opener, path, at.Unit, at.Value, ReadBound(path));
            var (atProjCols, atProjected) = ProjectFor(atSchema, spec);
            // DuckDB may still request the virtual rowid for a time-travel scan (its count(*)-via-rowid
            // optimization). Produce it (version-aware transient rowid) so the stream matches what DuckDB asked
            // for; otherwise the rowid (BIGINT) it expects collides with the first user column (the
            // "BIGINT referenced INTEGER" internal error). No DML against a past snapshot, so it's read-only.
            bool wantRowIdAt = spec.Columns is { } atCols && atCols.Contains(RowIdColumn);
            if (wantRowIdAt)
            {
                var atSchemaWithRowId = new Schema(
                    new List<Field>(atProjected.FieldsList)
                    {
                        new Field(RowIdColumn, Int64Type.Default, nullable: false),
                    }, atProjected.Metadata);
                return new AsyncEnumerableArrowStream(atSchemaWithRowId,
                    DeltaReader.StreamWithRowIdsAt(opener, path, atProjCols, filter, at.Unit, at.Value, default));
            }
            // Explicit AT = committed history: buffered (uncommitted) appends are deliberately excluded.
            return new AsyncEnumerableArrowStream(atProjected,
                DeltaReader.StreamAt(opener, path, atProjCols, filter, at.Unit, at.Value, default));
        }

        // Read-your-writes: overlay this transaction's buffered changes onto the scan.
        var pendingScan = TryTxn(AmbientTransaction.Current)?.Get(path);
        if (pendingScan is { Files.Count: > 0 })
        {
            // native_write catalog read mid-transaction: the buffered appends are STREAMED FILES (not
            // batches), invisible to the codec reader (they're not in the _delta_log yet) — route the scan
            // through the native per-file reader, which overlays them uniformly (host_query is available on
            // a native_write catalog by construction; after COMMIT scans return to the codec path).
            return ScanNative(opener, path, spec, filterVals);
        }
        // SNAPSHOT ISOLATION (default): inside an explicit transaction, plain codec reads run AT the
        // transaction's pinned version — the instant captured at the transaction's FIRST scan, resolved to
        // a version per table (the bound-table pins; recorded above, but also consulted directly since a
        // read-only buffer entry is invisible through Get()). A concurrent writer's commits are therefore
        // NOT visible mid-transaction; autocommit statements keep reading latest (a single codec statement
        // is one snapshot anyway). The buffer pin (DML/ALTER) has priority — same source, same value.
        long? pinnedRead = pendingScan?.PinnedVersion;
        if (pinnedRead is null && scanTxn != 0)
        {
            // Deliberately NOT gated on IsExplicit: this only READS an existing pin, and in AUTOCOMMIT the
            // pin is now seeded by the first codec scan's own schema open (ScanCodec) — so a SECOND reference
            // to the same table in ONE statement (self-join, t UNION ALL t, a correlated re-scan,
            // INSERT INTO t … FROM t JOIN t) reads the version the first one read instead of opening at
            // latest independently and possibly straddling a concurrent commit. Reading the pin BEFORE the
            // schema fetch matters: it makes the schema and the data come from the same version, which
            // seeding alone would not guarantee if a concurrent ALTER landed in between.
            pinnedRead = TryTxn(scanTxn)?.Peek(path)?.PinnedVersion;
        }
        string? pinnedReadValue = pinnedRead?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ScanCodec(opener, path, spec, filter, pendingScan, pinnedReadValue);
    }

    // The codec-path VIRTUAL-TABLE read: the pinned base stream overlaid with this transaction's
    // buffered changes — pending DELETEs excluded (the base is forced onto the rowid stream so
    // positions can be matched), a pending ALTER's schema advertised (projection translated to the
    // committed names, batches reconciled), pending in-memory batches concatenated. One composition
    // serves plain reads, rowid (DML-plan) reads, and buffered-DML read-your-writes; no-pending scans
    // pass straight through it (every overlay step is conditional).
    //
    // Deliberately NOT an engineered-wood synthetic Snapshot (the "pinned ⊕ pending actions" form):
    // EW's OrderedActiveFiles path-sorts the WHOLE active set, so uuid-named pending files would
    // interleave into the committed ordinal range and break the transient-rowid contract that scans,
    // position parking, the flush's DV resolution and the same-txn-DML routing all share (committed
    // ordinals < 0x700000, pending files at 0x780000+idx). The overlay composition IS the virtual
    // table, with the ordinal spaces kept disjoint by construction.
    private IArrowArrayStream ScanCodec(nint opener, string path, ScanSpec? spec,
                                        EngineeredWood.Expressions.Predicate? filter,
                                        DeltaTableBinding? pending, string? pinnedReadValue)
    {
        // Buffered DML forces the rowid stream: positions decode against the PINNED version's ordinals
        // (BufferDeleteRows guarantees PinnedVersion is set whenever DeletedByOrdinal is non-empty).
        bool hasDeletes = pending is { DeletedByOrdinal.Count: > 0 };
        // Pending buffered ALTER: advertise the PENDING schema. The engineered-wood read below knows only
        // the COMMITTED columns, so pending-only names are stripped from its projection and each batch is
        // RECONCILED to the advertised shape afterwards (added columns backfilled as typed NULLs).
        Schema userSchema;
        if (pending?.PendingArrowSchema is { } pendingSchema)
        {
            userSchema = pendingSchema;
        }
        else if (pinnedReadValue is null)
        {
            // ZERO-IO SNAPSHOT PIN. This open reads the latest version anyway, so recording which version it
            // saw costs nothing and every LATER reference to this table in the same statement/transaction then
            // reads AT it (ScanTable consults the pin before calling us). Without it each reference opened at
            // latest independently, so two references in ONE autocommit statement could straddle a concurrent
            // commit — the codec path never pinned in autocommit because the pin was written inside the
            // explicit-only read-set block (see docs + CLAUDE.md). Seeding from THIS open rather than from
            // ResolveVersionAsOf is what keeps it free; that helper would open the log again.
            // The explicit-transaction pin is instant-resolved (so a multi-table query gets ONE cut) and is
            // already set by the time we are called — PinVersion's GetOrAdd therefore never overwrites it,
            // and a concurrent seeder wins the race harmlessly (we then read at ITS version).
            userSchema = DeltaReader.GetSchemaAndVersion(opener, path, out long latest, ReadBound(path));
            long pinTxn = AmbientTransaction.Current;
            if (pinTxn != 0)
            {
                pinnedReadValue = _txns.GetOrCreate(pinTxn).GetOrCreate(path)
                    .PinVersion(_ => latest, System.DateTime.UtcNow)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                // Logged because this branch runs at most ONCE per (txn, table) — ScanTable consults the pin
                // before calling us — so the line count IS the sharing assertion: one line however many times
                // the statement references the table (verify_delta_autocommit_pin).
                _log.LogDebug("delta codec pin {Path} -> v{Version}", path, pinnedReadValue);
            }
        }
        else
        {
            userSchema = DeltaReader.GetSchemaAt(opener, path, "version", pinnedReadValue, ReadBound(path));
        }
        var (projCols, projected) = ProjectFor(userSchema, spec);
        bool reconcile = pending?.PendingMetadata is not null;
        var renameRev = reconcile ? CommittedToPending(pending!) : null;
        var ewProjCols = reconcile
            ? TranslateProjectionToCommitted(projCols, opener, path, pinnedReadValue, pending!)
            : projCols;
        // When the scan requests the virtual rowid (UPDATE/DELETE plans), advertise it in the schema;
        // DuckDB maps the requested output by name. Pending deletes need the rowid internally even when
        // the scan didn't ask (dropped again after the exclusion).
        bool wantRowId = spec?.Columns is { } cols && cols.Contains(RowIdColumn);
        bool needRowId = wantRowId || hasDeletes;
        var outSchema = wantRowId ? SchemaWithRowId(projected) : projected;
        // the scan opens from the snapshot this catalog stored (one listing, not a full log open)
        var startFrom = SnapshotCacheEnabled ? StoredSnapshot(path) : null;
        // OneLake data files read through onelake:// (AdlsGen2TableFileSystem): their sizes from the log let the
        // host open them without a properties request and without cache validation (a Delta data file is
        // immutable), as the native reader does (DeltaNativeReader seeds the same table).
        if (startFrom is not null && AdlsGen2TableFileSystem.HostDataReads)
        {
            var readable = DeltaReader.ToReadableRoot(path);
            if (readable.StartsWith("onelake://", StringComparison.Ordinal))
            {
                foreach (var add in startFrom.ActiveFiles.Values)
                {
                    if (add.Size > 0)
                    {
                        OneLakeForwardFs.SeedKnownSize(readable + "/" + EngineeredWood.DeltaLake.DeltaPath.Decode(add.Path)
                                                           .Replace('\\', '/').TrimStart('/'), add.Size);
                    }
                }
            }
        }
        System.Collections.Generic.IAsyncEnumerable<RecordBatch> stream;
        // a hash join's runtime filters, asked inside the read (lookup nodes; reconcile = a pending ALTER renames
        // columns, so the masks are left out there and the host's re-apply does the work)
        var masks = reconcile ? null : DeltaJoinFilter.Masks(spec?.Filter, opener);
        if (needRowId)
        {
            stream = pinnedReadValue is null
                ? DeltaReader.StreamWithRowIds(opener, path, ewProjCols, filter, default, masks, startFrom)
                : DeltaReader.StreamWithRowIdsAt(opener, path, ewProjCols, filter, "version", pinnedReadValue, default,
                                                 masks, startFrom);
            if (hasDeletes)
            {
                stream = DeltaTxnBuffer.ExcludeDeleted(
                    stream, pending!.DeletedByOrdinal, dropRowId: !wantRowId, TransientRowAddress.PositionBits);
            }
        }
        else
        {
            stream = pinnedReadValue is null
                ? DeltaReader.Stream(opener, path, ewProjCols, filter, default, masks, startFrom)
                : DeltaReader.StreamAt(opener, path, ewProjCols, filter, "version", pinnedReadValue, default, masks, startFrom);
        }
        if (masks is not null)
        {
            stream = DeltaJoinFilter.CountReturned(stream, path);
        }
        if (reconcile)
        {
            stream = ReconcileToSchema(stream, outSchema, renameRev);
        }
        if (pending is { Batches.Count: > 0 })
        {
            stream = DeltaTxnBuffer.Concat(stream,
                DeltaTxnBuffer.ProjectPending(pending, outSchema, RowIdColumn, PendingRowIdOrdinal));
        }
        return new AsyncEnumerableArrowStream(outSchema, stream);
    }

    // The projected schema with the trailing virtual _metadata.row_id column appended.
    private static Schema SchemaWithRowId(Schema projected) =>
        new Schema(new List<Field>(projected.FieldsList)
        {
            new Field(RowIdColumn, Int64Type.Default, nullable: false),
        }, projected.Metadata);

    // Translate a pending-ALTER projection to the COMMITTED names the data is stored under (renamed
    // columns), dropping pending-only columns (added — nothing to read; the reconcile backfills NULLs).
    private IReadOnlyList<string>? TranslateProjectionToCommitted(
        IReadOnlyList<string>? projCols, nint opener, string path, string? pinnedReadValue,
        DeltaTableBinding pending)
    {
        if (projCols is null)
        {
            return null;
        }
        var committed = pinnedReadValue is null
            ? DeltaReader.GetSchema(opener, path, ReadBound(path))
            : DeltaReader.GetSchemaAt(opener, path, "version", pinnedReadValue, ReadBound(path));
        var keep = new List<string>();
        foreach (var pc in projCols)
        {
            var src = pending.RenameMap.TryGetValue(pc, out var orig) ? orig : pc;
            foreach (var fl in committed.FieldsList)
            {
                if (string.Equals(fl.Name, src, System.StringComparison.OrdinalIgnoreCase))
                {
                    keep.Add(src);
                    break;
                }
            }
        }
        return keep.Count > 0 ? keep : null;
    }

    // A table created in THIS transaction exists only in the buffer (no _delta_log) — serve the scan
    // from the pending batches plus any eagerly-STREAMED pending files (slice B: a native_write CTAS's
    // data is already on storage, read back via the host's read_parquet and renamed physical->logical
    // through the pre-assigned mapping schema). Synthetic rowids for the count(*)/DML-plan paths; DML
    // against pending rows is rejected with its own clear error.
    private bool TableExists(string path)
    {
        try
        {
            DeltaReader.GetTxnDmlProfile(Opener(), path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // The synthetic rowid ordinal for buffered (uncommitted) rows — far above any real file ordinal, and
    // DML against buffered rows is rejected, so the ids only need scan-local uniqueness.
    private const long PendingRowIdOrdinal = 0x700000;

    /// <summary>
    /// PROJECTION into the engineered-wood decode: maps the scan's requested columns to the column list the
    /// EW reader should decode (row groups are read column-selectively) plus the matching stream schema —
    /// the TABLE-ORDER subset of the full schema (engineered-wood's BackfillMissingColumns reconciles each
    /// batch to exactly that set, so schema and batches agree; arrow_ingest maps by name). The virtual rowid
    /// is excluded here (the dedicated streams append it). Falls back to the full schema when nothing (or
    /// everything) is projected, or when the requested set resolves to no user column (a bare count(*)).
    /// </summary>
    private static (IReadOnlyList<string>? Columns, Schema Schema) ProjectFor(Schema fullSchema, ScanSpec? spec)
    {
        if (spec?.Columns is not { } requested)
        {
            return (null, fullSchema);
        }
        var set = new HashSet<string>(requested, System.StringComparer.Ordinal);
        set.Remove(RowIdColumn);
        if (set.Count == 0 || set.Count >= fullSchema.FieldsList.Count)
        {
            return (null, fullSchema);
        }
        var fields = new List<Field>(set.Count);
        var names = new List<string>(set.Count);
        foreach (var f in fullSchema.FieldsList)
        {
            if (set.Contains(f.Name))
            {
                fields.Add(f);
                names.Add(f.Name);
            }
        }
        if (fields.Count == 0 || fields.Count == fullSchema.FieldsList.Count)
        {
            return (null, fullSchema);
        }
        return (names, new Schema(fields, fullSchema.Metadata));
    }

    /// <summary>
    /// The bind-time schema probe: describe the table and produce NO rows. Resolves the snapshot by exactly
    /// the same precedence the two real read paths use — explicit AT &gt; a pending buffered ALTER's schema &gt;
    /// the transaction's pinned version &gt; latest (seeding the pin) — so the schema the plan is built against
    /// is the schema the scan will read.
    /// </summary>
    /// <remarks>
    /// ⚠ ONE resolution serves BOTH engines on purpose. <see cref="ScanNative"/> and <see cref="ScanCodec"/>
    /// derive <c>userSchema</c> from the same three sources in the same order; they diverge only in how they
    /// DECODE rows, and this reads none. Branching on <c>_nativeRead</c> here would duplicate the precedence
    /// rule in a third place for no observable difference.
    ///
    /// ⚠ The projection is handled although a probe carries none today (<c>{"schema_only":true}</c> has no
    /// column list, so <see cref="ProjectFor"/> returns the full schema and the rowid is not requested).
    /// Written generally because a probe that ever DID carry one must describe what it asked for, and a
    /// schema that silently ignores the request is the mismatch class this whole path exists to avoid.
    /// </remarks>
    private IArrowArrayStream SchemaProbe(nint opener, string path, ScanSpec? spec)
    {
        var pending = spec?.At is null ? TryTxn(AmbientTransaction.Current)?.Get(path) : null;
        Schema userSchema;
        if (spec?.At is { } at)
        {
            userSchema = DeltaReader.GetSchemaAt(opener, path, at.Unit, at.Value, ReadBound(path)); // committed history
        }
        else if (pending?.PendingArrowSchema is { } pendingArrow)
        {
            userSchema = pendingArrow; // a pending buffered ALTER wins, as it does on both read paths
        }
        else
        {
            long txn = AmbientTransaction.Current;
            long? pinned = pending?.PinnedVersion ?? TryTxn(txn)?.Peek(path)?.PinnedVersion;
            if (pinned is { } v)
            {
                userSchema = DeltaReader.GetSchemaAt(opener, path, "version",
                    v.ToString(System.Globalization.CultureInfo.InvariantCulture), ReadBound(path));
            }
            else
            {
                // ZERO-EXTRA-IO SNAPSHOT PIN, the same trick the two read paths use: this open reads latest
                // anyway, so recording the version it saw costs nothing and every later reference in the
                // statement/transaction reads AT it. PinVersion's GetOrAdd never overwrites, so a concurrent
                // seeder wins harmlessly.
                userSchema = DeltaReader.GetSchemaAndVersion(opener, path, out long latest, ReadBound(path));
                if (txn != 0)
                {
                    long seeded = _txns.GetOrCreate(txn).GetOrCreate(path)
                        .PinVersion(_ => latest, System.DateTime.UtcNow);
                    _log.LogDebug("delta probe pin {Path} -> v{Version}", path, seeded);
                }
            }
        }
        var (_, projected) = ProjectFor(userSchema, spec);
        bool wantRowId = spec?.Columns is { } cols && cols.Contains(RowIdColumn);
        var outSchema = wantRowId ? SchemaWithRowId(projected) : projected;
        _log.LogDebug("delta schema probe {Path}: {Count} columns, no rows read", path, outSchema.FieldsList.Count);
        return new AsyncEnumerableArrowStream(outSchema, NoBatches());
    }

    private static async System.Collections.Generic.IAsyncEnumerable<RecordBatch> NoBatches()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }

    /// <summary>
    /// TEMPORARY (env-gated, <c>FABRICATOR_DELTA_PROBE_CHECK=1</c>): does the schema
    /// <see cref="SchemaProbe"/> derives from the Delta schema MATCH the one the native reader advertises?
    /// </summary>
    /// <remarks>
    /// The native reader does NOT trust <c>userSchema</c> — <c>DeltaNativeReader.ProbeSchema</c> runs a
    /// <c>LIMIT 0</c> against a real data file and advertises DuckDB's own types, falling back to the
    /// userSchema-derived form only when the table has no file to probe. If those two ever disagree, the
    /// bind-time schema and the executed batches disagree, which is the read-past-the-end (SIGSEGV) class —
    /// so the short-circuit is only sound if they are the same, and that has to be MEASURED, not assumed.
    /// </remarks>
    // Read ONCE, like the Fabricator.Memory marks gate on ILogger.IsEnabled: this sits on every scan, and an
    // environment lookup per scan is exactly the cost the probe exists to avoid adding.
    private static readonly bool ProbeCheckEnabled =
        System.Environment.GetEnvironmentVariable("FABRICATOR_DELTA_PROBE_CHECK") == "1";

    private void ProbeSchemaSelfCheck(string path, Schema advertised, Schema userSchema, ScanSpec? spec)
    {
        if (!ProbeCheckEnabled)
        {
            return;
        }
        var (_, projected) = ProjectFor(userSchema, spec);
        bool wantRowId = spec?.Columns is { } cols && cols.Contains(RowIdColumn);
        var derived = wantRowId ? SchemaWithRowId(projected) : projected;
        // SORTED by name on purpose: the question is TYPE fidelity, which is what makes the short-circuit
        // sound or unsound. Column ORDER is a separate and already-settled matter — arrow_ingest maps by
        // name, and the probe's own order (no projection => userSchema order) is what defines the plan's.
        static string Render(Schema s) =>
            string.Join(",", s.FieldsList.Select(f => $"{f.Name}:{f.DataType}").OrderBy(x => x, System.StringComparer.Ordinal));
        string a = Render(advertised), d = Render(derived);
        if (!string.Equals(a, d, System.StringComparison.Ordinal))
        {
            _log.LogWarning("PROBE-CHECK MISMATCH {Path}\n  advertised={A}\n  derived   ={D}", path, a, d);
        }
        else
        {
            _log.LogInformation("PROBE-CHECK ok {Path} ({Count} cols)", path, advertised.FieldsList.Count);
        }
    }

    // Native read (native_read true): resolve the snapshot (explicit AT > per-transaction pinned version >
    // latest), then let DuckDB's read_parquet decode the files via DeltaNativeReader. Pinning gives a consistent
    // cut across a multi-table query (all implicit-AT scans in one DuckDB transaction pin to the same instant).
    /// <summary>
    /// Rows per batch the native catalog scan asks its host queries for (ABI v85 <c>batch_rows</c>): one parquet
    /// row group instead of one 2048-row DuckDB chunk. The scan's batches are morsels for DuckDB, never files,
    /// so a large one costs nothing downstream; each batch still crosses into C# and back, and that crossing is
    /// what the default size multiplied (a 6M-row lineitem scan 0.30 s -> 0.20 s, TPC-H Q21 1.0 s -> 0.7 s).
    /// ⚠ Only this READING scan: OPTIMIZE and the DML read-back write one file per batch (docs/scan-concurrency.md
    /// §3) and keep the default.
    /// </summary>
    internal const long ScanBatchRows = 122880;

    private IArrowArrayStream ScanNative(nint opener, string path, ScanSpec? spec, IReadOnlyList<object?> filterVals)
    {
        string? unit = null, value = null;
        bool seedPinFromSchemaOpen = false;
        var pendingNative = spec?.At is null ? TryTxn(AmbientTransaction.Current)?.Get(path) : null;
        if (spec?.At is { } at)
        {
            unit = at.Unit;
            value = at.Value; // explicit AT overrides the per-transaction pin
        }
        else if (pendingNative?.PinnedVersion is { } bufPin)
        {
            // Buffered DML pinned the transaction's base version — scans MUST read exactly that version so
            // rowids/ordinals stay consistent with the buffered deletion positions.
            unit = "version";
            value = bufPin.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            long txn = AmbientTransaction.Current;
            if (txn != 0)
            {
                // An EXISTING pin (a previous reference to this table in the same statement/transaction, or
                // the instant-resolved explicit-transaction pin) is consulted FIRST — reading it before the
                // schema fetch below is what makes schema and data come from ONE version, which seeding
                // alone would not guarantee if a concurrent ALTER landed in between.
                if (TryTxn(txn)?.Peek(path)?.PinnedVersion is { } already)
                {
                    unit = "version";
                    value = already.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                else
                {
                    // No pin yet: DEFER to the schema fetch, which opens the table at latest anyway and can
                    // report the version it saw. Resolving here instead (ResolveVersionAsOf) costs a WHOLE
                    // extra DeltaTable open — its own _delta_log LIST, plus a timestamp->version scan of the
                    // commit timestamps — and that redundant open was this path's measured "+1 snapshot
                    // construction per statement" versus the codec (docs/ew-master-migration.md §Appendix).
                    // The listing open below already resolves a version; this makes the pin FREE, exactly as
                    // ScanCodec's GetSchemaAndVersion seeding does.
                    seedPinFromSchemaOpen = true;
                }
            }
        }
        Schema userSchema;
        if (spec?.At is not null)
        {
            userSchema = DeltaReader.GetSchemaAt(opener, path, unit!, value!, ReadBound(path)); // committed history
        }
        else if (pendingNative?.PendingArrowSchema is { } pendingArrow)
        {
            userSchema = pendingArrow; // pending buffered ALTER wins
        }
        else if (seedPinFromSchemaOpen)
        {
            // ZERO-IO SNAPSHOT PIN (native path). Same trick, same reason as the codec path's: record the
            // version THIS open saw so every later reference in the statement/transaction reads AT it
            // instead of opening at latest independently and possibly straddling a concurrent commit.
            // PinVersion's GetOrAdd never overwrites, so a concurrent seeder wins harmlessly (we then read
            // at ITS version, which is equally consistent).
            userSchema = DeltaReader.GetSchemaAndVersion(opener, path, out long latest, ReadBound(path));
            long pinTxn = AmbientTransaction.Current;
            long pinned = _txns.GetOrCreate(pinTxn).GetOrCreate(path)
                .PinVersion(_ => latest, System.DateTime.UtcNow);
            unit = "version";
            value = pinned.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _log.LogDebug("delta native pin {Path} -> v{Version}", path, value);
        }
        else
        {
            userSchema = unit is null
                ? DeltaReader.GetSchema(opener, path, ReadBound(path))
                : DeltaReader.GetSchemaAt(opener, path, unit, value!, ReadBound(path));
        }
        // Read-your-writes: overlay this transaction's buffered appends. Streamed pending FILES join the
        // per-file loop (presence probe + WHERE apply per file); collect-path pending BATCHES concatenate
        // onto the stream (exact-mode WHERE applied per batch through a host query, HostBatchFilter). An explicit AT
        // excludes pending (committed history).
        var prepared = DeltaNativeReader.Prepare(opener, path, userSchema, spec, filterVals, unit, value,
                                                 pendingFiles: pendingNative?.Files,
                                                 pendingDeletes: pendingNative?.DeletedByOrdinal,
                                                 pendingSchema: pendingNative?.PendingDeltaSchema,
                                                 bound: ReadBound(path),
                                                 batchRows: ScanBatchRows);
        // One inner host query per scan unit (a group of files or a row-group slice), each pulled by its own scan
        // thread. Not for row ids (DML reads keep one stream), a pushed LIMIT, or a transaction's pending writes.
        if (_scanUnits && spec?.Partitions is int parts && parts > 1
            && pendingNative is null && spec.Top is null && !prepared.WantRowId
            && DeltaNativeReader.ReadUnits(prepared, parts, _scanUnitMinBytes) is { } units)
        {
            return units;
        }
        var native = DeltaNativeReader.Open(prepared, prepared.Listing);
        ProbeSchemaSelfCheck(path, native.Schema, userSchema, spec);
        if (pendingNative is not { Batches.Count: > 0 })
        {
            return native;
        }
        // The rowid, when the scan requests it, is synthesized inside ProjectPending (schema-driven).
        var overlay = DeltaTxnBuffer.ProjectPending(pendingNative, native.Schema, RowIdColumn, PendingRowIdOrdinal);
        if (_pushdownMode == PushdownMode.Exact && !string.IsNullOrWhiteSpace(spec?.NativeFilter))
        {
            overlay = HostBatchFilter.Apply(native.Schema, overlay, spec!.NativeFilter!);
        }
        return new AsyncEnumerableArrowStream(native.Schema,
            DeltaTxnBuffer.Concat(DeltaTxnBuffer.AsEnumerable(native), overlay));
    }

    private static IReadOnlyList<object?> ReadFilterValues(IArrowArrayStream? filterValues)
        => ReadFilterValuesAsync(filterValues).GetAwaiter().GetResult();

    private static async Task<IReadOnlyList<object?>> ReadFilterValuesAsync(IArrowArrayStream? filterValues)
    {
        if (filterValues is null)
        {
            return System.Array.Empty<object?>();
        }
        using (filterValues)
        {
            var batch = await filterValues.ReadNextRecordBatchAsync().ConfigureAwait(false);
            if (batch is null)
            {
                return System.Array.Empty<object?>();
            }
            using (batch) // ReadScalar copies each value, so the imported batch can go back to DuckDB now
            {
                var values = new object?[batch.ColumnCount];
                for (int i = 0; i < batch.ColumnCount; i++)
                {
                    try { values[i] = ArrowValueReader.ReadScalar(batch.Column(i), 0); }
                    catch (System.NotSupportedException) { values[i] = null; }
                }
                return values;
            }
        }
    }

    // ---- VARIANT gates ----
    // A VARIANT column crosses the C ABI as the ew.variant_transport LEAF-binary transport (one
    // metadata||value blob per row); EW models it canonically (arrow.parquet.variant) and converts at its
    // host boundary (VariantTransport, selected by DeltaTableOptions.VariantTransportBlob). Both byte
    // paths work — the native seams AND the EW codec, incl. codec rewrites. Only the placement/CDF
    // gates below remain.

    private static bool SchemaHasVariant(Schema schema)
    {
        foreach (var f in schema.FieldsList)
        {
            if (FieldHasVariant(f))
            {
                return true;
            }
        }
        return false;
    }

    private static bool FieldHasVariant(Field field)
    {
        if (VariantMarker.IsVariantArrowField(field))
        {
            return true;
        }
        if (field.DataType is StructType st)
        {
            foreach (var child in st.Fields)
            {
                if (FieldHasVariant(child))
                {
                    return true;
                }
            }
        }
        return false;
    }

    // True when a variant marker sits BELOW the top level (struct/list/map, any depth).
    private static bool HasNestedVariant(Schema schema)
    {
        foreach (var f in schema.FieldsList)
        {
            if (TypeHasVariant(f.DataType))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TypeHasVariant(Apache.Arrow.Types.IArrowType type) => type switch
    {
        StructType st => st.Fields.Any(FieldHasVariant),
        ListType lt => VariantMarker.IsVariantArrowField(lt.ValueField)
                       || TypeHasVariant(lt.ValueDataType),
        MapType mt => VariantMarker.IsVariantArrowField(mt.KeyField)
                      || VariantMarker.IsVariantArrowField(mt.ValueField)
                      || TypeHasVariant(mt.KeyField.DataType) || TypeHasVariant(mt.ValueField.DataType),
        _ => false,
    };

    private void EnsureVariantWritable(Schema schema)
    {
        // Nested variant (struct/list/map, any depth) cannot be WRITTEN: DuckDB's parquet writer rejects a
        // non-root VARIANT ("requires a transform, but is not a root column"), so the table would be
        // unusable — fail the CREATE/INSERT with the reason instead.
        if (HasNestedVariant(schema))
        {
            throw new System.NotSupportedException(
                "VARIANT is only supported as a TOP-LEVEL column (DuckDB's parquet writer cannot write a "
                + "VARIANT nested inside a struct/list/map).");
        }
        if (!SchemaHasVariant(schema))
        {
            return;
        }
        // The codec paths handle variant fully (EW's VariantTransport converts the transport blob at its
        // write sites and read pipeline) — CREATE/INSERT/SELECT AND rewrites (UPDATE/OPTIMIZE) work with
        // no native-path requirement. Only the CDF combination remains gated.
        if (_changeDataFeedOnCreate)
        {
            throw new System.NotSupportedException(
                "VARIANT columns cannot be combined with change_data_feed true (the CDC change files are "
                + "written by the built-in codec, which does not emit the variant layout there).");
        }
    }

    // ---- write surface (INSERT / CTAS / COPY via the streaming bulk path) ----

    /// <summary>Streaming bulk write (INSERT / CTAS / COPY). Runs on the bulk consumer thread; the host-FS
    /// opener was re-established on it by BulkSession. createTable/replace => Overwrite (CTAS/REPLACE: the table
    /// becomes exactly these rows); otherwise Append (INSERT). One Delta commit. Returns rows written.</summary>
    public long BulkInsert(IReadOnlyList<string> schemaPath, string tableName, IArrowArrayStream data, bool createTable,
                           bool replace, bool checkConstraints, long txnId, IReadOnlyList<string>? partitionColumns,
                           IReadOnlyList<string>? sortColumns, string? schemaMode, bool partitionOverwrite,
                           string? optionsJson)
    {
        // The LEAF of the path, for the log lines and the messages below — the DIRECTORY is resolved
        // from the whole path by TablePath, which is the only place the difference matters.
        var schemaName = SchemaLeaf(schemaPath);
        InvalidateReadCache();
        var opener = Opener();
        _log.LogInformation("delta bulk {Schema}.{Table}: create={Create} replace={Replace} native_write={Native} partition_overwrite={PartOw}",
            schemaName, tableName, createTable, replace, _nativeWrite, partitionOverwrite);
        EnsureVariantWritable(data.Schema);
        // Nanosecond / second Arrow timestamps have no faithful Delta encoding. EW rejects them at its own
        // write sites, but the native_write path hands DuckDB the bytes and EW never sees the batches — so
        // check here too, where EVERY write (INSERT / CTAS / COPY, codec or native) passes exactly once.
        DeltaWriter.EnsureTimestampUnitsWritable(data.Schema);
        // CREATE TABLE AS ... WITH (key='value', ...): per-statement write tuning + per-table create-flag
        // overrides + delta.*/fabricator.* properties (Parse rejects unknown/guarded keys). Only a
        // create-shaped bulk carries options (the host passes them from the CTAS operator only).
        var withOpts = DeltaWithOptions.Parse(optionsJson);
        if (withOpts is not null && !createTable && !replace)
        {
            throw new System.ArgumentException(
                "WITH options apply to CREATE TABLE [AS] — a plain append carries none.");
        }
        var tablePath = TablePath(schemaPath, tableName);
        // SORTED BY -> an ORDERED (clustered) write: an explicit CREATE/CTAS clause orders THIS write and
        // is persisted (fabricator.sortedBy) at create; an append with no clause re-applies the persisted
        // spec. The ORDER BY runs on the HOST engine (DuckDB's EXTERNAL, disk-spilling sort) over the live
        // input stream — the bridge pipeline stays streaming, and EVERY downstream path (native COPY,
        // codec collect, buffered CTAS, eager writes) consumes the already-SORTED stream from this one
        // interception point. Ordered files carry tight min/max on the sort keys -> stats file skipping
        // (pair with hilbert_index for multi-key clustering; see docs/global-functions.md).
        var effectiveSort = sortColumns is { Count: > 0 }
            ? sortColumns
            : !createTable && !replace ? SortedByFromConfig(opener, tablePath, data.Schema) : null;
        if (effectiveSort is { Count: > 0 } && HostFs.CanQuery)
        {
            _log.LogInformation("delta bulk {Schema}.{Table}: ordered write — ORDER BY [{Cols}] (host spillable sort)",
                schemaName, tableName, string.Join(",", effectiveSort));
            data = SortStream(data, effectiveSort);
        }
        // Partition columns are ALWAYS forwarded but take effect only when the write actually CREATES the
        // table (explicit CREATE/REPLACE, or the append shape's implicit create-if-missing) — engineered-wood's
        // OpenOrCreateAsync applies them at creation and an existing table keeps its metadata partitioning.
        // WITH keys overlay the resolved spec LAST (precedence: WITH > delta_write_options > ATTACH defaults),
        // and the create-flag overrides resolve against the catalog defaults.
        // ⚠ THE PERSISTED DECLARATION IS READ ON EVERY WRITE, INCLUDING A CREATE OR REPLACE — measured, and
        // the opposite (treat a replace as "redefines the table, inherit nothing") is WORSE in exactly the way
        // this feature exists to fix. A `CREATE OR REPLACE` does NOT re-create the Delta table: the log
        // continues and the metaData commit copies the configuration forward, so the table still DECLARES its
        // tuning afterwards. Inheriting nothing would therefore write the replace's files at the engine default
        // INTO a table declared zstd, and the next plain INSERT — which does read the declaration — would flip
        // back: mixed compression produced by one statement.
        //
        // ⚠ The corollary is a real limitation, pinned in verify_with_options and documented in the README: a
        // REPLACE cannot CHANGE the declaration (its WITH applies to that statement's write only), because
        // create-time configuration is applied at v0 and engineered-wood's OpenOrCreateAsync returns early for
        // an existing table. That is not specific to the parquet keys — it is equally true of every create flag
        // (deletion_vectors / column_mapping / row_tracking / change_data_feed) and of the `delta.*` WITH
        // properties beside them. `delta.set_tblproperties` is what changes a declaration.
        //
        // A brand-new table needs no special case: it does not exist, so the read finds nothing — and a MISS IS
        // NOT CACHED (see TableConfig), which is what makes the CREATE's own declaration visible to the very
        // next statement.
        var spec = ApplyWithOptions(ResolveWriteSpec(partitionColumns, schemaMode, tablePath), withOpts);
        var flags = EffectiveCreateFlags(withOpts);
        // A write that sets the table's schema (CTAS, CREATE OR REPLACE in both forms, schema_mode 'overwrite')
        // must not put a VARIANT column into a table with IcebergCompatV2 or UniForm for Iceberg below V3: checked
        // against the statement's WITH properties AND the existing table's (a replace keeps its declaration),
        // before the CTAS create below and before any commit. merge_schema is checked where it adds the column
        // (DeltaGlobalTableFunction.MergeSchemaAsync); a plain append adds none.
        if ((createTable || replace || spec?.SchemaMode == DeltaSchemaMode.Overwrite)
            && DeltaUniForm.FirstVariantColumn(data.Schema) is { } variantColumn)
        {
            // COPY ... (SCHEMA_MODE 'overwrite') arrives with createTable set too, so the mode is named first.
            string statement = spec?.SchemaMode == DeltaSchemaMode.Overwrite ? "a write with schema_mode 'overwrite'"
                : replace ? "CREATE OR REPLACE TABLE" : "CREATE TABLE AS";
            DeltaUniForm.RefuseVariantColumn(variantColumn, withOpts?.Properties, statement);
            DeltaUniForm.RefuseVariantColumn(variantColumn, DeltaReader.GetTableConfigAll(opener, tablePath),
                                             statement);
        }
        // Data mode: schema_mode=overwrite forces a full replace (adopt the source schema); CREATE/CTAS/REPLACE
        // also overwrite; otherwise it's an append (INSERT / COPY create_table=false / schema_mode=merge).
        //
        // ⚠ HOIST SLICE 5 — THE ONE PLACE THIS CHANGE COULD HAVE CORRUPTED SILENTLY, and the place a WRONG
        // ASSUMPTION was caught. A CTAS arrives here with createTable=true, which used to mean "the table is
        // not there yet". Since the create is now IMMEDIATE the table IS there (empty, at v0), and an
        // Overwrite mode would make the write NON-BUFFERABLE below (`bufferable` requires Append) — so
        // `BEGIN; CREATE TABLE t AS SELECT …; …; ROLLBACK` would COMMIT its data immediately, breaking the
        // transaction's atomicity while every existing suite still passed (they assert the ROWS, and the rows
        // are right). A table this transaction just created is empty, so there is nothing for an overwrite to
        // replace: it is the append it actually is.
        //
        // ⚠ AND THE CREATE FOR A **CTAS** HAPPENS HERE, NOT IN CreateTable — measured, after assuming
        // otherwise. A bare `CREATE TABLE t (cols)` goes through DeltaCatalog.CreateTable; a CTAS reaches this
        // method with create=true and lets `OpenOrCreateAsync` do the creating, so CreateTable's ownership
        // mark never fires for it. The symptom was three versions instead of two
        // (verify_delta_catalog_transactions:1687): create + an IMMEDIATE overwrite commit + the later
        // INSERT's flush. So the immediate create is performed here too — schema only — and the data then
        // buffers like any append.
        bool createdHere = TryTxn(txnId)?.Get(tablePath) is { CreatedInTxn: true };
        if (!createdHere && createTable && !replace && !partitionOverwrite
            && IsExplicitTxn(txnId) && !TableExists(tablePath))
        {
            DeltaWriter.Create(opener, tablePath, data.Schema, default,
                               deletionVectors: flags.DeletionVectors,
                               inCommitTimestamps: flags.InCommitTimestamps,
                               changeDataFeed: flags.ChangeDataFeed,
                               rowTracking: flags.RowTracking,
                               spec: spec, columnMapping: flags.ColumnMapping,
                               serializable: _serializable, sortedBy: sortColumns);
            _txns.GetOrCreate(txnId).GetOrCreate(tablePath).CreatedInTxn = true;
            createdHere = true;
            _log.LogInformation(
                "delta txn {Txn} created {Schema}.{Table} for CTAS (rollback will drop it)",
                txnId, schemaName, tableName);
        }
        bool overwrite = (createTable && !createdHere) || replace
                         || spec?.SchemaMode == DeltaSchemaMode.Overwrite;
        var mode = overwrite ? DeltaWriteMode.Overwrite : DeltaWriteMode.Append;
        // replace_where (atomic partition-overwrite) is an APPEND-time concept — for a full (re)write, drop it.
        if (overwrite && spec?.ReplaceWhere is not null)
        {
            spec = spec with { ReplaceWhere = null };
        }
        // PARTITION_OVERWRITE (dynamic partition overwrite): append-shaped only (the C++ COPY already rejects
        // CREATE_TABLE/REPLACE; SCHEMA_MODE 'overwrite' can still force a full replace → reject the combo), and
        // mutually exclusive with the STATIC replace_where filter (one target-set source, not two).
        if (partitionOverwrite)
        {
            if (overwrite)
            {
                throw new System.ArgumentException(
                    "PARTITION_OVERWRITE cannot be combined with a full replace (CREATE_TABLE/REPLACE/"
                    + "SCHEMA_MODE 'overwrite') — it appends into an existing partitioned table, atomically "
                    + "replacing only the partitions present in the input.");
            }
            if (spec?.ReplaceWhere is { Count: > 0 })
            {
                throw new System.ArgumentException(
                    "PARTITION_OVERWRITE (dynamic — target partitions derived from the input) cannot be combined "
                    + "with replace_where (static — an explicit partition filter); use one or the other.");
            }
            spec = (spec ?? new DeltaWriteSpec(null, null, null, null)) with { DynamicPartitionOverwrite = true };
        }

        // Dynamic partition overwrite is append-SHAPED, so a missing target is implicitly created. With
        // PARTITION_COLUMNS supplied it is created PARTITIONED and the first write is a plain append
        // (dynamic overwrite matches no pre-existing files) — the idempotent first-run shape. WITHOUT them
        // the implicit create would be unpartitioned and only THEN fail the partitioned-target guard,
        // leaving an empty commit-0 behind — reject that up front, before anything touches storage.
        if (partitionOverwrite && !TableExists(tablePath) && partitionColumns is not { Count: > 0 })
        {
            throw new System.InvalidOperationException(
                $"PARTITION_OVERWRITE: target table '{schemaName}.{tableName}' does not exist — supply "
                + "PARTITION_COLUMNS to create it partitioned, or create it first.");
        }

        // COPY (FORMAT delta) MODE dispositions (transient-catalog-only option; the transient catalog serves
        // exactly one statement). 'error'/'ignore' are create-shaped: an EXISTING target fails / silently
        // no-ops (Spark save-mode semantics; a missing target is created by either). 'error_if_not_exists'
        // is append-shaped: a MISSING target fails instead of being implicitly provisioned (strict append —
        // the inverse of 'error'; no Spark equivalent). Returning without consuming `data` is safe —
        // BulkSession's finally drains.
        if (_copyDisposition is not null)
        {
            if (createTable && TableExists(tablePath))
            {
                if (_copyDisposition == "error")
                {
                    throw new System.InvalidOperationException(
                        $"delta COPY MODE 'error': target table '{schemaName}.{tableName}' already exists "
                        + "(use MODE 'overwrite', 'append' or 'ignore').");
                }
                if (_copyDisposition == "ignore")
                {
                    _log.LogInformation("delta bulk {Schema}.{Table}: MODE 'ignore' — target exists, no-op",
                        schemaName, tableName);
                    return 0;
                }
            }
            if (_copyDisposition == "error_if_not_exists" && !TableExists(tablePath))
            {
                throw new System.InvalidOperationException(
                    $"delta COPY MODE 'error_if_not_exists': target table '{schemaName}.{tableName}' does "
                    + "not exist (use MODE 'append' to create it implicitly).");
            }
        }

        // SORTED_COLUMNS declarative convergence (the COPY surface): when the target EXISTS and its
        // persisted fabricator.sortedBy differs from the declared columns, RE-KEY first — one metadata
        // commit updating the property AND (unpartitioned) the delta.clustering domain, the SetSortedBy
        // machinery — so repeated runs converge the table to the declared spec (dbt-style; old ZCubes go
        // stale and the next OPTIMIZE reclusters incrementally). An ABSENT option keeps the persisted
        // spec (the PARTITION_COLUMNS precedent); removal is DDL (ALTER TABLE … RESET SORTED BY). Runs
        // AFTER the dispositions so MODE 'error'/'ignore' never take metadata side effects.
        if (sortColumns is { Count: > 0 } && TableExists(tablePath))
        {
            var persisted = DeltaWriter.ParseSortedBy(
                DeltaReader.GetTableConfig(opener, tablePath, DeltaWriter.SortedByKey));
            bool same = persisted is not null && persisted.Count == sortColumns.Count;
            for (int i = 0; same && i < persisted!.Count; i++)
            {
                same = string.Equals(persisted[i], sortColumns[i], System.StringComparison.OrdinalIgnoreCase);
            }
            if (!same)
            {
                if (IsExplicitTxn(txnId))
                {
                    throw new System.NotSupportedException(
                        "delta: changing SORTED_COLUMNS inside an explicit transaction is not supported "
                        + "(the re-key is an immediate metadata commit) — COMMIT first, or align the "
                        + "declared columns with the table's fabricator.sortedBy.");
                }
                _log.LogInformation(
                    "delta bulk {Schema}.{Table}: SORTED_COLUMNS changed ([{Old}] -> [{New}]) — re-keying",
                    schemaName, tableName,
                    persisted is null ? "" : string.Join(",", persisted), string.Join(",", sortColumns));
                DeltaReader.SetSortedBy(opener, tablePath, sortColumns, default);
                _tableConfigCache.TryRemove(tablePath, out _);
            }
        }

        // ⚠ HOIST SLICE 5: the buffered-CTAS branch that stood here is GONE. It parked the CREATE on
        // the buffer and had the flush create the table and write the rows at COMMIT. The create is now
        // immediate (DeltaCatalog.CreateTable), so by the time a CTAS reaches this method the table
        // already exists at v0 and its data is an ordinary buffered APPEND — handled by the block below,
        // which is why this one had nothing left to do. `createdHere` above is what keeps it an append.

        // Explicit-transaction append buffering: a PLAIN append parks its data (files on the streaming
        // path, materialized batches on the collect path) and the Delta commit happens at COMMIT — one
        // atomic commit per table for the whole transaction; ROLLBACK discards. Autocommit is unchanged
        // (the transaction commits at statement end). Non-append shapes stay immediate and are guarded
        // against mixing with pending appends.
        bool bufferable = mode == DeltaWriteMode.Append
            && !partitionOverwrite
            && spec?.ReplaceWhere is not { Count: > 0 }
            && spec?.SchemaMode != DeltaSchemaMode.Merge;
        if (!bufferable)
        {
            ThrowIfPendingAppends(tablePath, "a non-append write");
        }
        else
        {
            var pending = _txns.GetOrCreate(txnId).GetOrCreate(tablePath);
            // pending.Gate: every change to the entry below happens under it. The input stream is consumed
            // OUTSIDE it (TryWriteStreaming into a local list, Materialize before the lock), because a
            // MERGE's other action is fed by the same producer — see DeltaTableBinding.Gate.
            bool cdfAppend;
            lock (pending.Gate)
            {
                pending.HasAppend = true;
                // slice C2: on a CDF table EVERY buffered statement writes its cdc counterpart (a commit
                // carrying any cdc action is read cdc-ONLY — inference is disabled — so appends fused with
                // DML would otherwise vanish from the feed). Probed once per (txn, table); partitioned CDF
                // stays on inference (its appends commit cdc-less and its DML is rejected, so commits are
                // never mixed). Insert-cdc needs the batches in hand -> CDF appends skip the streamed path.
                if (IsExplicitTxn(txnId) && pending.CdfEnabled is null)
                {
                    var prof = DeltaReader.GetTxnDmlProfile(opener, tablePath);
                    pending.CdfEnabled = prof.CdfEnabled && prof.SupportsExternalCommit;
                    if (pending.CdfEnabled == true)
                    {
                        pending.PinnedVersion ??= prof.Version;
                    }
                }
                cdfAppend = pending.CdfEnabled == true;
            }
            bool tryStream = _nativeWrite && !cdfAppend;
            if (tryStream)
            {
                // Eager-write plan, slice A: a PENDING BUFFERED ALTER streams too — the pending schema
                // (whose added columns already carry their column-mapping ids/physical names) drives the
                // NOT NULL wrap + rename maps + FIELD_IDS inside TryWriteStreaming, and the streamed
                // files fuse with the metaData action into the one commit at COMMIT.
                var streamed = new List<EngineeredWood.DeltaLake.Table.WrittenDataFile>();
                var deferred = DeltaWriter.TryWriteStreaming(
                    opener, tablePath, data, mode,
                    deletionVectors: flags.DeletionVectors,
                    inCommitTimestamps: flags.InCommitTimestamps,
                    changeDataFeed: flags.ChangeDataFeed,
                    rowTracking: flags.RowTracking,
                    spec: spec,                    out var deferredRows,
                    columnMapping: flags.ColumnMapping,
                    pendingSchema: pending.PendingDeltaSchema,
                    deferCommitTo: streamed, serializable: _serializable, snapshots: this);
                if (deferred is not null)
                {
                    lock (pending.Gate)
                    {
                        pending.Files.AddRange(streamed);
                        pending.Rows += deferredRows;
                    }
                    MemoryProbe.Mark("delta bulk: streamed to files, actions parked", pending.Rows);
                    _log.LogInformation("delta bulk {Schema}.{Table}: buffered {Rows} row(s) for txn {Txn} (streamed files)",
                        schemaName, tableName, deferredRows, txnId);
                    return deferredRows;
                }
                // Streaming not applicable (identity/iceberg fall back to the collect writer). What the
                // fallback may do depends on the MODE, and the distinction is the one the old comment here
                // got wrong: it justified committing immediately with "append+append commute", which is an
                // argument about CONCURRENCY and says nothing about ROLLBACK.
                //   * AUTOCOMMIT — committing now is fine and is the long-validated shape: the DuckDB
                //     transaction commits at statement end regardless, so it is byte-identical.
                //   * EXPLICIT BEGIN..COMMIT — it must NOT commit. A committed append cannot be undone, so
                //     ROLLBACK would silently keep the rows. Collect under the buffer instead (below).
                //     This was unreachable until `PROVIDER 'delta'` began defaulting native_write ON: with
                //     it off, tryStream was false and every identity append already took the buffered path.
                //     Caught by verify_delta_catalog_transactions' identity section (3 log commits mid-txn
                //     where 2 are correct) and pinned there by a ROLLBACK assertion.
                // A pending ALTER also forces collection, for a different reason: the data must not commit
                // before the schema it was written against.
            }
            if (!tryStream || pending.PendingMetadata is not null || IsExplicitTxn(txnId))
            {
                var (bschema, bbatches, brows) = DeltaWriter.Materialize(data, default);
                lock (pending.Gate)
                {
                    // ⚠ HOIST SLICE 5 deleted the pending-created IDENTITY pre-generation that stood here. It
                    // generated values from the PARKED create schema and chained the marks so the flush could
                    // bake the final high-water marks into commit-0 — only possible while the create waited for
                    // the whole transaction. With an immediate create the table's own schema is authoritative and
                    // an identity table created in this transaction takes the SAME path as one that already
                    // existed: engineered-wood generates the values on the write and the flush's metaData action
                    // carries the marks (BuildIdentityMetadataAction). This is "stop special-casing", not a lost
                    // guarantee — but it IS observable: v0 of such a table no longer shows the final mark.
                    if (cdfAppend)
                    {
                        WriteCdcFiles(opener, tablePath, pending, bbatches, "insert");
                    }
                    // slice C1: in an EXPLICIT transaction the statement's batches become a data file NOW
                    // (memory caps at one statement); autocommit keeps the batch park (flushes at statement
                    // end anyway — byte-identical to per-statement commits).
                    if (IsExplicitTxn(txnId)
                        && TryEagerWriteBatches(opener, tablePath, pending, bbatches, tableName))
                    {
                        foreach (var b in bbatches)
                        {
                            b.Dispose();
                        }
                        pending.Rows += brows;
                        _log.LogInformation(
                            "delta bulk {Schema}.{Table}: buffered {Rows} row(s) for txn {Txn} (eager file)",
                            schemaName, tableName, brows, txnId);
                        return brows;
                    }
                    pending.BatchSchema ??= bschema;
                    pending.Batches.AddRange(bbatches);
                    pending.Rows += brows;
                    // The one buffered-INSERT branch that RETAINS batches until COMMIT (identity/iceberg, or a
                    // pending ALTER). Every other branch parks actions only, so this mark is where an explicit
                    // transaction's memory actually grows with rows.
                    MemoryProbe.Mark("delta bulk: batches PARKED until commit", pending.Rows);
                    _log.LogInformation("delta bulk {Schema}.{Table}: buffered {Rows} row(s) for txn {Txn} (collected batches)",
                        schemaName, tableName, brows, txnId);
                    return brows;
                }
            }
        }

        // AUTOCOMMIT CTAS ON A TABLE THAT DOES NOT EXIST: write the data files BEFORE touching the log, then
        // create + commit. A CREATE-plus-data is two versions either way — what this moves is WHERE a failure
        // lands. The ordinary path below commits v0 (an empty table) and only then runs the COPY, so a failed
        // data write leaves an empty committed table behind a statement the user saw fail; reordered, the COPY
        // precedes any log write and a failure leaves nothing discoverable — MEASURED both ways (limitation 1.5
        // in docs/known-limitations.md). It is native_write only, so the CODEC engine keeps the old ordering;
        // that is not the divergence the plan predicted, because the codec materializes the whole stream before
        // creating and so is clean on a source failure anyway. Its remaining cost (a failed COPY leaves orphan
        // parquet in a log-less folder) and the concurrent-create guard are on TryCreateFilesFirst.
        //
        // The cheap tests come FIRST so a plain INSERT — createTable=false — never pays the TableExists probe.
        // An EXPLICIT transaction is excluded because it already writes files ahead of its commit (the buffer),
        // and its CREATE is immediate by hoist slice 5, so there is nothing here to reorder.
        if (_nativeWrite && (createTable || replace) && !IsExplicitTxn(txnId) && !partitionOverwrite
            && spec?.SchemaMode != DeltaSchemaMode.Merge && spec?.ReplaceWhere is not { Count: > 0 }
            && !TableExists(tablePath))
        {
            var createdVersion = DeltaWriter.TryCreateFilesFirst(
                opener, tablePath, data, mode,
                deletionVectors: flags.DeletionVectors,
                inCommitTimestamps: flags.InCommitTimestamps,
                changeDataFeed: flags.ChangeDataFeed,
                rowTracking: flags.RowTracking,
                spec: spec, out var createdRows,
                columnMapping: flags.ColumnMapping, serializable: _serializable, sortedBy: sortColumns);
            if (createdVersion is not null)
            {
                _log.LogInformation(
                    "delta bulk {Schema}.{Table}: created from {Rows} row(s) — data files written before the log",
                    schemaName, tableName, createdRows);
                return createdRows;
            }
        }

        // native_write: STREAM straight to DuckDB's parquet writer (bounded memory — important for a Fabric
        // notebook). TryWriteStreaming returns null (WITHOUT consuming `data`) for cases the single-file streaming
        // commit can't represent (partitioned+mapping / replace_where / schema_mode=merge / mapping-replace with a
        // schema change / identity / iceberg) → fall through to the collect path with `data` intact. Column-mapping
        // tables (BOTH modes) stream: TryWriteStreaming creates the table WITH the mode, and the COPY renames the
        // columns to their PHYSICAL names + stamps FIELD_IDS (the Delta-spec file layout for both modes).
        if (_nativeWrite)
        {
            var streamedVersion = DeltaWriter.TryWriteStreaming(
                opener, tablePath, data, mode,
                deletionVectors: flags.DeletionVectors,
                inCommitTimestamps: flags.InCommitTimestamps,
                changeDataFeed: flags.ChangeDataFeed,
                rowTracking: flags.RowTracking,
                spec: spec,                out var streamedRows,
                columnMapping: flags.ColumnMapping, serializable: _serializable, sortedBy: sortColumns,
                snapshots: this);
            if (streamedVersion is not null)
            {
                RepinAfterOwnReplace(txnId, tablePath, mode, spec, streamedVersion.Value);
                return streamedRows;
            }
        }

        // Collect path: materialize the whole stream in C# (bounded by RAM), then write via engineered-wood's
        // codec OR DuckDB's per-file writer (native_write, non-streamable case: partitioned/merge/…).
        var (schema, batches, rows) = DeltaWriter.Materialize(data, default);
        long committed;
        try
        {
            committed = DeltaWriter.Write(opener, tablePath, schema, batches, mode, default,
                              deletionVectors: flags.DeletionVectors,
                              inCommitTimestamps: flags.InCommitTimestamps,
                              changeDataFeed: flags.ChangeDataFeed,
                              rowTracking: flags.RowTracking,
                              spec: spec, nativeWrite: _nativeWrite,
                              columnMapping: flags.ColumnMapping, serializable: _serializable,
                              sortedBy: sortColumns);
        }
        finally
        {
            // The collected batches are this statement's alone: written or failed, nothing reads them afterwards.
            DeltaWriter.DisposeAll(batches);
        }
        RepinAfterOwnReplace(txnId, tablePath, mode, spec, committed);
        return rows;
    }

    /// <summary>The create-time feature flags for one statement: the WITH override where given, else the
    /// catalog's ATTACH default — so a single table opts in/out (e.g. the protocol-1.0 recipe
    /// <c>WITH (deletion_vectors=false, column_mapping='none')</c>) without a dedicated ATTACH.</summary>
    private readonly record struct CreateFlags(
        bool DeletionVectors, bool InCommitTimestamps, bool ChangeDataFeed, bool RowTracking,
        EngineeredWood.DeltaLake.Schema.ColumnMappingMode ColumnMapping);

    private CreateFlags EffectiveCreateFlags(DeltaWithOptions? w) => new(
        w?.DeletionVectors ?? _deletionVectorsOnCreate,
        w?.InCommitTimestamps ?? _inCommitTimestampsOnCreate,
        w?.ChangeDataFeed ?? _changeDataFeedOnCreate,
        w?.RowTracking ?? _rowTrackingOnCreate,
        w?.ColumnMapping ?? _columnMappingMode);

    /// <summary>Overlays the WITH clause's write tuning + delta.*/fabricator.* properties onto the resolved
    /// write spec (WITH wins per key — the strongest layer above delta_write_options and the ATTACH defaults).</summary>
    private DeltaWriteSpec? ApplyWithOptions(DeltaWriteSpec? spec, DeltaWithOptions? w)
    {
        // Variant shredding is on unless opted out. The opt-out travels as an explicit "false" in the create
        // properties; CreateConfig turns an absent key into "true" for a table with a VARIANT column, and drops
        // the key for a table without one.
        bool shreddingOff = !(w?.VariantShredding ?? _variantShreddingOnCreate);
        if (w is null || (!w.HasWriteTuning && w.Properties is not { Count: > 0 }))
        {
            return shreddingOff ? WithVariantShreddingOff(spec) : spec;
        }
        spec ??= new DeltaWriteSpec(null, null, null, null);
        if (w.Compression is { } comp)
        {
            spec = spec with
            {
                Compression = ParseCompression(comp)
                    ?? throw new System.ArgumentException(
                        $"WITH parquet_compression: unknown codec '{comp}' "
                        + "(expected snappy/zstd/gzip/brotli/lz4/uncompressed)."),
            };
        }
        if (w.RowGroupSize is { } rg)
        {
            spec = spec with { RowGroupSize = rg };
        }
        if (w.BloomFilterColumns is { } bloom)
        {
            // Under column mapping too, since the 2026-10-23 engineered-wood bump (EW 65a69a6): EW translates
            // every per-column write option from LOGICAL to PHYSICAL names against the snapshot it writes with,
            // so a list naming `id` reaches the `col-<uuid>` leaf. Until then this option SILENTLY DID NOTHING on
            // the default (mapped) table shape — 0 of 10 column chunks got a filter — and was REFUSED here from
            // 2026-08-07. verify_with_options §9c measures the filter landing on a mapped table's file, through a
            // CTAS, a later INSERT (the persisted property) and an UPDATE rewrite. ⚠ Codec engine only: on the
            // native path DuckDB chooses bloom columns itself and the list is not rendered.
            spec = spec with { BloomFilterColumns = bloom };
        }
        if (w.RowGroupSizeBytes is { } rgb)
        {
            spec = spec with { RowGroupSizeBytes = rgb };
        }
        if (w.RowGroupsPerFile is { } rgpf)
        {
            spec = spec with { RowGroupsPerFile = rgpf };
        }
        if (w.DictionarySizeLimit is { } dsl)
        {
            spec = spec with { DictionarySizeLimit = dsl };
        }
        if (w.FileSizeBytes is { } fsb)
        {
            spec = spec with { FileSizeBytes = fsb };
        }
        if (w.ParquetVersion != DeltaParquetVersion.Default)
        {
            spec = spec with { ParquetVersion = w.ParquetVersion };
        }
        if (w.CompressionLevel is { } clevel)
        {
            spec = spec with { CompressionLevel = clevel };
        }
        if (w.BloomFilterFpp is { } wfpp)
        {
            spec = spec with { BloomFilterFpp = wfpp };
        }
        // ── PERSIST the statement's own parquet tuning as table properties, so a later plain INSERT, a
        // merge-on-read post-image, a copy-on-write rewrite and OPTIMIZE's compaction all keep writing the
        // format the table was created with — whichever catalog happens to run them.
        //
        // ⚠ ONLY WHAT THIS STATEMENT'S `WITH` DECLARED, never the fully-resolved spec. Persisting the resolved
        // value would turn a session `SET delta_write_options` into a permanent property of the table, which is
        // exactly what the precedence rule (property OUTRANKS setting) exists to prevent — a stray SET must not
        // silently change a table's storage format, still less durably. The WITH is the explicit, user-authored,
        // per-table layer, so it is the one that persists.
        //
        // ⚠ EVERY declared key persists, INCLUDING ones this engine cannot honour (see DeltaParquetProperties):
        // the reading engine intersects with its own capabilities. Note the keys ride `CreateProperties`, whose
        // only consumer is `CreateConfig` at creation — engineered-wood's OpenOrCreateAsync returns early on an
        // existing table and ignores the configuration entirely — so this is create-only by construction, the
        // same lifecycle as the `delta.*` properties it sits beside, and a plain INSERT cannot rewrite it.
        var tuning = new ParquetTuning(
            Compression: w.Compression,
            RowGroupSize: w.RowGroupSize,
            RowGroupSizeBytes: w.RowGroupSizeBytes,
            ParquetVersion: w.ParquetVersion switch
            {
                DeltaParquetVersion.V1 => "V1",
                DeltaParquetVersion.V2 => "V2",
                _ => null,
            },
            DictionarySizeLimit: w.DictionarySizeLimit,
            CompressionLevel: w.CompressionLevel,
            BloomFilterFpp: w.BloomFilterFpp,
            RowGroupsPerFile: w.RowGroupsPerFile,
            FileSizeBytes: w.FileSizeBytes,
            BloomFilterColumns: w.BloomFilterColumns);
        if (w.Properties is { Count: > 0 } || !tuning.IsEmpty)
        {
            var props = new Dictionary<string, string>(System.StringComparer.Ordinal);
            foreach (var kv in tuning.Render()) { props[kv.Key] = kv.Value; }
            // An explicit `WITH ("fabricator.parquet.compression"='…')` wins over the same value derived from
            // `WITH (parquet_compression='…')` — the raw property spelling is the more specific request, and
            // this way the two spellings cannot disagree about which one landed.
            if (w.Properties is { Count: > 0 } declared)
            {
                foreach (var kv in declared) { props[kv.Key] = kv.Value; }
            }
            spec = spec with { CreateProperties = props };
        }
        return ValidateSpecForEngine(shreddingOff ? WithVariantShreddingOff(spec) : spec);
    }

    private static DeltaWriteSpec WithVariantShreddingOff(DeltaWriteSpec? spec)
    {
        spec ??= new DeltaWriteSpec(null, null, null, null);
        var props = spec.CreateProperties is { } existing
            ? new Dictionary<string, string>(existing, System.StringComparer.Ordinal)
            : new Dictionary<string, string>(System.StringComparer.Ordinal);
        props[EngineeredWood.DeltaLake.VariantShreddingConfig.EnableKey] = "false";
        return spec with { CreateProperties = props };
    }

    /// <summary>Creates an empty Delta table (commit 0 with the schema). Idempotent (OpenOrCreate), so
    /// <paramref name="ifNotExists"/> is satisfied; PK/UNIQUE/DEFAULT are ignored (Delta has no such constraints).</summary>
    // identityColumns (the DuckDB `AS (0)` generated-column marker, v53): Delta has NATIVE identity —
    // attach delta.identity.* metadata (start 1, step 1, GENERATED ALWAYS) to the marked fields.
    // Keep nullable=true on the DuckDB-facing schema: the INSERT stream carries NULLs for the
    // engine-assigned column (generation replaces them); files never actually hold nulls.
    private static Schema WithIdentityMetadata(Schema columns, IReadOnlyList<string>? identityColumns)
    {
        if (identityColumns is not { Count: > 0 })
        {
            return columns;
        }
        var idSet = new HashSet<string>(identityColumns, System.StringComparer.OrdinalIgnoreCase);
        var withIdentity = new List<Field>(columns.FieldsList.Count);
        foreach (var f in columns.FieldsList)
        {
            if (idSet.Contains(f.Name))
            {
                var meta = new Dictionary<string, string>(
                    EngineeredWood.DeltaLake.Schema.IdentityColumn.CreateMetadata(
                        start: 1, step: 1, allowExplicitInsert: false));
                if (f.Metadata is { } src)
                {
                    foreach (var kv in src) { meta[kv.Key] = kv.Value; }
                }
                withIdentity.Add(new Field(f.Name, f.DataType, nullable: true, meta));
            }
            else
            {
                withIdentity.Add(f);
            }
        }
        return new Schema(withIdentity, columns.Metadata);
    }

    // Bakes a buffered transaction's final identity high-water marks into the parked ARROW schema's
    // field metadata — commit-0 then carries the marks the transaction's pre-generated values consumed
    // (no separate metaData action; nobody can have consumed ids from a never-committed table).
    private static Schema BakeIdentityMarks(Schema columns, IReadOnlyDictionary<string, long> marks)
    {
        var fields = new List<Field>(columns.FieldsList.Count);
        foreach (var f in columns.FieldsList)
        {
            if (marks.TryGetValue(f.Name, out var hwm))
            {
                var meta = new Dictionary<string, string>();
                if (f.Metadata is { } src)
                {
                    foreach (var kv in src) { meta[kv.Key] = kv.Value; }
                }
                meta[EngineeredWood.DeltaLake.Schema.IdentityColumn.HighWaterMarkKey] =
                    hwm.ToString(System.Globalization.CultureInfo.InvariantCulture);
                fields.Add(new Field(f.Name, f.DataType, f.IsNullable, meta));
            }
            else
            {
                fields.Add(f);
            }
        }
        return new Schema(fields, columns.Metadata);
    }

    public void CreateTable(IReadOnlyList<string> schemaPath, string tableName, Schema columns, bool ifNotExists,
                            string? primaryKey, string? uniques, string? defaults,
                            IReadOnlyList<string>? partitionColumns, IReadOnlyList<string>? sortColumns,
                            IReadOnlyList<string>? identityColumns, string? optionsJson)
    {
        // The LEAF of the path, for the log lines and the messages below — the DIRECTORY is resolved
        // from the whole path by TablePath, which is the only place the difference matters.
        var schemaName = SchemaLeaf(schemaPath);
        InvalidateReadCache();
        RejectFunctionSchemaDdl(schemaName, $"CREATE TABLE {tableName}");
        // Commit 0 itself is metadata-only, but a variant table is unusable without the native paths — fail
        // the CREATE up front with the actionable ATTACH-option error rather than at the first INSERT/SELECT.
        EnsureVariantWritable(columns);
        // CREATE TABLE ... WITH (...): per-table create-flag overrides + delta.*/fabricator.* properties +
        // the write TUNING, which PERSISTS as fabricator.parquet.* and governs every later write.
        //
        // ⚠⚠ THE TUNING USED TO BE REFUSED HERE, on the argument that "an empty CREATE writes no data, so
        // reject rather than silently not apply". That reasoning was correct when it was written and went
        // STALE the day the tuning became a persisted table property (2026-08-07): the declaration is not
        // about this statement's write at all, it is about the table's storage format, which is exactly
        // what a column-list CREATE has to be able to state. Lifting it also makes the form everyone
        // writes — `CREATE TABLE t (…) WITH (parquet_compression = 'zstd')` — mean what it looks like.
        // ⚠ ValidateSpecForEngine still runs inside ApplyWithOptions, so a key this ENGINE cannot honour
        // is still refused rather than persisted as a promise nothing keeps.
        var withOpts = DeltaWithOptions.Parse(optionsJson);
        var flags = EffectiveCreateFlags(withOpts);
        // IcebergCompatV2 / UniForm for Iceberg below V3 cannot hold a VARIANT column: refused before anything is
        // written (the conversion would fail only after the commit, as a warning).
        DeltaUniForm.RefuseVariantColumn(DeltaUniForm.FirstVariantColumn(columns), withOpts?.Properties,
                                         "CREATE TABLE");
        columns = WithIdentityMetadata(columns, identityColumns);
        // ⚠ HOIST SLICE 5: a CREATE inside an explicit transaction is now IMMEDIATE — it takes the very
        // same path an autocommit CREATE takes, below. The buffered form is gone (it used to park the
        // schema here and have the flush create the table at COMMIT). The transaction records only that it
        // OWNS the table, so ROLLBACK may drop it; see DeltaTableBinding.CreatedInTxn for the
        // trade this accepts and what it buys.
        //
        // ⚠ THE ORDER IS LOAD-BEARING: the mark is set only AFTER the create below has actually landed.
        // Setting it first would let a FAILED create leave a transaction believing it owns a table it never
        // made, and ROLLBACK would then drop whatever happens to be at that path — someone else's table.
        long createTxn = AmbientTransaction.Current;
        bool markCreated = IsExplicitTxn(createTxn)
                           && !TableExists(TablePath(schemaPath, tableName));
        ThrowIfPendingAppends(TablePath(schemaPath, tableName), "CREATE (OR REPLACE) TABLE");
        // sortColumns (native SORTED BY): persisted as fabricator.sortedBy — every append then re-applies
        // the ORDER BY (see BulkInsert), keeping the table's files in the clustered layout.
        // identityColumns (the DuckDB `AS (0)` generated-column marker, v53): Delta has NATIVE identity —
        // attach delta.identity.* metadata (start 1, step 1, GENERATED ALWAYS) to the marked fields.
        // engineered-wood does the rest: the identityColumns writer feature at create, per-batch value
        // generation on every write (IdentityColumnWriter.ProcessBatch), and the highWaterMark update in the
        // SAME commit. Streaming falls back to the collect path for identity tables
        // (SupportsExternalDataFileCommit=false), which under native_write still emits native parquet via the
        // IDataFileWriter seam. An OCC-retried append REGENERATES values from the fresh snapshot's high-water
        // mark (the input batches are not mutated), so concurrent identity appends are safe — unlike Spark,
        // which rejects concurrent transactions on identity tables outright.
        if (identityColumns is { Count: > 0 })
        {
            // (metadata already attached above — WithIdentityMetadata)
        }
        DeltaWriter.Create(Opener(), TablePath(schemaPath, tableName), columns, default,
                              deletionVectors: flags.DeletionVectors,
                              inCommitTimestamps: flags.InCommitTimestamps,
                              changeDataFeed: flags.ChangeDataFeed,
                              rowTracking: flags.RowTracking,
                              // tablePath: null — the table does not exist yet, so there is no persisted
                              // declaration to read. A CREATE OR REPLACE deliberately does NOT inherit the
                              // replaced table's tuning either: the statement defines the new table.
                              spec: ApplyWithOptions(
                                  ResolveWriteSpec(partitionColumns, schemaModeArg: null, tablePath: null),
                                  withOpts),
                              columnMapping: flags.ColumnMapping, serializable: _serializable,
                              sortedBy: sortColumns);
        if (markCreated)
        {
            // The create landed, so the transaction now owns this table and ROLLBACK may drop it.
            _txns.GetOrCreate(createTxn).GetOrCreate(TablePath(schemaPath, tableName)).CreatedInTxn = true;
            _log.LogInformation("delta txn {Txn} created {Schema}.{Table} (rollback will drop it)",
                createTxn, schemaName, tableName);
        }
    }

    /// <summary>CREATE SCHEMA. In <c>schemas</c> mode (non-OneLake) it materializes the <c>&lt;root&gt;/&lt;schema&gt;/</c>
    /// subfolder so a subsequent CREATE TABLE lands there (and the schema is rediscovered once it holds a table).
    /// Otherwise a no-op: OneLake schemas mirror the lakehouse, and the flat layout has only "main".</summary>
    public void CreateSchema(IReadOnlyList<string> schemaPath, bool ie)
    {
        // The whole path is the directory chain: `CREATE SCHEMA a.b` makes <root>/a/b. HostFs.CreateDir is
        // a RECURSIVE mkdir, so an absent intermediate level is created with it — which matches what the
        // statement asked for, since DuckDB only reaches here once it has resolved the parents.
        var s = SchemaLeaf(schemaPath);
        var relative = string.Join("/", schemaPath);
        InvalidateReadCache();
        // `_nestedSchemas` counts too: a TOP-LEVEL schema on a nested root is the same <root>/<s>/ folder.
        // A NESTED `CREATE SCHEMA a.b` never reaches here — the host refuses it, because create_schema
        // carries one name and would make the folder in the wrong place (see FabricatorRefuseNestedWrite).
        if ((_schemas || _nestedSchemas) && OneLake() is null &&
            !(schemaPath.Count == 1 && string.Equals(s, MainSchema, System.StringComparison.Ordinal)))
        {
            HostFs.CreateDir(Opener(), _root + "/" + relative); // recursive mkdir; idempotent
        }
    }
    // Buffers are created lazily on the first buffered append; the explicit flag (v60) is recorded on the
    // transaction object so DELETE/UPDATE know whether to BUFFER (explicit BEGIN..COMMIT — atomic,
    // snapshot-isolated) or run the direct per-statement paths (autocommit — unchanged behavior, incl. CDF
    // capture + copy-on-write).
    public void BeginTransaction(bool isExplicit)
    {
        long txnId = AmbientTransaction.Current;
        if (isExplicit && txnId != 0)
        {
            _txns.GetOrCreate(txnId).IsExplicit = true;
        }
    }

    // Flushes the transaction's buffered appends: ONE atomic Delta commit per table (Delta has no
    // cross-table transaction — a multi-table COMMIT commits per table, sequentially). The host set the
    // ambient opener + txn id before this call.
    public void CommitTransaction()
    {
        long txnId = AmbientTransaction.Current;
        // ONE removal drops everything the transaction owned — buffers, snapshot pins AND the open-table
        // reuse — where the predecessor had to remember TWO releases in the right order (the scope
        // unconditionally FIRST, because a read-only transaction had pins but no buffer; the explicit flag
        // captured BEFORE Remove, because Remove cleared it — the read-state-after-remove bug class, found
        // twice). The flag now lives ON the removed object, so reading it after removal is safe by
        // construction; that is what ITransaction is for. Removal-before-completion also means nothing can
        // resolve this transaction while the flush below runs (the manager's ordering contract).
        var txn = _txns.Remove(txnId);
        if (txn is null)
        {
            return;
        }
        bool wasExplicit = txn.IsExplicit;
        var opener = Opener();
        foreach (var kv in txn.Tables)
        {
            var pending = kv.Value;
            // Since 4c the map also holds READ-ONLY bindings (pin/open cache only, created by any read's
            // ReadBound). They fall through every flush branch anyway; the explicit skip keeps that true by
            // construction when fields are added, and keeps this loop's cost profile the pre-4c one.
            if (!pending.HasTxnFootprint)
            {
                continue;
            }
            try
            {
                // ⚠ `pending.HeldTxn is not null` REPLACED `pending.PendingCdc.Count > 0` (hoist 1b): CDF
                // actions now go straight into the transaction at statement time, so the parked list is
                // always empty and a CDF-ONLY statement (a buffered INSERT on a CDF table, which writes a
                // cdc counterpart and nothing else) would fall through to the plain-append path below and
                // LOSE its cdc actions with no error. The held transaction is the honest signal: it exists
                // exactly when something staged into one.
                //
                // The `PendingCreate` branch that used to precede this one is gone with hoist slice 5: a
                // created table is on storage from its CREATE, so its data is ordinary buffered work.
                if (pending.DeletedByOrdinal.Count > 0 || pending.PendingMetadata is not null
                         || pending.AppTxnVersions.Count > 0 || pending.HeldTxn is not null
                         || pending.PendingIdentityHwm.Count > 0
                         || (pending.HasReads && pending.PinnedVersion is not null
                             && (pending.Files.Count > 0 || pending.Batches.Count > 0)
                             && PendingSerializable(pending, kv.Key)))
                {
                    // Buffered DML and/or a buffered schema change: everything (metaData + protocol upgrade
                    // + DV deletes + appends + post-images) fuses into ONE atomic commit, rebase-checked
                    // against the pinned base version. Under SERIALIZABLE an append-only transaction that
                    // READ the table routes here too (its reads must be checked against concurrent commits
                    // — commit order is logical order); under write_serializable it stays on the blind
                    // fast path below (a deliberate, documented divergence from Spark's deleteRead check
                    // for append-only transactions).
                    FlushDmlTransaction(opener, kv.Key, txnId, pending);
                }
                else if (pending.Files.Count > 0)
                {
                    // ⚠ THE DECLARATION IS ONLY MADE WHERE IT CAN BE TRUE, and the asymmetry is the point.
                    // Scan-time read recording (see the `IsExplicit` gate at the scan) happens ONLY inside an
                    // explicit transaction, so there we know whether anything was read and can say so. In
                    // AUTOCOMMIT nothing is recorded at all, which makes an append indistinguishable from
                    // `INSERT INTO t SELECT … FROM t` — the anti-join incremental shape, which READS the
                    // target and emits only AddFiles. Declaring blind there would be a claim we cannot
                    // support, and a wrong `true` is the UNSAFE direction: another engine SKIPS a conflict
                    // check it owes. Saying nothing costs only spurious aborts, so autocommit says nothing.
                    bool? blind = wasExplicit ? !pending.HasReads : null;
                    long v = FlushDeferredFiles(opener, kv.Key, pending.Files, blind);
                    _log.LogInformation("delta txn {Txn} commit {Path}: v{Version} ({Files} file(s), {Rows} row(s))",
                        txnId, kv.Key, v, pending.Files.Count, pending.Rows);
                }
                else if (pending.Batches.Count > 0)
                {
                    // The SAME declaration as the Files branch above, for the same reason — this is the
                    // parked-batch path (identity / iceberg / pending-ALTER, and every write on the CODEC
                    // engine), and it lands in engineered-wood's WriteAsync rather than in
                    // CommitDataFilesAsync. ⚠ Passing it is STILL not optional, though the reason CHANGED on
                    // 2026-08-12 and the old one is worth not re-deriving: #125 made WriteAsync's plain-append
                    // branch hardcode `true` on the caller's behalf, so passing this was what stopped an
                    // `INSERT INTO t SELECT … FROM t` recording a blind claim. Our #137 landed upstream and
                    // replaced that hardcode with this very parameter, defaulting to NULL — so silence no
                    // longer records a lie. What passing `false` buys NOW is the other half, from #143: a
                    // declared-false append is no longer rebase-safe, so a collision surfaces instead of
                    // silently re-committing rows computed against a moved snapshot.
                    bool? batchBlind = wasExplicit ? !pending.HasReads : null;
                    long v = DeltaWriter.Write(
                        opener, kv.Key, pending.BatchSchema!, pending.Batches, DeltaWriteMode.Append, default,
                        deletionVectors: _deletionVectorsOnCreate,
                        inCommitTimestamps: _inCommitTimestampsOnCreate,
                        changeDataFeed: _changeDataFeedOnCreate,
                        rowTracking: _rowTrackingOnCreate,
                        spec: ResolveWriteSpec(null, null, kv.Key), nativeWrite: _nativeWrite,
                        columnMapping: _columnMappingMode, serializable: _serializable,
                        isBlindAppend: batchBlind);
                    _log.LogInformation("delta txn {Txn} commit {Path}: v{Version} ({Rows} buffered row(s))",
                        txnId, kv.Key, v, pending.Rows);
                }
            }
            finally
            {
                // Held table/transaction first: disposing the transaction is the ABORT that reclaims what
                // EW staged during a flush that did not commit, and this finally is the only path that runs
                // when the flush THREW — which is exactly what the flush's `await using` used to cover.
                DeltaTxnBuffer.DisposeHeld(pending);
                DeltaTxnBuffer.DisposeBatches(pending);
            }
        }
    }

    // Discards the transaction's buffers AND reclaims the eagerly-written data files they named.
    //
    // Not committing was always the rollback — a file no version references changes nothing a reader sees —
    // so this was never a correctness gap, only a reclamation one: those bytes used to sit on storage until
    // VACUUM's retention horizon, billed the whole time. EW #52's DiscardDataFilesAsync is the verb for it,
    // and it has to be a verb rather than a disposal: WriteDataFilesAsync hands back a plain list and keeps
    // no handle, because a write is ALLOWED to outlive its call and be committed by a later one. Only the
    // host knows the commit is not coming, and here it does.
    public void RollbackTransaction()
    {
        long txnId = AmbientTransaction.Current;
        // One removal, like CommitTransaction's: pins, open tables and buffers leave together with the
        // transaction object.
        var txn = _txns.Remove(txnId);
        if (txn is null)
        {
            return;
        }
        foreach (var kv in txn.Tables)
        {
            // Read-only bindings (pin/open cache — new in the map since 4c) have nothing to discard, and
            // skipping them keeps the per-table rollback LOG line meaning what it always meant: a table this
            // transaction touched with WORK, not one it merely read.
            if (!kv.Value.HasTxnFootprint)
            {
                continue;
            }
            // Abort + release the held EW transaction/table before reclaiming our own eagerly-written files:
            // the abort takes back what EW's OWN writers staged (a deletion vector, a CDF file), which is a
            // disjoint set from the host-written data files DiscardBufferedFiles names. In slice 1a nothing
            // is held on this path — the flush is the only creator and it never ran — so this is inert here
            // and becomes load-bearing at 1b.
            DeltaTxnBuffer.DisposeHeld(kv.Value);
            int reclaimed = DiscardBufferedFiles(kv.Key, kv.Value);
            _log.LogInformation(
                "delta txn {Txn} rollback {Path}: discarded {Rows} buffered row(s), reclaimed {Reclaimed} of "
                + "{Files} written file(s)",
                txnId, kv.Key, kv.Value.Rows, reclaimed, kv.Value.Files.Count);
            DeltaTxnBuffer.DisposeBatches(kv.Value);
            // ⚠ HOIST SLICE 5's OTHER HALF, and it must not ship without it: the create is immediate now, so
            // a rolled-back CREATE has already put a table on storage. Dropping it is BEST EFFORT by design
            // — rollback is the failure path, and a throw here would replace the user's real error with a
            // cleanup error. A failure therefore leaves an EMPTY table behind and says so, loudly enough to
            // be actionable, because "the rollback silently left a table" is the one outcome nobody could
            // diagnose. This is the accepted regression in docs/delta-transaction-hoist.md §3.
            //
            // ⚠ Ordering: AFTER the file reclamation above, because DiscardBufferedFiles OPENS the table to
            // do its work — dropping first would make it fail on every rolled-back created table.
            if (kv.Value.CreatedInTxn)
            {
                DropCreatedOnRollback(txnId, kv.Key);
            }
        }
    }

    /// <summary>
    /// Drops a table this transaction CREATED, on ROLLBACK. Best effort: never throws.
    ///
    /// <para>Unlike the autocommit-CTAS orphan refused in
    /// <c>docs/delta-transactions.md</c> §7.1, the authority to destroy is present here — the user typed
    /// ROLLBACK, and the table exists only because this same transaction created it moments ago. That is the
    /// distinction, not atomicity: <c>DROP TABLE</c> is the same unconditional recursive folder delete and we
    /// ship it.</para>
    ///
    /// <para>⚠ It can still lose a concurrent writer's rows — another session may have INSERTed into the
    /// table while it was visible. That window is the accepted price of the immediate create (§3), and it is
    /// the reason this logs what it did rather than staying quiet.</para>
    /// </summary>
    private void DropCreatedOnRollback(long txnId, string path)
    {
        try
        {
            RemoveTableFolder(path);
            _log.LogInformation("delta txn {Txn} rollback {Path}: dropped the table this transaction created",
                txnId, path);
        }
        catch (System.Exception ex)
        {
            // Name the residue explicitly. An empty committed table nobody asked for is confusing precisely
            // because nothing else in the session mentions it.
            _log.LogWarning(ex,
                "delta txn {Txn} rollback {Path}: could not drop the table this transaction created — an "
                + "EMPTY table is left at that path; drop it manually",
                txnId, path);
        }
    }

    /// <summary>
    /// Deletes the data files a rolled-back table buffer wrote. Returns how many were handed to EW for
    /// deletion — 0 when there was nothing to reclaim, or when the attempt failed.
    ///
    /// <para><b>Never throws.</b> Rollback is already the failure path; an exception here would replace the
    /// user's real error with a cleanup error, and leaving an orphan behind is exactly the status quo this
    /// improves on — strictly no worse than before. That is also EW's own posture in
    /// <c>DeltaTransaction.AbortAsync</c>.</para>
    ///
    /// <para><b>⚠ The throw it most plausibly swallows is a REFERENCED file.</b> DiscardDataFilesAsync
    /// refuses a file the table names, read from a FRESH log rather than a cached snapshot, and validates
    /// the whole list before deleting any of it — so a mistake costs nothing and reclaims nothing. Ours are
    /// uncommitted by construction, but the immediate-by-design operations (identity creates, CREATE OR
    /// REPLACE, partition overwrite) commit inside the transaction, so treating "referenced" as impossible
    /// would be an assumption about a list we do not fully own. Let EW decide and log what it says.</para>
    ///
    /// <para><b>⚠ THAT CASE IS NOT AN ORPHAN, AND IT IS LOGGED SEPARATELY BECAUSE OF IT.</b> A referenced
    /// file is LIVE TABLE DATA: the commit landed, nothing leaked, and there is nothing for VACUUM to do.
    /// Reporting it as "invisible orphans for VACUUM" — which one message for both cases did — asserts the
    /// opposite outcome and would send someone hunting for storage that was never wasted.</para>
    ///
    /// <para><b>⚠ NO ROUTE TO IT IS KNOWN — it is a second line with no first line, and saying so is the
    /// point.</b> Probed three shapes, none of which reached it: a buffered INSERT rolled back and an
    /// identity CREATE + INSERT rolled back both reclaim cleanly (the files are uncommitted, which is the
    /// whole design), and a CREATE OR REPLACE inside a transaction commits its own files without
    /// contributing any to <c>pending.Files</c> at all. And the case that looks most like it — a commit
    /// that becomes DURABLE and then throws, the window upstream's <c>LogCommitRequest.OnCommitDurable</c>
    /// exists to close — CANNOT arrive here either: <c>CommitTransaction</c> calls
    /// <c>_txns.Remove(txnId)</c> BEFORE it flushes, so a throw out of the flush leaves
    /// <c>RollbackTransaction</c> nothing to discard. That ordering, not this guard, is what protects us
    /// there. Kept anyway because the guard above is already defensive for the same reason, and a defensive
    /// branch that describes the wrong outcome is worse than none. See
    /// docs/ew-upstream-0.3.0-analysis.md §4b.3.</para>
    /// </summary>
    private int DiscardBufferedFiles(string tablePath, DeltaTableBinding pending)
    {
        if (pending.Files.Count == 0)
        {
            return 0;
        }
        try
        {
            var fs = TableFileSystems.Create(Opener(), tablePath);
            var table = DeltaTable.OpenAsync(fs, DeltaWriter.Options(fs: fs)).GetAwaiter().GetResult();
            try
            {
                table.DiscardDataFilesAsync(pending.Files).GetAwaiter().GetResult();
                return pending.Files.Count;
            }
            finally
            {
                table.DisposeAsync().GetAwaiter().GetResult();
            }
        }
        // Classified on the TYPE, which is upstream's documented contract for this meaning (the
        // <exception cref="ArgumentException"> tag on DiscardDataFilesAsync says "one of the files is
        // REFERENCED by the table's current version"), never on the message text. ArgumentNullException is
        // excluded because it would mean WE passed null — our own bug, and an orphan report is the right
        // answer to it.
        catch (System.ArgumentException ex) when (ex is not System.ArgumentNullException)
        {
            _log.LogWarning(
                "delta rollback {Path}: {Files} written file(s) are COMMITTED and were left alone — they are "
                + "the table's data, so nothing was reclaimed and nothing was lost. NOT orphans; there is "
                + "nothing for VACUUM to collect here. ⚠ No route to this is known — if you are reading it, "
                + "the rollback path reached a state the code only anticipated. ({Reason})",
                tablePath, pending.Files.Count, ex.Message);
            return 0;
        }
        catch (System.Exception ex)
        {
            _log.LogWarning(
                "delta rollback {Path}: could not reclaim {Files} written file(s) ({Reason}) — they remain as "
                + "invisible orphans for VACUUM, which is the behaviour that predates this cleanup",
                tablePath, pending.Files.Count, ex.Message);
            return 0;
        }
    }

    // Commits transaction-deferred streamed files as ONE Delta commit, with the standard OCC retry —
    // but ONLY where reopening at the new latest and re-committing is actually safe, which is exactly
    // where this append did not READ. See the `isBlindAppend != false` guard on the catch below.
    private long FlushDeferredFiles(nint opener, string tablePath,
                                    System.Collections.Generic.IReadOnlyList<EngineeredWood.DeltaLake.Table.WrittenDataFile> files,
                                    bool? isBlindAppend)
        => FlushDeferredFilesAsync(opener, tablePath, files, isBlindAppend).GetAwaiter().GetResult();

    private async Task<long> FlushDeferredFilesAsync(nint opener, string tablePath,
                                    System.Collections.Generic.IReadOnlyList<EngineeredWood.DeltaLake.Table.WrittenDataFile> files,
                                    bool? isBlindAppend)
    {
        // Cancel the COMMIT phase on query interrupt (Ctrl+C during a slow COMMIT / a spinning OCC retry loop) —
        // safe: a cancel before the log commit lands leaves invisible orphan files (VACUUM reclaims them), i.e.
        // it degrades to a rollback. Opener is fresh (CommitTransaction set it). See docs/cancellation.md.
        using var interrupt = new InterruptScope(opener);
        var token = interrupt.Token;
        const int maxAttempts = DeltaWriter.MaxCommitAttempts; // see there for why 64
        bool retryAfterBackoff = false;
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested(); // break out of the retry loop on interrupt
            if (retryAfterBackoff)
            {
                await CommitBackoff.DelayAsync(attempt - 1, token).ConfigureAwait(false);
                retryAfterBackoff = false;
            }
            var fs = TableFileSystems.Create(opener, tablePath);
            // FRESH, as the conflict rule needs (the base must be the latest version, see the catch below) — and
            // from the stored snapshot, which gives exactly that with one log listing instead of two.
            var stored = StoredSnapshot(tablePath);
            var table = stored is null
                ? await EngineeredWood.DeltaLake.Table.DeltaTable.OpenAsync(fs, DeltaWriter.Options(fs: fs), token)
                    .ConfigureAwait(false)
                : await EngineeredWood.DeltaLake.Table.DeltaTable.OpenAsync(fs, stored, DeltaWriter.Options(fs: fs), token)
                    .ConfigureAwait(false);
            try
            {
                long version = await table.CommitDataFilesAsync(files, DeltaWriteMode.Append, cancellationToken: token,
                        isBlindAppend: isBlindAppend)
                    .ConfigureAwait(false);
                StoreSnapshot(tablePath, table.CurrentSnapshot);
                return version;
            }
            // ⚠ `isBlindAppend != false` IS A CORRECTNESS GUARD, NOT A TUNING KNOB — retrying a
            // read-dependent append REPLAYS rows computed against a snapshot that has since moved.
            // The actions here are already-written data files, so "retry" can only re-commit the SAME
            // bytes; nothing in this loop can recompute them. For `INSERT INTO t SELECT max(id)+1 FROM t`
            // inside BEGIN/COMMIT that means: a concurrent append lands, we reopen, we commit a row
            // derived from the OLD max, and the statement SUCCEEDS. Wrong row, no error.
            // engineered-wood #143 closed exactly this one layer down (a declared-false append is no
            // longer rebase-safe there, surfacing as RebaseUnsafe/Replan = "rebuild, do not replay"), and
            // swallowing that here would have reopened it one layer up. Only the caller — the DuckDB
            // statement — can replan, so the conflict must reach it.
            // ⚠ Null still retries, deliberately: it means the caller said NOTHING (autocommit records no
            // reads), not that it read. Same permissive reading of absence as the flag itself.
            // ⚠ REASONED, NOT MEASURED — sqllogictest drives connections sequentially, so no suite can
            // produce the concurrent commit this guards against; the window is microseconds, so even a
            // multi-process rig would need many trials. What IS gated is that it changes nothing without
            // contention: the whole hermetic tier passes with it in.
            catch (EngineeredWood.DeltaLake.DeltaConflictException)
                when (attempt < maxAttempts && isBlindAppend != false)
            {
                // ⚠ THIS LOOP IS NOT REDUNDANT WITH EW's OWN, AND THE DIFFERENCE IS THE REOPEN.
                // CommitDataFilesAsync retries internally (LogCommitRequest.MaxAttempts + a rebase handler),
                // but it holds its BaseSnapshot FIXED and re-runs the conflict check over the same widening
                // range — so a concurrent metaData, which conflicts UNCONDITIONALLY whatever the transaction
                // read, is permanent inside it. Reopening is what clears it: the next attempt's base is past
                // the metadata commit, so the range is empty and this append (which read nothing) lands.
                // Delete this and a property or schema edit arriving between our open and our write turns a
                // currently successful append into a hard failure. See docs/ew-upstream-0.3.0-analysis.md
                // §4b.1 — and §4b.2 for why the same edit arriving EARLIER never reaches the check at all.
                //
                // Concurrent writer took the version — reopen + retry. LOGGED (like the sibling retry in
                // DeltaGlobalTableFunction.WriteAsync) because a silent retry makes multi-writer behaviour
                // unobservable: a successful concurrent run and a run whose writers merely serialized look
                // identical from the outside, so there is no way to tell whether the commit guard was ever
                // exercised. This is the one signal that says the put-if-absent actually rejected a commit.
                _log.LogWarning("delta flush {Path}: commit conflict — reopening at latest (attempt {Attempt}/{Max})",
                    tablePath, attempt, maxAttempts);
                retryAfterBackoff = true;
            }
            finally
            {
                await table.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // Buffers an ALTER ADD COLUMN (explicit transactions): the compute-only EW step yields the metaData
    // (+ protocol upgrade) actions and the new schema; nothing is committed until the transaction's fused
    // flush. Requires NO buffered data changes yet (add columns BEFORE the data statements — writes then
    // run schema-overridden; changing the schema under already-buffered rows/post-images is unsupported).
    // Shared start of every buffered schema change: guard the order rule (ALTERs before the transaction's
    // data statements — buffered rows/post-images were built under the pre-ALTER schema) and pin the base.
    private DeltaTableBinding BeginSchemaChange(long txnId, string path,
                                                            in DeltaReader.TxnDmlProfile profile)
    {
        var pending = _txns.GetOrCreate(txnId).GetOrCreate(path);
        if (pending.Rows > 0 || pending.DeletedByOrdinal.Count > 0)
        {
            throw new System.NotSupportedException(
                "delta: ALTER TABLE after buffered data changes in this transaction is not supported — "
                + "COMMIT first (or run the schema changes BEFORE the data statements).");
        }
        pending.PinnedVersion ??= profile.Version;
        return pending;
    }

    private void StoreSchemaChange(DeltaTableBinding pending,
                                   in EngineeredWood.DeltaLake.Table.DeltaTable.DeferredSchemaChange change,
                                   string op)
    {
        pending.PendingMetadata = change.Metadata;
        pending.PendingProtocol = MergeProtocol(pending.PendingProtocol, change.ProtocolUpgrade);
        pending.PendingDeltaSchema = change.NewSchema;
        // ⚠ No transport rewrite since DuckDB 2.0: EW's VariantType exports over the C ABI as the
        // canonical arrow.parquet.variant struct, which 2.0 imports as VARIANT on its own.
        pending.PendingArrowSchema =
            EngineeredWood.DeltaLake.Schema.SchemaConverter.ToArrowSchema(change.NewSchema);
        pending.HasAlter = true;
        pending.AlterOps.Add(op);
    }

    // ALTER TABLE ... ADD COLUMN of (or containing) a VARIANT on a table with IcebergCompatV2 or UniForm for
    // Iceberg below V3: refused (DeltaUniForm.VariantRefusal). The configuration is read only for such a column.
    private void RefuseVariantAddColumn(string path, Field column)
    {
        if (DeltaUniForm.FirstVariantColumn(new Schema(new[] { column }, null)) is { } variantColumn)
        {
            DeltaUniForm.RefuseVariantColumn(variantColumn, DeltaReader.GetTableConfigAll(Opener(), path),
                                             "ALTER TABLE ... ADD COLUMN");
        }
    }

    private void BufferAddColumn(long txnId, string path, string schemaName, string tableName,
                                 Field column, bool ifNotExists)
    {
        var opener = Opener();
        var profile = DeltaReader.GetTxnDmlProfile(opener, path);
        var pending = BeginSchemaChange(txnId, path, profile);
        // IF NOT EXISTS against the effective (pending ?? committed) schema.
        var baseArrow = pending.PendingArrowSchema ?? DeltaReader.GetSchema(opener, path, ReadBound(path));
        foreach (var existing in baseArrow.FieldsList)
        {
            if (string.Equals(existing.Name, column.Name, System.StringComparison.Ordinal))
            {
                if (ifNotExists)
                {
                    return; // IF NOT EXISTS — no-op
                }
                throw new System.InvalidOperationException($"Column '{column.Name}' already exists.");
            }
        }
        var change = DeltaReader.ComputeSchemaChange(opener, path,
            tbl => tbl.ComputeAddColumn(column, pending.PendingMetadata, pending.PendingProtocol));
        StoreSchemaChange(pending, change, "ADD COLUMNS");
        _log.LogInformation("delta txn {Txn} buffer add-column {Schema}.{Table}: {Column} pinned=v{Pin}",
            txnId, schemaName, tableName, column.Name, pending.PinnedVersion);
    }

    private void BufferRenameColumn(long txnId, string path, string schemaName, string tableName,
                                    string oldName, string newName)
    {
        var opener = Opener();
        var profile = DeltaReader.GetTxnDmlProfile(opener, path);
        var pending = BeginSchemaChange(txnId, path, profile);
        var change = DeltaReader.ComputeSchemaChange(opener, path,
            tbl => tbl.ComputeRenameColumn(oldName, newName, pending.PendingMetadata));
        // A renamed PARTITION column would break the flush (the partition split runs against the committed
        // partition columns while the batches carry the new name) — keep it on the immediate path.
        foreach (var pc in change.Metadata.PartitionColumns)
        {
            if (string.Equals(pc, newName, System.StringComparison.Ordinal))
            {
                throw new System.NotSupportedException(
                    "delta: RENAME of a partition column inside an explicit transaction is not supported "
                    + "— run it in autocommit.");
            }
        }
        // Rename-map composition (pending name -> committed name), only when the origin is a real
        // committed column (a renamed pending-ADDed column reads as NULL backfill either way).
        var committed = DeltaReader.GetSchema(opener, path, ReadBound(path));
        string origin = pending.RenameMap.TryGetValue(oldName, out var o) ? o : oldName;
        pending.RenameMap.Remove(oldName);
        foreach (var fl in committed.FieldsList)
        {
            if (string.Equals(fl.Name, origin, System.StringComparison.Ordinal))
            {
                pending.RenameMap[newName] = origin;
                break;
            }
        }
        StoreSchemaChange(pending, change, "RENAME COLUMN");
        _log.LogInformation("delta txn {Txn} buffer rename-column {Schema}.{Table}: {Old} -> {New} pinned=v{Pin}",
            txnId, schemaName, tableName, oldName, newName, pending.PinnedVersion);
    }

    private void BufferDropColumn(long txnId, string path, string schemaName, string tableName, string name)
    {
        var opener = Opener();
        var profile = DeltaReader.GetTxnDmlProfile(opener, path);
        var pending = BeginSchemaChange(txnId, path, profile);
        var change = DeltaReader.ComputeSchemaChange(opener, path,
            tbl => tbl.ComputeDropColumn(name, pending.PendingMetadata));
        pending.RenameMap.Remove(name);
        StoreSchemaChange(pending, change, "DROP COLUMNS");
        _log.LogInformation("delta txn {Txn} buffer drop-column {Schema}.{Table}: {Column} pinned=v{Pin}",
            txnId, schemaName, tableName, name, pending.PinnedVersion);
    }

    private void BufferAddField(long txnId, string path, string schemaName, string tableName,
                                System.Collections.Generic.IReadOnlyList<string> containerPath, Field field)
    {
        var opener = Opener();
        var profile = DeltaReader.GetTxnDmlProfile(opener, path);
        var pending = BeginSchemaChange(txnId, path, profile);
        var change = DeltaReader.ComputeSchemaChange(opener, path,
            tbl => tbl.ComputeAddField(containerPath, field, pending.PendingMetadata, pending.PendingProtocol));
        StoreSchemaChange(pending, change, "ADD COLUMNS");
        _log.LogInformation("delta txn {Txn} buffer add-field {Schema}.{Table}: {Path}.{Field} pinned=v{Pin}",
            txnId, schemaName, tableName, string.Join(".", containerPath), field.Name, pending.PinnedVersion);
    }

    private void BufferDropField(long txnId, string path, string schemaName, string tableName,
                                 System.Collections.Generic.IReadOnlyList<string> fieldPath)
    {
        var opener = Opener();
        var profile = DeltaReader.GetTxnDmlProfile(opener, path);
        var pending = BeginSchemaChange(txnId, path, profile);
        var change = DeltaReader.ComputeSchemaChange(opener, path,
            tbl => tbl.ComputeDropField(fieldPath, pending.PendingMetadata));
        StoreSchemaChange(pending, change, "DROP COLUMNS");
        _log.LogInformation("delta txn {Txn} buffer drop-field {Schema}.{Table}: {Path} pinned=v{Pin}",
            txnId, schemaName, tableName, string.Join(".", fieldPath), pending.PinnedVersion);
    }

    // Chained adds in one transaction can each carry a protocol upgrade computed against the same committed
    // base — merge them (max versions, union feature lists) so the single committed protocol action covers
    // every added column's required features.
    private static EngineeredWood.DeltaLake.Actions.ProtocolAction? MergeProtocol(
        EngineeredWood.DeltaLake.Actions.ProtocolAction? a,
        EngineeredWood.DeltaLake.Actions.ProtocolAction? b)
    {
        if (a is null)
        {
            return b;
        }
        if (b is null)
        {
            return a;
        }
        static IReadOnlyList<string>? Union(IReadOnlyList<string>? x, IReadOnlyList<string>? y)
        {
            if (x is null)
            {
                return y;
            }
            if (y is null)
            {
                return x;
            }
            var set = new HashSet<string>(x, System.StringComparer.Ordinal);
            set.UnionWith(y);
            return new List<string>(set);
        }
        return new EngineeredWood.DeltaLake.Actions.ProtocolAction
        {
            MinReaderVersion = System.Math.Max(a.MinReaderVersion, b.MinReaderVersion),
            MinWriterVersion = System.Math.Max(a.MinWriterVersion, b.MinWriterVersion),
            ReaderFeatures = Union(a.ReaderFeatures, b.ReaderFeatures),
            WriterFeatures = Union(a.WriterFeatures, b.WriterFeatures),
        };
    }

    // Reconciles a committed-shape batch to the transaction's pending schema: (1) RENAMEd top-level columns
    // are re-labeled committed->pending (zero copy — else the recursive reconcile would NULL them out);
    // (2) engineered-wood's RECURSIVE schema-evolution reconcile backfills pending-ADDed columns/struct
    // members as typed NULLs and drops pending-DROPped ones at any depth. Used for the codec
    // read-your-writes overlay and the buffered UPDATE's read-back alignment.
    private static RecordBatch ReconcileBatch(RecordBatch batch, Schema target,
                                              IReadOnlyDictionary<string, string>? committedToPending)
    {
        var src = batch;
        if (committedToPending is { Count: > 0 })
        {
            bool any = false;
            var fields = new List<Field>(batch.Schema.FieldsList.Count);
            foreach (var bf in batch.Schema.FieldsList)
            {
                if (committedToPending.TryGetValue(bf.Name, out var pendingName))
                {
                    fields.Add(new Field(pendingName, bf.DataType, bf.IsNullable, bf.Metadata));
                    any = true;
                }
                else
                {
                    fields.Add(bf);
                }
            }
            if (any)
            {
                var cols = new List<IArrowArray>(batch.ColumnCount);
                for (int i = 0; i < batch.ColumnCount; i++)
                {
                    cols.Add(batch.Column(i));
                }
                src = new RecordBatch(new Schema(fields, batch.Schema.Metadata), cols, batch.Length);
            }
        }
        return EngineeredWood.DeltaLake.Table.DeltaTable.ReconcileBatchToFields(src, target.FieldsList);
    }

    // The rename map inverted for the read direction (committed name -> pending name).
    private static IReadOnlyDictionary<string, string>? CommittedToPending(DeltaTableBinding pending)
    {
        if (pending.RenameMap.Count == 0)
        {
            return null;
        }
        var rev = new Dictionary<string, string>(pending.RenameMap.Count, System.StringComparer.Ordinal);
        foreach (var kv in pending.RenameMap)
        {
            rev[kv.Value] = kv.Key;
        }
        return rev;
    }

    private static async System.Collections.Generic.IAsyncEnumerable<RecordBatch> ReconcileToSchema(
        System.Collections.Generic.IAsyncEnumerable<RecordBatch> source, Schema target,
        IReadOnlyDictionary<string, string>? committedToPending,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var batch in source.WithCancellation(ct).ConfigureAwait(false))
        {
            yield return ReconcileBatch(batch, target, committedToPending);
        }
    }

    // Any rowid ordinal at/above this is a synthetic pending-row id (buffered batches overlay at 0x700000,
    // buffered streamed files at 0x780000) — buffered DML can only target COMMITTED rows (modifying rows
    // inserted in the same transaction is a later slice).
    private const long PendingOrdinalBase = 0x700000;
    // Pending eagerly-written FILES enter the native per-file scan with ordinals 0x780000+idx (idx =
    // index into pending.Files) — same-transaction DELETEs of their rows key DeletedByOrdinal there.
    private const long PendingFileOrdinalBase = 0x780000;
    private const long RowIdPosMask = (1L << TransientRowAddress.PositionBits) - 1;

    /// <summary>
    /// Ordinal → log <c>add.path</c> for one snapshot: the decode half of the transient row id, so that what
    /// crosses into engineered-wood is a self-describing <see cref="FileRowSelection"/> rather than an integer
    /// whose meaning depends on both sides reproducing the same sort against the same version.
    /// <see cref="DeltaTable.PlanFiles"/> is deliberately the single source of the ordering — it is the same
    /// planner the reader that MINTED these ordinals goes through (<c>BuildNativeScanListAsync</c>), so the
    /// encode and decode cannot drift. Called unfiltered, so ordinals are dense and every active file appears.
    /// </summary>
    private static Dictionary<int, string> PathsByOrdinal(
        DeltaTable table, EngineeredWood.DeltaLake.Snapshot.Snapshot snapshot)
    {
        var plan = table.PlanFiles(snapshot: snapshot);
        var map = new Dictionary<int, string>(plan.Count);
        foreach (var planned in plan)
        {
            map[planned.FileOrdinal] = planned.File.Path;
        }
        return map;
    }

    // Eligibility for buffered (explicit-transaction) DML. Never silently non-atomic: an ineligible shape
    // ERRORS with the autocommit escape hatch instead of falling back to an immediate commit.
    private void EnsureBufferedDmlEligible(in DeltaReader.TxnDmlProfile p, string op, bool forUpdate)
    {
        // A table without deletion vectors buffers too: the flush stages its deletes copy-on-write (the touched
        // files rewritten at COMMIT) instead of as vectors.
        if (p.CdfEnabled && !p.SupportsExternalCommit)
        {
            throw new System.NotSupportedException(
                $"delta: {op} inside an explicit transaction is not supported on an identity/IcebergCompat "
                + "Change-Data-Feed table yet — run it in autocommit (full CDF capture applies there).");
        }
        // An identity table is fine: the post-images keep their identity values, so the buffered UPDATE writes
        // them itself and declares them pre-generated (TryEagerWriteBatches). What stays refused is a table that
        // needs engineered-wood to process every written row — IcebergCompat, CHECK constraints, invariants and
        // generated columns — since a buffered UPDATE writes its files before engineered-wood sees them.
        if (forUpdate && !p.SupportsExternalCommit && !p.IdentityUpdatable)
        {
            throw new System.NotSupportedException(
                "delta: UPDATE inside an explicit transaction is not supported on IcebergCompat tables or tables "
                + "with CHECK constraints, invariants or generated columns — run it in autocommit.");
        }
        // Materialized row tracking (implied by row tracking) × partitioned UPDATE: supported since the
        // WriteDataFilesAsync partition
        // split learned to carry materialized ids (the id column rides the split).
    }

    // Buffers a DELETE (or an UPDATE's old-row half): decode each transient rowid into (pinned-snapshot file
    // ordinal, absolute position) and accumulate per file. The pin is the version the DML's scan read
    // (the bound-table pin on native_read; else the current version — the flush conflict-aborts if it moved).
    private long BufferDeleteRows(long txnId, string path, string schemaName, string tableName,
                                  IReadOnlyCollection<long> ids, bool forUpdate)
    {
        var delOpener = Opener();
        var profile = DeltaReader.GetTxnDmlProfile(delOpener, path);
        EnsureBufferedDmlEligible(profile, forUpdate ? "UPDATE" : "DELETE", forUpdate);
        var pending = _txns.GetOrCreate(txnId).GetOrCreate(path);
        if (profile.CdfEnabled && pending.PendingMetadata is not null)
        {
            throw new System.NotSupportedException(
                "delta: DML on a Change-Data-Feed table cannot follow a buffered ALTER in the same "
                + "transaction — COMMIT the ALTER first.");
        }
        pending.PinnedVersion ??= profile.Version;
        if (profile.CdfEnabled && !forUpdate && ids.Count > 0)
        {
            // slice C2: the deleted rows' CONTENT goes into an eager _change_data file (the position set
            // parked below has no row values; this is the one extra read CDF costs a buffered DELETE).
            // Fully STREAMING: read-back -> per-batch cdc write, one batch in flight — a huge CDF DELETE
            // never materializes its matched rows. (EW master's read-back already yields USER columns
            // only — no trailing rowid to drop.)
            WriteCdcFiles(delOpener, path, pending,
                DisposeAfterUse(DeltaReader.ReadRowsByRowIds(delOpener, path, ids, default,
                    atVersion: pending.PinnedVersion, nativeRead: _nativeRead)),
                "delete");
        }
        long added = 0;
        foreach (var rid in ids)
        {
            long ordinal = TransientRowAddress.FileOrdinal(rid);
            if (ordinal >= PendingOrdinalBase && ordinal < PendingFileOrdinalBase)
            {
                // In-memory pending BATCH rows (identity-under-ALTER / iceberg fallbacks) — practically
                // unreachable on DML-eligible tables now that appends eager-write to files.
                throw new System.NotSupportedException(
                    $"delta: {(forUpdate ? "UPDATE" : "DELETE")} of rows inserted in the same transaction "
                    + "is not supported yet — COMMIT the inserts first.");
            }
            if (ordinal >= PendingFileOrdinalBase)
            {
                // Same-transaction DML lift (C3): the row lives in one of THIS transaction's eagerly
                // written pending files — its add will be born with an inline deletion vector at flush.
                // The 0x780000+idx ordinal keys slot straight into DeletedByOrdinal: the native reader's
                // pending-file exclusion matches them, and the flush splits them off to
                // CommitDataFilesAsync(deletedPositionsByFileIndex). CDF is guarded (the insert-cdc
                // file was already written with the row); UPDATE of pending rows stays guarded.
                if (forUpdate)
                {
                    throw new System.NotSupportedException(
                        "delta: UPDATE of rows inserted in the same transaction is not supported yet — "
                        + "COMMIT the inserts first.");
                }
                if (pending.CdfEnabled == true || profile.CdfEnabled)
                {
                    throw new System.NotSupportedException(
                        "delta: DELETE of rows inserted in the same transaction is not supported on a "
                        + "Change-Data-Feed table (their insert was already captured in the feed) — "
                        + "COMMIT the inserts first.");
                }
                if (!profile.DvEnabled)
                {
                    // The flush hides such rows with a deletion vector born on the new file's add.
                    throw new System.NotSupportedException(
                        "delta: DELETE of rows inserted in the same transaction needs deletion vectors on the "
                        + "table (this one has them disabled) — COMMIT the inserts first.");
                }
            }
            if (!pending.DeletedByOrdinal.TryGetValue((int)ordinal, out var set))
            {
                set = new HashSet<long>();
                pending.DeletedByOrdinal[(int)ordinal] = set;
            }
            if (set.Add(TransientRowAddress.Position(rid)))
            {
                added++;
            }
        }
        if (forUpdate)
        {
            pending.HasUpdate = true;
        }
        else
        {
            pending.HasDelete = true;
        }
        _log.LogInformation("delta txn {Txn} buffer {Op} {Schema}.{Table}: rows={Rows} pinned=v{Pin}",
            txnId, forUpdate ? "update(old rows)" : "delete", schemaName, tableName, added, pending.PinnedVersion);
        return added;
    }

    // Buffers an UPDATE: the old rows join the pending deletion positions; the post-image rows (matched rows
    // read back with the SET values substituted) join the pending append batches — both flush in
    // the ONE fused commit. Rows inserted in the same transaction are rejected (later slice).
    private long BufferUpdateRows(long txnId, string path, string schemaName, string tableName,
                                  UpdateInput updates, int[] setSlotByColumn, Schema userSchema)
    {
        var opener = Opener();
        var profile = DeltaReader.GetTxnDmlProfile(opener, path);
        EnsureBufferedDmlEligible(profile, "UPDATE", forUpdate: true);
        for (int c = 0; c < setSlotByColumn.Length; c++)
        {
            if (setSlotByColumn[c] >= 0)
            {
                DeltaReader.RefuseIdentitySet(profile.IdentityColumns, userSchema.FieldsList[c].Name);
            }
        }
        bool keepIdentity = profile.IdentityColumns.Count > 0;
        foreach (var rid in updates.RowByRid.Keys)
        {
            if ((TransientRowAddress.FileOrdinal(rid)) >= PendingOrdinalBase)
            {
                throw new System.NotSupportedException(
                    "delta: UPDATE of rows inserted in the same transaction is not supported yet — COMMIT "
                    + "the inserts first.");
            }
        }
        var pending = _txns.GetOrCreate(txnId).GetOrCreate(path);
        pending.PinnedVersion ??= profile.Version;

        var fields = userSchema.FieldsList;
        // Pending ALTER: the read-back batches carry only the COMMITTED columns — reconcile each to the
        // pending shape so the substitution loop's positional indexing aligns. (EW master's read-back
        // yields USER columns only; the rowid correlation key rides the rowIdsOut out-param.)
        Schema? readTarget = pending.PendingMetadata is not null ? userSchema : null;
        if (profile.CdfEnabled && pending.PendingMetadata is not null)
        {
            throw new System.NotSupportedException(
                "delta: DML on a Change-Data-Feed table cannot follow a buffered ALTER in the same "
                + "transaction — COMMIT the ALTER first.");
        }
        long matched = 0;
        // ── GROUPED FLUSH: the read-back streams, it is not accumulated ────────────────────────────────
        // Post-images used to pile up for the WHOLE statement before anything was written (~474 MB for a
        // 1M-row UPDATE, and the pre-images on top of that on a CDF table). Now a group's worth becomes data
        // files — and its CDF pair change files — as soon as it is big enough, and only the WrittenDataFile /
        // CdcFile actions park on the buffer. Still exactly ONE commit at flush.
        //
        // ⚠ FILE LAYOUT IS UNCHANGED BY CONSTRUCTION: WriteDataFilesAsync writes one parquet file per (input
        // batch × partition), so N read-back batches yield N data files however they are grouped.
        //
        // ⚠ THE ALL-OR-NOTHING ROW-ID RULE MUST BE DECIDED BEFORE READING, because a group is written before
        // the later groups' ids are known. TxnDmlProfile.AllFilesRowTracked answers it for free in the probe
        // this method already does — and it is trusted ONLY when the read-back's pinned version is the one it
        // describes, since a different version has a different file set. Where it cannot be established the
        // threshold is DISABLED and the statement buffers whole, exactly as it did before: a legacy table
        // (files predating row tracking) keeps its old behaviour rather than acquiring new semantics from a
        // memory fix.
        bool idsPreResolved = profile.MaterializeRowIds && profile.AllFilesRowTracked
                              && pending.PinnedVersion == profile.Version;
        long groupBytes = !profile.MaterializeRowIds || idsPreResolved
            ? DeltaReader.UpdateGroupBytes
            : long.MaxValue;

        var postGroup = new List<RecordBatch>();
        var preGroup = profile.CdfEnabled ? new List<RecordBatch>() : null;
        // Materialized row tracking (implied by row tracking — the table declares the materialized
        // columns): the post-image rows must carry their ORIGINAL stable ids in the declared
        // __delta_row_id column (identity preserved across the UPDATE — Spark's reference behavior).
        // Resolved BY THE READ-BACK per row: the source file's materialized value where present (a
        // compacted / CoW-rewritten source — the post-OPTIMIZE case) else baseRowId + position.
        List<long?>? idGroup = null;
        List<(long?[] Ids, long?[] Versions)>? srcTracking = null;
        if (profile.MaterializeRowIds)
        {
            idGroup = new List<long?>();
            srcTracking = new List<(long?[] Ids, long?[] Versions)>();
        }
        long groupAccum = 0;
        bool idsUnresolvable = false;
        bool wroteWithIds = false;
        // Null until the first flush decides it; false pins the whole statement to the batch park (the
        // verdict depends on table capabilities, not on the batches, so it cannot differ between groups).
        bool? eager = null;
        pending.BatchSchema ??= userSchema;

        void FlushGroup()
        {
            if (postGroup.Count == 0)
            {
                return;
            }
            // Every id resolvable => bake the originals; ANY unresolvable row (a pre-row-tracking source
            // file) => write the post-images WITHOUT materialized ids (fresh ids for the whole statement —
            // never a wrong or colliding id).
            // The seam's parameter is nullable per element (an entry it cannot derive is written as null, and
            // the reader then falls back to baseRowId + position for that row alone). We deliberately do NOT
            // use that: a partially-materialised statement would leave identity depending on which rows
            // happened to resolve, so the gate is all-or-nothing and the list handed over never has a null.
            List<long?>? stableIds = null;
            if (idGroup is not null && !idsUnresolvable)
            {
                stableIds = new List<long?>(idGroup);
                wroteWithIds = true;
            }
            else if (wroteWithIds)
            {
                // Unreachable unless AllFilesRowTracked lied about the pinned version's files. Loud, because
                // the alternative is a statement whose earlier rows kept their identity and whose later rows
                // silently did not.
                throw new System.InvalidOperationException(
                    "delta: buffered UPDATE hit an unresolvable row id after post-images had already been "
                    + "written with their original ids — the pinned snapshot's files disagree about row "
                    + "tracking.");
            }

            if (preGroup is not null)
            {
                // slice C2: eager CDC capture — pre-images (committed values, read back above) + the
                // post-images built from the SET substitution, exactly the autocommit merge-on-read pair.
                // Both go through the pair's HELD table and transaction, so a group costs no extra open.
                WriteCdcFiles(opener, path, pending, preGroup, "update_preimage");
                WriteCdcFiles(opener, path, pending, postGroup, "update_postimage");
            }
            // Eager post-image write (eager-write plan, slices A + C1): the post-image rows become a
            // parquet file NOW — the merge-on-read shape with a deferred commit — and only the
            // WrittenDataFile action parks on the buffer. Native_write AND codec catalogs both (the codec
            // writes via EW's own writer). The pending-FILES read overlay (ScanNative routing) serves
            // read-your-writes; ROLLBACK reclaims the bytes via DiscardDataFilesAsync. NOT NULL is
            // validated inside the helper (the flush only validates Batches).
            // ⚠ This OPENS THE TABLE per call, so grouping costs one extra _delta_log LIST per group. Cheap
            // next to the read-back it bounds, and removable: the pair already holds an open table
            // (EnsureHeldTableAsync) that this helper predates and could use instead.
            eager = TryEagerWriteBatches(opener, path, pending, postGroup, tableName,
                                         materializedRowIds: stableIds, keepIdentityValues: keepIdentity);
            if (eager == true)
            {
                foreach (var b in postGroup)
                {
                    b.Dispose();
                }
            }
            else if (keepIdentity)
            {
                // Parking would hand the post-images to engineered-wood's WriteAsync at COMMIT, which generates
                // NEW identity values for them — the rows would change identity. Refuse instead.
                throw new System.NotSupportedException(
                    "delta: UPDATE of an identity table cannot follow an ALTER TABLE in the same transaction — "
                    + "COMMIT the ALTER first.");
            }
            else if (stableIds is not null)
            {
                // A materialize post-image MUST carry its original ids — the batch-park flush path cannot
                // bake them, so an eager-write failure here is a hard error, not a fallback.
                throw new System.NotSupportedException(
                    "delta: UPDATE inside an explicit transaction on a materialized-row-tracking table "
                    + "could not write its post-images eagerly — run it in autocommit.");
            }
            else
            {
                // Parked, not written: memory is then unbounded for this table shape exactly as before.
                pending.Batches.AddRange(postGroup);
            }
            postGroup.Clear();
            preGroup?.Clear();
            idGroup?.Clear();
            groupAccum = 0;
            // Should be FLAT across groups. A climbing heap here means something is still retaining them —
            // and note the park branch above retains by design, so check `eager` before calling it a leak.
            MemoryProbe.Mark("delta buffered update: group flushed", matched);
        }

        // The rowids' ordinals are PINNED-version path-sort positions — read back AT that version so a
        // concurrent commuting append (which shifts the ordering) can never make us read the wrong files.
        // Both out-lists are drained per batch (their producer only ever appends, never reads them back), so
        // the rowids and source tracking do not accumulate across the statement either.
        var ridsPerBatch = new List<long[]>();
        foreach (var raw in DeltaReader.ReadRowsByRowIds(opener, path, updates.RowByRid.Keys, default,
                     atVersion: pending.PinnedVersion, sourceTrackingOut: srcTracking,
                     rowIdsOut: ridsPerBatch, nativeRead: _nativeRead))
        {
            var batch = readTarget is null ? raw : ReconcileBatch(raw, readTarget, CommittedToPending(pending));
            var rids = ridsPerBatch[ridsPerBatch.Count - 1];
            ridsPerBatch.Clear();
            var srcIds = srcTracking is { Count: > 0 } ? srcTracking[srcTracking.Count - 1].Ids : null;
            srcTracking?.Clear();
            preGroup?.Add(batch);
            var post = MergeSetValues(batch, rids, fields, setSlotByColumn, updates, userSchema);
            postGroup.Add(post);
            matched += batch.Length;
            groupAccum += DeltaReader.ApproxBatchBytes(batch) + DeltaReader.ApproxBatchBytes(post);
            for (int i = 0; i < batch.Length; i++)
            {
                // One entry per row of this batch by the seam's contract; the bounds check is the only guard
                // needed now that the ids arrive as a plain long[] rather than a nullable Arrow array.
                if (i < rids.Length)
                {
                    long rid = rids[i];
                    long ordinal = TransientRowAddress.FileOrdinal(rid);
                    if (!pending.DeletedByOrdinal.TryGetValue((int)ordinal, out var set))
                    {
                        set = new HashSet<long>();
                        pending.DeletedByOrdinal[(int)ordinal] = set;
                    }
                    set.Add(TransientRowAddress.Position(rid));
                    if (idGroup is not null)
                    {
                        long? id = srcIds is not null && i < srcIds.Length ? srcIds[i] : null;
                        if (id is null) { idsUnresolvable = true; }
                        idGroup.Add(id);
                    }
                }
            }
            // Once a group has parked rather than written, grouping buys nothing — keep accumulating so the
            // park path stays byte-identical to what it always did.
            if (groupAccum >= groupBytes && eager != false)
            {
                FlushGroup();
            }
        }
        FlushGroup();
        pending.Rows += matched;
        pending.HasUpdate = true;
        _log.LogInformation("delta txn {Txn} buffer update {Schema}.{Table}: rows={Rows} pinned=v{Pin}",
            txnId, schemaName, tableName, matched, pending.PinnedVersion);
        return matched;
    }

    // Eager CDC capture (slice C2): write the _change_data file(s) for a buffered statement NOW — the
    // rows are in hand exactly here — and park only the CdcFile actions (they fuse into the
    // transaction's single commit; ROLLBACK leaves them as invisible orphans). The plural
    // WriteChangeDataFilesAsync splits per partition (data-file convention), so partitioned CDF tables
    // work too.
    private void WriteCdcFiles(nint opener, string tablePath, DeltaTableBinding pending,
                               IEnumerable<RecordBatch> rows, string changeType)
        => WriteCdcFilesAsync(opener, tablePath, pending, rows, changeType).GetAwaiter().GetResult();

    private async Task WriteCdcFilesAsync(nint opener, string tablePath, DeltaTableBinding pending,
                               IEnumerable<RecordBatch> rows, string changeType)
    {
        // Cancel a slow buffered-statement CDC write on interrupt (opener fresh from the DML operator).
        using var interrupt = new InterruptScope(opener);
        var token = interrupt.Token;
        // rows may be a STREAMING source (the DELETE read-back) — one batch in flight; the table and the
        // transaction are obtained lazily on the first non-empty batch, so an empty statement still never
        // touches storage. This is where the hoist pays for itself: the table used to be OPENED AND DISPOSED
        // here, per buffered CDF statement, which cost one _delta_log LIST each time; now it is the pair's
        // held table.
        //
        // StageChangeDataAsync writes the _change_data parquet IMMEDIATELY (eager capture is unchanged — the
        // rows are in hand exactly here) and files the cdc actions into the transaction, replacing the parked
        // pending.PendingCdc list. Sharing the held table is safe even though it carries the native
        // data-file writer and this path used to pass DeltaWriter.Options(): CdfWriter.WriteAsync writes via
        // fs.CreateAsync and never consults _options.DataFileWriter, so change files are EW-codec written
        // either way.
        EngineeredWood.DeltaLake.Table.DeltaTransaction? txn = null;
        foreach (var b in rows)
        {
            if (b.Length == 0)
            {
                continue;
            }
            if (txn is null)
            {
                var table = await EnsureHeldTableAsync(opener, tablePath, pending, token).ConfigureAwait(false);
                pending.PinnedVersion ??= table.CurrentSnapshot.Version;
                var pinnedSnap = await ResolvePinnedSnapshotAsync(
                    table, pending.PinnedVersion.Value, token).ConfigureAwait(false);
                txn = EnsureHeldTxn(pending, table, pinnedSnap, PendingSerializable(pending, tablePath));
            }
            await txn.StageChangeDataAsync(VariantTransport.ToCanonical(b), changeType, token)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The snapshot a buffered transaction's work was computed against: deletion-vector positions are keyed by
    /// ITS path-sorted file ordinals and ALTERs are chained against ITS metadata. Resolved explicitly rather
    /// than taken from <c>CurrentSnapshot</c>, which a concurrent writer may have advanced — and against which
    /// the commit's validation would be vacuous.
    /// </summary>
    private static async Task<EngineeredWood.DeltaLake.Snapshot.Snapshot> ResolvePinnedSnapshotAsync(
        EngineeredWood.DeltaLake.Table.DeltaTable table, long pinned,
        System.Threading.CancellationToken token)
        => table.CurrentSnapshot.Version == pinned
            ? table.CurrentSnapshot
            : await table.GetSnapshotAtVersionAsync(pinned, token).ConfigureAwait(false);

    // Streams the read-back, disposing each source batch once the consumer has moved past it
    // (the finally runs when the consumer pulls the next item; enumerator disposal covers early
    // termination) — keeps a huge streaming read at one batch in flight.
    private static IEnumerable<RecordBatch> DisposeAfterUse(IEnumerable<RecordBatch> source)
    {
        foreach (var raw in source)
        {
            try
            {
                yield return raw;
            }
            finally
            {
                raw.Dispose();
            }
        }
    }

    // Eager-write plan, slice C1: write a statement's collected batches to data file(s) NOW (EW's codec
    // writer — or DuckDB's under native_write via the IDataFileWriter seam) and park only the
    // WrittenDataFile actions, so a codec-catalog transaction caps at ONE statement's memory (the
    // codec's own autocommit profile). Mid-transaction reads route through ScanNative once
    // pending.Files is non-empty — the same read_parquet path native_write-without-native_read
    // catalogs already use (and native_read validates broadly against codec-written files). Explicit
    // transactions only (autocommit keeps the byte-identical park-batches → DeltaWriter.Write shape).
    // Returns false (nothing written, batches untouched) for: a pending-created table (nothing on
    // storage to open) or identity/iceberg (no external-commit support). Materialized row tracking
    // catalogs eager-write like everyone: a FRESH append needs no physical __delta_row_id column —
    // readers derive ids from the commit-assigned baseRowId + position (the validated streamed-native
    // behavior, and what the flush's own WriteDataFilesAsync batch path already produces); the
    // materialized column is an override for rows whose ORIGINAL ids must survive a rewrite
    // (compaction / merge-on-read post-images), not a requirement for new rows.
    /// <param name="keepIdentityValues">The batches are UPDATE post-images: their identity values are the rows'
    /// existing ones and must be written as they are, not regenerated.</param>
    private bool TryEagerWriteBatches(nint opener, string tablePath, DeltaTableBinding pending,
                                      IReadOnlyList<RecordBatch> batches, string tableName,
                                      IReadOnlyList<long?>? materializedRowIds = null,
                                      bool keepIdentityValues = false)
        => TryEagerWriteBatchesAsync(opener, tablePath, pending, batches, tableName, materializedRowIds,
                                     keepIdentityValues)
            .GetAwaiter().GetResult();

    private async Task<bool> TryEagerWriteBatchesAsync(nint opener, string tablePath, DeltaTableBinding pending,
                                      IReadOnlyList<RecordBatch> batches, string tableName,
                                      IReadOnlyList<long?>? materializedRowIds, bool keepIdentityValues)
    {
        if (batches.Count == 0)
        {
            return false;
        }
        // Cancel a slow buffered-statement eager data-file write on interrupt (opener fresh from the DML operator).
        using var interrupt = new InterruptScope(opener);
        var token = interrupt.Token;
        // The (DuckDB txn, table) pair's HELD table, not a fresh open. This used to open — and dispose — its
        // own, i.e. one extra `_delta_log` LIST per eager write, which the grouped UPDATE turned into one per
        // GROUP (cheap locally, not on OneLake/S3, and the reason UpdateGroupBytes defaults to 64 MiB rather
        // than 16). Reusing the held table is only correct because EnsureHeldTableAsync now opens with the
        // SAME write spec this call site used to pass; before that fix the two differed in compression /
        // row-group size / bloom filters, so the swap would have silently dropped the user's write tuning
        // from the eager path instead of adding it to the held one.
        var table = await EnsureHeldTableAsync(opener, tablePath, pending, token).ConfigureAwait(false);
        {
            IReadOnlyList<RecordBatch> toWrite = batches;
            bool identity = false;
            if (!table.SupportsExternalDataFileCommit)
            {
                // Identity appends eager-write too: values are generated NOW from the pinned/chained
                // high-water mark (read-your-writes shows the REAL ids, which the batch park never
                // could) and the flush fuses the HWM metaData into the one commit. Concurrent identity
                // consumers abort via the rebase's metadata check (their commit carries metaData) —
                // Spark's own policy. Iceberg and pending-ALTER-on-identity stay on the batch park.
                if (table.IsIcebergCompat || !table.HasIdentityColumns
                    || pending.PendingMetadata is not null)
                {
                    return false;
                }
                identity = true;
                if (keepIdentityValues)
                {
                    // UPDATE post-images: the rows keep their identity values (an UPDATE of the identity column
                    // itself was refused), so nothing is generated and no high-water mark moves.
                    pending.IdentityValuesKept = true;
                }
                else
                {
                    var (gen, marks) = table.GenerateIdentityValues(batches,
                        pending.PendingIdentityHwm.Count > 0 ? pending.PendingIdentityHwm : null);
                    toWrite = gen;
                    foreach (var kv in marks)
                    {
                        pending.PendingIdentityHwm[kv.Key] = kv.Value;
                    }
                }
                pending.PinnedVersion ??= table.CurrentSnapshot.Version; // the flush's rebase base
            }
            DeltaNullability.ValidateBatches(toWrite,
                pending.PendingDeltaSchema ?? table.CurrentSnapshot.Schema, tableName);
            pending.Files.AddRange(await table.WriteDataFilesAsync(
                    VariantTransport.ToCanonical(toWrite), token,
                    schemaOverride: pending.PendingDeltaSchema,
                    identityValuesPreGenerated: identity,
                    materializedRowIds: materializedRowIds)
                .ConfigureAwait(false));
            return true;
        }
        // No dispose: the held table belongs to the buffer entry and is released with it (commit, rollback,
        // or any other exit from the pair's life) — disposing it here would pull the table out from under the
        // held transaction and every later statement of this DuckDB transaction.
    }

    // COMMIT flush for a transaction-CREATED table: nothing touched the _delta_log before now. Uses
    // today's autocommit CTAS commit shape (v0 CREATE TABLE + ONE WRITE for all buffered rows; single-
    // commit CTAS = an engineered-wood follow-up). A concurrent same-name create conflict-aborts (commit
    // 0's put-if-absent is the arbiter — the pre-check just gives the clear error).
    // COMMIT flush for a transaction with buffered DML: validate the pinned base version (conflict-ABORT —
    // first-committer-wins snapshot isolation), write the buffered batches as data files (no commit), compute
    // the deletion-vector actions, and commit EVERYTHING as one atomic Delta commit. No retry — the DV
    // positions are snapshot-coupled.
    private void FlushDmlTransaction(nint opener, string tablePath, long txnId,
                                     DeltaTableBinding pending)
        => FlushDmlTransactionAsync(opener, tablePath, txnId, pending).GetAwaiter().GetResult();

    private async Task FlushDmlTransactionAsync(nint opener, string tablePath, long txnId,
                                     DeltaTableBinding pending)
    {
        // Cancel the DML-commit phase on interrupt (a slow buffered write over OneLake/S3, or a spinning
        // OCC/rebase retry loop against a busy concurrent writer). SAFE: a cancel before the log commit lands
        // leaves invisible orphan files (VACUUM reclaims), i.e. degrades to rollback; a cancel is not a
        // DeltaConflictException so it breaks OUT of the retry loop rather than being swallowed as a conflict.
        // Opener fresh from CommitTransaction. See docs/cancellation.md.
        using var interrupt = new InterruptScope(opener);
        var token = interrupt.Token;
        // The high-water mark of a whole explicit transaction: everything every statement parked is still
        // held here. pending.Batches is the term to watch — the eager-write paths leave only ACTIONS behind,
        // so a large heap at this mark means some statement fell back to parking its batches.
        MemoryProbe.Mark("delta flush: begin", pending.Rows);
        // Effective isolation = the TABLE's delta.isolationLevel property (cached on the buffer), NOT the
        // catalog-wide flag — so our OCC check + row-level relaxation conform to the guarantee the table
        // advertises, uniform with Spark. Absent property => WriteSerializable (Spark's default).
        bool tableSer = PendingSerializable(pending, tablePath);
        // The table is now owned by the BUFFER ENTRY, not by this method's scope (hoist slice 1a) — so it is
        // NOT disposed in a finally here; CommitTransaction's per-table finally does it, which is also what
        // preserves the abort-on-exception this method used to get from `await using`.
        var table = await EnsureHeldTableAsync(opener, tablePath, pending, token).ConfigureAwait(false);
        // The bare block is what used to be `try { … } finally { table.DisposeAsync(); }`. Kept as a block
        // ON PURPOSE: removing it would re-indent ~200 lines and bury a 6-line behavioural change in an
        // unreviewable diff. It carries no semantics and can be flattened in a later cosmetic pass.
        {
            long pinned = pending.PinnedVersion!.Value;
            // The transaction's changes were computed against the PINNED snapshot: DV positions are keyed
            // by ITS path-sorted file ordinals, ALTERs chained against ITS metadata. Resolve it explicitly
            // (a concurrent writer may have advanced the table) — the rebase check below decides whether
            // committing on top of the newer snapshot is safe.
            var pinnedSnap = await ResolvePinnedSnapshotAsync(table, pinned, token).ConfigureAwait(false);
            var files = new List<EngineeredWood.DeltaLake.Table.WrittenDataFile>(pending.Files);
            if (pending.Batches.Count > 0)
            {
                DeltaNullability.ValidateBatches(pending.Batches,
                    pending.PendingDeltaSchema ?? pinnedSnap.Schema,
                    tablePath.Substring(tablePath.LastIndexOf('/') + 1));
                files.AddRange(await table.WriteDataFilesAsync(
                        VariantTransport.ToCanonical(pending.Batches), token,
                        schemaOverride: pending.PendingDeltaSchema)
                    .ConfigureAwait(false));
            }
            // Split the delete set: committed-file rows are handed to EW keyed BY PATH — the transient
            // rowid's file ordinal is OUR encoding, so WE own the decode, and PlanFiles is the ONE
            // ordinal->path dictionary, the same planner that minted those ordinals for the reader. That
            // also makes a rowid that does not resolve a loud error here instead of a delete EW silently
            // drops. Pending-file ordinals (0x780000+idx, this transaction's own eager files) stay INDEX
            // keyed: those files are not in any snapshot, so no path can name them — they become inline DVs
            // BORN ON their adds at commit, and their rows never reach a committed version.
            var deletes = new Dictionary<string, IReadOnlyCollection<long>>(
                pending.DeletedByOrdinal.Count, StringComparer.Ordinal);
            Dictionary<int, IReadOnlyCollection<long>>? pendingFileDeletes = null;
            long pendingRowsDeleted = 0;
            Dictionary<int, string>? pinnedPaths = null;
            foreach (var kv in pending.DeletedByOrdinal)
            {
                if (kv.Key >= PendingFileOrdinalBase)
                {
                    pendingFileDeletes ??= new Dictionary<int, IReadOnlyCollection<long>>();
                    pendingFileDeletes[kv.Key - (int)PendingFileOrdinalBase] = kv.Value;
                    pendingRowsDeleted += kv.Value.Count;
                }
                else
                {
                    pinnedPaths ??= PathsByOrdinal(table, pinnedSnap);
                    if (!pinnedPaths.TryGetValue(kv.Key, out var delPath))
                    {
                        throw new System.InvalidOperationException(
                            $"delta buffered DML on '{tablePath}': row-id file ordinal {kv.Key} does not name "
                            + $"an active file of the transaction's pinned version {pinned} "
                            + $"({pinnedPaths.Count} active) — the row identifiers were captured against a "
                            + "different snapshot.");
                    }
                    deletes[delPath] = kv.Value;
                }
            }
            // The transaction is pinned to OUR snapshot, not the table's current one: the DV positions above
            // are keyed by the pinned version's file ordinals and the ALTERs below are chained against its
            // metadata, and what the commit has to be validated against is every commit that landed SINCE
            // that version. From CurrentSnapshot that set would be empty and the validation vacuous.
            //
            // `await using`: a flush that does NOT commit takes back what EW's own writers put on storage
            // during it. MEASURED: a buffered DELETE whose commit is then refused left a
            // `deletion_vector_*.bin` behind — StageRowDeletesAsync writes the vector at STAGING time, so it
            // is on disk before the precondition is judged. Our own eagerly-written DATA files are NOT
            // affected and must not be: they are written before this transaction exists and EW's provenance
            // rule never collects a host-written file, so "rollback leaves invisible orphans for VACUUM"
            // still describes them exactly.
            // ⚠ Safe only from EW #49 onward. #46 introduced the ledger, but CommitOccAsync refreshed the
            // snapshot AFTER the commit json was durable and inside the same try, so a commit that LANDED
            // and then threw still named its live files — disposal would have deleted committed data. #49
            // empties the ledger the instant WriteCommitAsync returns. Do not backport this line.
            // Disposal order: declared inside the try, so it runs BEFORE the finally disposes the table —
            // the cleanup needs the table's filesystem. (EW deliberately tolerates the reverse order too.)
            // Created HERE, at exactly the point the `await using` used to be. Moving it earlier LOOKS free —
            // StartTransaction(pinnedSnap, isolation) is only `new DeltaTransaction(this, snapshot, level)`,
            // it registers nothing on the table and installs no ambient state, and both arguments are already
            // resolved above — but "looks free" is not "is free", and slice 1a's whole claim is byte-identity.
            // Moving it is slice 1b's business, with its own gate.
            //
            // ⚠ Do NOT expect the hoist to reclaim our eagerly-written data files on abort. EW's abort ledger
            // is passed EXPLICITLY (`written:`, as StageChangeDataAsync does) and WriteDataFilesAsync has no
            // such parameter, so a live transaction never collects a file written straight through the table.
            // That is exactly why DiscardDataFilesAsync is a separate verb and why RollbackTransaction calls
            // it independently: reclaiming OUR files stays OUR job at every slice.
            var txn = EnsureHeldTxn(pending, table, pinnedSnap, tableSer);

            // Appends. identityValuesPreGenerated: our eager identity path already put the values in the
            // files, which is what lets an identity table accept externally written ones at all.
            // deletedPositionsByFileIndex: rows this transaction inserted and then deleted — the add is born
            // with an inline DV, so they never reach a committed version.
            if (files.Count > 0)
            {
                // EW keys bornDeleted BY PATH now, so translate our pending-file INDEX here — where `files`
                // exists — rather than keeping an index-keyed surface alive. An index that names no file in
                // this call is a loud error: it would otherwise silently un-delete rows the statement
                // deleted, which reads as data appearing from nowhere.
                RowSelection? bornDeleted = null;
                if (pendingFileDeletes is not null)
                {
                    var byPath = new Dictionary<string, IReadOnlyCollection<long>>(
                        pendingFileDeletes.Count, StringComparer.Ordinal);
                    foreach (var kv in pendingFileDeletes)
                    {
                        if (kv.Key < 0 || kv.Key >= files.Count)
                        {
                            throw new System.InvalidOperationException(
                                $"delta flush: pending-file index {kv.Key} names no file of this commit "
                                + $"({files.Count} written) — the born-deleted rows cannot be placed.");
                        }
                        byPath[files[kv.Key].RelativePath] = kv.Value;
                    }
                    bornDeleted = RowSelection.ByPath(byPath);
                }
                // changeDataStagedByCaller: on a Change Data Feed table every buffered statement staged its own
                // change rows at statement time (WriteCdcFilesAsync), so engineered-wood must not write them again
                // at commit — since EW #530 it fills in any staged operation not declared covered, which would put
                // each row in the feed TWICE.
                await txn.StageDataFilesAsync(files, bornDeleted,
                        identityValuesPreGenerated: pending.PendingIdentityHwm.Count > 0
                                                    || pending.IdentityValuesKept,
                        changeDataStagedByCaller: true,
                        cancellationToken: token)
                    .ConfigureAwait(false);
            }

            // Committed-file deletes. Staging (rather than computing the actions ourselves) is what hands the
            // commit loop the per-file row edits it needs to reconcile row-by-row against a concurrent delete
            // of DIFFERENT rows, and to relocate ours by stable id across a concurrent rewrite.
            long rowsDeleted = pendingRowsDeleted;
            if (deletes.Count > 0)
            {
                // Without deletion vectors the touched files are rewritten instead (copy-on-write): plain
                // remove + add, so a reader without vector support — SQL Server's Delta reader among them —
                // still reads the table.
                var deleteMode = EngineeredWood.DeltaLake.DeletionVectors.DeletionVectorConfig.IsEnabled(
                        pinnedSnap.Metadata.Configuration)
                    ? RowDeleteMode.DeletionVector
                    : RowDeleteMode.CopyOnWrite;
                // Covered by our own change rows, like the appends above (and for copy-on-write this also keeps EW
                // from writing a delete change file per rewritten file).
                rowsDeleted += await txn.StageRowDeletesAsync(RowSelection.ByPath(deletes), deleteMode, token,
                        changeDataStagedByCaller: true)
                    .ConfigureAwait(false);
            }
            // The buffered schema change (metaData + merged protocol upgrade) joins the SAME commit.
            // Eagerly-generated identity high-water marks compose INTO that metaData action (a commit
            // must not carry two metaData actions) — or form their own when there is no buffered ALTER.
            var baseExtra = new List<EngineeredWood.DeltaLake.Actions.DeltaAction>();
            if (pending.PendingProtocol is { } proto)
            {
                baseExtra.Add(proto);
            }
            var metaAction = pending.PendingMetadata;
            if (pending.PendingIdentityHwm.Count > 0)
            {
                metaAction = table.BuildIdentityMetadataAction(pending.PendingIdentityHwm, metaAction);
            }
            if (metaAction is { } meta)
            {
                baseExtra.Add(meta);
            }
            // slice C2 + hoist 1b: the eagerly-written _change_data files are ALREADY in this transaction —
            // WriteCdcFilesAsync staged them at statement time via StageChangeDataAsync, so there is no
            // parked list to append here. (cdc actions carry DataChange=false — concurrent readers'
            // dataChange checks ignore them; rebase safety: if the rebase passes, delete-delete/deleteRead
            // already guaranteed our touched files are unchanged, so the captured CDC content stays exact.)
            if (baseExtra.Count > 0)
            {
                txn.StageActions(baseExtra);
            }
            // Application-transaction versions (idempotent appends): staged as a PAIR (version, expected
            // previous) rather than as a hand-built `txn` action, because the compare-and-set has to be
            // re-validated on every commit attempt. A twin producer running the same batch takes our version;
            // the retry's read-set check then passes — a concurrent append invalidates nothing we read — so
            // without the guard inside the loop the batch would commit a SECOND time.
            foreach (var kv in pending.AppTxnVersions)
            {
                // BEHAVIOUR-PRESERVING mapping onto EW's precondition union. Our documented contract for
                // delta.set_transaction_version is "no expected version" == "this producer must
                // have recorded NOTHING yet" — which is Absent, NOT the union's None. Getting that wrong is
                // silent and costly: None writes UNCONDITIONALLY, so a replayed first batch would commit a
                // second time and rewrite the recorded version with the same value, leaving nothing in the
                // table to say it happened. (NotApplied — Delta-Spark's monotonic rule — is a plausible
                // third mode to expose later, but it is a CONTRACT change and does not belong in a bump.)
                txn.RequireAppTransaction(kv.Key, kv.Value.Version,
                    kv.Value.Expected is { } expected
                        ? EngineeredWood.DeltaLake.Table.AppTransactionPrecondition.Exactly(expected)
                        : EngineeredWood.DeltaLake.Table.AppTransactionPrecondition.Absent);
            }
            int kinds = (pending.HasAppend ? 1 : 0) + (pending.HasDelete ? 1 : 0) + (pending.HasUpdate ? 1 : 0)
                        + (pending.HasAlter ? 1 : 0);
            string operation = kinds > 1 ? "TRANSACTION"
                : pending.HasUpdate ? "UPDATE"
                : pending.HasDelete ? "DELETE"
                : pending.HasAlter
                    ? (pending.AlterOps.Count == 1 ? pending.AlterOps.First() : "ALTER TABLE")
                    : "WRITE";
            txn.Operation = operation;

            // Read set: the predicates our in-transaction scans pushed (or a whole-table flag when nothing
            // pushed). The commit loop uses them for the concurrentAppend check — under serializable always,
            // under write_serializable only from non-blind-append commits.
            foreach (var pred in pending.ReadPredicates)
            {
                txn.DeclareRead(pred);
            }
            // ⚠ THE WHOLE-TABLE READ DECLARATION IS WITHHELD FOR A ROW-LEVEL DML AT WRITE_SERIALIZABLE, and
            // this replaces a 66-line engineered-wood patch (`ExemptRowLevelFromWholeTableRead`, across
            // DeltaTransaction and DeltaTable) that is GONE as of the 0.3.0 bump. Same behaviour, no
            // divergence — and the patch turns out to have been in the wrong place all along.
            //
            // The patch made the LIBRARY ignore a declaration we had just made. But whether our whole-table
            // flag is a real read dependency or a scan artefact is OUR knowledge, not EW's — which is exactly
            // the objection upstream raised when it declined the feature ("a library must not decide on a
            // host's behalf that it read less than it declared"). Upstream was right. Withholding a
            // declaration we do not mean needs no patch at all; asking EW to disbelieve one does.
            //
            // WHY IT MATTERS: a row-level DELETE/UPDATE whose predicate does not push (`WHERE id % 100 = 2`)
            // would otherwise declare the whole table, and under write_serializable that meets a concurrent
            // dataChange=true remove of a file this transaction never touched — aborting a statement whose
            // rows are disjoint, which is the composition the row-level path exists to allow. The row-level
            // write validation has already proven no row being removed was disturbed. Predicates staged via
            // DeclareRead are KEPT regardless: a declared predicate IS a real read dependency, and dropping
            // it would admit a concurrent append into a range that was read.
            //
            // THE GATE IS EW's OWN, REPRODUCED: `exempt && rowLevel && isolationLevel != Serializable`.
            // `deletes.Count > 0` is `rowLevel` (it is what stages the DV edits above), and `!tableSer` is
            // the level. Serializable keeps the full read set — making commit order the logical order is the
            // whole point of that level — so the isolation default flip does not silently widen this.
            //
            // ⚠ STILL OVER-BROAD, unchanged from the patch and now visible where it can be fixed:
            // `ReadWholeTable` is set by ANY unfiltered scan, so `BEGIN; SELECT avg(x) FROM t; DELETE FROM t
            // WHERE x > 42; COMMIT;` is covered although the row-level validation only covers the REMOVED
            // rows. Fixing it needs PROVENANCE on the flag (a DML's own scan vs an arbitrary SELECT), which
            // the buffer does not carry today. That is a behaviour change with its own test, and it now
            // belongs to code we own rather than to a patch on someone else's library.
            bool rowLevelDml = deletes.Count > 0;
            if (pending.ReadWholeTable && !(rowLevelDml && !tableSer))
            {
                txn.DeclareWholeTableRead();
            }

            // ONE call replaces what used to be a hand-rolled OCC loop here: conflict-check the read set
            // against every commit landed since the pin, rebase the deletion-vector pairs onto the latest
            // snapshot (re-unioning a concurrent delete of DIFFERENT rows, relocating ours by stable id
            // across a concurrent rewrite), re-derive row-id high-water marks, retry on a lost race, and
            // re-check the idempotent-producer versions on each attempt. Those invariants — re-rebase from
            // the ORIGINAL staged actions, never from a prior attempt's — are engineered-wood's to keep now.
            try
            {
                long v = await txn.CommitAsync(token).ConfigureAwait(false);
                _log.LogInformation(
                    "delta txn {Txn} commit {Path}: v{Version} op={Op} (files={Files}, rows+={Rows}, rows-={Deleted})",
                    txnId, tablePath, v, operation, files.Count, pending.Rows, rowsDeleted);
            }
            catch (EngineeredWood.DeltaLake.Table.AppTransactionPreconditionException ex)
            {
                // The idempotent-producer CAS refused: this batch is already in the table. Reported in OUR
                // documented vocabulary (delta.set_transaction_version's contract) with EW's
                // explanation kept, because the two say different useful things — ours names the mechanism
                // the user invoked, EW's says why retrying is the wrong response. Identified by TYPE, not by
                // message text: a string match here would relabel unrelated commit failures.
                throw new System.InvalidOperationException(
                    $"transaction version conflict on '{tablePath}' for app '{ex.AppId}': {ex.Message}");
            }
            catch (EngineeredWood.DeltaLake.DeltaConflictException ex)
            {
                throw new System.InvalidOperationException(
                    $"delta transaction conflict on '{tablePath}': the table moved from version {pinned} "
                    + $"while the transaction was open and the concurrent changes do not commute "
                    + $"({ex.Message}) — the transaction is rolled back; retry it.");
            }
        }
    }

    /// <summary>
    /// Opens this (DuckDB txn, table) pair's <see cref="EngineeredWood.DeltaLake.Table.DeltaTable"/> once and
    /// parks it on the buffer entry (hoist slice 1a). Idempotent: a second call returns the held one.
    /// </summary>
    private async Task<EngineeredWood.DeltaLake.Table.DeltaTable> EnsureHeldTableAsync(
        nint opener, string tablePath, DeltaTableBinding pending,
        System.Threading.CancellationToken token)
    {
        if (pending.HeldTable is { } held)
        {
            return held;
        }
        var fs = TableFileSystems.Create(opener, tablePath);
        // ⚠ THE WRITE SPEC IS LOAD-BEARING HERE AND USED TO BE OMITTED, which made every file this table
        // writes — the CDF change files, and the parked batches the flush writes — silently ignore the user's
        // `delta_write_options` (compression / row_group_size / bloom_filter_columns) and fall back to
        // snappy / 122880 / none. MEASURED on the codec engine with compression 'zstd': the CTAS data files
        // came out ZSTD and the change files SNAPPY, in the same table.
        var spec = ResolveWriteSpec(null, null, tablePath);
        // ⚠ AND IT MUST REACH **BOTH** WRITERS — passing it only to DeltaWriter.Options below fixes the CODEC
        // engine and leaves the DEFAULT one broken, which is exactly how it shipped. `Options` configures
        // engineered-wood's ParquetWriteOptions; under `native_write` the bytes are written by DuckDB's COPY
        // through NativeParquetDataFileWriter, which never consults them and takes the spec HERE.
        // MEASURED, identity table (the one shape whose batches are still written by the FLUSH), buffered
        // INSERT under compression 'zstd': codec ZSTD, native SNAPPY. The comment above says "measured on the
        // codec engine" — the earlier fix was verified on the engine where half of it was sufficient.
        //
        // ⚠ THIS IS THE FOURTH SITE OF ONE DEFECT. The 2026-08-07 pass found it, wrote up "threading the spec
        // into the EW open was necessary and NOT sufficient", and fixed the three DeltaReader constructions —
        // this one was not in that sweep. When a fix is "add the argument the constructor already accepts",
        // grep every construction of it, not the ones the bug was reported against:
        //   grep -rn "new NativeParquetDataFileWriter(" dotnet/
        var dataFileWriter = _nativeWrite && NativeParquetDataFileWriter.Available
            ? new NativeParquetDataFileWriter(tablePath, spec)
            : null;
        pending.HeldTable = await EngineeredWood.DeltaLake.Table.DeltaTable
            .OpenAsync(fs, DeltaWriter.Options(spec, dataFileWriter, fs: fs), token)
            .ConfigureAwait(false);
        if (dataFileWriter is not null)
        {
            dataFileWriter.ShredVariants = NativeParquetDataFileWriter.AllowsShredding(pending.HeldTable);
        }
        return pending.HeldTable;
    }

    /// <summary>
    /// Starts this (DuckDB txn, table) pair's EW transaction once and parks it on the buffer entry
    /// (hoist slice 1a). Idempotent. The isolation and base snapshot are fixed at the FIRST call, which is
    /// the point of the hoist: every later statement stages into the same transaction against the same base.
    /// </summary>
    private static EngineeredWood.DeltaLake.Table.DeltaTransaction EnsureHeldTxn(
        DeltaTableBinding pending, EngineeredWood.DeltaLake.Table.DeltaTable table,
        EngineeredWood.DeltaLake.Snapshot.Snapshot pinnedSnap, bool tableSer)
        // ⚠⚠ NULL, NOT WriteSerializable, AND THAT IS A CORRECTNESS CHOICE SINCE EW 987a0ce. The table's
        // delta.isolationLevel is a DEMAND ON EVERY WRITER: a caller may ask for a STRONGER level, and a
        // weaker one is now refused with ArgumentException (deterministically, before the contention check,
        // so it cannot read as intermittent). Passing an explicit WriteSerializable therefore stakes the
        // write on OUR parser agreeing with EW's about what the table declares — and a disagreement (an
        // unusual key casing, a spelling one side strips and the other does not) would fail every write to
        // that table. Null delegates the question to EW, which reads the property itself.
        // ⚠ Asking for Serializable stays safe by construction: the table can only demand WriteSerializable
        // or Serializable, so Serializable is never the weaker request. That is the ATTACH-level
        // `isolation_level 'serializable'` raising an undeclared table, which null alone would not do.
        => pending.HeldTxn ??= table.StartTransaction(
            pinnedSnap, tableSer ? EngineeredWood.DeltaLake.IsolationLevel.Serializable : null);

    /// <summary>
    /// Disposes the buffer entry's held EW transaction and table, <b>transaction first</b> — its cleanup needs
    /// the table's filesystem. Runs on EVERY exit from a (DuckDB txn, table)'s life: commit, rollback, and an
    /// exception out of the flush.
    ///
    /// <para>Disposing the transaction is what ABORTS it, which is the reclamation the flush used to get from
    /// <c>await using</c>: a flush that does not commit takes back what EW's own writers staged during it —
    /// measured, a buffered DELETE whose commit is refused otherwise leaves a <c>deletion_vector_*.bin</c>,
    /// because <c>StageRowDeletesAsync</c> writes the vector at STAGING time, before the precondition is
    /// judged. After a SUCCESSFUL commit the abort is a no-op (EW #49 empties the ledger the instant the
    /// commit json is durable) — which is also why this is only safe from #49 onward.</para>
    ///
    /// <para><b>Never throws.</b> This runs in a finally, on the path where the caller may already be
    /// carrying the user's real error; a cleanup failure must not replace it.</para>
    /// </summary>
    // (DisposeHeld moved to DeltaTxnBuffer in slice 4b — DeltaTransaction.Complete needs it too.)

    // ---- still unsupported in this slice ----
    private static NotSupportedException Unsupported(string what) =>
        new($"delta provider: {what} not supported yet.");

    /// <summary>DROP TABLE = recursively delete the table's <c>&lt;root&gt;/&lt;table&gt;/</c> folder (its _delta_log
    /// + all data files). OneLake goes through the <b>DFS endpoint directly</b>
    /// (<see cref="FabricLakehouse.DeleteDirectory"/>) — DuckDB's azure FileSystem has no RemoveDirectory; local/S3
    /// use the host's recursive directory-delete callback. Idempotent (no error if missing), so
    /// <paramref name="ifExists"/> is satisfied either way.</summary>
    public void DropTable(IReadOnlyList<string> schemaPath, string tableName, bool ifExists)
    {
        // The LEAF of the path, for the log lines and the messages below — the DIRECTORY is resolved
        // from the whole path by TablePath, which is the only place the difference matters.
        var schemaName = SchemaLeaf(schemaPath);
        InvalidateReadCache();
        _tableConfigCache.TryRemove(TablePath(schemaPath, tableName), out _);
        ForgetSnapshot(TablePath(schemaPath, tableName));
        long dropTxn = AmbientTransaction.Current;
        // CREATE + DROP inside one transaction still CANCELS OUT for the buffer — but the table IS on storage
        // now (hoist slice 5), so unlike before, the real drop below must actually run. Discard this
        // transaction's buffered work for it (that work targeted a table that is going away; its eagerly
        // written files live inside the folder the drop removes) and clear the ownership mark so ROLLBACK does
        // not try to drop it a second time.
        //
        // ⚠ THE ORDER AND THE CONDITION ARE BOTH LOAD-BEARING, and getting either wrong is silent. A first
        // version removed the entry UNCONDITIONALLY and BEFORE the guard, which made
        // `BEGIN; DELETE …; DROP TABLE …;` SUCCEED — the guard found nothing left to complain about. Caught by
        // verify_delta_catalog_transactions:339, which exists for exactly that shape.
        if (TryTxn(dropTxn)?.Get(TablePath(schemaPath, tableName)) is { CreatedInTxn: true } created)
        {
            DeltaTxnBuffer.DisposeHeld(created);
            DeltaTxnBuffer.DisposeBatches(created);
            TryTxn(dropTxn)?.RemoveTable(TablePath(schemaPath, tableName));
        }
        ThrowIfPendingAppends(TablePath(schemaPath, tableName), "DROP TABLE");
        _log.LogInformation("delta drop table {Schema}.{Table} (adls={Adls})",
            schemaName, tableName, UseAdlsDirectoryOps);
        // Any credentialed abfss:// root (OneLake included) takes the DFS-native recursive delete: DuckDB's
        // azure FileSystem implements no RemoveDirectory at all, so the host-FS path below cannot serve it.
        RemoveTableFolder(TablePath(schemaPath, tableName));
    }

    // The backend-specific recursive delete of a table folder, SHARED by DROP TABLE and by the rollback of a
    // table this transaction created (hoist slice 5). Extracted rather than duplicated because two of the
    // three branches are the ones that matter remotely: without them a rolled-back created table would fail
    // to drop on precisely OneLake/abfss (DuckDB's azure FileSystem implements no RemoveDirectory at all) and
    // on S3 (httpfs' RemoveDirectory re-lists keys WITHOUT the scheme prefix and fails its own per-file
    // remove). A hand-rolled HostFs.RemoveDir in the rollback path would have "worked" on a local root and
    // left an orphan table on every remote one.
    private void RemoveTableFolder(string path)
    {
        if (UseAdlsDirectoryOps)
        {
            FabricLakehouse.DeleteDirectory(path, _adlsCredential);
            return;
        }
        if (!HostFs.CanRemoveDir)
        {
            throw Unsupported("DROP TABLE (host does not provide a recursive directory-delete callback)");
        }
        try
        {
            HostFs.RemoveDir(Opener(), path);
        }
        catch (System.Exception ex)
        {
            // Fall back to a provider-side recursive delete: glob every object under the table prefix and
            // remove them file-by-file (object-store directories are implicit, and RemoveFile IS implemented
            // for s3).
            _log.LogInformation("delta drop {Path}: RemoveDirectory failed ({Err}) — per-file fallback",
                path, ex.Message);
            RemoveDirByFiles(path);
        }
    }

    // Recursive object-store delete without RemoveDirectory: remove every globbed object under the
    // prefix, then the zero-byte directory-marker keys CreateDirectory may have left (best-effort).
    private void RemoveDirByFiles(string dir)
    {
        var opener = Opener();
        var json = HostFs.Glob(opener, dir + "/**");
        using (var doc = JsonDocument.Parse(json))
        {
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var path = el.GetProperty("path").GetString();
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }
                try
                {
                    HostFs.Remove(opener, path);
                }
                catch
                {
                    // best-effort per object (a marker key or an already-deleted object)
                }
            }
        }
        try { HostFs.Remove(opener, dir + "/_delta_log/"); } catch { }
        try { HostFs.Remove(opener, dir + "/"); } catch { }
    }

    /// <summary>DELETE = rowid-based via Delta row tracking: <paramref name="keys"/> is a stream whose single
    /// <c>_metadata.row_id</c> Int64 column holds the stable ids of the rows to delete (DuckDB's scan produced
    /// them, applying the WHERE). Collected and applied via deletion vectors (<see cref="DeltaReader.DeleteByRowIds"/>).</summary>
    // Drains a rowid stream (a single Int64 _metadata.row_id column) to a list. The stream consumption is
    // the sole async step of ExecuteDelete, isolated here so the delete's txn/DV branching stays synchronous.
    private static List<long> CollectRowIds(IArrowArrayStream keys)
        => CollectRowIdsAsync(keys).GetAwaiter().GetResult();

    private static async Task<List<long>> CollectRowIdsAsync(IArrowArrayStream keys)
    {
        var ids = new List<long>();
        using (keys)
        {
            RecordBatch? batch;
            while ((batch = await keys.ReadNextRecordBatchAsync().ConfigureAwait(false)) is not null)
            {
                using (batch)
                {
                    if (batch.Length == 0)
                    {
                        continue;
                    }
                    // The keys batch has exactly the rowid column(s); a virtual rowid is the single Int64
                    // _metadata.row_id (column 0).
                    if (batch.Column(0) is Int64Array idArray)
                    {
                        for (int i = 0; i < idArray.Length; i++)
                        {
                            if (idArray.GetValue(i) is { } id)
                            {
                                ids.Add(id);
                            }
                        }
                    }
                }
            }
        }
        return ids;
    }

    /// <summary>
    /// Whether a DELETE on <paramref name="path"/> may skip the rowid scan, and which columns its predicate may
    /// name (null = any). Asked ONCE per catalog entry, when the first DELETE against it is planned.
    /// </summary>
    /// <remarks>
    /// <para>engineered-wood decides a file WITHOUT READING IT in two cases: a predicate over partition columns
    /// alone (every row of a file shares the file's partition values), and — with
    /// <c>delete_trusts_statistics</c> — a file whose statistics prove every row matches. A file it cannot
    /// decide it reads with its own parquet reader, every column, where the rowid path reads natively and only
    /// the predicate's columns. So the shortcut is offered exactly where it can win:</para>
    /// <list type="bullet">
    /// <item>partition columns only, on any table — whole files, no statistics trusted;</item>
    /// <item>any column, only under the opt-in and only with deletion vectors (without them a partially matching
    /// file cannot be deleted from at all, and engineered-wood refuses);</item>
    /// <item>never with the change data feed on: the feed needs the deleted rows, so every file is read anyway.</item>
    /// </list>
    /// <para>⚠ Cached for the entry's life, so the shape is the one at the first DELETE; a later
    /// <c>ALTER</c> rebuilds the entry, a property change through <c>set_tblproperties</c> is picked up on the
    /// next refresh. A stale answer cannot widen what is deleted — it only picks the path.</para>
    /// </remarks>
    internal (bool Supported, IReadOnlyList<string>? Columns) DescribeDeleteShortcut(string path, TableAt? at)
    {
        if (at is not null)
        {
            return (false, null); // a time-travel reference is not a DML target
        }
        DeltaReader.DeleteShape shape;
        try
        {
            shape = DeltaReader.GetDeleteShape(Opener(), path);
        }
        catch (Exception ex)
        {
            // Unknown is not "supported": the rowid path is always correct.
            _log.LogDebug(ex, "delta delete shortcut {Path}: shape unknown, rowid path", path);
            return (false, null);
        }
        if (EngineeredWood.DeltaLake.ChangeDataFeed.CdfConfig.IsEnabled(shape.Config))
        {
            return (false, null);
        }
        if (_deleteTrustsStatistics && DeltaReader.IsDeletionVectorsEnabled(shape.Config))
        {
            return (true, null);
        }
        return shape.PartitionColumns.Count > 0 ? (true, shape.PartitionColumns) : (false, null);
    }

    /// <summary>
    /// DELETE … WHERE as ONE engineered-wood predicate delete (ABI v93 <c>table_dml_where</c>), with no rowid
    /// scan. The host sends it only in autocommit and only with a predicate its strict serializer rendered
    /// exactly over the columns <see cref="DescribeDeleteShortcut"/> allowed; the predicate is rebuilt
    /// EXACTLY (<see cref="DeltaFilterBuilder.BuildExact"/>) — nothing re-checks a delete.
    /// </summary>
    internal long DeleteWhere(string schemaName, string tableName, string path, FilterNode? filter,
                              IArrowArrayStream? filterValues)
    {
        if (IsExplicitTxn(AmbientTransaction.Current))
        {
            // The host never routes one here (delete_where_autocommit_only); engineered-wood deletes against
            // the BASE snapshot, so this transaction's pending writes would be invisible to it.
            filterValues?.Dispose();
            throw new InvalidOperationException(
                "fabricator: a Delta predicate DELETE runs only in autocommit (the rowid path serves transactions)");
        }
        InvalidateReadCache();
        var predicate = DeltaFilterBuilder.BuildExact(filter, ReadFilterValues(filterValues));
        var opener = Opener();
        bool serializable = EffectiveSerializable(path);
        _log.LogInformation("delta delete-where {Schema}.{Table}: {Predicate} trust_statistics={Trust} serializable={Ser}",
            schemaName, tableName, predicate, _deleteTrustsStatistics, serializable);
        return DeltaReader.DeleteWhere(opener, path, predicate, _deleteTrustsStatistics, serializable, default);
    }

    public long ExecuteDelete(IReadOnlyList<string> schemaPath, string tableName, IArrowArrayStream keys)
    {
        // The LEAF of the path, for the log lines and the messages below — the DIRECTORY is resolved
        // from the whole path by TablePath, which is the only place the difference matters.
        var schemaName = SchemaLeaf(schemaPath);
        InvalidateReadCache();
        var opener = Opener();
        var ids = CollectRowIds(keys);
        if (ids.Count == 0)
        {
            return 0;
        }
        var path = TablePath(schemaPath, tableName);
        // Explicit transaction (v60): BUFFER the delete — deletion-vector positions against the pinned base
        // version — and commit it fused with the transaction's other changes at COMMIT (atomic, rollback-able,
        // conflict-aborted if a concurrent writer moves the table). Autocommit keeps the direct per-statement
        // paths below (incl. copy-on-write and CDF capture).
        if (IsExplicitTxn(AmbientTransaction.Current))
        {
            // Gate: a MERGE's INSERT action may be writing to this entry at the same time.
            var bound = _txns.GetOrCreate(AmbientTransaction.Current).GetOrCreate(path);
            lock (bound.Gate)
            {
                return BufferDeleteRows(AmbientTransaction.Current, path, schemaName, tableName, ids, forUpdate: false);
            }
        }
        // Follow the TABLE's config: deletion-vector tables get the no-rewrite DV delete; everything else is
        // copy-on-write. (Honors external DV tables regardless of this catalog's create-time flag.)
        // DV-mode delete writes no data file (just a new DV + remove/add) → native writer N/A; copy-on-write
        // rewrite honors native_write (DuckDB writes the survivor file).
        // ONE table open serving both properties. Reading them separately would open the table twice — on
        // OneLake/S3 that is a second _delta_log LIST per DELETE, and adding the isolation read below is what
        // made the difference visible.
        var tableConfig = DeltaReader.GetTableProperties(opener, path);
        bool dvMode = DeltaReader.IsDeletionVectorsEnabled(tableConfig);
        // The row ids name files by their ordinal in the version the statement SCANNED, and the paths below open
        // the latest: the pin is what they resolve against (DeltaReader.PinnedSnapshotAsync).
        long? scanned = TryTxn(AmbientTransaction.Current)?.Peek(path)?.PinnedVersion;
        _log.LogInformation("delta delete {Schema}.{Table}: rows={Rows} mode={Mode} native_write={Native} scanned=v{Scanned}",
            schemaName, tableName, ids.Count, dvMode ? "deletion-vector" : "copy-on-write",
            !dvMode && _nativeWrite, scanned?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?");
        // rowLevelRetry: Databricks-style ROW-LEVEL CONCURRENCY (write_serializable only) — a concurrent
        // DV swap of the same file re-unions instead of conflicting when the touched rows are disjoint.
        //
        // Reads the TABLE's level (EffectiveSerializable), not the catalog flag. It used to read the catalog
        // flag directly, which made this the ONE path where an attach-time option outranked a table's own
        // declaration: `delta.isolationLevel = Serializable` + ATTACH write_serializable meant an explicit
        // transaction was strict while a bare autocommit DELETE on the SAME table quietly took the row-level
        // relaxation. The old justification — that a single autocommit statement has no cross-statement reads
        // to serialize, so this is "only a resilience knob" — is true about the isolation semantics and beside
        // the point about the contract: once a table has DECLARED Serializable, no local option should weaken
        // it. Costs one property read per autocommit DELETE, on the DV path only.
        return dvMode
            ? DeltaReader.DeleteByRowIdsViaVectors(opener, path, ids, default,
                                                   rowLevelRetry: !EffectiveSerializable(tableConfig),
                                                   atVersion: scanned)
            : DeltaReader.DeleteByRowIds(opener, path, ids, default, _nativeWrite, _nativeRead,
                                         ResolveWriteSpec(null, null, path), atVersion: scanned);
    }

    public IArrowArrayStream ExecuteQuery(string sql) => throw Unsupported("raw query");

    // Maintenance command dialect, invoked via fabricator_exec('<catalog>', '<cmd>'):
    //   OPTIMIZE <table>                      -- bin-pack small files (excludes DV-deleted rows)
    //   VACUUM   <table> [RETAIN <hours> HOURS] [DRY RUN]
    // <table> is '<schema>.<table>' (schema defaults to 'main'; qualify on a schema-enabled lakehouse). Returns
    // the affected count (VACUUM = files deleted; OPTIMIZE = 0). Important under DV-default: DVs + merge-on-read
    // append small files accumulate, so OPTIMIZE consolidates them (and materializes DV deletions).
    /// <summary>
    /// Drops this transaction's shared OPEN read tables (<see cref="DeltaTransaction.InvalidateOpens"/> —
    /// the OPENS-only release; the snapshot PINS deliberately survive, see the bound table's remarks).
    /// Called at the head of every MUTATING entry point.
    /// </summary>
    /// <remarks>
    /// ⚠ Deliberately COARSE — it drops the whole transaction's cache rather than one path. Over-invalidating
    /// costs a single re-open; under-invalidating is a silently stale read, and the set of operations that
    /// commit IMMEDIATELY (bypassing the transaction buffer: CREATE OR REPLACE, DROP, OPTIMIZE, VACUUM, an
    /// identity create, a partition overwrite) is a list that has to stay in sync as new ones are added.
    /// Keying on "this call can change something" instead of on "this call is one of those six" removes that
    /// maintenance liability.
    /// <para>Note the ordinary staleness question is already answered by the snapshot PIN: within a
    /// transaction every pinned read resolves to one version anyway, so a cached table cannot make a read
    /// older than the pin already makes it. This guards the paths that do NOT consult the pin — chiefly the
    /// bind-time column fetch, which reads latest.</para>
    /// </remarks>
    private void InvalidateReadCache() => TryTxn(AmbientTransaction.Current)?.InvalidateOpens();

    public long ExecuteNonQuery(string sql)
    {
        InvalidateReadCache();
        var text = (sql ?? string.Empty).Trim();
        var tokens = text.Split(new[] { ' ', '\t', '\r', '\n' }, System.StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
        {
            throw Unsupported($"exec '{text}' — expected OPTIMIZE|VACUUM <table> …");
        }
        var opener = Opener();
        int dot = tokens[1].IndexOf('.');
        var (schema, table) = dot >= 0
            ? (tokens[1].Substring(0, dot), tokens[1].Substring(dot + 1))
            : ("main", tokens[1]);
        var path = TablePath(schema, table);
        ThrowIfPendingAppends(path, $"{tokens[0].ToUpperInvariant()} (maintenance)");
        switch (tokens[0].ToUpperInvariant())
        {
            case "OPTIMIZE":
            {
                // OPTIMIZE <table> [FULL] — FULL forces a full recluster on a clustering-declared table
                // (ignores ZCube identities; the Databricks `OPTIMIZE tbl FULL` dialect). No effect on
                // plain bin-pack tables.
                bool fullRecluster = tokens.Length > 2
                    && string.Equals(tokens[2], "FULL", System.StringComparison.OrdinalIgnoreCase);
                _log.LogInformation("delta exec OPTIMIZE {Schema}.{Table} native_write={Native} full={Full}",
                    schema, table, _nativeWrite, fullRecluster);
                return DeltaReader.Optimize(opener, path, default, _nativeWrite, _nativeRead, fullRecluster,
                                            ResolveWriteSpec(null, null, path));
            }
            case "VACUUM":
            {
                bool dryRun = HasToken(tokens, "DRY");
                double? retentionHours = null;
                int r = TokenIndex(tokens, "RETAIN");
                if (r >= 0 && r + 1 < tokens.Length && double.TryParse(tokens[r + 1],
                        System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var h))
                {
                    retentionHours = h;
                }
                _log.LogInformation("delta exec VACUUM {Schema}.{Table} dry_run={Dry}", schema, table, dryRun);
                return DeltaReader.Vacuum(opener, path, dryRun, retentionHours, default);
            }
            default:
                throw Unsupported($"exec verb '{tokens[0]}' — supported: OPTIMIZE, VACUUM");
        }
    }

    private static bool HasToken(string[] tokens, string token) => TokenIndex(tokens, token) >= 0;

    private static int TokenIndex(string[] tokens, string token)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            if (string.Equals(tokens[i], token, System.StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>UPDATE = rowid-based copy-on-write: <paramref name="data"/> carries the new SET-column values
    /// (columns 0..<paramref name="setColumnCount"/>-1, named by the target column) + the transient
    /// <c>_metadata.row_id</c> (last column). We re-scan the table with rowids, replace the SET columns on the
    /// matched rows (rebuilt as clean Apache.Arrow batches), and OVERWRITE via the proven write path — so the
    /// output is plain Delta + standard-readable (delta-kernel/Spark/Fabric). Returns rows updated.</summary>
    // Drains the UPDATE stream — SET-column values (cols 0..setColumnCount-1, named by the target column) plus
    // the transient _metadata.row_id (last column) — into (SET column names, rowid -> new SET values). The stream
    // consumption is the sole async step of ExecuteUpdate, isolated here so the rewrite logic stays synchronous.
    /// <summary>
    /// The drained UPDATE stream, held in ARROW form: one batch of <c>[SET columns …, rowid]</c> carrying each
    /// surviving row exactly once, plus the rowid → row map both consumers correlate by.
    /// </summary>
    /// <remarks>
    /// <para><b>This used to be a <c>Dictionary&lt;long, object?[]&gt;</c> of BOXED values, and that was the
    /// UPDATE's single largest memory term.</b> Measured at 1M rows on one table: a DELETE, which carries
    /// rowids and no SET values, peaks at 204 MB; the same rows through a one-SET-column UPDATE peaked at
    /// 454 MB and a three-column one at 651 MB — i.e. ~98 MB per additional SET column per 1M rows, or
    /// ~98 BYTES to carry an 8-byte value. That is a boxed <c>long</c> (24 B) plus an <c>object?[]</c> per row
    /// (~32 B) plus a dictionary entry plus a second copy into a <c>List&lt;object?&gt;</c> before
    /// <c>BuildArray</c> rebuilt it as Arrow anyway.</para>
    /// <para><b>⚠ The incoming chunks CANNOT simply be retained</b> — <c>DeltaWriter.Materialize</c> does a full
    /// Arrow IPC round-trip for exactly this reason ("the source batches may be freed after consumption"), and
    /// the old <c>ReadScalarDeep</c> here was documented as deep-copying because the batch is disposed right
    /// after. So each chunk is copied ONCE into independent buffers with
    /// <see cref="EngineeredWood.Arrow.ArrowCompute.Take(RecordBatch, Schema, System.Collections.Generic.List{int})"/>,
    /// and the copies are joined with <see cref="ArrowArrayConcatenator"/> at the end.</para>
    /// <para><b>Dedupe is preserved and is not cosmetic:</b> the old dictionary assignment was last-write-wins,
    /// reachable through <c>UPDATE … FROM other</c> whose join matches one target row twice, and it also sets
    /// the statement's REPORTED row count. Appends cannot overwrite, so every row is appended, the map keeps
    /// each rowid's LAST ordinal, and one final <c>Take</c> compacts to the survivors.</para>
    /// </remarks>
    private sealed class UpdateInput : System.IDisposable
    {
        internal List<string> SetColNames = new();
        /// <summary>SET columns 0..n-1 then the rowid — the incoming layout, one row per surviving rowid.</summary>
        internal RecordBatch? Values;
        /// <summary>rowid → its row in <see cref="Values"/>.</summary>
        internal Dictionary<long, int> RowByRid = new();
        internal int Count => RowByRid.Count;

        /// <summary>One SET value, boxed on demand. Same call the old parse made eagerly for every value of
        /// every row — the difference is that nothing retains the result.</summary>
        internal object? Value(int row, int setSlot)
            => ArrowValueReader.ReadScalarDeep(Values!.Column(setSlot), row);

        public void Dispose() => Values?.Dispose();
    }

    private static UpdateInput ParseUpdateStream(IArrowArrayStream data, int setColumnCount)
        => ParseUpdateStreamAsync(data, setColumnCount).GetAwaiter().GetResult();

    private static async Task<UpdateInput> ParseUpdateStreamAsync(
        IArrowArrayStream data, int setColumnCount)
    {
        var input = new UpdateInput();
        var copies = new List<RecordBatch>();
        var rids = new List<long>();
        // rowid -> its ordinal across the concatenated copies; last occurrence wins, as the old dictionary did.
        var ordinalByRid = new Dictionary<long, int>();
        Schema? schema = null;
        try
        {
            using (data)
            {
                RecordBatch? b;
                while ((b = await data.ReadNextRecordBatchAsync().ConfigureAwait(false)) is not null)
                {
                    using (b)
                    {
                        if (b.Length == 0)
                        {
                            continue;
                        }
                        if (input.SetColNames.Count == 0)
                        {
                            for (int j = 0; j < setColumnCount; j++)
                            {
                                input.SetColNames.Add(b.Schema.FieldsList[j].Name);
                            }
                            schema = b.Schema;
                        }
                        var ridArr = (Int64Array)b.Column(setColumnCount);
                        // Rows whose rowid is NULL are dropped, exactly as the old `continue` did — so the copy
                        // is a Take of the surviving positions rather than of the whole chunk.
                        var keep = new List<int>(b.Length);
                        for (int i = 0; i < b.Length; i++)
                        {
                            if (ridArr.GetValue(i) is not { } rid)
                            {
                                continue;
                            }
                            ordinalByRid[rid] = rids.Count;
                            rids.Add(rid);
                            keep.Add(i);
                        }
                        if (keep.Count > 0)
                        {
                            // The independent copy. Take allocates new buffers, so this survives the chunk's
                            // disposal on the next line — which retaining `b` itself would not.
                            copies.Add(EngineeredWood.Arrow.ArrowCompute.Take(b, b.Schema, keep));
                        }
                    }
                }
            }
            if (copies.Count == 0 || schema is null)
            {
                return input;
            }

            // Compact to the surviving rows: the ordinals of the LAST occurrence of each rowid, and the map
            // the consumers correlate by is built over the compacted positions.
            var survivors = new List<int>(ordinalByRid.Count);
            foreach (var kv in ordinalByRid)
            {
                input.RowByRid[kv.Key] = survivors.Count;
                survivors.Add(kv.Value);
            }

            var columns = new IArrowArray[schema.FieldsList.Count];
            for (int c = 0; c < columns.Length; c++)
            {
                var slices = new IArrowArray[copies.Count];
                for (int k = 0; k < copies.Count; k++)
                {
                    slices[k] = copies[k].Column(c);
                }
                var joined = copies.Count == 1 ? slices[0] : ArrowArrayConcatenator.Concatenate(slices);
                columns[c] = EngineeredWood.Arrow.ArrowCompute.Take(joined, survivors);
            }
            input.Values = new RecordBatch(schema, columns, survivors.Count);
            return input;
        }
        finally
        {
            foreach (var c in copies)
            {
                c.Dispose();
            }
        }
    }

    public long ExecuteUpdate(IReadOnlyList<string> schemaPath, string tableName, int setColumnCount, IArrowArrayStream data)
        => ExecuteUpdateCore(schemaPath, tableName, setColumnCount, data, returning: null);

    /// <param name="returning">UPDATE … RETURNING: receives the post-image of every updated row, computed BEFORE
    /// anything is written (read back at the scanned version, SET values substituted), so a statement that cannot
    /// return its rows changes nothing.</param>
    private long ExecuteUpdateCore(IReadOnlyList<string> schemaPath, string tableName, int setColumnCount,
                                   IArrowArrayStream data, List<RecordBatch>? returning)
    {
        // The LEAF of the path, for the log lines and the messages below — the DIRECTORY is resolved
        // from the whole path by TablePath, which is the only place the difference matters.
        var schemaName = SchemaLeaf(schemaPath);
        InvalidateReadCache();
        var opener = Opener();
        var path = TablePath(schemaPath, tableName);

        // 1. Parse the update stream into ARROW: one compacted batch of [SET columns…, rowid] plus the
        // rowid -> row map. The stream drain is the sole async step, isolated in the helper so the rewrite
        // logic below stays synchronous. Disposed at the end of the statement — see UpdateInput for why the
        // incoming chunks are copied rather than retained.
        using var updates = ParseUpdateStream(data, setColumnCount);
        var setColNames = updates.SetColNames;
        if (updates.Count == 0)
        {
            return 0;
        }

        // 2. Map SET column names -> user-schema column indices (case-insensitive). A pending buffered
        // ALTER's schema wins (the post-image rows must carry the added columns; autocommit has no pending).
        var userSchema = TryTxn(AmbientTransaction.Current)?.Get(path)?.PendingArrowSchema
            ?? DeltaReader.GetSchema(opener, path, ReadBound(path));
        var fields = userSchema.FieldsList;
        var setSlotByColumn = new int[fields.Count];
        var setSlotField = new Field[setColNames.Count]; // the canonical user field for each SET slot
        for (int c = 0; c < fields.Count; c++)
        {
            setSlotByColumn[c] = -1;
            for (int j = 0; j < setColNames.Count; j++)
            {
                if (string.Equals(fields[c].Name, setColNames[j], System.StringComparison.OrdinalIgnoreCase))
                {
                    setSlotByColumn[c] = j;
                    setSlotField[j] = fields[c];
                    break;
                }
            }
        }

        // NOT NULL enforcement on the SET values: a Delta writer must honor the declared nullability
        // (top-level + struct-field — a struct SET value is the ReadScalarDeep dictionary, walked
        // recursively; a key missing from the dictionary is an implicit NULL).
        for (int j = 0; j < setColNames.Count; j++)
        {
            if (setSlotField[j] is not { } targetField)
            {
                continue;
            }
            // ⚠⚠ ONLY A STRUCT NEEDS THE VALUE. ValidateSetValue inspects CONTENTS for exactly one shape —
            // a struct's children against their declared nullability — and for every other type it acts on
            // nothing but null-ness, which the Arrow array answers directly. Boxing regardless is what made a
            // LIST SET value fail HERE, in a nullability check, before the write path had any say.
            var nullCol = updates.Values!.Column(j);
            bool needsValue = targetField.DataType is Apache.Arrow.Types.StructType;
            for (int r = 0; r < updates.Count; r++)
            {
                if (needsValue)
                {
                    // Boxed for the duration of the check only — the value is not retained anywhere.
                    DeltaNullability.ValidateSetValue(updates.Value(r, j), targetField, tableName);
                }
                else if (nullCol.IsNull(r))
                {
                    DeltaNullability.ValidateSetValue(null, targetField, tableName);
                }
            }
        }

        if (returning != null)
        {
            ReturningPostImages(opener, path, updates, fields, setSlotByColumn, userSchema, returning);
        }

        // Explicit transaction (v60): BUFFER the update — the old rows become pending deletion-vector
        // positions, the post-image rows (read back at the pinned base, SET values substituted) become
        // pending appends; both flush fused into ONE commit at COMMIT. Autocommit keeps the direct
        // copy-on-write / merge-on-read paths below.
        if (IsExplicitTxn(AmbientTransaction.Current))
        {
            // Gate: a MERGE's INSERT action may be writing to this entry at the same time.
            var bound = _txns.GetOrCreate(AmbientTransaction.Current).GetOrCreate(path);
            lock (bound.Gate)
            {
                return BufferUpdateRows(AmbientTransaction.Current, path, schemaName, tableName,
                                        updates, setSlotByColumn, userSchema);
            }
        }

        // 3. Per-file copy-on-write via EW master's host-join UPDATE shape (pr4-to-master guide §1):
        //    build ONE `updates` batch — the transient rowid column + one column per SET column (LOGICAL
        //    table-column names, table-schema types via BuildArray) — and hand it to
        //    UpdateByRowIdsAsync(updates). EW rewrites only the files containing a matched row,
        //    substituting the SET columns keyed by rowid (type-agnostic concat+take — structs included);
        //    pass-through rows/columns move by reference. Struct SET on COLUMN-MAPPING tables still works:
        //    the rewrite applies EW's recursive ToPhysical, so the logical-named substituted struct lands
        //    in the spec nested layout.
        MemoryProbe.Mark("delta update: set values parsed", updates.Count);
        var updFields = new List<Field>(setColNames.Count + 1)
        {
            new Field(RowIdColumn, Int64Type.Default, nullable: false),
        };
        // The rowid column IS the parsed batch's last column, already compacted to the surviving rows and in
        // the order RowByRid indexes — so it is reused rather than rebuilt. Only its FIELD is restated (the
        // name the consumers look it up by); an array carries no name of its own.
        var updArrays = new List<IArrowArray>(setColNames.Count + 1)
        {
            updates.Values!.Column(setColNames.Count),
        };
        for (int j = 0; j < setColNames.Count; j++)
        {
            var field = setSlotField[j];
            // ⚠ ONE column's values are boxed at a time and dropped before the next, rather than every value
            // of every row being boxed up front and held. BuildArray's TARGET-TYPE conversion is preserved
            // exactly — an incoming array of a different width or unit is still converted through the boxed
            // value — which is why the incoming Arrow column is not simply handed through here.
            // ⚠⚠ IF NOTHING NEEDS CONVERTING, HAND THE ARRAY THROUGH. The box-and-rebuild below exists for
            // ONE job — the target-type conversion described above — so when the incoming type already IS the
            // target it was doing a full CLR round trip to produce the array it started with, and refusing
            // every type the scalar ladder does not enumerate (a LIST, a MAP) on the way. ⚠ Names do not
            // matter here: a list's child is labelled `item` by Arrow and `element` by the parquet spec, so
            // two faithful converters describing one VARCHAR[] disagree on it while the layout is identical.
            // ⚠ The SCHEMA field takes the ARRAY's own type, not the target's, so the batch cannot describe
            // itself differently from what it holds.
            var incoming = updates.Values!.Column(j);
            // ⚠ VARIANT: the SET value arrives as the CANONICAL STORAGE STRUCT, because Apache.Arrow's C#
            // importer does not materialise an extension type from the field metadata — while the target
            // field is Apache.Arrow's VariantType. Wrap rather than box-and-rebuild: the layout already IS
            // the storage, and the boxed scalar ladder below has no VARIANT arm at all (it refused with
            // "unsupported SET column type Extension"). The field stays VariantType, so the batch still
            // describes itself as what it holds.
            if (field.DataType is VariantType vt)
            {
                updArrays.Add(incoming as VariantArray ?? new VariantArray(incoming));
                updFields.Add(new Field(field.Name, vt, nullable: true, field.Metadata));
                continue;
            }
            if (ArrowTypeCompare.SameType(incoming.Data.DataType, field.DataType, namesMatter: false))
            {
                updArrays.Add(incoming);
                updFields.Add(new Field(field.Name, incoming.Data.DataType, nullable: true, field.Metadata));
                continue;
            }
            var vals = new List<object?>(updates.Count);
            for (int r = 0; r < updates.Count; r++)
            {
                vals.Add(updates.Value(r, j));
            }
            updArrays.Add(BuildArray(field.DataType, vals));
            // Keep the field metadata: the ew.variant_transport transport marker must ride the SET column.
            updFields.Add(new Field(field.Name, field.DataType, nullable: true, field.Metadata));
        }
        var updatesBatch = new RecordBatch(
            new Apache.Arrow.Schema(updFields, null), updArrays, updates.Count);
        // The catalog's ATTACH default only — the TABLE's own delta.isolationLevel outranks it, resolved inside
        // from the configuration the update path already reads (no extra _delta_log LIST).
        MemoryProbe.Mark("delta update: arrow batch rebuilt", updates.Count);
        long? scanned = TryTxn(AmbientTransaction.Current)?.Peek(path)?.PinnedVersion;
        DeltaReader.UpdateByRowIds(opener, path, updatesBatch, default, _nativeWrite, _nativeRead,
                                   catalogSerializable: _serializable,
                                   spec: ResolveWriteSpec(null, null, path),
                                   atVersion: scanned);

        _log.LogInformation("delta update {Schema}.{Table}: rows={Rows} set_cols={SetCols} native_write={Native} scanned=v{Scanned}",
            schemaName, tableName, updates.Count, setColNames.Count, _nativeWrite,
            scanned?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?");
        return updates.Count; // each distinct rowid is one updated row
    }

    /// <summary>
    /// The post-image of read-back rows: per column, the row's NEW value where the row is in the update set,
    /// else its existing one — in the table's types. Shared by the buffered UPDATE and UPDATE … RETURNING.
    /// </summary>
    private static RecordBatch MergeSetValues(RecordBatch batch, long[] rids, IReadOnlyList<Field> fields,
                                              int[] setSlotByColumn, UpdateInput updates,
                                              Apache.Arrow.Schema userSchema)
    {
        var newCols = new IArrowArray[fields.Count];
        for (int c = 0; c < fields.Count; c++)
        {
            int slot = setSlotByColumn[c];
            if (slot < 0)
            {
                newCols[c] = batch.Column(c); // unchanged column (batch owns its buffers — safe to alias)
                continue;
            }
            // ⚠⚠ THIS IS AN ELEMENT-WISE MERGE OF TWO ARROW ARRAYS — per row, the NEW value if this row
            // is in the update set, else the row's EXISTING value. Done with boxed values it is a trivial
            // loop, which is why it was written that way; the price was that it only worked for the types
            // the scalar ladder enumerates, so a LIST column could not be updated at all.
            // Expressed in Arrow it is CONCATENATE the two columns, then TAKE with an index that points
            // at the old half for untouched rows and the new half for updated ones — type-agnostic, so a
            // list, a map or a nested struct costs nothing extra.
            // ⚠ Only when the two types AGREE. Where they differ the boxing path below is the thing doing
            // the conversion, and Concatenate would refuse them anyway.
            var oldCol = batch.Column(c);
            var newCol = updates.Values!.Column(slot);
            if (oldCol.Data.DataType.TypeId != ArrowTypeId.Null
                && ArrowTypeCompare.SameType(oldCol.Data.DataType, newCol.Data.DataType, namesMatter: false))
            {
                var joined = ArrowArrayConcatenator.Concatenate(new List<IArrowArray> { oldCol, newCol });
                var idx = new int[batch.Length];
                for (int i = 0; i < batch.Length; i++)
                {
                    long rid = i < rids.Length ? rids[i] : -1;
                    // ⚠ The updated half starts at oldCol's length, so an updated row's index is
                    // batch.Length + its row in the updates batch.
                    idx[i] = updates.RowByRid.TryGetValue(rid, out int ur) ? batch.Length + ur : i;
                }
                newCols[c] = EngineeredWood.Arrow.ArrowCompute.Take(joined, idx);
                continue;
            }
            var values = new List<object?>(batch.Length);
            for (int i = 0; i < batch.Length; i++)
            {
                long rid = i < rids.Length ? rids[i] : -1;
                // The SET value now comes out of the parsed Arrow batch rather than a retained box; the
                // read is the same ReadScalarDeep call, one row at a time, nothing held.
                values.Add(updates.RowByRid.TryGetValue(rid, out int ur)
                    ? updates.Value(ur, slot)
                    : ArrowValueReader.ReadScalarDeep(batch.Column(c), i));
            }
            newCols[c] = BuildArray(fields[c].DataType, values);
        }
        return new RecordBatch(userSchema, newCols, batch.Length);
    }

    /// <summary>Builds an Arrow array of <paramref name="type"/> from boxed CLR values (the inverse of
    /// <see cref="ArrowValueReader.ReadScalar"/>) — used to rebuild a SET column during UPDATE. Covers the types
    /// DuckDB↔Delta exchanges; an unsupported SET-column type throws (the UPDATE fails cleanly).</summary>
    private static IArrowArray BuildArray(Apache.Arrow.Types.IArrowType type, List<object?> values)
    {
        switch (type)
        {
            case BooleanType: { var b = new BooleanArray.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((bool)v); } return b.Build(); }
            case Int8Type: { var b = new Int8Array.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((sbyte)v); } return b.Build(); }
            case Int16Type: { var b = new Int16Array.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((short)v); } return b.Build(); }
            case Int32Type: { var b = new Int32Array.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((int)v); } return b.Build(); }
            case Int64Type: { var b = new Int64Array.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((long)v); } return b.Build(); }
            case UInt8Type: { var b = new UInt8Array.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((byte)v); } return b.Build(); }
            case UInt16Type: { var b = new UInt16Array.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((ushort)v); } return b.Build(); }
            case UInt32Type: { var b = new UInt32Array.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((uint)v); } return b.Build(); }
            case UInt64Type: { var b = new UInt64Array.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((ulong)v); } return b.Build(); }
            case FloatType: { var b = new FloatArray.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((float)v); } return b.Build(); }
            case DoubleType: { var b = new DoubleArray.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((double)v); } return b.Build(); }
            case Decimal128Type d: { var b = new Decimal128Array.Builder(d); foreach (var v in values) { if (v is null) b.AppendNull(); else if (v is System.Data.SqlTypes.SqlDecimal s) b.Append(s); else b.Append((decimal)v); } return b.Build(); }
            case StringType: { var b = new StringArray.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append((string)v); } return b.Build(); }
            // BLOB — incl. the ew.variant_transport transport (a VARIANT SET value crosses as its blob form).
            case BinaryType: { var b = new BinaryArray.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append(((byte[])v).AsSpan()); } return b.Build(); }
            case Date32Type: { var b = new Date32Array.Builder(); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append(System.DateOnly.FromDateTime((System.DateTime)v)); } return b.Build(); }
            case TimestampType ts: { var b = new TimestampArray.Builder(ts); foreach (var v in values) { if (v is null) b.AppendNull(); else b.Append(v is System.DateTimeOffset dto ? dto : new System.DateTimeOffset(System.DateTime.SpecifyKind((System.DateTime)v, System.DateTimeKind.Utc))); } return b.Build(); }
            case Apache.Arrow.Types.StructType st:
            {
                // A struct value is a Dictionary<string, object?> from ReadScalarDeep (or null for a NULL row).
                // Build each child column recursively from the extracted member values; rebuild the struct's own
                // validity bitmap.
                int n = values.Count;
                var validity = new ArrowBuffer.BitmapBuilder(n);
                int nulls = 0;
                var childVals = new List<object?>[st.Fields.Count];
                for (int c = 0; c < st.Fields.Count; c++)
                {
                    childVals[c] = new List<object?>(n);
                }
                foreach (var v in values)
                {
                    bool isNull = v is null;
                    validity.Append(!isNull);
                    if (isNull) { nulls++; }
                    var dict = v as System.Collections.Generic.IReadOnlyDictionary<string, object?>;
                    for (int c = 0; c < st.Fields.Count; c++)
                    {
                        childVals[c].Add(dict is not null && dict.TryGetValue(st.Fields[c].Name, out var cv)
                            ? cv : null);
                    }
                }
                var childData = new ArrayData[st.Fields.Count];
                for (int c = 0; c < st.Fields.Count; c++)
                {
                    childData[c] = BuildArray(st.Fields[c].DataType, childVals[c]).Data;
                }
                var data = new ArrayData(st, n, nulls, 0, new[] { validity.Build() }, childData);
                return Apache.Arrow.ArrowArrayFactory.BuildArray(data);
            }
            default: throw new NotSupportedException($"delta UPDATE: unsupported SET column type {type.TypeId}");
        }
    }

    // ── the NAME-addressed write contract, as thin shims onto the PATH-addressed one above.
    //
    // ⚠⚠ THE DIRECTION IS DELIBERATE AND IT IS THE OPPOSITE OF THE INTERFACE'S DEFAULT. IProviderCatalog
    // declares the string form and DEFAULTS the path form to its LEAF, which is right for a provider that
    // cannot nest — and exactly wrong here, where the leaf resolves to a different directory. So this
    // provider implements the PATH form and derives the name form from it, never the other way round.
    // A one-element path is what a flat or `schemas`-mode catalog has always had, and TablePath answers it
    // identically, so these shims change nothing for them.
    //
    // ⚠ They are REACHABLE: the host calls the path form, but in-process callers (the global
    // `fabricator_delta_*` functions, the COPY-to-path transient catalog) still address a table by name.

    public long BulkInsert(string schemaName, string tableName, IArrowArrayStream data, bool createTable,
                           bool replace, bool checkConstraints, long txnId,
                           IReadOnlyList<string>? partitionColumns, IReadOnlyList<string>? sortColumns,
                           string? schemaMode, bool partitionOverwrite, string? optionsJson) =>
        BulkInsert(new[] { schemaName }, tableName, data, createTable, replace, checkConstraints, txnId,
                   partitionColumns, sortColumns, schemaMode, partitionOverwrite, optionsJson);

    public void CreateTable(string schemaName, string tableName, Schema columns, bool ifNotExists,
                            string? primaryKey, string? uniques, string? defaults,
                            IReadOnlyList<string>? partitionColumns, IReadOnlyList<string>? sortColumns,
                            IReadOnlyList<string>? identityColumns, string? optionsJson) =>
        CreateTable(new[] { schemaName }, tableName, columns, ifNotExists, primaryKey, uniques, defaults,
                    partitionColumns, sortColumns, identityColumns, optionsJson);

    public void DropTable(string schemaName, string tableName, bool ifExists) =>
        DropTable(new[] { schemaName }, tableName, ifExists);

    public long ExecuteDelete(string schemaName, string tableName, IArrowArrayStream keys) =>
        ExecuteDelete(new[] { schemaName }, tableName, keys);

    public long ExecuteUpdate(string schemaName, string tableName, int setColumnCount, IArrowArrayStream data) =>
        ExecuteUpdate(new[] { schemaName }, tableName, setColumnCount, data);

    public void CreateSchema(string schemaName, bool ifNotExists) =>
        CreateSchema(new[] { schemaName }, ifNotExists);

    public void DropSchema(string schemaName, bool ifExists) =>
        DropSchema(new[] { schemaName }, ifExists);

    public void AlterTable(AlterTableSpec spec, string schemaName, string tableName, Field? column) =>
        AlterTable(spec, new[] { schemaName }, tableName, column);

    public IArrowArrayStream InsertReturning(string schemaName, string tableName, IArrowArrayStream rows) =>
        InsertReturning(new[] { schemaName }, tableName, rows);
    /// <summary>DROP SCHEMA. In <c>schemas</c> mode (non-OneLake) it recursively removes the
    /// <c>&lt;root&gt;/&lt;schema&gt;/</c> subfolder (and every table under it). Unsupported otherwise (OneLake
    /// schemas mirror the lakehouse; the flat layout has only "main").</summary>
    public void DropSchema(IReadOnlyList<string> schemaPath, bool ie)
    {
        var s = SchemaLeaf(schemaPath);
        InvalidateReadCache();
        if ((_schemas || _nestedSchemas) && OneLake() is null)
        {
            // ⚠ Only the TOP-LEVEL "main" is the undroppable default. A nested `a.main` is an ordinary
            // directory, and refusing it because its leaf happens to be spelled "main" would be a rule
            // about a NAME where the real rule is about a POSITION.
            if (schemaPath.Count == 1 && string.Equals(s, MainSchema, System.StringComparison.Ordinal))
            {
                throw Unsupported("DROP SCHEMA main (the default schema)");
            }
            HostFs.RemoveDir(Opener(), _root + "/" + string.Join("/", schemaPath)); // recursive; idempotent
            return;
        }
        throw Unsupported("DROP SCHEMA");
    }
    /// <summary>Schema evolution. Supported on Delta: <c>ADD COLUMN</c> (a metadata-only commit appending a
    /// nullable column — no file rewrite; old rows read back NULL) and <c>RENAME TABLE</c> (a folder move — the
    /// <c>_delta_log</c> uses table-relative paths, so moving the whole folder preserves the table; OneLake uses
    /// the DFS endpoint's atomic native rename). RENAME/DROP COLUMN + ALTER COLUMN TYPE need column mapping or a
    /// full rewrite (clean error). For ADD COLUMN <paramref name="a1"/> = the new column's name and
    /// <paramref name="c"/> carries its Arrow type + nullability; for RENAME TABLE <paramref name="a1"/> = the new
    /// table name.</summary>
    // RENAME TABLE of a PENDING-CREATED table: nothing is on storage under the old name except this
    // transaction's eagerly-streamed files (slice B) — move them to the new folder (atomic dir move
    // where the FS supports it, per-file copy+delete otherwise: object stores) and re-key the buffer.
    // The flush then creates the table at the FINAL path. Codec pending-creates park batches (no files)
    // — pure re-key.
    // The backend-specific rename of a table folder, SHARED by ALTER TABLE RENAME and by the rename of a
    // table this transaction CREATED (hoist slice 5) — extracted for the same reason as RemoveTableFolder:
    // duplicating it would have given the created-table path the local-only branch and silently failed to
    // move anything on OneLake/abfss (Azure MoveFile is unimplemented) or S3 (httpfs has no MoveFile).
    private void RenameTableFolder(string oldPath, string newPath)
    {
        if (UseAdlsDirectoryOps)
        {
            FabricLakehouse.RenameDirectory(oldPath, newPath, _adlsCredential);
        }
        else if (_s3Credential is not null && S3CommitFileSystem.IsS3(_root))
        {
            S3CommitFileSystem.RenameDirectory(oldPath, newPath, _s3Credential);
        }
        else
        {
            HostFs.MoveDir(Opener(), oldPath, newPath);
        }
        _tableConfigCache.TryRemove(newPath, out _);
    }

    // Object-store fallback for a directory move (no MoveDir on S3): copy each of the transaction's eager
    // files to the new path and delete the source. The per-file IO is the sole async step.
    private static void MoveFilesByCopy(nint opener, string oldPath, string newPath,
                                        IReadOnlyList<EngineeredWood.DeltaLake.Table.WrittenDataFile> files)
        => MoveFilesByCopyAsync(opener, oldPath, newPath, files).GetAwaiter().GetResult();

    private static async Task MoveFilesByCopyAsync(nint opener, string oldPath, string newPath,
                                        IReadOnlyList<EngineeredWood.DeltaLake.Table.WrittenDataFile> files)
    {
        var src = new DuckDbTableFileSystem(opener, oldPath);
        var dst = new DuckDbTableFileSystem(opener, newPath);
        foreach (var wf in files)
        {
            var bytes = await src.ReadAllBytesAsync(wf.RelativePath).ConfigureAwait(false);
            await dst.WriteAllBytesAsync(wf.RelativePath, bytes).ConfigureAwait(false);
            await src.DeleteAsync(wf.RelativePath).ConfigureAwait(false);
        }
    }

    /// <summary>The Delta table-configuration PROPERTY an <c>ALTER TABLE … SET/RESET (…)</c> option name
    /// maps to. The vocabulary is the <c>CREATE TABLE … WITH (…)</c> one, both spellings, so the same
    /// setting is written the same way whichever statement asks for it.</summary>
    /// <remarks>
    /// <para>⚠⚠ AN UNKNOWN KEY IS REFUSED, NEVER IGNORED — the rule the WITH clause already follows, and
    /// here it matters more: a silently dropped <c>SET</c> leaves the author believing the table is being
    /// written one way while every later INSERT writes it another, and nothing says so until someone reads
    /// the files.</para>
    /// <para>The table FEATURES (deletion_vectors / row_tracking / change_data_feed / in_commit_timestamps /
    /// column_mapping / variant_shredding / type_widening, and <c>iceberg_compat</c> through
    /// <see cref="IcebergCompatUpdates"/>) are SET options too: engineered-wood's AlterTablePropertiesAsync declares
    /// the feature in the protocol in the same commit and refuses what Spark refuses on an existing table.</para>
    /// <para>⚠ A raw <c>fabricator.*</c> or <c>delta.*</c> property name passes through unchanged, which
    /// is the escape hatch for anything this list does not spell — the same surface
    /// <c>delta.set_tblproperties</c> offers, reachable now from DDL.</para>
    /// </remarks>
    // The friendly ALTER TABLE SET names whose value is a boolean (normalised to Delta's "true"/"false").
    private static bool BooleanTableOption(string name) => name.ToLowerInvariant() switch
    {
        "type_widening" or "deletion_vectors" or "change_data_feed" or "row_tracking" or "in_commit_timestamps"
            or "variant_shredding" => true,
        _ => false,
    };

    private static string TableOptionProperty(string name, string verb)
    {
        switch (name.ToLowerInvariant())
        {
            case "parquet_compression":
            case "compression":
                return ParquetTuning.CompressionKey;
            case "parquet_row_group_size":
            case "row_group_size":
                return ParquetTuning.RowGroupSizeKey;
            case "parquet_row_group_size_bytes":
            case "row_group_size_bytes":
                return ParquetTuning.RowGroupSizeBytesKey;
            case "parquet_version":
                return ParquetTuning.VersionKey;
            case "parquet_dictionary_size_limit":
            case "dictionary_size_limit":
                return ParquetTuning.DictionarySizeLimitKey;
            case "parquet_row_groups_per_file":
            case "row_groups_per_file":
                return ParquetTuning.RowGroupsPerFileKey;
            case "parquet_file_size_bytes":
            case "file_size_bytes":
                return ParquetTuning.FileSizeBytesKey;
            case "parquet_bloom_filter_columns":
            case "bloom_filter_columns":
                return ParquetTuning.BloomFilterColumnsKey;
            case "parquet_compression_level":
            case "compression_level":
                return ParquetTuning.CompressionLevelKey;
            case "parquet_bloom_filter_false_positive_ratio":
            case "bloom_filter_false_positive_ratio":
                return ParquetTuning.BloomFilterFppKey;
            // The table FEATURES, as CREATE TABLE … WITH (…) names them: engineered-wood's AlterTablePropertiesAsync
            // declares the feature in the protocol in the same commit, as Spark does, and refuses what Spark refuses
            // (column mapping off or to id, row tracking on files without row ids, …).
            case "type_widening":
                return EngineeredWood.DeltaLake.Schema.TypeWidening.EnableKey;
            case "deletion_vectors":
                return "delta.enableDeletionVectors";
            case "change_data_feed":
                return "delta.enableChangeDataFeed";
            case "row_tracking":
                return "delta.enableRowTracking";
            case "in_commit_timestamps":
                return "delta.enableInCommitTimestamps";
            case "column_mapping":
                return "delta.columnMapping.mode";
            case "variant_shredding":
                return EngineeredWood.DeltaLake.VariantShreddingConfig.EnableKey;
            default:
                if (name.StartsWith(ParquetTuning.Prefix, StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("delta.", StringComparison.OrdinalIgnoreCase))
                {
                    return name; // a raw property name, as delta.set_tblproperties takes
                }
                throw new NotSupportedException(
                    $"ALTER TABLE {verb} ({name}): unknown table option. Supported: parquet_compression, "
                    + "parquet_compression_level, parquet_row_group_size, parquet_row_group_size_bytes, "
                    + "parquet_row_groups_per_file, parquet_file_size_bytes, parquet_dictionary_size_limit, "
                    + "parquet_version, parquet_bloom_filter_columns, "
                    + "parquet_bloom_filter_false_positive_ratio, the features type_widening, deletion_vectors, "
                    + "change_data_feed, row_tracking, in_commit_timestamps, column_mapping, variant_shredding, "
                    + "iceberg_compat — or a raw 'fabricator.parquet.*' / 'delta.*' property name.");
        }
    }

    /// <summary>The properties <c>ALTER TABLE … SET (iceberg_compat = 'v1' | 'v2' | 'v3' | 'none')</c> and
    /// <c>RESET (iceberg_compat)</c> change. One option, because the property depends on the VALUE (a version is its own
    /// key, <c>delta.enableIcebergCompatV&lt;n&gt;</c>), as the CREATE WITH key of the same name.</summary>
    /// <remarks>
    /// <para>A version sets its key and REMOVES the other two, so <c>'v1'</c> to <c>'v2'</c> is one statement
    /// (engineered-wood refuses two versions at once). <c>'none'</c> and RESET remove all three: engineered-wood then
    /// drops <c>iceberg</c> from <c>delta.universalFormat.enabledFormats</c> as Spark does, and refuses to turn V3 off.</para>
    /// <para><c>'v3'</c> also sets <c>delta.enableRowTracking = true</c> unless the statement names row tracking itself:
    /// V3 requires it, and Spark sets it only when the property is ABSENT, while an existing table must have switched
    /// row tracking off first (Spark's CheckNoRowTrackingBeforeUpgradeV3), which leaves it present as 'false'.</para>
    /// <para>Everything else is engineered-wood's, as delta-spark enforces it on an existing table, and measured
    /// (2026-12-17): V1/V2 refuse a table whose deletion vectors are enabled or were enabled before this commit, and
    /// one whose files still carry a deletion vector (OPTIMIZE rewrites them); column mapping must be on or turned on
    /// in the same statement (<c>column_mapping = 'name'</c>; Spark does not turn it on for an existing table).</para>
    /// </remarks>
    private static List<KeyValuePair<string, string?>> IcebergCompatUpdates(string? value, IReadOnlyCollection<string> names)
    {
        if (names.Any(n => n.StartsWith("delta.enableIcebergCompat", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                "ALTER TABLE: iceberg_compat and a 'delta.enableIcebergCompatV<n>' property in one statement; name the "
                + "version once.");
        }
        string[] keys =
        {
            EngineeredWood.DeltaLake.Schema.IcebergCompat.EnableV1Key,
            EngineeredWood.DeltaLake.Schema.IcebergCompat.EnableV2Key,
            EngineeredWood.DeltaLake.Schema.IcebergCompat.EnableV3Key,
        };
        string? target = value?.Trim().ToLowerInvariant() switch
        {
            null or "none" or "false" => null,
            "v1" or "1" => keys[0],
            "v2" or "2" => keys[1],
            "v3" or "3" => keys[2],
            _ => throw new ArgumentException(
                $"ALTER TABLE SET (iceberg_compat): unknown version '{value}' (expected 'v1', 'v2', 'v3' or 'none')."),
        };
        var updates = new List<KeyValuePair<string, string?>>(4);
        foreach (var key in keys)
        {
            updates.Add(new KeyValuePair<string, string?>(key, key == target ? "true" : null));
        }
        if (target == keys[2]
            && !names.Any(n => n.Equals("row_tracking", StringComparison.OrdinalIgnoreCase)
                               || n.Equals("delta.enableRowTracking", StringComparison.OrdinalIgnoreCase)))
        {
            updates.Add(new KeyValuePair<string, string?>("delta.enableRowTracking", "true"));
        }
        return updates;
    }

    public void AlterTable(AlterTableSpec spec, IReadOnlyList<string> schemaPath, string t, Field? c)
    {
        // The LEAF, for the log lines and the function-namespace guard; the DIRECTORY comes from the whole
        // path via TablePath. ALTER needed no WIRE change for this — it rides the table session — but the
        // path still had to REACH here, which it now does through ITable.SchemaPath.
        var s = SchemaLeaf(schemaPath);
        InvalidateReadCache();
        // VARIANT: `c` arrives from the C ABI in TRANSPORT form (a BINARY field carrying the
        // ew.variant_transport marker), and every consumer of it below hands it to engineered-wood. Convert
        // once, here, at the boundary. This is the path the variant suite pins for ADD COLUMN: the marker is
        // the ONLY discriminator (the transport is a leaf binary, so the storage type cannot carry it), and a
        // field that reaches EW unconverted records Delta `binary` FOREVER — a metaData commit is not
        // revisable, and the failure would surface far away as an insert that cannot convert VARIANT to BLOB.
        c = c is null ? null : VariantMarker.ToCanonicalField(c);
        // Explicit transaction (slice 3): schema-evolution ALTERs buffer — the metaData (+ protocol)
        // action fuses into the transaction's ONE commit; reads/binds overlay the pending schema; ROLLBACK
        // discards it. Buffered kinds: ADD/RENAME/DROP COLUMN + nested ADD/DROP FIELD. Nested RENAME FIELD
        // and RENAME TABLE stay immediate (a nested rename would need a per-level name map in the read
        // overlay; a table rename is a physical folder move).
        long alterTxn = AmbientTransaction.Current;
        if (IsExplicitTxn(alterTxn))
        {
            var alterPath = TablePath(schemaPath, t);
            switch (spec.Kind)
            {
                case AlterTableKind.AddColumn:
                {
                    var col0 = c ?? throw new System.InvalidOperationException(
                        "delta ADD COLUMN requires a column definition.");
                    // ⚠⚠ A DEFAULT IS REFUSED HERE, and refusing is the SAFE answer rather than a gap. Delta
                    // records a column default via the `allowColumnDefaults` writer feature and the
                    // CURRENT_DEFAULT / EXISTS_DEFAULT field-metadata keys — and engineered-wood implements
                    // NONE of them (checked 2026-09-08: zero hits for any of those names in its sources).
                    //
                    // ⚠ So there is no correct thing to do with the value. Backfilling the existing rows
                    // WITHOUT recording the default would leave a table whose first N rows carry it and whose
                    // every later insert carries NULL, with nothing anywhere saying a default was ever
                    // declared — and nothing marking which rows were written, so it could not be repaired
                    // afterwards either. Dropping it silently is what this build used to do, and that is the
                    // defect being fixed.
                    //
                    // ⚠ The same reasoning is why SET DEFAULT is refused on this provider; the two agree.
                    // Retiring this needs EW to support column defaults FIRST.
                    if (spec.HasDefault)
                    {
                        throw new System.NotSupportedException(
                            "delta provider: ADD COLUMN ... DEFAULT is not supported — Delta records a column "
                            + "default through the allowColumnDefaults writer feature, which this engine does "
                            + "not implement, so the value could neither be stored nor applied to later "
                            + "inserts. Add the column, then set the values with an UPDATE.");
                    }

                    string name0 = spec.Column ?? col0.Name;
                    var field0 = string.Equals(name0, col0.Name, System.StringComparison.Ordinal)
                        ? col0
                        : new Field(name0, col0.DataType, col0.IsNullable);
                    RefuseVariantAddColumn(alterPath, field0);
                    BufferAddColumn(alterTxn, alterPath, s, t, field0, spec.Guard);
                    return;
                }
                case AlterTableKind.RenameColumn:
                    BufferRenameColumn(alterTxn, alterPath, s, t, spec.RequireColumn(), spec.RequireNewName());
                    return;
                case AlterTableKind.DropColumn:
                    BufferDropColumn(alterTxn, alterPath, s, t, spec.RequireColumn());
                    return;
                case AlterTableKind.AddField:
                    BufferAddField(alterTxn, alterPath, s, t, spec.RequirePath(),
                        c ?? throw new System.InvalidOperationException(
                            "delta ADD COLUMN (nested field) requires a field definition."));
                    return;
                case AlterTableKind.DropField:
                    BufferDropField(alterTxn, alterPath, s, t, spec.RequirePath());
                    return;
                // Every other kind falls through to the immediate path below. Nested RENAME FIELD and
                // RENAME TABLE stay immediate deliberately (see the note above); the rest have no buffered
                // form. This used to be a kind list repeated in the `if` and again in the switch — one
                // switch cannot disagree with itself.
            }
        }
        // RENAME TABLE of a table CREATED in this transaction — dbt's table materialization, and the shape
        // that caught this slice's last gap (verify_delta_catalog_transactions:2872):
        //   BEGIN; CREATE <model>__dbt_tmp AS …;
        //          ALTER <model> RENAME TO <model>__dbt_backup;
        //          ALTER <model>__dbt_tmp RENAME TO <model>; COMMIT
        // The dedicated buffer-only path this replaces re-keyed the entry and moved the eagerly-written
        // files, because the table was not on storage. It IS on storage now, so the rename below is the
        // ORDINARY folder rename — but two things still have to happen here, and both are silent if missed:
        //   1. the buffer entry must be RE-KEYED, since it is keyed by path and holds this statement's
        //      buffered rows plus the CreatedInTxn ownership mark. Lose it and the flush writes nothing and
        //      the rollback drops nothing;
        //   2. the held EW table/transaction must be DISPOSED first — they were opened against the OLD path
        //      and their filesystem would keep writing there after the folder moved.
        // The pending-appends guard must therefore be SKIPPED for this case (buffered rows are expected);
        // it still applies to every other ALTER and to a table this transaction did not create.
        if (spec.Kind == AlterTableKind.RenameTable
            && TryTxn(alterTxn)?.Get(TablePath(schemaPath, t)) is { CreatedInTxn: true } renCreated)
        {
            string renTo = spec.RequireNewName();
            string renNew = TablePath(schemaPath, renTo);
            if (TryTxn(alterTxn)?.HasPending(renNew) == true || TableExists(renNew))
            {
                throw new System.InvalidOperationException(
                    $"delta RENAME TABLE: '{renTo}' already exists.");
            }
            DeltaTxnBuffer.DisposeHeld(renCreated);
            RenameTableFolder(TablePath(schemaPath, t), renNew);
            if (TryTxn(alterTxn)?.RenameTable(TablePath(schemaPath, t), renNew) != true)
            {
                throw new System.InvalidOperationException(
                    $"delta RENAME TABLE: the transaction's buffer entry for '{t}' could not be re-keyed.");
            }
            _tableConfigCache.TryRemove(TablePath(schemaPath, t), out _);
            _log.LogInformation("delta txn {Txn} rename created table {Old} -> {New}",
                alterTxn, TablePath(schemaPath, t), renNew);
            return;
        }
        ThrowIfPendingAppends(TablePath(schemaPath, t), "ALTER TABLE");
        _log.LogInformation("delta alter {Schema}.{Table}: kind={Kind} column={Column}", s, t,
                            AlterTableSpec.WireName(spec.Kind), spec.Column);
        switch (spec.Kind)
        {
            case AlterTableKind.AddColumn:
            {
                var col = c ?? throw new System.InvalidOperationException(
                    "delta ADD COLUMN requires a column definition.");
                // ⚠ Refused for the reason spelled out at the buffered site above: EW implements none of
                // Delta's column-default surface, so the value can be neither stored nor applied.
                if (spec.HasDefault)
                {
                    throw new System.NotSupportedException(
                        "delta provider: ADD COLUMN ... DEFAULT is not supported — Delta records a column "
                        + "default through the allowColumnDefaults writer feature, which this engine does not "
                        + "implement, so the value could neither be stored nor applied to later inserts. Add "
                        + "the column, then set the values with an UPDATE.");
                }
                string name = spec.Column ?? col.Name;
                var field = string.Equals(name, col.Name, System.StringComparison.Ordinal)
                    ? col
                    : new Field(name, col.DataType, col.IsNullable);
                RefuseVariantAddColumn(TablePath(schemaPath, t), field);
                DeltaReader.AddColumn(Opener(), TablePath(schemaPath, t), field, default);
                return;
            }
            case AlterTableKind.RenameColumn:
            {
                // Metadata-only commit on a column-mapping table (the field keeps its physicalName +
                // columnMapping.id); EW rejects a plain table (which would need a full rewrite). Opener
                // threaded for the host-FS log write.
                DeltaReader.RenameColumn(Opener(), TablePath(schemaPath, t), spec.RequireColumn(), spec.RequireNewName(),
                                         default);
                return;
            }
            case AlterTableKind.DropColumn:
            {
                // Metadata-only commit on a column-mapping table (old files keep the physical column; readers
                // reconcile it away); EW rejects a plain table (would need a full rewrite).
                DeltaReader.DropColumn(Opener(), TablePath(schemaPath, t), spec.RequireColumn(), default);
                return;
            }
            case AlterTableKind.AddField:
            {
                // `path` = the CONTAINING struct; `c` = the new field (metadata-only commit; old files
                // backfill NULL on read via the recursive schema-evolution reconcile).
                var col = c ?? throw new System.InvalidOperationException(
                    "delta ADD COLUMN (nested field) requires a field definition.");
                DeltaReader.AddField(Opener(), TablePath(schemaPath, t), spec.RequirePath(), col, default);
                return;
            }
            case AlterTableKind.RenameField:
            {
                // `path` = the field's full path (requires column mapping).
                DeltaReader.RenameField(Opener(), TablePath(schemaPath, t), spec.RequirePath(), spec.RequireNewName(),
                                        default);
                return;
            }
            case AlterTableKind.DropField:
            {
                // `path` = the field's full path (requires column mapping; readers reconcile old files).
                DeltaReader.DropField(Opener(), TablePath(schemaPath, t), spec.RequirePath(), default);
                return;
            }
            case AlterTableKind.RenameTable:
            {
                string newName = spec.RequireNewName();
                // The table folder (incl. _delta_log) is moved; the schema is unchanged (RENAME TABLE renames
                // within the same schema). SECRET-routed abfss:// (OneLake or a plain ADLS Gen2 account) → DFS
                // atomic rename (Azure MoveFile is unimplemented); SECRET-routed s3:// → SDK server-side
                // CopyObject rename (httpfs has no MoveFile; no data crosses the client); local → the host FS
                // move (FileSystem::MoveFile, atomic). A secretless abfss:// / s3:// still throws cleanly
                // (attach with a SECRET for rename support).
                RenameTableFolder(TablePath(schemaPath, t), TablePath(schemaPath, newName));
                _tableConfigCache.TryRemove(TablePath(schemaPath, t), out _);
                _tableConfigCache.TryRemove(TablePath(schemaPath, newName), out _);
                return;
            }
            case AlterTableKind.SetSortedBy:
            {
                // ALTER TABLE t SET SORTED BY (a, b) / RESET SORTED BY — `columns` ([] = RESET; the doc
                // distinguishes an empty list from an absent one, which the old string arg could not).
                // ONE metadata commit updates the fabricator.sortedBy ordered-write property AND
                // (unpartitioned) the delta.clustering declaration — the ALTER CLUSTER BY analog; a
                // partitioned table takes the property only (clustering + partitioning are mutually
                // exclusive). Immediate/administrative, like set_tblproperties.
                DeltaReader.SetSortedBy(Opener(), TablePath(schemaPath, t), spec.RequireColumns(), default);
                _tableConfigCache.TryRemove(TablePath(schemaPath, t), out _); // the config changed — re-read on next write
                return;
            }
            case AlterTableKind.ColumnType:
            {
                // Type widening, metadata-only (see DeltaReader.ChangeColumnType). `path` is set for a struct
                // member (ALTER COLUMN s.f TYPE …), else the column alone; `c` carries the new type.
                var target = c ?? throw new System.InvalidOperationException(
                    "delta ALTER COLUMN TYPE requires the new type.");
                IReadOnlyList<string> columnPath = spec.Path is { Count: > 0 } p ? p : new[] { spec.RequireColumn() };
                var typePath = TablePath(schemaPath, t);
                DeltaReader.ChangeColumnType(Opener(), typePath, columnPath, target, default);
                _tableConfigCache.TryRemove(typePath, out _);
                return;
            }
            case AlterTableKind.SetPartitionedBy:
                throw Unsupported(
                    "SET/RESET PARTITIONED BY — changing a Delta table's partitioning requires a full "
                    + "rewrite: COPY the data to the table's path with (FORMAT delta, MODE 'overwrite', "
                    + "PARTITION_COLUMNS '…')");
            case AlterTableKind.SetComment:
            {
                // COMMENT ON TABLE → metaData.description. Immediate/administrative, like set_tblproperties
                // and SET SORTED BY: ONE metadata-only commit rather than something buffered into the
                // transaction, because it changes no data and no file.
                DeltaReader.SetTableComment(Opener(), TablePath(schemaPath, t), spec.Comment);
                return;
            }
            case AlterTableKind.SetColumnComment:
            {
                // COMMENT ON COLUMN → the field's metadata.comment in the Delta schema — where the protocol
                // puts a column comment, so Spark reads it back. Rewritten as a surgical JSON edit; see
                // DeltaReader.RewriteColumnComment for why a typed round trip would be unsafe on a
                // column-mapped table.
                DeltaReader.SetColumnComment(Opener(), TablePath(schemaPath, t), spec.RequireColumn(), spec.Comment);
                return;
            }
            case AlterTableKind.SetTableOptions:
            case AlterTableKind.ResetTableOptions:
            {
                // ALTER TABLE t SET (key = value, …) / RESET (key, …) — the per-table write settings, as
                // ONE metadata-only commit. Immediate and administrative, exactly like SET SORTED BY and
                // delta.set_tblproperties next to it: nothing here changes a data file.
                //
                // ⚠ It is the DDL spelling of what `delta.set_tblproperties` already does, and both land
                // in the same place — the `fabricator.parquet.*` table configuration that every later
                // write reads (plain INSERT, the merge-on-read post-image, the copy-on-write rewrite, and
                // OPTIMIZE's compaction output). That is the whole point of persisting them: before they
                // were persisted, a table created `WITH (parquet_compression='zstd')` had its next plain
                // INSERT write SNAPPY, so one table accumulated mixed compression.
                bool reset = spec.Kind == AlterTableKind.ResetTableOptions;
                var names = reset
                    ? (IEnumerable<string>)spec.RequireResetOptions()
                    : spec.RequireOptions().Keys;
                var updates = new List<KeyValuePair<string, string?>>();
                var nameList = names.ToList();
                foreach (var name in nameList)
                {
                    if (name.Equals("iceberg_compat", StringComparison.OrdinalIgnoreCase))
                    {
                        updates.AddRange(IcebergCompatUpdates(reset ? null : spec.RequireOptions()[name], nameList));
                        continue;
                    }
                    // RESET is SET with a null value — the UNSET spelling SetTableProperties already takes,
                    // which is why removing an override needs no second mechanism.
                    var property = TableOptionProperty(name, reset ? "RESET" : "SET");
                    string? value = reset ? null : spec.RequireOptions()[name];
                    if (value is not null && BooleanTableOption(name))
                    {
                        value = value.Trim().ToLowerInvariant() switch
                        {
                            "true" => "true",
                            "false" => "false",
                            _ => throw new ArgumentException(
                                $"ALTER TABLE SET ({name}): expected true or false, got '{value}'."),
                        };
                    }
                    updates.Add(new KeyValuePair<string, string?>(property, value));
                }
                if (updates.Count == 0)
                {
                    return; // the parser cannot produce an empty list; nothing to commit if it somehow does
                }
                var optPath = TablePath(schemaPath, t);
                ThrowIfPendingAppends(optPath, reset ? "ALTER TABLE RESET" : "ALTER TABLE SET");
                long optVersion = DeltaReader.SetTableProperties(Opener(), optPath, updates);
                // Same eviction as set_tblproperties: fabricator.sortedBy and the parquet tuning share
                // ONE config cache, so one removal covers both.
                _tableConfigCache.TryRemove(optPath, out _);
                _log.LogInformation("delta alter {Verb} options {Path}: {Count} option(s) -> v{Version}",
                    reset ? "RESET" : "SET", optPath, updates.Count, optVersion);
                return;
            }
            default:
                throw Unsupported("ALTER TABLE (only ADD/RENAME/DROP COLUMN — top-level or nested struct field — "
                                  + "SET/RESET SORTED BY, SET/RESET table options, RENAME TABLE and "
                                  + "COMMENT ON are supported on Delta)");
        }
    }

    // (ParseJsonPath died at ABI v74 — the field path arrives already parsed, as AlterTableSpec.Path, and
    //  AlterTableSpec.RequirePath() carries the "a path has at least one segment" check it used to make.)

    // ---- catalog-bound custom functions -------------------------------------------------------------
    // The scalar + table kinds are hosted (see Functions); in-out and aggregates deliberately are not — no
    // demand, and each would add a session lifetime to reason about. GenerateTableSql keeps the default
    // interface throw: a sqlgen function must name tables in a SQL dialect this provider does not have.

    /// <summary>
    /// This catalog's catalog-bound custom functions. Lazily built so an ATTACH that never touches a function
    /// pays nothing, and per CATALOG (not static) because a function may capture catalog context — the OneLake
    /// workspace/item and credential resolved at ATTACH, which is what lets a Fabric-API function be called
    /// with no arguments. See docs/fabric-api-functions.md.
    /// </summary>
    private CatalogFunctionSet Functions => _functions ??= BuildFunctionSet();
    private CatalogFunctionSet? _functions;

    private CatalogFunctionSet BuildFunctionSet()
    {
        var scalars = new List<ICatalogScalarFunction>();
        var tables = new List<ICatalogTableFunction>
        {
            new DeltaCatalogInfoFunction(new[]
            {
                new KeyValuePair<string, string>("root", _root),
                new KeyValuePair<string, string>("native_read", _nativeRead ? "true" : "false"),
                new KeyValuePair<string, string>("native_write", _nativeWrite ? "true" : "false"),
                new KeyValuePair<string, string>("scan_units", _scanUnits ? "true" : "false"),
                new KeyValuePair<string, string>("delete_trusts_statistics", _deleteTrustsStatistics ? "true" : "false"),
                new KeyValuePair<string, string>("onelake", FabricLakehouse.IsOneLake(_root) ? "true" : "false"),
            }),
            // The `delta` function namespace — every Delta catalog, every root kind. These replaced the
            // C++-registered fabricator_delta_* fronts and metadata kinds 8-11/13-14 (see DeltaFunctions).
            new DeltaSnapshotsFunction(SnapshotsCore),
            new DeltaChangesFunction(ChangesCore),
            new DeltaDiffFunction(DiffCore),
            new DeltaTblPropertiesFunction(TblPropertiesCore),
            new DeltaSetTblPropertiesFunction(SetTblPropertiesCore),
            new DeltaCheckpointFunction(CheckpointCore),
            new DeltaRestoreFunction(RestoreCore),
            new DeltaGetTxnVersionFunction(GetTxnVersionCore),
            new DeltaSetTxnVersionFunction(SetTxnVersionCore),
        };
        // Fabric REST API functions are registered ONLY on a OneLake root: off Fabric they have no workspace,
        // no item and no REST credential, so advertising them would put functions in the catalog that can only
        // fail. A local/S3 Delta attach therefore shows none of them — asserted as a negative control in
        // test/verify_delta_catalog_functions.test.
        if (FabricLakehouse.IsOneLake(_root))
        {
            // The root names both defaults; parsed once here rather than inside the client, so the Fabric
            // function set stays provider-agnostic and a SQL Server attach can supply the same pair from its
            // `workspace`/`item` ATTACH options (docs/fabric-api-functions.md §9h).
            var (workspace, lakehouse) = FabricLakehouse.ParseOneLake(_root);
            FabricApiFunctions.Register(scalars, tables,
                                        new FabricApiContext(workspace, lakehouse, _fabricCredential));
        }
        return new CatalogFunctionSet(scalars, tables);
    }

    public Schema GetFunctionParamSchema(SchemaPath s, string f) =>
        Functions.ParamSchema(s, f) ?? throw NoFunction(s, f);

    public Schema GetFunctionReturnSchema(SchemaPath s, string f) =>
        Functions.ReturnSchema(s, f) ?? throw NoFunction(s, f);

    public IScalarFunction? GetScalarFunction(SchemaPath s, string f) =>
        Functions.Scalar(s, f) ?? throw NoFunction(s, f);

    public Schema GetFunctionOutputSchema(SchemaPath s, string f, RecordBatch? a = null) =>
        Functions.OutputSchema(s, f, a) ?? throw NoFunction(s, f);

    public ITableFunctionSession TableFnBind(SchemaPath s, string f, RecordBatch? a) =>
        Functions.TableFnBind(s, f, a) ?? throw NoFunction(s, f);

    public IInOutFunctionBinding InOutBind(SchemaPath s, string f, RecordBatch? a, Schema input) => throw NoFunctions();
    public IAggregateSession AggOpen(SchemaPath s, string f) => throw NoFunctions();

    private static NotSupportedException NoFunctions() => new("delta provider: no catalog functions.");

    // Names the function, because a lookup miss here means the host registered a declaration this catalog
    // cannot serve — i.e. the declaration list and the registry disagree, which is a bug in OUR wiring, not
    // user error. A bare "no catalog functions" would send the reader looking in the wrong place.
    private static NotSupportedException NoFunction(SchemaPath schema, string func) =>
        new($"delta provider: no catalog function {schema}.\"{func}\".");

    // Catalog teardown (DETACH, or a transient ExternalTableRouting/COPY catalog's finally): sweep any
    // transactions still in the manager — their held EW transactions abort and their buffered batches
    // release. Ordinary lifecycles never leave one behind (the host commits/rolls back every transaction
    // that touched the catalog); this covers a detach with a transaction in flight, which under the old
    // STATIC registry simply leaked until the 4096-entry panic clear.
    public void Dispose()
    {
        lock (_withCredentials)
        {
            _withCredentials.Remove(this);
        }
        foreach (var txn in _txns.Drain())
        {
            try { txn.Complete(commit: false); }
            catch { /* teardown backstop — never let cleanup throw */ }
        }
    }

    // ---- Arrow metadata-stream helpers (mirror DaxCatalog) ----
    private static IArrowArrayStream SingleColumn(string name, IReadOnlyList<string> values)
    {
        var schema = new Schema(new[] { new Field(name, StringType.Default, nullable: true) }, null);
        var b = new StringArray.Builder();
        foreach (var v in values) { b.Append(v); }
        return new InMemoryArrayStream(schema, new[] { new RecordBatch(schema, new IArrowArray[] { b.Build() }, values.Count) });
    }

    private static IArrowArrayStream TwoColumn(string n0, IReadOnlyList<string> c0, string n1, IReadOnlyList<string> c1)
    {
        var schema = new Schema(new[]
        {
            new Field(n0, StringType.Default, nullable: true),
            new Field(n1, StringType.Default, nullable: true),
        }, null);
        static IArrowArray Build(IReadOnlyList<string> vals)
        {
            var b = new StringArray.Builder();
            foreach (var v in vals) { b.Append(v); }
            return b.Build();
        }
        return new InMemoryArrayStream(schema,
            new[] { new RecordBatch(schema, new[] { Build(c0), Build(c1) }, c0.Count) });
    }

    private static IArrowArrayStream ThreeColumn(string n0, IReadOnlyList<string> c0, string n1,
                                                 IReadOnlyList<string> c1, string n2, IReadOnlyList<string> c2)
    {
        var schema = new Schema(new[]
        {
            new Field(n0, StringType.Default, nullable: true),
            new Field(n1, StringType.Default, nullable: true),
            new Field(n2, StringType.Default, nullable: true),
        }, null);
        static IArrowArray Build(IReadOnlyList<string> vals)
        {
            var b = new StringArray.Builder();
            foreach (var v in vals) { b.Append(v); }
            return b.Build();
        }
        return new InMemoryArrayStream(schema,
            new[] { new RecordBatch(schema, new[] { Build(c0), Build(c1), Build(c2) }, c0.Count) });
    }

}
