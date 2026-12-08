// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Fabricator.Bridge;

/// <summary>
/// The Delta provider's view of a <c>CREATE TABLE [AS] ... WITH (key='value', ...)</c> options clause
/// (the flat JSON object the host passes on create_table/begin_bulk, ABI v67). Three kinds of keys:
///
/// <para><b>Write tuning (CTAS only)</b> — <c>parquet_compression</c>/<c>compression</c>,
/// <c>parquet_row_group_size</c>/<c>row_group_size</c>, <c>parquet_bloom_filter_columns</c>/
/// <c>bloom_filter_columns</c> (DuckLake-parity names + our bare aliases): applied to THIS statement's
/// write, winning over the <c>delta_write_options</c> session setting and the ATTACH defaults. Rejected
/// on an empty CREATE (there is no write to tune; persist a property or use the setting instead).</para>
///
/// <para><b>Per-table create-flag overrides</b> — <c>deletion_vectors</c>, <c>column_mapping</c>,
/// <c>row_tracking</c>, <c>change_data_feed</c>, <c>in_commit_timestamps</c>, <c>variant_shredding</c>: the same values as the
/// ATTACH options, overriding the catalog default for THIS table's creation (e.g. the
/// protocol-1.0 recipe <c>WITH (deletion_vectors=false, column_mapping='none')</c> without a dedicated
/// ATTACH).</para>
///
/// <para><b>Table properties</b> — <c>delta.*</c> / <c>fabricator.*</c> keys (quote dotted keys in SQL:
/// <c>WITH ("delta.isolationLevel"='Serializable')</c>): stamped into the CREATE's table configuration
/// (one commit — no create-then-set_tblproperties two-step). Original key case is preserved (Delta
/// config keys are case-sensitive). Feature-enabling spellings are rejected with a pointer to the
/// explicit override keys (one spelling per feature, with the protocol-declaration wiring).</para>
///
/// Unknown keys are REJECTED — a WITH option is never silently ignored. <c>table_type='DELTA'</c> and
/// <c>format='parquet'</c> are accepted as validated no-ops (the Iceberg-style DDL shape).
/// </summary>
internal sealed record DeltaWithOptions
{
    public string? Compression { get; init; }
    public int? RowGroupSize { get; init; }

    /// <summary>Target BYTES per row group — DuckDB <c>ROW_GROUP_SIZE_BYTES</c>, EW <c>RowGroupMaxBytes</c>.</summary>
    public long? RowGroupSizeBytes { get; init; }

    /// <summary>Start a new file after this many row groups (DuckDB <c>ROW_GROUPS_PER_FILE</c>). Native only.</summary>
    public long? RowGroupsPerFile { get; init; }

    /// <summary>Max DISTINCT VALUES per dictionary (DuckDB <c>DICTIONARY_SIZE_LIMIT</c>). Native only — ⚠ NOT
    /// EW's <c>DictionaryPageSizeLimit</c>, which is a BYTE limit (DuckDB spells that
    /// <c>string_dictionary_page_size_limit</c>).</summary>
    public long? DictionarySizeLimit { get; init; }

    /// <summary>Roll to a new data file once one reaches this many bytes (DuckDB <c>FILE_SIZE_BYTES</c>).
    /// Native only.</summary>
    public long? FileSizeBytes { get; init; }

    /// <summary>Parquet format version (DuckDB <c>PARQUET_VERSION</c>, EW <c>DataPageVersion</c>).</summary>
    public DeltaParquetVersion ParquetVersion { get; init; } = DeltaParquetVersion.Default;

    /// <summary>Native codec level (DuckDB <c>COMPRESSION_LEVEL</c> / engineered-wood
    /// <c>CustomCompressionLevel</c>). The valid range is the CODEC's, not ours — zstd 1–22, gzip 1–9 — so
    /// the engine validates it and we do not duplicate the table.</summary>
    public int? CompressionLevel { get; init; }

    /// <summary>Bloom-filter target false-positive rate. ⚠ The engines DISAGREE on the default (DuckDB 0.01,
    /// engineered-wood 0.05), so leaving it unset does not make the two write equivalent files.</summary>
    public double? BloomFilterFpp { get; init; }
    public IReadOnlyList<string>? BloomFilterColumns { get; init; }

    public bool? DeletionVectors { get; init; }
    public EngineeredWood.DeltaLake.Schema.ColumnMappingMode? ColumnMapping { get; init; }
    public bool? RowTracking { get; init; }
    public bool? ChangeDataFeed { get; init; }
    public bool? InCommitTimestamps { get; init; }

    /// <summary>Whether a table with a VARIANT column enables shredded variant files
    /// (<c>delta.enableVariantShredding</c>). Null = the catalog default, which is on.</summary>
    public bool? VariantShredding { get; init; }

    /// <summary>delta.* / fabricator.* extras, original key case, merged into the CREATE config LAST
    /// (a WITH property wins over a derived key, e.g. delta.isolationLevel).</summary>
    public IReadOnlyDictionary<string, string>? Properties { get; init; }

    public bool HasWriteTuning => Compression is not null || RowGroupSize is not null
                                  || RowGroupSizeBytes is not null || RowGroupsPerFile is not null
                                  || DictionarySizeLimit is not null || FileSizeBytes is not null
                                  || ParquetVersion != DeltaParquetVersion.Default
                                  || CompressionLevel is not null || BloomFilterFpp is not null
                                  || BloomFilterColumns is not null;

    public bool HasCreateFlagOverride => DeletionVectors is not null || ColumnMapping is not null
                                         || RowTracking is not null || ChangeDataFeed is not null
                                         || InCommitTimestamps is not null || VariantShredding is not null;

    /// <summary>Parses + validates the WITH-options JSON; null for absent/empty. Throws a clear error for
    /// unknown keys, guarded keys, and malformed values.</summary>
    public static DeltaWithOptions? Parse(string? optionsJson)
    {
        if (string.IsNullOrWhiteSpace(optionsJson))
        {
            return null;
        }
        string? compression = null;
        int? rowGroup = null;
        long? rowGroupBytes = null, rowGroupsPerFile = null, dictLimit = null, fileBytes = null;
        int? compressionLevel = null;
        double? bloomFpp = null;
        DeltaParquetVersion parquetVersion = DeltaParquetVersion.Default;
        IReadOnlyList<string>? bloom = null;
        bool? dv = null, rt = null, cdf = null, ict = null, vs = null;
        EngineeredWood.DeltaLake.Schema.ColumnMappingMode? cm = null;
        string? icebergCompat = null;
        Dictionary<string, string>? props = null;

        using var doc = JsonDocument.Parse(optionsJson);
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            string key = p.Name;
            string value = p.Value.ValueKind == JsonValueKind.String
                ? p.Value.GetString() ?? string.Empty
                : p.Value.ToString();
            switch (key.ToLowerInvariant())
            {
                case "parquet_compression":
                case "compression":
                    compression = value;
                    break;
                case "parquet_row_group_size":
                case "row_group_size":
                    rowGroup = ParseIntValue(key, value);
                    break;
                case "parquet_bloom_filter_columns":
                case "bloom_filter_columns":
                    bloom = SplitList(value);
                    break;
                case "parquet_row_group_size_bytes":
                case "row_group_size_bytes":
                    rowGroupBytes = ParseLongValue(key, value);
                    break;
                case "parquet_row_groups_per_file":
                case "row_groups_per_file":
                    rowGroupsPerFile = ParseLongValue(key, value);
                    break;
                case "parquet_dictionary_size_limit":
                case "dictionary_size_limit":
                    dictLimit = ParseLongValue(key, value);
                    break;
                case "parquet_file_size_bytes":
                case "file_size_bytes":
                    fileBytes = ParseLongValue(key, value);
                    break;
                case "parquet_compression_level":
                case "compression_level":
                    compressionLevel = (int)ParseLongValue(key, value);
                    break;
                case "parquet_bloom_filter_false_positive_ratio":
                case "bloom_filter_false_positive_ratio":
                    bloomFpp = ParseFppValue(key, value);
                    break;
                case "parquet_version":
                    parquetVersion = value.Trim().ToLowerInvariant() switch
                    {
                        "v1" or "1" => DeltaParquetVersion.V1,
                        "v2" or "2" => DeltaParquetVersion.V2,
                        _ => throw new ArgumentException(
                            $"WITH parquet_version: unknown version '{value}' (expected 'V1' or 'V2')."),
                    };
                    break;
                case "deletion_vectors":
                    dv = ParseBoolValue(key, value);
                    break;
                case "row_tracking":
                    rt = ParseBoolValue(key, value);
                    break;
                case "change_data_feed":
                    cdf = ParseBoolValue(key, value);
                    break;
                case "in_commit_timestamps":
                    ict = ParseBoolValue(key, value);
                    break;
                case "variant_shredding":
                    vs = ParseBoolValue(key, value);
                    break;
                case "iceberg_compat":
                    // A plain property, like type_widening: engineered-wood declares the icebergCompatV<n> writer
                    // feature at create from it, turns on column mapping ('name') when the table leaves it out (and
                    // row tracking for V3), refuses what the version forbids (V1/V2: deletion vectors), and writes
                    // the partition columns INTO the data files. Microsoft Fabric's OneLake recommends it for the
                    // virtual Iceberg metadata it derives from a Delta table (docs/iceberg-provider.md §0k).
                    string? icebergKey = value.Trim().ToLowerInvariant() switch
                    {
                        "v1" or "1" => EngineeredWood.DeltaLake.Schema.IcebergCompat.EnableV1Key,
                        "v2" or "2" => EngineeredWood.DeltaLake.Schema.IcebergCompat.EnableV2Key,
                        "v3" or "3" => EngineeredWood.DeltaLake.Schema.IcebergCompat.EnableV3Key,
                        "none" or "false" => null,
                        _ => throw new ArgumentException(
                            $"WITH iceberg_compat: unknown version '{value}' (expected 'v1', 'v2', 'v3' or 'none')."),
                    };
                    if (icebergKey is not null)
                    {
                        props ??= new Dictionary<string, string>(StringComparer.Ordinal);
                        props[icebergKey] = "true";
                        icebergCompat = value;
                    }
                    break;
                case "type_widening":
                    // A plain property: engineered-wood declares the typeWidening feature at create from it.
                    props ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    props[EngineeredWood.DeltaLake.Schema.TypeWidening.EnableKey] =
                        ParseBoolValue(key, value) ? "true" : "false";
                    break;
                case "column_mapping":
                    cm = value.Trim().ToLowerInvariant() switch
                    {
                        "id" => EngineeredWood.DeltaLake.Schema.ColumnMappingMode.Id,
                        "name" => EngineeredWood.DeltaLake.Schema.ColumnMappingMode.Name,
                        "none" => EngineeredWood.DeltaLake.Schema.ColumnMappingMode.None,
                        _ => throw new ArgumentException(
                            $"WITH column_mapping: unknown mode '{value}' (expected 'id', 'name', or 'none')."),
                    };
                    break;
                case "table_type":
                    // The Iceberg-style DDL shape: accepted as a validated no-op (this catalog IS Delta).
                    if (!value.Equals("delta", StringComparison.OrdinalIgnoreCase)
                        && !value.Equals("deltalake", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ArgumentException(
                            $"WITH table_type: '{value}' is not supported by the delta provider "
                            + "(only 'DELTA'; ICEBERG has no writer).");
                    }
                    break;
                case "format":
                    if (!value.Equals("parquet", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ArgumentException(
                            $"WITH format: '{value}' is not supported (Delta data files are parquet).");
                    }
                    break;
                case "location":
                    throw new ArgumentException(
                        "WITH location is not supported on a Delta catalog — the table's path IS its "
                        + "identity (<catalog root>/<schema>/<table>); ATTACH the desired root instead.");
                case "partitioned_by":
                case "partition_by":
                case "sorted_by":
                case "sort_by":
                    throw new ArgumentException(
                        $"WITH {key}: use the native clause instead — "
                        + "CREATE TABLE ... PARTITIONED BY (cols) / SORTED BY (cols).");
                default:
                    if (key.StartsWith("delta.", StringComparison.OrdinalIgnoreCase)
                        || key.StartsWith("fabricator.", StringComparison.OrdinalIgnoreCase))
                    {
                        GuardPropertyKey(key);
                        props ??= new Dictionary<string, string>(StringComparer.Ordinal);
                        // DuckDB's parser LOWERCASES every WITH option key (transformer.cpp
                        // TransformTableOptions — quoting does not help), but Delta config keys are
                        // case-sensitive — re-case the well-known keys to their spec spelling. An unknown
                        // key stays as given (all-lowercase); for a case-sensitive CUSTOM key use
                        // delta.set_tblproperties (its JSON preserves case).
                        props[CanonicalPropertyKey(key)] = value;
                        break;
                    }
                    throw new ArgumentException(
                        $"unknown CREATE TABLE WITH option '{key}' for the delta provider (supported: "
                        + "parquet_compression, parquet_row_group_size, parquet_row_group_size_bytes, "
                        + "parquet_row_groups_per_file, parquet_dictionary_size_limit, "
                        + "parquet_file_size_bytes, parquet_version, parquet_compression_level, "
                        + "parquet_bloom_filter_false_positive_ratio, parquet_bloom_filter_columns, "
                        + "deletion_vectors, column_mapping, row_tracking, change_data_feed, "
                        + "in_commit_timestamps, variant_shredding, type_widening, iceberg_compat, table_type, format, and quoted "
                        + "delta.*/fabricator.* "
                        + "table properties).");
            }
        }
        // Every IcebergCompat version requires column mapping. engineered-wood turns on 'name' when the table leaves the
        // mode out, but our column_mapping = 'none' reaches it as "not given" (its argument cannot say "explicitly
        // off"), so it would turn mapping on against the statement: refuse the contradiction here instead.
        if (icebergCompat is not null && cm == EngineeredWood.DeltaLake.Schema.ColumnMappingMode.None)
        {
            throw new ArgumentException(
                $"WITH iceberg_compat = '{icebergCompat}' requires column mapping ('id' or 'name'); "
                + "column_mapping = 'none' contradicts it (leave it out for 'name').");
        }
        // UniForm for Iceberg needs IcebergCompat V1 or V2 (EW's converter refuses V3, #1130, and a table without
        // IcebergCompat). The converter runs AFTER the commit and reports a failure only as a log warning, so a
        // table that cannot be converted is refused here, before anything is written.
        if (props is not null && props.TryGetValue(UniversalFormatKey, out var formats)
            && Array.Exists(formats.Split(','), f => f.Trim().Equals("iceberg", StringComparison.OrdinalIgnoreCase)))
        {
            string? v = icebergCompat?.Trim().ToLowerInvariant();
            if (v is not ("v1" or "1" or "v2" or "2"))
            {
                throw new ArgumentException(
                    $"WITH \"{UniversalFormatKey}\" = 'iceberg' needs iceberg_compat = 'v1' or 'v2'"
                    + (v is null ? "." : $" (got '{icebergCompat}': converting a V3 table to Iceberg is not supported yet)."));
            }
        }
        return new DeltaWithOptions
        {
            Compression = compression,
            RowGroupSize = rowGroup,
            RowGroupSizeBytes = rowGroupBytes,
            RowGroupsPerFile = rowGroupsPerFile,
            DictionarySizeLimit = dictLimit,
            FileSizeBytes = fileBytes,
            CompressionLevel = compressionLevel,
            BloomFilterFpp = bloomFpp,
            ParquetVersion = parquetVersion,
            BloomFilterColumns = bloom,
            DeletionVectors = dv,
            ColumnMapping = cm,
            RowTracking = rt,
            ChangeDataFeed = cdf,
            InCommitTimestamps = ict,
            VariantShredding = vs,
            Properties = props,
        };
    }

    // The canonical (spec-cased) spellings of the well-known Delta/fabricator table properties — the
    // WITH keys arrive lowercased (DuckDB parser), and Spark/Delta read config keys CASE-SENSITIVELY.
    private static readonly Dictionary<string, string> CanonicalKeys = BuildCanonicalKeys(
        "delta.isolationLevel",
        "delta.appendOnly",
        "delta.targetFileSize",
        "delta.checkpointInterval",
        "delta.logRetentionDuration",
        // Not a protocol feature despite the delta.enable* spelling — see GuardPropertyKey.
        "delta.enableExpiredLogCleanup",
        "delta.deletedFileRetentionDuration",
        "delta.setTransactionRetentionDuration",
        "delta.dataSkippingNumIndexedCols",
        "delta.dataSkippingStatsColumns",
        "delta.parquet.compression.codec",
        "delta.tuneFileSizesForRewrites",
        "fabricator.targetCubeSize");

    // UniForm: a plain property (Iceberg conversion rides on iceberg_compat), passed through as quoted.
    private const string UniversalFormatKey = "delta.universalFormat.enabledFormats";

    private static Dictionary<string, string> BuildCanonicalKeys(params string[] keys)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in keys)
        {
            map[k] = k;
        }
        return map;
    }

    private static string CanonicalPropertyKey(string key)
        => CanonicalKeys.TryGetValue(key, out var canonical) ? canonical : key;

    // One spelling per feature: the delta.enable*/delta.columnMapping.* property spellings need
    // protocol-declaration wiring the explicit WITH keys already have — reject with the pointer
    // (mirrors the delta.set_tblproperties guard). fabricator.sortedBy has a native clause.
    private static void GuardPropertyKey(string key)
    {
        // ⚠ `delta.enable*` is a PREFIX, not a category: it matches every property that happens to start
        // with the word, and not all of them declare a protocol feature. `delta.enableExpiredLogCleanup` is
        // the counter-example — a plain behaviour switch for log retention, with no reader/writer feature
        // behind it and therefore no explicit WITH key to point the user at. Refusing it left the property
        // unsettable from `WITH` and the error naming four alternatives, none of which do what it does.
        // Found by RUNNING the README example that documents it.
        if (key.StartsWith("delta.enableIcebergCompat", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"WITH \"{key}\": use the iceberg_compat WITH key instead ('v1' / 'v2' / 'v3').");
        }
        if (key.StartsWith("delta.enable", StringComparison.OrdinalIgnoreCase)
            && !key.Equals("delta.enableExpiredLogCleanup", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"WITH \"{key}\": feature-enabling properties need a protocol declaration — use the "
                + "explicit WITH keys instead (deletion_vectors / row_tracking / change_data_feed / "
                + "in_commit_timestamps / variant_shredding / type_widening / iceberg_compat).");
        }
        if (key.StartsWith("delta.columnMapping", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"WITH \"{key}\": use the column_mapping WITH key instead ('id' / 'name' / 'none').");
        }
        if (key.StartsWith("delta.rowTracking.", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"WITH \"{key}\": the materialized row-tracking columns are declared automatically by "
                + "row_tracking=true (or the deletion_vectors default).");
        }
        if (key.Equals("fabricator.sortedBy", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "WITH \"fabricator.sortedBy\": use the native CREATE TABLE ... SORTED BY (cols) clause "
                + "(it also declares the liquid-clustering domain).");
        }
    }

    // 't'/'f': a bare `true`/`false` literal parses as CAST('t'/'f' AS BOOLEAN) (the postgres parser),
    // and the host's constant extraction unwraps one CAST level — so the boolean arrives as its postgres
    // text form.
    private static bool ParseBoolValue(string key, string value) => value.Trim().ToLowerInvariant() switch
    {
        "true" or "t" or "1" => true,
        "false" or "f" or "0" => false,
        _ => throw new ArgumentException($"WITH {key}: expected a boolean (true/false), got '{value}'."),
    };

    private static long ParseLongValue(string key, string value)
        => long.TryParse(value, System.Globalization.NumberStyles.Integer,
                         System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= 0
            ? v
            : throw new ArgumentException($"WITH {key}: expected a non-negative integer, got '{value}'.");

    /// <summary>A probability in (0, 1). ⚠ Both ends are REFUSED rather than clamped: 0 asks for a
    /// zero-false-positive filter (impossible — DuckDB's own binder rejects it) and 1 asks for a filter that
    /// matches everything, i.e. a silently useless one that still costs bytes to write and read.</summary>
    private static double ParseFppValue(string key, string value)
        => double.TryParse(value, System.Globalization.NumberStyles.Float,
                           System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 && v < 1
            ? v
            : throw new ArgumentException(
                $"WITH {key}: expected a false-positive rate between 0 and 1 (exclusive), got '{value}'.");

    private static int ParseIntValue(string key, string value)
    {
        if (!long.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer,
                           System.Globalization.CultureInfo.InvariantCulture, out var n)
            || n < 1 || n > int.MaxValue)
        {
            throw new ArgumentException($"WITH {key}: expected a positive integer, got '{value}'.");
        }
        return (int)n;
    }

    private static IReadOnlyList<string> SplitList(string value)
    {
        var parts = new List<string>();
        foreach (var s in value.Split(','))
        {
            var t = s.Trim();
            if (t.Length > 0)
            {
                parts.Add(t);
            }
        }
        return parts;
    }
}
