// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Core;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;
using EngineeredWood.IO;

namespace Fabricator.Bridge;

/// <summary>
/// An <see cref="ITableFileSystem"/> (engineered-wood) for <b>ADLS Gen2</b> — Fabric OneLake and plain storage
/// accounts alike — that does all IO through the <b>Azure DataLake SDK directly</b>
/// (<see cref="DataLakeFileSystemClient"/>), bypassing DuckDB's azure extension entirely. This escapes the
/// duckdb-azure DFS gaps (the OneLake mid-path-wildcard glob bug PR #174, and <c>MoveFile</c>/
/// <c>RemoveDirectory</c> being unimplemented) — most importantly <see cref="RenameAsync"/> here is a
/// <b>true atomic ADLS rename</b> (put-if-absent via <c>IfNoneMatch=*</c>), the Delta-commit primitive,
/// instead of the copy+exclusive-create emulation the host-FS path needs.
///
/// <para><b>Nothing here was ever OneLake-specific</b> — the endpoint host has always been parsed out of the
/// <c>abfss://</c> path (<see cref="ParseAbfss"/>), so the class served any DFS account and only the SELECTOR
/// said otherwise. It was renamed from <c>OneLakeDataLakeFileSystem</c> when plain ADLS Gen2 accounts started
/// routing through it; the name had become the only thing claiming a restriction the code did not have.</para>
///
/// <para>Selected for <c>abfss://</c> roots by <see cref="TableFileSystems.Create"/> when a storage credential
/// is present (<see cref="AmbientAdlsCredential"/>); local / S3 roots keep <see cref="DuckDbTableFileSystem"/>
/// (DuckDB's FileSystem + secrets). The credential is either Entra (OneLake, a service principal, a Fabric
/// workspace identity) or a shared key — see <see cref="AdlsCredential"/>.</para>
///
/// <para>Paths are root-relative (matching <see cref="DuckDbTableFileSystem"/>): <see cref="ListAsync"/> returns
/// paths relative to the table root, and they are re-resolved against it. All operations use the <b>async</b>
/// DataLake APIs — the sync ones use <c>HttpClient.Send</c>, which hangs under the hostfxr-hosted CLR (the same
/// gotcha documented across the Bridge's ADLS IO).</para>
/// </summary>
internal sealed class AdlsGen2TableFileSystem : ITableFileSystem, IReadConcurrencyHint, ITableRootLocation
{
    /// <summary>An object store: see <see cref="RemoteReadConcurrency"/>.</summary>
    public int? PreferredConcurrentReads => RemoteReadConcurrency.Hint;

    // Per-IO Debug lines, the log-side twin of OneLakeForwardFs's (Fabricator.OneLake.Fs): this filesystem
    // carries the Delta LOG traffic (listings, commit JSONs, checkpoint parquet), and a table open that costs
    // seconds was unattributable without the IO timeline — the 2026-08-16 fixture showed a ~15 s open WITH a
    // fresh checkpoint in place, which no hypothesis survived until the reads were visible. Debug-gated;
    // never compute log arguments before the IsEnabled check on per-IO paths.
    private static readonly Microsoft.Extensions.Logging.ILogger IoLog =
        FabricatorLog.CreateLogger("Fabricator.Adls.Fs");
    private readonly DataLakeFileSystemClient _fs;
    // Reads: short per-try timeout (StorageReadOptions). Writes and commits keep _fs and the SDK defaults.
    private readonly DataLakeFileSystemClient _readFs;
    private readonly string _rootUnderFs; // path of the table root within the filesystem (e.g. "lh.Lakehouse/Tables/t")

    public AdlsGen2TableFileSystem(string rootAbfss, AdlsCredential credential)
    {
        var (host, fileSystem, pathUnderFs) = ParseAbfss(rootAbfss);
        _fs = credential.CreateFileSystemClient(host, fileSystem);
        _readFs = credential.CreateFileSystemClient(host, fileSystem, StorageReadOptions.Create());
        _rootUnderFs = pathUnderFs.TrimEnd('/');
        RootLocation = $"abfss://{fileSystem}@{host}/{_rootUnderFs}";
        _oneLakeFileSystem = host.Contains("onelake", StringComparison.OrdinalIgnoreCase) ? fileSystem : null;
    }

    /// <summary>The table root as abfss://filesystem@host/path (UniForm's Iceberg metadata names files under it).</summary>
    public string RootLocation { get; }

    // OneLake only: the filesystem (workspace) name, for reading data files through onelake:// (see OpenReadAsync)
    private readonly string? _oneLakeFileSystem;

    /// <summary><c>FABRICATOR_ONELAKE_HOST_READS=0</c> keeps every OneLake read on the SDK (see OpenReadAsync).</summary>
    internal static readonly bool HostDataReads =
        Environment.GetEnvironmentVariable("FABRICATOR_ONELAKE_HOST_READS") != "0";

    /// <summary>
    /// <inheritdoc cref="ITableFileSystem.PathConstraints"/>
    /// </summary>
    /// <remarks>
    /// The same answer engineered-wood's own <c>AzureTableFileSystem</c> gives, because it is the same
    /// backend reached by a different SDK surface. Note this is INERT under the default
    /// <c>PartitionPathSpelling.SparkCompatible</c>, which reads only
    /// <see cref="PathNameConstraints.Win32ReservedCharacters"/> (control characters are escaped
    /// unconditionally there); it is honest for a caller that asks for a portable spelling.
    /// </remarks>
    public PathNameConstraints PathConstraints =>
        PathNameConstraints.NoControlCharacters | PathNameConstraints.NoTrailingDot;

    /// <summary>Parses <c>abfss://&lt;container&gt;@&lt;host&gt;/&lt;path&gt;</c> into (host, container, pathUnderFs).</summary>
    internal static (string Host, string FileSystem, string PathUnderFs) ParseAbfss(string abfss)
    {
        var s = abfss.Replace('\\', '/').Trim();
        const string scheme = "abfss://";
        if (s.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring(scheme.Length);
        }
        int at = s.IndexOf('@');
        string container = at >= 0 ? s.Substring(0, at) : string.Empty;
        string rest = at >= 0 ? s.Substring(at + 1) : s;
        int slash = rest.IndexOf('/');
        string host = slash >= 0 ? rest.Substring(0, slash) : rest;
        string path = slash >= 0 ? rest.Substring(slash + 1) : string.Empty;
        return (host, container, path.TrimEnd('/'));
    }

    /// <summary>A caller path (relative to the root, or an absolute abfss) → path within the filesystem.</summary>
    private string Resolve(string path)
    {
        var p = path.Replace('\\', '/');
        if (p.StartsWith("abfss://", StringComparison.OrdinalIgnoreCase))
        {
            return ParseAbfss(p).PathUnderFs; // an absolute path was handed back to us
        }
        p = p.TrimStart('/');
        return _rootUnderFs.Length == 0 ? p : _rootUnderFs + "/" + p;
    }

    private string ToRelative(string underFs)
    {
        var prefix = _rootUnderFs + "/";
        return underFs.StartsWith(prefix, StringComparison.Ordinal) ? underFs.Substring(prefix.Length) : underFs;
    }

    private DataLakeFileClient File(string path) => _fs.GetFileClient(Resolve(path));
    private DataLakeFileClient ReadFile(string path) => _readFs.GetFileClient(Resolve(path));

    public async IAsyncEnumerable<TableFileInfo> ListAsync(
        string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Treat the prefix's directory part as the listing target and filter by the full prefix.
        // A missing directory (fresh table) => empty.
        //
        // ⚠ RECURSIVE, and the comment here used to justify the opposite: "non-recursive is enough for the
        // flat log". Enough for the log, wrong for the other caller — VacuumExecutor lists the whole TABLE
        // ROOT, so a one-level listing made VACUUM reclaim nothing below it (a partitioned table's orphans
        // never collected). engineered-wood's own LocalTableFileSystem uses SearchOption.AllDirectories, so
        // recursion is the contract, not an extension of it. Safe for the log too: the filter below keeps
        // only names starting with the full prefix, so a deeper file is returned only when it is genuinely
        // under it (and the log's own _sidecars/ entries are what a V2 checkpoint reader wants anyway).
        // IMPORTANT: keep the prefix's trailing slash — a directory prefix like "_delta_log/" must list the
        // "_delta_log" directory itself, NOT the table root (trimming the slash would drop a level → the log
        // files, one dir deeper, would be missed, and the read-back sees an empty log = "no metadata action").
        var rel = prefix.Replace('\\', '/').TrimStart('/');
        int slash = rel.LastIndexOf('/');
        string dirRel = slash >= 0 ? rel.Substring(0, slash) : string.Empty; // "_delta_log/" & "_delta_log/00" → "_delta_log"
        string dirUnderFs = _rootUnderFs.Length == 0
            ? dirRel
            : (dirRel.Length == 0 ? _rootUnderFs : _rootUnderFs + "/" + dirRel);
        string fullPrefixUnderFs = Resolve(prefix);

        if (IoLog.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Debug))
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(
                IoLog, "adls list {Dir} (prefix {Prefix})", dirUnderFs, prefix);
        }
        AsyncPageable<PathItem> pages;
        try
        {
            pages = _readFs.GetPathsAsync(dirUnderFs, recursive: true, userPrincipalName: false, cancellationToken: cancellationToken);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            yield break; // directory doesn't exist yet (a table with no _delta_log)
        }

        var enumerator = pages.GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                PathItem item;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }
                    item = enumerator.Current;
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    yield break;
                }
                if (item.IsDirectory == true)
                {
                    continue;
                }
                var name = (item.Name ?? string.Empty).Replace('\\', '/');
                if (!name.StartsWith(fullPrefixUnderFs, StringComparison.Ordinal))
                {
                    continue;
                }
                // The ETag is what lets engineered-wood tell, on a later listing, that the object at a log path is
                // still the one a held snapshot was built from (#740: a table dropped and re-created at the same
                // path). Without it a snapshot can only be confirmed by size and time.
                var etag = item.ETag.ToString();
                yield return new TableFileInfo(
                    ToRelative(name),
                    item.ContentLength ?? 0,
                    item.LastModified)
                {
                    ETag = string.IsNullOrEmpty(etag) ? null : etag,
                };
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Files at or below this are downloaded WHOLE on the first ranged read and served from memory.
    /// ⚠ MEASURED before adding it (2026-08-16): engineered-wood's parquet reader consumed a 25 KB checkpoint
    /// parquet as 63 SEQUENTIAL ranged GETs of 8–7096 bytes at ~180 ms each ≈ 12 s — footer length, footer,
    /// then every column chunk as its own HTTP round trip — which was the whole "log replay" span of a table
    /// open on OneLake once the listing and commit reads were instrumented and exonerated. One
    /// ReadContentAsync fetches the same bytes in ~0.2 s. 16 MB covers every checkpoint parquet seen so far
    /// while keeping the transient buffer bounded; a larger file keeps true ranged reads (a column-pruned
    /// read of a big file should not download all of it).</summary>
    private const long BufferedReadMax = 16 * 1024 * 1024;

    public async ValueTask<IRandomAccessFile> OpenReadAsync(string path, CancellationToken cancellationToken = default)
    {
        if (IoLog.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Debug))
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(IoLog, "adls open {Path}", path);
        }
        // A OneLake DATA file (outside _delta_log) is read through DuckDB's file system, our onelake:// subsystem,
        // so DuckDB's external file cache serves it from the second read on, as it does for the native reader. The
        // log, listings and commits stay on the SDK. Falls back to the SDK when there is no host context on this
        // flow or the host open fails.
        if (_oneLakeFileSystem is not null && HostDataReads && AmbientOpener.Current is var opener && opener != 0)
        {
            var under = Resolve(path);
            if (!under.Contains("/_delta_log/", StringComparison.Ordinal))
            {
                try
                {
                    return new DuckDbRandomAccessFile(opener, "onelake://" + _oneLakeFileSystem + "/" + under,
                                                      bufferSmallFiles: true);
                }
                catch (Exception ex)
                {
                    Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(
                        IoLog, "adls open {Path}: host read failed, using the SDK: {Error}", path, ex.Message);
                }
            }
        }
        var file = ReadFile(path);
        long length = (await file.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value.ContentLength;
        return new OneLakeRandomAccessFile(file, length, buffered: length <= BufferedReadMax);
    }

    public async ValueTask<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        if (IoLog.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Debug))
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(IoLog, "adls exists {Path}", path);
        }
        return (await ReadFile(path).ExistsAsync(cancellationToken).ConfigureAwait(false)).Value;
    }

    /// <summary>
    /// Reads a whole small file in ONE request (<c>ReadContentAsync</c>).
    /// </summary>
    /// <remarks>
    /// <para><b>Deliberately not <c>OpenReadAsync</c>.</b> That returns Azure's lazy
    /// <c>LazyLoadingReadOnlyStream</c>, which fetches the blob in successive RANGE requests and — to keep a
    /// multi-request read self-consistent — pins the ETag from the first response and sends
    /// <c>If-Match</c> on every later one. If the file is OVERWRITTEN between two of those requests, the read
    /// fails with <b>412 ConditionNotMet</b>.</para>
    /// <para>That is not hypothetical: <c>_delta_log/_last_checkpoint</c> is updated by non-atomic overwrite,
    /// so a concurrent writer's checkpoint tears a reader's multi-range read. MEASURED live on Fabric OneLake
    /// 2026-07-31 — 10 concurrent writers × 15 commits killed 2 of 10 with a raw 412 out of `commit_transaction`,
    /// and the stack trace ran exactly `ReadAllBytesAsync` → `CheckpointReader.ReadLastCheckpointAsync` →
    /// `DeltaTable.OpenAsync` → the flush. A one-request read cannot tear, so the condition cannot arise;
    /// <c>ITableFileSystem</c> documents this method as being for small files (`_last_checkpoint`, commit JSON),
    /// which is precisely the case that has no use for a resumable ranged stream.</para>
    /// <para>The 412 is distinct from — and was masked by — the empty-content variant of the same race fixed in
    /// <c>CheckpointReader</c>; both stem from that file being overwritten in place. docs/delta-transactions.md §8.1.</para>
    /// </remarks>
    public async ValueTask<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default)
    {
        if (IoLog.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Debug))
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(IoLog, "adls read-all {Path}", path);
        }
        var file = ReadFile(path);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var content = await file.ReadContentAsync(cancellationToken).ConfigureAwait(false);
            var bytes = content.Value.Content.ToArray();
            LogReadAll(path, "ok", start);
            return bytes;
        }
        catch (RequestFailedException ex)
        {
            LogReadAll(path, ex.Status.ToString(System.Globalization.CultureInfo.InvariantCulture), start);
            throw;
        }
    }

    // How long a whole-file read of a log file took, and how it ended: a stalled request shows up here as a
    // multiple of the per-try timeout (StorageReadOptions), which is otherwise invisible from SQL.
    private void LogReadAll(string path, string outcome, long start)
    {
        if (IoLog.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Debug))
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(IoLog, "adls read-all {Path} -> {Outcome} in {Ms} ms",
                path, outcome, (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    public async ValueTask<ISequentialFile> CreateAsync(
        string path, bool overwrite = false, CancellationToken cancellationToken = default)
    {
        var file = File(path);
        // Put-if-absent when overwrite == false: fail if the target already exists (the ISequentialFile contract).
        var options = new DataLakePathCreateOptions();
        if (!overwrite)
        {
            options.Conditions = new DataLakeRequestConditions { IfNoneMatch = ETag.All };
        }
        try
        {
            await file.CreateAsync(options, cancellationToken).ConfigureAwait(false);
        }
        // MEASURED against live OneLake 2026-07-31 (scratchpad/adlsprobe — deterministic, no race needed):
        // a conditional create (IfNoneMatch=*) on an EXISTING path raises **409 PathAlreadyExists**, and so
        // does a conditional rename onto an existing destination. NOT 412. So 409 alone was already correct
        // here, and the 412 is kept only for symmetry with RenameAsync below (which has always listed both)
        // and for any ADLS-compatible endpoint that answers the precondition instead of the existence check.
        //
        // Do NOT read this as the fix for the raw `412 ConditionNotMet` seen once during that multi-writer
        // measurement (docs/delta-transactions.md §8.1): the probe RULES THIS SITE OUT as its source, because
        // this operation's exists-conflict is a 409. That 412's origin is still unidentified — a 412 means an
        // ETag precondition failed, and no read path here sends one.
        catch (RequestFailedException ex) when (!overwrite && (ex.Status == 409 || ex.Status == 412))
        {
            throw new IOException($"AdlsGen2TableFileSystem: file already exists: {path}");
        }
        return new OneLakeSequentialFile(file);
    }

    /// <summary>
    /// The put-if-absent commit primitive (the whole reason for this filesystem): a conditional upload with
    /// <c>IfNoneMatch=*</c>, so a target that already exists returns false — the Delta commit-conflict signal
    /// engineered-wood maps to <c>DeltaConflictException</c> — instead of overwriting.
    ///
    /// <para>Replaced <c>RenameAsync</c> at engineered-wood 0.3.0, which removed it from
    /// <c>ITableFileSystem</c> in favour of this. The atomicity is the same guarantee via the same condition,
    /// applied to the write itself rather than to a rename of a temp file, so the commit costs one request
    /// instead of three. ⚠ The 409 arm is the one that actually fires: MEASURED against live OneLake
    /// (2026-07-31, scratchpad/adlsprobe, deterministic — no race needed) a conditional create on an EXISTING
    /// path raises <b>409 PathAlreadyExists</b>, not 412. The 412 is kept for any ADLS-compatible endpoint
    /// that answers the precondition instead of the existence check.</para>
    /// </summary>
    public async ValueTask<bool> TryWriteAllBytesAsync(
        string path, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var file = File(path);
        using var ms = new MemoryStream(data.Length);
        await ms.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        ms.Position = 0;
        try
        {
            await file.UploadAsync(
                ms,
                new DataLakeFileUploadOptions
                {
                    Conditions = new DataLakeRequestConditions { IfNoneMatch = ETag.All },
                },
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409 || ex.Status == 412)
        {
            return false; // target exists (409) or precondition failed (412) => commit conflict
        }
    }

    public async ValueTask DeleteAsync(string path, CancellationToken cancellationToken = default)
        => await File(path).DeleteIfExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

    public async ValueTask WriteAllBytesAsync(
        string path, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var file = File(path);
        using var ms = new MemoryStream();
        // MemoryStream over the (possibly array-backed) memory; copy to be safe about lifetime.
        await ms.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        ms.Position = 0;
        await file.UploadAsync(ms, overwrite: true, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Offset-addressed read handle over a OneLake file (Azure DataLake), using range GETs.</summary>
internal sealed class OneLakeRandomAccessFile : IRandomAccessFile, IReadConcurrencyHint
{
    /// <summary>An object store: see <see cref="RemoteReadConcurrency"/>.</summary>
    public int? PreferredConcurrentReads => RemoteReadConcurrency.Hint;

    // Same per-IO Debug category as the owning filesystem: these ranged reads are how the CHECKPOINT
    // PARQUET is consumed (engineered-wood's parquet reader over this handle), and they were the ONE
    // uninstrumented method left when the 2026-08-16 fixture showed ~13 s between the checkpoint open and
    // the first scan work with nothing logged in between.
    private static readonly Microsoft.Extensions.Logging.ILogger IoLog =
        FabricatorLog.CreateLogger("Fabricator.Adls.Fs");

    private readonly DataLakeFileClient _file;
    private readonly long _length;
    private readonly bool _buffered;
    private byte[]? _buffer; // the whole file, downloaded lazily on the first read when _buffered

    public OneLakeRandomAccessFile(DataLakeFileClient file, long length, bool buffered = false)
    {
        _file = file;
        _length = length;
        _buffered = buffered;
    }

    public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken = default)
        => new ValueTask<long>(_length);

    public async ValueTask<IMemoryOwner<byte>> ReadAsync(FileRange range, CancellationToken cancellationToken = default)
    {
        var owner = new ExactMemoryOwner((int)range.Length);
        if (range.Length == 0)
        {
            return owner;
        }
        if (_buffered)
        {
            // Small file: ONE download on the first read, every range served from memory afterwards. Lazy so
            // an open that never reads costs nothing; benign race — two first reads download twice, last
            // assignment wins, both correct (the file is immutable for the handle's life either way, and the
            // consumers here are Delta log/checkpoint objects, which are never overwritten in place except
            // _last_checkpoint — read via ReadAllBytesAsync, not this handle).
            if (_buffer is null)
            {
                if (IoLog.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Debug))
                {
                    Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(
                        IoLog, "adls read {Path} (whole file, {Len} bytes, buffered)", _file.Path, _length);
                }
                var whole = await _file.ReadContentAsync(cancellationToken).ConfigureAwait(false);
                _buffer = whole.Value.Content.ToArray();
            }
            int n0 = (int)Math.Min(range.Length, Math.Max(0, _buffer.Length - range.Offset));
            if (n0 > 0)
            {
                new ReadOnlySpan<byte>(_buffer, (int)range.Offset, n0).CopyTo(owner.Array);
            }
            if (n0 < range.Length)
            {
                throw new IOException(
                    $"onelake buffered read: short read ({n0}/{range.Length}) at offset {range.Offset}");
            }
            return owner;
        }
        if (IoLog.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Debug))
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(
                IoLog, "adls read {Path} off={Off} len={Len}", _file.Path, range.Offset, range.Length);
        }
        Response<FileDownloadInfo> resp = await _file
            .ReadAsync(new DataLakeFileReadOptions { Range = new HttpRange(range.Offset, range.Length) }, cancellationToken)
            .ConfigureAwait(false);
        using Stream content = resp.Value.Content;
        int total = 0;
        int len = owner.Array.Length;
        while (total < len)
        {
            int n = await content.ReadAsync(owner.Array.AsMemory(total, len - total), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                throw new IOException($"AdlsGen2TableFileSystem: short read ({total}/{len}) at offset {range.Offset}");
            }
            total += n;
        }
        return owner;
    }

    public async ValueTask<IReadOnlyList<IMemoryOwner<byte>>> ReadRangesAsync(
        IReadOnlyList<FileRange> ranges, CancellationToken cancellationToken = default)
    {
        if (RemoteReadConcurrency.CoalesceRanges && !_buffered && ranges.Count > 1)
        {
            return await new EngineeredWood.IO.CoalescingFileReader(this)
                .ReadRangesAsync(ranges, cancellationToken).ConfigureAwait(false);
        }
        var result = new IMemoryOwner<byte>[ranges.Count];
        for (int i = 0; i < ranges.Count; i++)
        {
            result[i] = await ReadAsync(ranges[i], cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    public void Dispose() { }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Sequential (append-only) write handle over a OneLake file: buffers appends and flushes on dispose
/// (Azure DFS needs an explicit Flush to commit appended data at the final length).</summary>
/// <remarks>
/// The appends are staged and become the file's content only at the flush <see cref="CompleteAsync"/> sends
/// (engineered-wood #501: a file is published only at completion). Disposing without completing abandons the
/// write and deletes the path. ⚠ The PATH exists from CreateAsync on, as an empty file: DFS creates it first, and
/// the put-if-absent condition rides that create. A reader can therefore see a zero-byte file while it is being
/// written — never a partial one.
/// </remarks>
internal sealed class OneLakeSequentialFile : ISequentialFile
{
    private readonly DataLakeFileClient _file;
    private long _position;
    private bool _closed;
    private bool _completed;

    public OneLakeSequentialFile(DataLakeFileClient file) => _file = file;

    public long Position => _position;

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.Length == 0)
        {
            return;
        }
        using var ms = new MemoryStream();
        await ms.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        ms.Position = 0;
        await _file.AppendAsync(ms, _position, cancellationToken: cancellationToken).ConfigureAwait(false);
        _position += data.Length;
    }

    // A DFS flush COMMITS the appended bytes, i.e. publishes them, which only CompleteAsync may do.
    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public async ValueTask CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (_completed)
        {
            return;
        }
        if (_closed)
        {
            throw new InvalidOperationException("OneLakeSequentialFile: the write was abandoned");
        }
        _closed = true;
        try
        {
            await _file.FlushAsync(_position, new DataLakeFileFlushOptions { Close = true }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await AbandonAsync().ConfigureAwait(false);
            throw;
        }
        _completed = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return;
        }
        _closed = true;
        await AbandonAsync().ConfigureAwait(false);
    }

    // Best effort, like the host filesystem's: a failed delete leaves an unreferenced file for VACUUM.
    private async ValueTask AbandonAsync()
    {
        try
        {
            await _file.DeleteIfExistsAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
