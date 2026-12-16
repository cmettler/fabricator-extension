// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Security.Cryptography;
using System.Text;
using DbspNet.Persistence;
using DbspNet.Persistence.IO.Local;
using Fabricator.Bridge;

namespace Fabricator.Ivm;

/// <summary>
/// Where a view's run snapshots live: one directory per run, <c>run-&lt;id&gt;</c>, under <c>state</c>. dbsp-net
/// itself always reads and writes a LOCAL directory; a remote <c>state</c> (<c>s3://</c>, <c>abfss://</c>,
/// <c>onelake://</c>, any scheme DuckDB's file system serves) is a copy of it, fetched into a local cache before a
/// restore and published after a write.
/// </summary>
/// <remarks>
/// <para><b>Why a local cache and not dbsp-net on the remote files.</b> dbsp-net reads a restored snapshot LAZILY:
/// a block's body is read when the circuit first touches it, and on any store that is not its own local file
/// system it opens the file again for every such fault (<c>BlockedTraceCheckpoint</c>, READ). On a remote store
/// that is an open plus a ranged GET per block, issued from whatever thread dbsp-net runs the operator on, while
/// the host's file system needs the calling query's client context (<see cref="AmbientOpener"/>: "a host-FS reader
/// must do its IO synchronously within Bind/Execute"). Fetching whole files once in <c>Execute</c> keeps every
/// remote call on the calling flow and leaves dbsp-net's lazy reads local.</para>
/// <para><b>Consistency needs nothing from the store but complete objects.</b> Run ids are unique (time plus random
/// bits), so no two runs write the same key and no put-if-absent is needed; a run is published completely
/// (<c>current.txt</c> last) before its id is returned to the caller, and a caller stores only a returned id. A
/// local copy of run N is therefore the same bytes as the remote one: it was either written here and then
/// uploaded, or downloaded whole into a temporary directory and moved into place.</para>
/// </remarks>
internal abstract class IvmStateStore
{
    internal const string Pointer = "current.txt";

    /// <param name="opener">The calling query's client context, captured when <c>Execute</c> starts (0 at bind, where
    /// nothing is fetched).</param>
    public static IvmStateStore For(string state, string? cache, nint opener = 0) =>
        state.Contains("://", StringComparison.Ordinal)
            ? new RemoteStateStore(state.TrimEnd('/'), cache ?? DefaultCache(state), opener)
            : cache is null
                ? new LocalStateStore(state)
                : throw new ArgumentException(
                    $"{IvmDeltaFunction.FunctionName}: state_cache := applies to a remote state; '{state}' is local.");

    /// <summary>The local directory of a run's snapshot when the store holds it completely (fetched first if the store
    /// is remote); null when it has none.</summary>
    public abstract ValueTask<string?> FetchAsync(long run, CancellationToken ct);

    /// <summary>The local directory a new run's snapshot is written to.</summary>
    public abstract string LocalRunDirectory(long run);

    /// <summary>Makes a written run's snapshot durable in the store (a no-op for a local state).</summary>
    public abstract ValueTask PublishAsync(long run, CancellationToken ct);

    /// <summary>Deletes the snapshots of runs older than the committed one. Such a run can never commit any more: its
    /// caller's compare-and-set expects a run older than the committed one. Runs newer than it may still commit and
    /// are kept.</summary>
    public abstract void DeleteOlderThan(long? committed);

    /// <summary>What the last fetch and publish moved, for the result's cursor JSON (null for a local state).</summary>
    public virtual object? Traffic => null;

    internal static string RunName(long run) =>
        "run-" + run.ToString("D19", System.Globalization.CultureInfo.InvariantCulture);

    internal static bool TryParseRun(string name, out long run)
    {
        run = 0;
        return name.StartsWith("run-", StringComparison.Ordinal) && name.Length == 4 + 19
               && long.TryParse(name.AsSpan(4), System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out run);
    }

    private static string DefaultCache(string state)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state.TrimEnd('/'))))[..16]
            .ToLowerInvariant();
        return Path.Combine(Path.GetTempPath(), "fabricator-ivm", hash);
    }

    /// <summary>Deletes the local run directories older than <paramref name="committed"/> under <paramref name="dir"/>.
    /// </summary>
    /// <remarks>⚠ A restored circuit reads its snapshot LAZILY (dbsp-net faults cold blocks in from the files), so the
    /// circuit of the previous run, dead but not yet finalized, can still hold the base snapshot's files open; on
    /// Windows the delete then fails part-way. One collection with finalizers releases them; whatever still cannot be
    /// deleted is left for a later run. Nothing reads a snapshot older than the committed one, so a half-deleted
    /// directory is harmless.</remarks>
    protected static void DeleteLocalOlderThan(string dir, long committed)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        var stale = Directory.EnumerateDirectories(dir)
            .Where(d => IsStale(Path.GetFileName(d), committed))
            .ToList();
        if (stale.Count == 0)
        {
            return;
        }

        if (stale.Where(d => !TryDelete(d)).ToList() is { Count: > 0 } left)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            foreach (var d in left)
            {
                TryDelete(d);
            }
        }
    }

    /// <summary>A run directory older than the committed run, or the leftover of a fetch into the cache that never
    /// completed (<c>run-&lt;id&gt;.fetch-&lt;guid&gt;</c>) for such a run. A fetch of the committed run itself is
    /// left alone: another process may be fetching it right now.</summary>
    private static bool IsStale(string name, long committed)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        return TryParseRun(dot < 0 ? name : name[..dot], out var id) && id < committed;
    }

    protected static bool TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>A local directory: dbsp-net writes the run snapshots there directly.</summary>
internal sealed class LocalStateStore(string dir) : IvmStateStore
{
    public override async ValueTask<string?> FetchAsync(long run, CancellationToken ct)
    {
        var local = LocalRunDirectory(run);
        return await Snapshot.ExistsAsync(local, ct).ConfigureAwait(false) ? local : null;
    }

    public override string LocalRunDirectory(long run) => Path.Combine(dir, RunName(run));

    public override ValueTask PublishAsync(long run, CancellationToken ct) => ValueTask.CompletedTask;

    public override void DeleteOlderThan(long? committed)
    {
        if (committed is long c)
        {
            DeleteLocalOlderThan(dir, c);
        }
    }
}

/// <summary>
/// A remote root, reached through the host's file system (<see cref="DuckDbTableFileSystem"/>: DuckDB's secrets,
/// httpfs, the azure extension, the <c>onelake://</c> forwarder), with a local cache that dbsp-net works in.
/// </summary>
internal sealed class RemoteStateStore(string root, string cache, nint opener) : IvmStateStore
{
    /// <summary>Files moved at once. A run is a few dozen files; the host file system serves concurrent requests on
    /// one handle and on many (the Delta reader's remote reads run in parallel too).</summary>
    private const int Parallel = 8;

    /// <summary>The size of one ranged read or one write call when a file is streamed.</summary>
    private const int Chunk = 8 * 1024 * 1024;

    private long _fetchedFiles, _fetchedBytes, _publishedFiles, _publishedBytes, _fetchMs, _publishMs, _deleteMs;
    private bool _fetchedFromCache;

    public override object? Traffic => new
    {
        root,
        cache,
        fetched = _fetchedFromCache ? "cache" : _fetchedFiles > 0 ? "remote" : null,
        fetched_files = _fetchedFiles,
        fetched_bytes = _fetchedBytes,
        published_files = _publishedFiles,
        published_bytes = _publishedBytes,
        fetch_ms = _fetchMs,
        publish_ms = _publishMs,
        delete_ms = _deleteMs,
    };

    /// <summary>The root's file system for this call. Built per use and never kept: it reads the calling query's
    /// client context, which is valid only during <c>Execute</c>.</summary>
    /// <remarks>⚠ The ambient is set again on every use, because by the time a run publishes it no longer holds the
    /// calling query's context: the run's host queries (source reads, the marker) execute nested queries on this
    /// thread, whose fabricator scans set the ambient to THEIR context and leave it there, and that context is freed
    /// with the nested query's connection. MEASURED: the ambient differed from the captured context at 1-2 of a run's
    /// remote calls, and using it failed in <c>fs_create_dir</c> ("Attempted to dereference unique_ptr that is
    /// NULL!") and then ended the process (0xC0000005).</remarks>
    private DuckDbTableFileSystem Remote()
    {
        if (opener == 0)
        {
            throw new InvalidOperationException(
                $"{IvmDeltaFunction.FunctionName}: state '{root}' is remote, and this call has no client context to "
                + "reach it with.");
        }

        AmbientOpener.Current = opener;
        return new DuckDbTableFileSystem(0, root);
    }

    public override string LocalRunDirectory(long run) => Path.Combine(cache, RunName(run));

    public override async ValueTask<string?> FetchAsync(long run, CancellationToken ct)
    {
        var local = LocalRunDirectory(run);
        if (await Snapshot.ExistsAsync(local, ct).ConfigureAwait(false))
        {
            _fetchedFromCache = true;
            return local;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return await FetchRemoteAsync(run, local, ct).ConfigureAwait(false);
        }
        finally
        {
            _fetchMs = watch.ElapsedMilliseconds;
        }
    }

    private async ValueTask<string?> FetchRemoteAsync(long run, string local, CancellationToken ct)
    {
        var fs = Remote();
        var prefix = RunName(run) + "/";
        var files = new List<string>();
        await foreach (var entry in fs.ListAsync(prefix, ct).ConfigureAwait(false))
        {
            // The listing is recursive and matches by prefix, so make sure the entry is inside this run's directory.
            if (entry.Path.StartsWith(prefix, StringComparison.Ordinal) && entry.Path.Length > prefix.Length)
            {
                files.Add(entry.Path);
            }
        }

        // The pointer is written last: without it the run was never published completely.
        if (!files.Contains(prefix + Pointer, StringComparer.Ordinal))
        {
            return null;
        }

        Directory.CreateDirectory(cache);
        var temp = local + ".fetch-" + Guid.NewGuid().ToString("N");
        try
        {
            await System.Threading.Tasks.Parallel.ForEachAsync(
                files, new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct },
                async (path, token) =>
                {
                    var bytes = await DownloadAsync(fs, path, Path.Combine(temp, path[prefix.Length..]), token)
                        .ConfigureAwait(false);
                    Interlocked.Increment(ref _fetchedFiles);
                    Interlocked.Add(ref _fetchedBytes, bytes);
                }).ConfigureAwait(false);
            try
            {
                Directory.Move(temp, local);
            }
            catch (IOException) when (Directory.Exists(local))
            {
                // Another process fetched the same run at the same time; its copy is the same bytes.
                TryDelete(temp);
            }
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        return await Snapshot.ExistsAsync(local, ct).ConfigureAwait(false) ? local : null;
    }

    private static async ValueTask<long> DownloadAsync(DuckDbTableFileSystem fs, string path, string localPath,
                                                       CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        await using var source = await fs.OpenReadAsync(path, ct).ConfigureAwait(false);
        var length = await source.GetLengthAsync(ct).ConfigureAwait(false);
        await using var target = new FileStream(localPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                                bufferSize: 1, useAsync: true);
        for (long offset = 0; offset < length; offset += Chunk)
        {
            var n = Math.Min(Chunk, length - offset);
            using var part = await source.ReadAsync(new EngineeredWood.IO.FileRange(offset, n), ct)
                .ConfigureAwait(false);
            if (part.Memory.Length < n)
            {
                throw new IOException(
                    $"{IvmDeltaFunction.FunctionName}: '{path}' ended at {offset + part.Memory.Length} bytes, "
                    + $"its length is {length}.");
            }

            await target.WriteAsync(part.Memory[..(int)n], ct).ConfigureAwait(false);
        }

        return length;
    }

    public override async ValueTask PublishAsync(long run, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await PublishRemoteAsync(run, ct).ConfigureAwait(false);
        }
        finally
        {
            _publishMs = watch.ElapsedMilliseconds;
        }
    }

    private async ValueTask PublishRemoteAsync(long run, CancellationToken ct)
    {
        var local = LocalRunDirectory(run);
        var prefix = RunName(run) + "/";
        var files = Directory.EnumerateFiles(local, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(local, f).Replace('\\', '/'))
            .ToList();
        if (!files.Contains(Pointer, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"{IvmDeltaFunction.FunctionName}: run {run}: dbsp-net wrote no {Pointer} in '{local}'.");
        }

        var fs = Remote();
        await System.Threading.Tasks.Parallel.ForEachAsync(
            files.Where(f => f != Pointer),
            new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct },
            async (file, token) => await UploadAsync(fs, Path.Combine(local, file), prefix + file, token)
                .ConfigureAwait(false)).ConfigureAwait(false);

        // The pointer last: a reader takes a run directory as complete only once it names a snapshot.
        await UploadAsync(fs, Path.Combine(local, Pointer), prefix + Pointer, ct).ConfigureAwait(false);
    }

    private async ValueTask UploadAsync(DuckDbTableFileSystem fs, string localPath, string path, CancellationToken ct)
    {
        await using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                                bufferSize: 1, useAsync: true);
        await using var target = await fs.CreateAsync(path, overwrite: true, ct).ConfigureAwait(false);
        var buffer = new byte[(int)Math.Min(Chunk, Math.Max(1, source.Length))];
        int n;
        while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }

        // A sequential file is published by CompleteAsync; disposed without it, the write is abandoned.
        await target.CompleteAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref _publishedFiles);
        Interlocked.Add(ref _publishedBytes, source.Length);
    }

    public override void DeleteOlderThan(long? committed)
    {
        if (committed is not long c)
        {
            return;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        DeleteLocalOlderThan(cache, c);

        var fs = Remote();
        var stale = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var entry in fs.ListAsync(string.Empty).ToBlockingEnumerable())
        {
            var slash = entry.Path.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0 && TryParseRun(entry.Path[..slash], out var id) && id < c)
            {
                (stale.TryGetValue(entry.Path[..slash], out var list) ? list : stale[entry.Path[..slash]] = new())
                    .Add(entry.Path);
            }
        }

        foreach (var (dir, files) in stale)
        {
            foreach (var file in files)
            {
                fs.DeleteAsync(file).AsTask().GetAwaiter().GetResult();
            }

            // On an object store the directory was only a key prefix and is gone with its files; on a file system
            // with real directories (ADLS Gen2, OneLake) remove the empty one.
            fs.TryRemoveDirectory(dir);
        }

        _deleteMs = watch.ElapsedMilliseconds;
    }
}
