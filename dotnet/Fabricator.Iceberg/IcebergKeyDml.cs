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
using IceSchema = EngineeredWood.Iceberg.Schema;
using IceTable = EngineeredWood.Iceberg.Table;

namespace Fabricator.Iceberg;

/// <summary>
/// Row-level DELETE and UPDATE by an Iceberg table's IDENTIFIER FIELDS (<c>identifier-field-ids</c>, Iceberg's
/// primary key): the host's rowid path. DuckDB evaluates the statement's predicate and SET values itself (any
/// function, any constant), and hands over the key of every matching row; this turns them into engineered-wood's
/// <see cref="EngineeredWood.Iceberg.Data.IcebergTable.DeleteAsync"/> / <c>UpdateAsync</c> with the keys as the
/// filter, so each statement is ONE snapshot, written in the table's mode at its isolation level, as the predicate
/// path writes it.
/// </summary>
/// <remarks>
/// <para><b>⚠ Iceberg does not enforce identifier fields.</b> Two rows with one key would both be changed although
/// DuckDB selected one. So before any change the rows holding the keys are counted in the current snapshot, and a
/// statement whose keys name more rows than there are keys is refused with nothing changed.</para>
/// <para>An UPDATE's per-row values become one <c>CASE</c> per assigned column: rows with equal values share a branch
/// (<c>CASE WHEN key IN (...) THEN v1 WHEN ... END</c>), evaluated by engineered-wood with Spark's rules. Past
/// <see cref="MaxValueGroups"/> distinct values in one column the statement is refused rather than made slow;
/// engineered-wood's MERGE (#1108) is the shape for that.</para>
/// </remarks>
internal static class IcebergKeyDml
{
    private static readonly ILogger Log = FabricatorLog.CreateLogger("Fabricator.Iceberg");

    /// <summary>The most distinct values one assigned column may take in one UPDATE (one CASE branch each).</summary>
    internal const int MaxValueGroups = 1000;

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

    public static long Delete(ICatalog catalog, StorageResolver resolver, TableIdentifier id, IArrowArrayStream keys)
    {
        var table = catalog.LoadTableAsync(id).GetAwaiter().GetResult();
        var schema = CurrentSchema(table);
        var rows = Read(keys, setColumnCount: 0, schema, out _, out var keyColumns);
        if (rows.Count == 0)
        {
            return 0;
        }
        var distinct = DistinctKeys(rows);
        var filter = KeyPredicate(keyColumns, distinct);
        RefuseDuplicates(table, resolver, filter, keyColumns, distinct.Count);
        var result = new EngineeredWood.Iceberg.Data.IcebergTable(catalog, id, resolver).DeleteAsync(filter)
            .GetAwaiter().GetResult();
        Log.LogDebug("iceberg {Table}: DELETE by {Count} identifier key(s) -> snapshot {Snapshot}, {Mode}, {Rows} row(s)",
                     id, distinct.Count, result.SnapshotId, result.Mode, result.RowsAffected);
        return result.RowsAffected ?? RowsOfRemovedFiles(result.Table.Metadata, result.SnapshotId, resolver);
    }

    public static long Update(ICatalog catalog, StorageResolver resolver, TableIdentifier id, int setColumnCount,
                              IArrowArrayStream data)
    {
        var table = catalog.LoadTableAsync(id).GetAwaiter().GetResult();
        var schema = CurrentSchema(table);
        var rows = Read(data, setColumnCount, schema, out var setColumns, out var keyColumns);
        if (rows.Count == 0)
        {
            return 0;
        }
        // One new value per key: DuckDB hands a row over once per match, so a key named twice with two different
        // values is a statement whose result depends on an order nobody chose.
        var byKey = new Dictionary<KeyTuple, object?[]>();
        bool conflicting = false;
        foreach (var row in rows)
        {
            if (byKey.TryGetValue(row.Key, out var earlier))
            {
                conflicting |= !SameValues(earlier, row.Set);
                continue;
            }
            byKey[row.Key] = row.Set;
        }
        var keys = byKey.Keys.ToList();
        var filter = KeyPredicate(keyColumns, keys);
        // First the table's own duplicates (the likelier cause of a key handed over twice), then the statement's.
        RefuseDuplicates(table, resolver, filter, keyColumns, keys.Count);
        if (conflicting)
        {
            throw new InvalidOperationException(
                "ewiceberg: the UPDATE assigns two different values to one row (it matched more than once)");
        }
        var assignments = new List<ColumnAssignment>(setColumns.Count);
        for (int c = 0; c < setColumns.Count; c++)
        {
            var field = setColumns[c];
            var groups = new Dictionary<ValueKey, List<KeyTuple>>();
            foreach (var (key, values) in byKey)
            {
                var vk = new ValueKey(values[c]);
                if (!groups.TryGetValue(vk, out var members))
                {
                    if (groups.Count == MaxValueGroups)
                    {
                        throw new NotSupportedException(
                            $"ewiceberg: this UPDATE gives column '{field.Name}' more than {MaxValueGroups} different values; " +
                            "that needs engineered-wood's MERGE (#1108), which is not there yet");
                    }
                    groups[vk] = members = new List<KeyTuple>();
                }
                members.Add(key);
            }
            Expression value;
            if (groups.Count == 1)
            {
                value = Value(field, groups.Keys.First().Value);
            }
            else
            {
                var arguments = new List<Expression>(groups.Count * 2);
                foreach (var (vk, members) in groups)
                {
                    arguments.Add(KeyPredicate(keyColumns, members));
                    arguments.Add(Value(field, vk.Value));
                }
                value = EngineeredWood.Expressions.Expressions.Call("case", arguments);
            }
            assignments.Add(new ColumnAssignment(field.Name, value));
        }
        var result = new EngineeredWood.Iceberg.Data.IcebergTable(catalog, id, resolver).UpdateAsync(filter, assignments)
            .GetAwaiter().GetResult();
        Log.LogDebug("iceberg {Table}: UPDATE of {Columns} by {Count} identifier key(s) -> snapshot {Snapshot}, {Mode}, {Rows} row(s)",
                     id, string.Join(",", setColumns.Select(f => f.Name)), keys.Count, result.SnapshotId, result.Mode,
                     result.RowsAffected);
        return result.RowsAffected ?? 0;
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

    private sealed record Row(KeyTuple Key, object?[] Set);

    // Reads the host's rows: the first setColumnCount columns are the SET values, the rest the key columns (named as
    // the table's identifier fields, which is how the host asked for them).
    private static List<Row> Read(IArrowArrayStream stream, int setColumnCount, IceSchema schema,
                                  out List<NestedField> setColumns, out List<NestedField> keyColumns)
    {
        using (stream)
        {
            var fields = stream.Schema.FieldsList;
            var identifiers = IdentifierColumns(schema);
            setColumns = fields.Take(setColumnCount).Select(f => Column(schema, f.Name)).ToList();
            keyColumns = fields.Skip(setColumnCount).Select(f => Column(schema, f.Name)).ToList();
            if (keyColumns.Count == 0 || keyColumns.Count != identifiers.Count
                || keyColumns.Any(k => !identifiers.Contains(k.Name, StringComparer.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"ewiceberg: the row keys ({string.Join(", ", keyColumns.Select(k => k.Name))}) are not the table's " +
                    $"identifier fields ({string.Join(", ", identifiers)})");
            }
            var rows = new List<Row>();
            while (stream.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult() is { } batch)
            {
                using (batch)
                {
                    for (int r = 0; r < batch.Length; r++)
                    {
                        var set = new object?[setColumnCount];
                        for (int c = 0; c < setColumnCount; c++)
                        {
                            set[c] = Scalar(batch.Column(c), r, setColumns[c].Name);
                        }
                        var key = new object?[keyColumns.Count];
                        for (int c = 0; c < keyColumns.Count; c++)
                        {
                            key[c] = Scalar(batch.Column(setColumnCount + c), r, keyColumns[c].Name)
                                ?? throw new InvalidOperationException(
                                    $"ewiceberg: a row whose identifier field '{keyColumns[c].Name}' is NULL");
                        }
                        rows.Add(new Row(new KeyTuple(key), set));
                    }
                }
            }
            return rows;
        }
    }

    private static object? Scalar(IArrowArray array, int row, string column)
    {
        try
        {
            return ArrowValueReader.ReadScalar(array, row);
        }
        catch (NotSupportedException e)
        {
            throw new NotSupportedException($"ewiceberg: a value of column '{column}' cannot be handed over: {e.Message}", e);
        }
    }

    private static NestedField Column(IceSchema schema, string name) =>
        schema.Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal))
        ?? schema.Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"ewiceberg: the table has no column '{name}'");

    private static List<KeyTuple> DistinctKeys(List<Row> rows) => rows.Select(r => r.Key).Distinct().ToList();

    private static LiteralValue Literal(NestedField field, object value) =>
        Typed(field.Type, value) ?? DeltaFilterBuilder.Literal(value)
        ?? throw new NotSupportedException(
            $"ewiceberg: a value of type {value.GetType().Name} for column '{field.Name}' has no literal");

    private static Expression Value(NestedField field, object? value) =>
        EngineeredWood.Expressions.Expressions.Lit(value is null ? LiteralValue.Null : Literal(field, value));

    // key IN (...) for one key column; for several, an OR of one AND per key.
    private static Predicate KeyPredicate(IReadOnlyList<NestedField> keyColumns, IReadOnlyList<KeyTuple> keys)
    {
        if (keyColumns.Count == 1)
        {
            var literals = keys.Select(k => Literal(keyColumns[0], k.Values[0]!)).ToArray();
            return literals.Length == 1
                ? EngineeredWood.Expressions.Expressions.Equal(keyColumns[0].Name, literals[0])
                : EngineeredWood.Expressions.Expressions.In(keyColumns[0].Name, literals);
        }
        var terms = keys.Select(k => EngineeredWood.Expressions.Expressions.And(
            keyColumns.Select((col, i) => (Predicate)EngineeredWood.Expressions.Expressions.Equal(
                col.Name, Literal(col, k.Values[i]!))).ToArray())).ToArray();
        return terms.Length == 1 ? terms[0] : EngineeredWood.Expressions.Expressions.Or(terms);
    }

    // Iceberg does not enforce identifier fields: count the rows the keys name, in the snapshot the change will read,
    // before anything is written.
    private static void RefuseDuplicates(IceTable table, StorageResolver resolver, Predicate filter,
                                         IReadOnlyList<NestedField> keyColumns, int keyCount)
    {
        var plan = new TableScan(table.Metadata, resolver).Filter(filter).PlanFilesAsync().AsTask()
            .GetAwaiter().GetResult();
        var names = keyColumns.Select(k => k.Name).ToHashSet(StringComparer.Ordinal);
        var readSchema = new IceSchema(plan.Schema.SchemaId, plan.Schema.Fields.Where(f => names.Contains(f.Name)).ToList());
        long rows = 0;
        foreach (var batch in new IcebergTableReader(table.Metadata, resolver).ReadAsync(plan, readSchema)
                     .ToBlockingEnumerable())
        {
            rows += batch.Length;
            batch.Dispose();
        }
        if (rows > keyCount)
        {
            throw new InvalidOperationException(
                $"ewiceberg: the identifier fields of {table.Identifier} ({string.Join(", ", names)}) do not identify its " +
                $"rows: {rows} rows hold the {keyCount} key(s) this statement selected, and Iceberg does not enforce them. " +
                "Nothing was changed.");
        }
    }

    private static bool SameValues(object?[] a, object?[] b) =>
        a.Length == b.Length && a.Zip(b).All(p => new ValueKey(p.First).Equals(new ValueKey(p.Second)));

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
