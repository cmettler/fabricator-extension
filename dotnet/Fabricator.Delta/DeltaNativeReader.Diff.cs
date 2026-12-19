// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Microsoft.Extensions.Logging;

namespace Fabricator.Bridge;

/// <summary>
/// <c>cat.delta.diff</c>: the rows that differ between two versions of a table, for a table WITHOUT a change data
/// feed (a Fabric Warehouse publishes its tables to OneLake as Delta with no change data feed, no row tracking and
/// no commitInfo, docs/ivm/07).
/// </summary>
/// <remarks>
/// <para>Exact as a bag difference by construction: a file that is in both versions with the same deletion vector
/// holds the same live rows in both, so the table at the end minus the table before equals the live rows of the
/// files that CHANGED, read at the end, minus those read before. A file changed when it was added, removed, or
/// re-added under the same path with another deletion vector (Delta's merge-on-read DELETE/UPDATE). Both sides are
/// read through the ordinary native scan (deletion vectors, column mapping, partition values), each at its own
/// version, and DuckDB takes EXCEPT ALL both ways. Rows a copy-on-write DML or OPTIMIZE rewrote unchanged are in
/// both sides and cancel, so the result holds only real changes, at the price of reading the rewritten files.</para>
/// <para>Not a replay: no <c>_commit_version</c>, and a row deleted and inserted again inside the range is not
/// there. Refused when the table's columns (names or types) differ between the two versions: which columns to
/// compare would be a guess.</para>
/// </remarks>
internal static partial class DeltaNativeReader
{
    internal const string ChangeTypeColumn = "_change_type";

    private const string DiffBeforeInput = "__fabricator_diff_before";
    private const string DiffEndInput = "__fabricator_diff_end";

    /// <summary>The result schema of <c>delta.diff</c>: the table's columns and <see cref="ChangeTypeColumn"/>.</summary>
    internal static Schema DiffSchema(Schema table)
    {
        var fields = new List<Field>(table.FieldsList)
        {
            new Field(ChangeTypeColumn, StringType.Default, nullable: false),
        };
        return new Schema(fields, table.Metadata);
    }

    /// <summary>The rows that differ between the table at <paramref name="beforeVersion"/> (-1: before it existed,
    /// i.e. empty) and at <paramref name="endVersion"/>, each with <see cref="ChangeTypeColumn"/> 'insert' or
    /// 'delete'. The caller owns the stream.</summary>
    internal static IArrowArrayStream ReadDiff(nint opener, string path, long beforeVersion, long endVersion)
    {
        var endValue = endVersion.ToString(CultureInfo.InvariantCulture);
        var endSchema = DeltaReader.GetSchemaAt(opener, path, "version", endValue);
        var end = Prepare(opener, path, endSchema, spec: null, System.Array.Empty<object?>(), "version", endValue);
        Prepared? before = null;
        if (beforeVersion >= 0)
        {
            var beforeValue = beforeVersion.ToString(CultureInfo.InvariantCulture);
            var beforeSchema = DeltaReader.GetSchemaAt(opener, path, "version", beforeValue);
            before = Prepare(opener, path, beforeSchema, spec: null, System.Array.Empty<object?>(), "version",
                             beforeValue);
            RefuseChangedColumns(before.Listing, end.Listing, beforeVersion, endVersion);
        }

        var beforeFiles = before?.Listing.Files ?? System.Array.Empty<DeltaReader.NativeScanFile>();
        var endByUri = new Dictionary<string, DeltaReader.NativeScanFile>(StringComparer.Ordinal);
        foreach (var f in end.Listing.Files)
        {
            endByUri[f.Uri] = f;
        }
        var beforeByUri = new Dictionary<string, DeltaReader.NativeScanFile>(StringComparer.Ordinal);
        foreach (var f in beforeFiles)
        {
            beforeByUri[f.Uri] = f;
        }
        // A file counts as changed when it is only on one side, or on both with another deletion vector. A false
        // "changed" costs a read and nothing else: the file is then on both sides and its rows cancel.
        var gone = beforeFiles
            .Where(f => !endByUri.TryGetValue(f.Uri, out var e) || !f.Dv.AsSpan().SequenceEqual(e.Dv))
            .ToList();
        var came = end.Listing.Files
            .Where(f => !beforeByUri.TryGetValue(f.Uri, out var b) || !b.Dv.AsSpan().SequenceEqual(f.Dv))
            .ToList();
        Log.LogDebug("delta diff {Path} v{Before} -> v{End}: files before {BeforeFiles}, at end {EndFiles}; "
                     + "read before {Gone}, read at end {Came}",
                     path, beforeVersion, endVersion, beforeFiles.Count, end.Listing.Files.Count, gone.Count,
                     came.Count);
        if (gone.Count == 0 && came.Count == 0)
        {
            return new InMemoryArrayStream(DiffSchema(endSchema), System.Array.Empty<RecordBatch>());
        }

        var columns = string.Join(", ", endSchema.FieldsList.Select(f => Quote(f.Name)));
        IArrowArrayStream? beforeRows = null;
        IArrowArrayStream? endRows = null;
        try
        {
            var inputs = new List<(string Name, IArrowArrayStream Stream)>(2);
            if (gone.Count > 0)
            {
                beforeRows = Open(before!, WithFiles(before!.Listing, gone));
                inputs.Add((DiffBeforeInput, beforeRows));
            }
            if (came.Count > 0)
            {
                endRows = Open(end, WithFiles(end.Listing, came));
                inputs.Add((DiffEndInput, endRows));
            }
            string sql;
            if (beforeRows is null)
            {
                sql = $"SELECT {columns}, 'insert' AS {ChangeTypeColumn} FROM {DiffEndInput}";
            }
            else if (endRows is null)
            {
                sql = $"SELECT {columns}, 'delete' AS {ChangeTypeColumn} FROM {DiffBeforeInput}";
            }
            else
            {
                // Each input is a single-use stream: MATERIALIZED reads each once, then both EXCEPT ALLs use the
                // materialized rows.
                sql = $"WITH b AS MATERIALIZED (SELECT {columns} FROM {DiffBeforeInput}), "
                      + $"e AS MATERIALIZED (SELECT {columns} FROM {DiffEndInput}) "
                      + $"SELECT *, 'delete' AS {ChangeTypeColumn} FROM (FROM b EXCEPT ALL FROM e) "
                      + $"UNION ALL SELECT *, 'insert' AS {ChangeTypeColumn} FROM (FROM e EXCEPT ALL FROM b)";
            }
            var result = Host.Query(sql, inputs, HostSession.Neutral);
            beforeRows = null; // the host consumed the inputs
            endRows = null;
            return result;
        }
        catch
        {
            beforeRows?.Dispose();
            endRows?.Dispose();
            throw;
        }
    }

    private static void RefuseChangedColumns(DeltaReader.NativeScanList before, DeltaReader.NativeScanList end,
                                             long beforeVersion, long endVersion)
    {
        var b = ColumnTexts(before);
        var e = ColumnTexts(end);
        if (!b.SequenceEqual(e, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"delta.diff: the table's columns differ between version {beforeVersion} ({string.Join(", ", b)}) "
                + $"and version {endVersion} ({string.Join(", ", e)}); a diff needs the same columns at both. Compare "
                + "the two versions with AT (VERSION => ...) instead.");
        }
    }

    // Each column as `name TYPE`, in order (logical names and types; the column-mapping ids and physical names may
    // differ between the versions, since each side is read with its own mapping).
    private static List<string> ColumnTexts(DeltaReader.NativeScanList listing) =>
        listing.TableSchema is { } schema
            ? schema.Fields.Select(f => f.Name + " " + TypeText(f.Type)).ToList()
            : new List<string>();
}
