// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow;
using EngineeredWood.DeltaLake.Log;
using EngineeredWood.DeltaLake.UniForm.Iceberg;
using ArrowTypes = Apache.Arrow.Types;
using DeltaSchema = EngineeredWood.DeltaLake.Schema;
using EngineeredWood.IO;
using Microsoft.Extensions.Logging;

namespace Fabricator.Bridge;

/// <summary>A table file system that knows the absolute location of its table root.</summary>
internal interface ITableRootLocation
{
    /// <summary>The root as readers of the table reach it (<c>s3://b/t</c>, <c>D:/lake/t</c>, ...).</summary>
    string RootLocation { get; }
}

/// <summary>
/// UniForm for Iceberg: engineered-wood's <see cref="IcebergUniversalFormatConverter"/> on every table this
/// provider opens, so a table with <c>delta.universalFormat.enabledFormats = 'iceberg'</c> gets its Iceberg metadata
/// (<c>metadata/vN.metadata.json</c>, Hadoop layout) after each commit. Without a registered converter EW refuses
/// every write to such a table (DELTA_UNIVERSAL_FORMAT_NOT_MAINTAINED).
/// </summary>
/// <remarks>
/// <para>The converter runs only for a table that enables the format, so a table without it costs nothing: the
/// EW converter is built on the first conversion.</para>
/// <para>Local and <c>s3://</c> roots only. OneLake writes its own Iceberg metadata into the same <c>metadata/</c>
/// folder, first, and EW's converter then refuses (measured, see <see cref="OneLakeConvertsItself"/>): there no
/// converter is registered and writes are allowed, since OneLake converts. Plain ADLS gets neither, so EW's refusal
/// stands there.</para>
/// <para>The converter writes through the TABLE's own file system, so its <c>vN.metadata.json</c> commit is guarded
/// exactly as the Delta commit is (a conditional PUT on s3 when the ATTACH names a secret).</para>
/// </remarks>
internal static class DeltaUniForm
{
    /// <summary>The converters for a table opened on <paramref name="fs"/>; empty where none is supported.</summary>
    internal static IReadOnlyList<IUniversalFormatConverter> ConvertersFor(ITableFileSystem? fs)
    {
        if (fs is not ITableRootLocation r || !Supported(r.RootLocation))
            return [];
        return [new LazyIcebergConverter(fs, r.RootLocation)];
    }

    internal static bool Supported(string root) =>
        root.StartsWith("s3://", StringComparison.OrdinalIgnoreCase) || !root.Contains("://");

    /// <summary>
    /// Whether the table lives on Fabric's OneLake, which regenerates a table's Iceberg metadata itself after each
    /// commit (XTable, in the same <c>metadata/</c> folder): there a write to a UniForm table is allowed without a
    /// converter of ours.
    /// </summary>
    /// <remarks>MEASURED 2026-12-08 (docs/iceberg-provider.md §0l): with EW's converter registered on OneLake, OneLake
    /// had written <c>v1.metadata.json</c> before the first conversion, and EW refused every conversion (OneLake's
    /// metadata names the table by GUID over abfs://, the table is reached by name over abfss://). So no converter is
    /// registered there; without this, EW refuses every write to such a table (a Databricks / Spark UniForm table).
    /// Plain ADLS keeps the refusal: nothing converts there.</remarks>
    internal static bool OneLakeConvertsItself(ITableFileSystem? fs) =>
        fs is ITableRootLocation r
        && (r.RootLocation.StartsWith("onelake://", StringComparison.OrdinalIgnoreCase)
            || r.RootLocation.Contains("@onelake.dfs.fabric.microsoft.com", StringComparison.OrdinalIgnoreCase));

    // ---- VARIANT on a table that must convert to Iceberg ----

    /// <summary>
    /// What a table with <paramref name="configuration"/> enables that cannot hold a VARIANT column, and why; null
    /// when it can hold one.
    /// </summary>
    /// <remarks>
    /// <para>Two cases. UNIFORM FOR ICEBERG (any IcebergCompat version): engineered-wood's converter refuses the type
    /// (<c>IcebergSchemaConversion</c>: "has the Delta type 'variant', which this converter does not map", listed
    /// in its <c>doc/known-issues.md</c>), and it runs AFTER the commit, so the Delta write succeeds, every commit
    /// logs a warning and no Iceberg metadata is ever written (measured on 0.2.25 and on EW v0.5.0). ICEBERGCOMPATV2:
    /// the Delta protocol allows only byte, short, integer, long, float, double, decimal, string, binary, boolean,
    /// timestamp, timestampNTZ, date, array, map and struct, and delta-spark refuses variant
    /// (<c>CheckTypeInV2AllowList</c>); engineered-wood does not check it (its known-issues says so).</para>
    /// <para>V1 has no type allow-list beyond array/map/void (protocol and delta-spark), and V3 allows variant, so
    /// neither is refused without UniForm. Retire the UniForm half when engineered-wood's converter maps variant
    /// to Iceberg v3's variant.</para>
    /// </remarks>
    internal static (string Feature, string Why)? VariantRefusal(IReadOnlyDictionary<string, string>? configuration)
    {
        foreach (var format in DeltaSchema.UniversalFormat.GetEnabledFormats(configuration))
        {
            if (format.Trim().Equals("iceberg", StringComparison.OrdinalIgnoreCase))
            {
                return ("UniForm for Iceberg (\"delta.universalFormat.enabledFormats\" = 'iceberg')",
                        "engineered-wood's Iceberg conversion does not convert VARIANT, so every commit would leave "
                        + "the table without Iceberg metadata. iceberg_compat = 'v3' without UniForm allows VARIANT");
            }
        }
        if (DeltaSchema.IcebergCompat.GetVersion(configuration) == DeltaSchema.IcebergCompatVersion.V2)
        {
            return ("iceberg_compat 'v2'",
                    "IcebergCompatV2 allows only byte, short, integer, long, float, double, decimal, string, binary, "
                    + "boolean, timestamp, timestamp_ntz, date, array, map and struct (Delta protocol). "
                    + "iceberg_compat = 'v3' allows VARIANT");
        }
        return null;
    }

    /// <summary>Refuses a statement that puts the VARIANT column <paramref name="column"/> (null: none) into a table
    /// with <paramref name="configuration"/> (see <see cref="VariantRefusal"/>).</summary>
    internal static void RefuseVariantColumn(
        string? column, IReadOnlyDictionary<string, string>? configuration, string statement)
    {
        if (column is not null && VariantRefusal(configuration) is { } r)
        {
            throw new NotSupportedException(
                $"{statement}: a table with {r.Feature} cannot hold the VARIANT column '{column}': {r.Why}.");
        }
    }

    /// <summary>Refuses table properties that turn on (in <paramref name="set"/>) what cannot hold the table's
    /// VARIANT column <paramref name="column"/> (null: the table has none). Only what the statement SETS counts:
    /// a table that already holds both (written elsewhere) can still be changed, e.g. to switch UniForm off.</summary>
    internal static void RefuseEnablingOverVariant(
        IReadOnlyDictionary<string, string> set, string? column, string statement)
    {
        if (column is not null && VariantRefusal(set) is { } r)
        {
            throw new NotSupportedException(
                $"{statement}: cannot turn on {r.Feature} on a table with the VARIANT column '{column}': {r.Why}.");
        }
    }

    /// <summary>The first VARIANT column of <paramref name="schema"/> at any depth (dotted path), or null.</summary>
    internal static string? FirstVariantColumn(Schema schema)
    {
        foreach (var field in schema.FieldsList)
        {
            if (VariantPath(field, field.Name) is { } path)
            {
                return path;
            }
        }
        return null;
    }

    private static string? VariantPath(Field field, string path)
    {
        if (VariantMarker.IsVariantArrowField(field))
        {
            return path;
        }
        switch (field.DataType)
        {
            case ArrowTypes.StructType st:
                foreach (var child in st.Fields)
                {
                    if (VariantPath(child, path + "." + child.Name) is { } p)
                    {
                        return p;
                    }
                }
                return null;
            case ArrowTypes.MapType map:
                return VariantPath(map.KeyField, path + ".key") ?? VariantPath(map.ValueField, path + ".value");
            case ArrowTypes.ListType list:
                return VariantPath(list.ValueField, path + ".element");
            default:
                return null;
        }
    }

    /// <summary>The first VARIANT column of the Delta schema <paramref name="schema"/> (dotted path), or null.</summary>
    internal static string? FirstVariantColumn(DeltaSchema.StructType schema)
    {
        foreach (var field in schema.Fields)
        {
            if (VariantPath(field.Type, field.Name) is { } path)
            {
                return path;
            }
        }
        return null;
    }

    private static string? VariantPath(DeltaSchema.DeltaDataType type, string path) => type switch
    {
        DeltaSchema.PrimitiveType p when p.TypeName.Equals("variant", StringComparison.OrdinalIgnoreCase) => path,
        DeltaSchema.StructType st => FirstOf(st, path),
        DeltaSchema.ArrayType a => VariantPath(a.ElementType, path + ".element"),
        DeltaSchema.MapType m => VariantPath(m.KeyType, path + ".key") ?? VariantPath(m.ValueType, path + ".value"),
        _ => null,
    };

    private static string? FirstOf(DeltaSchema.StructType st, string path)
    {
        foreach (var child in st.Fields)
        {
            if (VariantPath(child.Type, path + "." + child.Name) is { } p)
            {
                return p;
            }
        }
        return null;
    }

    private static readonly ILogger Log = FabricatorLog.CreateLogger("Fabricator.Delta.UniForm");

    private sealed class LazyIcebergConverter(ITableFileSystem fs, string location) : IUniversalFormatConverter
    {
        private IcebergUniversalFormatConverter? _inner;

        public string Format => "iceberg";

        public ValueTask ConvertAsync(UniversalFormatConversionContext context, CancellationToken cancellationToken)
        {
            // What each conversion did: EW replays every Delta commit since the last conversion as its own Iceberg
            // snapshot, and falls back to ONE snapshot (Full) for a reason it names. A failure arrives separately,
            // through OnPostCommitMaintenanceFailure (a warning). SYNCHRONOUS: it runs on the committing call, and
            // a throw here is reported as the conversion's failure although the Iceberg commit has landed.
            _inner ??= new IcebergUniversalFormatConverter(
                new StorageResolver().Register(location, fs), location,
                new IcebergConversionOptions
                {
                    OnConverted = r => Log.LogInformation(
                        "delta uniform {Location}: iceberg v{From} -> v{To} {Mode} ({Reason}), {Snapshots} snapshot(s)",
                        location, r.FromVersion?.ToString() ?? "none", r.ToVersion, r.Mode, r.FullConversionReason,
                        r.SnapshotsAdded),
                });
            return _inner.ConvertAsync(context, cancellationToken);
        }
    }
}
