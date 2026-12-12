// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Fabricator.Bridge;

/// <summary>
/// Glob patterns with more than one <c>*</c> for the <c>onelake://</c> file system, walked segment by segment over
/// a directory lister. BCL only, so the walk can be tested against a file tree in memory.
/// </summary>
/// <remarks>
/// <para>The semantics are DuckDB's: <c>*</c> matches within one path segment and never crosses <c>/</c>; a segment
/// that is exactly <c>**</c> matches zero or more directories (at the end of a pattern: every file below, at any
/// depth, the directory's own files included); <c>**</c> inside a longer segment (<c>pre**</c>) is just two
/// <c>*</c>. Only files are returned. <c>?</c> and <c>[</c> stay literal, as they always were here: a file name
/// with brackets must not turn into a pattern.</para>
/// <para>Why it exists: <see cref="OneLakeForwardFs"/> served one <c>*</c> only, so every pattern with two —
/// table discovery's <c>&lt;root&gt;/*/*/_delta_log/*.json</c> and the Delta log listing's
/// <c>&lt;root&gt;/_delta_log/**</c> — came back EMPTY (the second <c>*</c> was compared literally). A Delta catalog
/// on an <c>onelake://</c> root therefore found no tables, which is the one route to a Fabric item that is not a
/// lakehouse (a warehouse, a mirrored database), since an <c>abfss://</c> OneLake root is resolved through the
/// lakehouse API.</para>
/// <para>The walk lists ONE level per wildcard segment, so table discovery costs one listing per schema and per
/// table rather than a recursive listing of every data file under <c>Tables/</c>. Only a <c>**</c> segment lists
/// recursively, below the directories the segments before it reached.</para>
/// </remarks>
internal static class OneLakeGlob
{
    /// <summary>A listed path: its full name in the file system (<c>/</c>-separated, no scheme or file system),
    /// whether it is a directory, and the lister's own item.</summary>
    internal readonly record struct Entry<T>(string Name, bool IsDirectory, T Item);

    /// <summary>True when <paramref name="path"/> has more than one <c>*</c> — the patterns this walk serves.
    /// One <c>*</c> keeps the listing <see cref="OneLakeForwardFs"/> always used; none is a literal path.</summary>
    internal static bool NeedsWalk(string path)
    {
        int first = path.IndexOf('*');
        return first >= 0 && path.IndexOf('*', first + 1) >= 0;
    }

    /// <summary>The whole pattern as an anchored regular expression over a full path.</summary>
    internal static Regex ToRegex(string pattern)
    {
        var segments = pattern.Split('/');
        var sb = new StringBuilder("^");
        for (int i = 0; i < segments.Length; i++)
        {
            bool last = i == segments.Length - 1;
            if (segments[i] == "**")
            {
                // At the end: one or more characters of path, so every file below, at any depth. Inside: zero or
                // more whole directories, then the next segment (the slash before it is already written).
                sb.Append(last ? ".+" : "(?:[^/]+/)*");
                continue;
            }
            sb.Append(SegmentBody(segments[i]));
            if (!last)
            {
                sb.Append('/');
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant);
    }

    /// <summary>One segment (no <c>/</c>) as an anchored regular expression over a single name.</summary>
    internal static Regex SegmentRegex(string segment) =>
        new("^" + SegmentBody(segment) + "$", RegexOptions.CultureInvariant);

    private static string SegmentBody(string segment)
    {
        var sb = new StringBuilder();
        foreach (char c in segment)
        {
            sb.Append(c == '*' ? "[^/]*" : Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }

    /// <summary>
    /// The files matching <paramref name="pattern"/> (a path inside one file system, <c>/</c>-separated), sorted
    /// by name. <paramref name="list"/>(dir, recursive) lists below <c>dir</c> (empty = the file system root) and
    /// returns an empty list for a directory that does not exist.
    /// </summary>
    internal static async Task<List<Entry<T>>> WalkAsync<T>(
        string pattern,
        Func<string, bool, Task<IReadOnlyList<Entry<T>>>> list,
        int parallelism = 8)
    {
        var segments = pattern.Split('/');
        var full = ToRegex(pattern);
        int first = Array.FindIndex(segments, s => s.IndexOf('*') >= 0);
        var results = new Dictionary<string, Entry<T>>(StringComparer.Ordinal);
        if (first < 0)
        {
            return new List<Entry<T>>();
        }
        var frontier = new List<string> { string.Join("/", segments.Take(first)) };
        for (int i = first; i < segments.Length && frontier.Count > 0; i++)
        {
            string segment = segments[i];
            bool last = i == segments.Length - 1;
            if (segment == "**")
            {
                // Everything below the directories reached so far; the regex decides the rest of the pattern.
                foreach (var e in await ListAllAsync(frontier, recursive: true, list, parallelism).ConfigureAwait(false))
                {
                    if (!e.IsDirectory && full.IsMatch(e.Name))
                    {
                        results[e.Name] = e;
                    }
                }
                break;
            }
            if (segment.IndexOf('*') < 0 && !last)
            {
                frontier = frontier.Select(d => Join(d, segment)).ToList();
                continue;
            }
            var match = SegmentRegex(segment);
            var next = new List<string>();
            foreach (var e in await ListAllAsync(frontier, recursive: false, list, parallelism).ConfigureAwait(false))
            {
                if (!match.IsMatch(Leaf(e.Name)))
                {
                    continue;
                }
                if (last)
                {
                    if (!e.IsDirectory && full.IsMatch(e.Name))
                    {
                        results[e.Name] = e;
                    }
                }
                else if (e.IsDirectory)
                {
                    next.Add(e.Name);
                }
            }
            frontier = next;
        }
        return results.Values.OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
    }

    private static async Task<List<Entry<T>>> ListAllAsync<T>(
        List<string> dirs, bool recursive, Func<string, bool, Task<IReadOnlyList<Entry<T>>>> list, int parallelism)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, parallelism));
        var tasks = dirs.Select(async d =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await list(d, recursive).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        var all = new List<Entry<T>>();
        foreach (var batch in await Task.WhenAll(tasks).ConfigureAwait(false))
        {
            all.AddRange(batch);
        }
        return all;
    }

    private static string Join(string dir, string name) => dir.Length == 0 ? name : dir + "/" + name;

    private static string Leaf(string name)
    {
        int slash = name.LastIndexOf('/');
        return slash < 0 ? name : name.Substring(slash + 1);
    }
}
