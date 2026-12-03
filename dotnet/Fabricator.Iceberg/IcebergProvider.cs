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
/// (default s3). <c>verify_ssl false</c> accepts a self-signed certificate (the test rig).</item>
/// <item>without it: a file-system (Hadoop layout) catalog rooted at the ATTACH path.</item>
/// </list>
/// <para>Data and metadata files are read through DuckDB's own file system, so DuckDB's secrets apply.
/// Read-only in this slice.</para>
/// </summary>
public sealed class IcebergProvider : IProvider
{
    public string Name => "ewiceberg";

    // An s3 secret's fields ride the connection string (the same marker the Delta provider uses), for SigV4.
    public string BuildConnectionString(string secretType, IReadOnlyDictionary<string, string> fields,
                                        string baseConnString) =>
        secretType.Equals("s3", StringComparison.OrdinalIgnoreCase)
            ? S3CommitCredential.AppendMarker(baseConnString, fields)
            : baseConnString;

    public IProviderCatalog OpenCatalog(string connectionString, string optionsJson) =>
        new IcebergCatalog(connectionString, optionsJson);
}

internal sealed class IcebergCatalog : IProviderCatalog
{
    private readonly ICatalog _catalog;
    private readonly StorageResolver _resolver = new();
    private readonly HashSet<string> _registered = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly string _warehouse;
    private readonly string _kind;
    private readonly HttpMessageHandler? _handler;

    public IcebergCatalog(string connectionString, string? optionsJson)
    {
        var (warehouse, credential) = S3CommitCredential.Extract(connectionString);
        _warehouse = warehouse.Trim();
        var options = ReadOptions(optionsJson);
        string? endpoint = Get(options, "endpoint");
        if (endpoint is not null)
        {
            _kind = "rest";
            HttpMessageHandler handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = Bool(options, "verify_ssl", true)
                    ? null
                    : HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
            };
            string auth = Get(options, "authorization_type") ?? "none";
            if (auth.Equals("sigv4", StringComparison.OrdinalIgnoreCase))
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
                throw new ArgumentException($"ewiceberg: authorization_type must be 'none' or 'sigv4', not '{auth}'");
            }
            _handler = handler;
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
            Register(_warehouse);
            _catalog = new FileSystemCatalog(_resolver, StorageLocation.Parse(_warehouse));
        }
    }

    /// <summary>
    /// Makes the files under <paramref name="location"/> reachable: registers DuckDB's file system at the location's
    /// root (<c>scheme://bucket</c>, or the location itself for a local path). Registered once per root.
    /// </summary>
    internal StorageResolver Register(string location)
    {
        string root = Root(location);
        lock (_gate)
        {
            if (_registered.Add(root))
            {
                // outlivesThisCall: the scan reads lazily, on DuckDB's threads; the host sets the scan's own context
                // before every pull, and the file system takes it from there (AmbientOpener), never from a capture.
                _resolver.Register(root, TableFileSystems.Create(AmbientOpener.Current, root, outlivesThisCall: true));
            }
        }
        return _resolver;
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
        foreach (var ns in AllNamespaces())
        {
            names.Append(string.Join(".", ns.Levels));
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

    public IEnumerable<FunctionDeclaration> GetFunctions() => Array.Empty<FunctionDeclaration>();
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

    // ---- not in this slice: everything that writes ----

    private static NotSupportedException ReadOnly(string what) =>
        new($"ewiceberg is read-only for now (an experiment, docs/iceberg-provider.md): {what} is not supported");

    public IArrowArrayStream ExecuteQuery(string sql) => throw ReadOnly("a raw query");
    public long ExecuteNonQuery(string sql) => throw ReadOnly("a raw statement");

    public long BulkInsert(string schemaName, string tableName, IArrowArrayStream data, bool createTable, bool replace,
                           bool checkConstraints, long txnId, IReadOnlyList<string>? partitionColumns,
                           IReadOnlyList<string>? sortColumns, string? schemaMode, bool partitionOverwrite,
                           string? optionsJson)
    {
        data.Dispose();
        throw ReadOnly("INSERT / CREATE TABLE AS");
    }

    public long ExecuteDelete(string schemaName, string tableName, IArrowArrayStream keys)
    {
        keys.Dispose();
        throw ReadOnly("DELETE");
    }

    public long ExecuteUpdate(string schemaName, string tableName, int setColumnCount, IArrowArrayStream data)
    {
        data.Dispose();
        throw ReadOnly("UPDATE");
    }

    public IArrowArrayStream InsertReturning(string schemaName, string tableName, IArrowArrayStream rows)
    {
        rows.Dispose();
        throw ReadOnly("INSERT ... RETURNING");
    }

    public void CreateTable(string schemaName, string tableName, ArrowSchema columns, bool ifNotExists,
                            string? primaryKey, string? uniques, string? defaults,
                            IReadOnlyList<string>? partitionColumns, IReadOnlyList<string>? sortColumns,
                            IReadOnlyList<string>? identityColumns, string? optionsJson) =>
        throw ReadOnly("CREATE TABLE");

    public void DropTable(string schemaName, string tableName, bool ifExists) => throw ReadOnly("DROP TABLE");
    public void CreateSchema(string schemaName, bool ifNotExists) => throw ReadOnly("CREATE SCHEMA");
    public void DropSchema(string schemaName, bool ifExists) => throw ReadOnly("DROP SCHEMA");

    public void AlterTable(AlterTableSpec spec, string schemaName, string tableName, Field? column) =>
        throw ReadOnly("ALTER TABLE");

    // Reads need no transaction state: each statement reads the table's current snapshot (or its AT).
    public void BeginTransaction(bool isExplicit)
    {
    }

    public void CommitTransaction()
    {
    }

    public void RollbackTransaction()
    {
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
