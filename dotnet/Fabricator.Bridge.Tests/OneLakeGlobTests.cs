// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Fabricator.Bridge;

namespace Fabricator.Bridge.Tests;

/// <summary>
/// The onelake:// glob for patterns with more than one '*': DuckDB's semantics, and a walk that lists one level per
/// wildcard segment. The walk is checked against a brute-force match over every file of an in-memory tree.
/// </summary>
public class OneLakeGlobTests
{
    // A warehouse-like item: two schemas, three tables, logs with a checkpoint subfolder, data files in deep folders.
    private static readonly string[] Tree =
    {
        "item/Tables/dbo/Date/_delta_log/00000000000000000000.json",
        "item/Tables/dbo/Date/_delta_log/00000000000000000001.json",
        "item/Tables/dbo/Date/_delta_log/_last_checkpoint",
        "item/Tables/dbo/Date/_delta_log/_staged_commits/00000000000000000002.uuid.json",
        "item/Tables/dbo/Date/meta-1/0/17/part-a.parquet",
        "item/Tables/dbo/Sales/_delta_log/00000000000000000000.json",
        "item/Tables/dbo/Sales/part-b.parquet",
        "item/Tables/stage/Load/_delta_log/00000000000000000000.json",
        "item/Tables/stage/Load/p=1/part-c.parquet",
        "item/Tables/stage/notes.txt",
        "item/Files/x.json",
    };

    [Theory]
    [InlineData("item/Tables/dbo/Date/_delta_log/00.json", false)] // literal: the zero-IO echo, unchanged
    [InlineData("item/Tables/dbo/Date/_delta_log/*.json", false)]  // one '*': the old listing, unchanged
    [InlineData("item/Tables/*/Date/_delta_log/x.json", false)]    // one '*' mid-path: old listing, unchanged
    [InlineData("item/Tables/*/*/_delta_log/*.json", true)]
    [InlineData("item/Tables/dbo/Date/_delta_log/**", true)]
    [InlineData("item/Tables/dbo/Date/_delta_log/0000**", true)]
    public void OnlyPatternsWithTwoStarsAreWalked(string pattern, bool walked) =>
        Assert.Equal(walked, OneLakeGlob.NeedsWalk(pattern));

    [Theory]
    // '**' at the end: every file below, at any depth, the directory's own files included; never the directory.
    [InlineData("t/_delta_log/**", "t/_delta_log/0.json", true)]
    [InlineData("t/_delta_log/**", "t/_delta_log/_staged_commits/1.json", true)]
    [InlineData("t/_delta_log/**", "t/_delta_log", false)]
    [InlineData("t/_delta_log/**", "t/part.parquet", false)]
    // 'pre**' inside a segment is two '*': one segment only (DuckDB's, measured for its local glob).
    [InlineData("t/_delta_log/0000**", "t/_delta_log/0000123.json", true)]
    [InlineData("t/_delta_log/0000**", "t/_delta_log/0000/x.json", false)]
    // '*' never crosses '/'.
    [InlineData("Tables/*/*/_delta_log/*.json", "Tables/dbo/Date/_delta_log/00.json", true)]
    [InlineData("Tables/*/*/_delta_log/*.json", "Tables/Date/_delta_log/00.json", false)]
    [InlineData("Tables/*/*/_delta_log/*.json", "Tables/dbo/Date/_delta_log/sub/00.json", false)]
    // '**' in the middle: zero or more directories.
    [InlineData("a/**/x.json", "a/x.json", true)]
    [InlineData("a/**/x.json", "a/b/c/x.json", true)]
    [InlineData("a/**/x.json", "a/b/y.json", false)]
    // Everything else is literal: '.', '[', '?' match only themselves.
    [InlineData("a.b/*/[1]/*?.json", "a.b/x/[1]/y?.json", true)]
    [InlineData("a.b/*/[1]/*?.json", "aXb/x/[1]/y?.json", false)]
    [InlineData("a.b/*/[1]/*?.json", "a.b/x/1/y?.json", false)]
    [InlineData("a.b/*/[1]/*?.json", "a.b/x/[1]/yz.json", false)]
    public void FollowsDuckDbSemantics(string pattern, string path, bool matches) =>
        Assert.Equal(matches, OneLakeGlob.ToRegex(pattern).IsMatch(path));

    [Theory]
    [InlineData("item/Tables/*/*/_delta_log/*.json")]
    [InlineData("item/Tables/*/_delta_log/*.json")]
    [InlineData("item/Tables/dbo/Date/_delta_log/**")]
    [InlineData("item/Tables/dbo/Date/**")]
    [InlineData("item/Tables/dbo/Date/_delta_log/0000**")]
    [InlineData("item/Tables/**/*.parquet")]
    [InlineData("item/**")]
    [InlineData("item/Tables/*/*/**/*.json")]
    [InlineData("item/Tables/nope/*/_delta_log/*.json")]
    [InlineData("other/*/*")]
    public async Task WalkFindsExactlyWhatTheRegexMatches(string pattern)
    {
        var lister = new MemoryLister(Tree);
        var walked = (await OneLakeGlob.WalkAsync<string>(pattern, lister.ListAsync)).Select(e => e.Name).ToList();
        var regex = OneLakeGlob.ToRegex(pattern);
        var expected = Tree.Where(p => regex.IsMatch(p)).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, walked);
    }

    [Fact]
    public async Task DiscoveryListsOneLevelPerWildcardNeverRecursively()
    {
        var lister = new MemoryLister(Tree);
        var found = await OneLakeGlob.WalkAsync<string>("item/Tables/*/*/_delta_log/*.json", lister.ListAsync);
        Assert.Equal(4, found.Count); // three tables' commits, not the staged commit, not _last_checkpoint
        // Tables, the two schemas, the three logs. A table folder itself is never listed (`_delta_log` is a
        // literal segment), and stage/notes.txt is a file, so it is not entered.
        Assert.Equal(1 + 2 + 3, lister.Calls.Count);
        Assert.DoesNotContain(lister.Calls, c => c.Recursive);
        Assert.DoesNotContain(lister.Calls, c => c.Dir.EndsWith("/Sales", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DoubleStarListsRecursivelyOnlyBelowWhatItReached()
    {
        var lister = new MemoryLister(Tree);
        var found = await OneLakeGlob.WalkAsync<string>("item/Tables/dbo/Date/_delta_log/**", lister.ListAsync);
        Assert.Equal(4, found.Count);
        var call = Assert.Single(lister.Calls);
        Assert.Equal(("item/Tables/dbo/Date/_delta_log", true), (call.Dir, call.Recursive));
    }

    [Fact]
    public async Task AWildcardSegmentEntersOnlyTheDirectoriesItMatches()
    {
        // The full-pattern match at the end would drop stage/Load's files anyway, so only the listings show
        // whether a directory the segment cannot match was walked into.
        var lister = new MemoryLister(Tree);
        var found = await OneLakeGlob.WalkAsync<string>("item/Tables/d*/*/_delta_log/*.json", lister.ListAsync);
        Assert.Equal(3, found.Count);
        Assert.Equal(
            new[] { "item/Tables", "item/Tables/dbo", "item/Tables/dbo/Date/_delta_log", "item/Tables/dbo/Sales/_delta_log" },
            lister.Calls.Select(c => c.Dir).OrderBy(d => d, StringComparer.Ordinal));
    }

    [Fact]
    public async Task AMissingPrefixIsEmptyNotAnError()
    {
        var lister = new MemoryLister(Tree);
        Assert.Empty(await OneLakeGlob.WalkAsync<string>("item/Tables/none/*/_delta_log/**", lister.ListAsync));
    }

    /// <summary>A directory lister over a list of file paths, like DFS GetPaths: directories are implied by the
    /// files below them, a missing directory lists empty, and every call is recorded.</summary>
    private sealed class MemoryLister
    {
        private readonly string[] _files;
        public List<(string Dir, bool Recursive)> Calls { get; } = new();

        public MemoryLister(string[] files) => _files = files;

        public Task<IReadOnlyList<OneLakeGlob.Entry<string>>> ListAsync(string dir, bool recursive)
        {
            lock (Calls)
            {
                Calls.Add((dir, recursive));
            }
            string prefix = dir.Length == 0 ? string.Empty : dir + "/";
            var entries = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var f in _files.Where(f => f.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var rest = f.Substring(prefix.Length).Split('/');
                for (int depth = 1; depth <= rest.Length; depth++)
                {
                    bool isFile = depth == rest.Length;
                    if (!recursive && depth > 1)
                    {
                        break;
                    }
                    entries[prefix + string.Join("/", rest.Take(depth))] = !isFile;
                }
            }
            IReadOnlyList<OneLakeGlob.Entry<string>> list =
                entries.Select(e => new OneLakeGlob.Entry<string>(e.Key, e.Value, e.Key)).ToList();
            return Task.FromResult(list);
        }
    }
}
