// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using EngineeredWood.Iceberg;
using EngineeredWood.Iceberg.Data;
using EngineeredWood.Iceberg.Expressions;
using EngineeredWood.IO;
using EngineeredWood.TableFormat;
using Microsoft.Extensions.Logging;
using ArrowSchema = Apache.Arrow.Schema;
using IceSchema = EngineeredWood.Iceberg.Schema;
using IceTable = EngineeredWood.Iceberg.Table;

namespace Fabricator.Iceberg;

internal static partial class IcebergKeyDml
{
    /// <summary>The column of the combined MERGE's source that says which action of the statement a row belongs to.</summary>
    private const string ActionColumn = "__fabricator_merge_action";

    private enum StagedKind
    {
        Delete,
        Update,
        Insert,
    }

    /// <summary>One action of a MERGE INTO: its rows as COPIES in the table's Arrow types, named as the table's
    /// columns (the host frees its own buffers when the action's call returns, long before the commit).</summary>
    private sealed class StagedAction : IDisposable
    {
        public StagedAction(StagedKind kind, int schemaId, IReadOnlyList<string> setColumns, List<RecordBatch> batches,
                            List<KeyTuple> keys, long rows)
        {
            Kind = kind;
            SchemaId = schemaId;
            SetColumns = setColumns;
            Batches = batches;
            Keys = keys;
            Rows = rows;
        }

        public StagedKind Kind { get; }
        public int SchemaId { get; }
        public IReadOnlyList<string> SetColumns { get; }
        public List<RecordBatch> Batches { get; }
        public List<KeyTuple> Keys { get; }
        public long Rows { get; }

        public void Dispose()
        {
            foreach (var batch in Batches)
            {
                batch.Dispose();
            }
        }
    }

    /// <summary>
    /// The actions of ONE MERGE INTO, committed as ONE engineered-wood <c>MergeAsync</c> (one snapshot). DuckDB runs a
    /// MERGE INTO as one operator per action; the host marks the statement's transaction buffered (capability
    /// <c>merge_single_commit</c>), each action's rows are staged here, and the transaction's commit runs them
    /// together: the source holds every staged row with a column naming its action, a DELETE is
    /// <c>WHEN MATCHED AND action = n THEN DELETE</c>, an UPDATE <c>WHEN MATCHED AND action = n THEN UPDATE SET c =
    /// source.c</c>, the INSERTs <c>WHEN NOT MATCHED AND action = n THEN INSERT</c>. Inserts alone are one append.
    /// </summary>
    /// <remarks>
    /// <para><b>⚠ One MERGE by key cannot insert a row whose key a target row holds</b>: it would MATCH it, no clause
    /// would apply, and the row would be silently dropped. DuckDB's own MERGE matched by its ON condition, which need
    /// not be the identifier fields, so such a row can occur; it is refused at the commit with nothing changed (Iceberg
    /// does not enforce identifier fields, so a second row with that key is what the statement would otherwise have
    /// written).</para>
    /// <para>The checks run against the snapshot current at the commit; what is left is the window between them and
    /// the commit itself, as for a single DELETE or UPDATE.</para>
    /// </remarks>
    internal sealed class StagedMerge : IDisposable
    {
        private readonly object _lock = new();
        private readonly Dictionary<TableIdentifier, List<StagedAction>> _tables = new();

        public long StageDelete(ICatalog catalog, TableIdentifier id, IArrowArrayStream keys)
        {
            var schema = CurrentSchema(catalog.LoadTableAsync(id).GetAwaiter().GetResult());
            using var source = Source.Read(keys, setColumnCount: 0, schema);
            var seen = new HashSet<KeyTuple>();
            var keep = source.Rows.Where(r => seen.Add(r.Key)).ToList();
            Add(id, Copy(StagedKind.Delete, System.Array.Empty<string>(), source, keep, schema));
            return keep.Count;
        }

        public long StageUpdate(ICatalog catalog, TableIdentifier id, int setColumnCount, IArrowArrayStream data)
        {
            var schema = CurrentSchema(catalog.LoadTableAsync(id).GetAwaiter().GetResult());
            using var source = Source.Read(data, setColumnCount, schema);
            // A key handed over twice: the same values are one change, different ones are refused (as UpdateCore).
            var first = new Dictionary<KeyTuple, SourceRow>();
            var keep = new List<SourceRow>();
            foreach (var row in source.Rows)
            {
                if (first.TryGetValue(row.Key, out var earlier))
                {
                    if (!source.SameSetValues(earlier, row))
                    {
                        throw new InvalidOperationException(
                            "ewiceberg: the UPDATE assigns two different values to one row (it matched more than once)");
                    }
                    continue;
                }
                first[row.Key] = row;
                keep.Add(row);
            }
            if (keep.Count > 0 && source.SetColumns.Count == 0)
            {
                throw new NotSupportedException(
                    "ewiceberg: this UPDATE sets only identifier fields, each to its own value; there is nothing to change");
            }
            Add(id, Copy(StagedKind.Update, source.SetColumns.Select(c => c.Name).ToList(), source, keep, schema));
            return keep.Count;
        }

        public long StageInsert(ICatalog catalog, TableIdentifier id, IArrowArrayStream data)
        {
            var schema = CurrentSchema(catalog.LoadTableAsync(id).GetAwaiter().GetResult());
            var target = IcebergArrowSchema.ToArrowSchema(schema);
            var keyColumns = IdentifierColumns(schema).Select(n => Column(schema, n)).ToList();
            var batches = new List<RecordBatch>();
            var keys = new List<KeyTuple>();
            long rows = 0;
            try
            {
                // Conform releases each of the host's batches when it moves on: the rows are copied before that.
                foreach (var conformed in IcebergWrite.Conform(data, schema).ToBlockingEnumerable())
                {
                    var all = Enumerable.Range(0, conformed.Length).ToArray();
                    var copy = new RecordBatch(target,
                        Enumerable.Range(0, conformed.ColumnCount)
                            .Select(c => EngineeredWood.Arrow.ArrowCompute.Take(conformed.Column(c), all)).ToList(),
                        conformed.Length);
                    batches.Add(copy);
                    rows += copy.Length;
                    if (keyColumns.Count > 0)
                    {
                        keys.AddRange(KeysOf(copy, keyColumns));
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
            Add(id, new StagedAction(StagedKind.Insert, schema.SchemaId, target.FieldsList.Select(f => f.Name).ToList(),
                                     batches, keys, rows));
            return rows;
        }

        private void Add(TableIdentifier id, StagedAction action)
        {
            if (action.Rows == 0)
            {
                action.Dispose();
                return;
            }
            lock (_lock)
            {
                if (!_tables.TryGetValue(id, out var actions))
                {
                    _tables[id] = actions = new List<StagedAction>();
                }
                actions.Add(action);
            }
        }

        /// <summary>The staged actions of every table, each table's as one commit.</summary>
        public void Commit(ICatalog catalog, Func<IceTable, StorageResolver> resolverOf)
        {
            foreach (var (id, actions) in _tables)
            {
                var table = catalog.LoadTableAsync(id).GetAwaiter().GetResult();
                var schema = CurrentSchema(table);
                if (actions.Any(a => a.SchemaId != schema.SchemaId))
                {
                    throw new InvalidOperationException(
                        $"ewiceberg: the schema of {id} changed while the MERGE INTO ran; nothing was changed");
                }
                var resolver = resolverOf(table);
                var facade = new EngineeredWood.Iceberg.Data.IcebergTable(catalog, id, resolver);
                if (actions.All(a => a.Kind == StagedKind.Insert))
                {
                    facade.AppendAsync(Each(actions.SelectMany(a => a.Batches))).GetAwaiter().GetResult();
                    Log.LogDebug("iceberg {Table}: MERGE INTO, {Actions} INSERT action(s), {Rows} row(s) -> one append",
                                 id, actions.Count, actions.Sum(a => a.Rows));
                    continue;
                }
                var keyColumns = IdentifierColumns(schema).Select(n => Column(schema, n)).ToList();
                CheckKeys(table, resolver, keyColumns, actions);
                Merge(facade, id, schema, keyColumns, actions);
            }
        }

        private static void Merge(EngineeredWood.Iceberg.Data.IcebergTable facade, TableIdentifier id, IceSchema schema,
                                  IReadOnlyList<NestedField> keyColumns, List<StagedAction> actions)
        {
            var target = IcebergArrowSchema.ToArrowSchema(schema);
            if (target.GetFieldIndex(ActionColumn) >= 0)
            {
                throw new NotSupportedException($"ewiceberg: the table has a column named {ActionColumn}");
            }
            var fields = new List<Field> { new(ActionColumn, Int32Type.Default, nullable: false) };
            fields.AddRange(target.FieldsList.Select(f => new Field(f.Name, f.DataType, nullable: true, f.Metadata)));
            var sourceSchema = new ArrowSchema(fields, null);
            var whenMatched = new List<MergeAction>();
            var whenNotMatched = new List<MergeAction>();
            var made = new List<IArrowArray>(); // the action tags and NULL columns built here; the rest are the copies
            var batches = new List<RecordBatch>();
            int next = 0;
            int insertTag = -1;
            try
            {
                foreach (var action in actions)
                {
                    int tag;
                    if (action.Kind == StagedKind.Insert)
                    {
                        if (insertTag < 0)
                        {
                            insertTag = next++;
                            whenNotMatched.Add(MergeAction.InsertColumns(target.FieldsList.Select(f => f.Name).ToArray())
                                .When(IsAction(insertTag)));
                        }
                        tag = insertTag;
                    }
                    else
                    {
                        tag = next++;
                        var clause = action.Kind == StagedKind.Delete
                            ? MergeAction.Delete
                            : MergeAction.UpdateColumns(action.SetColumns.ToArray());
                        whenMatched.Add(clause.When(IsAction(tag)));
                    }
                    foreach (var batch in action.Batches)
                    {
                        var columns = new List<IArrowArray>(fields.Count);
                        var tags = Tags(tag, batch.Length);
                        made.Add(tags);
                        columns.Add(tags);
                        foreach (var field in target.FieldsList)
                        {
                            int i = batch.Schema.GetFieldIndex(field.Name);
                            if (i >= 0)
                            {
                                columns.Add(batch.Column(i));
                                continue;
                            }
                            var nulls = EngineeredWood.Arrow.ArrowCompute.MakeNullArray(field.DataType, batch.Length);
                            made.Add(nulls);
                            columns.Add(nulls);
                        }
                        batches.Add(new RecordBatch(sourceSchema, columns, batch.Length));
                    }
                }
                var options = new MergeOptions
                {
                    Keys = keyColumns.Select(k => k.Name).ToList(),
                    WhenMatched = whenMatched,
                    WhenNotMatched = whenNotMatched,
                };
                var result = facade.MergeAsync(batches, options).GetAwaiter().GetResult();
                var m = result.Metrics;
                Log.LogDebug("iceberg {Table}: MERGE INTO, {Actions} action(s) in one MERGE -> snapshot {Snapshot}, {Mode}: " +
                             "{Deleted} deleted, {Updated} updated, {Inserted} inserted", id, actions.Count,
                             result.SnapshotId, result.Mode, m.NumTargetRowsMatchedDeleted, m.NumTargetRowsMatchedUpdated,
                             m.NumTargetRowsInserted);
            }
            finally
            {
                // not the batches: their other columns are the staged copies, released with the StagedMerge
                foreach (var array in made)
                {
                    array.Dispose();
                }
            }
        }

        // A row DuckDB changes must be the only row with its key, no row is changed by two actions, and no inserted
        // row's key may exist (see the remarks above). Counted in the current snapshot, before anything is written.
        private static void CheckKeys(IceTable table, StorageResolver resolver, IReadOnlyList<NestedField> keyColumns,
                                      List<StagedAction> actions)
        {
            var changed = new HashSet<KeyTuple>();
            foreach (var key in actions.Where(a => a.Kind != StagedKind.Insert).SelectMany(a => a.Keys))
            {
                if (!changed.Add(key))
                {
                    throw new InvalidOperationException(
                        "ewiceberg: two actions of the MERGE INTO change one row (it matched more than once); nothing was changed");
                }
            }
            var inserted = actions.Where(a => a.Kind == StagedKind.Insert).SelectMany(a => a.Keys).ToHashSet();
            var counts = CountKeys(table, resolver, keyColumns, changed.Concat(inserted).ToHashSet());
            long rows = changed.Sum(k => counts.TryGetValue(k, out int n) ? n : 0);
            if (rows > changed.Count)
            {
                throw new InvalidOperationException(
                    $"ewiceberg: the identifier fields of {table.Identifier} ({string.Join(", ", keyColumns.Select(k => k.Name))}) " +
                    $"do not identify its rows: {rows} rows hold the {changed.Count} key(s) this statement selected, and Iceberg " +
                    "does not enforce them. Nothing was changed.");
            }
            var existing = inserted.Where(counts.ContainsKey).ToList();
            if (existing.Count > 0)
            {
                throw new InvalidOperationException(
                    $"ewiceberg: the MERGE INTO inserts {existing.Count} row(s) whose identifier fields " +
                    $"({string.Join(", ", keyColumns.Select(k => k.Name))}) a row of {table.Identifier} already holds, e.g. " +
                    $"({string.Join(", ", existing[0].Values.Select(v => v?.ToString() ?? "NULL"))}). One MERGE by those " +
                    "fields would match such a row instead of inserting it. Nothing was changed.");
            }
        }

        public void Dispose()
        {
            foreach (var action in _tables.Values.SelectMany(a => a))
            {
                action.Dispose();
            }
            _tables.Clear();
        }
    }

    private static EngineeredWood.Expressions.Predicate IsAction(int tag) =>
        EngineeredWood.Expressions.Expressions.Equal(ActionColumn, EngineeredWood.Expressions.LiteralValue.Of(tag));

    private static Int32Array Tags(int tag, int length)
    {
        var builder = new Int32Array.Builder().Reserve(length);
        for (int i = 0; i < length; i++)
        {
            builder.Append(tag);
        }
        return builder.Build();
    }

    private static async IAsyncEnumerable<RecordBatch> Each(IEnumerable<RecordBatch> batches)
    {
        foreach (var batch in batches)
        {
            yield return batch;
        }
        await Task.CompletedTask;
    }

    /// <summary>The kept rows of the host's batches as copies in the table's Arrow types (nullable fields, named as the
    /// table's columns), and their keys read from the copies (the values the table's own reader yields).</summary>
    private static StagedAction Copy(StagedKind kind, IReadOnlyList<string> setColumns, Source source, List<SourceRow> keep,
                                     IceSchema schema)
    {
        var target = IcebergArrowSchema.ToArrowSchema(schema);
        var batches = new List<RecordBatch>();
        var keys = new List<KeyTuple>();
        try
        {
            foreach (var group in keep.GroupBy(r => r.Batch).OrderBy(g => g.Key))
            {
                var batch = source.Batches[group.Key];
                var rows = group.Select(r => r.Row).ToArray();
                var copyFields = new List<Field>(batch.ColumnCount);
                var columns = new List<IArrowArray>(batch.ColumnCount);
                for (int c = 0; c < batch.ColumnCount; c++)
                {
                    string name = batch.Schema.GetFieldByIndex(c).Name;
                    var field = target.GetFieldByName(name)
                        ?? throw new InvalidOperationException($"ewiceberg: the table has no column '{name}'");
                    // ⚠ the conformed array is not disposed: it can share the host's buffers, which the Source releases
                    var conformed = IcebergWrite.ConformArray(batch.Column(c), field.DataType, name);
                    columns.Add(EngineeredWood.Arrow.ArrowCompute.Take(conformed, rows));
                    copyFields.Add(new Field(field.Name, field.DataType, nullable: true, field.Metadata));
                }
                var copy = new RecordBatch(new ArrowSchema(copyFields, null), columns, rows.Length);
                batches.Add(copy);
                keys.AddRange(KeysOf(copy, source.KeyColumns));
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
        return new StagedAction(kind, schema.SchemaId, setColumns, batches, keys, keep.Count);
    }

    private static IEnumerable<KeyTuple> KeysOf(RecordBatch batch, IReadOnlyList<NestedField> keyColumns)
    {
        var at = keyColumns.Select(k => batch.Schema.GetFieldIndex(k.Name)).ToArray();
        for (int r = 0; r < batch.Length; r++)
        {
            var values = new object?[keyColumns.Count];
            for (int c = 0; c < keyColumns.Count; c++)
            {
                values[c] = Scalar(batch.Column(at[c]), r, keyColumns[c].Name)
                    ?? throw new InvalidOperationException(
                        $"ewiceberg: a row whose identifier field '{keyColumns[c].Name}' is NULL");
            }
            yield return new KeyTuple(values);
        }
    }

    // How many rows of the current snapshot (or of a transaction branch's head) hold each of the keys (a key no row
    // holds is absent).
    private static Dictionary<KeyTuple, int> CountKeys(IceTable table, StorageResolver resolver,
                                                       IReadOnlyList<NestedField> keyColumns, HashSet<KeyTuple> keys,
                                                       string? branch = null)
    {
        var counts = new Dictionary<KeyTuple, int>();
        if (keys.Count == 0)
        {
            return counts;
        }
        var scan = new TableScan(table.Metadata, resolver);
        if (branch is not null && table.Metadata.Refs.TryGetValue(branch, out var head))
        {
            scan = scan.UseSnapshot(head.SnapshotId);
        }
        if (LeadFilter(keyColumns, keys) is { } filter)
        {
            scan = scan.Filter(filter);
        }
        var plan = scan.PlanFilesAsync().AsTask().GetAwaiter().GetResult();
        var readFields = keyColumns.Select(k => plan.Schema.Fields.First(f => f.Id == k.Id)).ToList();
        var readSchema = new IceSchema(plan.Schema.SchemaId, readFields);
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
                    var key = new KeyTuple(values);
                    if (keys.Contains(key))
                    {
                        counts[key] = counts.TryGetValue(key, out int n) ? n + 1 : 1;
                    }
                }
            }
        }
        return counts;
    }
}
