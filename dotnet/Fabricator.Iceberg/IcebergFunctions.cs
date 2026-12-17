// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using EngineeredWood.Arrow;
using EngineeredWood.Iceberg;
using EngineeredWood.Iceberg.Data;
using EngineeredWood.Iceberg.Expressions;
using EngineeredWood.IO;
using Fabricator.Bridge;
using ArrowSchema = Apache.Arrow.Schema;
using IceSchema = EngineeredWood.Iceberg.Schema;
using IceTable = EngineeredWood.Iceberg.Table;
using ScanPlan = EngineeredWood.Iceberg.Expressions.ScanPlan;
using TimestampType = Apache.Arrow.Types.TimestampType;
using StringType = Apache.Arrow.Types.StringType;
using BooleanType = Apache.Arrow.Types.BooleanType;
using Int32Type = Apache.Arrow.Types.Int32Type;
using Int64Type = Apache.Arrow.Types.Int64Type;
using TimeUnit = Apache.Arrow.Types.TimeUnit;

namespace Fabricator.Iceberg;

/// <summary>
/// The <c>iceberg</c> function namespace of an ewiceberg catalog: <c>cat.iceberg.snapshots('ns.table')</c>,
/// <c>cat.iceberg.metadata('ns.table')</c> and <c>cat.iceberg.changes('ns.table', start_snapshot_id := ...)</c>, a
/// synthetic FUNCTION schema as the Delta provider's <c>delta</c> one (docs/iceberg-provider.md §0n).
/// </summary>
/// <remarks>Each function reads the table's committed metadata, outside any explicit transaction's pin or branch.
/// Side effects there are none; the table is loaded when the function EXECUTES (the fixed-schema two) or, for
/// <c>changes</c>, whose columns are the table's, once at bind (the stream opened there is the one the first
/// execution reads).</remarks>
internal static class IcebergFunctions
{
    public const string SchemaName = "iceberg";

    private static readonly TimestampType Utc = new(TimeUnit.Microsecond, "UTC");

    public static readonly ArrowSchema SnapshotsSchema = new(new[]
    {
        new Field("snapshot_id", Int64Type.Default, nullable: false),
        new Field("parent_id", Int64Type.Default, nullable: true),
        new Field("sequence_number", Int64Type.Default, nullable: false),
        new Field("committed_at", Utc, nullable: false),
        new Field("operation", StringType.Default, nullable: true),
        new Field("is_current_ancestor", BooleanType.Default, nullable: false),
    }, null);

    public static readonly ArrowSchema MetadataSchema = new(new[]
    {
        new Field("table_uuid", StringType.Default, nullable: false),
        new Field("format_version", Int32Type.Default, nullable: false),
        new Field("location", StringType.Default, nullable: false),
        new Field("current_snapshot_id", Int64Type.Default, nullable: true),
        new Field("last_sequence_number", Int64Type.Default, nullable: false),
        new Field("current_schema_id", Int32Type.Default, nullable: false),
    }, null);

    public static readonly ArrowSchema RewriteSchema = new(new[]
    {
        new Field("rewritten_data_files_count", Int32Type.Default, nullable: false),
        new Field("added_data_files_count", Int32Type.Default, nullable: false),
        new Field("rewritten_bytes_count", Int64Type.Default, nullable: false),
        new Field("failed_data_files_count", Int32Type.Default, nullable: false),
        new Field("snapshot_id", Int64Type.Default, nullable: true),
    }, null);

    /// <summary>The one row <c>iceberg.rewrite_data_files</c> returns (Spark's procedure's counts, and the last snapshot
    /// committed, or null when nothing was rewritten).</summary>
    internal static IArrowArrayStream RewriteRow(EngineeredWood.Iceberg.Data.RewriteDataFilesResult result)
    {
        var snapshot = new Int64Array.Builder();
        if (result.SnapshotIds.Count > 0)
        {
            snapshot.Append(result.SnapshotIds[^1]);
        }
        else
        {
            snapshot.AppendNull();
        }
        var batch = new RecordBatch(RewriteSchema, new IArrowArray[]
        {
            new Int32Array.Builder().Append(result.RewrittenDataFilesCount).Build(),
            new Int32Array.Builder().Append(result.AddedDataFilesCount).Build(),
            new Int64Array.Builder().Append(result.RewrittenBytesCount).Build(),
            new Int32Array.Builder().Append(result.FailedDataFilesCount).Build(),
            snapshot.Build(),
        }, 1);
        return new InMemoryArrayStream(RewriteSchema, new[] { batch });
    }

    internal static bool? Bool(RecordBatch args, int col) =>
        col < args.ColumnCount && args.Length > 0 && args.Column(col) is BooleanArray b && !b.IsNull(0)
            ? b.GetValue(0)
            : null;

    internal static string? Str(RecordBatch args, int col) =>
        col < args.ColumnCount && args.Length > 0 && args.Column(col) is StringArray s && !s.IsNull(0)
            ? s.GetString(0)
            : null;

    internal static long? Long(RecordBatch args, int col)
    {
        if (col >= args.ColumnCount || args.Length == 0)
        {
            return null;
        }
        return args.Column(col) switch
        {
            Int64Array a => a.GetValue(0),
            Int32Array a => a.GetValue(0),
            _ => null,
        };
    }

    /// <summary>The ids of the snapshots on the lineage of the table's current snapshot (main), newest first.</summary>
    internal static HashSet<long> CurrentAncestors(TableMetadata metadata)
    {
        var byId = metadata.Snapshots.ToDictionary(s => s.SnapshotId);
        var ids = new HashSet<long>();
        for (long? id = metadata.CurrentSnapshotId; id is long v && byId.TryGetValue(v, out var s); id = s.ParentSnapshotId)
        {
            if (!ids.Add(v))
            {
                break;
            }
        }
        return ids;
    }

    public static IArrowArrayStream Snapshots(IceTable table)
    {
        var m = table.Metadata;
        var ancestors = CurrentAncestors(m);
        var rows = m.Snapshots.OrderBy(s => s.SequenceNumber).ThenBy(s => s.TimestampMs).ToList();
        var ids = new Int64Array.Builder();
        var parents = new Int64Array.Builder();
        var seqs = new Int64Array.Builder();
        var times = new TimestampArray.Builder(Utc);
        var ops = new StringArray.Builder();
        var onMain = new BooleanArray.Builder();
        foreach (var s in rows)
        {
            ids.Append(s.SnapshotId);
            if (s.ParentSnapshotId is long p)
            {
                parents.Append(p);
            }
            else
            {
                parents.AppendNull();
            }
            seqs.Append(s.SequenceNumber);
            times.Append(DateTimeOffset.FromUnixTimeMilliseconds(s.TimestampMs));
            if (s.Summary.TryGetValue("operation", out var op))
            {
                ops.Append(op);
            }
            else
            {
                ops.AppendNull();
            }
            onMain.Append(ancestors.Contains(s.SnapshotId));
        }
        var batch = new RecordBatch(SnapshotsSchema, new IArrowArray[]
        {
            ids.Build(), parents.Build(), seqs.Build(), times.Build(), ops.Build(), onMain.Build(),
        }, rows.Count);
        return new InMemoryArrayStream(SnapshotsSchema, new[] { batch });
    }

    public static IArrowArrayStream Metadata(IceTable table)
    {
        var m = table.Metadata;
        var current = new Int64Array.Builder();
        if (m.CurrentSnapshotId is long c)
        {
            current.Append(c);
        }
        else
        {
            current.AppendNull();
        }
        var batch = new RecordBatch(MetadataSchema, new IArrowArray[]
        {
            new StringArray.Builder().Append(m.TableUuid).Build(),
            new Int32Array.Builder().Append(m.FormatVersion).Build(),
            new StringArray.Builder().Append(m.Location).Build(),
            current.Build(),
            new Int64Array.Builder().Append(m.LastSequenceNumber).Build(),
            new Int32Array.Builder().Append(m.CurrentSchemaId).Build(),
        }, 1);
        return new InMemoryArrayStream(MetadataSchema, new[] { batch });
    }
}

/// <summary>
/// A bound call of an <c>iceberg.*</c> function: a fixed schema with the work deferred to each execution, or a stream
/// opened at bind (its schema is the output schema) and handed to the first execution.
/// </summary>
internal sealed class IcebergFunctionBinding : ITableFunctionBinding
{
    private readonly Func<IArrowArrayStream> _open;
    private IArrowArrayStream? _peeked;

    public IcebergFunctionBinding(ArrowSchema schema, Func<IArrowArrayStream> open)
    {
        _open = open;
        OutputSchema = schema;
    }

    public IcebergFunctionBinding(Func<IArrowArrayStream> open)
    {
        _open = open;
        _peeked = open();
        OutputSchema = _peeked.Schema;
    }

    public ArrowSchema OutputSchema { get; }

    public bool SupportsFilterPushdown => false;
    public bool SupportsProjectionPushdown => false;

    // A plain method: the filter values are released and the stream taken before the iterator starts.
    public IAsyncEnumerable<RecordBatch> Execute(TableFunctionScan scan, CancellationToken ct = default)
    {
        scan.FilterValues?.Dispose();
        var stream = Interlocked.Exchange(ref _peeked, null) ?? _open();
        return Drain(stream, ct);
    }

    private static async IAsyncEnumerable<RecordBatch> Drain(IArrowArrayStream stream,
                                                             [EnumeratorCancellation] CancellationToken ct)
    {
        try
        {
            while (await stream.ReadNextRecordBatchAsync(ct).ConfigureAwait(false) is { } batch)
            {
                yield return batch;
            }
        }
        finally
        {
            stream.Dispose();
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _peeked, null)?.Dispose();
}

/// <summary><c>cat.iceberg.snapshots('ns.table')</c>: every snapshot of the table, by sequence number, with whether it
/// is on the lineage of the current snapshot (main).</summary>
internal sealed class IcebergSnapshotsFunction : ICatalogTableFunction
{
    private readonly IcebergCatalog _catalog;

    public IcebergSnapshotsFunction(IcebergCatalog catalog) => _catalog = catalog;

    public SchemaPath SchemaPath => IcebergFunctions.SchemaName;
    public string Name => "snapshots";

    public ArrowSchema Parameters { get; } = new(new[]
    {
        Params.Positional("table", StringType.Default, nullable: false),
    }, null);

    public ITableFunctionBinding Bind(RecordBatch args)
    {
        var table = IcebergFunctions.Str(args, 0)
            ?? throw new ArgumentException("iceberg.snapshots: a table is required ('namespace.table').");
        return new IcebergFunctionBinding(IcebergFunctions.SnapshotsSchema,
            () => IcebergFunctions.Snapshots(_catalog.LoadForFunction(table, "iceberg.snapshots")));
    }
}

/// <summary><c>cat.iceberg.metadata('ns.table')</c>: one row, the table's uuid, format version, location, current
/// snapshot, last sequence number and current schema id.</summary>
internal sealed class IcebergMetadataFunction : ICatalogTableFunction
{
    private readonly IcebergCatalog _catalog;

    public IcebergMetadataFunction(IcebergCatalog catalog) => _catalog = catalog;

    public SchemaPath SchemaPath => IcebergFunctions.SchemaName;
    public string Name => "metadata";

    public ArrowSchema Parameters { get; } = new(new[]
    {
        Params.Positional("table", StringType.Default, nullable: false),
    }, null);

    public ITableFunctionBinding Bind(RecordBatch args)
    {
        var table = IcebergFunctions.Str(args, 0)
            ?? throw new ArgumentException("iceberg.metadata: a table is required ('namespace.table').");
        return new IcebergFunctionBinding(IcebergFunctions.MetadataSchema,
            () => IcebergFunctions.Metadata(_catalog.LoadForFunction(table, "iceberg.metadata")));
    }
}

/// <summary><c>cat.iceberg.rewrite_data_files('ns.table' [, rewrite_all := true])</c>: compacts the table's data files
/// with engineered-wood's rewrite (Spark's procedure of that name; <c>rewrite_all</c> as its <c>rewrite-all</c> option).
/// It commits when it EXECUTES, outside any transaction (refused inside one).</summary>
internal sealed class IcebergRewriteDataFilesFunction : ICatalogTableFunction
{
    private readonly IcebergCatalog _catalog;

    public IcebergRewriteDataFilesFunction(IcebergCatalog catalog) => _catalog = catalog;

    public SchemaPath SchemaPath => IcebergFunctions.SchemaName;
    public string Name => "rewrite_data_files";

    public ArrowSchema Parameters { get; } = new(new[]
    {
        Params.Positional("table", StringType.Default, nullable: false),
        Params.Named("rewrite_all", BooleanType.Default),
    }, null);

    public ITableFunctionBinding Bind(RecordBatch args)
    {
        var table = IcebergFunctions.Str(args, 0)
            ?? throw new ArgumentException("iceberg.rewrite_data_files: a table is required ('namespace.table').");
        bool all = IcebergFunctions.Bool(args, 1) ?? false;
        return new IcebergFunctionBinding(IcebergFunctions.RewriteSchema, () => _catalog.RewriteDataFiles(table, all));
    }
}

/// <summary>
/// <c>cat.iceberg.changes('ns.table', start_snapshot_id := s1 [, end_snapshot_id := s2])</c>: the rows that changed
/// after snapshot <c>s1</c> up to and including <c>s2</c> (default: the current snapshot), as <c>insert</c> and
/// <c>delete</c> rows with the table's columns, read through v3 row lineage. See <see cref="IcebergChanges"/>.
/// </summary>
/// <remarks>The bounds follow Spark's changelog options <c>start-snapshot-id</c> (exclusive) and
/// <c>end-snapshot-id</c> (inclusive).</remarks>
internal sealed class IcebergChangesFunction : ICatalogTableFunction
{
    private readonly IcebergCatalog _catalog;

    public IcebergChangesFunction(IcebergCatalog catalog) => _catalog = catalog;

    public SchemaPath SchemaPath => IcebergFunctions.SchemaName;
    public string Name => "changes";

    public ArrowSchema Parameters { get; } = new(new[]
    {
        Params.Positional("table", StringType.Default, nullable: false),
        Params.Named("start_snapshot_id", Int64Type.Default),
        Params.Named("end_snapshot_id", Int64Type.Default),
    }, null);

    public ITableFunctionBinding Bind(RecordBatch args)
    {
        var name = IcebergFunctions.Str(args, 0)
            ?? throw new ArgumentException("iceberg.changes: a table is required ('namespace.table').");
        long start = IcebergFunctions.Long(args, 1)
            ?? throw new ArgumentException(
                "iceberg.changes: start_snapshot_id := <snapshot id> is required: the changes AFTER that snapshot are "
                + "read (the rows of one snapshot are the table AT (VERSION => <snapshot id>)).");
        long? end = IcebergFunctions.Long(args, 2);
        return new IcebergFunctionBinding(() =>
        {
            var table = _catalog.LoadForFunction(name, "iceberg.changes");
            return IcebergChanges.Open(table, _catalog.ResolverFor(table), name, start, end);
        });
    }
}

/// <summary>
/// The change between two snapshots of a v3 table as a Z-set of rows, read through row lineage
/// (fx-ivm docs/ivm/10-iceberg-row-lineage-source.md).
/// </summary>
/// <remarks>
/// <para><b>insert</b>: the live rows at <c>s2</c> of the data files that are not live at <c>s1</c>, whose
/// <c>_last_updated_sequence_number</c> is above <c>s1</c>'s sequence number. Rows of those files at or below it were
/// carried over unchanged (a copy-on-write rewrite, a compaction) and only remember their <c>_row_id</c>. ⚠ The new
/// files are told by PATH, not by sequence number: a compaction may commit its files with the data sequence number of
/// the snapshot it started from, and their carried-over ids must still cancel the old copies.</para>
/// <para><b>delete</b>: the live rows at <c>s1</c> of the data files removed since, and of the files live at both whose
/// deletes changed, less the rows carried over unchanged and (for the second kind) the rows still live at <c>s2</c>.
/// That covers copy-on-write, deletion vectors, position and equality deletes alike, because the reader applies each
/// snapshot's deletes.</para>
/// <para>A carried-over <c>_row_id</c> that was not live at <c>s1</c> means the lineage is inconsistent and is refused
/// rather than read. A row without lineage (a file written before the table became v3) is refused too.</para>
/// </remarks>
internal static class IcebergChanges
{
    private static readonly NestedField[] Lineage = { MetadataColumns.RowId, MetadataColumns.LastUpdatedSequenceNumber };
    private static readonly ArrowSchema LineageArrow = IcebergArrowSchema.ToArrowSchema(new IceSchema(0, Lineage));

    public static IArrowArrayStream Open(IceTable table, StorageResolver resolver, string name, long start, long? end)
    {
        var m = table.Metadata;
        if (m.FormatVersion < 3)
        {
            throw new NotSupportedException(
                $"iceberg.changes: {name} is format version {m.FormatVersion}; its changes are read through row lineage "
                + "(_row_id, _last_updated_sequence_number), which format version 3 has. Upgrade it with ALTER TABLE ... "
                + "SET (format_version = 3); rows written before have no lineage until they are rewritten.");
        }
        var byId = m.Snapshots.ToDictionary(s => s.SnapshotId);
        if (!byId.TryGetValue(start, out var s1))
        {
            throw new ArgumentException(
                $"iceberg.changes: {name} has no snapshot {start} (expired, or not one of this table's).");
        }
        long endId = end ?? m.CurrentSnapshotId
            ?? throw new InvalidOperationException($"iceberg.changes: {name} has no current snapshot.");
        if (!byId.TryGetValue(endId, out var s2))
        {
            throw new ArgumentException($"iceberg.changes: {name} has no snapshot {endId}.");
        }
        for (var s = s2; s.SnapshotId != s1.SnapshotId;)
        {
            if (s.ParentSnapshotId is not long parent)
            {
                throw new ArgumentException(
                    $"iceberg.changes: snapshot {endId} of {name} does not descend from snapshot {start}, so there are no "
                    + "changes from one to the other (a rollback, or another branch).");
            }
            if (!byId.TryGetValue(parent, out var next))
            {
                throw new InvalidOperationException(
                    $"iceberg.changes: the lineage of snapshot {endId} of {name} cannot be followed back to snapshot "
                    + $"{start}: its ancestor {parent} has expired.");
            }
            s = next;
        }

        int schemaId = s2.SchemaId ?? m.CurrentSchemaId;
        var endSchema = m.Schemas.First(x => x.SchemaId == schemaId);
        var data = IcebergTableBinding.Annotate(IcebergArrowSchema.ToArrowSchema(endSchema), endSchema);
        var outSchema = new ArrowSchema(
            data.FieldsList
                .Append(new Field("_change_type", StringType.Default, nullable: false))
                .Concat(LineageArrow.FieldsList)
                .ToList(),
            null);
        return new AsyncEnumerableArrowStream(outSchema, Rows(table, resolver, name, s1, s2, endSchema, outSchema));
    }

    private static async IAsyncEnumerable<RecordBatch> Rows(IceTable table, StorageResolver resolver, string name,
                                                            Snapshot s1, Snapshot s2, IceSchema endSchema,
                                                            ArrowSchema outSchema,
                                                            [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (s1.SnapshotId == s2.SnapshotId)
        {
            yield break;
        }
        var m = table.Metadata;
        var at1 = ByPath(await new TableScan(m, resolver).UseSnapshot(s1.SnapshotId).PlanFilesAsync(ct)
                             .ConfigureAwait(false), name);
        var at2 = ByPath(await new TableScan(m, resolver).UseSnapshot(s2.SnapshotId).PlanFilesAsync(ct)
                             .ConfigureAwait(false), name);
        var reader = new IcebergTableReader(m, resolver);
        int n = endSchema.Fields.Count;
        var full = new IceSchema(endSchema.SchemaId, endSchema.Fields.Concat(Lineage).ToList());
        var idsOnly = new IceSchema(endSchema.SchemaId, new[] { MetadataColumns.RowId });
        long seq1 = s1.SequenceNumber;

        // +1: rows of the files added since s1 that a later snapshot last updated; the others were carried over.
        var carried = new HashSet<long>();
        foreach (var task in at2.Values.Where(t => !at1.ContainsKey(t.File.FilePath)))
        {
            await foreach (var batch in reader.ReadAsync(task, full, ct).ConfigureAwait(false))
            {
                var ids = (Int64Array)batch.Column(n);
                var seqs = (Int64Array)batch.Column(n + 1);
                var keep = new List<int>();
                for (int i = 0; i < batch.Length; i++)
                {
                    if (ids.GetValue(i) is not long id || seqs.GetValue(i) is not long seq)
                    {
                        batch.Dispose();
                        throw NoLineage(name, task.File.FilePath);
                    }
                    if (seq > seq1)
                    {
                        keep.Add(i);
                    }
                    else
                    {
                        carried.Add(id);
                    }
                }
                if (Emit(batch, keep, "insert", outSchema, n) is { } rows)
                {
                    yield return rows;
                }
            }
        }

        // Files live at both whose deletes changed: their rows still live at s2 are unchanged.
        var changed = at1.Values
            .Where(t => at2.TryGetValue(t.File.FilePath, out var t2) && DeleteKey(t) != DeleteKey(t2))
            .ToList();
        var still = new HashSet<long>();
        foreach (var task in changed)
        {
            await foreach (var batch in reader.ReadAsync(at2[task.File.FilePath], idsOnly, ct).ConfigureAwait(false))
            {
                using (batch)
                {
                    var ids = (Int64Array)batch.Column(0);
                    for (int i = 0; i < batch.Length; i++)
                    {
                        still.Add(ids.GetValue(i) ?? throw NoLineage(name, task.File.FilePath));
                    }
                }
            }
        }

        // -1: rows live at s1 in the files removed since or newly deleted from, unless carried over or still live.
        foreach (var task in at1.Values.Where(t => !at2.ContainsKey(t.File.FilePath)).Concat(changed))
        {
            await foreach (var batch in reader.ReadAsync(task, full, ct).ConfigureAwait(false))
            {
                var ids = (Int64Array)batch.Column(n);
                var keep = new List<int>();
                for (int i = 0; i < batch.Length; i++)
                {
                    if (ids.GetValue(i) is not long id)
                    {
                        batch.Dispose();
                        throw NoLineage(name, task.File.FilePath);
                    }
                    if (!carried.Remove(id) && !still.Contains(id))
                    {
                        keep.Add(i);
                    }
                }
                if (Emit(batch, keep, "delete", outSchema, n) is { } rows)
                {
                    yield return rows;
                }
            }
        }

        if (carried.Count > 0)
        {
            throw new InvalidDataException(
                $"iceberg.changes: {name}: {carried.Count} row(s) of the data files added after snapshot {s1.SnapshotId} "
                + $"keep a _last_updated_sequence_number at or below its sequence number {seq1}, i.e. were carried over "
                + $"unchanged, but were not live at snapshot {s1.SnapshotId} (for example _row_id {carried.First()}). "
                + "The table's row lineage is inconsistent, so its changes cannot be read exactly.");
        }
    }

    // The rows `keep` names, with the change type inserted after the data columns. Takes ownership of `batch`.
    private static RecordBatch? Emit(RecordBatch batch, List<int> keep, string type, ArrowSchema outSchema, int n)
    {
        if (keep.Count == 0)
        {
            batch.Dispose();
            return null;
        }
        var types = new StringArray.Builder();
        for (int i = 0; i < keep.Count; i++)
        {
            types.Append(type);
        }
        var columns = new List<IArrowArray>(n + 3);
        if (keep.Count == batch.Length)
        {
            // every row: the batch's arrays move to the result, which disposes them
            columns.AddRange(Enumerable.Range(0, n).Select(batch.Column));
            columns.Add(types.Build());
            columns.Add(batch.Column(n));
            columns.Add(batch.Column(n + 1));
            return new RecordBatch(outSchema, columns, keep.Count);
        }
        try
        {
            for (int c = 0; c < n; c++)
            {
                columns.Add(ArrowCompute.Take(batch.Column(c), keep));
            }
            columns.Add(types.Build());
            columns.Add(ArrowCompute.Take(batch.Column(n), keep));
            columns.Add(ArrowCompute.Take(batch.Column(n + 1), keep));
            return new RecordBatch(outSchema, columns, keep.Count);
        }
        finally
        {
            batch.Dispose();
        }
    }

    private static Dictionary<string, FileScanTask> ByPath(ScanPlan plan, string name)
    {
        var tasks = new Dictionary<string, FileScanTask>(StringComparer.Ordinal);
        foreach (var task in plan.Tasks)
        {
            if (!tasks.TryAdd(task.File.FilePath, task))
            {
                throw new InvalidDataException(
                    $"iceberg.changes: {name}: data file {task.File.FilePath} is planned twice in snapshot "
                    + $"{plan.Snapshot?.SnapshotId}.");
            }
        }
        return tasks;
    }

    // The deletes that apply to a data file in one snapshot. A deletion vector replaced by a new one is another blob.
    private static string DeleteKey(FileScanTask task) =>
        string.Join("|", task.Deletes
            .Select(d => $"{d.File.Content}:{d.File.FilePath}@{d.File.ContentOffset}+{d.File.ContentSizeInBytes}#{d.DataSequenceNumber}")
            .OrderBy(k => k, StringComparer.Ordinal));

    private static InvalidDataException NoLineage(string name, string file) =>
        new($"iceberg.changes: {name}: data file {file} has rows without row lineage (_row_id or "
            + "_last_updated_sequence_number is null): it was written before the table became format version 3. "
            + "Read changes only from a snapshot after such files were rewritten.");
}
