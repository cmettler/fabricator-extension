using System.Data;
using System.Diagnostics;
using System.Globalization;
using DbspNet.Arrow;
using DbspNet.Core.Collections;
using DbspNet.Persistence;
using DbspNet.Persistence.IO.Local;
using DbspNet.Sql.Compiler;
using Microsoft.Data.SqlClient;

namespace IvmSpike;

/// <summary>One materialized view: the dbsp-net program, its state directory, its target table.</summary>
internal sealed class Mv
{
    // dbsp-net's own SQL dialect, written by hand (the DuckDB → dbsp-net translator is step 4).
    static readonly string[] Program =
    [
        "CREATE TABLE customers (cust INTEGER NOT NULL, segment VARCHAR NOT NULL)",
        "CREATE TABLE orders (id INTEGER NOT NULL, cust INTEGER NOT NULL, region VARCHAR NOT NULL, amount DECIMAL(18,2) NOT NULL)",
        """
        CREATE VIEW sales AS
        SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
        FROM orders o JOIN customers cu ON o.cust = cu.cust
        GROUP BY cu.segment, o.region
        """,
    ];

    readonly ISource _source;
    readonly string _stateDir;
    readonly LocalTableFileSystem _fs;
    CompiledProgram _program = null!;
    string? _cursor;           // the position the circuit state is at
    long _refreshes;

    public Mv(ISource source, string stateRoot)
    {
        _source = source;
        _stateDir = Path.Combine(stateRoot, source.Mode);
        Directory.CreateDirectory(_stateDir);
        _fs = new LocalTableFileSystem(_stateDir);
    }

    public string Mode => _source.Mode;
    public string Target => $"ivm.mv_{_source.Mode}";

    public Dictionary<string, object> Timings { get; } = new();

    void Time(string name, Action a)
    {
        var sw = Stopwatch.StartNew();
        a();
        Timings[name] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
    }

    async Task TimeAsync(string name, Func<Task> a)
    {
        var sw = Stopwatch.StartNew();
        await a();
        Timings[name] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
    }

    public void Compile() => Time("compile_ms", () =>
        _program = SqlProgram.Compile(Program, new HashSet<string> { "sales" }, ArrowSqlSnapshotCodecs.Instance));

    /// <summary>Restores the circuit from the last snapshot, if there is one.</summary>
    public async Task<bool> RestoreAsync()
    {
        var exists = await Snapshot.ExistsAsync(_fs);
        if (!exists) return false;
        await TimeAsync("restore_ms", async () => await Snapshot.ReadAsync(_program.Circuit, _fs));
        var meta = await Snapshot.ReadMetadataAsync(_fs) ?? throw new InvalidOperationException("snapshot without metadata");
        _cursor = meta["cursor"];
        _refreshes = long.Parse(meta["refreshes"], CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>One refresh: read the changes since the state's cursor (or everything, the first
    /// time), step the circuit, MERGE its output into the target with the new cursor in one SQL
    /// transaction, then snapshot the state with that cursor. The target commits first: after a
    /// crash between the two, the next run restores the older state and re-applies, which is
    /// idempotent because every output row states its key's whole row.</summary>
    public async Task<bool> RefreshAsync(bool crashAfterApply = false, bool snapshot = true)
    {
        var initial = _cursor is null;
        var targetCursor = ReadTargetCursor();
        if (!initial && targetCursor is not null && _source.Compare(targetCursor, _cursor!) < 0)
        {
            throw new InvalidOperationException($"target cursor {targetCursor} is behind the state's {_cursor}: the target was reset; rebuild");
        }
        Timings["target_ahead_of_state"] = !initial && targetCursor is not null && _source.Compare(targetCursor, _cursor!) > 0;

        SourceRead read = null!;
        Time("read_ms", () => read = initial ? _source.Initial() : _source.Changes(_cursor!));
        Timings["source_rows"] = read.Rows;
        Timings["cursor"] = read.Cursor;
        if (read.Note.Length > 0) Timings["note"] = read.Note;
        if (!initial && read.Cursor == _cursor)
        {
            Timings["output_rows"] = 0;
            return false;
        }

        Time("push_ms", () =>
        {
            foreach (var d in read.Deltas)
            {
                if (d.Weights.Length > 0) _program.Table(d.Table).PushArrow(d.Batch, d.Weights);
            }
        });
        Time("step_ms", () => _program.Step());

        // Consolidate the output per key: a +row is the key's new row (upsert), a key with only a
        // -row is gone (delete).
        var upserts = new Dictionary<(string, string), (long N, decimal Total)>();
        var deletes = new HashSet<(string, string)>();
        long outRows = 0;
        Time("convert_ms", () =>
        {
            // Through dbsp-net's Arrow helper, not the boxed row values: a DECIMAL in a StructuralRow
            // is a Decimal128 whose ToString() is the UNSCALED integer (the scale is in the schema only).
            var o = _program.Outputs["sales"];
            var changes = ArrowExtensions.ToArrowChanges(o.Schema, o.View.LastDelta);
            var ins = changes.Inserts;
            var seg = (Apache.Arrow.StringArray)ins.Column(0);
            var reg = (Apache.Arrow.StringArray)ins.Column(1);
            var n = (Apache.Arrow.Int64Array)ins.Column(2);
            var total = (Apache.Arrow.Decimal128Array)ins.Column(3);
            for (var i = 0; i < ins.Length; i++)
            {
                var key = (seg.GetString(i), reg.GetString(i));
                if (upserts.ContainsKey(key)) throw new InvalidOperationException($"two rows for key {key}");
                upserts[key] = (n.GetValue(i)!.Value, total.GetValue(i)!.Value);
            }
            foreach (var (k, count) in changes.Deletes)
            {
                var row = (StructuralRow)k;
                deletes.Add((row[0]!.ToString()!, row[1]!.ToString()!));
            }
            outRows = ins.Length + changes.Deletes.Count;
            Timings["output_total_decimal_type"] = ins.Schema.GetFieldByIndex(3).DataType.ToString()!;
            deletes.ExceptWith(upserts.Keys);
        });
        Timings["output_rows"] = outRows;
        Timings["upserts"] = upserts.Count;
        Timings["deletes"] = deletes.Count;

        Time("apply_ms", () => Apply(upserts, deletes, read.Cursor, initial));
        if (crashAfterApply)
        {
            Timings["crashed_after_apply"] = true;
            return true;
        }
        _cursor = read.Cursor;
        _refreshes++;
        if (snapshot)
        {
            await TimeAsync("snapshot_ms", async () =>
                await Snapshot.WriteAsync(_program.Circuit, _fs,
                    new Dictionary<string, string> { ["cursor"] = _cursor, ["refreshes"] = _refreshes.ToString(CultureInfo.InvariantCulture) },
                    retainCount: 2));
            Timings["state_bytes"] = Directory.EnumerateFiles(_stateDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        }
        return true;
    }

    string? ReadTargetCursor()
    {
        using var c = Db.Open();
        return (string?)Db.Scalar(c, $"SELECT cursor_value FROM ivm.mv_state WHERE mv = N'{Mode}'");
    }

    void Apply(Dictionary<(string, string), (long N, decimal Total)> upserts, HashSet<(string, string)> deletes, string cursor, bool initial)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction(IsolationLevel.ReadCommitted);
        Db.Exec(c, "CREATE TABLE #s (op CHAR(1) NOT NULL, segment NVARCHAR(20) NOT NULL, region NVARCHAR(20) NOT NULL, n BIGINT NULL, total DECIMAL(38,2) NULL)", tx);
        var dt = new DataTable();
        dt.Columns.Add("op", typeof(string));
        dt.Columns.Add("segment", typeof(string));
        dt.Columns.Add("region", typeof(string));
        dt.Columns.Add("n", typeof(long));
        dt.Columns.Add("total", typeof(decimal));
        foreach (var ((s, r), (n, t)) in upserts) dt.Rows.Add("U", s, r, n, t);
        foreach (var (s, r) in deletes) dt.Rows.Add("D", s, r, DBNull.Value, DBNull.Value);
        using (var bc = new SqlBulkCopy(c, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#s" })
        {
            foreach (DataColumn col in dt.Columns) bc.ColumnMappings.Add(col.ColumnName, col.ColumnName);
            bc.WriteToServer(dt);
        }
        if (initial) Db.Exec(c, $"DELETE {Target}", tx);
        Db.Exec(c, $"""
            MERGE {Target} WITH (HOLDLOCK) AS t
            USING #s AS s ON t.segment = s.segment AND t.region = s.region
            WHEN MATCHED AND s.op = 'D' THEN DELETE
            WHEN MATCHED AND s.op = 'U' THEN UPDATE SET n = s.n, total = s.total
            WHEN NOT MATCHED BY TARGET AND s.op = 'U' THEN INSERT (segment, region, n, total) VALUES (s.segment, s.region, s.n, s.total);
            """, tx);
        using (var cmd = new SqlCommand("""
            MERGE ivm.mv_state WITH (HOLDLOCK) AS t
            USING (SELECT @mv AS mv, @cursor AS cursor_value) AS s ON t.mv = s.mv
            WHEN MATCHED THEN UPDATE SET cursor_value = s.cursor_value, refreshes = t.refreshes + 1, refreshed_at = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (mv, cursor_value, refreshes, refreshed_at) VALUES (s.mv, s.cursor_value, 1, SYSUTCDATETIME());
            """, c, tx))
        {
            cmd.Parameters.AddWithValue("@mv", Mode);
            cmd.Parameters.AddWithValue("@cursor", cursor);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
