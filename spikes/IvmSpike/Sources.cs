using System.Diagnostics;
using System.Globalization;
using Apache.Arrow;
using Apache.Arrow.Types;
using Microsoft.Data.SqlClient;

namespace IvmSpike;

/// <summary>One table's rows for the circuit: an Arrow batch in the circuit table's column order,
/// and one weight per row (+1 insert / post-image, -1 delete / pre-image).</summary>
internal sealed record TableDelta(string Table, RecordBatch Batch, long[] Weights);

internal sealed record SourceRead(IReadOnlyList<TableDelta> Deltas, string Cursor, long Rows, TimeSpan Elapsed, string Note);

/// <summary>The circuit's tables and how their columns map to Arrow (same order as the CREATE TABLE).</summary>
internal static class Tables
{
    public sealed record Col(string Name, IArrowType Type);

    public static readonly IReadOnlyDictionary<string, Col[]> Columns = new Dictionary<string, Col[]>
    {
        ["customers"] = [new("cust", Int32Type.Default), new("segment", StringType.Default)],
        ["orders"] = [new("id", Int32Type.Default), new("cust", Int32Type.Default), new("region", StringType.Default),
                      new("amount", new Decimal128Type(18, 2))],
    };

    public static string ColumnList(string table) => string.Join(", ", Columns[table].Select(c => c.Name));

    /// <summary>Reads (columns..., weight) rows into an Arrow batch + weights. The weight column, if
    /// present, is the last one; <paramref name="weightOf"/> maps it.</summary>
    public static TableDelta Read(string table, SqlDataReader rd, Func<SqlDataReader, int, long> weightOf, int firstCol = 0)
    {
        var cols = Columns[table];
        var builders = cols.Select(c => (IArrowArrayBuilder)(c.Type switch
        {
            Int32Type => new Int32Array.Builder(),
            StringType => new StringArray.Builder(),
            Decimal128Type d => new Decimal128Array.Builder(d),
            _ => throw new NotSupportedException(c.Type.Name),
        })).ToArray();
        var weights = new List<long>();
        while (rd.Read())
        {
            for (var i = 0; i < cols.Length; i++)
            {
                var o = firstCol + i;
                switch (builders[i])
                {
                    case Int32Array.Builder b: b.Append(rd.GetInt32(o)); break;
                    case StringArray.Builder b: b.Append(rd.GetString(o)); break;
                    case Decimal128Array.Builder b: b.Append(rd.GetDecimal(o)); break;
                }
            }
            weights.Add(weightOf(rd, firstCol + cols.Length));
        }
        var arrays = builders.Select(b => b switch
        {
            Int32Array.Builder x => (IArrowArray)x.Build(),
            StringArray.Builder x => x.Build(),
            Decimal128Array.Builder x => x.Build(),
            _ => throw new NotSupportedException(),
        }).ToArray();
        var schema = new Schema(cols.Select(c => new Field(c.Name, c.Type, nullable: false)), null);
        return new TableDelta(table, new RecordBatch(schema, arrays, weights.Count), weights.ToArray());
    }
}

internal interface ISource
{
    string Mode { get; }
    /// <summary>The whole tables at one exact position, all +1, and that position.</summary>
    SourceRead Initial();
    /// <summary>The changes after <paramref name="cursor"/> up to a new exact position.</summary>
    SourceRead Changes(string cursor);
    /// <summary>Orders two cursors of this source (negative: a before b).</summary>
    int Compare(string a, string b);
}

/// <summary>CDC (schema c). Position = commit LSN. The capture job is stopped; the spike scans the
/// log itself so a refresh sees every committed change up to the scan.</summary>
internal sealed class CdcSource : ISource
{
    public string Mode => "c";

    static void Scan(SqlConnection c)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                Db.Exec(c, "EXEC sys.sp_cdc_scan @maxtrans = 100000, @maxscans = 100, @continuous = 0");
                return;
            }
            catch (SqlException e) when (e.Number == 22903 && i < 5)
            {
                Db.StopCaptureJob(c); // the job came back (agent restart): take the log-scan session back
            }
        }
    }

    static string Hex(byte[] lsn) => Convert.ToHexString(lsn);
    static byte[] Lsn(string hex) => Convert.FromHexString(hex);
    public int Compare(string a, string b) => string.CompareOrdinal(a, b); // fixed-width upper-case hex

    /// <summary>The snapshot-to-stream handoff of docs/mssql-cdc.md §5: a shared table lock on the
    /// sources stops writers, the log is scanned, P0 is read, a SNAPSHOT transaction pins its view
    /// while the lock is held, then the lock is released and the snapshot is read in full.</summary>
    public SourceRead Initial()
    {
        var sw = Stopwatch.StartNew();
        using var a = Db.Open();
        using var scanConn = Db.Open();
        using var b = Db.Open();
        using var lockTx = a.BeginTransaction(System.Data.IsolationLevel.ReadCommitted);
        Db.Exec(a, "SELECT TOP (0) 1 FROM c.orders WITH (TABLOCK, HOLDLOCK); SELECT TOP (0) 1 FROM c.customers WITH (TABLOCK, HOLDLOCK);", lockTx);
        Scan(scanConn);
        var p0 = (byte[])Db.Scalar(scanConn, "SELECT sys.fn_cdc_get_max_lsn()")!;
        using var snap = b.BeginTransaction(System.Data.IsolationLevel.Snapshot);
        Db.Scalar(b, "SELECT TOP (1) 1 FROM c.orders", snap); // the snapshot starts at the first read
        lockTx.Commit();
        var deltas = new List<TableDelta>();
        long rows = 0;
        foreach (var table in new[] { "customers", "orders" })
        {
            using var cmd = new SqlCommand($"SELECT {Tables.ColumnList(table)} FROM c.{table}", b, snap) { CommandTimeout = 600 };
            using var rd = cmd.ExecuteReader();
            var d = Tables.Read(table, rd, (_, _) => 1);
            deltas.Add(d);
            rows += d.Weights.Length;
        }
        snap.Commit();
        return new SourceRead(deltas, Hex(p0), rows, sw.Elapsed, "handoff P0");
    }

    public SourceRead Changes(string cursor)
    {
        var sw = Stopwatch.StartNew();
        using var c = Db.Open();
        Scan(c);
        var to = (byte[])Db.Scalar(c, "SELECT sys.fn_cdc_get_max_lsn()")!;
        if (Compare(Hex(to), cursor) <= 0)
        {
            return new SourceRead([], cursor, 0, sw.Elapsed, "no new LSN");
        }
        var deltas = new List<TableDelta>();
        long rows = 0;
        foreach (var table in new[] { "customers", "orders" })
        {
            // A purged cursor and a malformed call are the same error 313 (docs/mssql-cdc.md §2.1):
            // check the floor first so a lost window cannot look like a call problem.
            var min = (byte[])Db.Scalar(c, $"SELECT sys.fn_cdc_get_min_lsn('c_{table}')")!;
            if (string.CompareOrdinal(Hex(min), cursor) > 0)
            {
                throw new InvalidOperationException($"CDC cursor {cursor} is below the floor {Hex(min)} of c_{table}: changes were purged, rebuild");
            }
            using var cmd = new SqlCommand(
                $"SELECT {Tables.ColumnList(table)}, __$operation FROM cdc.fn_cdc_get_all_changes_c_{table}(sys.fn_cdc_increment_lsn(@from), @to, N'all update old')",
                c) { CommandTimeout = 600 };
            cmd.Parameters.Add("@from", System.Data.SqlDbType.Binary, 10).Value = Lsn(cursor);
            cmd.Parameters.Add("@to", System.Data.SqlDbType.Binary, 10).Value = to;
            using var rd = cmd.ExecuteReader();
            // 1 delete, 2 insert, 3 update before, 4 update after.
            var d = Tables.Read(table, rd, (r, i) => r.GetInt32(i) is 2 or 4 ? 1 : -1);
            deltas.Add(d);
            rows += d.Weights.Length;
        }
        return new SourceRead(deltas, Hex(to), rows, sw.Elapsed, "");
    }
}

/// <summary>System-versioned temporal tables (schema t). Position = a sealed datetime2(7) bound:
/// min(now, begin time of the oldest open user transaction) - 1 s, read in a SNAPSHOT transaction
/// that starts after the bound (docs/ivm/04 §2.5). Deletes need no comparison with the base table:
/// a version that was alive at t1 and is dead at t2 is a -1, whatever ended it.</summary>
internal sealed class TemporalSource : ISource
{
    public string Mode => "t";
    const string Fmt = "yyyy-MM-dd HH:mm:ss.fffffff";

    public int Compare(string a, string b) => Parse(a).CompareTo(Parse(b));
    static DateTime Parse(string s) => DateTime.ParseExact(s, Fmt, CultureInfo.InvariantCulture);

    static (DateTime Bound, string Note) SealedBound(SqlConnection c)
    {
        // transaction_begin_time is the server's local time; the rig's server runs in UTC.
        using var cmd = new SqlCommand("""
            SELECT SYSUTCDATETIME(),
                   (SELECT CAST(MIN(at.transaction_begin_time) AS DATETIME2(7))
                      FROM sys.dm_tran_active_transactions at
                      JOIN sys.dm_tran_session_transactions st ON st.transaction_id = at.transaction_id
                     WHERE st.is_user_transaction = 1 AND st.session_id <> @@SPID)
            """, c);
        using var rd = cmd.ExecuteReader();
        rd.Read();
        var now = rd.GetDateTime(0);
        var oldest = rd.IsDBNull(1) ? (DateTime?)null : rd.GetDateTime(1);
        var bound = (oldest is { } o && o < now ? o : now).AddSeconds(-1);
        return (bound, oldest is { } x && x < now ? $"held back by a transaction open since {x:HH:mm:ss.fff}" : "");
    }

    public SourceRead Initial()
    {
        var sw = Stopwatch.StartNew();
        using var c = Db.Open();
        var (bound, note) = SealedBound(c);
        var at = bound.ToString(Fmt, CultureInfo.InvariantCulture);
        using var snap = c.BeginTransaction(System.Data.IsolationLevel.Snapshot);
        var deltas = new List<TableDelta>();
        long rows = 0;
        foreach (var table in new[] { "customers", "orders" })
        {
            using var cmd = new SqlCommand($"SELECT {Tables.ColumnList(table)} FROM t.{table} FOR SYSTEM_TIME AS OF @at", c, snap) { CommandTimeout = 600 };
            { var p = cmd.Parameters.Add("@at", System.Data.SqlDbType.DateTime2); p.Scale = 7; p.Value = bound; }
            using var rd = cmd.ExecuteReader();
            var d = Tables.Read(table, rd, (_, _) => 1);
            deltas.Add(d);
            rows += d.Weights.Length;
        }
        snap.Commit();
        return new SourceRead(deltas, at, rows, sw.Elapsed, note);
    }

    public SourceRead Changes(string cursor)
    {
        var sw = Stopwatch.StartNew();
        using var c = Db.Open();
        var (bound, note) = SealedBound(c);
        var t1 = Parse(cursor);
        if (bound <= t1)
        {
            return new SourceRead([], cursor, 0, sw.Elapsed, "bound not past the cursor " + note);
        }
        using var snap = c.BeginTransaction(System.Data.IsolationLevel.Snapshot);
        var deltas = new List<TableDelta>();
        long rows = 0;
        foreach (var table in new[] { "customers", "orders" })
        {
            var cols = Tables.ColumnList(table);
            // docs/ivm/04 §2.2: +1 for versions alive at t2 and not at t1, -1 for versions alive at
            // t1 and not at t2. The current table always has vt = max, so it never gives a -1.
            var sql = $"""
                SELECT {cols}, CAST(1 AS BIGINT) FROM t.{table} WHERE vf > @t1 AND vf <= @t2
                UNION ALL SELECT {cols}, 1 FROM t.{table}_hist WHERE vt > @t2 AND vf > @t1 AND vf <= @t2
                UNION ALL SELECT {cols}, -1 FROM t.{table}_hist WHERE vt > @t1 AND vt <= @t2 AND vf <= @t1
                OPTION (RECOMPILE)
                """;
            using var cmd = new SqlCommand(sql, c, snap) { CommandTimeout = 600 };
            { var p = cmd.Parameters.Add("@t1", System.Data.SqlDbType.DateTime2); p.Scale = 7; p.Value = t1; }
            { var p = cmd.Parameters.Add("@t2", System.Data.SqlDbType.DateTime2); p.Scale = 7; p.Value = bound; }
            using var rd = cmd.ExecuteReader();
            var d = Tables.Read(table, rd, (r, i) => r.GetInt64(i));
            deltas.Add(d);
            rows += d.Weights.Length;
        }
        snap.Commit();
        return new SourceRead(deltas, bound.ToString(Fmt, CultureInfo.InvariantCulture), rows, sw.Elapsed, note);
    }
}
