// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Threading;
using Apache.Arrow;
using Apache.Arrow.Types;
using Fabricator.Bridge;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Fabricator.SqlServer;

/// <summary>
/// Three things a reader of several change streams needs (docs/mssql-cdc.md §31): the end of the transaction log
/// (<c>cdc.log_end_position()</c>), a wait until the capture has processed every transaction up to a position
/// (<c>cdc.wait_for_capture(...)</c>, and <c>cdc.changes(..., wait_seconds := n)</c>), and one capture watermark per
/// DuckDB transaction, so that every read of the transaction ends at the same position.
/// </summary>
public sealed partial class SqlServerCatalog
{
    /// <summary>A transaction's watermark, fixed at its first read (null: nothing was captured yet).</summary>
    private sealed class CdcPin
    {
        internal CdcPin(byte[]? lsn) => Lsn = lsn;

        internal byte[]? Lsn { get; }
    }

    /// <summary>
    /// The capture watermark of each open DuckDB transaction, by transaction id. Removed when the transaction ends
    /// (<see cref="CdcReleasePin"/>, from <c>EndTransaction</c>).
    /// </summary>
    private readonly ConcurrentDictionary<long, CdcPin> _cdcPins = new();

    /// <summary>
    /// The largest position this catalog has seen the capture pass (every transaction committed at or below it is
    /// in the change tables). Only grows; null until a wait has shown one.
    /// </summary>
    private byte[]? _cdcCapturedThrough;

    private readonly object _cdcCapturedLock = new();

    /// <summary>How long <see cref="CdcWaitForCapture"/> sleeps between two looks while the capture job works.</summary>
    private static readonly TimeSpan CdcWaitPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The watermark of the current DuckDB transaction: the first call of a transaction fixes
    /// <paramref name="live"/>, every later call returns that value. Outside a transaction (id 0) the live value.
    /// </summary>
    /// <remarks>
    /// <para>Why: <c>sys.fn_cdc_get_max_lsn()</c> moves whenever the capture job scans, so two change reads of one
    /// statement, or of one <c>BEGIN … COMMIT</c>, would otherwise end at different positions and join tables as of
    /// different instants. With the pin, <c>cdc.max_position()</c> and every <c>cdc.changes</c> without
    /// <c>ending_position</c> answer for the same position until the transaction ends. An explicit
    /// <c>ending_position</c> or <c>ending_timestamp</c> is not affected.</para>
    /// <para>⚠ The value of a long transaction therefore stops moving: a read after <c>cdc.capture_now()</c> in the
    /// same transaction does not see what that scan captured. <c>cdc.health()</c> reports the live watermark.</para>
    /// </remarks>
    private byte[]? CdcPinnedWatermark(byte[]? live)
    {
        long txn = AmbientTransaction.Current;
        if (txn == 0)
        {
            return live;
        }
        bool created = false;
        var pin = _cdcPins.GetOrAdd(txn, _ =>
        {
            created = true;
            return new CdcPin(live);
        });
        if (created)
        {
            Log.LogDebug("cdc: watermark {Lsn} pinned for transaction {Txn}",
                         live is null ? "NULL" : CdcChangesPlan.Hex(live), txn);
        }
        return pin.Lsn;
    }

    /// <summary>The pinned watermark of the current transaction, if it has one.</summary>
    private bool TryGetCdcPin(out byte[]? lsn)
    {
        long txn = AmbientTransaction.Current;
        if (txn != 0 && _cdcPins.TryGetValue(txn, out var pin))
        {
            lsn = pin.Lsn;
            return true;
        }
        lsn = null;
        return false;
    }

    /// <summary>Drops the transaction's watermark; called when the transaction ends.</summary>
    private void CdcReleasePin(long txnId)
    {
        if (txnId != 0 && _cdcPins.TryRemove(txnId, out _))
        {
            Log.LogDebug("cdc: watermark pin of transaction {Txn} released", txnId);
        }
    }

    /// <summary>True when the capture is known to have passed <paramref name="lsn"/> (a wait showed it).</summary>
    internal bool CdcKnownCaptured(byte[] lsn)
    {
        lock (_cdcCapturedLock)
        {
            return _cdcCapturedThrough is { } through && CdcChangesPlan.CompareLsn(lsn, through) <= 0;
        }
    }

    private void CdcNoteCaptured(byte[] lsn)
    {
        lock (_cdcCapturedLock)
        {
            if (_cdcCapturedThrough is null || CdcChangesPlan.CompareLsn(lsn, _cdcCapturedThrough) > 0)
            {
                _cdcCapturedThrough = lsn;
            }
        }
    }

    /// <summary>
    /// The end of the database's transaction log as a 10-byte CDC position; null where it cannot be read
    /// (<c>sys.dm_db_log_stats</c> needs VIEW DATABASE STATE and SQL Server 2016 SP2 or later).
    /// </summary>
    /// <remarks>
    /// Every transaction committed so far has its commit record at or below it, so it is the position a reader
    /// takes as "everything up to now" (an empty snapshot's cursor, the target of <see cref="CdcWaitForCapture"/>).
    /// Read on a pooled connection, never on a transaction's pinned one.
    /// </remarks>
    internal byte[]? CdcLogEnd()
    {
        try
        {
            var rows = CdcPooledRows(
                "SELECT CONVERT(varchar(30), CONVERT(binary(10), '0x' + REPLACE(log_end_lsn, ':', ''), 1), 1) "
                + "FROM sys.dm_db_log_stats(DB_ID())", 1);
            var lsn = rows.Count == 0 ? null : SqlServerCdcFunctions.ParseHex(rows[0][0]);
            return lsn is { Length: CdcChangesPlan.LsnBytes } && !CdcChangesPlan.IsZeroLsn(lsn) ? lsn : null;
        }
        catch (SqlException ex)
        {
            Log.LogDebug("cdc: log end not readable ({Number}: {Message})", ex.Number, ex.Message.Split('\n')[0]);
            return null;
        }
    }

    /// <summary>Whether CDC is enabled and the live watermark, on a pooled connection.</summary>
    private (bool Enabled, byte[]? Watermark) CdcLiveWatermark()
    {
        var rows = CdcPooledRows(
            "SET NOCOUNT ON; IF " + SqlServerCdcFunctions.CdcEnabledPredicate + " "
            + "SELECT '1', CONVERT(varchar(30), sys.fn_cdc_get_max_lsn(), 1); "
            + "ELSE SELECT '0', CAST(NULL AS varchar(30));", 2);
        return rows.Count == 0 || rows[0][0] != "1"
            ? (false, null)
            : (true, SqlServerCdcFunctions.ParseHex(rows[0][1]));
    }

    /// <summary>
    /// The newest capture scan session, its count of empty scans, and the furthest position a finished session read
    /// the log to; (0, 0, null) when there is no session yet, null when the view cannot be read.
    /// </summary>
    /// <remarks>
    /// MEASURED 2026-12-19 (docs/ivm/09 §11.14): while idle the capture job runs an empty scan about every 5 s,
    /// counted in <c>empty_scan_count</c> of one session row, with no position; a scan that captured transactions
    /// records a session of its own whose <c>end_lsn</c> is where it stopped, at or past the log end when it began.
    /// Session 0 is the aggregate of all of them. <c>end_lsn</c> is <c>VLF:block:slot</c> in fixed-width hex.
    /// </remarks>
    private (long Session, long Empty, byte[]? End)? CdcLastScan()
    {
        try
        {
            var rows = CdcPooledRows(
                "SELECT TOP (1) CAST(session_id AS varchar(20)), CAST(empty_scan_count AS varchar(20)), "
                + "(SELECT MAX(REPLACE(end_lsn, ':', '')) FROM sys.dm_cdc_log_scan_sessions "
                + " WHERE session_id > 0 AND scan_phase = 'Done') "
                + "FROM sys.dm_cdc_log_scan_sessions WHERE session_id > 0 ORDER BY session_id DESC", 3);
            if (rows.Count == 0 || rows[0][0] is not { } s || rows[0][1] is not { } e)
            {
                return (0, 0, null);
            }
            var end = rows[0][2] is { Length: 20 } hex ? SqlServerCdcFunctions.ParseHex("0x" + hex) : null;
            if (end is not null && CdcChangesPlan.IsZeroLsn(end))
            {
                end = null;
            }
            return (long.Parse(s, CultureInfo.InvariantCulture), long.Parse(e, CultureInfo.InvariantCulture), end);
        }
        catch (SqlException ex)
        {
            Log.LogDebug("cdc: scan sessions not readable ({Number}: {Message})", ex.Number,
                         ex.Message.Split('\n')[0]);
            return null;
        }
    }

    /// <summary>
    /// One capture scan on request (<c>sys.sp_cdc_scan</c>) on a POOLED connection; false when it cannot run, which
    /// is what SQL Server answers while the capture job holds the log scan (22903). Never on a transaction's pinned
    /// connection: a failed statement there could take the caller's transaction with it.
    /// </summary>
    private bool CdcTryScanOnRequest()
    {
        try
        {
            CdcPooledRows("SET NOCOUNT ON; EXEC sys.sp_cdc_scan; SELECT '1';", 1);
            return true;
        }
        catch (SqlException ex)
        {
            Log.LogDebug("cdc: scan on request not possible ({Number}: {Message})", ex.Number,
                         ex.Message.Split('\n')[0]);
            return false;
        }
    }

    /// <summary>Runs a short all-varchar query on a fresh pooled connection.</summary>
    private List<string?[]> CdcPooledRows(string sql, int columns)
    {
        using var connection = OpenConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = ResolveCommandTimeout();
        var rows = new List<string?[]>();
        using var reader = command.ExecuteReader();
        do
        {
            if (reader.FieldCount < columns)
            {
                continue;
            }
            while (reader.Read())
            {
                var row = new string?[columns];
                for (int c = 0; c < columns; c++)
                {
                    row[c] = reader.IsDBNull(c) ? null : reader.GetValue(c).ToString();
                }
                rows.Add(row);
            }
        }
        while (reader.NextResult());
        return rows;
    }

    /// <summary>What <see cref="CdcWaitForCapture"/> found.</summary>
    internal readonly record struct CdcWaitResult(bool Passed, long WaitedMs, string Detail);

    /// <summary>
    /// Waits until the capture has processed every transaction committed at or below <paramref name="target"/>
    /// (its 10-byte LSN), at most <paramref name="timeout"/>. Afterwards <c>cdc.changes</c> may read up to the target
    /// even where it lies above the watermark.
    /// </summary>
    /// <remarks>
    /// <para><b>Why the watermark alone cannot show it.</b> <c>fn_cdc_get_max_lsn()</c> is the commit position of the
    /// last CAPTURED transaction: on an idle database it stays below the log end for good, so a target read from the
    /// log end would never be reached. The capture has passed the target when (MEASURED, docs/ivm/09 §11.14):</para>
    /// <list type="bullet">
    ///   <item>the watermark reached it;</item>
    ///   <item>a finished scan session read the log up to it (<c>end_lsn</c>);</item>
    ///   <item>a scan on request ran and found nothing left (this one runs only where the capture job does not hold
    ///     the log scan: a stopped job, or a server without SQL Server Agent);</item>
    ///   <item>an empty scan BEGAN after the target was in the log: two more empty scans than the newest session had
    ///     then (the first may have been under way already), or a newer session with two.</item>
    /// </list>
    /// <para>The last two signs only count once the target is in the log at all (at or below the log end): a
    /// position beyond it has not been written yet, and a scan of what is there says nothing about it. Where the log
    /// end and the scan sessions cannot be read (VIEW DATABASE STATE) only the watermark counts.</para>
    /// </remarks>
    internal CdcWaitResult CdcWaitForCapture(byte[] target, TimeSpan timeout, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var deadline = started + timeout;
        long Elapsed() => (long)(DateTime.UtcNow - started).TotalMilliseconds;
        if (CdcKnownCaptured(target))
        {
            return new CdcWaitResult(true, 0, "the capture had passed it already");
        }

        (long Session, long Empty, byte[]? End)? baseline = null;
        bool inLog = false;
        bool onRequest = true;
        bool viewsReadable = true;
        byte[]? logEnd = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!inLog)
            {
                logEnd = CdcLogEnd();
                // An unreadable log end: take the caller's word that the position came from the log.
                inLog = logEnd is null || CdcChangesPlan.CompareLsn(target, logEnd) <= 0;
                if (inLog)
                {
                    baseline = CdcLastScan();
                    viewsReadable = baseline is not null;
                }
            }

            (long Session, long Empty, byte[]? End)? before = null;
            bool scanned = false;
            if (inLog && onRequest)
            {
                before = CdcLastScan();
                scanned = CdcTryScanOnRequest();
                onRequest = scanned;
            }

            var (enabled, watermark) = CdcLiveWatermark();
            if (!enabled)
            {
                throw new InvalidOperationException(
                    "cdc.wait_for_capture: change data capture is not enabled on this database.");
            }
            if (watermark is not null && CdcChangesPlan.CompareLsn(watermark, target) >= 0)
            {
                CdcNoteCaptured(target);
                return new CdcWaitResult(true, Elapsed(), "the watermark reached it");
            }

            var now = CdcLastScan();
            if (now is { End: { } end } && CdcChangesPlan.CompareLsn(end, target) >= 0)
            {
                CdcNoteCaptured(target);
                return new CdcWaitResult(true, Elapsed(), "a scan read the log up to it");
            }
            if (inLog && now is { } m)
            {
                if (scanned && before is { } p && (m.Session > p.Session || m.Empty > p.Empty) && m.Empty > 0)
                {
                    CdcNoteCaptured(target);
                    return new CdcWaitResult(true, Elapsed(), "a scan on request found nothing left");
                }
                if (baseline is { } b && ((m.Session > b.Session && m.Empty >= 2)
                                          || (m.Session == b.Session && m.Empty >= b.Empty + 2)))
                {
                    CdcNoteCaptured(target);
                    return new CdcWaitResult(true, Elapsed(), "an empty scan began after it");
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                string why = !inLog
                    ? $" - it is beyond the end of the transaction log ({CdcChangesPlan.Hex(logEnd!)}), so nothing has "
                      + "been written there yet"
                    : !viewsReadable
                        ? " - the capture's scan sessions cannot be read here (VIEW DATABASE STATE), so only the "
                          + "watermark could show it, and it moves only when a captured table changes"
                        : " - the capture job did not scan in that time; cdc.health() reports the job and its "
                          + "polling interval";
                return new CdcWaitResult(false, Elapsed(),
                    $"the capture did not pass it within {timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s{why}");
            }
            // A scan on request runs again at once (it may have stopped short of the log end: sp_cdc_scan takes at
            // most @maxtrans x @maxscans transactions); without the scan sessions nothing would tell when to stop.
            if (!onRequest || !viewsReadable)
            {
                ct.WaitHandle.WaitOne(CdcWaitPoll);
            }
        }
    }
}

/// <summary>
/// <c>db.cdc.log_end_position()</c> — the end of the database's transaction log as a 10-byte position: every
/// transaction committed so far is at or below it. NULL where it cannot be read (VIEW DATABASE STATE, SQL Server
/// before 2016 SP2).
/// </summary>
/// <remarks>
/// <para>The position "everything up to now" — unlike <c>cdc.max_position()</c>, which is where the CAPTURE is and
/// lags the log by up to a polling interval. A reader that must not miss what committed before a point takes the
/// log end there and then waits for the capture (<c>cdc.wait_for_capture</c>).</para>
/// <para>VOLATILE (the interface default): a CONSISTENT zero-argument scalar would fold to a literal at plan
/// time.</para>
/// </remarks>
internal sealed class CdcLogEndPositionFunction : ICatalogScalarFunction
{
    private readonly SqlServerCatalog _catalog;

    internal CdcLogEndPositionFunction(SqlServerCatalog catalog) => _catalog = catalog;

    public SchemaPath SchemaPath => SqlServerCdcFunctions.SchemaName;

    public string Name => "log_end_position";

    public Schema Parameters { get; } = new(System.Array.Empty<Field>(), metadata: null);

    public Field Result { get; } = new("log_end_position", BinaryType.Default, nullable: true);

    public IArrowArray Invoke(RecordBatch args)
    {
        byte[]? lsn = args.Length > 0 ? _catalog.CdcLogEnd() : null;
        var builder = new BinaryArray.Builder();
        for (int i = 0; i < args.Length; i++)
        {
            if (lsn is null)
            {
                builder.AppendNull();
            }
            else
            {
                builder.Append(lsn.AsSpan());
            }
        }
        return builder.Build();
    }
}

/// <summary>
/// <c>db.cdc.wait_for_capture(position [, timeout_seconds := 120])</c> — waits until the capture has processed every
/// transaction committed at or below <c>position</c>, and reports one row: <c>(position, passed, waited_ms,
/// detail)</c>. It never fails on a timeout; <c>passed</c> is false then and <c>detail</c> says why.
/// </summary>
/// <remarks>
/// <para>Once it has passed, <c>cdc.changes(..., ending_position := position)</c> on this catalog reads up to the
/// position even where it lies above the watermark (an idle database: nothing more to capture, so the watermark
/// stays below). That is the pair a reader of several tables uses to bring them to one position — the largest
/// snapshot handoff — after a reset (docs/mssql-cdc.md §31).</para>
/// </remarks>
internal sealed class CdcWaitForCaptureFunction : ICatalogTableFunction
{
    private readonly SqlServerCatalog _catalog;

    internal CdcWaitForCaptureFunction(SqlServerCatalog catalog) => _catalog = catalog;

    public SchemaPath SchemaPath => SqlServerCdcFunctions.SchemaName;

    public string Name => "wait_for_capture";

    internal const double DefaultTimeoutSeconds = 120;

    public Schema Parameters { get; } = new(new[]
    {
        Params.Positional("position", BinaryType.Default, nullable: false),
        Params.Named("timeout_seconds", DoubleType.Default),
    }, metadata: null);

    internal static Schema Columns { get; } = new(new[]
    {
        new Field("position", BinaryType.Default, nullable: false),
        new Field("passed", BooleanType.Default, nullable: false),
        new Field("waited_ms", Int64Type.Default, nullable: false),
        new Field("detail", StringType.Default, nullable: false),
    }, metadata: null);

    public ITableFunctionBinding Bind(RecordBatch args)
    {
        byte[]? position = CdcChangesPlan.ValidatePosition(CdcEnableFunction.Blob(args, 0), "position");
        if (position is null)
        {
            throw new ArgumentException(
                "cdc.wait_for_capture: a position is required, e.g. "
                + "cdc.wait_for_capture(<catalog>.cdc.log_end_position()).");
        }
        double timeout = SqlServerCdcFunctions.Seconds(args, 1, "cdc.wait_for_capture", "timeout_seconds")
                         ?? DefaultTimeoutSeconds;
        var lsn = CdcChangesPlan.LsnOf(position);
        return new CdcWaitBinding(_catalog, lsn, TimeSpan.FromSeconds(timeout));
    }
}

/// <summary>Runs the wait EAGERLY in <see cref="Execute"/> (on the thread the host set the ambients on).</summary>
internal sealed class CdcWaitBinding : ITableFunctionBinding
{
    private readonly SqlServerCatalog _catalog;
    private readonly byte[] _lsn;
    private readonly TimeSpan _timeout;
    private readonly long _txnId;

    internal CdcWaitBinding(SqlServerCatalog catalog, byte[] lsn, TimeSpan timeout)
    {
        _catalog = catalog;
        _lsn = lsn;
        _timeout = timeout;
        _txnId = AmbientTransaction.Current;
    }

    public Schema OutputSchema => CdcWaitForCaptureFunction.Columns;

    public bool SupportsFilterPushdown => false;

    public bool SupportsProjectionPushdown => false;

    public IAsyncEnumerable<RecordBatch> Execute(TableFunctionScan scan, CancellationToken ct = default)
    {
        scan.FilterValues?.Dispose();
        if (AmbientTransaction.Current == 0 && _txnId != 0)
        {
            AmbientTransaction.Current = _txnId;
        }
        var result = _catalog.CdcWaitForCapture(_lsn, _timeout, ct);
        var position = new BinaryArray.Builder().Append(_lsn.AsSpan()).Build();
        var passed = new BooleanArray.Builder().Append(result.Passed).Build();
        var waited = new Int64Array.Builder().Append(result.WaitedMs).Build();
        var detail = new StringArray.Builder().Append(result.Detail).Build();
        return Rows(new RecordBatch(CdcWaitForCaptureFunction.Columns,
                                    new IArrowArray[] { position, passed, waited, detail }, 1));
    }

    private static async IAsyncEnumerable<RecordBatch> Rows(RecordBatch row)
    {
        await System.Threading.Tasks.Task.CompletedTask;
        yield return row;
    }

    public void Dispose()
    {
    }
}
