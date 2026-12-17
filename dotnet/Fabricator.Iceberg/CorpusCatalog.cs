// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EngineeredWood.Iceberg;
using EngineeredWood.Iceberg.Serialization;
using EngineeredWood.IO;
using IcebergSchema = EngineeredWood.Iceberg.Schema;

namespace Fabricator.Iceberg;

/// <summary>
/// <para>A read-only catalog over a local copy of tables other engines wrote (<c>moved_from</c>): every directory
/// under the copy that holds no table is a namespace (a trailing <c>.db</c>, as SQL catalogs name them, is left
/// out of the name), every directory with a <c>metadata/</c> holding <c>*.metadata.json</c> is a table, and its
/// current metadata is the version hint's <c>v&lt;N&gt;.metadata.json</c> when there is one, else the file with the
/// highest leading number (<c>v&lt;N&gt;.</c> or <c>&lt;NNNNN&gt;-&lt;uuid&gt;.</c>).</para>
/// <para>Engineered-wood's own <see cref="FileSystemCatalog"/> cannot serve these: it knows a namespace by a
/// <c>.namespace-properties.json</c> file, which Iceberg Java's Hadoop catalog does not write, and only
/// <c>v&lt;N&gt;.metadata.json</c> names. Everything past finding the metadata (planning, reading) is
/// engineered-wood's.</para>
/// </summary>
internal sealed class CorpusCatalog : ICatalog
{
    private static readonly Regex LeadingNumber = new(@"^v?(\d+)[.-]", RegexOptions.CultureInvariant);

    private readonly string _copy;
    private readonly string _recorded;
    private readonly StorageResolver _resolver;
    private readonly Dictionary<string, string> _namespaces = new(StringComparer.Ordinal); // name -> directory
    private readonly Dictionary<string, List<string>> _tables = new(StringComparer.Ordinal); // name -> tables

    public CorpusCatalog(string copy, string recorded, StorageResolver resolver)
    {
        _copy = Path.GetFullPath(copy);
        _recorded = recorded.TrimEnd('/');
        _resolver = resolver;
        if (!Directory.Exists(_copy))
        {
            throw new ArgumentException(
                $"ewiceberg: moved_from needs a local copy of the warehouse at the ATTACH path, and '{copy}' is not a directory");
        }
        foreach (var dir in Directory.EnumerateDirectories(_copy).OrderBy(d => d, StringComparer.Ordinal))
        {
            if (IsTable(dir))
            {
                continue;
            }
            string dirName = Path.GetFileName(dir);
            string ns = dirName.EndsWith(".db", StringComparison.Ordinal) ? dirName[..^3] : dirName;
            _namespaces[ns] = dirName;
            _tables[ns] = Directory.EnumerateDirectories(dir).Where(IsTable).Select(d => Path.GetFileName(d))
                                   .OrderBy(n => n, StringComparer.Ordinal).ToList();
        }
    }

    private static bool IsTable(string dir)
    {
        string meta = Path.Combine(dir, "metadata");
        return Directory.Exists(meta) && Directory.EnumerateFiles(meta, "*.metadata.json").Any();
    }

    private static string Key(Namespace ns) => string.Join(".", ns.Levels);

    public Task<IReadOnlyList<Namespace>> ListNamespacesAsync(Namespace? parent = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Namespace>>(parent is null || parent.Levels.Count == 0
            ? _namespaces.Keys.Select(n => new Namespace(new[] { n })).ToList()
            : new List<Namespace>());

    public Task<bool> NamespaceExistsAsync(Namespace ns, CancellationToken ct = default) =>
        Task.FromResult(_namespaces.ContainsKey(Key(ns)));

    public Task<IReadOnlyDictionary<string, string>> GetNamespacePropertiesAsync(Namespace ns, CancellationToken ct = default) =>
        _namespaces.ContainsKey(Key(ns))
            ? Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>())
            : throw new NoSuchNamespaceException(ns);

    public Task<IReadOnlyList<TableIdentifier>> ListTablesAsync(Namespace ns, CancellationToken ct = default) =>
        _tables.TryGetValue(Key(ns), out var tables)
            ? Task.FromResult<IReadOnlyList<TableIdentifier>>(tables.Select(t => new TableIdentifier(ns, t)).ToList())
            : throw new NoSuchNamespaceException(ns);

    public Task<bool> TableExistsAsync(TableIdentifier identifier, CancellationToken ct = default) =>
        Task.FromResult(_tables.TryGetValue(Key(identifier.Namespace), out var tables) && tables.Contains(identifier.Name));

    public async Task<Table> LoadTableAsync(TableIdentifier identifier, CancellationToken ct = default)
    {
        if (!await TableExistsAsync(identifier, ct).ConfigureAwait(false))
        {
            throw new NoSuchTableException(identifier);
        }
        string relativeDir = _namespaces[Key(identifier.Namespace)] + "/" + identifier.Name + "/metadata";
        string metaDir = Path.Combine(_copy, relativeDir);
        string file = CurrentMetadataFile(metaDir);
        string text = await File.ReadAllTextAsync(Path.Combine(metaDir, file), ct).ConfigureAwait(false);
        var metadata = IcebergJsonSerializer.Deserialize<TableMetadata>(text);
        return new Table(identifier, metadata, _recorded + "/" + relativeDir + "/" + file, _resolver);
    }

    private static string CurrentMetadataFile(string metaDir)
    {
        string hint = Path.Combine(metaDir, "version-hint.text");
        if (File.Exists(hint))
        {
            string named = "v" + File.ReadAllText(hint).Trim() + ".metadata.json";
            if (File.Exists(Path.Combine(metaDir, named)))
            {
                return named;
            }
        }
        return Directory.EnumerateFiles(metaDir, "*.metadata.json").Select(f => Path.GetFileName(f))
                        .Select(n => (Name: n, Match: LeadingNumber.Match(n)))
                        .Where(x => x.Match.Success)
                        .OrderByDescending(x => long.Parse(x.Match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
                        .Select(x => x.Name).First();
    }

    private static NotSupportedException ReadOnly() =>
        new("ewiceberg: a moved_from catalog is a read-only copy of tables other engines wrote");

    public Task CreateNamespaceAsync(Namespace ns, IReadOnlyDictionary<string, string>? properties = null,
                                     CancellationToken ct = default) =>
        throw ReadOnly();

    public Task UpdateNamespacePropertiesAsync(Namespace ns, IReadOnlyList<string>? removals = null,
                                               IReadOnlyDictionary<string, string>? updates = null,
                                               CancellationToken ct = default) =>
        throw ReadOnly();

    public Task DropNamespaceAsync(Namespace ns, CancellationToken ct = default) => throw ReadOnly();

    public Task<Table> CreateTableAsync(TableIdentifier identifier, IcebergSchema schema, PartitionSpec? spec = null,
                                        SortOrder? sortOrder = null, string? location = null,
                                        IReadOnlyDictionary<string, string>? properties = null,
                                        CancellationToken ct = default) =>
        throw ReadOnly();

    public Task DropTableAsync(TableIdentifier identifier, bool purge = false, CancellationToken ct = default) =>
        throw ReadOnly();

    public Task RenameTableAsync(TableIdentifier from, TableIdentifier to, CancellationToken ct = default) =>
        throw ReadOnly();

    public Task<Table> CommitTableAsync(Table baseTable, TableMetadata newMetadata, CancellationToken ct = default) =>
        throw ReadOnly();

    public Task<Table> CommitTableAsync(Table baseTable, TableMetadata newMetadata,
                                        IReadOnlyList<TableRequirement> requirements, CancellationToken ct = default) =>
        throw ReadOnly();
}
