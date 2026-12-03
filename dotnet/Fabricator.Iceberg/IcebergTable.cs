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
        // A catalog that vends credentials gives the table a resolver of its own, with ours as the fallback.
        return new IcebergTableBinding(table, table.Resolver ?? resolver, at);
    }
}

/// <summary>
/// One reference to an Iceberg table: its schema (the snapshot's own for a time-travel reference) and the scan, which
/// plans with engineered-wood's <see cref="TableScan"/> and reads with its <see cref="IcebergTableReader"/>: delete
/// files, residual filters and the field-id projection are all engineered-wood's.
/// </summary>
internal sealed class IcebergTableBinding : ITableBinding
{
    private static readonly ILogger Log = FabricatorLog.CreateLogger("Fabricator.Iceberg");

    private readonly IceTable _table;
    private readonly StorageResolver _resolver;
    private readonly TableAt? _at;
    private readonly Snapshot? _snapshot;
    private readonly IceSchema _schema;

    public IcebergTableBinding(IceTable table, StorageResolver resolver, TableAt? at)
    {
        _table = table;
        _resolver = resolver;
        _at = at;
        _snapshot = SnapshotFor(table.Metadata, at);
        // Iceberg Java's choice, which the planner makes too: a time-travel reference reads with the snapshot's own
        // schema, the current reference with the table's current schema.
        int schemaId = at is not null && _snapshot?.SchemaId is int sid ? sid : table.Metadata.CurrentSchemaId;
        _schema = table.Metadata.Schemas.First(s => s.SchemaId == schemaId);
        Schema = Annotate(IcebergArrowSchema.ToArrowSchema(_schema), _schema);
    }

    // engineered-wood reads an Iceberg uuid as plain fixed_size_binary(16), as Iceberg Java does; DuckDB reads that
    // as BLOB. The canonical arrow.uuid extension makes it DuckDB's UUID. Top-level columns only, for now.
    private static ArrowSchema Annotate(ArrowSchema arrow, IceSchema iceberg)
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

    public IReadOnlyList<string> RowIdColumns() => Array.Empty<string>();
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
        var plan = Plan(predicate);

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
    private LiteralValue? TypedLiteral(string column, object value)
    {
        var field = _schema.Fields.FirstOrDefault(f => string.Equals(f.Name, column, StringComparison.Ordinal));
        return (field?.Type, value) switch
        {
            (DateType, DateTime d) when d.TimeOfDay == TimeSpan.Zero => (LiteralValue?)LiteralValue.Of(DateOnly.FromDateTime(d)),
            (TimestampType, DateTime d) => LiteralValue.Of(new DateTimeOffset(d.Ticks, TimeSpan.Zero)),
            (TimestamptzType, DateTimeOffset o) => LiteralValue.Of(o.ToUniversalTime()),
            (FixedType or BinaryType, byte[] b) => LiteralValue.Of(b),
            _ => null,
        };
    }

    private Field Field(string name) =>
        Schema.FieldsList.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal))
        ?? MetaArrow.FieldsList.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"ewiceberg: {_table.Identifier} has no column '{name}'");

    // A new scan each time: TableScan's builder methods change the scan they are called on.
    private TableScan NewScan()
    {
        var scan = new TableScan(_table.Metadata, _resolver);
        if (_at is { } at)
        {
            scan = at.Unit.Equals("version", StringComparison.OrdinalIgnoreCase)
                ? scan.UseSnapshot(long.Parse(at.Value, NumberStyles.Integer, CultureInfo.InvariantCulture))
                : scan.AsOfTime(ParseInstant(at.Value).ToUnixTimeMilliseconds());
        }
        return scan;
    }

    private ScanPlan Plan(Predicate? predicate)
    {
        if (predicate is not null)
        {
            try
            {
                return NewScan().Filter(predicate).PlanFilesAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (UnboundReferenceException e)
            {
                // A filter on a column the scan's schema does not bind (a struct member path, a case difference):
                // plan without it. DuckDB filters the rows anyway.
                Log.LogDebug(e, "iceberg {Table}: filter not bound, planning without it", _table.Identifier);
            }
        }
        return NewScan().PlanFilesAsync().AsTask().GetAwaiter().GetResult();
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

    public void Dispose()
    {
    }
}
