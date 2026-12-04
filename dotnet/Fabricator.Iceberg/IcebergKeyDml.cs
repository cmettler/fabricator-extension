// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using EngineeredWood.Expressions;
using EngineeredWood.Iceberg;
using EngineeredWood.Iceberg.Data;
using EngineeredWood.Iceberg.Expressions;
using EngineeredWood.IO;
using EngineeredWood.TableFormat;
using Fabricator.Bridge;
using Microsoft.Extensions.Logging;
using ArrowSchema = Apache.Arrow.Schema;
using IceSchema = EngineeredWood.Iceberg.Schema;
using IceTable = EngineeredWood.Iceberg.Table;

namespace Fabricator.Iceberg;

/// <summary>
/// Row-level DELETE and UPDATE by an Iceberg table's IDENTIFIER FIELDS (<c>identifier-field-ids</c>, Iceberg's
/// primary key): the host's rowid path. DuckDB evaluates the statement's predicate and SET values itself (any
/// function, any constant) and hands over the key of every matching row, with its new values for an UPDATE. Those rows
/// are the source of engineered-wood's MERGE by key (<c>IcebergTable.MergeAsync</c>, #1108): a DELETE is
/// <c>WHEN MATCHED THEN DELETE</c>, an UPDATE <c>WHEN MATCHED THEN UPDATE SET c = source.c, ...</c>. One snapshot,
/// in the table's <c>write.merge.mode</c> at its isolation level; only the files the source keys' range can reach are
/// read.
/// </summary>
/// <remarks>
/// <para><b>⚠ Iceberg does not enforce identifier fields.</b> Two target rows with one key would both be changed
/// although DuckDB selected one (a MERGE matches every target row a source key equals). So before any change the rows
/// holding the keys are counted in the current snapshot, and a statement whose keys name more rows than it selected is
/// refused with nothing changed.</para>
/// <para>A key handed over twice: with the same new values the second is dropped (the MERGE would refuse it as a
/// cardinality violation), with different ones the UPDATE is refused, since its result would depend on an order
/// nobody chose.</para>
/// </remarks>
internal static class IcebergKeyDml
{
    private static readonly ILogger Log = FabricatorLog.CreateLogger("Fabricator.Iceberg");

    /// <summary>The identifier fields of <paramref name="schema"/> by name, or empty when it declares none or one of
    /// them is not a top-level column (the host's rowid is top-level columns).</summary>
    public static IReadOnlyList<string> IdentifierColumns(IceSchema schema)
    {
        if (schema.IdentifierFieldIds is not { Count: > 0 } ids)
        {
            return System.Array.Empty<string>();
        }
        var names = new List<string>(ids.Count);
        foreach (int id in ids)
        {
            if (schema.Fields.FirstOrDefault(f => f.Id == id) is not { } field)
            {
                return System.Array.Empty<string>();
            }
            names.Add(field.Name);
        }
        return names;
    }

    public static long Delete(ICatalog catalog, StorageResolver resolver, TableIdentifier id, IArrowArrayStream keys) =>
        DeleteCore(catalog, resolver, id, keys).Count;

    public static long Update(ICatalog catalog, StorageResolver resolver, TableIdentifier id, int setColumnCount,
                              IArrowArrayStream data) =>
        UpdateCore(catalog, resolver, id, setColumnCount, data).Count;

    /// <summary><c>DELETE ... RETURNING</c>: the deleted rows, every column in table order, as they were in the
    /// snapshot the MERGE replaced (its parent), which is what the MERGE read; a concurrent commit that changed one of
    /// them would have failed the MERGE's conflict check.</summary>
    public static IArrowArrayStream DeleteReturning(ICatalog catalog, StorageResolver resolver, TableIdentifier id,
                                                    IArrowArrayStream keys)
    {
        var outcome = DeleteCore(catalog, resolver, id, keys);
        if (outcome.Result is not { } result)
        {
            return Empty(catalog, id);
        }
        var metadata = result.Table.Metadata;
        long parent = metadata.Snapshots.First(s => s.SnapshotId == result.SnapshotId).ParentSnapshotId
            ?? throw new InvalidOperationException("ewiceberg: the DELETE's snapshot has no parent");
        return RowsOfKeys(metadata, parent, resolver, outcome.KeyColumns, outcome.Keys);
    }

    /// <summary><c>UPDATE ... RETURNING</c>: the updated rows, every column in table order, read from the MERGE's own
    /// snapshot, so the values are the ones stored (after the store assignment's conversions).</summary>
    public static IArrowArrayStream UpdateReturning(ICatalog catalog, StorageResolver resolver, TableIdentifier id,
                                                    int setColumnCount, IArrowArrayStream data)
    {
        var outcome = UpdateCore(catalog, resolver, id, setColumnCount, data);
        if (outcome.Result is not { } result)
        {
            return Empty(catalog, id);
        }
        return RowsOfKeys(result.Table.Metadata, result.SnapshotId, resolver, outcome.KeyColumns, outcome.Keys);
    }

    private sealed record Outcome(long Count, IcebergMergeResult? Result, IReadOnlyList<NestedField> KeyColumns,
                                  HashSet<KeyTuple> Keys);

    private static Outcome DeleteCore(ICatalog catalog, StorageResolver resolver, TableIdentifier id, IArrowArrayStream keys)
    {
        var table = catalog.LoadTableAsync(id).GetAwaiter().GetResult();
        var source = Source.Read(keys, setColumnCount: 0, CurrentSchema(table));
        try
        {
            var distinct = new HashSet<KeyTuple>(source.Rows.Select(r => r.Key));
            if (source.RowCount == 0)
            {
                return new Outcome(0, null, source.KeyColumns, distinct);
            }
            RefuseDuplicates(table, resolver, source.KeyColumns, distinct);
            var options = new MergeOptions
            {
                Keys = source.KeyColumns.Select(k => k.Name).ToList(),
                WhenMatched = [MergeAction.Delete],
            };
            var result = new EngineeredWood.Iceberg.Data.IcebergTable(catalog, id, resolver)
                .MergeAsync(source.Batches, options).GetAwaiter().GetResult();
            Log.LogDebug("iceberg {Table}: DELETE by {Count} identifier key(s) -> snapshot {Snapshot}, {Mode}, {Rows} row(s)",
                         id, distinct.Count, result.SnapshotId, result.Mode, result.Metrics.NumTargetRowsMatchedDeleted);
            return new Outcome(result.Metrics.NumTargetRowsMatchedDeleted, result, source.KeyColumns, distinct);
        }
        finally
        {
            source.Dispose();
        }
    }

    private static Outcome UpdateCore(ICatalog catalog, StorageResolver resolver, TableIdentifier id, int setColumnCount,
                                      IArrowArrayStream data)
    {
        var table = catalog.LoadTableAsync(id).GetAwaiter().GetResult();
        var source = Source.Read(data, setColumnCount, CurrentSchema(table));
        try
        {
            if (source.RowCount == 0)
            {
                return new Outcome(0, null, source.KeyColumns, new HashSet<KeyTuple>());
            }
            // A key handed over twice: drop a repeat with the same values, refuse one with different values.
            var first = new Dictionary<KeyTuple, SourceRow>();
            var drop = new HashSet<(int Batch, int Row)>();
            bool conflicting = false;
            foreach (var row in source.Rows)
            {
                if (first.TryGetValue(row.Key, out var earlier))
                {
                    if (source.SameSetValues(earlier, row))
                    {
                        drop.Add((row.Batch, row.Row));
                    }
                    else
                    {
                        conflicting = true;
                    }
                    continue;
                }
                first[row.Key] = row;
            }
            var keys = first.Keys.ToHashSet();
            // First the table's own duplicates (the likelier cause of a key handed over twice), then the statement's.
            RefuseDuplicates(table, resolver, source.KeyColumns, keys);
            if (conflicting)
            {
                throw new InvalidOperationException(
                    "ewiceberg: the UPDATE assigns two different values to one row (it matched more than once)");
            }
            if (source.SetColumns.Count == 0)
            {
                throw new NotSupportedException(
                    "ewiceberg: this UPDATE sets only identifier fields, each to its own value; there is nothing to change");
            }
            var options = new MergeOptions
            {
                Keys = source.KeyColumns.Select(k => k.Name).ToList(),
                WhenMatched = [MergeAction.UpdateColumns(source.SetColumns.Select(c => c.Name).ToArray())],
            };
            var result = new EngineeredWood.Iceberg.Data.IcebergTable(catalog, id, resolver)
                .MergeAsync(source.Without(drop), options).GetAwaiter().GetResult();
            Log.LogDebug("iceberg {Table}: UPDATE of {Columns} by {Count} identifier key(s) -> snapshot {Snapshot}, {Mode}, {Rows} row(s)",
                         id, string.Join(",", source.SetColumns.Select(f => f.Name)), keys.Count, result.SnapshotId,
                         result.Mode, result.Metrics.NumTargetRowsMatchedUpdated);
            return new Outcome(result.Metrics.NumTargetRowsMatchedUpdated, result, source.KeyColumns, keys);
        }
        finally
        {
            source.Dispose();
        }
    }

    /// <summary>The table's columns as the host sees them (the scan's Arrow schema, uuid annotated).</summary>
    public static ArrowSchema HostSchema(IceSchema schema) =>
        IcebergTableBinding.Annotate(IcebergArrowSchema.ToArrowSchema(schema), schema);

    private static IArrowArrayStream Empty(ICatalog catalog, TableIdentifier id) =>
        new InMemoryArrayStream(HostSchema(CurrentSchema(catalog.LoadTableAsync(id).GetAwaiter().GetResult())),
                                System.Array.Empty<RecordBatch>());

    // The rows holding the keys in one snapshot, every column in table order. The scan prunes by the first key column;
    // the full keys are compared here.
    private static IArrowArrayStream RowsOfKeys(TableMetadata metadata, long snapshotId, StorageResolver resolver,
                                                IReadOnlyList<NestedField> keyColumns, HashSet<KeyTuple> keys)
    {
        var scan = new TableScan(metadata, resolver).UseSnapshot(snapshotId);
        if (LeadFilter(keyColumns, keys) is { } filter)
        {
            scan = scan.Filter(filter);
        }
        var plan = scan.PlanFilesAsync().AsTask().GetAwaiter().GetResult();
        var outSchema = HostSchema(plan.Schema);
        var positions = keyColumns.Select(k => plan.Schema.Fields.ToList().FindIndex(f => f.Id == k.Id)).ToArray();
        var batches = new List<RecordBatch>();
        try
        {
            foreach (var batch in new IcebergTableReader(metadata, resolver).ReadAsync(plan, plan.Schema)
                         .ToBlockingEnumerable())
            {
                using (batch)
                {
                    var keep = new List<int>();
                    for (int r = 0; r < batch.Length; r++)
                    {
                        var values = new object?[positions.Length];
                        for (int c = 0; c < positions.Length; c++)
                        {
                            values[c] = Scalar(batch.Column(positions[c]), r, keyColumns[c].Name);
                        }
                        if (keys.Contains(new KeyTuple(values)))
                        {
                            keep.Add(r);
                        }
                    }
                    if (keep.Count == 0)
                    {
                        continue;
                    }
                    var rows = keep.ToArray();
                    var columns = Enumerable.Range(0, batch.ColumnCount)
                        .Select(c => EngineeredWood.Arrow.ArrowCompute.Take(batch.Column(c), rows)).ToList();
                    batches.Add(new RecordBatch(outSchema, columns, rows.Length));
                }
            }
        }
        catch
        {
            foreach (var b in batches)
            {
                b.Dispose();
            }
            throw;
        }
        return new InMemoryArrayStream(outSchema, batches);
    }

    // A superset filter for the keys by the first key column, or null when one of its values has no literal.
    private static Predicate? LeadFilter(IReadOnlyList<NestedField> keyColumns, HashSet<KeyTuple> keys)
    {
        var lead = keyColumns[0];
        var literals = keys.Select(k => k.Values[0]).Distinct().Select(v => v is null ? null : Literal(lead, v)).ToList();
        return literals.Count > 0 && literals.All(l => l is not null)
            ? EngineeredWood.Expressions.Expressions.In(lead.Name, literals.Select(l => l!.Value).ToArray())
            : null;
    }

    /// <summary>The literal engineered-wood's binder takes for a value of <paramref name="type"/>: a date as
    /// <see cref="DateOnly"/>, a timestamp with or without a zone as a <see cref="DateTimeOffset"/> at offset zero (a
    /// zone-less one is its wall-clock reading as UTC), fixed and binary as bytes; null for anything the generic
    /// mapping covers. Nanosecond timestamps stay out: the host's value is a 100 ns tick at best.</summary>
    public static LiteralValue? Typed(IcebergType? type, object value) => (type, value) switch
    {
        (DateType, DateTime d) when d.TimeOfDay == TimeSpan.Zero => (LiteralValue?)LiteralValue.Of(DateOnly.FromDateTime(d)),
        (TimestampType, DateTime d) => LiteralValue.Of(new DateTimeOffset(d.Ticks, TimeSpan.Zero)),
        (TimestamptzType, DateTimeOffset o) => LiteralValue.Of(o.ToUniversalTime()),
        (FixedType or BinaryType, byte[] b) => LiteralValue.Of(b),
        _ => null,
    };

    /// <summary>The live rows a whole-file DELETE removed: in the snapshot it replaced, the rows of each data file that
    /// snapshot held and this one does not (a file's record count, less its deletes when it has any).</summary>
    public static long RowsOfRemovedFiles(TableMetadata metadata, long snapshotId, StorageResolver resolver)
    {
        var snapshot = metadata.Snapshots.First(s => s.SnapshotId == snapshotId);
        if (snapshot.ParentSnapshotId is not long parentId)
        {
            return 0;
        }
        var kept = new TableScan(metadata, resolver).UseSnapshot(snapshotId).PlanFilesAsync().AsTask()
            .GetAwaiter().GetResult().Tasks.Select(t => t.File.FilePath).ToHashSet(StringComparer.Ordinal);
        var before = new TableScan(metadata, resolver).UseSnapshot(parentId).PlanFilesAsync().AsTask()
            .GetAwaiter().GetResult();
        var positions = new IceSchema(before.Schema.SchemaId, new[] { MetadataColumns.RowPosition });
        var reader = new IcebergTableReader(metadata, resolver);
        long rows = 0;
        foreach (var task in before.Tasks.Where(t => !kept.Contains(t.File.FilePath)))
        {
            if (task.Deletes.Count == 0)
            {
                rows += task.File.RecordCount;
                continue;
            }
            foreach (var batch in reader.ReadAsync(task, positions).ToBlockingEnumerable())
            {
                rows += batch.Length;
                batch.Dispose();
            }
        }
        return rows;
    }

    private static IceSchema CurrentSchema(IceTable table) =>
        table.Metadata.Schemas.First(s => s.SchemaId == table.Metadata.CurrentSchemaId);

    private static NestedField Column(IceSchema schema, string name) =>
        schema.Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal))
        ?? schema.Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"ewiceberg: the table has no column '{name}'");

    private static object? Scalar(IArrowArray array, int row, string column)
    {
        try
        {
            return ArrowValueReader.ReadScalar(array, row);
        }
        catch (NotSupportedException e)
        {
            throw new NotSupportedException($"ewiceberg: a value of column '{column}' cannot be compared here: {e.Message}", e);
        }
    }

    // Iceberg does not enforce identifier fields: count the rows the keys name in the current snapshot, before
    // anything is written. The scan prunes by the first key column (a superset of the keys); the full keys are
    // compared here, so a compound key costs a lookup per row rather than a predicate per key.
    private static void RefuseDuplicates(IceTable table, StorageResolver resolver, IReadOnlyList<NestedField> keyColumns,
                                         HashSet<KeyTuple> keys)
    {
        var scan = new TableScan(table.Metadata, resolver);
        if (LeadFilter(keyColumns, keys) is { } filter)
        {
            scan = scan.Filter(filter);
        }
        var plan = scan.PlanFilesAsync().AsTask().GetAwaiter().GetResult();
        var readFields = keyColumns.Select(k => plan.Schema.Fields.First(f => f.Id == k.Id)).ToList();
        var readSchema = new IceSchema(plan.Schema.SchemaId, readFields);
        long rows = 0;
        foreach (var batch in new IcebergTableReader(table.Metadata, resolver).ReadAsync(plan, readSchema)
                     .ToBlockingEnumerable())
        {
            using (batch)
            {
                for (int r = 0; r < batch.Length; r++)
                {
                    var values = new object?[keyColumns.Count];
                    for (int c = 0; c < keyColumns.Count; c++)
                    {
                        values[c] = Scalar(batch.Column(c), r, keyColumns[c].Name);
                    }
                    if (keys.Contains(new KeyTuple(values)))
                    {
                        rows++;
                    }
                }
            }
        }
        if (rows > keys.Count)
        {
            throw new InvalidOperationException(
                $"ewiceberg: the identifier fields of {table.Identifier} ({string.Join(", ", keyColumns.Select(k => k.Name))}) " +
                $"do not identify its rows: {rows} rows hold the {keys.Count} key(s) this statement selected, and Iceberg " +
                "does not enforce them. Nothing was changed.");
        }
    }

    private static LiteralValue? Literal(NestedField field, object value) =>
        Typed(field.Type, value) ?? DeltaFilterBuilder.Literal(value);

    private sealed record SourceRow(KeyTuple Key, int Batch, int Row);

    /// <summary>The host's rows as the MERGE's source: its batches (the first setColumnCount columns are the SET values,
    /// the rest the key columns), renamed to the table's own column names, and every row's key.</summary>
    private sealed class Source : IDisposable
    {
        private Source(List<RecordBatch> batches, List<NestedField> setColumns, List<NestedField> keyColumns,
                       List<SourceRow> rows)
        {
            Batches = batches;
            SetColumns = setColumns;
            KeyColumns = keyColumns;
            Rows = rows;
        }

        public List<RecordBatch> Batches { get; }
        public List<NestedField> SetColumns { get; }
        public List<NestedField> KeyColumns { get; }
        public List<SourceRow> Rows { get; }
        public int RowCount => Rows.Count;

        public static Source Read(IArrowArrayStream stream, int setColumnCount, IceSchema schema)
        {
            using (stream)
            {
                var fields = stream.Schema.FieldsList;
                var identifiers = IdentifierColumns(schema);
                var allSet = fields.Take(setColumnCount).Select(f => Column(schema, f.Name)).ToList();
                var keyColumns = fields.Skip(setColumnCount).Select(f => Column(schema, f.Name)).ToList();
                // A SET column that is a key column (DuckDB sets every column for an UPDATE ... RETURNING): its value
                // must be the key itself, since a MERGE by key cannot change the key, and it leaves the source.
                var keyOfSet = allSet.Select(c => keyColumns.FindIndex(k => k.Id == c.Id)).ToArray();
                var keptSet = Enumerable.Range(0, setColumnCount).Where(i => keyOfSet[i] < 0).ToArray();
                var setColumns = keptSet.Select(i => allSet[i]).ToList();
                if (keyColumns.Count == 0 || keyColumns.Count != identifiers.Count
                    || keyColumns.Any(k => !identifiers.Contains(k.Name, StringComparer.Ordinal)))
                {
                    throw new InvalidOperationException(
                        $"ewiceberg: the row keys ({string.Join(", ", keyColumns.Select(k => k.Name))}) are not the " +
                        $"table's identifier fields ({string.Join(", ", identifiers)})");
                }
                // the table's own names, which the MERGE's keys and columns are; the kept SET columns, then the keys
                var sourceColumns = keptSet.Concat(Enumerable.Range(setColumnCount, keyColumns.Count)).ToArray();
                var renamed = new ArrowSchema(
                    sourceColumns.Select(i => new Field(i < setColumnCount ? allSet[i].Name : keyColumns[i - setColumnCount].Name,
                                                        fields[i].DataType, fields[i].IsNullable, fields[i].Metadata)).ToList(),
                    stream.Schema.Metadata);
                int keyOffset = setColumns.Count; // where the keys start in a source batch
                var batches = new List<RecordBatch>();
                var rows = new List<SourceRow>();
                try
                {
                    while (stream.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult() is { } batch)
                    {
                        if (batch.Length == 0)
                        {
                            batch.Dispose();
                            continue;
                        }
                        for (int i = 0; i < setColumnCount; i++)
                        {
                            if (keyOfSet[i] < 0)
                            {
                                continue;
                            }
                            for (int r = 0; r < batch.Length; r++)
                            {
                                var newValue = new ValueKey(Scalar(batch.Column(i), r, allSet[i].Name));
                                var key = new ValueKey(Scalar(batch.Column(setColumnCount + keyOfSet[i]), r, allSet[i].Name));
                                if (!newValue.Equals(key))
                                {
                                    batch.Dispose();
                                    throw new NotSupportedException(
                                        $"ewiceberg: an UPDATE cannot change identifier field '{allSet[i].Name}' (it is the key " +
                                        "the rows are matched by)");
                                }
                            }
                        }
                        var unused = Enumerable.Range(0, batch.ColumnCount).Except(sourceColumns).ToList();
                        foreach (int i in unused)
                        {
                            batch.Column(i).Dispose();
                        }
                        var named = new RecordBatch(renamed, sourceColumns.Select(i => batch.Column(i)).ToList(), batch.Length);
                        batches.Add(named);
                        int b = batches.Count - 1;
                        for (int r = 0; r < named.Length; r++)
                        {
                            var key = new object?[keyColumns.Count];
                            for (int c = 0; c < keyColumns.Count; c++)
                            {
                                key[c] = Scalar(named.Column(keyOffset + c), r, keyColumns[c].Name)
                                    ?? throw new InvalidOperationException(
                                        $"ewiceberg: a row whose identifier field '{keyColumns[c].Name}' is NULL");
                            }
                            rows.Add(new SourceRow(new KeyTuple(key), b, r));
                        }
                    }
                }
                catch
                {
                    foreach (var batch in batches)
                    {
                        batch.Dispose();
                    }
                    throw;
                }
                return new Source(batches, setColumns, keyColumns, rows);
            }
        }

        /// <summary>Whether two rows carry the same SET values (compared as values; a type the reader does not
        /// compare counts as different).</summary>
        public bool SameSetValues(SourceRow a, SourceRow b)
        {
            for (int c = 0; c < SetColumns.Count; c++)
            {
                try
                {
                    var x = new ValueKey(ArrowValueReader.ReadScalar(Batches[a.Batch].Column(c), a.Row));
                    var y = new ValueKey(ArrowValueReader.ReadScalar(Batches[b.Batch].Column(c), b.Row));
                    if (!x.Equals(y))
                    {
                        return false;
                    }
                }
                catch (NotSupportedException)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>The batches without the rows in <paramref name="drop"/> (new batches over taken copies).</summary>
        public IReadOnlyList<RecordBatch> Without(HashSet<(int Batch, int Row)> drop)
        {
            if (drop.Count == 0)
            {
                return Batches;
            }
            int count = Batches.Count; // the taken copies join Batches below, to be disposed with them
            var result = new List<RecordBatch>(count);
            for (int b = 0; b < count; b++)
            {
                var batch = Batches[b];
                var keep = Enumerable.Range(0, batch.Length).Where(r => !drop.Contains((b, r))).ToArray();
                if (keep.Length == batch.Length)
                {
                    result.Add(batch);
                    continue;
                }
                var columns = Enumerable.Range(0, batch.ColumnCount)
                    .Select(c => EngineeredWood.Arrow.ArrowCompute.Take(batch.Column(c), keep)).ToList();
                var taken = new RecordBatch(batch.Schema, columns, keep.Length);
                Batches.Add(taken); // disposed with the rest
                result.Add(taken);
            }
            return result;
        }

        public void Dispose()
        {
            foreach (var batch in Batches)
            {
                batch.Dispose();
            }
        }
    }

    // A key or value usable in a dictionary: byte[] compared by content, everything else by Equals.
    private readonly struct ValueKey : IEquatable<ValueKey>
    {
        public ValueKey(object? value) => Value = value;

        public object? Value { get; }

        public bool Equals(ValueKey other) => (Value, other.Value) switch
        {
            (null, null) => true,
            (byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b),
            (null, _) or (_, null) => false,
            _ => Value.Equals(other.Value),
        };

        public override bool Equals(object? obj) => obj is ValueKey other && Equals(other);

        public override int GetHashCode() => Value switch
        {
            null => 0,
            byte[] b => b.Length == 0 ? 1 : HashCode.Combine(b.Length, b[0], b[^1]),
            _ => Value.GetHashCode(),
        };
    }

    private sealed class KeyTuple : IEquatable<KeyTuple>
    {
        public KeyTuple(object?[] values) => Values = values;

        public object?[] Values { get; }

        public bool Equals(KeyTuple? other) =>
            other is not null && Values.Length == other.Values.Length
            && Values.Zip(other.Values).All(p => new ValueKey(p.First).Equals(new ValueKey(p.Second)));

        public override bool Equals(object? obj) => Equals(obj as KeyTuple);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var v in Values)
            {
                hash.Add(new ValueKey(v));
            }
            return hash.ToHashCode();
        }
    }
}
