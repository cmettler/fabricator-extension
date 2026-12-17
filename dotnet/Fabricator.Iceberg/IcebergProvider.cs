// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using EngineeredWood.Iceberg;
using EngineeredWood.Iceberg.Rest;
using EngineeredWood.IO;
using Fabricator.Bridge;
using Microsoft.Extensions.Logging;
using ArrowSchema = Apache.Arrow.Schema;
using Array = System.Array;
using StringType = Apache.Arrow.Types.StringType;

namespace Fabricator.Iceberg;

/// <summary>
/// <para>EXPERIMENT (docs/iceberg-provider.md §0): an Iceberg catalog that does everything through engineered-wood,
/// reads included, so that its answers can be compared with DuckDB's own iceberg extension on the same tables. Users
/// get Iceberg from DuckDB's extension; this exists to find engineered-wood's defects.</para>
/// <para><c>ATTACH '&lt;warehouse&gt;' AS c (TYPE fabricator, PROVIDER 'ewiceberg', ...)</c>:</para>
/// <list type="bullet">
/// <item>with <c>endpoint '&lt;REST catalog URI&gt;'</c>: a REST catalog; the ATTACH path is the warehouse it is
/// asked for. <c>authorization_type 'sigv4'</c> signs with the keys of the s3 secret the ATTACH names
/// (<c>SECRET</c>), <c>sigv4_region</c> (default the secret's region, else us-east-1) and <c>sigv4_service</c>
/// (default s3). <c>tls_verify false</c> accepts a self-signed certificate (the test rig).</item>
/// <item>without it: a file-system (Hadoop layout) catalog rooted at the ATTACH path.</item>
/// <item><c>moved_from '&lt;location&gt;'</c> instead: a read-only catalog over a local copy, at the ATTACH path, of a
/// warehouse other engines wrote under <c>&lt;location&gt;</c> (like DuckDB's <c>allow_moved_paths</c>): every
/// absolute location in the tables' metadata under it is read from the copy (<see cref="CorpusCatalog"/>). For
/// engineered-wood's corpora of tables written by Spark, iceberg-rust and iceberg-go.</item>
/// </list>
/// <para>Data and metadata files are read through DuckDB's own file system, so DuckDB's secrets apply.
/// Read-only in this slice.</para>
/// </summary>
public sealed class IcebergProvider : IProvider
{
    public string Name => "ewiceberg";

    // The named secret's fields ride the connection string (the markers the Delta provider uses): an s3 secret for
    // SigV4 and the guarded commit (FileSystemFor); an azure secret for an Entra token on the REST catalog (Fabric's
    // OneLake Iceberg catalog) and for the direct ADLS Gen2 file system on abfss://.
    public string BuildConnectionString(string secretType, IReadOnlyDictionary<string, string> fields,
                                        string baseConnString) =>
        secretType.Equals("s3", StringComparison.OrdinalIgnoreCase)
            ? S3CommitCredential.AppendMarker(baseConnString, fields)
            : secretType.Equals("azure", StringComparison.OrdinalIgnoreCase)
                ? FabricLakehouse.AppendCredMarker(baseConnString, fields)
                : baseConnString;

    public IProviderCatalog OpenCatalog(string connectionString, string optionsJson) =>
        new IcebergCatalog(connectionString, optionsJson);
}

internal sealed class IcebergCatalog : IProviderCatalog
{
    private static readonly Microsoft.Extensions.Logging.ILogger Log = FabricatorLog.CreateLogger("Fabricator.Iceberg");

    private readonly ICatalog _catalog;
    private readonly StorageResolver _resolver = new();
    private readonly HashSet<string> _registered = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly string _warehouse;
    private readonly string _kind;
    private readonly HttpMessageHandler? _handler;
    private readonly string? _movedFrom;
    // The s3 secret the ATTACH names: its keys sign SigV4, and they make the file system's commit primitive a real
    // put-if-absent (S3CommitFileSystem), which the file-system catalog's commits stand on.
    private readonly S3CommitCredential? _s3Credential;
    // The azure secret the ATTACH names: the REST catalog's bearer token (AzureBearerHandler) and the abfss:// file
    // system (AdlsGen2TableFileSystem, through FileSystemFor), as the Delta provider uses it.
    private readonly AdlsCredential? _adlsCredential;

    public IcebergCatalog(string connectionString, string? optionsJson)
    {
        var (withoutAzure, _, adls) = FabricLakehouse.Extract(connectionString);
        var (warehouse, credential) = S3CommitCredential.Extract(withoutAzure);
        _warehouse = warehouse.Trim();
        _s3Credential = credential;
        _adlsCredential = adls;
        var options = ReadOptions(optionsJson);
        string? endpoint = Get(options, "endpoint");
        if (endpoint is not null)
        {
            _kind = "rest";
            HttpMessageHandler handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = Bool(options, "tls_verify", true)
                    ? null
                    : HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
            };
            // the default: an Entra token when the ATTACH names an azure secret, else none
            string auth = Get(options, "authorization_type") ?? (adls?.Token is not null ? "azure" : "none");
            if (auth.Equals("azure", StringComparison.OrdinalIgnoreCase))
            {
                if (adls?.Token is not { } token)
                {
                    throw new ArgumentException(
                        "ewiceberg: authorization_type 'azure' needs an azure secret with an Entra identity (ATTACH ... SECRET <name>)");
                }
                handler = new AzureBearerHandler(handler, token,
                                                 Get(options, "oauth2_scope") ?? "https://storage.azure.com/.default");
            }
            else if (auth.Equals("sigv4", StringComparison.OrdinalIgnoreCase))
            {
                if (credential?.KeyId is null || credential.Secret is null)
                {
                    throw new ArgumentException(
                        "ewiceberg: authorization_type 'sigv4' needs an s3 secret with KEY_ID and SECRET (ATTACH ... SECRET <name>)");
                }
                handler = new SigV4Handler(handler, credential.KeyId, credential.Secret, credential.SessionToken,
                                           Get(options, "sigv4_region") ?? credential.Region ?? "us-east-1",
                                           Get(options, "sigv4_service") ?? "s3");
            }
            else if (!auth.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"ewiceberg: authorization_type must be 'none', 'sigv4' or 'azure', not '{auth}'");
            }
            _handler = handler;
            if (endpoint.Contains("onelake", StringComparison.OrdinalIgnoreCase) && _warehouse.Contains('/'))
            {
                _oneLakeWorkspaces.Add(_warehouse.Substring(0, _warehouse.IndexOf('/')));
            }
            _catalog = RestCatalog.ConnectAsync(new RestCatalogOptions
            {
                Uri = new Uri(endpoint.EndsWith("/", StringComparison.Ordinal) ? endpoint : endpoint + "/"),
                Warehouse = _warehouse.Length == 0 ? null : _warehouse,
                StorageResolver = _resolver,
                HttpMessageHandler = handler,
            }).GetAwaiter().GetResult();
        }
        else
        {
            _kind = "filesystem";
            if (_warehouse.Length == 0)
            {
                throw new ArgumentException("ewiceberg: the ATTACH path is the warehouse location of a file-system catalog");
            }
            string? movedFrom = Get(options, "moved_from");
            if (movedFrom is not null)
            {
                // One registration relocates every absolute location under the recorded warehouse onto the copy.
                _movedFrom = movedFrom.TrimEnd('/');
                _resolver.Register(StorageLocation.Parse(_movedFrom),
                                   TableFileSystems.Create(AmbientOpener.Current, _warehouse, outlivesThisCall: true));
                _catalog = new CorpusCatalog(_warehouse, _movedFrom, _resolver);
            }
            else
            {
                Register(_warehouse);
                _catalog = new FileSystemCatalog(_resolver, StorageLocation.Parse(_warehouse));
                WarnIfUnguardedCommit(Get(options, "access_mode"));
            }
        }
    }

    /// <summary>
    /// Makes the files under <paramref name="location"/> reachable: registers DuckDB's file system at the location's
    /// root (<c>scheme://bucket</c>, or the location itself for a local path). Registered once per root.
    /// </summary>
    internal StorageResolver Register(string location)
    {
        // Under the relocated warehouse: already reachable, and a longer prefix registered here would win over it.
        if (_movedFrom is not null && location.StartsWith(_movedFrom, StringComparison.Ordinal))
        {
            return _resolver;
        }
        string root = Root(location);
        lock (_gate)
        {
            if (OneLakeRoot(root) is { } onelake)
            {
                // ⚠ OneLake names ONE table's files in two forms: by workspace and item NAME
                // (abfss://Test@onelake.../LH.Lakehouse/...) and by GUID (abfss://<guid>@onelake.../<guid>/...), over
                // abfs:// and abfss://, and which form a load response uses varies (measured 2026-12-05: a table
                // written in one session listed its location by name; in the next its location and manifest list by
                // GUID while the manifests inside still named the files by name). OneLake's DFS endpoint serves every
                // form, so each workspace this catalog has seen on a host is registered under every spelling it has
                // seen: a file named in a form no metadata field names is still reachable. (One registration covers
                // abfs:// and abfss://: engineered-wood's StorageLocation makes them one Azure location.)
                _oneLakeWorkspaces.Add(onelake.Workspace);
                foreach (var workspace in _oneLakeWorkspaces)
                {
                    RegisterRoot($"abfss://{workspace}@{onelake.Host}");
                }
            }
            else
            {
                RegisterRoot(root);
            }
        }
        return _resolver;
    }

    // Under _gate.
    private void RegisterRoot(string root)
    {
        // abfs:// and abfss:// name one Azure location for engineered-wood: one registration, under abfss://
        if (root.StartsWith("abfs://", StringComparison.OrdinalIgnoreCase))
        {
            root = "abfss://" + root.Substring("abfs://".Length);
        }
        if (_registered.Add(root))
        {
            // outlivesThisCall: the scan reads lazily, on DuckDB's threads; the host sets the scan's own context
            // before every pull, and the file system takes it from there (AmbientOpener), never from a capture.
            _resolver.Register(root, FileSystemFor(root));
        }
    }

    // The workspaces (container names: a workspace's NAME or GUID) seen per OneLake host.
    private readonly HashSet<string> _oneLakeWorkspaces = new(StringComparer.Ordinal);

    // abfs[s]://<workspace>@<...onelake...fabric.microsoft.com>: the workspace and the host, else null.
    private static (string Workspace, string Host)? OneLakeRoot(string root)
    {
        int scheme = root.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0 || !root.StartsWith("abfs", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        string authority = root.Substring(scheme + 3);
        int at = authority.IndexOf('@');
        if (at <= 0)
        {
            return null;
        }
        string host = authority.Substring(at + 1);
        return host.EndsWith(".fabric.microsoft.com", StringComparison.OrdinalIgnoreCase)
               && host.Contains("onelake", StringComparison.OrdinalIgnoreCase)
            ? (authority.Substring(0, at), host)
            : null;
    }

    /// <summary>Makes every location <paramref name="metadata"/> names reachable: the table's own, the write paths
    /// its properties set, and each snapshot's manifest list. They need not share a root: Microsoft Fabric's OneLake
    /// catalog gives a table's location by workspace and item NAME over abfss://, and its manifests and data by GUID
    /// over abfs://.</summary>
    internal StorageResolver RegisterTable(TableMetadata metadata)
    {
        Register(metadata.Location);
        foreach (var key in new[] { "write.data.path", "write.metadata.path", "write.folder-storage.path" })
        {
            if (metadata.Properties.TryGetValue(key, out var path) && path.Contains("://", StringComparison.Ordinal))
            {
                Register(path);
            }
        }
        foreach (var snapshot in metadata.Snapshots)
        {
            if (snapshot.ManifestList.Contains("://", StringComparison.Ordinal))
            {
                Register(snapshot.ManifestList);
            }
        }
        return _resolver;
    }

    /// <summary>The resolver a table's files are read and written through (its own, when a REST catalog vends
    /// credentials, with ours as the fallback), after registering every root its metadata names.</summary>
    internal StorageResolver ResolverFor(EngineeredWood.Iceberg.Table table)
    {
        var ours = RegisterTable(table.Metadata);
        return table.Resolver ?? ours;
    }

    /// <summary>The file system for <paramref name="root"/>: DuckDB's, and on s3:// with the secret the ATTACH named,
    /// the hybrid whose <c>TryWriteAllBytesAsync</c> is ONE conditional PUT (<c>If-None-Match: *</c>). A file-system
    /// catalog commits version N+1 with exactly that call, so without it two writers can both "create"
    /// <c>vN+1.metadata.json</c> and the later overwrites the earlier: measured 2026-12-05 with 6 writers x 8 commits,
    /// 21 of 48 commits lost without an error. The REST catalog commits on the server and does not depend on it.
    /// The factory reads the credential from the ambient; set here and put back, so no other catalog's leaks in.</summary>
    private EngineeredWood.IO.ITableFileSystem FileSystemFor(string root)
    {
        var prior = AmbientS3Credential.Current;
        var priorAdls = AmbientAdlsCredential.Current;
        AmbientS3Credential.Current = _s3Credential;
        AmbientAdlsCredential.Current = _adlsCredential;
        try
        {
            return TableFileSystems.Create(AmbientOpener.Current, root, outlivesThisCall: true);
        }
        finally
        {
            AmbientS3Credential.Current = prior;
            AmbientAdlsCredential.Current = priorAdls;
        }
    }

    // A writable file-system catalog on s3:// without a named secret: its commits are not guarded (see FileSystemFor).
    private void WarnIfUnguardedCommit(string? accessMode)
    {
        if (_s3Credential is null && S3CommitFileSystem.IsS3(_warehouse)
            && !string.Equals(accessMode, "read_only", StringComparison.OrdinalIgnoreCase))
        {
            Log.LogWarning(
                "ewiceberg attach {Warehouse}: a file-system catalog on s3 with no named SECRET: its commits are NOT " +
                "guarded, so concurrent writers LOSE COMMITS SILENTLY (a measured 6-writer run lost 21 of 48). " +
                "Add SECRET <name> to the ATTACH (an s3 secret merely in scope is not enough), or use a REST catalog.",
                _warehouse);
        }
    }

    private static string Root(string location)
    {
        string l = location.Replace('\\', '/').TrimEnd('/');
        int scheme = l.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0 && !l.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            int slash = l.IndexOf('/', scheme + 3);
            return slash < 0 ? l : l.Substring(0, slash);
        }
        return l;
    }

    internal ICatalog Catalog => _catalog;

    internal static Namespace ToNamespace(string schemaName) =>
        new(schemaName.Split('.', StringSplitOptions.RemoveEmptyEntries));

    private IEnumerable<Namespace> AllNamespaces()
    {
        var pending = new Queue<Namespace?>();
        pending.Enqueue(null);
        while (pending.Count > 0)
        {
            var parent = pending.Dequeue();
            foreach (var ns in _catalog.ListNamespacesAsync(parent).GetAwaiter().GetResult())
            {
                yield return ns;
                pending.Enqueue(ns);
            }
        }
    }

    public IArrowArrayStream GetSchemas()
    {
        var names = new StringArray.Builder();
        bool functions = false;
        foreach (var ns in AllNamespaces())
        {
            var name = string.Join(".", ns.Levels);
            functions |= name == IcebergFunctions.SchemaName;
            names.Append(name);
        }
        if (!functions)
        {
            // the synthetic function schema: cat.iceberg.changes(...) and friends (IcebergFunctions)
            names.Append(IcebergFunctions.SchemaName);
        }
        var array = names.Build();
        var schema = new ArrowSchema(new[] { new Field("schema_name", StringType.Default, false) }, null);
        return new InMemoryArrayStream(schema, new[] { new RecordBatch(schema, new IArrowArray[] { array }, array.Length) });
    }

    public IArrowArrayStream GetTables()
    {
        var schemas = new StringArray.Builder();
        var tables = new StringArray.Builder();
        var types = new StringArray.Builder();
        int n = 0;
        foreach (var ns in AllNamespaces())
        {
            foreach (var id in _catalog.ListTablesAsync(ns).GetAwaiter().GetResult())
            {
                schemas.Append(string.Join(".", ns.Levels));
                tables.Append(id.Name);
                types.Append("BASE TABLE");
                n++;
            }
        }
        var schema = new ArrowSchema(new[]
        {
            new Field("schema_name", StringType.Default, false),
            new Field("table_name", StringType.Default, false),
            new Field("table_type", StringType.Default, false),
        }, null);
        return new InMemoryArrayStream(schema, new[]
        {
            new RecordBatch(schema, new IArrowArray[] { schemas.Build(), tables.Build(), types.Build() }, n),
        });
    }

    public ITable GetTable(string schemaName, string tableName) => new IcebergTable(this, schemaName, tableName);

    public IArrowArrayStream ScanTable(string schemaName, string tableName, string? specJson,
                                       IArrowArrayStream? filterValues)
    {
        var binding = GetTable(schemaName, tableName).Bind(null);
        return binding.Scan(specJson, filterValues);
    }

    // The `iceberg` function namespace (IcebergFunctions): table functions over a table's metadata, built per catalog
    // because they read through it.
    private CatalogFunctionSet Functions => _functions ??= new CatalogFunctionSet(tables: new ICatalogTableFunction[]
    {
        new IcebergSnapshotsFunction(this), new IcebergMetadataFunction(this), new IcebergChangesFunction(this),
        new IcebergRewriteDataFilesFunction(this),
    });
    private CatalogFunctionSet? _functions;

    public IEnumerable<FunctionDeclaration> GetFunctions() =>
        Functions.Declarations(() => new[] { new SchemaPath(IcebergFunctions.SchemaName) });

    public ArrowSchema GetFunctionParamSchema(SchemaPath s, string f) => Functions.ParamSchema(s, f) ?? throw NoFunction(s, f);
    public ArrowSchema GetFunctionReturnSchema(SchemaPath s, string f) => Functions.ReturnSchema(s, f) ?? throw NoFunction(s, f);
    public ArrowSchema GetFunctionOutputSchema(SchemaPath s, string f, RecordBatch? a = null) =>
        Functions.OutputSchema(s, f, a) ?? throw NoFunction(s, f);
    public ITableFunctionSession TableFnBind(SchemaPath s, string f, RecordBatch? a) =>
        Functions.TableFnBind(s, f, a) ?? throw NoFunction(s, f);

    private static NotSupportedException NoFunction(SchemaPath schema, string func) =>
        new($"ewiceberg: no catalog function {schema}.\"{func}\".");

    /// <summary><c>iceberg.rewrite_data_files</c>: engineered-wood's <see cref="RewriteDataFiles"/> (Java's bin-pack
    /// strategy and defaults, or every file with <paramref name="rewriteAll"/>), committed to main. Rows keep their
    /// row lineage, and the new files the planned snapshot's data sequence number.</summary>
    internal IArrowArrayStream RewriteDataFiles(string qualified, bool rewriteAll)
    {
        if (ExplicitTxn(AmbientTransaction.Current) is not null)
        {
            throw new NotSupportedException(
                "iceberg.rewrite_data_files inside an explicit transaction is not supported: it commits to the table's "
                + "main branch itself, which a ROLLBACK could not undo. Run it outside the transaction.");
        }
        var table = LoadForFunction(qualified, "iceberg.rewrite_data_files");
        var rewrite = new EngineeredWood.Iceberg.Data.RewriteDataFiles(ResolverFor(table));
        if (rewriteAll)
        {
            rewrite = rewrite.RewriteAll();
        }
        var result = rewrite.ExecuteAsync(_catalog, table.Identifier).GetAwaiter().GetResult();
        Log.LogDebug("iceberg {Table}: rewrite_data_files rewrote {Rewritten} file(s) into {Added}, snapshot(s) {Snapshots}",
                     qualified, result.RewrittenDataFilesCount, result.AddedDataFilesCount, string.Join(",", result.SnapshotIds));
        return IcebergFunctions.RewriteRow(result);
    }

    /// <summary>Loads the table an <c>iceberg.*</c> function names as <c>namespace.table</c> (the last dot splits).</summary>
    internal EngineeredWood.Iceberg.Table LoadForFunction(string qualified, string what)
    {
        int dot = qualified.LastIndexOf('.');
        if (dot <= 0 || dot == qualified.Length - 1)
        {
            throw new ArgumentException($"{what}: name the table as 'namespace.table', not '{qualified}'.");
        }
        var id = new TableIdentifier(ToNamespace(qualified[..dot]), qualified[(dot + 1)..]);
        try
        {
            return _catalog.LoadTableAsync(id).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is NoSuchTableException or NoSuchNamespaceException)
        {
            throw new ArgumentException($"{what}: no table {qualified}.", e);
        }
    }
    public IEnumerable<CatalogMacroDefinition> GetMacros() => Array.Empty<CatalogMacroDefinition>();
    public IEnumerable<ViewDefinition> GetViews() => Array.Empty<ViewDefinition>();

    public IArrowArrayStream GetServerInfo()
    {
        var schema = new ArrowSchema(new[]
        {
            new Field("property", StringType.Default, true),
            new Field("value", StringType.Default, true),
        }, null);
        var keys = new StringArray.Builder().Append("provider").Append("catalog").Append("warehouse").Build();
        var values = new StringArray.Builder().Append("ewiceberg (experiment)").Append(_kind).Append(_warehouse).Build();
        return new InMemoryArrayStream(schema, new[] { new RecordBatch(schema, new IArrowArray[] { keys, values }, 3) });
    }

    // ---- writes: CREATE / DROP, INSERT and CREATE TABLE AS through engineered-wood's IcebergTable ----
    // Each statement commits on its own (an Iceberg snapshot per statement); a DuckDB ROLLBACK does not undo it.
    // Row-level UPDATE / DELETE: IcebergTableBinding.DeleteWhere / UpdateWhere (engineered-wood #1107), for a predicate
    // the host hands over exactly. The rowid path below has no row id to work with.

    private static NotSupportedException NotYet(string what) =>
        new($"ewiceberg (an experiment, docs/iceberg-provider.md): {what} is not supported");

    private static TableIdentifier Id(string schemaName, string tableName) => new(ToNamespace(schemaName), tableName);

    public IArrowArrayStream ExecuteQuery(string sql) => throw NotYet("a raw query");
    public long ExecuteNonQuery(string sql) => throw NotYet("a raw statement");

    public long BulkInsert(string schemaName, string tableName, IArrowArrayStream data, bool createTable, bool replace,
                           bool checkConstraints, long txnId, IReadOnlyList<string>? partitionColumns,
                           IReadOnlyList<string>? sortColumns, string? schemaMode, bool partitionOverwrite,
                           string? optionsJson)
    {
        var id = Id(schemaName, tableName);
        try
        {
            if (!createTable && StagedMergeOf(txnId) is { } merge)
            {
                return merge.StageInsert(_catalog, id, data); // a MERGE INTO's INSERT action: committed with the others
            }
            var tx = ExplicitTxn(txnId);
            if (createTable)
            {
                if (replace && _catalog.TableExistsAsync(id).GetAwaiter().GetResult())
                {
                    RefuseChanged(tx, id, "CREATE OR REPLACE");
                    _catalog.DropTableAsync(id).GetAwaiter().GetResult();
                    tx?.Dropped(id);
                }
                Create(id, data.Schema, partitionColumns, optionsJson);
                tx?.Created(id);
            }
            var table = _catalog.LoadTableAsync(id).GetAwaiter().GetResult();
            var resolver = ResolverFor(table);
            string? branch = tx?.BranchFor(_catalog, id, resolver, rowLevel: false);
            var target = table.Metadata.Schemas.First(s => s.SchemaId == table.Metadata.CurrentSchemaId);
            long rows = 0;
            async IAsyncEnumerable<RecordBatch> Counted()
            {
                await foreach (var b in IcebergWrite.Conform(data, target).ConfigureAwait(false))
                {
                    rows += b.Length;
                    yield return b;
                }
            }
            var facade = new EngineeredWood.Iceberg.Data.IcebergTable(_catalog, id, resolver);
            try
            {
                var appended = facade.AppendAsync(Counted(), branch: branch).GetAwaiter().GetResult();
                tx?.Appended(id, appended.AddedFiles);
            }
            catch (ArgumentException) when (rows == 0)
            {
                // "The batches hold no rows: there is nothing to commit" — an INSERT of nothing, a CTAS of an empty query
            }
            return rows;
        }
        finally
        {
            data.Dispose();
        }
    }

    // The options a CREATE TABLE takes: Iceberg table properties as they are spelled (with a dot: write.*, commit.*), and
    // these. partitioned_by is the host's: a native PARTITIONED BY for a provider that takes transforms
    // (capability partition_transforms).
    private static readonly HashSet<string> CreateOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "format_version", "partition_spec", "partitioned_by", "identifier_fields",
    };

    private void Create(TableIdentifier id, ArrowSchema columns, IReadOnlyList<string>? partitionColumns, string? optionsJson,
                        IReadOnlyList<string>? identifierFields = null, string? defaults = null)
    {
        var options = ReadOptions(optionsJson);
        foreach (var key in options.Keys.Where(k => !k.Contains('.') && !CreateOptions.Contains(k)))
        {
            throw new ArgumentException(
                $"ewiceberg: unknown table option '{key}' (format_version, partition_spec, identifier_fields, or an " +
                "Iceberg table property with a dot, such as write.delete.mode)");
        }
        if (Get(options, "partitioned_by") is not null && Get(options, "partition_spec") is not null)
        {
            throw new ArgumentException("ewiceberg: both PARTITIONED BY and WITH (partition_spec = ...): give one");
        }
        int formatVersion = Get(options, "format_version") is { } fv
            ? int.Parse(fv, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture)
            : TableMetadata.DefaultFormatVersion;
        // the identifier fields: the PRIMARY KEY, or for a CREATE TABLE AS the identifier_fields option
        identifierFields ??= Get(options, "identifier_fields") is { } named
            ? named.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;
        var schema = IcebergWrite.ToIcebergSchema(columns, identifierFields, IcebergDefaults.ParseCreateDefaults(defaults),
                                                  formatVersion);
        var spec = IcebergWrite.ToSpec(schema, partitionColumns,
                                       Get(options, "partitioned_by") ?? Get(options, "partition_spec"));
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Get(options, "format_version") is { } version)
        {
            properties["format-version"] = version;
        }
        foreach (var kv in options.Where(kv => kv.Key.Contains('.')))
        {
            properties[kv.Key] = kv.Value; // Iceberg table properties as they are spelled (write.*, commit.*)
        }
        _catalog.CreateTableAsync(id, schema, spec, null, null, properties).GetAwaiter().GetResult();
    }

    // The rowid path: the host evaluated the statement itself and hands over the identifier-field values of the rows
    // to change (a table without identifier fields never gets here: it declares no row identity).
    public long ExecuteDelete(string schemaName, string tableName, IArrowArrayStream keys)
    {
        var id = Id(schemaName, tableName);
        try
        {
            if (StagedMergeOf(AmbientTransaction.Current) is { } merge)
            {
                return merge.StageDelete(_catalog, id, keys);
            }
            var table = _catalog.LoadTableAsync(id).GetAwaiter().GetResult();
            var resolver = ResolverFor(table);
            return IcebergKeyDml.Delete(_catalog, resolver, id, keys, BranchForRowLevel(id, resolver));
        }
        finally
        {
            keys.Dispose();
        }
    }

    public long ExecuteUpdate(string schemaName, string tableName, int setColumnCount, IArrowArrayStream data)
    {
        var id = Id(schemaName, tableName);
        try
        {
            if (StagedMergeOf(AmbientTransaction.Current) is { } merge)
            {
                return merge.StageUpdate(_catalog, id, setColumnCount, data);
            }
            var table = _catalog.LoadTableAsync(id).GetAwaiter().GetResult();
            var resolver = ResolverFor(table);
            return IcebergKeyDml.Update(_catalog, resolver, id, setColumnCount, data, BranchForRowLevel(id, resolver));
        }
        finally
        {
            data.Dispose();
        }
    }

    // RETURNING (ABI v98; the capability below). DELETE / UPDATE take the rowid route, so they need identifier fields.
    // merge_single_commit: the host marks a MERGE INTO with two or more writing actions buffered (see BeginTransaction).
    // partition_transforms: PARTITIONED BY / SET PARTITIONED BY arrive as terms (bucket(4, "id")); strict_defaults:
    // a CREATE TABLE DEFAULT that is not a constant is refused by the host, not left out (Iceberg stores constants).
    public string CapabilitiesJson =>
        "{\"dml_returning\":true,\"merge_single_commit\":true,\"partition_transforms\":true,\"strict_defaults\":true}";

    public IArrowArrayStream ExecuteDeleteReturning(IReadOnlyList<string> schemaPath, string tableName,
                                                    IArrowArrayStream keys)
    {
        var id = Id(Leaf(schemaPath), tableName);
        try
        {
            var table = _catalog.LoadTableAsync(id).GetAwaiter().GetResult();
            var resolver = ResolverFor(table);
            return IcebergKeyDml.DeleteReturning(_catalog, resolver, id, keys, BranchForRowLevel(id, resolver));
        }
        finally
        {
            keys.Dispose();
        }
    }

    public IArrowArrayStream ExecuteUpdateReturning(IReadOnlyList<string> schemaPath, string tableName,
                                                    int setColumnCount, IArrowArrayStream data)
    {
        var id = Id(Leaf(schemaPath), tableName);
        try
        {
            var table = _catalog.LoadTableAsync(id).GetAwaiter().GetResult();
            var resolver = ResolverFor(table);
            return IcebergKeyDml.UpdateReturning(_catalog, resolver, id, setColumnCount, data,
                                                 BranchForRowLevel(id, resolver));
        }
        finally
        {
            data.Dispose();
        }
    }

    // INSERT ... RETURNING: the rows as appended (conformed to the table's schema; Iceberg adds no values of its own).
    // ⚠ Handed back as COPIES, taken while the rows are read: a conformed batch can hold the host's own buffers, which
    // the host frees once this call returns (measured: an AccessViolationException when the originals went back).
    public IArrowArrayStream InsertReturning(string schemaName, string tableName, IArrowArrayStream rows)
    {
        var id = Id(schemaName, tableName);
        var appended = new List<RecordBatch>();
        try
        {
            var table = _catalog.LoadTableAsync(id).GetAwaiter().GetResult();
            var resolver = ResolverFor(table);
            var schema = table.Metadata.Schemas.First(s => s.SchemaId == table.Metadata.CurrentSchemaId);
            var outSchema = IcebergKeyDml.HostSchema(schema);
            async IAsyncEnumerable<RecordBatch> Kept()
            {
                await foreach (var b in IcebergWrite.Conform(rows, schema).ConfigureAwait(false))
                {
                    var all = Enumerable.Range(0, b.Length).ToArray();
                    appended.Add(new RecordBatch(outSchema,
                        Enumerable.Range(0, b.ColumnCount)
                            .Select(c => EngineeredWood.Arrow.ArrowCompute.Take(b.Column(c), all)).ToList(),
                        b.Length));
                    yield return b;
                }
            }
            var tx = ExplicitTxn(AmbientTransaction.Current);
            string? branch = tx?.BranchFor(_catalog, id, resolver, rowLevel: false);
            var facade = new EngineeredWood.Iceberg.Data.IcebergTable(_catalog, id, resolver);
            try
            {
                var result = facade.AppendAsync(Kept(), branch: branch).GetAwaiter().GetResult();
                tx?.Appended(id, result.AddedFiles);
            }
            catch (ArgumentException) when (appended.Sum(b => b.Length) == 0)
            {
                // an INSERT of nothing
            }
            return new InMemoryArrayStream(outSchema, appended);
        }
        catch
        {
            foreach (var b in appended)
            {
                b.Dispose();
            }
            throw;
        }
        finally
        {
            rows.Dispose();
        }
    }

    private static string Leaf(IReadOnlyList<string> schemaPath) => schemaPath.Count == 0 ? string.Empty : schemaPath[^1];

    public void CreateTable(string schemaName, string tableName, ArrowSchema columns, bool ifNotExists,
                            string? primaryKey, string? uniques, string? defaults,
                            IReadOnlyList<string>? partitionColumns, IReadOnlyList<string>? sortColumns,
                            IReadOnlyList<string>? identityColumns, string? optionsJson)
    {
        var id = Id(schemaName, tableName);
        if (ifNotExists && _catalog.TableExistsAsync(id).GetAwaiter().GetResult())
        {
            return;
        }
        // PRIMARY KEY -> the schema's identifier fields (one comma-separated group of 0-based column indices)
        var keyNames = string.IsNullOrEmpty(primaryKey)
            ? null
            : primaryKey.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(i => columns.FieldsList[int.Parse(i, System.Globalization.CultureInfo.InvariantCulture)].Name)
                .ToList();
        Create(id, columns, partitionColumns, optionsJson, keyNames, defaults);
        ExplicitTxn(AmbientTransaction.Current)?.Created(id);
    }

    public void DropTable(string schemaName, string tableName, bool ifExists)
    {
        var id = Id(schemaName, tableName);
        if (ifExists && !_catalog.TableExistsAsync(id).GetAwaiter().GetResult())
        {
            return;
        }
        var tx = ExplicitTxn(AmbientTransaction.Current);
        RefuseChanged(tx, id, "DROP TABLE");
        _catalog.DropTableAsync(id).GetAwaiter().GetResult();
        tx?.Dropped(id);
    }

    public void CreateSchema(string schemaName, bool ifNotExists)
    {
        var ns = ToNamespace(schemaName);
        if (ifNotExists && _catalog.NamespaceExistsAsync(ns).GetAwaiter().GetResult())
        {
            return;
        }
        _catalog.CreateNamespaceAsync(ns).GetAwaiter().GetResult();
    }

    public void DropSchema(string schemaName, bool ifExists)
    {
        var ns = ToNamespace(schemaName);
        if (ifExists && !_catalog.NamespaceExistsAsync(ns).GetAwaiter().GetResult())
        {
            return;
        }
        _catalog.DropNamespaceAsync(ns).GetAwaiter().GetResult();
    }

    // ALTER TABLE through engineered-wood's SchemaUpdate, PartitionSpecUpdate and PropertiesUpdate (IcebergAlter).
    public void AlterTable(AlterTableSpec spec, string schemaName, string tableName, Field? column)
    {
        if (ExplicitTxn(AmbientTransaction.Current) is not null)
        {
            throw new NotSupportedException(
                "ewiceberg: ALTER TABLE inside an explicit transaction is not supported: an Iceberg schema belongs to the " +
                "whole table, not to the transaction's branch, so a ROLLBACK could not undo it. Run it outside the " +
                "transaction.");
        }
        IcebergAlter.Apply(_catalog, Id(schemaName, tableName), spec, column);
    }

    // Transactions. AUTOCOMMIT: each statement reads the current snapshot (or its AT) and each write commits by itself,
    // with ONE exception: a MERGE INTO with two or more writing actions. The host marks it buffered (capability
    // merge_single_commit: a second, explicit begin for the statement's transaction), its actions are staged, and the
    // commit runs them as ONE engineered-wood MERGE (IcebergKeyDml.StagedMerge): one snapshot, nothing written when any
    // action fails. EXPLICIT (BEGIN ... COMMIT): IcebergTxn, a branch per changed table, published at COMMIT; the
    // MERGE mark is ignored there (its actions go to the branch one by one, and COMMIT publishes them together).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TxnState> _txns = new();

    private sealed class TxnState : IDisposable
    {
        public TxnState(bool isExplicit)
        {
            Explicit = isExplicit;
            Tx = isExplicit ? new IcebergTxn() : null;
        }

        public bool Explicit { get; }
        public IcebergTxn? Tx { get; }
        public IcebergKeyDml.StagedMerge? Merge { get; set; }

        public void Dispose() => Merge?.Dispose();
    }

    private IcebergKeyDml.StagedMerge? StagedMergeOf(long txn) =>
        _txns.TryGetValue(txn, out var state) ? state.Merge : null;

    /// <summary>The explicit transaction <paramref name="txn"/> is, or null for an autocommit statement.</summary>
    internal IcebergTxn? ExplicitTxn(long txn) => _txns.TryGetValue(txn, out var state) ? state.Tx : null;

    private string? BranchForRowLevel(TableIdentifier id, StorageResolver resolver) =>
        ExplicitTxn(AmbientTransaction.Current)?.BranchFor(_catalog, id, resolver, rowLevel: true);

    private static void RefuseChanged(IcebergTxn? tx, TableIdentifier id, string what)
    {
        if (tx?.Changed(id) == true)
        {
            throw new NotSupportedException(
                $"ewiceberg: {what} of {id}, which this transaction has changed, is not supported inside the transaction " +
                "(it would act at once while the changes wait for COMMIT). COMMIT or ROLLBACK first.");
        }
    }

    public void BeginTransaction(bool isExplicit)
    {
        long txn = AmbientTransaction.Current;
        if (isExplicit && _txns.TryGetValue(txn, out var known))
        {
            if (!known.Explicit)
            {
                lock (known)
                {
                    known.Merge ??= new IcebergKeyDml.StagedMerge();
                }
            }
            return;
        }
        if (_txns.TryRemove(txn, out var stale))
        {
            stale.Dispose();
        }
        _txns[txn] = new TxnState(isExplicit);
    }

    public void CommitTransaction()
    {
        if (!_txns.TryRemove(AmbientTransaction.Current, out var state))
        {
            return;
        }
        using (state)
        {
            state.Merge?.Commit(_catalog, t => ResolverFor(t));
            state.Tx?.Commit(_catalog);
        }
    }

    public void RollbackTransaction()
    {
        if (_txns.TryRemove(AmbientTransaction.Current, out var state))
        {
            using (state)
            {
                state.Tx?.Rollback(_catalog);
            }
        }
    }

    public void Dispose()
    {
        (_catalog as IDisposable)?.Dispose();
        _handler?.Dispose();
    }

    // ---- ATTACH options ----

    private static Dictionary<string, string> ReadOptions(string? optionsJson)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(optionsJson))
        {
            return result;
        }
        using var doc = JsonDocument.Parse(optionsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return result;
        }
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            result[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText();
        }
        return result;
    }

    private static string? Get(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    private static bool Bool(Dictionary<string, string> options, string key, bool fallback)
    {
        var v = Get(options, key);
        return v is null ? fallback
            : v.Equals("true", StringComparison.OrdinalIgnoreCase) ? true
            : v.Equals("false", StringComparison.OrdinalIgnoreCase) ? false
            : throw new ArgumentException($"ewiceberg: {key} must be true or false, not '{v}'");
    }
}
