// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EngineeredWood.DeltaLake.Log;
using EngineeredWood.DeltaLake.UniForm.Iceberg;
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
