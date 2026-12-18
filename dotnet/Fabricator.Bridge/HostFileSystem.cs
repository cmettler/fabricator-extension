// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Apache.Arrow;
using Apache.Arrow.C;
using Apache.Arrow.Ipc;

namespace Fabricator.Bridge;

/// <summary>
/// Caches + wraps the host-services callbacks (the reverse direction of the vtable — functions the C++ host
/// provides so the managed side can reach DuckDB's <c>FileSystem</c>, doing secret-backed remote IO via
/// DuckDB with one shared auth config). The host fills <see cref="FabricatorHostServices"/> and passes it to
/// <c>Bootstrap.Initialize</c>. SPIKE foundation for a future C# lakehouse reader.
/// </summary>
internal static unsafe class HostFs
{
    private static FabricatorHostServices _h;
    private static bool _set;

    public static void Set(FabricatorHostServices h)
    {
        _h = h;
        _set = true;
    }

    /// <summary>True once the host registered usable filesystem callbacks.</summary>
    public static bool Available => _set && _h.FsOpenRead != null;

    /// <summary>True once the host registered the host_log callback (DuckDB internal logging forward).</summary>
    public static bool CanLog => _set && _h.HostLog != null;

    /// <summary>True once the host registered the is_interrupted callback (ClientContext interrupt flag).</summary>
    public static bool CanInterrupt => _set && _h.IsInterrupted != null;

    /// <summary>Reads the calling operator's interrupt flag (Ctrl+C / query timeout) via the host
    /// <c>is_interrupted</c> callback. Returns false when unavailable or the opener is null. Polled by
    /// <see cref="InterruptScope"/> to cancel long-running C# I/O. Never throws.</summary>
    public static bool IsInterrupted(nint opener)
    {
        if (!CanInterrupt || opener == 0)
        {
            return false;
        }
        try { return _h.IsInterrupted(opener) != 0; }
        catch { return false; }
    }

    /// <summary>Forwards a log event into DuckDB's internal logging (duckdb_logs). Best-effort — never throws.</summary>
    public static void Log(int level, string category, string message)
    {
        if (!CanLog)
        {
            return;
        }
        var catPtr = Marshal.StringToCoTaskMemUTF8(category);
        var msgPtr = Marshal.StringToCoTaskMemUTF8(message);
        try { _h.HostLog(level, (byte*)catPtr, (byte*)msgPtr); }
        catch { /* logging must never fault the extension */ }
        finally
        {
            Marshal.FreeCoTaskMem(catPtr);
            Marshal.FreeCoTaskMem(msgPtr);
        }
    }

    /// <summary>Opens a file for reading via DuckDB's FileSystem; <paramref name="opener"/> resolves secrets.</summary>
    public static nint OpenRead(nint opener, string path)
    {
        var pathPtr = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            byte* err = null;
            nint file;
            int rc = _h.FsOpenRead(opener, (byte*)pathPtr, &file, &err);
            if (rc == FabricatorStatus.NotFound)
            {
                // Still an IOException for every caller that catches one; the type says which kind.
                var msg = HostError("fs_open_read", err).Message;
                throw new System.IO.FileNotFoundException(msg, path);
            }
            if (rc != 0)
            {
                throw HostError("fs_open_read", err);
            }
            return file;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    public static long Size(nint file)
    {
        byte* err = null;
        long size;
        int rc = _h.FsSize(file, &size, &err);
        if (rc != 0)
        {
            throw HostError("fs_size", err);
        }
        return size;
    }

    public static void Read(nint file, void* buffer, long nrBytes, long location)
    {
        byte* err = null;
        int rc = _h.FsRead(file, buffer, nrBytes, location, &err);
        if (rc != 0)
        {
            throw HostError("fs_read", err);
        }
    }

    public static void Close(nint file)
    {
        if (file != 0 && _h.FsClose != null)
        {
            _h.FsClose(file);
        }
    }

    /// <summary>
    /// Opens, reads and closes <paramref name="path"/> in one call, refusing anything larger than
    /// <paramref name="maxBytes"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ The ceiling is checked against the file's SIZE before a byte is read, so an oversized file costs an
    /// open and a stat rather than the memory. It FAILS rather than truncating: a silent truncation is a wrong
    /// ANSWER, where the refusal only turns an out-of-memory into a sentence naming both sizes.
    /// </remarks>
    public static byte[] ReadAllBytes(nint opener, string path, long maxBytes)
    {
        nint file = OpenRead(opener, path);
        try
        {
            long size = Size(file);
            if (size > maxBytes)
            {
                throw new InvalidOperationException(
                    $"'{path}' is {size} bytes, above the {maxBytes}-byte limit for this read.");
            }
            if (size <= 0)
            {
                return System.Array.Empty<byte>();
            }
            var buffer = new byte[size];
            fixed (byte* p = buffer)
            {
                Read(file, p, size, 0);
            }
            return buffer;
        }
        finally
        {
            Close(file);
        }
    }

    /// <summary>True once the host registered the glob callback (needed for directory listing).</summary>
    public static bool CanGlob => _set && _h.FsGlob != null;

    /// <summary>Globs <paramref name="pattern"/> (DuckDB glob) via DuckDB's FileSystem; returns the raw JSON
    /// array of <c>{"path":..,"size":..}</c> the host produced (caller parses).</summary>
    public static string Glob(nint opener, string pattern)
    {
        var patPtr = Marshal.StringToCoTaskMemUTF8(pattern);
        try
        {
            byte* err = null;
            byte* outJson = null;
            int rc = _h.FsGlob(opener, (byte*)patPtr, &outJson, &err);
            if (rc != 0)
            {
                throw HostError("fs_glob", err);
            }
            var json = Marshal.PtrToStringUTF8((nint)outJson) ?? "[]";
            if (outJson != null && _h.FreeStr != null)
            {
                _h.FreeStr(outJson);
            }
            return json;
        }
        finally
        {
            Marshal.FreeCoTaskMem(patPtr);
        }
    }

    /// <summary>True once the host registered the write callbacks (the Delta write-back foundation).</summary>
    public static bool CanWrite => _set && _h.FsOpenWrite != null;

    /// <summary>Opens <paramref name="path"/> for sequential writing (create-or-truncate). Throws on error.</summary>
    public static nint OpenWrite(nint opener, string path)
    {
        var pathPtr = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            byte* err = null;
            nint file;
            int rc = _h.FsOpenWrite(opener, (byte*)pathPtr, 0, &file, &err);
            if (rc != FabricatorStatus.Ok)
            {
                throw HostError("fs_open_write", err);
            }
            return file;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/> for writing with EXCLUSIVE_CREATE (put-if-absent). Returns true + a write
    /// handle if it created the file; false (no handle) if the file already existed — the commit-conflict signal;
    /// throws on any other error.
    /// </summary>
    public static bool TryOpenWriteExclusive(nint opener, string path, out nint file)
    {
        file = 0;
        var pathPtr = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            byte* err = null;
            nint f;
            int rc = _h.FsOpenWrite(opener, (byte*)pathPtr, 1, &f, &err);
            if (rc == FabricatorStatus.AlreadyExists)
            {
                return false;
            }
            if (rc != FabricatorStatus.Ok)
            {
                throw HostError("fs_open_write(exclusive)", err);
            }
            file = f;
            return true;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    /// <summary>Appends <paramref name="nrBytes"/> from <paramref name="buffer"/> to a write handle (sequential).</summary>
    public static void WriteBytes(nint file, void* buffer, long nrBytes)
    {
        byte* err = null;
        int rc = _h.FsWrite(file, buffer, nrBytes, &err);
        if (rc != FabricatorStatus.Ok)
        {
            throw HostError("fs_write", err);
        }
    }

    /// <summary>Flushes + closes a write handle (surfaces flush errors). Frees the handle.</summary>
    public static void CloseWrite(nint file)
    {
        byte* err = null;
        int rc = _h.FsCloseWrite(file, &err);
        if (rc != FabricatorStatus.Ok)
        {
            throw HostError("fs_close_write", err);
        }
    }

    /// <summary>Removes <paramref name="path"/> (no error if missing).</summary>
    public static void Remove(nint opener, string path)
    {
        var pathPtr = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            byte* err = null;
            int rc = _h.FsRemove(opener, (byte*)pathPtr, &err);
            if (rc != FabricatorStatus.Ok)
            {
                throw HostError("fs_remove", err);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    /// <summary>Creates directory <paramref name="path"/> (idempotent; implicit on object stores).</summary>
    public static void CreateDir(nint opener, string path)
    {
        var pathPtr = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            byte* err = null;
            int rc = _h.FsCreateDir(opener, (byte*)pathPtr, &err);
            if (rc != FabricatorStatus.Ok)
            {
                throw HostError("fs_create_dir", err);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    /// <summary>True once the host registered the recursive directory-delete callback (ABI v49+).</summary>
    public static bool CanRemoveDir => _set && _h.FsRemoveDir != null;

    /// <summary>Removes directory <paramref name="path"/> RECURSIVELY (all files + subdirs; no error if missing).</summary>
    public static void RemoveDir(nint opener, string path)
    {
        var pathPtr = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            byte* err = null;
            int rc = _h.FsRemoveDir(opener, (byte*)pathPtr, &err);
            if (rc != FabricatorStatus.Ok)
            {
                throw HostError("fs_remove_dir", err);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    /// <summary>True once the host registered the directory move/rename callback (ABI v50+).</summary>
    public static bool CanMoveDir => _set && _h.FsMoveDir != null;

    /// <summary>Renames/moves directory <paramref name="src"/> to <paramref name="dest"/>
    /// (FileSystem::MoveFile — atomic on a local filesystem; object stores throw "not implemented").</summary>
    public static void MoveDir(nint opener, string src, string dest)
    {
        var srcPtr = Marshal.StringToCoTaskMemUTF8(src);
        var destPtr = Marshal.StringToCoTaskMemUTF8(dest);
        try
        {
            byte* err = null;
            int rc = _h.FsMoveDir(opener, (byte*)srcPtr, (byte*)destPtr, &err);
            if (rc != FabricatorStatus.Ok)
            {
                throw HostError("fs_move_dir", err);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(srcPtr);
            Marshal.FreeCoTaskMem(destPtr);
        }
    }

    /// <summary>True once the host registered the host_query callback.</summary>
    public static bool CanQuery => _set && _h.HostQuery != null;

    /// <summary>
    /// Opens a host connection that OUTLIVES a single <see cref="Query"/> call (ABI v84). Pass the returned
    /// handle as <c>connection</c> and the statements share one DuckDB Connection — one TEMPORARY catalog,
    /// one set of session settings, one transaction context. Close it with <see cref="CloseConnection"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ The connection is opened on <paramref name="clientContext"/>'s DuckDB instance (ABI v105; 0 = the instance
    /// that loaded fabricator last). Its session, when <paramref name="inheritSession"/>, is applied ONCE, here —
    /// not per query — so a <c>SET</c> performed through the pin sticks for the connection's life.
    /// </remarks>
    public static nint OpenConnection(nint clientContext = 0, bool inheritSession = false)
    {
        // ⚠ A NULL GUARD, NOT A CAPABILITY PROBE — nothing branches on it to choose behaviour, and there
        // is deliberately no public property asking the question (user, 2026-09-03: "we don't need any
        // fallbacks with CanPinConnection"). It cannot fire for our own host: the C++ side refuses a bridge
        // whose declared ABI version differs, so a running bridge implies a host of exactly its version,
        // and RegisterHostQuery patches this pair unconditionally at extension load. It exists so a host
        // that passed a zeroed services block gets a sentence rather than a null-pointer call.
        if (!_set || _h.HostConnectionOpen == null)
        {
            throw new InvalidOperationException(
                "host_connection_open is unavailable (the host did not register it)");
        }
        nint handle = 0;
        byte* err = null;
        int rc;
        using (CallScope.Preserve())
        {
            rc = _h.HostConnectionOpen(clientContext, inheritSession ? 1 : 0, &handle, &err);
        }
        if (rc != 0)
        {
            throw HostError("host_connection_open", err);
        }
        return handle;
    }

    /// <summary>Closes a handle from <see cref="OpenConnection"/>. A no-op for 0.</summary>
    /// <remarks>
    /// ⚠ Safe with result streams still outstanding: each holds its own reference, so the Connection (and
    /// its temporary catalog) dies with the last of them rather than under a live stream.
    /// </remarks>
    public static void CloseConnection(nint connection)
    {
        // ⚠ Only the handle is tested: a non-zero handle can only exist if OpenConnection succeeded, which
        // required the pair to be present. Re-asking would be a probe pretending to be a guard.
        if (connection == 0)
        {
            return;
        }
        // Closing may roll back the connection's open transaction, and a fabricator rollback sets the opener
        // ambient itself (to 0, before its own connection dies): put back what the caller had.
        using (CallScope.Preserve())
        {
            _h.HostConnectionClose(connection);
        }
    }

    /// <summary>
    /// Runs <paramref name="sql"/> on a FRESH host DuckDB connection (its own transaction) and returns the
    /// result as an Arrow stream the caller owns (dispose to release the connection + result). Lets a managed
    /// component reuse the host engine — functions, readers, the catalog — over Arrow. CANCELLABLE (v66):
    /// the fresh connection is invisible to the USER query's Ctrl+C, so the returned stream carries an
    /// InterruptScope on the AMBIENT opener (plus <paramref name="ct"/> if given) that trips
    /// host_query_interrupt — an in-flight Fetch aborts at DuckDB's next check and surfaces as a stream
    /// error. See docs/host-query.md + docs/cancellation.md.
    /// </summary>
    public static IArrowArrayStream Query(string sql,
                                          RecordBatch? parameters = null,
                                          IReadOnlyList<(string Name, IArrowArrayStream Stream)>? inputs = null,
                                          CancellationToken ct = default,
                                          nint clientContext = 0,
                                          bool inheritSession = false,
                                          nint connection = 0,
                                          long batchRows = 0)
    {
        if (!CanQuery)
        {
            throw new InvalidOperationException("host_query is unavailable (the host did not register it)");
        }
        if (sql.Contains('\0'))
        {
            // The text crosses as a C string, which ends at the first NUL: the host would run only what precedes it.
            // A value holding one belongs in `parameters`.
            throw new ArgumentException(
                "fabricator: SQL text for the host contains a NUL character, which cannot cross to DuckDB", nameof(sql));
        }
        int n = inputs?.Count ?? 0;
        var sqlPtr = Marshal.StringToCoTaskMemUTF8(sql);
        var cstream = CArrowArrayStream.Create();
        CArrowArrayStream* paramStream = null;
        byte** namePtrs = null;
        CArrowArrayStream** streamPtrs = null;
        try
        {
            if (parameters != null)
            {
                paramStream = CArrowArrayStream.Create();
                // a 1-row stream the host reads + binds positionally (consumed + released by the host).
                OwnedStreamExport.Export(
                    new InMemoryArrayStream(parameters.Schema, new[] { parameters }), paramStream);
            }

            FabricatorHostInputs hi = default;
            FabricatorHostInputs* hiPtr = null;
            if (n > 0)
            {
                namePtrs = (byte**)Marshal.AllocHGlobal(sizeof(nint) * n);
                streamPtrs = (CArrowArrayStream**)Marshal.AllocHGlobal(sizeof(nint) * n);
                for (int i = 0; i < n; i++)
                {
                    namePtrs[i] = (byte*)Marshal.StringToCoTaskMemUTF8(inputs![i].Name);
                    var s = CArrowArrayStream.Create();
                    OwnedStreamExport.Export(inputs[i].Stream, s); // host consumes + releases it
                    streamPtrs[i] = s;
                }
                hi.Count = n;
                hi.Names = namePtrs;
                hi.Streams = streamPtrs;
                hiPtr = &hi;
            }

            byte* err = null;
            // Request the interrupt handle only when the v66 pair is available (defensive vs an older host).
            bool cancellable = _h.HostQueryInterrupt != null && _h.HostQueryInterruptFree != null;
            void* interruptHandle = null;
            // ⚠ The query may run a NESTED fabricator scan (a catalog table, a provider table function), and that
            // scan's set_active_opener ASSIGNS the three ambients to the nested connection's context and never puts
            // them back. Without the restore the rest of the caller's crossing ran against that context: a later
            // host-FS / HTTP call used it after the nested connection was closed (freed), and a later query with
            // an inherited session copied the NESTED session (MEASURED with plug_host_ambient: 2 where the caller
            // has 1). So every native step of a host query — this call, each batch read, the dispose — puts back
            // what it found, as CallScope does for a crossing.
            int rc;
            using (CallScope.Preserve())
            {
                rc = _h.HostQuery((byte*)sqlPtr, paramStream, hiPtr, clientContext, inheritSession ? 1 : 0, connection, batchRows,
                                  cstream, cancellable ? &interruptHandle : null, &err);
            }
            if (rc != 0)
            {
                throw HostError("host_query", err);
            }
            var imported = CArrowArrayStreamImporter.ImportArrayStream(cstream);
            cstream = null; // ownership transferred to the imported stream (it frees the alloc on dispose)
            if (interruptHandle == null)
            {
                return new AmbientPreservingStream(imported);
            }
            return new AmbientPreservingStream(new InterruptibleQueryStream(imported, (nint)interruptHandle, ct));
        }
        finally
        {
            if (cstream != null)
            {
                CArrowArrayStream.Free(cstream);
            }
            if (paramStream != null)
            {
                // The host's ArrowStreamReader took the stream by value and released its copy (disposing the
                // exporter), so the content is already released — free only OUR allocation (calling release
                // again via CArrowArrayStream.Free would double-free the exporter state -> NRE).
                Marshal.FreeHGlobal((nint)paramStream);
            }
            // Free the marshaling arrays + the input-stream allocations. The host MOVED each input stream into
            // storage it owns (fabricator_host_query.cpp's OwnedArrowInputs) and zeroed our copy, so `release`
            // here is null and Free() is a plain deallocation. ⚠ That move is REQUIRED, not an optimisation:
            // host_query is STREAMING, so the bound views are still unscanned when this runs — leaving them
            // pointed at these allocations was a use-after-free (garbage string offsets / SEGFAULT).
            if (namePtrs != null)
            {
                for (int i = 0; i < n; i++)
                {
                    Marshal.FreeCoTaskMem((nint)namePtrs[i]);
                }
                Marshal.FreeHGlobal((nint)namePtrs);
            }
            if (streamPtrs != null)
            {
                for (int i = 0; i < n; i++)
                {
                    CArrowArrayStream.Free(streamPtrs[i]);
                }
                Marshal.FreeHGlobal((nint)streamPtrs);
            }
            Marshal.FreeCoTaskMem(sqlPtr);
        }
    }

    // ---- HTTP (ABI v76) -----------------------------------------------------------------------------
    // Perform a request through DuckDB's OWN HTTP stack, so it inherits the `TYPE http` secret whose SCOPE
    // matches the URL, plus ca_cert_file / http_proxy* / http_timeout / http_retries. Wrapped by
    // DuckDbHttpHandler as an ordinary .NET HttpMessageHandler. See docs/http-transport.md.

    /// <summary>True once the host registered the http_request callback.</summary>
    public static bool CanHttp => _set && _h.HttpRequest != null;

    // ---- JOIN FILTER LOOKUP (ABI v103) ------------------------------------------------------------------
    // A hash join's runtime filter (DuckDB's prefix-range or bloom filter), registered by the scan under an id that
    // a `lookup` node of the scan's filter tree names. Asked per batch: DuckDB's own lookup answers.

    /// <summary>True once the host registered the join_filter_lookup callback.</summary>
    public static bool CanJoinFilterLookup => _set && _h.JoinFilterLookup != null;

    /// <summary>
    /// Asks join filter <paramref name="id"/> about every key of <paramref name="keys"/>: 1 where the key may have
    /// a partner in the join, 0 where it certainly has none. The keys are handed over as Arrow C data (the host
    /// reads the buffers in place, nothing is serialized). Every row is 1 when the host cannot answer (an id already
    /// removed, a key of another type): a join filter may only ever widen. Thread-safe.
    /// </summary>
    public static byte[] JoinFilterLookup(nint clientContext, ulong id, IArrowArray keys)
    {
        int n = keys.Length;
        var match = new byte[n];
        if (!CanJoinFilterLookup || clientContext == 0 || n == 0)
        {
            System.Array.Fill(match, (byte)1);
            return match;
        }
        var schema = new Schema(new[] { new Field("k", keys.Data.DataType, true) }, null);
        var batch = new RecordBatch(schema, new[] { keys }, n);
        var stream = CArrowArrayStream.Create();
        bool handedOver = false;
        try
        {
            OwnedStreamExport.Export(new BorrowedKeysStream(schema, batch), stream);
            fixed (byte* p = match)
            {
                byte* err = null;
                handedOver = true;
                int rc = _h.JoinFilterLookup(clientContext, id, stream, p, n, &err);
                if (rc != 0)
                {
                    throw HostError("join_filter_lookup", err);
                }
            }
        }
        finally
        {
            // the host MOVES the stream out first thing (our copy's release is null then): free only our allocation.
            // Not handed over (the export failed): release it too.
            if (handedOver)
            {
                Marshal.FreeHGlobal((nint)stream);
            }
            else
            {
                CArrowArrayStream.Free(stream);
            }
        }
        return match;
    }

    /// <summary>One batch the stream does NOT own: the keys belong to the batch being filtered.</summary>
    private sealed class BorrowedKeysStream : IArrowArrayStream
    {
        private RecordBatch? _pending;

        internal BorrowedKeysStream(Schema schema, RecordBatch keys)
        {
            Schema = schema;
            _pending = keys;
        }

        public Schema Schema { get; }

        public System.Threading.Tasks.ValueTask<RecordBatch?> ReadNextRecordBatchAsync(
            CancellationToken cancellationToken = default)
        {
            var next = _pending;
            _pending = null;
            // A retained view, because the exporter disposes what it is given (arrow-dotnet #483) and these keys
            // are engineered-wood's, read again once the lookup returns. See BorrowedBatch.
            return new System.Threading.Tasks.ValueTask<RecordBatch?>(next is null ? null : BorrowedBatch.View(next));
        }

        public void Dispose() => _pending = null;
    }

    /// <summary>
    /// Performs one HTTP request through the host. BLOCKS — DuckDB's HTTP layer is synchronous, so the
    /// caller decides which thread pays (<see cref="DuckDbHttpHandler"/> puts it on the pool). Returns the
    /// response envelope JSON and the body bytes; a transport failure is reported INSIDE the envelope's
    /// "error", not as an exception, so a 404 and a DNS failure stay distinguishable.
    /// </summary>
    public static (string ResponseJson, byte[]? Body) HttpRequest(nint opener, string method, string url,
                                                                  string? headersJson, byte[]? body)
    {
        if (!CanHttp)
        {
            throw new NotSupportedException(
                "host http_request is unavailable (the extension was loaded by a host that predates ABI v76)");
        }
        var methodPtr = Marshal.StringToCoTaskMemUTF8(method);
        var urlPtr = Marshal.StringToCoTaskMemUTF8(url);
        var headersPtr = headersJson is null ? 0 : Marshal.StringToCoTaskMemUTF8(headersJson);
        // Pin rather than copy: the host reads the buffer synchronously and never retains it.
        var handle = body is null || body.Length == 0
            ? default
            : System.Runtime.InteropServices.GCHandle.Alloc(body, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            byte* err = null;
            byte* outJson = null;
            void* outBody = null;
            long outLen = 0;
            void* bodyPtr = handle.IsAllocated ? (void*)handle.AddrOfPinnedObject() : null;
            int rc = _h.HttpRequest(opener, (byte*)methodPtr, (byte*)urlPtr, (byte*)headersPtr, bodyPtr,
                                    body?.LongLength ?? 0, &outJson, &outBody, &outLen, &err);
            if (rc != 0)
            {
                throw HostError("http_request", err);
            }
            var json = Marshal.PtrToStringUTF8((nint)outJson) ?? "{}";
            if (outJson != null && _h.FreeStr != null)
            {
                _h.FreeStr(outJson);
            }
            byte[]? responseBody = null;
            if (outBody != null && outLen > 0)
            {
                responseBody = new byte[outLen];
                Marshal.Copy((nint)outBody, responseBody, 0, checked((int)outLen));
            }
            if (outBody != null && _h.FreeStr != null)
            {
                _h.FreeStr((byte*)outBody); // free_str is plain free(); the body was malloc'd the same way
            }
            return (json, responseBody);
        }
        finally
        {
            if (handle.IsAllocated)
            {
                handle.Free();
            }
            if (headersPtr != 0)
            {
                Marshal.FreeCoTaskMem(headersPtr);
            }
            Marshal.FreeCoTaskMem(urlPtr);
            Marshal.FreeCoTaskMem(methodPtr);
        }
    }

    private static Exception HostError(string op, byte* err)
    {
        var msg = Marshal.PtrToStringUTF8((nint)err) ?? string.Empty;
        if (err != null && _h.FreeStr != null)
        {
            _h.FreeStr(err);
        }
        return new System.IO.IOException($"host {op} failed: {msg}");
    }

    /// <summary>
    /// Decorates a host_query result stream with CANCELLATION (v66): the fresh host connection is invisible
    /// to the user query's own Ctrl+C, so an <see cref="InterruptScope"/> on the AMBIENT opener (captured at
    /// Query() — the operator that initiated the work, set fresh by every write/scan path) trips
    /// <c>host_query_interrupt</c> on interrupt, aborting an in-flight Fetch at DuckDB's next check. Dispose
    /// order matters: the registration is disposed FIRST (waits out an in-flight interrupt callback), the
    /// handle is freed LAST — so the callback can never touch a freed handle.
    /// </summary>
    /// <summary>
    /// A host query's result stream whose batch reads and dispose put the three per-call ambients back as they
    /// found them (see <see cref="Query"/>): the query runs as the stream is READ, so a nested fabricator scan
    /// sets them during a read, not only during the call that started it.
    /// </summary>
    /// <remarks>⚠ Not an <c>async</c> method, deliberately: an async method restores its caller's execution context
    /// on return by itself, so it could neither leak nor restore; the host stream completes synchronously, and a
    /// read that ever did not is waited for here so the restore follows it.</remarks>
    private sealed class AmbientPreservingStream : IArrowArrayStream
    {
        private readonly IArrowArrayStream _inner;

        public AmbientPreservingStream(IArrowArrayStream inner) => _inner = inner;

        public Schema Schema => _inner.Schema;

        public System.Threading.Tasks.ValueTask<RecordBatch?> ReadNextRecordBatchAsync(
            System.Threading.CancellationToken cancellationToken = default)
        {
            using (CallScope.Preserve())
            {
                var read = _inner.ReadNextRecordBatchAsync(cancellationToken);
                var batch = read.IsCompletedSuccessfully ? read.Result : read.AsTask().GetAwaiter().GetResult();
                return new System.Threading.Tasks.ValueTask<RecordBatch?>(batch);
            }
        }

        public void Dispose()
        {
            using (CallScope.Preserve())
            {
                _inner.Dispose();
            }
        }
    }

    private sealed class InterruptibleQueryStream : IArrowArrayStream
    {
        private readonly IArrowArrayStream _inner;
        private readonly nint _handle;
        private readonly InterruptScope _interrupt;
        private System.Threading.CancellationTokenRegistration _reg;
        private int _disposed;

        public InterruptibleQueryStream(IArrowArrayStream inner, nint handle, System.Threading.CancellationToken linked)
        {
            _inner = inner;
            _handle = handle;
            _interrupt = new InterruptScope(AmbientOpener.Current, linked);
            _reg = _interrupt.Token.Register(static state =>
            {
                var self = (InterruptibleQueryStream)state!;
                _h.HostQueryInterrupt((void*)self._handle); // thread-safe; no-op once the query ended
            }, this);
        }

        public Schema Schema => _inner.Schema;

        private bool _done;

        public System.Threading.Tasks.ValueTask<RecordBatch?> ReadNextRecordBatchAsync(
            System.Threading.CancellationToken cancellationToken = default)
        {
            // EOF LATCH: the host stream's get_next is NOT idempotent at end — a second call after the
            // stream reported end re-Fetches the CLOSED StreamQueryResult ("Attempting to execute an
            // unsuccessful or closed pending query result"). The Arrow C stream contract says end is
            // sticky, so latch it here for every consumer (the same read-past-EOF class as the ADOMD
            // reader — see DaxArrowStream's _done). The imported C stream completes synchronously, so
            // the single block below never actually waits (and `await` is unavailable in this unsafe
            // context anyway).
            if (_done)
            {
                return new System.Threading.Tasks.ValueTask<RecordBatch?>((RecordBatch?)null);
            }
            var batch = _inner.ReadNextRecordBatchAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
            if (batch is null)
            {
                _done = true;
            }
            return new System.Threading.Tasks.ValueTask<RecordBatch?>(batch);
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _reg.Dispose();       // waits out an in-flight interrupt callback
            _interrupt.Dispose(); // stops the poller
            _inner.Dispose();     // releases the host stream (connection + result)
            _h.HostQueryInterruptFree((void*)_handle);
        }
    }
}

/// <summary>
/// SPIKE: opens a file via the host FileSystem callbacks and reports its head + tail bytes and size — proving
/// a managed component can do (secret-backed) remote reads through DuckDB's IO. For a Parquet file the head
/// and tail are both <c>PAR1</c>.
/// </summary>
internal static unsafe class HostFileSystemSpike
{
    public static string Run(nint opener, string path)
    {
        if (!HostFs.Available)
        {
            return "host filesystem services unavailable";
        }
        nint file = HostFs.OpenRead(opener, path);
        try
        {
            long size = HostFs.Size(file);
            int headN = (int)Math.Min(4, size);
            int tailN = (int)Math.Min(4, size);
            Span<byte> head = stackalloc byte[4];
            Span<byte> tail = stackalloc byte[4];
            fixed (byte* hp = head)
            {
                HostFs.Read(file, hp, headN, 0);
            }
            fixed (byte* tp = tail)
            {
                HostFs.Read(file, tp, tailN, size - tailN);
            }
            return $"ok size={size} head='{Ascii(head[..headN])}' tail='{Ascii(tail[..tailN])}'";
        }
        finally
        {
            HostFs.Close(file);
        }
    }

    private static string Ascii(ReadOnlySpan<byte> bytes)
    {
        var sb = new System.Text.StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            sb.Append(b >= 32 && b < 127 ? (char)b : '.');
        }
        return sb.ToString();
    }
}
