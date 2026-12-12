using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace IvmSpike;

/// <summary>The test database: two source schemas with identical data, one captured by CDC
/// (<c>c</c>), one system-versioned (<c>t</c>), and the targets in <c>ivm</c>.</summary>
internal static class Db
{
    public const string Database = "IvmSpike";

    public static string Dsn(string? database = Database)
    {
        var dsn = Environment.GetEnvironmentVariable("IVM_SPIKE_DSN")
            ?? throw new InvalidOperationException("set IVM_SPIKE_DSN to a SQL Server connection string (sa on the rig)");
        var b = new SqlConnectionStringBuilder(dsn) { InitialCatalog = database ?? "master", Pooling = false };
        return b.ConnectionString;
    }

    public static SqlConnection Open(string? database = Database)
    {
        var c = new SqlConnection(Dsn(database));
        c.Open();
        return c;
    }

    public static void Exec(SqlConnection c, string sql, SqlTransaction? tx = null, int timeout = 600)
    {
        using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = timeout };
        cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqlConnection c, string sql, SqlTransaction? tx = null)
    {
        using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = 600 };
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static void Setup(int orders, int customers)
    {
        using (var m = Open("master"))
        {
            Exec(m, $"IF DB_ID('{Database}') IS NOT NULL BEGIN ALTER DATABASE {Database} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {Database}; END");
            Exec(m, $"CREATE DATABASE {Database}");
            Exec(m, $"ALTER DATABASE {Database} SET ALLOW_SNAPSHOT_ISOLATION ON");
        }
        using var c = Open();
        Exec(c, "CREATE SCHEMA c");
        Exec(c, "CREATE SCHEMA t");
        Exec(c, "CREATE SCHEMA ivm");

        // c: plain rowstore tables, captured by CDC.
        Exec(c, "CREATE TABLE c.customers (cust INT NOT NULL PRIMARY KEY, segment NVARCHAR(20) NOT NULL)");
        Exec(c, "CREATE TABLE c.orders (id INT NOT NULL PRIMARY KEY, cust INT NOT NULL, region NVARCHAR(20) NOT NULL, amount DECIMAL(18,2) NOT NULL)");

        // t: system-versioned, period columns hidden; the orders table is a clustered columnstore
        // (the case CDC refuses), so the spike covers that shape too.
        Exec(c, """
            CREATE TABLE t.customers (cust INT NOT NULL PRIMARY KEY, segment NVARCHAR(20) NOT NULL,
              vf DATETIME2(7) GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
              vt DATETIME2(7) GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
              PERIOD FOR SYSTEM_TIME (vf, vt))
            WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = t.customers_hist))
            """);
        Exec(c, """
            CREATE TABLE t.orders (id INT NOT NULL CONSTRAINT pk_t_orders PRIMARY KEY NONCLUSTERED, cust INT NOT NULL,
              region NVARCHAR(20) NOT NULL, amount DECIMAL(18,2) NOT NULL,
              vf DATETIME2(7) GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
              vt DATETIME2(7) GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
              PERIOD FOR SYSTEM_TIME (vf, vt), INDEX ix_t_orders_cs CLUSTERED COLUMNSTORE)
            WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = t.orders_hist))
            """);
        Exec(c, "CREATE INDEX ix_t_customers_vf ON t.customers (vf)");
        Exec(c, "CREATE INDEX ix_t_orders_vf ON t.orders (vf)");

        Exec(c, """
            CREATE TABLE ivm.mv_state (mv NVARCHAR(20) NOT NULL PRIMARY KEY, cursor_value NVARCHAR(100) NOT NULL,
              refreshes BIGINT NOT NULL, refreshed_at DATETIME2(7) NOT NULL)
            """);
        foreach (var mode in new[] { "c", "t" })
        {
            Exec(c, $"CREATE TABLE ivm.mv_{mode} (segment NVARCHAR(20) NOT NULL, region NVARCHAR(20) NOT NULL, n BIGINT NOT NULL, total DECIMAL(38,2) NOT NULL, PRIMARY KEY (segment, region))");
        }

        // Seed both schemas with the same rows, one transaction each.
        var rng = new Random(42);
        var segs = new List<string>();
        for (var i = 1; i <= customers; i++) segs.Add(Segment(rng));
        foreach (var s in new[] { "c", "t" })
        {
            using var tx = c.BeginTransaction();
            BulkCustomers(c, tx, s, segs);
            BulkOrders(c, tx, s, orders, customers, new Random(7));
            tx.Commit();
        }

        Exec(c, "EXEC sys.sp_cdc_enable_db");
        Exec(c, "EXEC sys.sp_cdc_enable_table @source_schema='c', @source_name='customers', @role_name=NULL, @capture_instance='c_customers'");
        Exec(c, "EXEC sys.sp_cdc_enable_table @source_schema='c', @source_name='orders', @role_name=NULL, @capture_instance='c_orders'");
        StopCaptureJob(c);
        Console.WriteLine($"setup: {customers} customers, {orders} orders in c and t");
    }

    /// <summary>The spike drives capture itself (sp_cdc_scan), so the capture job must not race it
    /// for the database's one log-scan session (error 22903). A stop is refused while the job has
    /// not started yet, so retry until msdb shows it stopped.</summary>
    public static void StopCaptureJob(SqlConnection c)
    {
        for (var i = 0; i < 40; i++)
        {
            try { Exec(c, "EXEC sys.sp_cdc_stop_job @job_type = 'capture'"); } catch (SqlException) { }
            var running = Convert.ToInt32(Scalar(c, """
                SELECT COUNT(*) FROM msdb.dbo.sysjobactivity a JOIN msdb.dbo.sysjobs j ON j.job_id = a.job_id
                WHERE j.name = N'cdc.IvmSpike_capture' AND a.start_execution_date IS NOT NULL AND a.stop_execution_date IS NULL
                  AND a.session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions)
                """), CultureInfo.InvariantCulture);
            if (running == 0 && i > 0) return;
            Thread.Sleep(500);
        }
        throw new InvalidOperationException("the CDC capture job did not stop");
    }

    static readonly string[] Segments = ["retail", "corporate", "public", "private", "smb"];
    static readonly string[] Regions = ["north", "south", "east", "west", "central", "alps", "coast", "islands"];
    static string Segment(Random r) => Segments[r.Next(Segments.Length)];
    static string Region(Random r) => Regions[r.Next(Regions.Length)];
    static decimal Amount(Random r) => Math.Round((decimal)(r.NextDouble() * 1000), 2);

    static void BulkCustomers(SqlConnection c, SqlTransaction tx, string s, List<string> segs)
    {
        var dt = new System.Data.DataTable();
        dt.Columns.Add("cust", typeof(int));
        dt.Columns.Add("segment", typeof(string));
        for (var i = 0; i < segs.Count; i++) dt.Rows.Add(i + 1, segs[i]);
        using var bc = new SqlBulkCopy(c, SqlBulkCopyOptions.Default, tx) { DestinationTableName = $"{s}.customers" };
        bc.ColumnMappings.Add("cust", "cust");
        bc.ColumnMappings.Add("segment", "segment");
        bc.WriteToServer(dt);
    }

    static void BulkOrders(SqlConnection c, SqlTransaction tx, string s, int orders, int customers, Random r)
    {
        var dt = new System.Data.DataTable();
        dt.Columns.Add("id", typeof(int));
        dt.Columns.Add("cust", typeof(int));
        dt.Columns.Add("region", typeof(string));
        dt.Columns.Add("amount", typeof(decimal));
        for (var i = 1; i <= orders; i++) dt.Rows.Add(i, r.Next(1, customers + 1), Region(r), Amount(r));
        using var bc = new SqlBulkCopy(c, SqlBulkCopyOptions.Default, tx) { DestinationTableName = $"{s}.orders", BatchSize = 50_000 };
        foreach (System.Data.DataColumn col in dt.Columns) bc.ColumnMappings.Add(col.ColumnName, col.ColumnName);
        bc.WriteToServer(dt);
    }

    /// <summary>Random transactions, each applied identically to c and t inside one SQL transaction.
    /// Covers inserts, deletes, updates of the join key and of the group keys, customer deletes
    /// (orders lose their join partner), two updates of one row in a transaction, and an insert
    /// deleted again in the same transaction.</summary>
    public static void Work(int txns, int opsPerTxn, int seed)
    {
        using var c = Open();
        var maxOrder = Convert.ToInt32(Scalar(c, "SELECT MAX(id) FROM c.orders"), CultureInfo.InvariantCulture);
        var maxCust = Convert.ToInt32(Scalar(c, "SELECT MAX(cust) FROM c.customers"), CultureInfo.InvariantCulture);
        var r = new Random(seed);
        var nextOrder = maxOrder + 1;
        var nextCust = maxCust + 1;
        // New ids from a seed-specific range above the current maximum, so two concurrent workers
        // never collide and repeated runs do not run the ids out of int range.
        nextOrder += (seed % 50) * 100_000;
        nextCust += (seed % 50) * 10_000;
        for (var i = 0; i < txns; i++)
        {
            var ops = new StringBuilder();
            for (var k = 0; k < opsPerTxn; k++)
            {
                var anyOrder = r.Next(1, nextOrder);
                var anyCust = r.Next(1, nextCust + 5);
                switch (r.Next(11))
                {
                    case 0 or 1:
                        ops.AppendLine(F("INSERT @S@.orders (id, cust, region, amount) VALUES ({0}, {1}, N'{2}', {3});", nextOrder++, anyCust, Region(r), Amount(r)));
                        break;
                    case 2:
                        ops.AppendLine(F("DELETE @S@.orders WHERE id = {0};", anyOrder));
                        break;
                    case 3:
                        ops.AppendLine(F("UPDATE @S@.orders SET amount = amount + {1} WHERE id = {0};", anyOrder, Amount(r)));
                        break;
                    case 4:
                        ops.AppendLine(F("UPDATE @S@.orders SET cust = {1} WHERE id = {0};", anyOrder, anyCust));
                        break;
                    case 5:
                        ops.AppendLine(F("UPDATE @S@.orders SET region = N'{1}' WHERE id = {0};", anyOrder, Region(r)));
                        break;
                    case 6:
                        ops.AppendLine(F("UPDATE @S@.customers SET segment = N'{1}' WHERE cust = {0};", anyCust, Segment(r)));
                        break;
                    case 7:
                        ops.AppendLine(F("INSERT @S@.customers (cust, segment) VALUES ({0}, N'{1}');", nextCust++, Segment(r)));
                        break;
                    case 8:
                        ops.AppendLine(F("DELETE @S@.customers WHERE cust = {0};", anyCust));
                        break;
                    case 9:
                        ops.AppendLine(F("UPDATE @S@.orders SET amount = amount + 1 WHERE id = {0}; UPDATE @S@.orders SET amount = amount + 2 WHERE id = {0};", anyOrder));
                        break;
                    default:
                        ops.AppendLine(F("INSERT @S@.orders (id, cust, region, amount) VALUES ({0}, {1}, N'{2}', {3}); DELETE @S@.orders WHERE id = {0};", nextOrder++, anyCust, Region(r), Amount(r)));
                        break;
                }
            }
            var body = ops.ToString();
            using var tx = c.BeginTransaction();
            Exec(c, body.Replace("@S@", "c", StringComparison.Ordinal), tx);
            Exec(c, body.Replace("@S@", "t", StringComparison.Ordinal), tx);
            tx.Commit();
        }
    }

    static string F(string fmt, params object[] args) => string.Format(CultureInfo.InvariantCulture, fmt, args);

    /// <summary>A transaction that writes early and commits late: the case a naive temporal bound
    /// misses (docs/ivm/04 §2.4).</summary>
    public static void Hold(int ms, int seed)
    {
        using var c = Open();
        var r = new Random(seed);
        var id = r.Next(1, 1000);
        var amt = Amount(r);
        using var tx = c.BeginTransaction();
        foreach (var s in new[] { "c", "t" })
        {
            Exec(c, F("UPDATE {0}.orders SET amount = {1} WHERE id = {2};", s, amt, id), tx);
        }
        Console.WriteLine(F("hold: order {0} updated at {1:HH:mm:ss.fff}, committing in {2} ms", id, DateTime.UtcNow, ms));
        Thread.Sleep(ms);
        tx.Commit();
        Console.WriteLine(F("hold: committed at {0:HH:mm:ss.fff}", DateTime.UtcNow));
    }

    /// <summary>The view, recomputed in SQL Server, as of now (<paramref name="asOf"/> null) or as of a
    /// temporal instant.</summary>
    static string Recompute(string mode, string? asOf)
    {
        var at = asOf is null ? "" : $" FOR SYSTEM_TIME AS OF '{asOf}'";
        return $"""
            SELECT cu.segment, o.region, COUNT_BIG(*) AS n, CAST(SUM(o.amount) AS DECIMAL(38,2)) AS total
            FROM {mode}.orders{at} o JOIN {mode}.customers{at} cu ON o.cust = cu.cust
            GROUP BY cu.segment, o.region
            """;
    }

    /// <summary>Compares the target with the recomputed view; returns (missing, extra, groups).</summary>
    public static (int Missing, int Extra, int Groups) Verify(string mode, bool asOfCursor)
    {
        using var c = Open();
        string? asOf = null;
        if (asOfCursor)
        {
            if (mode != "t") throw new InvalidOperationException("only the temporal mode can verify as of its cursor");
            asOf = (string?)Scalar(c, "SELECT cursor_value FROM ivm.mv_state WHERE mv = 't'");
        }
        using var tx = c.BeginTransaction(System.Data.IsolationLevel.Snapshot);
        var r = Recompute(mode, asOf);
        var sql = $"""
            WITH r AS ({r})
            SELECT (SELECT COUNT(*) FROM (SELECT * FROM r EXCEPT SELECT segment, region, n, total FROM ivm.mv_{mode}) x),
                   (SELECT COUNT(*) FROM (SELECT segment, region, n, total FROM ivm.mv_{mode} EXCEPT SELECT * FROM r) y),
                   (SELECT COUNT(*) FROM r)
            """;
        using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = 600 };
        using var rd = cmd.ExecuteReader();
        rd.Read();
        return (rd.GetInt32(0), rd.GetInt32(1), rd.GetInt32(2));
    }

    /// <summary>The two targets against each other (equal once both caught up on a quiet database).</summary>
    public static int CompareTargets()
    {
        using var c = Open();
        return Convert.ToInt32(Scalar(c, """
            SELECT COUNT(*) FROM ((SELECT * FROM ivm.mv_c EXCEPT SELECT * FROM ivm.mv_t)
                           UNION ALL (SELECT * FROM ivm.mv_t EXCEPT SELECT * FROM ivm.mv_c)) d
            """), CultureInfo.InvariantCulture);
    }
}
