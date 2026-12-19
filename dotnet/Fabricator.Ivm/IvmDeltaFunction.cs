// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Types;
using DbspNet.Arrow;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Persistence;
using DbspNet.Persistence.IO.Local;
using DbspNet.Sql.Compiler;
using Fabricator.Bridge;

namespace Fabricator.Ivm;

/// <summary>
/// <c>ivm_delta(sql, sources := {alias: 'cat.schema.table', ...}, key := 'a,b', state := 'dir' | 'scheme://...'
/// [, state_cache := 'dir'], committed_run := n | target := 'cat.schema.table' [, marker := 'cat.schema.table'])</c>:
/// keeps a dbsp-net
/// materialized view of <c>sql</c> (dbsp-net's SQL dialect) over the given DuckDB tables and returns its change
/// since the committed run, one row per changed key. The committed run is given (<c>committed_run</c>) or read
/// from the target's marker (<c>target</c>, see <see cref="IvmMarker"/>).
/// </summary>
/// <remarks>
/// <para><b>The caller owns the commit.</b> The function cannot see whether the caller's MERGE commits, so it never
/// decides which state is current: the caller passes the run id that is stored together with the target's data
/// (<c>committed_run</c>), and stores the new one (<c>_ivm_run</c> of the result) with the MERGE, in one
/// transaction. Every run writes its own snapshot under its run id; a run that never commits leaves a snapshot
/// that a later run deletes once it is older than the committed one.</para>
/// <para><b>Rows.</b> <c>_ivm_op</c> 'U' = the key's whole new row (insert or update), 'D' = the key is gone (the
/// row carries its last values). One marker row closes the result: 'C' = apply the rows, 'R' = replace the target
/// with the rows (no committed state matched, so the result is the whole view), 'N' = no source moved since the
/// committed run: there are no rows, no new run was made, and the caller writes NOTHING (on a Delta target a marker
/// write would commit an empty version). Its <c>_ivm_run</c> is the run to
/// store (for 'N' the committed run itself), <c>_ivm_base</c> the committed run it was computed from (the
/// compare-and-set's expected value), its
/// <c>_ivm_cursor</c> the source versions the view is at and, with <c>target</c>, how to write the marker. Re-applying a result is harmless: every row
/// states its key's whole row.</para>
/// <para><b>'N' needs every cursor unchanged</b>, which a Delta or Iceberg source without a new commit has, and a
/// CDC source when the capture found nothing in the whole database (its cursor is the database-wide watermark). A
/// temporal source's cursor is a time, so such a view practically always makes a run. Cursors that moved make a run
/// even when the view did not change ('C' with no rows): a cursor kept back to save that commit would fall behind
/// the source's retention (CDC cleanup, Delta log cleanup, temporal history retention) while the source is idle,
/// and the next run would have to reset.</para>
/// </remarks>
internal sealed class IvmDeltaFunction : ITableFunction
{
    internal const string FunctionName = "ivm_delta";
    internal const string ViewName = "ivm_view";

    public string Name => FunctionName;

    public Schema Parameters => new(new[]
    {
        Params.Positional("sql", StringType.Default, nullable: false),
        Params.Named("sources", NullType.Default),
        Params.Named("key", StringType.Default),
        Params.Named("state", StringType.Default),
        Params.Named("committed_run", Int64Type.Default),
        Params.Named("target", StringType.Default),
        Params.Named("marker", StringType.Default),
        Params.Named("state_cache", StringType.Default),
    }, metadata: null);

    public ITableFunctionBinding Bind(RecordBatch args)
    {
        var sql = ReadString(args, 0, "sql") ?? throw new ArgumentException($"{FunctionName}: sql is NULL.");
        sql = sql.Trim().TrimEnd(';').Trim();
        var sourceNames = ReadSources(args.Column(1));
        var keyText = ReadString(args, 2, "key")
                      ?? throw new ArgumentException(
                          $"{FunctionName}: key := 'col1,col2' is required: the view's columns that identify a row.");
        var key = keyText.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var state = ReadString(args, 3, "state")
                    ?? throw new ArgumentException(
                        $"{FunctionName}: state := '<directory or URL>' is required: where the view's state is kept.");
        var stateCache = ReadString(args, 7, "state_cache");
        _ = IvmStateStore.For(state, stateCache); // refuses a state_cache beside a local state, at bind

        var committedArray = (Int64Array)args.Column(4);
        long? committed = committedArray.IsNull(0) ? null : committedArray.GetValue(0);
        var target = ReadString(args, 5, "target");
        var markerTable = ReadString(args, 6, "marker");
        if (target is not null && committed is not null)
        {
            throw new ArgumentException(
                $"{FunctionName}: pass committed_run or target, not both: with target the committed run is read "
                + "from the target's marker.");
        }

        if (markerTable is not null && target is null)
        {
            throw new ArgumentException($"{FunctionName}: marker := needs target :=.");
        }

        var marker = target is null ? null : IvmMarker.Resolve(target, markerTable);

        var sources = sourceNames.Select(p => IvmSource.Resolve(p.Alias, p.Table)).ToList();
        var statements = Statements(sql, sources);
        var program = Compile(statements);
        var view = program.Outputs[ViewName];

        var keyIndexes = key.Select(k =>
        {
            for (var i = 0; i < view.Schema.Count; i++)
            {
                if (string.Equals(view.Schema[i].Name, k, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            throw new ArgumentException(
                $"{FunctionName}: key column '{k}' is not a column of the view "
                + $"({string.Join(", ", view.Schema.Columns.Select(c => c.Name))}).");
        }).ToArray();

        var arrowView = ArrowSchemaBridge.ToArrow(view.Schema).FieldsList;
        var spelled = IvmNames.Spelled(arrowView.Select(f => f.Name), sql, sources);
        var fields = arrowView
            .Select((f, i) => new Field(spelled[i], f.DataType, nullable: true))
            .Append(new Field("_ivm_op", StringType.Default, nullable: false))
            .Append(new Field("_ivm_run", Int64Type.Default, nullable: false))
            .Append(new Field("_ivm_base", Int64Type.Default, nullable: true))
            .Append(new Field("_ivm_cursor", StringType.Default, nullable: true));
        var outputSchema = new Schema(fields, metadata: null);

        var definition = Fingerprint(sql, key, sources, IvmNames.Changes(sql, sources));
        return new IvmDeltaBinding(statements, sources, keyIndexes, state, stateCache, committed, marker, definition,
                                   outputSchema);
    }

    internal static CompiledProgram Compile(IReadOnlyList<string> statements)
    {
        try
        {
            return SqlProgram.Compile(statements, new HashSet<string> { ViewName }, ArrowSqlSnapshotCodecs.Instance);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new ArgumentException(
                $"{FunctionName}: dbsp-net cannot compile the view: {e.Message}\n"
                + string.Join(";\n", statements), e);
        }
    }

    private static List<string> Statements(string sql, IReadOnlyList<IvmSource> sources)
    {
        var statements = sources.Select(s => s.DbspDdl()).ToList();
        statements.Add($"CREATE VIEW {ViewName} AS {IvmNames.FoldQuoted(sql)}");
        return statements;
    }

    private static string Fingerprint(string sql, IReadOnlyList<string> key, IReadOnlyList<IvmSource> sources,
                                      bool foldedNames)
    {
        var text = new StringBuilder()
            .Append("sql=").Append(sql).Append('\n')
            .Append("key=").Append(string.Join(",", key)).Append('\n');
        if (foldedNames)
        {
            // the compiled program of such a view changed when names began to be folded (IvmNames)
            text.Append("names=folded\n");
        }

        foreach (var s in sources.OrderBy(s => s.Alias, StringComparer.Ordinal))
        {
            text.Append(s.Signature()).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    private static string? ReadString(RecordBatch args, int index, string name)
    {
        var column = args.Column(index);
        if (column.IsNull(0))
        {
            return null;
        }

        return column is StringArray s
            ? s.GetString(0)
            : throw new ArgumentException($"{FunctionName}: {name} must be a string.");
    }

    /// <summary>The <c>sources</c> argument: a STRUCT (<c>{'orders': 'lake.main.orders'}</c>) or a MAP of alias
    /// to DuckDB table name.</summary>
    private static List<(string Alias, string Table)> ReadSources(IArrowArray column)
    {
        var result = new List<(string, string)>();
        switch (column)
        {
            case StructArray st when !st.IsNull(0):
            {
                var type = (StructType)st.Data.DataType;
                for (var i = 0; i < type.Fields.Count; i++)
                {
                    if (st.Fields[i] is not StringArray values || values.IsNull(0))
                    {
                        throw new ArgumentException(
                            $"{FunctionName}: sources.{type.Fields[i].Name} must be a table name string.");
                    }

                    result.Add((type.Fields[i].Name, values.GetString(0)));
                }

                break;
            }

            case MapArray map when !map.IsNull(0):
            {
                if (map.Keys is not StringArray keys || map.Values is not StringArray values)
                {
                    throw new ArgumentException($"{FunctionName}: sources must map names to table name strings.");
                }

                for (var i = map.ValueOffsets[0]; i < map.ValueOffsets[1]; i++)
                {
                    result.Add((keys.GetString(i), values.GetString(i)));
                }

                break;
            }

            default:
                throw new ArgumentException(
                    $"{FunctionName}: sources := {{'alias': 'catalog.schema.table', ...}} is required.");
        }

        if (result.Count == 0)
        {
            throw new ArgumentException($"{FunctionName}: sources is empty.");
        }

        var duplicate = result.GroupBy(r => r.Item1, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new ArgumentException($"{FunctionName}: source name '{duplicate.Key}' appears twice.");
        }

        return result;
    }
}

internal sealed class IvmDeltaBinding : ITableFunctionBinding
{
    private readonly IReadOnlyList<string> _statements;
    private readonly IReadOnlyList<IvmSource> _sources;
    private readonly int[] _keyIndexes;
    private readonly string _state;
    private readonly string? _stateCache;
    private readonly long? _committed;
    private readonly IvmMarker? _marker;
    private readonly string _definition;

    internal IvmDeltaBinding(IReadOnlyList<string> statements, IReadOnlyList<IvmSource> sources, int[] keyIndexes,
                             string state, string? stateCache, long? committed, IvmMarker? marker, string definition,
                             Schema outputSchema)
    {
        _statements = statements;
        _sources = sources;
        _keyIndexes = keyIndexes;
        _state = state;
        _stateCache = stateCache;
        _committed = committed;
        _marker = marker;
        _definition = definition;
        OutputSchema = outputSchema;
    }

    public Schema OutputSchema { get; }

    public bool SupportsFilterPushdown => false;

    public bool SupportsProjectionPushdown => false;

    public void Dispose()
    {
    }

    /// <summary>
    /// One run, done EAGERLY: a batch pull carries no ambient client context, so every host query must happen here.
    /// Restore (or reset), pin each source's version, push the changes up to it, step once, write the new run's
    /// snapshot, and only then hand the rows over.
    /// </summary>
    public IAsyncEnumerable<RecordBatch> Execute(TableFunctionScan scan, CancellationToken ct = default)
    {
        // The calling query's client context, taken now: the host queries a run makes (source reads, the marker) run
        // nested queries on this thread, and those leave THEIR context in the ambient.
        var batches = RunAsync(AmbientOpener.Current, ct).AsTask().GetAwaiter().GetResult();
        return Yield(batches);
    }

#pragma warning disable CS1998 // the batches are ready; the iterator only hands them over
    private static async IAsyncEnumerable<RecordBatch> Yield(List<RecordBatch> batches)
#pragma warning restore CS1998
    {
        foreach (var b in batches)
        {
            yield return b;
        }
    }

    private async ValueTask<List<RecordBatch>> RunAsync(nint opener, CancellationToken ct)
    {
        var program = IvmDeltaFunction.Compile(_statements);
        var store = IvmStateStore.For(_state, _stateCache, opener);

        // The committed run: given, or read from the target's marker NOW (committed state), never at bind.
        var committedRun = _marker is null ? _committed : _marker.ReadCommitted();

        // Restore the committed run's state, or start from nothing (reset).
        Dictionary<string, string?>? restored = null;
        string? resetReason = null;
        var identities = _sources.ToDictionary(s => s.Alias, s => s.Identity(), StringComparer.Ordinal);
        if (committedRun is not long committed)
        {
            resetReason = "no committed run";
        }
        else
        {
            var dir = await store.FetchAsync(committed, ct).ConfigureAwait(false);
            if (dir is null)
            {
                resetReason = $"no snapshot for run {committed}";
            }
            else
            {
                var fs = new LocalTableFileSystem(dir);
                var meta = await Snapshot.ReadMetadataAsync(fs, ct).ConfigureAwait(false);
                if (meta is null || !meta.TryGetValue("definition", out var def) || def != _definition)
                {
                    resetReason = $"run {committed} was made by a different definition (sql, key or source columns)";
                }
                else
                {
                    var cursorsOfRun = ReadCursors(meta["cursors"])
                                       ?? throw new InvalidDataException($"run {committed}: no cursors in the snapshot.");
                    // A run made before identities were recorded has none, and is not checked.
                    var identitiesOfRun = meta.TryGetValue("identities", out var ids) ? ReadCursors(ids) : null;
                    var invalidated = _sources
                        .Select(s => identitiesOfRun is not null && identitiesOfRun.TryGetValue(s.Alias, out var was)
                                     && was is not null && s.IdentityChanged(was, identities[s.Alias]) is { } changed
                            ? $"source '{s.Alias}' = '{s.Given}' {changed}"
                            : s.Invalidated(cursorsOfRun.TryGetValue(s.Alias, out var c) ? c : null))
                        .FirstOrDefault(r => r is not null);
                    if (invalidated is not null)
                    {
                        resetReason = $"run {committed}: {invalidated}";
                    }
                    else
                    {
                        await Snapshot.ReadAsync(program.Circuit, fs, ct).ConfigureAwait(false);
                        restored = cursorsOfRun;
                    }
                }
            }
        }

        // Pin every source now (one cut per catalog), then read up to the pins only.
        var pins = new IvmPins();
        var pinned = _sources.ToDictionary(s => s.Alias, s => s.Pin(pins), StringComparer.Ordinal);
        var cursors = new Dictionary<string, string?>(StringComparer.Ordinal);
        var notes = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var source in _sources)
        {
            SourceRead read;
            if (restored is null)
            {
                read = source.ReadAll(pinned[source.Alias]);
            }
            else
            {
                if (!restored.TryGetValue(source.Alias, out var from))
                {
                    throw new InvalidDataException(
                        $"run {committedRun}: no cursor for source '{source.Alias}' in the snapshot.");
                }

                read = source.ReadChanges(from, pinned[source.Alias], committedRun!.Value);
            }

            cursors[source.Alias] = read.Cursor;
            notes[source.Alias] = read.Note ?? pins.NoteFor(source);
            Push(source, read);
        }

        // The CDC sources of one catalog can end a read at different positions: a reset snapshots each table at its
        // own log end, one after the other. The view would then join the tables at different instants (MEASURED under
        // concurrent writers, docs/ivm/09 §11.12). They are brought to the largest of those positions once the capture
        // has passed it (§11.14). In a run that reads by changes they all end at the pinned watermark, and nothing is
        // done.
        foreach (var group in _sources.OfType<CdcSource>().GroupBy(s => s.Catalog, StringComparer.Ordinal))
        {
            foreach (var (source, read) in CdcSource.Align(group.Select(s => (s, cursors[s.Alias])).ToList(), ct))
            {
                cursors[source.Alias] = read.Cursor;
                notes[source.Alias] = read.Note;
                Push(source, read);
            }
        }

        void Push(IvmSource source, SourceRead read)
        {
            var input = program.Table(source.DbspName);
            for (var i = 0; i < read.Chunks.Count; i++)
            {
                var chunk = read.Chunks[i];
                try
                {
                    input.PushArrow(chunk.Data, chunk.Weights);
                }
                catch
                {
                    foreach (var rest in read.Chunks.Skip(i + 1))
                    {
                        rest.Owner.Dispose();
                    }

                    throw;
                }
                finally
                {
                    chunk.Owner.Dispose();
                }
            }
        }

        program.Step();
        var output = Consolidate(program);

        // No source moved and nothing came out: the committed run stands. No snapshot, no new run id; the caller
        // writes nothing ('N'). The step above changed only this process's copy of the restored state, which is
        // dropped with it. Both conditions are checked, not only the cursors: a run that produced rows is never
        // swallowed, whatever its cursors say.
        if (restored is not null && output.Upserts.Length == 0 && output.Deletes.Length == 0
            && _sources.All(s => string.Equals(cursors[s.Alias], restored[s.Alias], StringComparison.Ordinal)))
        {
            store.DeleteOlderThan(committedRun);
            var unchangedJson = JsonSerializer.Serialize(new
            {
                run = committedRun,
                @base = committedRun,
                reset = (string?)null,
                unchanged = true,
                marker = _marker?.Describe(),
                sources = _sources.ToDictionary(s => s.Alias, s => SourceJson(s, cursors[s.Alias], notes[s.Alias])),
                state = store.Traffic,
            });
            return new List<RecordBatch>
            {
                WithRunColumns(output.Marker, "N", committedRun!.Value, committedRun, unchangedJson),
            };
        }

        // The new run's snapshot is written before any row is handed over: by the time a caller can store the new
        // run id with its target, the state it names exists.
        var run = NewRunId(committedRun);
        var runDir = store.LocalRunDirectory(run);
        Directory.CreateDirectory(runDir);
        await Snapshot.WriteAsync(
            program.Circuit, new LocalTableFileSystem(runDir),
            new Dictionary<string, string>
            {
                ["definition"] = _definition,
                ["cursors"] = JsonSerializer.Serialize(cursors),
                ["identities"] = JsonSerializer.Serialize(identities),
                ["base"] = committedRun?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            },
            retainCount: 1, ct).ConfigureAwait(false);
        await store.PublishAsync(run, ct).ConfigureAwait(false);
        store.DeleteOlderThan(committedRun);

        var cursorJson = JsonSerializer.Serialize(new
        {
            run,
            @base = committedRun,
            reset = resetReason,
            marker = _marker?.Describe(),
            sources = _sources.ToDictionary(s => s.Alias, s => SourceJson(s, cursors[s.Alias], notes[s.Alias])),
            state = store.Traffic,
        });
        var marker = restored is null ? "R" : "C";
        var result = new List<RecordBatch>();
        if (output.Upserts.Length > 0)
        {
            result.Add(WithRunColumns(output.Upserts, "U", run, committedRun, null));
        }

        if (output.Deletes.Length > 0)
        {
            result.Add(WithRunColumns(output.Deletes, "D", run, committedRun, null));
        }

        result.Add(WithRunColumns(output.Marker, marker, run, committedRun, cursorJson));
        return result;
    }

    /// <summary>The cursors of a snapshot: strings, or the numbers a run before the other source kinds wrote.</summary>
    private static Dictionary<string, string?>? ReadCursors(string json)
    {
        var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        return raw?.ToDictionary(
            p => p.Key,
            p => p.Value.ValueKind switch
            {
                JsonValueKind.Number => p.Value.GetRawText(),
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.Null => null,
                _ => throw new InvalidDataException($"a cursor of an unexpected kind: {p.Value.GetRawText()}"),
            },
            StringComparer.Ordinal);
    }

    private static Dictionary<string, object?> SourceJson(IvmSource s, string? cursor, string? note)
    {
        var d = new Dictionary<string, object?>
        {
            ["table"] = s.Given,
            ["kind"] = s.Kind,
            [s.CursorName] = s.CursorJson(cursor),
        };
        if (note is not null)
        {
            d["note"] = note;
        }

        return d;
    }

    private (RecordBatch Upserts, RecordBatch Deletes, RecordBatch Marker) Consolidate(CompiledProgram program)
    {
        var view = program.Outputs[IvmDeltaFunction.ViewName];
        var plus = new Dictionary<Key, StructuralRow>();
        var minus = new Dictionary<Key, StructuralRow>();
        foreach (var (row, weight) in view.View.LastDelta)
        {
            var key = new Key(_keyIndexes.Select(i => row[i]).ToArray());
            var w = weight.Value;
            var target = w > 0 ? plus : minus;
            if (w is > 1 or < -1 || !target.TryAdd(key, row))
            {
                throw new InvalidOperationException(
                    $"{IvmDeltaFunction.FunctionName}: the view has more than one row for key {key}; "
                    + "key := must name columns that identify a row of the view.");
            }
        }

        var deletes = minus.Where(m => !plus.ContainsKey(m.Key)).Select(m => m.Value).ToList();
        return (Rows(view.Schema, plus.Values), Rows(view.Schema, deletes),
                Rows(view.Schema, new[] { new StructuralRow(new object?[view.Schema.Count]) }));
    }

    private static RecordBatch Rows(DbspNet.Sql.Plan.Schema schema, IEnumerable<StructuralRow> rows) =>
        ArrowExtensions.ToArrowChanges(schema, rows.Select(r => new KeyValuePair<StructuralRow, Z64>(r, Z64.One)))
            .Inserts;

    private RecordBatch WithRunColumns(RecordBatch rows, string op, long run, long? @base, string? cursor)
    {
        var n = rows.Length;
        var ops = new StringArray.Builder();
        var runs = new Int64Array.Builder();
        var bases = new Int64Array.Builder();
        var cursors = new StringArray.Builder();
        for (var i = 0; i < n; i++)
        {
            ops.Append(op);
            runs.Append(run);
            if (@base is long b)
            {
                bases.Append(b);
            }
            else
            {
                bases.AppendNull();
            }

            if (cursor is null)
            {
                cursors.AppendNull();
            }
            else
            {
                cursors.Append(cursor);
            }
        }

        var columns = Enumerable.Range(0, rows.ColumnCount).Select(rows.Column).ToList();
        for (var i = 0; i < columns.Count; i++)
        {
            var declared = OutputSchema.FieldsList[i].DataType;
            if (!SameType(columns[i].Data.DataType, declared))
            {
                throw new InvalidOperationException(
                    $"{IvmDeltaFunction.FunctionName}: view column {OutputSchema.FieldsList[i].Name} came out as "
                    + $"{columns[i].Data.DataType.Name}, declared {declared.Name}.");
            }
        }

        columns.Add(ops.Build());
        columns.Add(runs.Build());
        columns.Add(bases.Build());
        columns.Add(cursors.Build());
        return new RecordBatch(OutputSchema, columns, n);
    }

    private static bool SameType(IArrowType a, IArrowType b) => (a, b) switch
    {
        (Decimal128Type x, Decimal128Type y) => x.Precision == y.Precision && x.Scale == y.Scale,
        (TimestampType x, TimestampType y) => x.Unit == y.Unit && x.Timezone == y.Timezone,
        _ => a.TypeId == b.TypeId,
    };

    /// <summary>A run id: milliseconds since the epoch above 20 random bits, so ids order by start time and two
    /// concurrent runs do not collide; always above the committed one.</summary>
    private static long NewRunId(long? committed)
    {
        var id = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() << 20) + Random.Shared.Next(1 << 20);
        return committed is long c && id <= c ? c + 1 : id;
    }

    /// <summary>A view key: the key columns' values, compared one by one.</summary>
    private sealed class Key(object?[] values) : IEquatable<Key>
    {
        private readonly object?[] _values = values;

        public bool Equals(Key? other) =>
            other is not null && _values.Length == other._values.Length
                              && _values.Zip(other._values).All(p => Equals(p.First, p.Second));

        public override bool Equals(object? obj) => Equals(obj as Key);

        public override int GetHashCode()
        {
            var h = new HashCode();
            foreach (var v in _values)
            {
                h.Add(v);
            }

            return h.ToHashCode();
        }

        public override string ToString() => "(" + string.Join(", ", _values.Select(v => v?.ToString() ?? "NULL")) + ")";
    }
}
