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
/// <para>A file whose deletion vector only GREW (a merge-on-read DELETE or UPDATE) is not read twice: only its newly
/// deleted positions are read, once, at the earlier version (see ReadDiff). MEASURED on a 2,000,000-row file, 10 rows
/// deleted / 10 updated: 2.0 s / 1.7 s → 0.09 s / 0.10 s locally, about 2 s → 0.3 s on S3 (RustFS), same rows.</para>
/// <para>Not a replay: no <c>_commit_version</c>, and a row deleted and inserted again inside the range is not
/// there. Refused when the table's columns (names or types) differ between the two versions: which columns to
/// compare would be a guess.</para>
/// </remarks>
internal static partial class DeltaNativeReader
{
    internal const string ChangeTypeColumn = "_change_type";

    private const string DiffBeforeInput = "__fabricator_diff_before";
    private const string DiffEndInput = "__fabricator_diff_end";
    private const string DiffKeepInput = "__fabricator_diff_keep";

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
        //
        // A file whose deletion vector only GREW (the merge-on-read DELETE/UPDATE: the same path re-added with a
        // larger vector) is not read twice: the rows it lost are exactly the positions in the new vector that are
        // not in the old one, so only those are read, once, from the file at the earlier version (`grown`). They go
        // to the earlier side like a removed file's rows, so an UPDATE that wrote the same values again still
        // cancels against its new file. Not for a table with nested fields under column mapping: these reads are
        // one SQL text over several files (GrownSql), and a union of struct columns is unsafe there (FullTableSql).
        bool positional = before is not null && !NestedMapped(before.Listing);
        var gone = new List<DeltaReader.NativeScanFile>();
        var grown = new List<DeltaReader.NativeScanFile>(); // Dv = the newly deleted positions, ascending
        var grownUris = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in beforeFiles)
        {
            if (!endByUri.TryGetValue(f.Uri, out var e))
            {
                gone.Add(f);
            }
            else if (!f.Dv.AsSpan().SequenceEqual(e.Dv))
            {
                if (positional && NewlyDeleted(f.Dv, e.Dv) is { Length: > 0 } added)
                {
                    grown.Add(f with { Dv = added });
                    grownUris.Add(f.Uri);
                }
                else
                {
                    gone.Add(f);
                }
            }
        }
        var came = end.Listing.Files
            .Where(f => !beforeByUri.TryGetValue(f.Uri, out var b)
                        || (!b.Dv.AsSpan().SequenceEqual(f.Dv) && !grownUris.Contains(f.Uri)))
            .ToList();
        Log.LogDebug("delta diff {Path} v{Before} -> v{End}: files before {BeforeFiles}, at end {EndFiles}; "
                     + "read before {Gone}, read at end {Came}, read by position {Grown} ({Positions} rows)",
                     path, beforeVersion, endVersion, beforeFiles.Count, end.Listing.Files.Count, gone.Count,
                     came.Count, grown.Count, grown.Sum(g => (long)g.Dv.Length));
        if (gone.Count == 0 && came.Count == 0 && grown.Count == 0)
        {
            return new InMemoryArrayStream(DiffSchema(endSchema), System.Array.Empty<RecordBatch>());
        }

        var columns = string.Join(", ", endSchema.FieldsList.Select(f => Quote(f.Name)));
        IArrowArrayStream? beforeRows = null;
        IArrowArrayStream? endRows = null;
        IArrowArrayStream? keep = null;
        try
        {
            var inputs = new List<(string Name, IArrowArrayStream Stream)>(3);
            var ctes = new List<string>(3);
            var beforeParts = new List<string>(2);
            if (gone.Count > 0)
            {
                beforeRows = Open(before!, WithFiles(before!.Listing, gone));
                inputs.Add((DiffBeforeInput, beforeRows));
                beforeParts.Add($"SELECT {columns} FROM {DiffBeforeInput}");
            }
            if (grown.Count > 0)
            {
                // Every column of a bound input must be read (the non-prefix projection crash, MetaStream): fn and
                // pos both are. MATERIALIZED because each grown file's branch refers to it, and the stream is
                // single-use.
                keep = new SingleScanArrowStream(FileDvStream(grown), DiffKeepInput);
                inputs.Add((DiffKeepInput, keep));
                ctes.Add($"k AS MATERIALIZED (SELECT fn, pos FROM {DiffKeepInput})");
                beforeParts.Add(GrownSql(before!.Listing, grown, endSchema.FieldsList.Select(f => f.Name).ToList()));
            }
            if (came.Count > 0)
            {
                endRows = Open(end, WithFiles(end.Listing, came));
                inputs.Add((DiffEndInput, endRows));
            }
            string sql;
            if (beforeParts.Count == 0)
            {
                sql = $"SELECT {columns}, 'insert' AS {ChangeTypeColumn} FROM {DiffEndInput}";
            }
            else
            {
                // Each input is a single-use stream: MATERIALIZED reads each once, then both EXCEPT ALLs use the
                // materialized rows.
                ctes.Add($"b AS MATERIALIZED ({string.Join(" UNION ALL ", beforeParts)})");
                if (endRows is null)
                {
                    sql = $"WITH {string.Join(", ", ctes)} SELECT *, 'delete' AS {ChangeTypeColumn} FROM b";
                }
                else
                {
                    ctes.Add($"e AS MATERIALIZED (SELECT {columns} FROM {DiffEndInput})");
                    sql = $"WITH {string.Join(", ", ctes)} "
                          + $"SELECT *, 'delete' AS {ChangeTypeColumn} FROM (FROM b EXCEPT ALL FROM e) "
                          + $"UNION ALL SELECT *, 'insert' AS {ChangeTypeColumn} FROM (FROM e EXCEPT ALL FROM b)";
                }
            }
            var result = Host.Query(sql, inputs, HostSession.Neutral);
            beforeRows = null; // the host consumed the inputs
            endRows = null;
            keep = null;
            return result;
        }
        catch
        {
            beforeRows?.Dispose();
            endRows?.Dispose();
            keep?.Dispose();
            throw;
        }
    }

    // The rows each grown file lost, as one SQL text: per file, its columns read through the ordinary per-file SELECT
    // at the earlier version (column mapping, partition values, columns added later), restricted to the newly deleted
    // positions by a semi-join on the bound (fn, pos) input plus a file_row_number range, which DuckDB's parquet reader
    // prunes row groups with. The file's earlier deletion vector is left out: none of the newly deleted positions can
    // be in it (NewlyDeleted), and an anti-join over it would only cost.
    private static string GrownSql(DeltaReader.NativeScanList listing, List<DeltaReader.NativeScanFile> grown,
                                   List<string> dataCols)
    {
        var parts = new List<string>(grown.Count);
        foreach (var g in grown)
        {
            var range = $"file_row_number BETWEEN {g.Dv[0].ToString(CultureInfo.InvariantCulture)} AND "
                        + g.Dv[g.Dv.Length - 1].ToString(CultureInfo.InvariantCulture);
            var cond = $"{range} AND EXISTS (SELECT 1 FROM k WHERE k.fn = {BatchPlan.Literal(g.Uri)} "
                       + "AND k.pos = file_row_number)";
            parts.Add(FileSql(dataCols, wantRowId: false, where: null, g with { Dv = System.Array.Empty<long>() },
                              ResolveFileMapping(listing, g.Uri), listing.TableSchema, listing.PartitionColumns,
                              rowIdCond: cond));
        }
        return string.Join(" UNION ALL ", parts);
    }

    // The positions in `now` that are not in `was`, ascending, or null when `was` is not contained in `now` (a vector
    // that shrank or changed otherwise, e.g. after a RESTORE: such a file is compared whole).
    internal static long[]? NewlyDeleted(long[] was, long[] now)
    {
        if (now.Length <= was.Length)
        {
            return null;
        }
        var earlier = new HashSet<long>(was);
        var added = new List<long>(now.Length - was.Length);
        int found = 0;
        foreach (var p in now)
        {
            if (earlier.Contains(p))
            {
                found++;
            }
            else
            {
                added.Add(p);
            }
        }
        if (found != earlier.Count)
        {
            return null;
        }
        added.Sort();
        return added.ToArray();
    }

    // A table with column mapping and a nested field (struct, or a struct inside a list or map): see GrownSql.
    private static bool NestedMapped(DeltaReader.NativeScanList listing) =>
        (listing.LogicalToPhysical is not null || listing.LogicalToFieldId is not null)
        && listing.TableSchema is { } schema
        && ArrowColumnMappingRename.HasNestedFields(schema);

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
