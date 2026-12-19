// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Globalization;
using Apache.Arrow;
using Fabricator.Bridge;

namespace Fabricator.Ivm;

/// <summary>
/// A SQL Server table as a source: system-versioned (temporal) or captured by CDC. Temporal wins when a table is
/// both, because its initial load is exact without stopping anything (see <see cref="CdcSource"/>).
/// </summary>
internal static class SqlServerSource
{
    /// <summary><c>object_id@create_date</c> of the table (with <paramref name="temporal"/> also of its history table,
    /// after a slash, and the history table's <c>modify_date</c> after a <c>#</c>), or null when there is no such
    /// table.</summary>
    internal static string? ObjectIdentity(string catalog, string schemaName, string table, bool temporal)
    {
        var objectName = Tsql.NString(Tsql.Ident(schemaName) + "." + Tsql.Ident(table));
        var sql = temporal
            ? "SELECT CONCAT(t.object_id, '@', CONVERT(varchar(27), t.create_date, 121), '/', h.object_id, '@', "
              + "CONVERT(varchar(27), h.create_date, 121), '#', CONVERT(varchar(27), h.modify_date, 121)) "
              + "FROM sys.tables t JOIN sys.tables h ON h.object_id = t.history_table_id "
              + $"WHERE t.object_id = OBJECT_ID({objectName})"
            : "SELECT CONCAT(o.object_id, '@', CONVERT(varchar(27), o.create_date, 121)) FROM sys.objects o "
              + $"WHERE o.object_id = OBJECT_ID({objectName})";
        return HostSql.FirstRowStrings(Tsql.QueryText(catalog, sql))?[0];
    }

    internal static IvmSource Resolve(string alias, string given, string catalog, string schemaName, string table)
    {
        var columns = IvmSource.CatalogColumns(catalog, schemaName, table);
        if (columns.Count == 0)
        {
            throw new ArgumentException($"ivm_delta: source '{alias}' = '{given}': no such table.");
        }

        var objectName = Tsql.NString(Tsql.Ident(schemaName) + "." + Tsql.Ident(table));
        var temporal = HostSql.FirstRowStrings(Tsql.QueryText(catalog,
            "SELECT SCHEMA_NAME(h.schema_id) AS hist_schema, h.name AS hist, cs.name AS start_col, ce.name AS end_col, "
            + "CAST((SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()) AS int) AS snap "
            + "FROM sys.tables t JOIN sys.periods p ON p.object_id = t.object_id AND p.period_type = 1 "
            + "JOIN sys.columns cs ON cs.object_id = t.object_id AND cs.column_id = p.start_column_id "
            + "JOIN sys.columns ce ON ce.object_id = t.object_id AND ce.column_id = p.end_column_id "
            + "JOIN sys.tables h ON h.object_id = t.history_table_id "
            + $"WHERE t.object_id = OBJECT_ID({objectName}) AND t.temporal_type = 2"));
        if (temporal is not null)
        {
            if (temporal[4] != "1")
            {
                throw new NotSupportedException(
                    $"ivm_delta: source '{alias}' = '{given}' is a temporal table, and reading it consistently needs "
                    + "snapshot isolation (a concurrent UPDATE moves a row version from the table to its history "
                    + "while a read passes): ALTER DATABASE <db> SET ALLOW_SNAPSHOT_ISOLATION ON.");
            }

            return TemporalSource.Create(alias, given, catalog, schemaName, table, columns,
                                         temporal[0]!, temporal[1]!, temporal[2]!, temporal[3]!);
        }

        var captured = HostSql.ScalarLong(
            $"SELECT count(*) FROM {DuckSql.QuoteIdent(catalog)}.cdc.tables() "
            + $"WHERE lower(source_schema) = lower({DuckSql.QuoteString(schemaName)}) "
            + $"AND lower(source_table) = lower({DuckSql.QuoteString(table)})");
        if (captured > 0)
        {
            return CdcSource.Create(alias, given, catalog, schemaName, table, columns, objectName);
        }

        throw new NotSupportedException(
            $"ivm_delta: source '{alias}' = '{given}' delivers no changes: it is neither system-versioned nor "
            + "captured by CDC. Make it a temporal table (ALTER TABLE ... ADD PERIOD FOR SYSTEM_TIME ..., "
            + "SET (SYSTEM_VERSIONING = ON)), or capture it: "
            + $"SELECT * FROM {DuckSql.QuoteIdent(catalog)}.cdc.enable({DuckSql.QuoteString(schemaName + "." + table)}).");
    }
}

/// <summary>
/// A system-versioned temporal table. Its cursor is a SEALED UTC instant (<c>datetime2(7)</c>, style 121):
/// <c>min(now, begin of the oldest open user transaction) - 1 s</c>, see <see cref="IvmPins.TemporalBound"/>.
/// </summary>
/// <remarks>
/// <para><b>The change of a window (t1, t2]</b> needs no comparison with the base table (docs/ivm/08 §2.2): a version
/// alive at t2 and not at t1 is +1, one alive at t1 and not at t2 is -1, whatever ended it. Three branches over the
/// table and its history, one statement.</para>
/// <para><b>⚠ Read in SNAPSHOT isolation, inside <c>sp_executesql</c>.</b> Under locking READ COMMITTED a concurrent
/// UPDATE can move a version from the table to its history while the statement passes, so it is read twice or not at
/// all. And the isolation level must not outlive the read: MEASURED, a plain <c>SET TRANSACTION ISOLATION LEVEL</c>
/// in front of the SELECT stayed on the pooled connection for later, unrelated statements; inside
/// <c>sp_executesql</c> it ends with the call.</para>
/// <para>The period columns are not view columns: the end column of a version reads differently before and after
/// the version ends, so a row pushed +1 and later -1 would not cancel.</para>
/// </remarks>
internal sealed class TemporalSource : IvmSource
{
    private readonly IReadOnlyList<(string Name, string Type)> _columns;
    private readonly string _history;
    private readonly string _start;
    private readonly string _end;

    private TemporalSource(string alias, string given, string catalog, string schemaName, string table, Schema columns,
                           IReadOnlyList<(string Name, string Type)> typed, string history, string start, string end)
        : base(alias, given, catalog, schemaName, table, columns)
    {
        _columns = typed;
        _history = history;
        _start = start;
        _end = end;
    }

    public override string Kind => "temporal";

    /// <summary>The table's and its history table's <c>object_id@create_date</c>, and the history table's
    /// <c>modify_date</c>: dropped and created again, or given a new history table, the run starts from the table (the
    /// old history, and with it the old rows' retractions, is gone); see <see cref="IdentityChanged"/> for the
    /// <c>modify_date</c>.</summary>
    public override string? Identity() => SqlServerSource.ObjectIdentity(Catalog, SchemaName, Table, temporal: true);

    /// <summary>The objects first (created again); then the history table's <c>modify_date</c>. MEASURED (SQL Server
    /// 2025): SYSTEM_VERSIONING switched off and on again over the SAME history table sets it on both tables, and what
    /// changed in between is not in the history at all (an UPDATE leaves no old version, a DELETE no trace), so a run
    /// reading on would keep the old rows' contributions. A column change and an index REBUILD or CREATE of the
    /// history table set it too and reset as well (nothing was lost there); REORGANIZE, statistics and a new retention
    /// period do not. A run recorded before the <c>modify_date</c> was part of the identity has none and is compared by
    /// its objects only.</summary>
    public override string? IdentityChanged(string was, string? now)
    {
        var (wasObjects, wasModified) = SplitModified(was);
        var (nowObjects, nowModified) = SplitModified(now);
        if (wasObjects != nowObjects)
        {
            return base.IdentityChanged(wasObjects!, nowObjects);
        }

        return wasModified is null || wasModified == nowModified
            ? null
            : $"had its history table {_history} altered (at {nowModified}, server time; the run recorded "
              + $"{wasModified}): SYSTEM_VERSIONING switched off and on again leaves what changed in between out of "
              + "the history (a column change or an index rebuild of the history table alters it too)";
    }

    private static (string? Objects, string? Modified) SplitModified(string? identity)
    {
        var hash = identity?.IndexOf('#', StringComparison.Ordinal) ?? -1;
        return hash < 0 ? (identity, null) : (identity![..hash], identity[(hash + 1)..]);
    }

    public override string CursorName => "time";

    internal static TemporalSource Create(string alias, string given, string catalog, string schemaName, string table,
                                          List<(string Name, string Type)> catalogColumns, string historySchema,
                                          string history, string start, string end)
    {
        var typed = catalogColumns
            .Where(c => !string.Equals(c.Name, start, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(c.Name, end, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var list = string.Join(", ", typed.Select(c => DuckSql.QuoteIdent(c.Name)));
        var columns = HostSql.SchemaOf($"SELECT {list} FROM {DuckSql.QuoteName(catalog, schemaName, table)} LIMIT 0");
        return new TemporalSource(alias, given, catalog, schemaName, table, columns, typed,
                                  Tsql.Ident(historySchema) + "." + Tsql.Ident(history), Tsql.Ident(start), Tsql.Ident(end));
    }

    private string TsqlColumns => string.Join(", ", _columns.Select(c => Tsql.Ident(c.Name)));

    private string TsqlTable => Tsql.Ident(SchemaName) + "." + Tsql.Ident(Table);

    public override string? Pin(IvmPins pins) => pins.TemporalBound(Catalog).Bound;

    public override SourceRead ReadAll(string? pinned)
    {
        var select = $"SELECT {TsqlColumns} FROM {TsqlTable} FOR SYSTEM_TIME AS OF {Tsql.Lit(pinned!)}";
        var chunks = new List<SourceChunk>();
        foreach (var batch in HostSql.ReadAll(Typed(select, weight: false)))
        {
            var weights = new long[batch.Length];
            System.Array.Fill(weights, 1L);
            chunks.Add(new SourceChunk(batch, weights, batch));
        }

        return new SourceRead(chunks, pinned);
    }

    public override SourceRead ReadChanges(string? from, string? pinned, long committedRun)
    {
        // A fixed-width style-121 instant: the strings order as the instants do.
        if (string.CompareOrdinal(pinned, from) <= 0)
        {
            return new SourceRead(new List<SourceChunk>(), from);
        }

        var t1 = $"CAST({Tsql.Lit(from!)} AS datetime2(7))";
        var t2 = $"CAST({Tsql.Lit(pinned!)} AS datetime2(7))";
        var select =
            $"SELECT {TsqlColumns}, CAST(1 AS bigint) AS _ivm_w FROM {TsqlTable} WHERE {_start} > {t1} AND {_start} <= {t2} "
            + $"UNION ALL SELECT {TsqlColumns}, CAST(1 AS bigint) FROM {_history} "
            + $"WHERE {_end} > {t2} AND {_start} > {t1} AND {_start} <= {t2} "
            + $"UNION ALL SELECT {TsqlColumns}, CAST(-1 AS bigint) FROM {_history} "
            + $"WHERE {_end} > {t1} AND {_end} <= {t2} AND {_start} <= {t1}";
        var n = Columns.FieldsList.Count;
        var chunks = new List<SourceChunk>();
        foreach (var batch in HostSql.ReadAll(Typed(select, weight: true)))
        {
            var w = (Int64Array)batch.Column(n);
            var weights = new long[batch.Length];
            for (var i = 0; i < weights.Length; i++)
            {
                weights[i] = w.GetValue(i)!.Value;
            }

            chunks.Add(new SourceChunk(DataColumns(batch, n), weights, batch));
        }

        return new SourceRead(chunks, pinned);
    }

    /// <summary>The DuckDB query that runs <paramref name="select"/> on the server in a snapshot and casts every
    /// column to the type the catalog reports, which is what the circuit's table was declared with.</summary>
    private string Typed(string select, bool weight)
    {
        var casts = string.Join(", ", _columns.Select(c =>
            $"CAST({DuckSql.QuoteIdent(c.Name)} AS {c.Type}) AS {DuckSql.QuoteIdent(c.Name)}"));
        return $"SELECT {casts}{(weight ? ", _ivm_w" : "")} FROM {Tsql.Query(Catalog, Tsql.InSnapshot(select))}";
    }
}

/// <summary>
/// A table captured by SQL Server CDC, read through <c>&lt;catalog&gt;.cdc.changes</c>. Its cursor is a CDC
/// position (hex): a 10-byte LSN or a 21-byte <c>_position</c>; NULL while the table has contributed nothing.
/// </summary>
/// <remarks>
/// <para><b>Initial load:</b> <c>include := 'snapshot+changes'</c> with <c>exactly_once := true</c>. A row delivered
/// twice counts twice in a Z-set, so an at-least-once handoff is refused rather than taken. Since the handoff moved to
/// the log end (docs/mssql-cdc.md §30) it is exact while the capture job runs; it is refused only where the log end
/// cannot be read (no VIEW DATABASE STATE). Until the capture job passes the handoff, a run reads nothing and keeps the
/// cursor (<see cref="ReadChanges"/>). The cursor is the largest position read: the handoff, or the last change after it.
/// A read with no row at all takes the LOG END read before the snapshot (<see cref="LogEnd"/>) as its cursor, and the
/// table is then read like any other captured table, by its changes up to the catalog's pinned watermark. Exact: a
/// transaction that committed at or below that point committed before the snapshot, so the empty snapshot shows that
/// it left the table empty. Before 2026-12-17 such a read left the cursor NULL and every later run took the whole table
/// again; MEASURED, the run in which rows first appeared then joined this table as it was NOW with the other tables at
/// their watermark (a view one row off for that run, docs/ivm/09 §11.7). Where the log end cannot be read the cursor
/// stays NULL as before (the snapshot itself is refused there).</para>
/// <para><b>Changes:</b> <c>images := 'both'</c>, so an UPDATE retracts its old row; from the cursor (exclusive) to
/// the catalog's pinned <c>max_position()</c> (inclusive). A <c>varchar(max)</c> / <c>nvarchar(max)</c> /
/// <c>varbinary(max)</c> column is not recorded in a before image when the update did not touch it, so its -1 would
/// not cancel the +1: such tables are refused (use a temporal table, or leave the column out of the capture).</para>
/// </remarks>
internal sealed class CdcSource : IvmSource
{
    private readonly IReadOnlyList<(string Name, string Type)> _columns;

    private CdcSource(string alias, string given, string catalog, string schemaName, string table, Schema columns,
                      IReadOnlyList<(string Name, string Type)> typed)
        : base(alias, given, catalog, schemaName, table, columns)
    {
        _columns = typed;
    }

    public override string Kind => "cdc";

    /// <summary>The table's <c>object_id@create_date</c>: a table dropped and created again (and captured again) starts
    /// the view from the table instead of failing at the new capture instance's retention floor.</summary>
    public override string? Identity() => SqlServerSource.ObjectIdentity(Catalog, SchemaName, Table, temporal: false);

    public override string CursorName => "position";

    internal static CdcSource Create(string alias, string given, string catalog, string schemaName, string table,
                                     List<(string Name, string Type)> catalogColumns, string objectName)
    {
        var lob = HostSql.FirstRowStrings(Tsql.QueryText(catalog,
            "SELECT STRING_AGG(c.name, ', ') FROM sys.columns c "
            + $"WHERE c.object_id = OBJECT_ID({objectName}) AND (c.max_length = -1 "
            + "OR TYPE_NAME(c.system_type_id) IN ('text', 'ntext', 'image', 'xml'))"));
        if (lob is { } l && l[0] is { Length: > 0 } names)
        {
            throw new NotSupportedException(
                $"ivm_delta: source '{alias}' = '{given}' is read through CDC and has large-value columns ({names}). "
                + "CDC does not record such a column in an update's before image unless the update changed it, so the "
                + "old row could not be retracted. Use a temporal table for this source, or capture the table "
                + "without those columns (cdc.enable(..., columns := ...)) and leave them out of the view.");
        }

        var source = new CdcSource(alias, given, catalog, schemaName, table,
                                   new Schema(new List<Field>(), metadata: null), catalogColumns);
        Schema columns;
        try
        {
            columns = HostSql.SchemaOf($"SELECT {source.Casts} FROM {source.Changes("images := 'both'")} LIMIT 0");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new NotSupportedException(
                $"ivm_delta: source '{alias}' = '{given}': its CDC change stream cannot deliver the table's columns "
                + $"({e.Message.Split('\n')[0]}). Every column of the table must be captured.", e);
        }

        return new CdcSource(alias, given, catalog, schemaName, table, columns, catalogColumns);
    }

    private string Casts => string.Join(", ", _columns.Select(c =>
        $"CAST({DuckSql.QuoteIdent(c.Name)} AS {c.Type}) AS {DuckSql.QuoteIdent(c.Name)}"));

    private string Changes(string options) =>
        $"{DuckSql.QuoteIdent(Catalog)}.cdc.changes({DuckSql.QuoteString(SchemaName + "." + Table)}, {options})";

    private const string ChangeTypes = "_change_type IN ('insert', 'delete', 'update_preimage', 'update_postimage')";

    public override string? Pin(IvmPins pins) => pins.CdcMax(Catalog);

    public override SourceRead ReadAll(string? pinned)
    {
        var sql = $"SELECT {Casts}, _change_type, hex(_position) FROM "
                  + Changes("include := 'snapshot+changes', images := 'both', exactly_once := true")
                  + $" WHERE {ChangeTypes}";
        var n = Columns.FieldsList.Count;
        var chunks = new List<SourceChunk>();
        var logEnd = LogEnd(Catalog);
        string? cursor = null;
        foreach (var batch in HostSql.ReadAll(sql))
        {
            var positions = (StringArray)batch.Column(n + 1);
            for (var i = 0; i < batch.Length; i++)
            {
                var p = positions.GetString(i);
                if (cursor is null || ComparePositions(p, cursor) > 0)
                {
                    cursor = p;
                }
            }

            chunks.Add(new SourceChunk(DataColumns(batch, n), WeightsByChangeType((StringArray)batch.Column(n)), batch));
        }

        if (cursor is not null)
        {
            return new SourceRead(chunks, cursor);
        }

        return logEnd is null
            ? new SourceRead(chunks, null, "empty: snapshot again next run")
            : new SourceRead(chunks, logEnd, "empty at its snapshot: read on from the log end before it");
    }

    /// <summary>The log end of the catalog's database as a 10-byte LSN (hex), read BEFORE a snapshot; null where it
    /// cannot be read (VIEW DATABASE STATE, SQL Server before 2016 SP2), which also makes the snapshot's
    /// <c>exactly_once</c> refuse.</summary>
    private static string? LogEnd(string catalog)
    {
        try
        {
            return HostSql.FirstRowStrings(Tsql.QueryText(catalog,
                "SELECT CONVERT(varchar(20), CONVERT(binary(10), '0x' + REPLACE(log_end_lsn, ':', ''), 1), 2) "
                + "FROM sys.dm_db_log_stats(DB_ID())"))?[0];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    public override SourceRead ReadChanges(string? from, string? pinned, long committedRun)
    {
        if (from is null)
        {
            // It contributed nothing so far: taking its whole table now is exact.
            return ReadAll(pinned);
        }

        // The pin is a 10-byte LSN; a cursor from a snapshot read may be a 21-byte position. Nothing at or below the
        // cursor's LSN is left to read: the read that produced it took every row up to its own watermark.
        if (pinned is null || ComparePositions(pinned, from[..Math.Min(from.Length, 20)]) <= 0)
        {
            return new SourceRead(new List<SourceChunk>(), from);
        }

        var sql = $"SELECT {Casts}, _change_type FROM "
                  + Changes($"starting_position := unhex({DuckSql.QuoteString(from)}), "
                            + $"ending_position := unhex({DuckSql.QuoteString(pinned)}), images := 'both'")
                  + $" WHERE {ChangeTypes}";
        var n = Columns.FieldsList.Count;
        var chunks = new List<SourceChunk>();
        foreach (var batch in HostSql.ReadAll(sql))
        {
            chunks.Add(new SourceChunk(DataColumns(batch, n), WeightsByChangeType((StringArray)batch.Column(n)), batch));
        }

        return new SourceRead(chunks, pinned);
    }

    /// <summary>Compares two positions given in hex as unsigned bytes (their byte order is the change order); a
    /// prefix orders before a longer value.</summary>
    internal static int ComparePositions(string a, string b)
    {
        var x = Convert.FromHexString(a);
        var y = Convert.FromHexString(b);
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            if (x[i] != y[i])
            {
                return x[i].CompareTo(y[i]);
            }
        }

        return x.Length.CompareTo(y.Length);
    }

    /// <summary>The longest a run waits for the capture to pass the position it aligns the CDC sources of a catalog
    /// to (<see cref="Align"/>).</summary>
    internal static readonly TimeSpan AlignWait = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Brings the CDC sources of one catalog to one position when a read left them at different ones, and returns for
    /// each source that is behind its changes up to that position (docs/ivm/09 §11.14).
    /// </summary>
    /// <remarks>
    /// <para>A reset snapshots each table at its own log end, one table after the other (<see cref="ReadAll"/>), so a
    /// transaction that commits between two snapshots is in the later table and not in the earlier one. MEASURED
    /// under concurrent writers (§11.12): the reset run of a view over two CDC tables was off in 3 of 4 executions,
    /// the next run exact again. The position P every source is brought to is the largest one read (its 10-byte LSN);
    /// each source behind is read by changes from its cursor up to P.</para>
    /// <para>That read is exact only once the capture has processed every transaction committed at or below P, and
    /// the watermark alone cannot show it: it is the last CAPTURED commit, so on an idle database it stays below a log
    /// end for good. MEASURED 2026-12-19 on the rig (§11.14): while idle the capture runs an empty scan about every
    /// 5 s, counted in <c>sys.dm_cdc_log_scan_sessions.empty_scan_count</c> of one row, with no position; after a
    /// transaction it records a session of its own and the watermark moves to that commit. So the capture has passed P
    /// when the watermark reached P, or when an empty scan BEGAN after P was read: two more empty scans than the
    /// newest session had when P was read (the first may have been under way already), or a newer session with two.
    /// While the capture works through older transactions neither holds, and the run waits.</para>
    /// <para>If neither holds within <see cref="AlignWait"/> (the capture job stopped, or far behind) the sources stay
    /// at their own positions for this run, as before, and their notes say so; the next run that reads by changes
    /// brings them together. Reading the scan sessions needs VIEW DATABASE STATE, which the reset needs anyway (the
    /// log end); without it only the watermark is used.</para>
    /// </remarks>
    internal static List<(CdcSource Source, SourceRead Read)> Align(
        IReadOnlyList<(CdcSource Source, string? Cursor)> members, CancellationToken ct)
    {
        var result = new List<(CdcSource Source, SourceRead Read)>();
        if (members.Count < 2 || members.Any(m => m.Cursor is null))
        {
            return result;
        }

        var target = members.Select(m => Lsn(m.Cursor!)).Aggregate((a, b) => ComparePositions(a, b) >= 0 ? a : b);
        var behind = members.Where(m => ComparePositions(Lsn(m.Cursor!), target) < 0).ToList();
        if (behind.Count == 0)
        {
            return result;
        }

        var catalog = members[0].Source.Catalog;
        var started = DateTime.UtcNow;
        var passed = CapturePassed(catalog, target, ct);
        var waited = (long)(DateTime.UtcNow - started).TotalMilliseconds;
        if (passed is null)
        {
            foreach (var (source, cursor) in behind)
            {
                result.Add((source, new SourceRead(new List<SourceChunk>(), cursor,
                    $"not aligned: the capture did not pass {target} within {AlignWait.TotalSeconds:0} s, so this "
                    + "source stays at its own position for this run (docs/ivm/09 §11.14)")));
            }

            return result;
        }

        // Every commit at or below the target is captured now, so the watermark is at or above the last of them; a
        // bound above the watermark is refused by cdc.changes.
        var max = Watermark(catalog);
        var end = max is not null && ComparePositions(max, target) < 0 ? max : target;
        try
        {
            foreach (var (source, cursor) in behind)
            {
                var read = source.ReadChanges(cursor, end, 0);
                result.Add((source, new SourceRead(read.Chunks, target,
                    $"aligned to {target}, the position of the other CDC sources of '{catalog}' (the capture passed "
                    + $"it after {waited} ms: {passed})")));
            }
        }
        catch
        {
            foreach (var chunk in result.SelectMany(r => r.Read.Chunks))
            {
                chunk.Owner.Dispose();
            }

            throw;
        }

        return result;
    }

    /// <summary>How the capture of the catalog's database showed that it passed <paramref name="target"/>; null when
    /// it did not within <see cref="AlignWait"/>. See <see cref="Align"/>.</summary>
    private static string? CapturePassed(string catalog, string target, CancellationToken ct)
    {
        var baseline = LastScan(catalog);
        var deadline = DateTime.UtcNow + AlignWait;
        // A scan on request, as the snapshot of cdc.changes makes one: where the capture job does not run continuously
        // (stopped, or a server without SQL Server Agent) it scans the log now and returns when it is done; where the
        // job runs it fails at once (22903, the job holds the log scan), and the run waits for the job.
        var onRequest = true;
        while (true)
        {
            var before = onRequest ? LastScan(catalog) : null;
            onRequest = onRequest && CaptureNow(catalog);
            if (Watermark(catalog) is { } max && ComparePositions(max, target) >= 0)
            {
                return "the watermark reached it";
            }

            var now = LastScan(catalog);
            if (now is { } n && n.End is { } end && ComparePositions(end, target) >= 0)
            {
                return "a scan read the log up to it";
            }

            // An empty scan that began after the target was read. A scan on request began after it; one of the job's
            // may have been under way already, so two more of those.
            if (now is { } m && ((onRequest && before is { } p && (m.Session > p.Session || m.Empty > p.Empty) && m.Empty > 0)
                                 || (baseline is { } b && ((m.Session > b.Session && m.Empty >= 2)
                                                           || (m.Session == b.Session && m.Empty >= b.Empty + 2)))))
            {
                return onRequest ? "a scan on request found nothing left" : "an empty scan began after it";
            }

            if (DateTime.UtcNow >= deadline)
            {
                return null;
            }

            if (!onRequest)
            {
                ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(500));
            }

            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Runs one capture scan on request (<c>cdc.capture_now()</c>); false when it cannot run, which is what
    /// it answers while the capture job runs.</summary>
    private static bool CaptureNow(string catalog)
    {
        try
        {
            foreach (var batch in HostSql.ReadAll($"SELECT * FROM {DuckSql.QuoteIdent(catalog)}.cdc.capture_now()"))
            {
                batch.Dispose();
            }

            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>The newest capture scan session of the catalog's database, its count of empty scans, and the furthest
    /// position a finished session read the log to (MEASURED: a session that captured transactions records where it
    /// stopped, at or past the log end when it began; an empty one records none). (0, 0, null) when there is no session yet,
    /// null when the view cannot be read.</summary>
    private static (long Session, long Empty, string? End)? LastScan(string catalog)
    {
        try
        {
            // Session 0 is the aggregate of all of them; end_lsn is 'VLF:block:slot' in fixed-width hex.
            var row = HostSql.FirstRowStrings(Tsql.QueryText(catalog,
                "SELECT TOP (1) session_id AS s, empty_scan_count AS e, (SELECT MAX(REPLACE(end_lsn, ':', '')) "
                + "FROM sys.dm_cdc_log_scan_sessions WHERE session_id > 0 AND scan_phase = 'Done') AS f "
                + "FROM sys.dm_cdc_log_scan_sessions "
                + "WHERE session_id > 0 ORDER BY session_id DESC"));
            if (row is not { } r || r[0] is not { } s || r[1] is not { } e)
            {
                return (0, 0, null);
            }

            var end = r[2] is { Length: 20 } f && f.Any(c => c != '0') ? f : null;
            return (long.Parse(s, CultureInfo.InvariantCulture), long.Parse(e, CultureInfo.InvariantCulture), end);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The catalog's CDC watermark now (hex, 10 bytes), not the run's pin.</summary>
    private static string? Watermark(string catalog) =>
        HostSql.Scalar($"SELECT hex({DuckSql.QuoteIdent(catalog)}.cdc.max_position())") as string;

    /// <summary>The 10-byte LSN of a position (a 21-byte position starts with its LSN).</summary>
    private static string Lsn(string position) => position.Length > 20 ? position[..20] : position;
}

/// <summary>
/// What one run pins per catalog, taken once so every source of a catalog is read up to the same cut: the sealed
/// bound of a SQL Server database's temporal tables, the CDC watermark of a database.
/// </summary>
internal sealed class IvmPins
{
    private readonly Dictionary<string, (string Bound, string? Note)> _temporal = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _cdc = new(StringComparer.Ordinal);

    /// <summary>
    /// The sealed bound: <c>min(now, begin of the oldest open user transaction) - 1 s</c>, in UTC (docs/ivm/08 §2.2).
    /// </summary>
    /// <remarks>
    /// A temporal table stamps a row with its transaction's BEGIN time, so a transaction that began before an instant
    /// and commits after it adds versions behind any cursor past that instant. MEASURED 2026-12-16: a transaction that
    /// waited 4 s after <c>BEGIN TRAN</c> before writing stamped its row with the BEGIN time, and
    /// <c>sys.dm_tran_active_transactions</c> listed it with that begin time before its first write, so the bound
    /// holds it back. <c>transaction_begin_time</c> is server-local. Each one is converted to UTC with the server's
    /// time zone as it was at that local time (<c>AT TIME ZONE CURRENT_TIMEZONE_ID()</c>, SQL Server 2022+, Azure SQL):
    /// shifting by the CURRENT offset, as before 2026-12-17, puts a transaction open across the autumn daylight-saving
    /// change an hour later than it began, past the cursor it should hold back, and its rows are lost. The repeated hour
    /// of that change is read with the summer offset, i.e. as the earlier of its two instants (MEASURED on a
    /// Europe/Zurich server: <c>2026-10-25 02:30</c> gives <c>+02:00</c>), which can only hold the cursor back further.
    /// Before SQL Server 2022 there is no time zone name to ask for, so the current offset is used (exact while the
    /// offset has not changed since the transaction began). Needs <c>VIEW SERVER PERFORMANCE STATE</c>.
    /// </remarks>
    public (string Bound, string? Note) TemporalBound(string catalog)
    {
        if (_temporal.TryGetValue(catalog, out var known))
        {
            return known;
        }

        string?[]? row;
        try
        {
            var oldest = HasTimeZoneId(catalog)
                ? "MIN(CAST(CAST(at.transaction_begin_time AS datetime2(7)) AT TIME ZONE CURRENT_TIMEZONE_ID() "
                  + "AT TIME ZONE 'UTC' AS datetime2(7)))"
                : "DATEADD(minute, -DATEPART(TZOFFSET, SYSDATETIMEOFFSET()), CAST(MIN(at.transaction_begin_time) AS datetime2(7)))";
            row = HostSql.FirstRowStrings(Tsql.QueryText(catalog,
                "SELECT CONVERT(varchar(27), DATEADD(second, -1, CASE WHEN o.oldest < n.now THEN o.oldest ELSE n.now END), 121) AS bound, "
                + "CONVERT(varchar(27), o.oldest, 121) AS oldest, CASE WHEN o.oldest < n.now THEN 1 ELSE 0 END AS held "
                + "FROM (SELECT SYSUTCDATETIME() AS now) n CROSS JOIN ("
                + $"SELECT {oldest} AS oldest "
                + "FROM sys.dm_tran_active_transactions at "
                + "JOIN sys.dm_tran_session_transactions st ON st.transaction_id = at.transaction_id "
                + "WHERE st.is_user_transaction = 1 AND st.session_id <> @@SPID) o"));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new InvalidOperationException(
                $"ivm_delta: the open transactions of '{catalog}' cannot be read ({e.Message.Split('\n')[0]}). A temporal "
                + "source needs them to seal its cursor: GRANT VIEW SERVER PERFORMANCE STATE to the login.", e);
        }

        var bound = row?[0] ?? throw new InvalidOperationException($"ivm_delta: no time from '{catalog}'.");
        var result = (bound, row[2] == "1" ? $"held back by a transaction open since {row[1]}" : (string?)null);
        _temporal[catalog] = result;
        return result;
    }

    /// <summary>Whether the catalog's server has <c>CURRENT_TIMEZONE_ID()</c>: SQL Server 2022 (16.x) and later, Azure
    /// SQL Database (engine edition 5, always UTC) and Managed Instance (8).</summary>
    private static bool HasTimeZoneId(string catalog) =>
        HostSql.FirstRowStrings(Tsql.QueryText(catalog,
            "SELECT CASE WHEN CAST(SERVERPROPERTY('ProductMajorVersion') AS int) >= 16 "
            + "OR CAST(SERVERPROPERTY('EngineEdition') AS int) IN (5, 8) THEN 1 ELSE 0 END AS z"))?[0] == "1";

    /// <summary>The CDC watermark of the catalog's database (<c>cdc.max_position()</c>), hex; NULL when nothing has
    /// been captured yet.</summary>
    public string? CdcMax(string catalog)
    {
        if (_cdc.TryGetValue(catalog, out var known))
        {
            return known;
        }

        var max = HostSql.Scalar($"SELECT hex({DuckSql.QuoteIdent(catalog)}.cdc.max_position())") as string;
        _cdc[catalog] = max;
        return max;
    }

    /// <summary>Why a catalog's cursor stayed where it is, for <c>_ivm_cursor</c>.</summary>
    public string? NoteFor(IvmSource source) =>
        source is TemporalSource && _temporal.TryGetValue(source.Catalog, out var t) ? t.Note : null;
}

/// <summary>T-SQL text, and how it reaches the server: <c>fabricator_query</c> on the attached catalog.</summary>
internal static class Tsql
{
    public static string Ident(string name) => "[" + name.Replace("]", "]]") + "]";

    public static string Lit(string value) => "'" + value.Replace("'", "''") + "'";

    public static string NString(string value) => "N'" + value.Replace("'", "''") + "'";

    /// <summary><paramref name="select"/> in a snapshot that ends with the call (see <see cref="TemporalSource"/>).</summary>
    public static string InSnapshot(string select) =>
        "EXEC sp_executesql " + NString("SET TRANSACTION ISOLATION LEVEL SNAPSHOT; " + select);

    /// <summary>The DuckDB table expression that runs <paramref name="tsql"/> on <paramref name="catalog"/>.</summary>
    public static string Query(string catalog, string tsql) =>
        $"fabricator_query({DuckSql.QuoteString(catalog)}, {DuckSql.QuoteString(tsql)})";

    /// <summary>A DuckDB query over <see cref="Query"/> with every column as text.</summary>
    public static string QueryText(string catalog, string tsql) =>
        "SELECT CAST(COLUMNS(*) AS VARCHAR) FROM " + Query(catalog, tsql);
}
