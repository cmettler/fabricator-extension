// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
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
using Array = System.Array;
using IceSchema = EngineeredWood.Iceberg.Schema;
using IceTable = EngineeredWood.Iceberg.Table;
using ScanPlan = EngineeredWood.Iceberg.Expressions.ScanPlan;

namespace Fabricator.Iceberg;

/// <summary>An Iceberg table of an <see cref="IcebergCatalog"/>: its identity; <see cref="Bind"/> loads it.</summary>
internal sealed class IcebergTable : ITable
{
    private readonly IcebergCatalog _catalog;

    public IcebergTable(IcebergCatalog catalog, string schemaName, string tableName)
    {
        _catalog = catalog;
        SchemaName = schemaName;
        TableName = tableName;
    }

    public string SchemaName { get; }
    public string TableName { get; }

    public ITableBinding Bind(ITransaction? transaction, TableAt? at = null)
    {
        var id = new TableIdentifier(IcebergCatalog.ToNamespace(SchemaName), TableName);
        IceTable table;
        try
        {
            table = _catalog.Catalog.LoadTableAsync(id).GetAwaiter().GetResult();
        }
        catch (NoSuchTableException e)
        {
            throw new ObjectNotFoundException("table", $"{SchemaName}.{TableName}", e);
        }
        catch (NoSuchNamespaceException e)
        {
            throw new ObjectNotFoundException("table", $"{SchemaName}.{TableName}", e);
        }
        var resolver = _catalog.Register(table.Metadata.Location);
        // A catalog that vends credentials gives the table a resolver of its own, with ours as the fallback. An explicit
        // transaction reads its pinned snapshot or its branch (IcebergTxn); a time-travel reference reads what it names.
        return new IcebergTableBinding(_catalog.Catalog, table, table.Resolver ?? resolver, at,
                                       at is null ? _catalog.ExplicitTxn(AmbientTransaction.Current) : null);
    }
}

/// <summary>
/// One reference to an Iceberg table: its schema (the snapshot's own for a time-travel reference) and the scan, which
/// plans with engineered-wood's <see cref="TableScan"/> and reads with its <see cref="IcebergTableReader"/>: delete
/// files, residual filters and the field-id projection are all engineered-wood's.
/// </summary>
internal sealed class IcebergTableBinding : ITableBinding, IDeleteWhereShape
{
    private static readonly ILogger Log = FabricatorLog.CreateLogger("Fabricator.Iceberg");

    private readonly ICatalog _catalog;
    private readonly IceTable _table;
    private readonly StorageResolver _resolver;
    private readonly TableAt? _at;
    private readonly IcebergTxn? _txn;
    private readonly Snapshot? _snapshot;
    private readonly IceSchema _schema;

    public IcebergTableBinding(ICatalog catalog, IceTable table, StorageResolver resolver, TableAt? at,
                               IcebergTxn? txn = null)
    {
        _catalog = catalog;
        _table = table;
        _resolver = resolver;
        _at = at;
        _txn = txn;
        _snapshot = SnapshotFor(table.Metadata, at);
        // Iceberg Java's choice, which the planner makes too: a time-travel reference reads with the snapshot's own
        // schema, the current reference with the table's current schema.
        int schemaId = at is not null && _snapshot?.SchemaId is int sid ? sid : table.Metadata.CurrentSchemaId;
        _schema = table.Metadata.Schemas.First(s => s.SchemaId == schemaId);
        Schema = Annotate(IcebergArrowSchema.ToArrowSchema(_schema), _schema);
    }

    // engineered-wood reads an Iceberg uuid as plain fixed_size_binary(16), as Iceberg Java does; DuckDB reads that
    // as BLOB. The canonical arrow.uuid extension makes it DuckDB's UUID. Top-level columns only, for now.
    internal static ArrowSchema Annotate(ArrowSchema arrow, IceSchema iceberg)
    {
        var uuids = new HashSet<string>(iceberg.Fields.Where(f => f.Type is UuidType).Select(f => f.Name), StringComparer.Ordinal);
        if (uuids.Count == 0)
        {
            return arrow;
        }
        var fields = arrow.FieldsList.Select(f => !uuids.Contains(f.Name)
            ? f
            : new Field(f.Name, f.DataType, f.IsNullable,
                (f.Metadata ?? new Dictionary<string, string>())
                    .Where(kv => !kv.Key.StartsWith("ARROW:extension:", StringComparison.Ordinal))
                    .Append(new KeyValuePair<string, string>("ARROW:extension:name", "arrow.uuid"))
                    .Append(new KeyValuePair<string, string>("ARROW:extension:metadata", ""))));
        return new ArrowSchema(fields.ToList(), arrow.Metadata);
    }

    public ArrowSchema Schema { get; }

    // The table's identifier fields (Iceberg's primary key, not enforced): the host's rowid path collects their values
    // for whatever DuckDB itself evaluated, and IcebergKeyDml changes those rows (refusing keys that name more rows).
    public IReadOnlyList<string> RowIdColumns() => IcebergKeyDml.IdentifierColumns(_schema);
    // engineered-wood's metadata columns, filled by its reader (MetadataColumns): queryable by name, not in SELECT *.
    // _partition is left out: its type is the table's partition type, which a time-travel reference may change.
    private static readonly NestedField[] MetaFields =
    {
        MetadataColumns.FilePath, MetadataColumns.RowPosition, MetadataColumns.SpecId, MetadataColumns.RowId,
        MetadataColumns.LastUpdatedSequenceNumber,
    };

    private static readonly ArrowSchema MetaArrow = IcebergArrowSchema.ToArrowSchema(new IceSchema(0, MetaFields));

    public IReadOnlyList<VirtualColumn> VirtualColumns() => new[]
    {
        new VirtualColumn("_file", "VARCHAR"), new VirtualColumn("_pos", "BIGINT"),
        new VirtualColumn("_spec_id", "INTEGER"), new VirtualColumn("_row_id", "BIGINT"),
        new VirtualColumn("_last_updated_sequence_number", "BIGINT"),
    };
    public IReadOnlyList<NdvEntry> ColumnNdv() => Array.Empty<NdvEntry>();
    public string? TableComment() => null;

    // The write-defaults, as constants DuckDB puts in for VALUES (..., DEFAULT) (IcebergDefaults.DuckDbText).
    public IReadOnlyDictionary<string, string>? ColumnDefaults()
    {
        Dictionary<string, string>? defaults = null;
        foreach (var field in _schema.Fields)
        {
            if (IcebergDefaults.DuckDbText(field) is { } text)
            {
                (defaults ??= new Dictionary<string, string>(StringComparer.Ordinal))[field.Name] = text;
            }
        }
        return defaults;
    }

    // The snapshot summary's total-records (costing only).
    public long? ApproximateRowCount() =>
        _snapshot?.Summary is { } summary && summary.TryGetValue("total-records", out var total)
        && long.TryParse(total, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)
            ? n
            : null;

    public IArrowArrayStream Scan(string? specJson, IArrowArrayStream? filterValues)
    {
        var values = FilterConstants.Read(filterValues);
        var spec = ScanSpec.Parse(specJson);
        var wanted = spec?.Columns is { Count: > 0 } columns
            ? columns
            : _schema.Fields.Select(f => f.Name).ToList();
        var outSchema = new ArrowSchema(wanted.Select(Field).ToList(), Schema.Metadata);
        if (spec?.SchemaOnly == true)
        {
            return new InMemoryArrayStream(outSchema, Array.Empty<RecordBatch>());
        }

        // In an explicit transaction: the snapshot pinned at the table's first read, or the transaction's branch head.
        long? snapshot = null;
        if (_txn is not null)
        {
            (snapshot, bool empty) = _txn.Read(_table.Identifier, _table.Metadata);
            if (empty)
            {
                return new InMemoryArrayStream(outSchema, Array.Empty<RecordBatch>());
            }
        }

        // The host's filters as engineered-wood's predicate: it prunes manifests and files, and the reader keeps only
        // the rows each task's residual matches. DuckDB applies every filter again above the scan.
        Predicate? predicate = null;
        try
        {
            predicate = new DeltaFilterBuilder(values, TypedLiteral).Build(spec?.Filter);
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or InvalidOperationException)
        {
            Log.LogDebug(e, "iceberg {Table}: filter not translated, scanning without it", _table.Identifier);
        }
        var plan = Plan(predicate, snapshot);

        // Read the wanted columns and every column the filter names (the reader evaluates residuals on them).
        var names = new HashSet<string>(wanted, StringComparer.Ordinal);
        if (predicate is not null)
        {
            foreach (var c in FilterColumns(spec?.Filter))
            {
                names.Add(c);
            }
        }
        var readFields = plan.Schema.Fields.Where(f => names.Contains(f.Name))
                             .Concat(MetaFields.Where(f => names.Contains(f.Name))).ToList();
        if (readFields.Count == 0)
        {
            // count(*): one column to carry the row count
            readFields = plan.Schema.Fields.Take(1).ToList();
        }
        var readSchema = new IceSchema(plan.Schema.SchemaId, readFields, plan.Schema.IdentifierFieldIds);
        var readNames = readFields.Select(f => f.Name).ToList();
        var indices = wanted.Select(w => readNames.IndexOf(w)).ToArray();
        if (indices.Any(i => i < 0))
        {
            throw new InvalidOperationException(
                $"ewiceberg: {_table.Identifier} has no column(s) {string.Join(", ", wanted.Where((_, k) => indices[k] < 0))}");
        }
        Log.LogDebug("iceberg {Table}: snapshot {Snapshot}, {Tasks} task(s), filter {Filter}, read {Columns}",
                     _table.Identifier, plan.Snapshot?.SnapshotId, plan.Tasks.Count, predicate, string.Join(",", readNames));
        var reader = new IcebergTableReader(_table.Metadata, _resolver);
        return new AsyncEnumerableArrowStream(outSchema, Project(reader.ReadAsync(plan, readSchema), outSchema, indices,
                                                                 readNames.Count));
    }

    // The constants the Delta builder keeps out, as engineered-wood's Iceberg binder takes them for the column's type
    // (IcebergLiterals): a date as DateOnly, a timestamp with or without a zone as a DateTimeOffset at offset zero (a
    // zone-less one is its wall-clock reading as UTC), fixed and binary as bytes. Nanosecond timestamps stay out: the
    // host's constant arrives as a DateTimeOffset, whose 100 ns tick would round the bound, and a rounded bound can
    // prune a file that holds a match.
    private LiteralValue? TypedLiteral(string column, object value) =>
        IcebergKeyDml.Typed(_schema.Fields.FirstOrDefault(f => string.Equals(f.Name, column, StringComparison.Ordinal))?.Type,
                            value);

    private Field Field(string name) =>
        Schema.FieldsList.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal))
        ?? MetaArrow.FieldsList.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"ewiceberg: {_table.Identifier} has no column '{name}'");

    // A new scan each time: TableScan's builder methods change the scan they are called on.
    private TableScan NewScan(long? snapshot)
    {
        var scan = new TableScan(_table.Metadata, _resolver);
        if (snapshot is long id)
        {
            scan = scan.UseSnapshot(id);
        }
        else if (_at is { } at)
        {
            scan = at.Unit.Equals("version", StringComparison.OrdinalIgnoreCase)
                ? scan.UseSnapshot(long.Parse(at.Value, NumberStyles.Integer, CultureInfo.InvariantCulture))
                : scan.AsOfTime(ParseInstant(at.Value).ToUnixTimeMilliseconds());
        }
        return scan;
    }

    private ScanPlan Plan(Predicate? predicate, long? snapshot)
    {
        if (predicate is not null)
        {
            try
            {
                return NewScan(snapshot).Filter(predicate).PlanFilesAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (UnboundReferenceException e)
            {
                // A filter on a column the scan's schema does not bind (a struct member path, a case difference):
                // plan without it. DuckDB filters the rows anyway.
                Log.LogDebug(e, "iceberg {Table}: filter not bound, planning without it", _table.Identifier);
            }
        }
        return NewScan(snapshot).PlanFilesAsync().AsTask().GetAwaiter().GetResult();
    }

    private static Snapshot? SnapshotFor(TableMetadata metadata, TableAt? at)
    {
        if (at is null)
        {
            return metadata.CurrentSnapshotId is long id ? metadata.Snapshots.FirstOrDefault(s => s.SnapshotId == id) : null;
        }
        if (at.Value.Unit.Equals("version", StringComparison.OrdinalIgnoreCase))
        {
            long sid = long.Parse(at.Value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture);
            return metadata.Snapshots.FirstOrDefault(s => s.SnapshotId == sid)
                   ?? throw new ArgumentException($"ewiceberg: the table has no snapshot {sid}");
        }
        if (at.Value.Unit.Equals("timestamp", StringComparison.OrdinalIgnoreCase))
        {
            long ms = ParseInstant(at.Value.Value).ToUnixTimeMilliseconds();
            return metadata.Snapshots.Where(s => s.TimestampMs <= ms).OrderBy(s => s.TimestampMs).LastOrDefault()
                   ?? throw new ArgumentException($"ewiceberg: the table has no snapshot at or before {at.Value.Value}");
        }
        throw new NotSupportedException($"ewiceberg: AT ({at.Value.Unit} => ...) is not supported");
    }

    private static DateTimeOffset ParseInstant(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static IEnumerable<string> FilterColumns(FilterNode? node)
    {
        if (node is null)
        {
            yield break;
        }
        if (node.Col is { } col)
        {
            yield return col;
        }
        foreach (var child in node.Children ?? Enumerable.Empty<FilterNode>())
        {
            foreach (var c in FilterColumns(child))
            {
                yield return c;
            }
        }
    }

    // The reader's batches hold the read columns; the host gets the wanted ones, in its order.
    private static async IAsyncEnumerable<RecordBatch> Project(IAsyncEnumerable<RecordBatch> batches,
                                                               ArrowSchema outSchema, int[] indices, int readCount,
                                                               [EnumeratorCancellation] CancellationToken ct = default)
    {
        bool identity = indices.Length == readCount && indices.Select((v, k) => v == k).All(b => b);
        await foreach (var batch in batches.WithCancellation(ct).ConfigureAwait(false))
        {
            if (identity)
            {
                yield return new RecordBatch(outSchema, batch.Arrays, batch.Length);
                continue;
            }
            var keep = indices.Select(i => batch.Column(i)).ToList();
            for (int i = 0; i < batch.ColumnCount; i++)
            {
                if (!indices.Contains(i))
                {
                    batch.Column(i).Dispose();
                }
            }
            yield return new RecordBatch(outSchema, keep, batch.Length);
        }
    }

    // ---- row-level DELETE and UPDATE: engineered-wood's IcebergTable.DeleteAsync / UpdateAsync (#1107) ----
    // The host hands over a predicate only when every node rendered exactly (and, for an UPDATE, every SET value: a
    // constant, a column, integer + - *); anything else takes the rowid path, which this table does not offer, and
    // fails there. In autocommit each statement commits a snapshot of its own, as an INSERT does; in an explicit
    // transaction it goes to the transaction's branch (IcebergTxn), whose head engineered-wood's operation reads, and
    // waits for COMMIT. Copy-on-write or merge-on-read and the isolation level are the table's (write.delete.mode,
    // write.update.mode, write.*.isolation-level), as Spark reads them.

    public bool SupportsDeleteWhere => _at is null;

    public bool SupportsUpdateWhere => _at is null;

    // A later statement sees every earlier one (main in autocommit, the branch head in a transaction): no reason to keep
    // the shortcut to autocommit statements.
    bool IDeleteWhereShape.DeleteWhereAutocommitOnly => false;

    IReadOnlyList<string>? IDeleteWhereShape.DeleteWhereColumns => null;

    // engineered-wood compares strings as Spark does, by their UTF-8 bytes: DuckDB's order, no collation.
    bool IDeleteWhereShape.ExactStrings => true;

    public long DeleteWhere(FilterNode? filter, IArrowArrayStream? filterValues)
    {
        var values = FilterConstants.Read(filterValues);
        var predicate = DeltaFilterBuilder.BuildExact(filter, values, TypedLiteral);
        var result = Facade().DeleteAsync(predicate, branch: BranchForRowLevel()).GetAwaiter().GetResult();
        Log.LogDebug("iceberg {Table}: DELETE {Filter} -> snapshot {Snapshot}, {Mode}, {Rows} row(s)",
                     _table.Identifier, predicate, result.SnapshotId, result.Mode, result.RowsAffected);
        // null: the filter matched every row of every file it planned, and engineered-wood removed those files
        // without reading them, as Spark does
        return result.RowsAffected ?? IcebergKeyDml.RowsOfRemovedFiles(result.Table.Metadata, result.SnapshotId, _resolver);
    }

    public long UpdateWhere(IReadOnlyList<SetAssignment> set, FilterNode? filter, IArrowArrayStream? filterValues)
    {
        var values = FilterConstants.Read(filterValues);
        var predicate = DeltaFilterBuilder.BuildExact(filter, values, TypedLiteral);
        var assignments = set.Select(a => new ColumnAssignment(a.Col, Value(a.Col, a.Value, values))).ToList();
        var result = Facade().UpdateAsync(predicate, assignments, branch: BranchForRowLevel()).GetAwaiter().GetResult();
        Log.LogDebug("iceberg {Table}: UPDATE {Set} WHERE {Filter} -> snapshot {Snapshot}, {Mode}, {Rows} row(s)",
                     _table.Identifier, string.Join(", ", assignments), predicate, result.SnapshotId, result.Mode,
                     result.RowsAffected);
        return result.RowsAffected ?? 0;
    }

    private EngineeredWood.Iceberg.Data.IcebergTable Facade() =>
        new(_catalog, _table.Identifier, _resolver);

    private string? BranchForRowLevel() => _txn?.BranchFor(_catalog, _table.Identifier, _resolver, rowLevel: true);

    // A SET value as engineered-wood's expression: the column's own literal for a constant (the typed hook first, so a
    // date or timestamp is the column's kind), a column reference, or Spark's + - * (ANSI: an overflow throws, as
    // DuckDB's does).
    private Expression Value(string column, ValueNode node, IReadOnlyList<object?> values)
    {
        switch (node.Op)
        {
            case "const":
                if (node.Val is not int i || i < 0 || i >= values.Count)
                {
                    throw new NotSupportedException("ewiceberg: a SET constant without a readable value");
                }
                if (values[i] is not { } v)
                {
                    return EngineeredWood.Expressions.Expressions.Lit(LiteralValue.Null);
                }
                var literal = TypedLiteral(column, v) ?? DeltaFilterBuilder.Literal(v)
                    ?? throw new NotSupportedException($"ewiceberg: a SET value of type {v.GetType().Name} has no literal");
                return EngineeredWood.Expressions.Expressions.Lit(literal);
            case "col":
                return EngineeredWood.Expressions.Expressions.Ref(node.Col
                    ?? throw new NotSupportedException("ewiceberg: a SET column reference without a name"));
            case "+" or "-" or "*":
                if (node.Children is not { Count: 2 } children)
                {
                    throw new NotSupportedException($"ewiceberg: '{node.Op}' needs two operands");
                }
                return EngineeredWood.Expressions.Expressions.Call(node.Op,
                    Value(column, children[0], values), Value(column, children[1], values));
            default:
                throw new NotSupportedException($"ewiceberg: a SET value '{node.Op}' is not supported");
        }
    }

    public void Dispose()
    {
    }
}
