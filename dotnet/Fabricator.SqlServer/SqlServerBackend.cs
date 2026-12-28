// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Fabricator.Bridge;
using Microsoft.Extensions.Logging;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Microsoft.Data.SqlClient;

namespace Fabricator.SqlServer;

/// <summary>
/// <see cref="IProvider"/> backed by Microsoft.Data.SqlClient. Discovered and
/// instantiated reflectively by <see cref="ProviderRegistry"/>.
/// </summary>
public sealed class SqlServerBackend : IProvider
{
    public const string ProviderName = "sqlserver";
    public string Name => ProviderName;
    public IEnumerable<string> Aliases => new[] { "mssql" };

    // Provider-declared settings (registered by the host as DuckDB extension options at load; values pushed
    // back into ProviderSettingsStore). Parity with the former C++ RegisterCompatSettings: most are accepted
    // no-ops for native-extension SET compatibility; mssql_ctas_text_type / mssql_isolation_level /
    // mssql_exec_invalidate_cache are honored. See docs/settings-architecture.md.
    public IEnumerable<ProviderSetting> Settings
    {
        get
        {
            const string compat = "fabricator compatibility setting";
            ProviderSetting Bool(string n, string d = compat, object? def = null) => new(n, ProviderSettingType.Bool, def, d);
            ProviderSetting Long(string n, string d = compat, object? def = null, long? min = null) =>
                new(n, ProviderSettingType.Long, def, d, min);
            ProviderSetting Str(string n, string d = compat) => new(n, ProviderSettingType.Varchar, null, d);
            return new[]
            {
                Bool("mssql_connection_cache"), Bool("mssql_order_pushdown"), Bool("mssql_copy_tablock"),
                Bool("mssql_ctas_use_bcp"), Bool("mssql_convert_varchar_max"),
                Long("mssql_connection_limit"), Long("mssql_connection_timeout"), Long("mssql_acquire_timeout"),
                Long("mssql_attach_validation_timeout"), Long("mssql_catalog_cache_ttl"), Long("mssql_copy_flush_rows"),
                Long("mssql_idle_timeout"), Long("mssql_min_connections"),
                Long("mssql_command_timeout",
                     "fabricator: SqlCommand.CommandTimeout in seconds (0 = infinite, default) applied to scans / " +
                     "DML / bulk — a hung SQL round-trip aborts (per-round-trip, so a long-but-progressing scan is " +
                     "fine); overrides the per-catalog command_timeout ATTACH option", 0L, 0),
                Str("mssql_ctas_text_type"),
                Str("mssql_isolation_level", "fabricator: SQL transaction isolation level for table-in-out sessions"),
                // OPT-IN, and it must stay that way: it holds a SQL Server connection AND an open transaction
                // for the whole DuckDB transaction's life (pool pressure under dbt --threads N, and under
                // SNAPSHOT a tempdb version store that grows for that duration). Never infer it.
                Str("mssql_read_isolation",
                    "fabricator: OPT-IN, unset by default. SQL isolation level for READS inside a DuckDB " +
                    "transaction: routes ordinary scans onto that transaction's pinned connection, opened at " +
                    "this level, so successive statements share ONE view. Use 'snapshot' — it is the only " +
                    "level that delivers it ('repeatable read' still permits the phantoms a count(*) sees, " +
                    "and 'serializable' works by blocking writers); on box it needs ALLOW_SNAPSHOT_ISOLATION. " +
                    "Unset = reads take a pooled connection and share no view. Overrides the per-catalog " +
                    "read_isolation ATTACH option"),
                // OPT-IN, and the location IS the switch — there is no defensible default for "where may
                // this extension write temporary files". Never inferred from the engine: COPY INTO carries
                // seconds of fixed cost, so it is the wrong choice for a small INSERT, and the row count that
                // would decide is not known until the stream has already been consumed.
                Str("mssql_copy_into_staging",
                    "fabricator: OPT-IN, unset by default. A storage location this extension may write " +
                    "temporary parquet to (abfss://<fs>@<host>/<path> or the equivalent https://<host>/<fs>/" +
                    "<path>). Set it on a Fabric Warehouse / Synapse attach to load INSERT/CTAS/COPY data " +
                    "with a staged COPY INTO — DuckDB writes the parquet in parallel and the warehouse " +
                    "ingests the folder in one statement — instead of streaming rows over TDS with " +
                    "SqlBulkCopy. Unset = SqlBulkCopy. Ignored on engines with no COPY INTO. Overrides the " +
                    "per-catalog copy_into_staging ATTACH option"),
                Str("mssql_mars", "fabricator: MARS mode — auto (default, per engine) | true | false"),
                Str("mssql_session_context",
                    "fabricator: a JSON object of keys and values, e.g. '{\"dbt_run_id\": \"…\"}', set with " +
                    "sp_set_session_context on every connection this extension opens to SQL Server — so " +
                    "Fabric's query insights / Capacity Metrics can attribute the work, and server code can " +
                    "read it with SESSION_CONTEXT(N'key'). Values: string, number, boolean or null. Unset = " +
                    "nothing is sent. Overrides the per-catalog session_context ATTACH option"),
                // BOOLEAN, not the auto|true|false tri-state mssql_mars uses, and deliberately: there is no
                // per-engine variation to express here. The default is always "materialise the scans the
                // planner marked", so an `auto` state would be identical to `true` and the tri-state would
                // carry a distinction that does not exist.
                Bool("mssql_materialize",
                     "fabricator: buffer a scan that reads the SAME catalog a statement writes to, before the " +
                     "write starts (default true). Required on MARS engines — without it INSERT INTO t SELECT " +
                     "... FROM t fails at scale with 595; it is also what gives read-your-writes on Fabric. " +
                     "Set false to keep streaming instead: needs ALLOW_SNAPSHOT_ISOLATION on the database, and " +
                     "the scan then reads a committed snapshot (no read-your-writes). Overrides the per-catalog " +
                     "materialize ATTACH option"),
                // ⚠⚠ DEFAULT TRUE, AND THAT IS A DELIBERATE DIVERGENCE FROM SqlBulkCopy's OWN DEFAULT — see
                // ResolveKeepNulls for the measurements. Plain T-SQL stores NULL when you write NULL; without
                // this flag SqlBulkCopy substitutes the column's DEFAULT instead, so the statement the caller
                // wrote and the row that lands disagree, silently.
                Bool("mssql_keep_nulls",
                     "fabricator: write a NULL as NULL (default true). SqlBulkCopy, which every INSERT/CTAS/" +
                     "COPY on this provider streams through, otherwise REPLACES a source NULL with the target " +
                     "column's DEFAULT constraint — so INSERT ... VALUES (1, NULL) and a CSV with blank fields " +
                     "would silently store the default instead of NULL. Set false for that older behaviour, " +
                     "which is also the only way to make VALUES (..., DEFAULT) apply a non-literal server " +
                     "default (see the column_default read-back: an expression default is not reported to " +
                     "DuckDB, so that spelling reaches us as an ordinary NULL). Overrides the per-catalog " +
                     "keep_nulls ATTACH option"),
                Bool("mssql_result_set_caching",
                     "fabricator: let Fabric Warehouse answer a scan from its result set cache (default true). " +
                     "false adds OPTION (USE HINT ('DISABLE_RESULT_SET_CACHE')) to the queries the provider " +
                     "generates, so repeated statements are executed again — for timing comparisons. No effect " +
                     "elsewhere (box SQL Server has no such cache or hint). Overrides the per-catalog " +
                     "result_set_caching ATTACH option"),
                Str("mssql_default_table_type",
                    "fabricator: created-table storage — '' (rowstore, default) | 'clustered columnstore' " +
                    "(CCI, box/Azure SQL; Fabric/Synapse tables are columnstore already so it is a no-op there)"),
                Str("mssql_cluster_by",
                    "fabricator: comma-separated columns for a Fabric Warehouse / Synapse WITH (CLUSTER BY (cols)) " +
                    "layout on created tables (fallback for a native SORTED BY clause; no-op on box SQL Server)"),
                Bool("mssql_add_identity",
                    "fabricator: auto-add a BIGINT IDENTITY surrogate key (<table>_id) to created tables; overrides " +
                    "the per-catalog add_identity ATTACH option (SET false to skip for fact tables)"),
                Long("mssql_insert_batch_size", "fabricator: max rows per INSERT statement", 2000L, 1),
                Long("mssql_insert_max_rows_per_statement", "fabricator: hard cap on rows per statement", 2000L, 1),
                Long("mssql_insert_max_sql_bytes", "fabricator: max SQL statement size in bytes", 8388608L, 1),
                Long("mssql_default_varchar_length",
                     "fabricator: default VARCHAR/NVARCHAR length for created text columns (unset => MAX)", null, 1),
                Bool("mssql_insert_use_returning_output", "fabricator: use OUTPUT INSERTED for RETURNING", true),
                Bool("mssql_exec_invalidate_cache",
                     "fabricator: invalidate the catalog cache after DDL run via fabricator_exec()", false),
            };
        }
    }

    // The DuckDB secret type + its CREATE SECRET fields, declared here so the host registers them generically
    // (the C++ core names no field). Names mirror the C++ mssql secret for cross-compat. password / access_token
    // are redacted. port is INTEGER, use_encrypt / catalog are BOOLEAN, the rest VARCHAR. Connection-string
    // assembly + validation live in BuildConnectionString. See docs/provider-extensibility.md §2.
    public string SecretType => "mssql";

    public IEnumerable<SecretField> SecretFields => new[]
    {
        new SecretField("host"),
        new SecretField("port", SecretFieldType.Integer),
        new SecretField("database"),
        new SecretField("user"),
        new SecretField("password", Redact: true),
        new SecretField("use_encrypt", SecretFieldType.Boolean),
        new SecretField("authentication"),
        new SecretField("access_token", Redact: true),
        new SecretField("azure_tenant_id"),
        new SecretField("catalog", SecretFieldType.Boolean),
        new SecretField("azure_secret"),
        new SecretField("schema_filter"),
        new SecretField("table_filter"),
        new SecretField("authenticator"),
        new SecretField("application_name"),
    };

    // Connection-free GLOBAL functions registered at extension load (no ATTACH). Provider-agnostic utilities
    // (e.g. the fluid_render template engine) ride along on the always-present default provider.
    public IEnumerable<IScalarFunction> GlobalScalarFunctions => CustomFunctions.GlobalScalar;
    public IEnumerable<IInOutFunction> GlobalInOutFunctions => CustomFunctions.GlobalInOut;
    public IEnumerable<ICollectorFunction> GlobalCollectorFunctions => CustomFunctions.GlobalCollector;
    public IEnumerable<ILateralFunction> GlobalLateralFunctions => CustomFunctions.GlobalLateral;
    public IEnumerable<ITableFunction> GlobalTableFunctions => CustomFunctions.GlobalTable;
    public IEnumerable<IAggregateFunction> GlobalAggregateFunctions => CustomFunctions.GlobalAggregate;
    public IEnumerable<ISqlTableFunction> GlobalSqlTableFunctions => CustomFunctions.GlobalSqlTable;
    public IEnumerable<MacroDefinition> GlobalMacros => CustomFunctions.GlobalMacros;

    public IEnumerable<CatalogMacroDefinition> CatalogMacros => CustomFunctions.CatalogMacros;

    public IEnumerable<ViewDefinition> CatalogViews => CustomFunctions.CatalogViews;

    public IProviderCatalog OpenCatalog(string connectionString, string optionsJson) =>
        new SqlServerCatalog(connectionString, optionsJson);

    /// <summary>
    /// Assembles a Microsoft.Data.SqlClient connection string from a secret's fields. All SqlClient
    /// connstr / Azure-auth formatting lives here (the C++ host has none). For token auth the token rides
    /// a trailing marker that <see cref="SqlServerCatalog"/> strips and applies via
    /// <c>SqlConnection.AccessToken</c>.
    /// </summary>
    public string BuildConnectionString(string secretType, IReadOnlyDictionary<string, string> fields,
                                        string baseConnString)
    {
        // The Fabric REST credential rides a trailing marker, appended LAST because the access-token marker is
        // defined as "everything after it is the token" — so this one is stripped FIRST in the catalog ctor.
        // See SqlServerFabricCredential for why only a renewable principal is carried.
        return SqlServerFabricCredential.Append(
            BuildProviderConnectionString(secretType, fields, baseConnString), secretType, fields);
    }

    private string BuildProviderConnectionString(string secretType, IReadOnlyDictionary<string, string> fields,
                                                 string baseConnString)
    {
        // Dispatch by the DuckDB secret type the fields came from. Our own secret is a full connstr; a foreign
        // azure secret supplies only Entra auth, merged onto the ATTACH target. See docs/provider-extensibility.md §2.
        if (string.IsNullOrEmpty(secretType) || secretType.Equals("mssql", StringComparison.OrdinalIgnoreCase))
        {
            return BuildMssqlConnectionString(fields);
        }
        if (secretType.Equals("azure", StringComparison.OrdinalIgnoreCase))
        {
            return BuildAzureEntraConnectionString(fields, baseConnString);
        }
        throw new ArgumentException(
            $"fabricator: a '{secretType}' secret can't be used by the fabricator provider — use a fabricator secret, " +
            "an azure service-principal/managed-identity secret, or authentication='Active Directory Default'");
    }

    // Reuses an azure secret for Entra auth: the secret supplies the credential (service_principal =
    // client_id + client_secret, or managed_identity = client_id/none), the ATTACH target supplies
    // Server/Database. credential_chain has no token usable for SQL (storage-scoped + fetched lazily) — a
    // clear error points to authentication='Active Directory Default', which makes SqlClient run the same
    // chain scoped for SQL. See docs/provider-extensibility.md §2.
    private string BuildAzureEntraConnectionString(IReadOnlyDictionary<string, string> fields, string baseConnString)
    {
        string F(string key) => fields.TryGetValue(key, out var v) ? v ?? "" : "";
        if (string.IsNullOrWhiteSpace(baseConnString))
        {
            throw new ArgumentException(
                "fabricator: an azure secret supplies only auth — give the server/database in the ATTACH target, " +
                "e.g. ATTACH 'Server=...;Database=...' AS d (TYPE fabricator, SECRET <azure_secret>)");
        }
        // Normalize a mssql:// URI base to a SqlClient connstr so the auth can be attached onto it.
        var baseCs = baseConnString.StartsWith("mssql://", StringComparison.OrdinalIgnoreCase)
            ? SqlServerCatalog.ParseMssqlUri(baseConnString)
            : baseConnString;
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(baseCs);
        }
        catch (Exception ex)
        {
            throw new ArgumentException($"fabricator: invalid ATTACH target for an azure secret: {ex.Message}");
        }
        if (string.IsNullOrEmpty(builder.DataSource))
        {
            throw new ArgumentException("fabricator: the ATTACH target for an azure secret must include a Server");
        }

        // An azure access_token secret (PROVIDER access_token — the common Fabric-notebook pattern) carries a
        // ready-minted token: applied via SqlConnection.AccessToken like the native access_token field. The
        // token must be SQL-audience (https://database.windows.net/) — a storage-scoped token from the same
        // pattern is rejected by the server (18456). NOT auto-refreshed (see the fabricator access_token note).
        var azAccessToken = F("access_token");
        if (azAccessToken.Length > 0)
        {
            if (!builder.ContainsKey("Encrypt"))
            {
                builder["Encrypt"] = true;
            }
            builder["TrustServerCertificate"] = true;
            return builder.ConnectionString + SqlServerCatalog.AccessTokenKeyword + azAccessToken;
        }

        var azProvider = F("provider").ToLowerInvariant();
        var clientId = F("client_id");
        var clientSecret = F("client_secret");
        if (azProvider == "credential_chain" ||
            (clientId.Length == 0 && clientSecret.Length == 0))
        {
            throw new ArgumentException(
                "fabricator: this azure secret has no reusable SQL credential (credential_chain tokens are " +
                "storage-scoped and fetched lazily). Use authentication='Active Directory Default' on an " +
                "fabricator secret/connstr instead — SqlClient runs the same credential chain, scoped for SQL.");
        }
        if (clientSecret.Length > 0)
        {
            builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryServicePrincipal;
            builder.UserID = clientId; // the SP application (client) id
            builder.Password = clientSecret;
        }
        else
        {
            // managed identity: user-assigned when a client id is present, else system-assigned.
            builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryManagedIdentity;
            if (clientId.Length > 0)
            {
                builder.UserID = clientId;
            }
        }
        if (!builder.ContainsKey("Encrypt"))
        {
            builder["Encrypt"] = true; // TLS on by default, like the fabricator path
        }
        builder["TrustServerCertificate"] = true;
        return builder.ConnectionString;
    }

    private string BuildMssqlConnectionString(IReadOnlyDictionary<string, string> fields)
    {
        string Field(string key) => fields.TryGetValue(key, out var v) ? v ?? "" : "";

        // Field validation lives here (provider-specific; moved from the former C++ ValidateFields when secret
        // fields became provider-declared — docs/provider-extensibility.md §2). host + database are required;
        // an out-of-range/non-numeric port is rejected. Surfaces at connect/ATTACH time.
        if (string.IsNullOrEmpty(Field("host")))
        {
            throw new ArgumentException("fabricator secret: missing required field 'host'");
        }
        if (string.IsNullOrEmpty(Field("database")))
        {
            throw new ArgumentException("fabricator secret: missing required field 'database'");
        }
        var portStr = Field("port");
        if (!string.IsNullOrEmpty(portStr))
        {
            if (!long.TryParse(portStr, out var p))
            {
                throw new ArgumentException($"fabricator secret: port must be a valid integer. Got: {portStr}");
            }
            if (p < 1 || p > 65535)
            {
                throw new ArgumentException($"fabricator secret: port must be between 1 and 65535. Got: {p}");
            }
        }
        var port = string.IsNullOrEmpty(portStr) ? "1433" : portStr;
        var encryptStr = Field("use_encrypt");
        var encrypt = string.IsNullOrEmpty(encryptStr) || ParseBool(encryptStr); // default true

        var cs = new StringBuilder();
        cs.Append("Server=").Append(Field("host")).Append(',').Append(port)
          .Append(";Database=").Append(QuoteConnValue(Field("database")))
          .Append(";Encrypt=").Append(encrypt ? "True" : "False")
          .Append(";TrustServerCertificate=True");

        // application_name was DECLARED in SecretFields but never emitted here, so a secret carrying it was
        // silently ignored. It is not cosmetic: SqlClient sends it as the session's program name, which Fabric
        // records in queryinsights.exec_requests_history.program_name — making it the cheapest way to attribute
        // every statement of a run (including the SqlBulkCopy load, which no query hint can reach). Without it
        // every session reads "Core Microsoft SqlClient Data Provider" and runs are indistinguishable.
        // See docs/consumption-monitoring.md §2.2.
        var applicationName = Field("application_name");
        if (applicationName.Length > 0)
        {
            cs.Append(";Application Name=").Append(QuoteConnValue(applicationName));
        }

        var accessToken = Field("access_token");
        if (accessToken.Length > 0)
        {
            // Token auth: SqlServerCatalog strips this marker and sets SqlConnection.AccessToken.
            return cs.Append(SqlServerCatalog.AccessTokenKeyword).Append(accessToken).ToString();
        }

        var authKw = MapAuthentication(Field("authentication"));
        var user = Field("user");
        var password = Field("password");
        if (authKw.Length > 0)
        {
            cs.Append(";Authentication=").Append(authKw);
            if (user.Length > 0) cs.Append(";User Id=").Append(QuoteConnValue(user));       // SP: client id; MI: client id
            if (password.Length > 0) cs.Append(";Password=").Append(QuoteConnValue(password)); // SP: client secret
        }
        else
        {
            cs.Append(";User Id=").Append(QuoteConnValue(user)).Append(";Password=").Append(QuoteConnValue(password));
        }
        return cs.ToString();
    }

    private static bool ParseBool(string v)
    {
        var t = v.Trim().ToLowerInvariant();
        return t is "true" or "1" or "yes";
    }

    // Quotes a connection-string value per Microsoft.Data.SqlClient rules (double quotes around
    // ; = ', single quotes when the value itself contains a double quote).
    private static string QuoteConnValue(string v)
    {
        var needs = v.Length == 0 || v.IndexOfAny(new[] { ';', '=', '"', '\'' }) >= 0 || v[0] == ' ' || v[^1] == ' ';
        if (!needs)
        {
            return v;
        }
        return v.Contains('"') ? "'" + v.Replace("'", "''") + "'" : "\"" + v + "\"";
    }

    // Maps a friendly/explicit authentication value to the SqlClient `Authentication` keyword
    // (Azure Entra). Returns "" for plain SQL auth; throws on an unknown value.
    private static string MapAuthentication(string raw)
    {
        var k = NormalizeAuth(raw);
        if (k.Length == 0 || k is "sql" or "sqlpassword")
        {
            return "";
        }
        return k switch
        {
            "serviceprincipal" or "spn" or "activedirectoryserviceprincipal" => "Active Directory Service Principal",
            "password" or "entrapassword" or "activedirectorypassword" => "Active Directory Password",
            "managedidentity" or "msi" or "activedirectorymanagedidentity" => "Active Directory Managed Identity",
            "default" or "activedirectorydefault" => "Active Directory Default",
            "interactive" or "activedirectoryinteractive" => "Active Directory Interactive",
            "devicecode" or "devicecodeflow" or "activedirectorydevicecodeflow" => "Active Directory Device Code Flow",
            "workloadidentity" or "activedirectoryworkloadidentity" => "Active Directory Workload Identity",
            "integrated" or "activedirectoryintegrated" => "Active Directory Integrated",
            _ => throw new ArgumentException($"fabricator secret: unsupported authentication '{raw}'"),
        };
    }

    private static string NormalizeAuth(string raw)
    {
        var sb = new StringBuilder();
        foreach (var c in raw.ToLowerInvariant())
        {
            if (c != ' ' && c != '_' && c != '-')
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// A SQL Server connection target. Each query opens a fresh pooled
/// <see cref="SqlConnection"/> (ADO.NET pools by connection string); the
/// connection's lifetime is owned by the returned Arrow stream.
/// </summary>
public sealed partial class SqlServerCatalog : IProviderCatalog, ISchemaByName
{
    // Traces every T-SQL statement the provider sends to SQL Server (the scan/filter/DML SQL, the connection
    // routing and affected-row counts) — off by default (FABRICATOR_LOG_LEVEL). This is the SQL-provider
    // analog of the Fabricator.Delta trace: what actually reaches the server, so a query/pushdown/DML issue
    // is visible without a profiler. Category "Fabricator.Sql".
    private static readonly ILogger Log = FabricatorLog.CreateLogger("Fabricator.Sql");

    // Trims a statement to a bounded single line for log output: the head and the tail, since a query wrapped as a
    // derived table (a pushed query under a join's keys) carries its WHERE at the end. Collapses interior whitespace
    // so one statement is one log line.
    private static string Trunc(string sql, int max = 400, int tail = 200)
    {
        var s = Regex.Replace(sql, @"\s+", " ").Trim();
        return s.Length <= max + tail
            ? s
            : s.Substring(0, max) + "…(" + s.Length + " chars)…" + s.Substring(s.Length - tail);
    }

    // Non-standard trailing segment used by SqlServerBackend.BuildConnectionString to carry an Azure
    // Entra access token (not a valid SqlClient connection-string keyword); it is stripped here and
    // applied via SqlConnection.AccessToken.
    internal const string AccessTokenKeyword = ";FabricatorAccessToken=";

    // Provider-authored custom scalar functions, keyed "schema.name" (case-insensitive). Surfaced into
    // the catalog like discovered functions (see GetMetadata) but dispatched to C# (see ExecuteScalar /
    // GetFunctionParamSchema / GetFunctionReturnSchema) instead of generating SQL.
    //
    // ALL SIX catalog-bound kinds live in ONE CatalogFunctionSet (Fabricator.Bridge), which owns the lookup, the
    // declaration rows and the kind strings. This used to be six hand-maintained dictionaries here plus a
    // parallel copy of the same dispatch in every other provider; the set is the shared half, and what stays
    // below it is only the part that IS SqlServer-specific — falling back to a DISCOVERED routine when a name is
    // not a custom function. Kinds: scalar, table, table_sql, inout, collector, aggregate(_spill).
    // This is the ATTACH-INDEPENDENT half; lookups go through the per-catalog `Functions` property below, which
    // is this set on a plain SQL Server and this set plus the fabric_* functions on a Fabric attach.
    private static readonly CatalogFunctionSet CustomFunctionSet = new(
        CustomFunctions.Scalar, CustomFunctions.Table, CustomFunctions.SqlTable, CustomFunctions.InOut,
        CustomFunctions.Lateral, CustomFunctions.Collector, CustomFunctions.Aggregate);

    /// <summary>
    /// This catalog's catalog-bound custom functions: the static <see cref="CustomFunctionSet"/> on a plain
    /// SQL Server, and that set PLUS the Fabric REST <c>fabric_*</c> functions when the attach targets Fabric.
    /// Per catalog (not static) because the Fabric functions capture attach context — the workspace/item
    /// defaults and the REST credential — exactly as they do on a OneLake Delta attach.
    /// </summary>
    /// <remarks>
    /// Lazy, so an attach that never touches a function pays nothing; and the gate below reads only the
    /// connection STRING, so nothing here costs a round trip at ATTACH.
    /// </remarks>
    private CatalogFunctionSet Functions => _functions ??= BuildFunctionSet();
    private CatalogFunctionSet? _functions;

    private CatalogFunctionSet BuildFunctionSet()
    {
        bool fabric = IsFabricEndpoint(_baseConnectionString);
        // ⚠ The CDC gate reads the PROFILE, so unlike the Fabric gate it is not a pure string test. It costs
        // no extra round trip in practice: `catalog_init` (ABI v78) runs EnsureProfile() before the first
        // discovery crossing on every ATTACH path, and a path that reaches here without one is about to open
        // a connection for the function query anyway.
        bool cdc = Profile.SupportsCdc;
        if (!fabric && !cdc)
        {
            return CustomFunctionSet;
        }
        var scalars = new List<ICatalogScalarFunction>(CustomFunctions.Scalar);
        var tables = new List<ICatalogTableFunction>(CustomFunctions.Table);
        if (fabric)
        {
            FabricApiFunctions.Register(
                scalars, tables, ResolveApiWorkspace(), ResolveApiItem(),
                _fabricCredFields is null ? null : FabricCredentialResolver.Resolve(_fabricCredFields));
        }
        // The db.cdc.* surface. NOT registered on a warehouse engine, which is what makes it impossible to
        // issue a CDC statement there — see SqlServerCdcFunctions and docs/mssql-cdc.md §0.1.
        if (cdc)
        {
            SqlServerCdcFunctions.Register(scalars, tables, this);
        }
        return new CatalogFunctionSet(scalars, tables, CustomFunctions.SqlTable, CustomFunctions.InOut,
                                      CustomFunctions.Lateral, CustomFunctions.Collector,
                                      CustomFunctions.Aggregate);
    }

    /// <summary>
    /// The workspace the <c>fabric.*</c> functions default to: the <c>API_WORKSPACE</c> option if given, else
    /// the workspace id ENCODED IN THE ENDPOINT HOST, else null (the functions then demand
    /// <c>workspace :=</c> per call and say so).
    /// </summary>
    /// <remarks>
    /// <para>The inference is what makes <c>API_WORKSPACE</c> optional. It is a pure string decode — no
    /// connection and no REST call — so it costs nothing at ATTACH, which is the constraint the whole
    /// registration path is built around (see <see cref="IsFabricEndpoint"/>).</para>
    /// <para><b>⚠ It returns null rather than guessing.</b> The host encoding is undocumented, so a future
    /// change must degrade to "tell me the workspace", never to "use the wrong workspace" — a wrong id would
    /// aim REST calls at a different workspace that the identity may well have access to. The enumerate-and-
    /// match fallback (list workspaces, compare each item's endpoint connection string against this host) is
    /// deliberately NOT implemented here: it costs O(workspaces × items) REST calls at ATTACH to replace an
    /// error message with a slow success. It belongs behind an explicit opt-in if anyone wants it.</para>
    /// </remarks>
    private string? ResolveApiWorkspace()
    {
        if (_fabricWorkspace.Length > 0)
        {
            return _fabricWorkspace;
        }
        var host = FabricSqlEndpointHost.ServerFromConnectionString(_baseConnectionString);
        return FabricSqlEndpointHost.WorkspaceIdFromHost(host)?.ToString();
    }

    /// <summary>
    /// The item the <c>fabric.*</c> functions default to: the <c>API_ITEM</c> option if given, else the
    /// connection string's <c>Database</c>.
    /// </summary>
    /// <remarks>
    /// On a Fabric SQL endpoint the database IS the item — a lakehouse or warehouse of that name — so the
    /// default is exact rather than a heuristic. Overriding it is the interesting case and stays supported:
    /// <c>API_ITEM</c> (or a per-call <c>item :=</c>) points the functions at a DIFFERENT item from the one you
    /// query, which is how a project attached to a Warehouse refreshes a Lakehouse's SQL endpoint.
    /// </remarks>
    private string? ResolveApiItem()
        => _fabricItem.Length > 0
               ? _fabricItem
               : FabricSqlEndpointHost.DatabaseFromConnectionString(_baseConnectionString);

    /// <summary>
    /// Whether this connection targets <b>Fabric</b> — the gate for registering the <c>fabric.*</c> functions,
    /// mirroring the Delta catalog's <c>IsOneLake</c> check: off Fabric they have no workspace, no item and no
    /// REST endpoint, so advertising them would put functions in the catalog that can only fail.
    /// </summary>
    /// <remarks>
    /// ⚠ Deliberately NOT <c>ServerProfile.IsWarehouse</c>, which is the obvious-looking choice and is wrong:
    /// <c>EngineEdition == 11</c> covers Fabric Warehouse, the Lakehouse SQL endpoint AND <b>Synapse
    /// serverless</b>, so it would advertise Fabric functions on a Synapse attach. The host is what actually
    /// identifies the platform. It also costs no connection — <c>IsWarehouse</c> would force profile detection
    /// at ATTACH, turning function registration into a round trip.
    /// </remarks>
    internal static bool IsFabricEndpoint(string connectionString)
    {
        string host;
        try
        {
            host = new SqlConnectionStringBuilder(connectionString).DataSource;
        }
        catch (Exception)
        {
            return false; // unparseable: SqlClient reports the real error at connect
        }
        // Strip a "tcp:" prefix and any ,port / \instance suffix before matching the domain.
        int comma = host.IndexOfAny(new[] { ',', '\\' });
        if (comma >= 0) host = host.Substring(0, comma);
        host = host.Trim();
        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host.Substring(4);
        // Covers every Fabric SQL surface: <id>.datawarehouse.fabric.microsoft.com (Warehouse + Lakehouse SQL
        // endpoint) and <id>.database.fabric.microsoft.com (Fabric SQL database). Matched on the domain SUFFIX
        // rather than an exact middle segment so a new surface under the same domain is not silently excluded.
        return host.EndsWith(".fabric.microsoft.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Expands a <see cref="CatalogFunctionSet.AllSchemas"/> ("__all__") declaration across this catalog's
    /// schemas — the every-schema registration the <c>fabric_*</c> set uses, so <c>w.dbo.fabric_*</c> resolves
    /// the same way it does on a Delta attach.
    /// </summary>
    /// <remarks>
    /// <para>This USED to throw: the provider's own declarations all name a concrete schema, and the functions
    /// stream is built as T-SQL with — at the time — no catalog instance in scope. Hosting the Fabric set here
    /// gave the sentinel a real caller, so the enumeration is now implemented rather than refused.</para>
    /// <para>Costs one extra metadata query, and ONLY when some declaration actually uses the sentinel: the
    /// callback is invoked lazily by <c>Declarations</c> for exactly that reason, so a non-Fabric attach (whose
    /// declarations all name a schema) never runs it. <c>schema_filter</c> is applied, so a function is not
    /// declared in a schema the catalog does not surface.</para>
    /// </remarks>
    private IReadOnlyList<SchemaPath> ExpandAllSchemas()
    {
        var names = new List<SchemaPath>();
        foreach (var row in ReadMetadataRows(SchemasSql, 1))
        {
            if (row[0] is { } name && (_schemaFilter is null || _schemaFilter.IsMatch(name)))
            {
                names.Add(name);
            }
        }
        return names;
    }

    private readonly string _baseConnectionString;   // user connstr (no MARS); basis for the finalized string
    private readonly string? _accessToken;
    // Server capability profile, detected lazily on the first connection (see docs/warehouse-support.md).
    // Probed on a NON-MARS connection (Synapse/Fabric reject a MARS connection outright), after which the
    // working connection string re-enables MARS only when the engine supports it.
    private volatile ServerProfile? _profile;
    // BOTH finalized in EnsureProfile — the SERVER's capability is a property of the server and is cached
    // once, but WHICH of these a connection uses is decided per connection, from the opening SESSION's
    // `mssql_mars` (see EffectiveMars). Two strings rather than one rebuilt per open: SqlClient pools BY
    // connection string, so a stable pair gives two pools instead of a new pool per open.
    private string? _connectionStringMars;
    private string? _connectionStringNoMars;
    private readonly object _profileLock = new();

    // Provider-owned ATTACH options (parsed from open_catalog's options_json; docs/provider-extensibility.md §3).
    // schema_filter/table_filter (icase regex, substring match) are applied in GetMetadata so discovery returns
    // only matches; _isolationLevel is this catalog's default SQL isolation for table-in-out sessions (a SET
    // mssql_isolation_level overrides it, resolved in InOutBind).
    private readonly Regex? _schemaFilter;
    private readonly Regex? _tableFilter;
    // function_filter (icase regex on the routine NAME) gates which discovered scalar UDFs / TVFs / procs
    // register — symmetric with table_filter (which is table-only). Applied to the Functions discovery in C#
    // (schema_filter already gates functions by schema on the C++ side).
    private readonly Regex? _functionFilter;
    private readonly string _isolationLevel = "";
    // ATTACH option `read_isolation '<level>'` (unset = OFF = the shipped behaviour). Set, it makes ordinary
    // scans inside a DuckDB transaction run on that transaction's pinned connection, which is then opened at
    // this level — the opt-in for cross-statement read stability. ⚠ DISTINCT from _isolationLevel above, which
    // scopes table-in-out sessions only; reusing that one would have switched this on for anyone who had ever
    // set it, and the cost (a held connection + open transaction for the transaction's life) must be asked for.
    private readonly string _readIsolation = "";
    // ATTACH option `copy_into_staging <location>` (default unset = SqlBulkCopy). The storage location this
    // catalog may stage temporary parquet in, which is also the opt-in for the COPY INTO load path — see
    // ResolveCopyIntoStaging and WarehouseCopyInto. Validated at ATTACH so a typo fails there.
    private readonly string _copyIntoStaging = "";
    // ATTACH option `mars auto|true|false` (unset => auto). Outranked by a SET mssql_mars, like every other
    // behaviour option here. Kept as the raw string so one parser validates both surfaces.
    private readonly string? _mars;

    // ATTACH option `materialize true|false` (default true). See ResolveMaterialize; a SET mssql_materialize
    // overrides it per session, the same precedence as isolation_level and command_timeout.
    private readonly bool? _materialize;
    // ATTACH option `keep_nulls true|false` (default TRUE). See ResolveKeepNulls; a SET mssql_keep_nulls
    // overrides it per session, the same precedence as materialize and isolation_level.
    private readonly bool? _keepNulls;
    // ATTACH option `result_set_caching true|false` (default TRUE). See ResolveResultSetCaching; a SET
    // mssql_result_set_caching overrides it per session.
    private readonly bool? _resultSetCaching;
    // ATTACH option `session_context '<json object>'` — a fixed tag for this catalog; a SET
    // mssql_session_context overrides it per session. Validated at ATTACH. See ResolveSessionContextText.
    private readonly string? _sessionContext;
    // ATTACH option `remote_pushdown` (default TRUE since 2026-10-27) — see CapabilitiesJson. On by default because a
    // query the translator cannot write exactly is declined and runs locally as before, while a declined default would
    // leave patterns like `x = (SELECT MAX(x) FROM t)` as full scans (DuckLake: every commit linearly dearer).
    // FABRICATOR_REMOTE_PUSHDOWN sets the default for an ATTACH that does not name the option, which is how
    // scripts/run-suites.sh runs the routing suites a second time with pushdown off.
    private readonly bool _remotePushdown = DefaultRemotePushdown();
    // ATTACH option `dynamic_filters` (default TRUE): declare `superset_filter_pushdown`, so the host lets DuckDB push
    // table filters — a hash join's runtime filter on the build side's keys among them — into this catalog's scans,
    // renders them into the WHERE as a superset and re-applies them to the rows (docs/duckdb-2.0-remote-execution.md
    // §5). `false` keeps the scans as before: filters stay above them.
    private readonly bool _dynamicFilters = true;
    // ATTACH option `pushdown_boundary` ('none' | 'cte', default 'none'): with 'cte' a CTE reading this catalog alone
    // goes to the server as its own query and the statement around it runs in DuckDB, streaming from that query — so
    // the server delivers the joined and filtered rows and DuckDB computes the rest. A session SET of
    // fabricator_pushdown_boundary wins over it (docs/duckdb-2.0-remote-execution.md §4.29).
    private readonly string _pushdownBoundary = "none";

    private static bool DefaultRemotePushdown()
    {
        string? env = Environment.GetEnvironmentVariable("FABRICATOR_REMOTE_PUSHDOWN");
        return string.IsNullOrEmpty(env) || ParseRemotePushdown(env, "FABRICATOR_REMOTE_PUSHDOWN");
    }

    // ⚠ Strict: an unknown spelling used to read as OFF; with the default now ON a typo of 'false' would
    // silently leave pushdown running, so anything but true/false/1/0 throws.
    private static bool ParseRemotePushdown(string value, string source) => value.Trim().ToLowerInvariant() switch
    {
        "true" or "1" => true,
        "false" or "0" => false,
        _ => throw new ArgumentException($"{source} must be 'true' or 'false', got '{value}'"),
    };
    // ATTACH option `command_timeout <seconds>` (0 = infinite, default): the catalog default SqlCommand.CommandTimeout
    // for scans/DML/bulk. A SET mssql_command_timeout overrides it per session (ResolveCommandTimeout).
    private readonly int _commandTimeout;
    // ATTACH option `add_identity true`: created tables get an auto BIGINT IDENTITY surrogate key (<table>_id)
    // when none is otherwise specified. The mssql_add_identity SET setting overrides this per session (turn OFF
    // for fact tables that don't need a surrogate key). Resolved by ResolveAddIdentity().
    private readonly bool _addIdentityOnCreate;
    // ATTACH option `hidden_rowid true`: a table created WITHOUT any key (no PRIMARY KEY, no UNIQUE, no IDENTITY)
    // gets a BIGINT IDENTITY column named HiddenRowIdColumn that DuckDB never sees. It serves as the table's row
    // id, so UPDATE/DELETE work on keyless tables. ⚠ It must be HIDDEN, not merely added: a client that inserts
    // positionally (INSERT INTO t VALUES (...) without a column list — DuckLake does this on its metadata
    // tables) fails with "table has N columns but M values were supplied" on any extra visible column.
    private readonly bool _hiddenRowId;
    // Ambient Fabric-notebook credential (token-service-backed, refreshing) — set in the ctor when the
    // connstr carries no credential AND the process runs on Fabric compute. Applied per connection open via
    // SqlConnection.AccessTokenCallback (so tokens refresh, unlike the static _accessToken).
    private readonly Fabricator.Bridge.FabricNotebookCredential? _fabricAmbientCredential;
    // Fabric REST credential fields carried from the ATTACH secret (null ⇒ the ambient chain). Distinct from
    // _accessToken / _fabricAmbientCredential above, which authenticate SQL: those are SQL-audience and cannot
    // call the Fabric API. See SqlServerFabricCredential.
    private readonly IReadOnlyDictionary<string, string>? _fabricCredFields;
    // ATTACH options `workspace` / `item`: the Fabric workspace and item the catalog-bound fabric_* functions
    // act on by default. A Fabric SQL connection string does not name either (its host is an opaque routing
    // GUID), so unlike a OneLake Delta root there is nothing to derive them from — they are supplied, or the
    // functions' `workspace :=` / `item :=` named parameters become required. See docs/fabric-api-functions.md §9h.
    private readonly string _fabricWorkspace = "";
    private readonly string _fabricItem = "";

    public SqlServerCatalog(string connectionString, string optionsJson)
    {
        // Empty connection string is rejected early with a clear message.
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("fabricator: empty connection string", nameof(connectionString));
        }
        // A `mssql://[user[:password]@]host[:port]/database[?encrypt=..&trustservercertificate=..]`
        // URI is translated to a SqlClient connection string (SqlClient can't parse it).
        if (connectionString.StartsWith("mssql://", StringComparison.OrdinalIgnoreCase))
        {
            connectionString = ParseMssqlUri(connectionString);
        }

        // The Fabric REST credential marker is stripped FIRST: the access-token marker below claims everything
        // after itself as the token, so the two only compose in this order (SqlServerFabricCredential).
        (connectionString, _fabricCredFields) = SqlServerFabricCredential.Extract(connectionString);

        int idx = connectionString.IndexOf(AccessTokenKeyword, StringComparison.OrdinalIgnoreCase);
        string connStr;
        if (idx >= 0)
        {
            // Everything after the keyword is the token (the builder appends it last).
            _accessToken = connectionString.Substring(idx + AccessTokenKeyword.Length);
            connStr = connectionString.Substring(0, idx);
        }
        else
        {
            connStr = connectionString;
        }
        // Ambient Fabric-notebook auth: on Fabric compute (token service present) a connstr that carries NO
        // credential — bare, or an explicit Authentication=Active Directory Default (which SqlClient would
        // run through DefaultAzureCredential, PROVEN sourceless on Fabric compute) — switches to a REFRESHING
        // AccessTokenCallback minting SQL-audience tokens from the Fabric token service (the session's
        // executing identity: interactive user / pipeline SP / workspace identity). Strictly gated: never
        // engages off-Fabric or when any credential (token, password, integrated, other AD modes) is given.
        if (_accessToken is null && Fabricator.Bridge.FabricNotebookCredential.IsAvailable)
        {
            try
            {
                var probe = new SqlConnectionStringBuilder(connStr);
                bool noCredential = probe.Password.Length == 0 && probe.UserID.Length == 0 &&
                                    !probe.IntegratedSecurity &&
                                    probe.Authentication is SqlAuthenticationMethod.NotSpecified
                                        or SqlAuthenticationMethod.ActiveDirectoryDefault;
                if (noCredential)
                {
                    probe.Remove("Authentication");
                    connStr = probe.ConnectionString;
                    _fabricAmbientCredential = new Fabricator.Bridge.FabricNotebookCredential();
                }
            }
            catch
            {
                // unparseable connstr — leave it untouched; SqlClient reports the real error at connect
            }
        }
        // Defer the MARS decision to first-connection profile detection: MARS is forced only when the
        // engine supports it (box SQL Server / Azure SQL DB), since Synapse/Fabric reject a MARS
        // connection outright. See EnsureProfile + docs/transactions.md (read-your-writes on the pinned
        // connection requires MARS so a scan reader and DML coexist).
        _baseConnectionString = connStr;

        // Parse the provider-owned ATTACH options (a flat JSON object of strings). Keys are matched
        // case-insensitively; unknown keys are ignored (forward-compat). A bad filter regex fails ATTACH
        // here with a clean message (the former C++ ValidateCatalogFilters).
        if (!string.IsNullOrEmpty(optionsJson))
        {
            using var doc = JsonDocument.Parse(optionsJson);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string val = prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : "";
                switch (prop.Name.ToLowerInvariant())
                {
                    case "schema_filter": _schemaFilter = CompileFilter("schema_filter", val); break;
                    case "table_filter": _tableFilter = CompileFilter("table_filter", val); break;
                    case "function_filter": _functionFilter = CompileFilter("function_filter", val); break;
                    case "isolation_level": _isolationLevel = val; break;
                    // Validated HERE so a typo fails the ATTACH, not the first SELECT inside a transaction —
                    // by then the statement that fails is not the one that named the option.
                    case "read_isolation":
                        ParseIsolationLevel(val);
                        _readIsolation = val;
                        break;
                    // Validated at ATTACH for the same reason: a mistyped staging location would otherwise
                    // surface at the first large INSERT, as a storage error naming a path the statement did
                    // not mention. Parse throws with the accepted spellings.
                    case "copy_into_staging":
                        OneLakeStagingLocation.Parse(val);
                        _copyIntoStaging = val;
                        break;
                    case "materialize":
                        _materialize = !(string.Equals(val, "false", StringComparison.OrdinalIgnoreCase) || val == "0");
                        break;
                    case "keep_nulls":
                        _keepNulls = !(string.Equals(val, "false", StringComparison.OrdinalIgnoreCase) || val == "0");
                        break;
                    case "result_set_caching":
                        _resultSetCaching = ParseRemotePushdown(val, "result_set_caching");
                        break;
                    // Validated here so a malformed tag fails the ATTACH that names it, not the first query.
                    case "session_context":
                        ParseSessionContext(val, "session_context ATTACH option");
                        _sessionContext = val;
                        break;
                    // ATTACH option `remote_pushdown true` (default false): let DuckDB's remote optimizer push a
                    // whole SELECT (aggregate / GROUP BY over one table) to the server. Read ONCE here because
                    // DuckDB latches it at ATTACH — it counts remote catalogs when the database is attached.
                    case "remote_pushdown":
                        _remotePushdown = ParseRemotePushdown(val, "remote_pushdown");
                        break;
                    case "dynamic_filters":
                        _dynamicFilters = ParseRemotePushdown(val, "dynamic_filters");
                        break;
                    case "pushdown_boundary":
                        _pushdownBoundary = val.Trim().ToLowerInvariant() switch
                        {
                            "none" or "cte" => val.Trim().ToLowerInvariant(),
                            _ => throw new ArgumentException($"pushdown_boundary must be 'none' or 'cte', got '{val}'"),
                        };
                        break;
                    // ⚠ ADDED WITH CHANGE B, and it RESTORES a capability that change would otherwise have
                    // removed. MARS used to be frozen per catalog at its first connect, so attaching twice
                    // under different `SET mssql_mars` values was the way to get two catalogs on different
                    // modes. Resolving per connection makes MARS a SESSION property, under which those two
                    // attaches are identical — so the per-catalog form has to be expressible directly.
                    // Validated here, at ATTACH, rather than at the first connection that uses it.
                    case "mars":
                        ParseMarsMode(val); // throws on a bad spelling
                        _mars = val;
                        break;
                    case "command_timeout":
                        if (int.TryParse(val, out var ctSecs) && ctSecs >= 0) { _commandTimeout = ctSecs; }
                        break;
                    case "add_identity":
                        _addIdentityOnCreate = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase) || val == "1";
                        break;
                    case "hidden_rowid":
                        _hiddenRowId = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase) || val == "1";
                        break;
                    // API_WORKSPACE / API_ITEM: the workspace and item the `fabric.*` REST functions act on.
                    // ⚠ NAMED FOR THE API, NOT FOR THE ATTACH, and that distinction is the point. They do NOT
                    // change what you attached — the SQL catalog still comes from the connection string's
                    // Database. Two attaches differing only in API_ITEM expose IDENTICAL tables; the option is
                    // invisible until a fabric.* function runs. The earlier names (`WORKSPACE`/`ITEM`) read as
                    // if they selected the attach target, which is what made them confusing.
                    // Both are OPTIONAL: omitted, they are inferred from the connection string (see
                    // ResolveApiWorkspace / ResolveApiItem). Supplying one is an OVERRIDE, which is a real
                    // feature — one attach can drive a different lakehouse's endpoint.
                    case "api_workspace": _fabricWorkspace = val; break;
                    case "api_item": _fabricItem = val; break;
                    // ⚠ THE OLD NAMES MUST FAIL LOUDLY, NOT BE IGNORED. Unknown ATTACH keys are dropped for
                    // forward-compat (see the comment above), so leaving `workspace`/`item` unhandled would
                    // make an existing script SILENTLY change behaviour: the option is discarded and the
                    // functions fall back to the inferred defaults, which for `item` is the connstr's Database
                    // — a DIFFERENT item, with no error. Since the point of these options is to target another
                    // item, that silent switch would redirect a refresh at the wrong lakehouse. Erroring turns
                    // a wrong-target bug into a one-line edit.
                    case "workspace":
                    case "item":
                        throw new NotSupportedException(
                            $"ATTACH option '{prop.Name}' was renamed to 'api_{prop.Name.ToLowerInvariant()}' "
                            + "— it scopes the fabric.* REST FUNCTIONS, not the attach itself (the catalog still "
                            + "comes from the connection string's Database). Both are now OPTIONAL: the "
                            + "workspace is decoded from the endpoint host and the item defaults to Database, so "
                            + "you may simply drop it unless you are deliberately targeting a different item.");
                }
            }
        }
    }

    // Compiles an ATTACH filter pattern (icase regex, unanchored substring match — parity with the former
    // C++ CatalogFilters std::regex_search). Empty => no filter. A bad pattern => a clean ATTACH error.
    private static Regex? CompileFilter(string key, string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return null;
        }
        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"fabricator: invalid {key} regex '{pattern}': {ex.Message}");
        }
    }

    // Translates a mssql://[user[:password]@]host[:port]/database[?params] URI into
    // a Microsoft.Data.SqlClient connection string. Mirrors the C++ mssql extension:
    // user/password before the LAST '@' (passwords may contain unencoded '@'), all
    // components percent-decoded; encrypt/trustservercertificate query params honored
    // (TLS on by default for compatibility).
    internal static string ParseMssqlUri(string uri)
    {
        string rest = uri.Substring("mssql://".Length);
        string query = "";
        int q = rest.IndexOf('?');
        if (q >= 0)
        {
            query = rest.Substring(q + 1);
            rest = rest.Substring(0, q);
        }

        var builder = new SqlConnectionStringBuilder();
        int at = rest.LastIndexOf('@');
        if (at >= 0)
        {
            string userInfo = rest.Substring(0, at);
            rest = rest.Substring(at + 1);
            int colon = userInfo.IndexOf(':');
            if (colon >= 0)
            {
                builder["User ID"] = Uri.UnescapeDataString(userInfo.Substring(0, colon));
                builder["Password"] = Uri.UnescapeDataString(userInfo.Substring(colon + 1));
            }
            else
            {
                builder["User ID"] = Uri.UnescapeDataString(userInfo);
            }
        }

        int slash = rest.IndexOf('/');
        string hostPort = rest;
        if (slash >= 0)
        {
            hostPort = rest.Substring(0, slash);
            builder["Database"] = Uri.UnescapeDataString(rest.Substring(slash + 1));
        }
        // host:port -> "host,port" (split at the last ':')
        int hostColon = hostPort.LastIndexOf(':');
        builder.DataSource = hostColon >= 0
            ? hostPort.Substring(0, hostColon) + "," + hostPort.Substring(hostColon + 1)
            : hostPort;

        bool encryptSet = false, trustSet = false;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq < 0)
            {
                continue;
            }
            string key = Uri.UnescapeDataString(part.Substring(0, eq)).ToLowerInvariant();
            string val = Uri.UnescapeDataString(part.Substring(eq + 1));
            switch (key)
            {
                case "encrypt":
                case "ssl":
                case "use_ssl":
                    builder["Encrypt"] = val; encryptSet = true; break;
                case "trustservercertificate":
                    builder["TrustServerCertificate"] = val; trustSet = true; break;
                // schema_filter/table_filter/authenticator/... are accepted but not wired.
            }
        }
        if (!encryptSet)
        {
            builder["Encrypt"] = "True";
        }
        if (!trustSet)
        {
            builder["TrustServerCertificate"] = "True";
        }
        return builder.ConnectionString;
    }

    // The connected engine's capability profile (detected once, on first connection).
    internal ServerProfile Profile
    {
        get { EnsureProfile(); return _profile!; }
    }

    // Detect the server profile on first use and build BOTH working connection strings. Probed on a NON-MARS
    // connection so Synapse/Fabric (which reject a MARS connection) can be classified.
    //
    // One-time per catalog, and that is right for the PROFILE — it describes the server. It is NOT right for
    // the MARS choice, which is why that no longer happens here: `mssql_mars` is session-scoped, so which of
    // the two strings a connection uses is decided per connection, at open time (see OpenConnection).
    private void EnsureProfile()
    {
        if (_profile is not null)
        {
            return;
        }
        lock (_profileLock)
        {
            if (_profile is not null)
            {
                return;
            }
            // Probe MARS-free regardless of what the user put in the connection string: Synapse/Fabric
            // reject a MARS connection outright, so detection must not ride one.
            using var probe = OpenRaw(
                new SqlConnectionStringBuilder(_baseConnectionString) { MultipleActiveResultSets = false }.ConnectionString);
            probe.Open();
            var profile = ServerProfile.Detect(probe);
            // mssql_mars (provider setting) is tri-state: auto (default) => the engine's capability
            // (profile.SupportsMars); true/false force it. Forcing MARS on an engine that rejects it
            // (Fabric/Synapse) is the user's choice — it fails loudly at connect.
            _connectionStringMars =
                new SqlConnectionStringBuilder(_baseConnectionString) { MultipleActiveResultSets = true }.ConnectionString;
            _connectionStringNoMars =
                new SqlConnectionStringBuilder(_baseConnectionString) { MultipleActiveResultSets = false }.ConnectionString;
            _profile = profile; // volatile write last → publishes both strings to fast-path readers
        }
    }

    /// <summary>
    /// The MARS mode a connection opened NOW would get: <c>mssql_mars</c> resolved against the server's
    /// capability, read from the CURRENT session each time.
    /// </summary>
    /// <remarks>
    /// ⚠ NOT CACHED, and that is the whole of change B. It used to be resolved once per catalog in
    /// <see cref="EnsureProfile"/>, which made `SET mssql_mars` after the ATTACH a SILENT no-op — the README
    /// had to tell users to set it first, and a catalog is shared by every DuckDB connection, so even a
    /// correctly-ordered SET applied to everyone. Session-scoped settings (ABI v69) made that the last
    /// setting still baked at first connect; every other one is already read at use time.
    /// </remarks>
    private bool EffectiveMars() => ResolveMarsMode(Profile);

    /// <summary>
    /// The MARS mode that governs the AMBIENT DuckDB transaction: the PINNED connection's own mode when one
    /// exists, else what a fresh connection would get.
    /// </summary>
    /// <remarks>
    /// ⚠ THE DISTINCTION IS LOAD-BEARING, and using <see cref="EffectiveMars"/> at the routing sites instead
    /// would be a correctness bug rather than an imprecision. A pinned connection's MARS mode was fixed when
    /// it was opened; the routing questions ("may this scan reuse the pinned connection?", "can it block on
    /// this transaction's own locks?") are about THAT connection, not about one we might open later. They
    /// differ exactly when a session changes `mssql_mars` mid-transaction — which is meaningless as a
    /// request, but must not be allowed to reroute a scan onto a connection that cannot take it: on a
    /// no-MARS pinned connection that is limitation 1.15's UNBOUNDED HANG, not an error.
    /// </remarks>
    private bool TxnMars()
    {
        long txnId = AmbientTransaction.Current;
        if (txnId != 0 && _txns.TryGet(txnId) is { } state)
        {
            lock (state)
            {
                if (state.Connection is not null)
                {
                    return state.MarsEnabled;
                }
            }
        }
        return EffectiveMars();
    }

    // mssql_mars: "auto"/empty => the engine default (profile.SupportsMars); "true"/"false" force it.
    // A genuinely unknown value throws. When MARS is off, reads never reuse the pinned write connection
    // (no read-your-writes) — they take a fresh pooled connection (see ExecuteQuery), which is what makes
    // a non-MARS warehouse (Fabric/Synapse) work: an open scan reader and DML can't coexist on one
    // non-MARS connection. See docs/transactions.md + docs/warehouse-support.md.
    private bool ResolveMarsMode(ServerProfile profile)
    {
        // SET wins over the ATTACH option, matching materialize / read_isolation / copy_into_staging.
        var v = ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName, "mssql_mars");
        if (string.IsNullOrWhiteSpace(v))
        {
            v = _mars;
        }
        return ParseMarsMode(v) ?? profile.SupportsMars;
    }

    /// <summary>
    /// Parses an `mssql_mars` / ATTACH `mars` value. Null (and `auto`) mean "the engine's capability";
    /// anything unrecognised THROWS rather than silently meaning auto.
    /// </summary>
    /// <remarks>Shared by the setting and the ATTACH option so the two cannot accept different spellings —
    /// and so the option is validated AT ATTACH, where the mistake is, rather than at the first connection
    /// that happens to use it.</remarks>
    private static bool? ParseMarsMode(string? v) =>
        (v ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "" or "auto" => null,
            "true" or "on" or "1" or "yes" => true,
            "false" or "off" or "0" or "no" => false,
            _ => throw new ArgumentException($"fabricator: invalid mssql_mars '{v}' (expected auto | true | false)"),
        };

    // Builds a connection on a specific connection string, applying an Azure access token when one was
    // supplied via the secret (Entra "bring-your-own-token" auth). Does NOT trigger profile detection
    // (used by the detection probe itself).
    private SqlConnection OpenRaw(string connectionString)
    {
        var connection = new SqlConnection(connectionString);
        // The session context is resolved HERE, on the caller's thread and therefore in its settings session,
        // and applied the moment the connection opens — StateChange fires for Open() and OpenAsync() alike, so
        // every one of the call sites that open a connection is covered without touching them.
        var contextText = ResolveSessionContextText();
        if (contextText is not null)
        {
            var pairs = ParseSessionContext(contextText, "mssql_session_context");
            connection.StateChange += (_, e) =>
            {
                if (e.CurrentState == ConnectionState.Open && e.OriginalState != ConnectionState.Open)
                {
                    ApplySessionContext(connection, null, pairs);
                }
            };
        }
        if (_accessToken is not null)
        {
            connection.AccessToken = _accessToken;
        }
        else if (_fabricAmbientCredential is not null)
        {
            var cred = _fabricAmbientCredential;
            connection.AccessTokenCallback = async (_, ct) =>
            {
                var token = await cred.GetTokenAsync(
                    new Azure.Core.TokenRequestContext(new[] { Fabricator.Bridge.FabricCredentialResolver.SqlScope }),
                    ct).ConfigureAwait(false);
                return new SqlAuthenticationToken(token.Token, token.ExpiresOn);
            };
        }
        return connection;
    }

    // Creates a connection on the finalized (profile-aware) connection string, detecting the server
    // profile on first use.
    private SqlConnection OpenConnection() => OpenConnection(out _);

    /// <summary>
    /// Opens a connection on the profile-aware string, reporting which MARS mode it got. The opening SESSION
    /// decides (see <see cref="EffectiveMars"/>); a transaction's PINNED connection records the answer in
    /// <see cref="SqlServerTransaction.MarsEnabled"/> so the routing keeps asking about the connection in play.
    /// </summary>
    private SqlConnection OpenConnection(out bool marsEnabled)
    {
        EnsureProfile(); // explicit: the strings below are null until it has run
        marsEnabled = EffectiveMars();
        return OpenRaw(marsEnabled ? _connectionStringMars! : _connectionStringNoMars!);
    }

    // ---- Transaction state (per DuckDB transaction) ---------------------------
    // Each concurrent DuckDB transaction (keyed by its global_transaction_id, carried per-thread via
    // AmbientTransaction) gets its OWN pinned provider connection + SqlTransaction, opened lazily on the
    // first write. This is what makes concurrent writes — e.g. dbt --threads N building several models at
    // once, each in its own explicit BEGIN/COMMIT — correct: they no longer collapse onto one shared,
    // non-thread-safe SqlConnection (which produced error 595). Reads in a transaction reuse that
    // transaction's connection (read-your-writes); reads with no active transaction take a fresh pooled
    // connection. Matches the native mssql-extension's per-MSSQLTransaction connection model. See
    // docs/transaction-concurrency.md.
    private sealed class SqlServerTransaction : ITransaction
    {
        public SqlServerTransaction(long id) => Id = id;

        public long Id { get; }

        /// <summary>
        /// Explicit user BEGIN..COMMIT (v60 is_explicit; the ambient id is set by set_active_txn right
        /// before begin_transaction). Consulted by the external-table INSERT/DML routing and the session
        /// tag: inside an explicit transaction a write to an external Delta table parks its Delta commit until
        /// COMMIT (<see cref="External"/>), while a parquet INSERT is refused (autocommit only). Was a second id-keyed dictionary (`_explicitTxns`) before slice 4a put
        /// it ON the transaction.
        /// </summary>
        public bool IsExplicit { get; set; }

        public SqlConnection? Connection;
        public SqlTransaction? Transaction;

        /// <summary>
        /// True when <see cref="Connection"/> may be at an isolation level other than READ COMMITTED when the
        /// transaction ends: it began at another level (<c>mssql_isolation_level</c> / the ATTACH option), or a user
        /// batch naming ISOLATION ran on it. <see cref="Complete"/> then resets it before the pool gets it back —
        /// the level outlives the transaction and sp_reset_connection does not restore it. Never set on a
        /// warehouse engine.
        /// </summary>
        public bool IsolationMayHaveChanged;

        /// <summary>
        /// True once SQL Server has ended the provider transaction ON ITS OWN and rolled its work back — a
        /// deadlock victim, an error that aborts the transaction (XACT_ABORT, some severities), a raw ROLLBACK
        /// through <c>fabricator_exec</c>. SqlClient then "zombies" the <see cref="SqlTransaction"/>
        /// (<c>Connection</c> reads null).
        /// </summary>
        /// <remarks>
        /// ⚠⚠ WHY IT MUST BE CHECKED BEFORE EVERY USE OF THE PINNED CONNECTION: a <c>SqlCommand</c> handed a
        /// zombied transaction does NOT fail — SqlClient drops the transaction and runs the command in AUTOCOMMIT.
        /// MEASURED 2026-11-19: <c>BEGIN; UPDATE …; fabricator_exec('ROLLBACK TRANSACTION'); UPDATE …; DELETE …;
        /// ROLLBACK</c> left the second UPDATE and the DELETE COMMITTED, i.e. the user's ROLLBACK undid nothing.
        /// The parallel dbt ALTER failure was the same thing with a deadlock as the cause: every statement after
        /// it ran outside any transaction. (SqlBulkCopy already refuses a zombied transaction; plain commands
        /// do not.)
        /// </remarks>
        public bool EndedByServer => Transaction is { Connection: null };

        public const string EndedByServerMessage =
            "SQL Server ended this transaction on its own and rolled back its work (for example as a deadlock " +
            "victim, or after an error that aborts a transaction); no further statement can run in it. " +
            "ROLLBACK and run the transaction again.";

        /// <summary>Refuses to hand out a connection whose transaction SQL Server has already rolled back (see
        /// <see cref="EndedByServer"/>). Call under the lock on this instance, before returning
        /// <see cref="Connection"/>.</summary>
        public void ThrowIfEndedByServer()
        {
            if (EndedByServer)
            {
                throw new InvalidOperationException(EndedByServerMessage);
            }
        }

        /// <summary>
        /// The MARS mode <see cref="Connection"/> was opened with. Meaningless while Connection is null.
        /// </summary>
        /// <remarks>
        /// ⚠ Recorded rather than re-derived because `mssql_mars` is session-scoped and read per open (change
        /// B): re-resolving it later could answer differently from what this connection actually has, and the
        /// routing decisions it feeds are about THIS connection — a scan sent to a no-MARS pinned connection
        /// on the strength of a MARS-on answer is limitation 1.15's unbounded hang.
        /// </remarks>
        public bool MarsEnabled;
        // The session-context JSON the pinned connection currently carries (see RefreshPinnedSessionContext).
        public string? SessionContextText;

        /// <summary>
        /// Tables this transaction has written, keyed <c>[schema].[table]</c>; the value is true when the
        /// write changed the SCHEMA (DDL). Read by <see cref="EnsureScanCannotSelfBlock"/> — with MARS off a
        /// scan takes a POOLED connection, so reading a table this same transaction has written on its
        /// PINNED connection waits on locks only that transaction can release, and it cannot release them
        /// because it is blocked waiting for the scan. Guarded by the lock on this instance, like the rest.
        /// </summary>
        public readonly Dictionary<string, bool> Touched = new(System.StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Serializes execute+drain on <see cref="Connection"/> for the no-MARS <c>mssql_read_isolation</c>
        /// path, where several of a statement's scans share this one connection and it admits a single reader.
        /// ⚠ A SEPARATE object from the instance lock ON PURPOSE: it is held for a whole query, and the
        /// instance lock guards short field reads that must not queue behind one.
        /// </summary>
        public readonly object ExecGate = new();

        /// <summary>
        /// Writes to external Delta tables inside this explicit transaction: data files written and deletes
        /// buffered, the Delta commits parked until COMMIT. Created on the first such write; null otherwise.
        /// </summary>
        public ExternalDeltaSession? External;

        /// <summary>
        /// Metadata schemas in which this transaction inserted DuckLake columns or data files: checked against the
        /// Delta mirror right before COMMIT, when DuckLake's whole commit is in (it writes a data file BEFORE its
        /// snapshot row, so a check at the insert itself saw half of it). Guarded by the lock on this instance.
        /// </summary>
        public HashSet<string>? DuckLakeChecks;

        /// <summary>
        /// Commit/roll back the provider transaction (no-op if no write ever pinned one) and release the
        /// connection. Called once, after removal from the manager; fields are nulled so a later
        /// best-effort <see cref="Dispose"/> (catalog teardown) cannot double-commit.
        /// </summary>
        public void Complete(bool commit)
        {
            try
            {
                if (Transaction is not null)
                {
                    if (EndedByServer)
                    {
                        // Already rolled back by the server: nothing to roll back, and a COMMIT must not
                        // look like it succeeded (SqlClient's own error here names no cause).
                        if (commit)
                        {
                            throw new InvalidOperationException(EndedByServerMessage);
                        }
                    }
                    else if (commit)
                    {
                        Transaction.Commit();
                    }
                    else
                    {
                        Transaction.Rollback();
                    }
                }
            }
            finally
            {
                Transaction?.Dispose();
                if (IsolationMayHaveChanged && Connection is not null)
                {
                    SqlServerSnapshotStream.RestoreReadCommitted(Connection);
                }
                Connection?.Dispose();
                Transaction = null;
                Connection = null;
            }
        }

        public void Dispose()
        {
            External?.Rollback();
            External = null;
            Complete(commit: false);
        }
    }

    /// <summary>Records that the ambient transaction has written <paramref name="tableName"/>, so a later
    /// scan of it can be refused rather than deadlocking (see <see cref="EnsureScanCannotSelfBlock"/>).
    /// No-op outside a transaction that has pinned a connection.</summary>
    /// <remarks>⚠ INCOMPLETE BY CONSTRUCTION, in the SAFE direction: a write issued through raw
    /// <c>fabricator_exec</c> (<see cref="ExecuteNonQuery"/>) names no table we can see, so a scan of a table
    /// written that way is NOT refused and still hangs as before. Every path that knows its table records
    /// here; a missed one costs the old behaviour, never a wrong refusal.</remarks>
    private void RecordTouch(string schemaName, string tableName, bool schemaChanged = false)
    {
        long txnId = AmbientTransaction.Current;
        if (txnId == 0)
        {
            return;
        }
        // ⚠ GetOrCreate, NOT TryGet: every caller records BEFORE its BeginWrite(), so on the transaction's
        // FIRST write no state exists yet and a lookup would silently record nothing — the tracking would be
        // dead for exactly the write that creates the hazard. BeginWrite's own GetOrCreate then finds this
        // entry and fills in the connection; a state with a null Connection is already handled everywhere
        // (the routing and the check both test it).
        var state = _txns.GetOrCreate(txnId);
        var key = $"{Quote(schemaName)}.{Quote(tableName)}";
        lock (state)
        {
            state.Touched[key] = state.Touched.TryGetValue(key, out var was) ? (was || schemaChanged) : schemaChanged;
        }
    }

    private readonly TransactionManager<SqlServerTransaction> _txns = new(id => new SqlServerTransaction(id));

    // The connection + provider transaction are pinned lazily on the first write (BeginWrite), keyed by the
    // ambient transaction id; begin only records explicitness — an explicit BEGIN creates the (empty)
    // transaction object to carry the flag, an autocommit statement creates nothing. A read-only autocommit
    // transaction therefore still never allocates state.
    public void BeginTransaction(bool isExplicit)
    {
        if (isExplicit && AmbientTransaction.Current != 0)
        {
            _txns.GetOrCreate(AmbientTransaction.Current).IsExplicit = true;
        }
    }

    public void CommitTransaction() => EndTransaction(AmbientTransaction.Current, commit: true);

    public void RollbackTransaction() => EndTransaction(AmbientTransaction.Current, commit: false);

    private void EndTransaction(long txnId, bool commit)
    {
        // The transaction's CDC watermark ends with it (it lives outside _txns: a read-only transaction has no state
        // there, and must not get some just for the pin).
        CdcReleasePin(txnId);
        // Remove BEFORE Complete — the manager's ordering contract (nothing can resolve a transaction that
        // is mid-completion, the read-state-after-remove class of bug made structural).
        var txn = _txns.Remove(txnId);
        if (txn is null)
        {
            return;
        }
        if (commit && txn.EndedByServer)
        {
            // Nothing of it survived on SQL Server, so nothing else may commit either (the parked external
            // Delta writes, the DuckLake mirror check).
            txn.Dispose();
            throw new InvalidOperationException(SqlServerTransaction.EndedByServerMessage);
        }
        var external = txn.External;
        txn.External = null;
        if (external is not null)
        {
            if (!commit)
            {
                external.Rollback();
            }
            else
            {
                // The Delta side commits FIRST: if it fails, nothing is committed anywhere and SQL Server rolls
                // back too. The reverse failure (Delta committed, SQL Server's commit fails) cannot be undone —
                // the two are not one atomic transaction.
                try
                {
                    external.Commit();
                }
                catch
                {
                    txn.Complete(commit: false);
                    throw;
                }
            }
        }
        if (commit && txn.DuckLakeChecks is { Count: > 0 } checks && txn.Connection is { } conn)
        {
            try
            {
                foreach (var schema in checks)
                {
                    CheckDuckLakeMirror(conn, txn.Transaction, schema);
                }
            }
            catch
            {
                txn.Complete(commit: false);
                throw;
            }
        }
        txn.Complete(commit);
    }

    /// <summary>Is <paramref name="txnId"/> an explicit user BEGIN..COMMIT transaction? False for
    /// autocommit (including txn 0). Reads the flag off the live transaction object.</summary>
    private bool IsExplicitTxn(long txnId) => txnId != 0 && _txns.TryGet(txnId) is { IsExplicit: true };

    // Returns a connection for a write. When a DuckDB transaction is active (ambient id != 0) it is that
    // transaction's pinned connection (opened + provider-transaction started on first use), owns=false so
    // the caller must NOT dispose it (COMMIT/ROLLBACK disposes it). With no active transaction (id 0) it is
    // a fresh connection (owns=true). The connection is already open. Internal so the top-level
    // SqlServerProcEach (the proc `_each` exchange binding) can run its per-row EXEC on it.
    internal (SqlConnection connection, SqlTransaction? transaction, bool owns) BeginWrite()
    {
        long txnId = AmbientTransaction.Current;
        if (txnId != 0 && AmbientTransaction.JoinOnly)
        {
            // Raw fabricator_exec: join the active transaction's connection ONLY if one already exists (a
            // DuckDB-managed write is in flight) — then the exec is atomic with the transaction and sees its
            // uncommitted writes. Otherwise autocommit on a fresh connection without creating persistent
            // state (nothing would ever commit it — see AmbientTransaction.JoinOnly).
            if (_txns.TryGet(txnId) is { } existing)
            {
                lock (existing)
                {
                    if (existing.Connection is not null)
                    {
                        existing.ThrowIfEndedByServer();
                        RefreshPinnedSessionContext(existing);
                        return (existing.Connection, existing.Transaction, false);
                    }
                }
            }
            var own = OpenConnection();
            own.Open();
            return (own, null, true);
        }
        if (txnId != 0)
        {
            var state = EnsureTxnConnection(txnId);
            lock (state)
            {
                state.ThrowIfEndedByServer();
                RefreshPinnedSessionContext(state);
                return (state.Connection!, state.Transaction, false);
            }
        }
        var connection = OpenConnection();
        connection.Open();
        return (connection, null, true);
    }

    // Opens (once) the connection + provider transaction pinned to DuckDB transaction `txnId`, at the level
    // ResolveTxnIsolation picks, and returns the state with a non-null Connection.
    //
    // ⚠ Called from TWO places now — the first WRITE (BeginWrite) and, under the mssql_read_isolation opt-in,
    // the first READ. That is the substantive half of the opt-in: before it, a read-only transaction had no
    // server-side transaction at all, so there was nothing for an isolation level to apply to and no amount of
    // level-setting could have given cross-statement stability.
    private SqlServerTransaction EnsureTxnConnection(long txnId)
    {
        var state = _txns.GetOrCreate(txnId);
        // One thread at a time touches a given transaction (DuckDB serializes a transaction's statements), so
        // locking the single state is enough; distinct transactions use distinct states.
        lock (state)
        {
            if (state.Connection is null)
            {
                // ⚠ The mode comes from the SAME call that chose the connection string, so the recorded
                // value cannot disagree with the connection: every routing decision for this transaction
                // reads it back rather than re-resolving a session setting that may since have changed.
                state.SessionContextText = ResolveSessionContextText(); // what OpenRaw applies at Open()
                var conn = OpenConnection(out bool mars);
                conn.Open();
                var level = ResolveTxnIsolation();
                // ⚠ Probe ONLY when the level came from the OPT-IN, never when it came from the profile.
                // ServerProfile.DefaultWriteIsolation is "snapshot" on Fabric/Synapse-serverless, so an
                // unconditional check would add a round trip to EVERY write transaction on the engines where
                // snapshot is the only level there is — and could fail on a surface that does not expose the
                // DMV. Fabric needs no probe: it cannot be turned off there.
                if (level == IsolationLevel.Snapshot && !string.IsNullOrEmpty(ResolveReadIsolation()))
                {
                    // Msg 3952 otherwise, which names the ALTER but not which of our options asked for it.
                    EnsureSnapshotIsolationAllowed(conn, "mssql_read_isolation='snapshot'");
                }
                state.MarsEnabled = mars; // before publishing Connection — TxnMars() reads it under this lock
                state.Connection = conn;
                state.Transaction = level == IsolationLevel.Unspecified
                    ? conn.BeginTransaction()
                    : conn.BeginTransaction(level);
                state.IsolationMayHaveChanged = LeavesIsolation(level);
            }
            return state;
        }
    }

    // ---- Session context (SET mssql_session_context / the session_context ATTACH option) -------------------

    /// <summary>
    /// The session-context JSON to set on every connection this catalog opens: <c>SET mssql_session_context</c>
    /// wins if set, else the catalog's <c>session_context</c> ATTACH option, else none (null).
    /// </summary>
    /// <remarks>
    /// <para>It replaces <c>db.dbo.fabricator_session_tag()</c>, which set a key ONCE on a transaction's pinned
    /// connection and so depended on transaction state surviving from one statement to the next: it worked only
    /// inside an explicit transaction, that check failed intermittently right after BEGIN, and under dbt
    /// <c>--threads &gt; 1</c> a model sometimes saw another run's tag. Here the context travels with every
    /// connection that does work — the shape duckdb-postgres gives its per-statement setup ("preliminary
    /// queries") — so no statement depends on what an earlier one left behind.</para>
    /// <para>MEASURED: a pooled connection comes back from the pool with SESSION_CONTEXT cleared
    /// (sp_reset_connection — the same spid read the key back as NULL on its next checkout), so an unset
    /// context needs no clearing and costs nothing.</para>
    /// </remarks>
    internal string? ResolveSessionContextText()
    {
        var set = ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName, "mssql_session_context");
        var text = string.IsNullOrWhiteSpace(set) ? _sessionContext : set;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static readonly ConcurrentDictionary<string, IReadOnlyList<KeyValuePair<string, string?>>>
        ParsedSessionContexts = new(StringComparer.Ordinal);

    /// <summary>
    /// Parses a session-context JSON object into (key, value) pairs. Values may be strings, numbers, booleans
    /// (sent as their text) or null (clears the key); an object or array is refused, as are the limits of
    /// <c>sp_set_session_context</c> (key 128 characters, value 4000). Cached per distinct text.
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, string?>> ParseSessionContext(string text, string source)
    {
        if (ParsedSessionContexts.TryGetValue(text, out var cached))
        {
            return cached;
        }
        var parsed = ParseSessionContextCore(text, source);
        if (ParsedSessionContexts.Count > 256)
        {
            ParsedSessionContexts.Clear(); // one entry per distinct tag text; a run id per dbt run stays tiny
        }
        ParsedSessionContexts[text] = parsed;
        return parsed;
    }

    private static IReadOnlyList<KeyValuePair<string, string?>> ParseSessionContextCore(string text, string source)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException(
                $"{source}: expected a JSON object such as '{{\"dbt_run_id\": \"…\"}}' — {ex.Message}");
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException(
                    $"{source}: expected a JSON object such as '{{\"dbt_run_id\": \"…\"}}', got {doc.RootElement.ValueKind}");
            }
            var pairs = new List<KeyValuePair<string, string?>>();
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                string key = property.Name;
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new ArgumentException($"{source}: an empty key is not allowed");
                }
                if (key.Length > 128)
                {
                    throw new ArgumentException($"{source}: key '{key[..32]}…' exceeds the 128-character limit");
                }
                string? value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number => property.Value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null => null,
                    _ => throw new ArgumentException(
                        $"{source}: the value of '{key}' must be a string, number, boolean or null, not " +
                        $"{property.Value.ValueKind}"),
                };
                if (value is not null && value.Length > 4000)
                {
                    throw new ArgumentException($"{source}: the value of '{key}' exceeds the 4000-character limit");
                }
                pairs.Add(new KeyValuePair<string, string?>(key, value));
            }
            return pairs;
        }
    }

    private static readonly IReadOnlyList<KeyValuePair<string, string?>> NoSessionContext =
        System.Array.Empty<KeyValuePair<string, string?>>();

    /// <summary>
    /// Sets <paramref name="pairs"/> on <paramref name="connection"/> in ONE round trip, and clears every key of
    /// <paramref name="previous"/> that the new set no longer names (a pinned connection whose context changed
    /// mid-transaction).
    /// </summary>
    /// <remarks>
    /// Keys and values are PARAMETERS — they are user text. A parameterized EXEC is recorded in Fabric's query
    /// insights WITHOUT its values (measured for the former session-tag function), so the trailing comment
    /// repeats them, `*/` stripped, to keep the tag findable from the history alone.
    /// </remarks>
    private void ApplySessionContext(SqlConnection connection, SqlTransaction? transaction,
                                     IReadOnlyList<KeyValuePair<string, string?>> pairs,
                                     IReadOnlyList<KeyValuePair<string, string?>>? previous = null)
    {
        var all = new List<KeyValuePair<string, string?>>(pairs);
        if (previous is not null)
        {
            foreach (var old in previous)
            {
                if (!pairs.Any(p => string.Equals(p.Key, old.Key, StringComparison.Ordinal)))
                {
                    all.Add(new KeyValuePair<string, string?>(old.Key, null));
                }
            }
        }
        if (all.Count == 0)
        {
            return;
        }
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        var text = new StringBuilder();
        var comment = new StringBuilder("/* fabricator_session_context");
        for (int i = 0; i < all.Count; i++)
        {
            text.Append($"EXEC sp_set_session_context @k{i}, @v{i}; ");
            cmd.Parameters.Add(new SqlParameter($"@k{i}", SqlDbType.NVarChar, 128) { Value = all[i].Key });
            cmd.Parameters.Add(new SqlParameter($"@v{i}", SqlDbType.NVarChar, 4000)
            {
                Value = (object?)all[i].Value ?? DBNull.Value,
            });
            comment.Append(' ').Append(CommentSafe(all[i].Key)).Append('=').Append(CommentSafe(all[i].Value));
        }
        cmd.CommandText = text.Append(comment).Append(" */").ToString();
        cmd.CommandTimeout = ResolveCommandTimeout();
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Brings a transaction's PINNED connection up to the current session context. The connection got the
    /// context it was opened with (OpenRaw); a <c>SET mssql_session_context</c> later in the same transaction
    /// reaches it here, at its next write. Called under the transaction's lock.
    /// </summary>
    private void RefreshPinnedSessionContext(SqlServerTransaction state)
    {
        var now = ResolveSessionContextText();
        if (state.Connection is null || string.Equals(now, state.SessionContextText, StringComparison.Ordinal))
        {
            return;
        }
        var previous = state.SessionContextText is null
            ? null
            : ParseSessionContext(state.SessionContextText, "mssql_session_context");
        var current = now is null ? NoSessionContext : ParseSessionContext(now, "mssql_session_context");
        ApplySessionContext(state.Connection, state.Transaction, current, previous);
        state.SessionContextText = now;
    }

    // Makes a value safe to embed in a /* … */ comment: only the comment terminator can escape it, and a
    // newline would split the recorded command text awkwardly. Not a security boundary on its own — the values
    // are still passed as parameters — but the comment must not be breakable.
    private static string CommentSafe(string? value) =>
        (value ?? "").Replace("*/", "* /").Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>
    /// The result schema of <paramref name="sql"/> without executing it, via
    /// <c>CommandBehavior.SchemaOnly</c>. Null when SQL Server cannot describe the statement.
    /// </summary>
    /// <remarks>
    /// <para><b>⚠⚠ THE SAFETY PROPERTY IS THAT BOTH ANSWERS COME FROM ONE MAPPING.</b> The schema is built
    /// from <c>reader.GetColumnSchema()</c> through <see cref="Fabricator.Bridge.Conversion.SqlArrowMapping.ToArrowField"/> — the identical
    /// call <see cref="DbDataReaderArrowStream"/>'s constructor makes on the real execution. So describe and
    /// execute cannot disagree because of a hand-written type table; they can only disagree if SQL Server
    /// itself describes a statement differently from how it runs it. That is what makes reporting this schema
    /// to DuckDB at BIND acceptable (a disagreement would be the <c>duckdb_arrow_scan</c> mismatch class, not
    /// a bad estimate).</para>
    /// <para><b>MEASURED that a describe does not execute:</b> <c>sp_describe_first_result_set</c> over
    /// <c>INSERT INTO t VALUES (1); SELECT 1 AS x, CAST(2 AS BIGINT) AS y</c> left the table EMPTY and reported
    /// both columns with correct types and nullability. <c>SchemaOnly</c> is the SqlClient spelling of the same
    /// thing, and it is preferred here over calling the sp ourselves because it yields a
    /// <c>DbColumn</c> collection — the input the reader's own mapping already takes — instead of a
    /// <c>system_type_name</c> string that would need a second, divergeable type table.</para>
    /// <para>⚠ NULL, not an exception, for "cannot describe": SQL Server refuses to describe some shapes
    /// (dynamic SQL, certain temp-table dependencies, a batch with no result set), and those must keep working
    /// by falling back to execution. A statement that is genuinely BROKEN still throws, and surfacing that at
    /// bind is better than mid-scan.</para>
    /// <para>⚠ Deliberately its OWN short-lived connection rather than the transaction's pinned one. A
    /// describe is metadata, it must not materialise a write connection as a side effect of BINDING (the
    /// recorded hazard: a scan's routing depends on whether the pinned connection exists yet), and holding a
    /// reader open across the host's bind would be the outstanding-result-set problem for no gain.</para>
    /// <para>⚠ NOT gated on <c>ServerProfile</c>: <c>SchemaOnly</c> is a client-side behaviour that every SQL
    /// Server family member honours, and where a particular statement cannot be described the catch below
    /// already yields the fallback. So there is no capability question to answer and no probe to swallow.</para>
    /// </remarks>
    public Schema? DescribeQuery(string sql) => DescribeQuery(sql, (IReadOnlyList<SqlParameter>?)null);

    /// <summary>
    /// As <see cref="DescribeQuery(string)"/>, for a PARAMETERIZED statement.
    /// </summary>
    /// <remarks>
    /// ⚠ The parameter VALUES are irrelevant — nothing executes — but the parameters must still be declared,
    /// or SQL Server cannot compile the statement it is being asked to describe. The CDC reader is the caller:
    /// it describes the very TVF call it is about to run, bounds and all, so the schema it reports at bind and
    /// the columns it reads at execute come from one SQL text through one mapping.
    /// </remarks>
    public Schema? DescribeQuery(string sql, IReadOnlyList<SqlParameter>? parameters)
    {
        try
        {
            // ⚠ On the transaction's OWN connection when it has one. A pooled connection waits for every schema
            // lock the transaction holds — a table it created or altered (Sch-M until COMMIT) — so describing a
            // query over that table blocked until the command timeout, then fell back to executing. MEASURED:
            // BEGIN; CREATE TABLE t AS …; SELECT g, sum(x) FROM t GROUP BY g (pushed) took the full timeout.
            if (AmbientTransaction.Current != 0 && _txns.TryGet(AmbientTransaction.Current) is { } state)
            {
                lock (state)
                {
                    if (state.Connection is not null)
                    {
                        return DescribeOn(state.Connection, state.Transaction, sql, parameters);
                    }
                }
            }
            using var connection = OpenConnection();
            connection.Open();
            return DescribeOn(connection, null, sql, parameters);
        }
        catch (Exception ex)
        {
            // "I cannot describe THIS statement" — fall back to executing, which is what happened before this
            // method existed. Logged rather than silent, because a describe that always fails turns the fix
            // into a no-op and nothing else would say so.
            Log.LogDebug(ex, "describe_query: could not describe without executing; falling back to execution");
            return null;
        }
    }

    private Schema? DescribeOn(SqlConnection connection, SqlTransaction? transaction, string sql,
                               IReadOnlyList<SqlParameter>? parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = ResolveCommandTimeout();
        AddParameters(command, parameters);
        using var reader = command.ExecuteReader(CommandBehavior.SchemaOnly);
        var columns = reader.GetColumnSchema();
        if (columns.Count == 0)
        {
            // No result set to describe (a bare INSERT, a DDL batch). Returning null rather than an empty
            // schema matters: an empty schema is a CLAIM about the result, and a zero-column Arrow stream
            // cannot cross the boundary anyway.
            return null;
        }
        var fields = new Field[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            fields[i] = Fabricator.Bridge.Conversion.SqlArrowMapping.ToArrowField(columns[i]);
        }
        return new Schema(fields, metadata: null);
    }

    public IArrowArrayStream ExecuteQuery(string sql) => ExecuteQuery(sql, (IReadOnlyList<SqlParameter>?)null);

    public IArrowArrayStream ExecuteQuery(string sql, IReadOnlyList<SqlParameter>? parameters) =>
        _snapshotQueries.ContainsKey(sql)
            ? ExecuteQuery(sql, parameters, readYourWrites: false, materialize: false, snapshotRead: true)
            : ExecuteQuery(sql, parameters, readYourWrites: false);

    // --- ABI v88: the caller's `params` bag -------------------------------------------------------------
    // The host has already normalised whatever the caller wrote (a DuckDB STRUCT or a JSON object) into a
    // one-row batch with one column per parameter, so all that is left here is Arrow -> SqlParameter.
    // ⚠ Both members delegate to the SAME converter and then to the 2-arg forms this class ALREADY had for
    // the CDC reader, so the describe and the execution cannot disagree about what a parameter is.

    public Schema? DescribeQuery(string sql, RecordBatch? parameters) => DescribeQuery(sql, ToSqlParameters(parameters));

    public IArrowArrayStream ExecuteQuery(string sql, RecordBatch? parameters) =>
        ExecuteQuery(sql, ToSqlParameters(parameters));

    // ABI v99: a pushed query under the scan spec its table filters became — the query as a derived table under this
    // catalog's own scan rendering (projection, the superset WHERE, parameterized), so a hash join's runtime keys
    // reach the server: `SELECT [c0], … FROM (<query>) AS [q] WHERE [c1] IN (@p0, …)`, which SQL Server pushes down to
    // the index under a GROUP BY / PARTITION BY on that column. A query that must read at SNAPSHOT (its repeated reads)
    // runs alone: the host re-applies the filters either way.
    public IArrowArrayStream ExecuteQuery(string sql, RecordBatch? parameters, string? scanSpec,
                                          IArrowArrayStream? filterValues)
    {
        // no filter arrived (the join had none to give): the query alone — the host maps the columns by name
        if (string.IsNullOrEmpty(scanSpec) || ScanSpec.Parse(scanSpec)?.Filter is null || _snapshotQueries.ContainsKey(sql))
        {
            filterValues?.Dispose();
            return ExecuteQuery(sql, parameters);
        }
        // ⚠ RECOMPILED: the cached plan for `… IN (@p0, …)` over a window or aggregate ran parallel and WAITED —
        // measured 1.7 s against 30 ms with the values embedded (MAXDOP 1: 40 ms). The keys differ per execution
        // anyway, and the compile costs a few milliseconds.
        return ScanFromSource("(" + sql + ") AS [q]", (IReadOnlyList<SqlParameter>?)ToSqlParameters(parameters) ??
                              System.Array.Empty<SqlParameter>(), scanSpec, filterValues, recompileFiltered: true);
    }

    public long ExecuteNonQuery(string sql, RecordBatch? parameters) =>
        ExecuteNonQueryCore(sql, ToSqlParameters(parameters));

    /// <summary>
    /// Converts the host-normalised bag into SqlClient parameters: one per column, named by its field.
    /// </summary>
    /// <remarks>
    /// <para>⚠⚠ A <see cref="DateTime"/> IS PINNED TO <c>datetime2</c> for the reason
    /// <see cref="FilterWhereBuilder"/> records at length: SqlClient infers the LEGACY <c>datetime</c>
    /// (~3.33 ms resolution) and ROUNDS the value before the server sees it. There it costs a pushed
    /// predicate its never-erases property; HERE it is simply a WRONG VALUE, which is worse — so the rule is
    /// the same and the reason to keep it is stronger. It goes through one helper so the two cannot drift.</para>
    /// <para>⚠ The Arrow -&gt; CLR step is <see cref="ArrowValueReader.ReadScalar"/>, the same reader every
    /// other value crossing here uses; a NULL becomes <see cref="DBNull"/>, which is what SqlClient requires
    /// and what lets a describe declare the parameter without a value meaning anything.</para>
    /// </remarks>
    internal static IReadOnlyList<SqlParameter>? ToSqlParameters(RecordBatch? parameters)
    {
        if (parameters is null)
        {
            return null;
        }
        var fields = parameters.Schema.FieldsList;
        var result = new List<SqlParameter>(fields.Count);
        for (int i = 0; i < fields.Count; i++)
        {
            var value = parameters.Column(i).Length == 0 ? null : ParameterValue(parameters.Column(i), 0);
            result.Add(MakeParameter("@" + fields[i].Name, value));
        }
        return result;
    }

    /// <summary>
    /// An Arrow value for a SQL Server PARAMETER: <see cref="ArrowValueReader.ReadScalar"/>, except that a DECIMAL
    /// System.Decimal cannot hold exactly binds as a <see cref="System.Data.SqlTypes.SqlDecimal"/> (all 38 digits)
    /// instead of being refused. ⚠ Before 0.2.16 such a value was CUT to its first ~28 digits, so a pushed
    /// `d = &lt;38-digit constant&gt;` matched other rows or none, and the exact DELETE/UPDATE shortcut acted on them.
    /// </summary>
    internal static object? ParameterValue(IArrowArray array, int index) =>
        array is Decimal128Array d && !d.IsNull(index)
            ? ArrowValueReader.ReadDecimal(d, index)
            : ArrowValueReader.ReadScalar(array, index);

    /// <summary>
    /// One rule for turning a CLR value into a <see cref="SqlParameter"/>. See
    /// <see cref="ToSqlParameters"/> for why the <see cref="DateTime"/> case is not inference.
    /// </summary>
    internal static SqlParameter MakeParameter(string name, object? value)
    {
        var bound = value ?? DBNull.Value;
        return bound is DateTime
            ? new SqlParameter(name, System.Data.SqlDbType.DateTime2) { Value = bound }
            : new SqlParameter(name, bound);
    }

    /// <summary>
    /// How a CLR <see cref="DateTime"/> must be bound for each of <paramref name="fields"/> when the value is
    /// WRITTEN TO or COMPARED WITH that column of <c>[schema].[table]</c> — one entry per field, null where the
    /// field carries no timestamps (or the column is not a legacy temporal type, which then takes
    /// <see cref="MakeParameter"/>'s <c>datetime2</c>).
    /// </summary>
    /// <remarks>
    /// <para><b>⚠⚠ NEITHER FIXED TYPE IS RIGHT FOR EVERY COLUMN, measured 2026-10-24 — so the binding follows the
    /// column's declared type.</b> SqlClient infers legacy <c>datetime</c> for a <see cref="DateTime"/>
    /// (≈3.33 ms resolution), so against a <c>datetime2</c> column the rowid UPDATE wrote
    /// <c>12:00:00.1233333</c> for <c>.123456</c>, and a rowid DELETE/UPDATE keyed on a <c>datetime2</c>
    /// column matched NOTHING — the rounded key equals no row — all with no error. Pinning <c>datetime2</c>
    /// everywhere fixes those and breaks the mirror case: a legacy <c>datetime</c> column stores <c>.127</c> as
    /// <c>.1266667</c>, so a <c>datetime2</c> parameter compares unequal (measured: 0 rows where a
    /// <c>datetime</c> parameter matches 1) and a keyed DELETE on such a table would silently miss.</para>
    /// <para>Read on the STATEMENT's own connection and transaction, so a table created or altered earlier in
    /// the same transaction is described as it now is, and nothing blocks on our own schema lock. Only asked
    /// when some field actually carries timestamps — every other statement pays nothing.</para>
    /// </remarks>
    private static System.Data.SqlDbType?[] DateTimeBindings(SqlConnection connection, SqlTransaction? transaction,
                                                             string schemaName, string tableName,
                                                             IReadOnlyList<Field> fields)
    {
        var result = new System.Data.SqlDbType?[fields.Count];
        if (!fields.Any(f => f.DataType is TimestampType))
        {
            return result;
        }
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT c.name, TYPE_NAME(c.system_type_id) FROM sys.columns c " +
                              "WHERE c.object_id = OBJECT_ID(@obj)";
            cmd.Parameters.Add(MakeParameter("@obj", Quote(schemaName) + "." + Quote(tableName)));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                types[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
            }
        }
        for (int i = 0; i < fields.Count; i++)
        {
            if (fields[i].DataType is not TimestampType || !types.TryGetValue(fields[i].Name, out var type))
            {
                continue;
            }
            result[i] = type.ToLowerInvariant() switch
            {
                "datetime" => System.Data.SqlDbType.DateTime,
                "smalldatetime" => System.Data.SqlDbType.SmallDateTime,
                "date" => System.Data.SqlDbType.Date,
                _ => null,
            };
        }
        return result;
    }

    /// <summary>A row value bound for its column (see <see cref="DateTimeBindings"/>).</summary>
    private static SqlParameter BindColumnValue(string name, object? value, System.Data.SqlDbType? dateTimeType) =>
        value is DateTime && dateTimeType is { } type
            ? new SqlParameter(name, type) { Value = value }
            : MakeParameter(name, value);

    // A short metadata read (e.g. FetchTableColumns / FetchRowIdColumns) that must see the transaction's
    // own uncommitted writes — e.g. CREATE TABLE then immediately re-fetch the new table's columns to build
    // the catalog entry. Unlike a data SCAN, it holds no long-lived reader, so it is safe on the pinned
    // connection even without MARS (see ExecuteQuery's readYourWrites note). Routes through the pinned
    // write connection whenever one exists, regardless of MARS.
    internal IArrowArrayStream ExecuteMetadataQuery(string sql) => ExecuteQuery(sql, null, readYourWrites: true);

    // Drains `source` completely and hands back an equivalent in-memory stream, disposing the source (and
    // with it the reader, so nothing is left outstanding on the connection). This is the whole point of
    // a marked scan the provider chose to drain (see SinkRequiresDrainedScan): SQL Server refuses a bulk
    // load while a result set is still open on the same
    // MARS connection (error 595), and closing the reader before the sink starts is what removes it.
    // Costs the pipelining — the full source is buffered before the sink sees a row — which is why the
    // host only asks for it when a scan and a sink share a catalog.
    private static IArrowArrayStream DrainToMemory(IArrowArrayStream source)
    {
        try
        {
            var batches = new List<RecordBatch>();
            // ⚠ The row count exists ONLY for the mark, so it is gated — MemoryProbe's own rule. Off (the
            // default) this adds one bool test per batch.
            bool marking = Fabricator.Bridge.MemoryProbe.Enabled;
            long rows = 0;
            while (true)
            {
                var batch = source.ReadNextRecordBatchAsync().GetAwaiter().GetResult();
                if (batch is null)
                {
                    break;
                }
                batches.Add(batch);
                if (marking)
                {
                    rows += batch.Length;
                }
            }
            // The ONLY unbounded in-memory buffer on the read path, and until now the one heavy path with no
            // mark on it — every other mark is DML or bulk. It carries BOTH consumers: the default
            // same-catalog read+write materialisation, and the no-MARS mssql_read_isolation route where every
            // read is drained. `heap` is the buffer; `ws` includes DuckDB's side and lags (see MemoryProbe).
            if (marking)
            {
                Fabricator.Bridge.MemoryProbe.Mark("mssql scan: drained to memory", rows);
            }
            return new InMemoryArrayStream(source.Schema, batches);
        }
        finally
        {
            // Always — on the throw path too, or a failed drain leaves the reader open on the pinned
            // connection and the very collision this exists to prevent happens on the NEXT statement.
            source.Dispose();
        }
    }

    // SET mssql_materialize wins if set, else this catalog's `materialize` ATTACH option, else TRUE.
    //
    // ⚠ THE FLAT `true` IS A USER DECISION (2026-08-11), AND IT IS NOT THE HAZARD THE HISTORY MAKES IT LOOK.
    // Between 2026-08-10 and 2026-08-11 this read `?? TxnMars()`, i.e. it FOLLOWED MARS, because draining PINS
    // the marked scan onto the transaction's connection and `SqlBulkCopy.WriteToServer` wanted that same
    // connection — box with `mssql_mars='false'` failed 0 of 8 and Fabric 4 of 4. **That measurement predates
    // the BULK DEFERRAL, which landed the same day.** `BulkSession` now waits for the first batch (or
    // end-of-stream) before calling BulkInsert, so the load always acquires SECOND, after a drained scan has
    // finished and released. MEASURED after it: `mars='false'` + `materialize='true'` went 0 of 8 to **8 of 8,
    // with read-your-writes restored** — gated at verify_mars_off_same_catalog §6, which calls it a supported
    // configuration rather than an accident.
    //
    // ⇒ the flat default makes that working configuration the default on EVERY engine, MARS or not, and
    // read-your-writes on the scanned table comes with it (measured 15 rows where the pooled route answers
    // 10). The real trade is DRAIN vs STREAM — the whole source is buffered in memory with no spill, and a
    // same-catalog 1M-row CTAS on Fabric measured ~27% more CPU and 484 MB more allocation drained than
    // streamed. `SET mssql_materialize='false'` (or the `materialize false` ATTACH option) takes the
    // snapshot-read route and buys the streaming back, at the cost of read-your-writes.
    //
    // ⚠ DO NOT RE-DERIVE THE OLD WARNING FROM THE OLD NUMBERS. "No MARS ⇒ draining deadlocks" was true for
    // one day and is false now; the 0-of-8 grid in docs/transactions.md §5.6a describes the pre-deferral
    // engine. I asserted the hazard three times from those numbers before measuring it.
    //
    // ⚠ FALSE HERE MEANS THE SNAPSHOT-READ ROUTE, NOT A PLAIN POOLED READ, and that distinction is what makes
    // it safe. `ScanFromSource` maps it to `snapshotRead`, i.e. pooled AND at SNAPSHOT — which is exempt from
    // the EnsureScanCannotSelfBlock refusal because a versioned read cannot wait on this transaction's locks.
    // Returning false all the way up (not drained AND not snapshot-read) would instead give a plain READ
    // COMMITTED pooled read, which that precheck REFUSES — trading a hang for a refusal rather than a fix.
    //
    // ⚠ ITS PREREQUISITE IS SNAPSHOT ISOLATION, which is why this follows MARS rather than being unconditional.
    // Fabric/Synapse are snapshot-versioned by construction, so the engines that lack MARS are exactly the
    // engines that have the prerequisite. A box user who FORCES `mssql_mars='false'` on a database without
    // ALLOW_SNAPSHOT_ISOLATION gets a clear error from the `SET TRANSACTION ISOLATION LEVEL SNAPSHOT`, not a
    // hang — and that combination is opt-in twice over.
    //
    // ⚠ THE COST IS READ-YOUR-WRITES ON THE SCANNED TABLE, accepted deliberately (user, 2026-08-10): this path
    // exists for bulk movement, where observing the transaction's own uncommitted rows is not the point. It
    // takes nothing away that worked — every configuration that WOULD have delivered read-your-writes here is
    // one of the failing rows above.
    internal bool ResolveMaterialize()
    {
        var set = ProviderSettingsStore.Instance.GetBool(SqlServerBackend.ProviderName, "mssql_materialize");
        return set ?? _materialize ?? true;
    }

    /// <summary>
    /// Whether a NULL we send is written as NULL. <c>SET mssql_keep_nulls</c> wins if set, else this
    /// catalog's <c>keep_nulls</c> ATTACH option, else TRUE.
    /// </summary>
    /// <remarks>
    /// <para><b>⚠⚠ TRUE IS A DIVERGENCE FROM SqlBulkCopy's DEFAULT, AND IT IS THE CONFORMANT DIRECTION.</b>
    /// Without <c>KeepNulls</c> SqlClient replaces a source NULL with the destination column's DEFAULT.
    /// MEASURED with a control: through the catalog <c>VALUES (4, NULL, NULL)</c> stored <c>10</c> and a
    /// <c>getdate()</c> timestamp, while the byte-identical statement as plain T-SQL through
    /// <c>fabricator_exec</c> stored <c>NULL, NULL</c>; and a COPY of a CSV whose field was BLANK stored
    /// <c>99</c>. So the old default made this provider disagree with plain SQL on the commonest spelling
    /// there is, silently.</para>
    /// <para><b>⚠ WHY IT IS A SETTING RATHER THAN A FIX.</b> DuckDB's binder collapses an explicit NULL and
    /// an explicit <c>DEFAULT</c> keyword into the SAME typed NULL before our sink sees the chunk
    /// (<c>ExpandDefaultExpression</c>), so no policy can be right for both and nothing here can tell them
    /// apart. TRUE serves the explicit NULL; FALSE serves <c>VALUES (..., DEFAULT)</c> on a default we do
    /// not report to DuckDB (an EXPRESSION default — a literal one is reported, so DuckDB substitutes it and
    /// that spelling works under either value). The cost of TRUE is that ONE cell.</para>
    /// <para><b>⚠ AN OMITTED COLUMN IS UNAFFECTED EITHER WAY, and that is measured rather than assumed</b>
    /// — DuckDB's <c>column_index_map</c> leaves it out of the batch entirely, so it never becomes a NULL we
    /// send and the server applies its own default. Both values of this flag give the identical result
    /// there, including for a column whose default is an expression.</para>
    /// </remarks>
    /// <summary>Whether Fabric Warehouse may answer a scan from its result set cache. <c>SET
    /// mssql_result_set_caching</c> wins if set, else this catalog's <c>result_set_caching</c> ATTACH option, else TRUE.
    /// The cache is on by default on a Fabric Warehouse (MEASURED: <c>is_result_set_caching_on</c> = 1; an aggregate
    /// over 6M rows 3.0 s, then 0.32 / 0.10 / 0.09 s repeated, 0.15 s each under the hint), and a session cannot turn it
    /// off (<c>SET RESULT_SET_CACHING</c> is refused), so a scan's statement carries the hint instead.</summary>
    internal bool ResolveResultSetCaching()
    {
        var set = ProviderSettingsStore.Instance.GetBool(SqlServerBackend.ProviderName, "mssql_result_set_caching");
        return set ?? _resultSetCaching ?? true;
    }

    internal bool ResolveKeepNulls()
    {
        var set = ProviderSettingsStore.Instance.GetBool(SqlServerBackend.ProviderName, "mssql_keep_nulls");
        return set ?? _keepNulls ?? true;
    }

    /// <summary>
    /// Did someone ASK for <c>materialize=false</c> (via <c>SET</c> or the ATTACH option), as opposed to it
    /// resolving false from the MARS-derived default?
    /// </summary>
    /// <remarks>
    /// ⚠ The distinction only started to matter when the default stopped being a constant. A rule written as
    /// "the user set X" must test what the USER supplied, not what the resolver returned — otherwise the day
    /// the default changes, the rule silently starts applying to everybody. That is exactly what happened
    /// here: the read_isolation contradiction check tested the resolved value and became a hard error for
    /// every no-MARS user of `mssql_read_isolation`.
    /// </remarks>
    private bool MaterializeExplicitlyFalse()
    {
        var set = ProviderSettingsStore.Instance.GetBool(SqlServerBackend.ProviderName, "mssql_materialize");
        return (set ?? _materialize) == false;
    }

    // Does a scan the host MARKED (its plan writes to this catalog) actually have to be drained?
    //
    // ⚠ THE HOST NO LONGER ANSWERS THIS, and this method is why. Whether an open reader is a problem depends
    // on how WE are about to write, which the host cannot know. Today there is exactly one case where the
    // answer is no, and it is worth real memory:
    //
    //   INSERT INTO <SQL Server EXTERNAL table> SELECT ... FROM <a table in this catalog>
    //
    // routes the write to STORAGE (ExternalTableInsert -> parquet/Delta on S3 or ADLS), so no SqlBulkCopy
    // ever runs on the pinned connection and there is nothing for an outstanding result set to collide with.
    // MEASURED before this split: that shape drained 200 000 rows into memory for no reason
    // (`mssql scan: drained to memory` beside `delta bulk: streamed to files`), and the drain has no spill —
    // roughly one byte of process working set per byte of result.
    //
    // ⚠ Restricted to `insert`. A CTAS/replace over an external table is NOT the storage-write shape
    // (BulkInsert's own guard is `!createTable && !replace`), so claiming it here would stream a scan into a
    // bulk load that really does run.
    //
    // ⚠ DetectExternalTable is CACHED per table and returns null immediately on a warehouse engine, so this
    // costs nothing in the common case — and on the path where it does probe, BulkInsert is about to make
    // the identical call moments later and hit the same cache entry.
    //
    // A future write path that holds no reader — Fabric `COPY INTO` over staged parquet, say — extends this
    // method and needs no host change at all. That is the point of the sink being NAMED rather than judged.
    private bool SinkRequiresDrainedScan(ScanSpec.SinkInfo sink, string? touchKey, bool schemaProbe)
    {
        // THE STAGED `COPY INTO` PATH STREAMS. It runs no SqlBulkCopy, so nothing on the write connection can
        // collide with an open reader — and MEASURED 2026-08-10 on Fabric, a same-catalog 1M-row CTAS: four
        // streaming trials 14.5–16.1 s against three drained ones 16.8–28.9 s (no overlap between the two
        // sets), ~27% less CPU (4.5 s vs 6.2 s user) and 484 MB of allocation avoided. Draining serialises
        // the SQL read and the parquet write; streaming overlaps them, and both legs are network-bound.
        //
        // ⚠ THE DRAIN WAS BUYING NOTHING IN THAT SHAPE, which is sharper than "it was slower": BOTH legs
        // logged the scan as `pooled`. On an autocommit CTAS the transaction's connection does not exist yet
        // when the scan starts, so `materialize` had nothing to pin the scan to and the drain bought neither
        // read-your-writes nor 595 protection — only the copy.
        //
        // ⚠ BUT IT IS NOT UNCONDITIONAL, because there IS a shape where the drain is the difference between
        // working and refused: inside an explicit transaction that has already WRITTEN the scanned table, a
        // pooled read waits forever on locks only this transaction can release (limitation 1.15). Draining
        // pins the scan onto that same connection and makes it legal. So the question is asked directly —
        // via the same predicate the refusal uses, so the two cannot disagree.
        // ⚠ IT NEVER DRAINS, AND GIVING UP READ-YOUR-WRITES HERE IS A DELIBERATE PRODUCT DECISION (user,
        // 2026-08-10) RATHER THAN AN OVERSIGHT. A staged load is chosen for BULK — the shape where the source
        // is a large scan and the point is to move bytes, not to observe this transaction's own uncommitted
        // rows. So the scan reads a committed snapshot and streams.
        //
        // An earlier version drained when the transaction had already written the scanned table, to keep
        // read-your-writes for that one shape. It was removed for two reasons: it bought a guarantee this
        // path does not need, and it was ACTIVELY HARMFUL — draining pins the scan onto the write connection,
        // where it collides with the sink's own CREATE TABLE (issued from the bulk's background thread) on a
        // no-MARS engine, hanging 30 s and killing the transaction. MEASURED both ways: drained ⇒ hang;
        // streaming ⇒ commits, every query pooled, 0 failures. ⚠ That collision is PRE-EXISTING and not ours
        // — the same shape fails identically with no staging at all, on the plain SqlBulkCopy path — so this
        // does not fix it, it just declines to walk into it.
        if (ResolveCopyIntoStaging() is not null)
        {
            return false;
        }
        // ⚠ WITH MARS OFF THE DRAIN BUYS A SECOND THING, and skipping it here would be a quiet regression.
        // An ordinary scan reaches the PINNED connection only when `TxnMars() || readYourWrites ||
        // materialize` (see ExecuteQuery), so on a no-MARS engine the drain is the ONLY reason the scan runs
        // inside the transaction at all — dropping it would cost read-your-writes, and (where this
        // transaction has already written the scanned table) turn a working statement into limitation 1.15's
        // refusal. The 595 argument below is about the sink; this one is about the source, and it is why the
        // question is "does the drain buy anything", not "is a bulk load coming".
        //
        // Fabric/Synapse are unaffected either way: DetectExternalTable returns null on a warehouse engine,
        // so the branch below could never fire there. This guard is what protects box with mssql_mars=false.
        if (ResolveCopyIntoStaging() is not null)
        {
            return false;
        }
        if (!TxnMars())
        {
            return true;
        }
        if (string.Equals(sink.Kind, "insert", StringComparison.OrdinalIgnoreCase) &&
            DetectExternalTable(sink.Schema, sink.Table) is not null)
        {
            return false; // the write goes to storage, not through this connection
        }
        return true;
    }

    // SET mssql_read_isolation wins if set, else this catalog's `read_isolation` ATTACH option, else "" (OFF).
    // "" is the shipped behaviour: reads do not join the transaction. See ResolveTxnIsolation.
    internal string ResolveReadIsolation()
    {
        var set = ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName, "mssql_read_isolation");
        return string.IsNullOrEmpty(set) ? _readIsolation : set;
    }

    // SET mssql_copy_into_staging wins if set, else this catalog's `copy_into_staging` ATTACH option, else
    // null = OFF (SqlBulkCopy, the shipped behaviour).
    //
    // ⚠ A CONFIGURED LOCATION ON AN ENGINE WITH NO `COPY INTO` IS IGNORED, NOT REFUSED — deliberately, and
    // it is the same split this codebase applies to the Delta write options. A SET spans every catalog in the
    // session, so a dbt project attaching a Fabric warehouse AND a box SQL Server would have its box writes
    // fail on a setting that was never aimed at them. The ATTACH option names one catalog and could in
    // principle refuse, but it is parsed before any connection exists, so the engine is not yet known — and
    // an option that refuses through one door and is ignored through the other is worse than one rule.
    internal StagingLocation? ResolveCopyIntoStaging()
    {
        if (!Profile.IsWarehouse)
        {
            return null;
        }
        var set = ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName, "mssql_copy_into_staging");
        var location = string.IsNullOrEmpty(set) ? _copyIntoStaging : set;
        if (string.IsNullOrEmpty(location))
        {
            return null;
        }
        if (!WarehouseCopyInto.CanStage)
        {
            // The parquet is written through the host's own COPY, so with no host query surface there is no
            // way to stage. Loud rather than a silent fallback: the user asked for this path by naming a
            // location, and quietly loading over TDS instead would look like the option had no effect.
            throw new NotSupportedException(
                "mssql_copy_into_staging is set, but the host query surface needed to write the staged "
                + "parquet is unavailable in this context.");
        }
        return OneLakeStagingLocation.Parse(location);
    }

    // The level the DuckDB transaction's pinned SqlTransaction is opened at.
    //
    // ⚠ ONE resolver, used by BOTH BeginWrite and the read pin, and that is the point: with two, the level
    // would depend on whether a READ or a WRITE touched the catalog first — the transaction is opened once, by
    // whichever came first, and silently keeps that level. A transaction whose isolation depends on statement
    // order is the kind of thing that is only ever discovered in production.
    private IsolationLevel ResolveTxnIsolation()
    {
        var read = ResolveReadIsolation();
        // Profile is already detected (OpenConnection runs EnsureProfile). Warehouse engines report
        // "snapshot" (Fabric's only level); box reports empty => Unspecified => connection/server default.
        return ParseIsolationLevel(string.IsNullOrEmpty(read) ? _profile!.DefaultWriteIsolation : read);
    }

    // -1 unknown, 0 disallowed, 1 allowed. Cached per catalog: the answer is a database property, and the
    // check costs a round trip we only ever pay on the opt-in mssql_materialize=false path.
    private int _snapshotIsolationAllowed = -1;

    // mssql_materialize=false keeps a scan of the catalog being written STREAMING by putting it on a pooled
    // connection at SNAPSHOT isolation. That requires ALLOW_SNAPSHOT_ISOLATION on the database, and there is
    // no way to satisfy it from here — enabling it is an ALTER DATABASE with a tempdb version-store cost that
    // is the DBA's decision, not ours. So: fail with a message that names the setting AND the remedy.
    private void EnsureSnapshotIsolationAllowed(SqlConnection connection, string? asker = null)
    {
        if (_snapshotIsolationAllowed < 0)
        {
            using var probe = connection.CreateCommand();
            // ⚠ 0 = OFF, 1 = ON, 2/3 = in transition — VERIFIED against sys.databases, not recalled. A first
            // version of this used 2 for OFF (the value actually means "in transition to on"), so the probe
            // read a disabled database as enabled and let SQL Server's raw Msg 3952 through instead — the
            // exact confusion this method exists to prevent.
            //
            // Only a definite 0 refuses. A transitional state is treated as allowed: SQL Server's own error is
            // the authoritative answer, and refusing mid-transition would fail a statement about to be legal.
            probe.CommandText = "SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()";
            probe.CommandType = CommandType.Text;
            var state = probe.ExecuteScalar();
            _snapshotIsolationAllowed = (state is byte b && b == 0) ? 0 : 1;
        }
        if (_snapshotIsolationAllowed == 0 && asker is not null)
        {
            throw new InvalidOperationException(
                $"fabricator: {asker} needs snapshot isolation, which is not enabled on this database. It " +
                "opens this DuckDB transaction's SQL Server transaction at SNAPSHOT so every read inside it " +
                "sees one consistent view. Either run ALTER DATABASE [<db>] SET ALLOW_SNAPSHOT_ISOLATION ON, " +
                "or unset mssql_read_isolation (the default), in which case each read takes its own view.");
        }
        if (_snapshotIsolationAllowed == 0)
        {
            throw new InvalidOperationException(
                "fabricator: mssql_materialize=false needs snapshot isolation, which is not enabled on this " +
                "database. It keeps a scan of the table being written STREAMING by reading it on a separate " +
                "connection at SNAPSHOT isolation; without that the read would block on the write's locks " +
                "indefinitely. Either run ALTER DATABASE [<db>] SET ALLOW_SNAPSHOT_ISOLATION ON, or leave " +
                "mssql_materialize at its default (true), which buffers the scan instead and needs nothing.");
        }
    }

    // The pinned-connection half of ExecuteQuery, extracted only so the no-MARS read_isolation path can wrap
    // the WHOLE execute+drain in one lock (see SqlServerTransaction.ExecGate). Behaviour is identical to the inline form
    // it replaced.
    private IArrowArrayStream RunPinned(SqlConnection pinned, SqlTransaction? pinnedTransaction, string sql,
                                        IReadOnlyList<SqlParameter>? parameters, bool materialize,
                                        InterruptScope? interrupt, System.Threading.CancellationToken token)
    {
        var pinnedCommand = pinned.CreateCommand();
        pinnedCommand.CommandText = sql;
        pinnedCommand.CommandType = CommandType.Text;
        pinnedCommand.CommandTimeout = ResolveCommandTimeout();
        pinnedCommand.Transaction = pinnedTransaction;
        AddParameters(pinnedCommand, parameters);
        try
        {
            var pinnedReader = pinnedCommand.ExecuteReaderAsync(token).GetAwaiter().GetResult();
            IArrowArrayStream pinnedStream = new DbDataReaderArrowStream(
                pinned, pinnedCommand, pinnedReader, ownsConnection: false, interrupt: interrupt);
            return materialize ? DrainToMemory(pinnedStream) : pinnedStream;
        }
        catch
        {
            pinnedCommand.Dispose();
            interrupt?.Dispose();
            throw;
        }
    }

    public IArrowArrayStream ExecuteQuery(string sql, IReadOnlyList<SqlParameter>? parameters, bool readYourWrites)
        => ExecuteQuery(sql, parameters, readYourWrites, materialize: false);

    public IArrowArrayStream ExecuteQuery(string sql, IReadOnlyList<SqlParameter>? parameters, bool readYourWrites,
                                          bool materialize)
        => ExecuteQuery(sql, parameters, readYourWrites, materialize, snapshotRead: false);

    // `snapshotRead` is the mssql_materialize=false route for a scan the planner marked: instead of draining
    // the reader, keep STREAMING it but force it onto a POOLED connection at SNAPSHOT isolation, so it shares
    // no connection with the pinned writer.
    //
    // ⚠ THE SNAPSHOT IS NOT OPTIONAL AND MUST NEVER FALL BACK TO READ COMMITTED. MEASURED on box, 100k rows,
    // pooled streaming read + pinned write: under READ COMMITTED it HANGS — an unbounded lock wait, no error,
    // no timeout (the reader blocks on the writer's locks). With versioned reads the same shape completes at
    // exactly 2N rows. So a silent fallback would turn an opt-in optimisation into a deadlock.
    //
    // It requires ALLOW_SNAPSHOT_ISOLATION on the database; without it SQL Server raises Msg 3952, which names
    // the ALTER to run. That is a documented prerequisite of the setting, and a loud failure rather than a
    // silent one — which is also what keeps the reader from ever seeing the rows the write is producing.
    public IArrowArrayStream ExecuteQuery(string sql, IReadOnlyList<SqlParameter>? parameters, bool readYourWrites,
                                          bool materialize, bool snapshotRead, bool pooledOnly = false,
                                          bool atSnapshot = false)
    {
        // ALL routing lives in RouteScan (SqlServerScanRoute.cs) — the rules, their measured whys, and the
        // refusals. This method is the EXECUTION of whatever route came back. Borrowed pin: the stream must
        // not dispose the transaction's connection.
        long txnId = AmbientTransaction.Current;
        var route = RouteScan(readYourWrites, materialize, snapshotRead, txnId, pooledOnly, atSnapshot);
        if (Log.IsEnabled(LogLevel.Debug))
        {
            Log.LogDebug("query [{Conn}{RYW} txn={Txn} params={P} route={Route}]: {Sql}",
                route.Pinned is not null ? "pinned" : "pooled", readYourWrites ? " ryw" : "", txnId,
                parameters?.Count ?? 0, route.Reason, Trunc(sql));
        }
        // A DATA scan can run long (slow ExecuteReader, big row set) — wire a query-interrupt scope so Ctrl+C /
        // timeout cancels the async SqlClient calls. A METADATA read (readYourWrites) is short + happens at
        // bind/catalog time (no live scan context to poll), so it stays uncancelled. See docs/cancellation.md.
        var interrupt = readYourWrites ? null : new InterruptScope(AmbientOpener.Current);
        var token = interrupt?.Token ?? default;
        if (route.Pinned is not null)
        {
            if (MayChangeIsolation(sql))
            {
                MarkIsolationChanged(txnId);
            }
            // The gate is non-null only on the no-MARS read_isolation route, where Drain is forced true — so
            // it is released with the reader already drained and closed, never held across a stream the
            // caller is still pulling from.
            if (route.ExecGate is not null)
            {
                lock (route.ExecGate)
                {
                    return RunPinned(route.Pinned, route.PinnedTransaction, sql, parameters, route.Drain,
                                     interrupt, token);
                }
            }
            return RunPinned(route.Pinned, route.PinnedTransaction, sql, parameters, route.Drain, interrupt,
                             token);
        }

        SqlConnection? connection = null;
        SqlCommand? command = null;
        try
        {
            connection = OpenConnection();
            connection.OpenAsync(token).GetAwaiter().GetResult();
            if (route.Snapshot)
            {
                // PRECONDITION FIRST, and deliberately not a try/catch around the read. SET TRANSACTION
                // ISOLATION LEVEL SNAPSHOT SUCCEEDS on a database that disallows it — SQL Server only raises
                // Msg 3952 later, when a snapshot transaction first touches a USER table, which on this path
                // is inside the lazily-consumed reader. The user would then see it as "failed to read next
                // batch from stream: Snapshot isolation transaction failed ...", naming neither the setting
                // they changed nor the fact that it is OUR opt-in path that requires it.
                EnsureSnapshotIsolationAllowed(connection);

                // Session-scoped, so it governs the implicit transaction this SELECT runs in. Set on every
                // such open rather than once, because assuming it persists would silently give us a READ
                // COMMITTED reader — the shape measured to HANG (unbounded lock wait, no error).
                //
                // ⚠⚠ THE REASON THIS COMMENT USED TO GIVE FOR THAT WAS WRONG, AND THE WRONGNESS HID A LEAK.
                // It said sp_reset_connection "puts the isolation level back to the default". MEASURED
                // 2026-08-25 with Max Pool Size=1, so the next open is provably the same physical
                // connection: it does NOT — a connection released from here comes back out of the pool
                // STILL AT SNAPSHOT. The conclusion above survives (setting it every time is right either
                // way); what it hid is that the level travels the OTHER way too, out of this read and into
                // whatever runs next on that connection. Mostly invisible, until a DDL inside an explicit
                // transaction meets it and SQL Server refuses with Msg 3964. Hence the wrapper below.
                using var iso = connection.CreateCommand();
                iso.CommandText = "SET TRANSACTION ISOLATION LEVEL SNAPSHOT";
                iso.CommandType = CommandType.Text;
                iso.ExecuteNonQuery();
            }
            command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandType = CommandType.Text;
            command.CommandTimeout = ResolveCommandTimeout();
            AddParameters(command, parameters);
            var reader = command.ExecuteReaderAsync(token).GetAwaiter().GetResult();
            // A user batch that may set the level (fabricator_query) goes back to the pool reset, like our own
            // snapshot reads: otherwise every later query of this process on that connection runs at its level.
            IArrowArrayStream pooledStream = route.Snapshot || (MayChangeIsolation(sql) && !Profile.IsWarehouse)
                // ⚠ The wrapper owns the connection so it can restore the isolation level before the pool
                // gets it back; ownsConnection: false is what hands that responsibility over.
                ? new SqlServerSnapshotStream(
                    new DbDataReaderArrowStream(connection, command, reader, ownsConnection: false,
                                                interrupt: interrupt),
                    connection)
                : new DbDataReaderArrowStream(connection, command, reader, interrupt: interrupt);
            return route.Drain ? DrainToMemory(pooledStream) : pooledStream;
        }
        catch
        {
            command?.Dispose();
            connection?.Dispose();
            interrupt?.Dispose();
            throw;
        }
    }

    internal static void AddParameters(SqlCommand command, IReadOnlyList<SqlParameter>? parameters)
    {
        if (parameters is null)
        {
            return;
        }
        foreach (var p in parameters)
        {
            command.Parameters.Add(p);
        }
    }

    public long ExecuteNonQuery(string sql) => ExecuteNonQueryCore(sql, null);

    private long ExecuteNonQueryCore(string sql, IReadOnlyList<SqlParameter>? parameters)
        => ExecuteWriteCommand(sql, parameters, (command, token) =>
        {
            // ExecuteNonQuery returns -1 for statements that don't affect rows
            // (DDL, SET, ...); report 0 for those (matches the C++ mssql extension).
            long affected = Math.Max(0, command.ExecuteNonQueryAsync(token).GetAwaiter().GetResult());
            Log.LogDebug("exec done: affected={Affected}", affected);
            return affected;
        });

    /// <summary>Runs <paramref name="sql"/> on the write connection of the current transaction (a pooled one in
    /// autocommit) and returns what <paramref name="run"/> makes of the command: the shared core of
    /// <see cref="ExecuteNonQueryCore"/> and of a batch that answers with a value (<see cref="DropTable"/>).</summary>
    private T ExecuteWriteCommand<T>(string sql, IReadOnlyList<SqlParameter>? parameters,
                                     Func<SqlCommand, System.Threading.CancellationToken, T> run)
    {
        // A raw exec (fabricator_exec) can be a slow DML (a big UPDATE/DELETE). Cancel it on query interrupt
        // via the async SqlClient token. The opener is set fresh before the exec (FabricatorExecFunction), so
        // AmbientOpener.Current is this statement's ClientContext. See docs/cancellation.md.
        using var interrupt = new InterruptScope(AmbientOpener.Current);
        var (connection, transaction, owns) = BeginWrite();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandType = CommandType.Text;
            command.CommandTimeout = ResolveCommandTimeout();
            command.Transaction = transaction;
            AddParameters(command, parameters);
            Log.LogDebug("exec [txn={Txn} own={Own}]: {Sql}", AmbientTransaction.Current, owns, Trunc(sql));
            return run(command, interrupt.Token);
        }
        finally
        {
            // fabricator_exec('SET TRANSACTION ISOLATION LEVEL …') changes the SESSION: reset a pooled connection
            // before it goes back; on a transaction's pinned connection the level stays for the rest of that
            // transaction (the user's statement) and is reset when the transaction ends.
            bool mayChange = MayChangeIsolation(sql) && !Profile.IsWarehouse;
            if (owns)
            {
                if (mayChange)
                {
                    SqlServerSnapshotStream.RestoreReadCommitted(connection);
                }
                connection.Dispose();
            }
            else if (mayChange)
            {
                MarkIsolationChanged(AmbientTransaction.Current);
            }
        }
    }

    public long BulkInsert(string schemaName, string tableName, IArrowArrayStream data, bool createTable, bool replace,
                           bool checkConstraints, long txnId, IReadOnlyList<string>? partitionColumns,
                           IReadOnlyList<string>? sortColumns, string? schemaMode, bool partitionOverwrite,
                           string? optionsJson)
    {
        RecordTouch(schemaName, tableName, schemaChanged: false);
        RefuseDuckLakeOnWarehouse(tableName);
        if (partitionOverwrite)
        {
            // An overwrite flag must never be silently ignored: SQL Server's bulk path has no partition
            // semantics, so honoring it is impossible — reject rather than quietly appending.
            throw new NotSupportedException(
                "COPY PARTITION_OVERWRITE is a Delta-provider option (dynamic partition overwrite); "
                + "the SQL Server provider has no table-partition semantics on the bulk path.");
        }
        // CETAS-analog (slice B): CREATE TABLE ... WITH (location=..., table_type=...) AS ... — the data is
        // written client-side to S3 (Delta/parquet), then the EXTERNAL TABLE is provisioned over it.
        var withOpts = ParseWithOptions(optionsJson);
        if (withOpts is { External: { } extCreate })
        {
            if (!createTable)
            {
                throw new NotSupportedException("WITH options apply to CREATE TABLE [AS], not to an append.");
            }
            if (replace)
            {
                throw new NotSupportedException(
                    "CREATE OR REPLACE with WITH (location=...) is not supported — DROP the external "
                    + "table first (the storage data is kept; delete/replace it explicitly).");
            }
            if (IsExplicitTxn(txnId))
            {
                throw new NotSupportedException(
                    "CREATE TABLE ... WITH (location=...) writes directly to storage and cannot roll back "
                    + "with an explicit transaction — COMMIT first (autocommit only).");
            }
            var (clientUri, relLocation) = ParseExternalLocation(extCreate.Location);
            var writeSchema = data.Schema; // capture before the stream is consumed
            long extRows = extCreate.TableType == "DELTA"
                ? ExternalTableRouting.CreateDeltaAs(clientUri, data, txnId, partitionColumns, sortColumns)
                : ExternalTableRouting.AppendParquet(clientUri, data);
            // Data first, DDL second: CREATE EXTERNAL TABLE validates the location, so the table must exist.
            ProvisionExternalTable(extCreate, schemaName, tableName, relLocation,
                                   BuildExternalColumnList(writeSchema));
            return extRows;
        }
        // A detected S3 external table's INSERT routes to STORAGE (slice C) — SQL Server itself can't
        // INSERT into it. Plain appends only; CTAS/replace over an external table is not a bulk shape here.
        if (!createTable && !replace && DetectExternalTable(schemaName, tableName) is { } externalTarget)
        {
            return ExternalTableInsert(externalTarget, schemaName, tableName, data, checkConstraints, txnId);
        }
        if (createTable || replace)
        {
            _externalInfo.TryRemove(ExternalKey(schemaName, tableName), out _); // re-probe after re-create
        }
        if (createTable)
        {
            // Refused before any statement: a CTAS declares no PRIMARY KEY, which system versioning needs.
            ResolveTemporal(withOpts, schemaName, tableName, data.Schema, hasPrimaryKey: false, isCtas: true);
        }
        else if (withOpts?.Temporal is not null)
        {
            throw new NotSupportedException("WITH options apply to CREATE TABLE [AS], not to an append.");
        }
        // partitionColumns is a Delta/lakehouse concept; SQL Server table partitioning is out of scope here — ignored.
        // sortColumns (native SORTED BY) becomes a Fabric Warehouse WITH (CLUSTER BY (cols)) on the created table.
        // schemaMode (COPY SCHEMA_MODE merge/overwrite) is a Delta concept — ignored here (SQL Server REPLACE already
        // drops+recreates = adopts the source schema; append is strict — evolve with ALTER ADD COLUMN).
        // The bulk-copy runs on a background task (its own pool thread), so the host can't carry the active
        // transaction id to us via the per-thread ambient — it captured it at begin_bulk and hands it here;
        // we re-establish it on THIS thread so BeginWrite + read-your-writes use the right per-transaction
        // connection (joining an explicit BEGIN's pinned connection; a fresh one in autocommit). This is a
        // DuckDB-managed write that creates + owns the per-transaction connection, so normal mode (not join-only).
        AmbientTransaction.Current = txnId;
        AmbientTransaction.JoinOnly = false;
        var (connection, transaction, owns) = BeginWrite();
        try
        {
            string qualified = Quote(schemaName) + "." + Quote(tableName);
            string objectLiteral = "N'" + (schemaName + "." + tableName).Replace("'", "''") + "'";

            if (replace)
            {
                using var drop = connection.CreateCommand();
                drop.Transaction = transaction;
                drop.CommandText = DropTableBatch(schemaName, tableName, ifExists: true);
                WarnHistoryKept(schemaName, tableName, drop.ExecuteScalar());
            }
            if (createTable)
            {
                using var create = connection.CreateCommand();
                create.Transaction = transaction;
                // CTAS has no GENERATED-column marker (identityColumns null), but add_identity still applies —
                // the auto surrogate key is engine-generated and absent from the SELECT, so the bulk copy skips it.
                create.CommandText = $"IF OBJECT_ID({objectLiteral}, 'U') IS NULL " +
                                     BuildCreateTable(qualified, data.Schema, Profile, null, null, null, sortColumns,
                                                      null, ResolveAddIdentity(), withOpts, _hiddenRowId);
                // Logged because it was previously invisible: the bulk path's DDL is issued inside SqlBulkCopy's
                // own sequence, so a Debug trace showed only "bulk <table>: create=True" and not the statement.
                // Diagnosing the Fabric in-transaction rename failure needed exactly this text.
                Log.LogDebug("bulk ddl [txn={Txn} own={Own}]: {Sql}",
                             AmbientTransaction.Current, owns, Trunc(create.CommandText));
                create.ExecuteNonQuery();
            }

            // If the source maps an IDENTITY column of an existing target, preserve the
            // explicit values (KeepIdentity); otherwise let SQL Server auto-generate them.
            var options = SqlBulkCopyOptions.Default;
            var guidColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!createTable)
            {
                var identityColumns = GetIdentityColumns(connection, transaction, schemaName, tableName, guidColumns);
                if (identityColumns.Count > 0 &&
                    data.Schema.FieldsList.Any(f => identityColumns.Contains(f.Name)))
                {
                    options |= SqlBulkCopyOptions.KeepIdentity;
                }
            }
            // INSERT enforces CHECK / FOREIGN KEY constraints (SqlBulkCopy skips them by
            // default — a bulk-load optimization that would silently accept rows a
            // classic INSERT would reject). COPY/CTAS pass false for bulk-load speed.
            // INSERT also fires the table's triggers, as a T-SQL INSERT does: SqlBulkCopy skips them by default, so an
            // audit trigger silently recorded nothing (measured 2026-11-02: 8 rows inserted, 0 audited). COPY keeps
            // bulk-load semantics (BULK INSERT fires none either), and a CTAS table has no triggers.
            if (checkConstraints)
            {
                options |= SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.FireTriggers;
            }
            // ⚠ Applied to INSERT, CTAS and COPY alike — the semantic is "a NULL in the source is a NULL",
            // which does not vary by statement kind. On a CTAS it is a NO-OP by construction (a freshly
            // created table has no DEFAULT constraints for a NULL to be replaced by — measured), so the
            // paths it changes are INSERT and COPY into an existing table.
            if (ResolveKeepNulls())
            {
                options |= SqlBulkCopyOptions.KeepNulls;
            }

            // THE STAGED `COPY INTO` PATH (warehouse engines, opt-in via mssql_copy_into_staging). Placed
            // here on purpose: after the CREATE, because COPY INTO requires the target table to exist, and
            // after `options`, so the one bulk-copy behaviour it cannot express is decided by exactly the
            // computation the bulk path uses rather than a second, drifting copy of it.
            if (ResolveCopyIntoStaging() is { } staging)
            {
                // ⚠ KeepIdentity has NO COPY INTO equivalent, so the explicit values would be replaced by
                // engine-generated ones — a silently different table. Refuse and name the way back.
                // (`checkConstraints` needs no such guard: a warehouse enforces no CHECK or FOREIGN KEY
                // constraint at all, so SqlBulkCopy's CheckConstraints is already vacuous here — the two
                // paths cannot diverge on it.)
                if (options.HasFlag(SqlBulkCopyOptions.KeepIdentity))
                {
                    throw new NotSupportedException(
                        $"{qualified}: the insert supplies values for an IDENTITY column, which a staged "
                        + "COPY INTO load cannot preserve (the engine would generate its own). Unset "
                        + "mssql_copy_into_staging for this statement to load it over TDS instead.");
                }
                return WarehouseCopyInto.Load(connection, transaction, qualified, staging, data,
                                              ResolveCommandTimeout());
            }

            using var reader = new ArrowDataReader(data, guidColumns);
            using var bulk = new SqlBulkCopy(connection, options, transaction)
                { DestinationTableName = qualified, BulkCopyTimeout = ResolveCommandTimeout() };
            // Map by name (case-insensitive) so source/target column order need not match.
            foreach (var field in data.Schema.FieldsList)
            {
                bulk.ColumnMappings.Add(field.Name, field.Name);
            }
            Log.LogDebug("bulk {Table}: create={Create} replace={Replace} checkConstraints={Check} " +
                         "options={Options} txn={Txn}", qualified, createTable, replace, checkConstraints, options, txnId);
            bulk.WriteToServer(reader);
            Log.LogInformation("bulk {Table}: {Rows} rows copied", qualified, bulk.RowsCopied);
            if (IsDuckLakeMirrorTable(tableName))
            {
                if (!owns && _txns.TryGet(txnId) is { } pending)
                {
                    lock (pending)
                    {
                        (pending.DuckLakeChecks ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(schemaName);
                    }
                }
                else
                {
                    CheckDuckLakeMirror(connection, transaction, schemaName); // autocommit: nothing to wait for
                }
            }
            return bulk.RowsCopied;
        }
        finally
        {
            if (owns)
            {
                connection.Dispose();
            }
        }
    }

    public long ExecuteDelete(string schemaName, string tableName, IArrowArrayStream keys)
        => ExecuteDeleteCore(schemaName, tableName, keys, returned: null);

    public IArrowArrayStream ExecuteDeleteReturning(IReadOnlyList<string> schemaPath, string tableName,
                                                    IArrowArrayStream keys)
    {
        string schemaName = schemaPath.Count == 0 ? string.Empty : schemaPath[schemaPath.Count - 1];
        RefuseReturningOnExternal(schemaName, tableName, keys, "DELETE");
        var returned = new ReturnedRows();
        ExecuteDeleteCore(schemaName, tableName, keys, returned);
        return returned.ToStream(this, schemaName, tableName);
    }

    public IArrowArrayStream ExecuteUpdateReturning(IReadOnlyList<string> schemaPath, string tableName,
                                                    int setColumnCount, IArrowArrayStream data)
    {
        string schemaName = schemaPath.Count == 0 ? string.Empty : schemaPath[schemaPath.Count - 1];
        RefuseReturningOnExternal(schemaName, tableName, data, "UPDATE");
        var returned = new ReturnedRows();
        ExecuteUpdateCore(schemaName, tableName, setColumnCount, data, returned);
        return returned.ToStream(this, schemaName, tableName);
    }

    private void RefuseReturningOnExternal(string schemaName, string tableName, IArrowArrayStream input, string verb)
    {
        if (DetectExternalTable(schemaName, tableName) is not null)
        {
            input.Dispose(); // never leak the imported stream to the finalizer
            throw new NotSupportedException(
                $"{verb} ... RETURNING is not supported on external table {schemaName}.{tableName} (the write "
                + "routes to storage, which returns no OUTPUT rows).");
        }
    }

    /// <summary>
    /// The rows a DML statement's OUTPUT clause returned (RETURNING), collected across the statement's batches —
    /// several result sets when an UPDATE sends one statement per row. The hidden rowid column is dropped, as for
    /// INSERT … RETURNING.
    /// </summary>
    private sealed class ReturnedRows
    {
        private Schema? _schema;
        private readonly List<RecordBatch> _batches = new();

        /// <summary>Reads every result set left on <paramref name="reader"/>; the caller disposes it.</summary>
        public void ReadAll(SqlConnection connection, SqlCommand? command, SqlDataReader reader)
        {
            do
            {
                if (reader.FieldCount == 0)
                {
                    continue;
                }
                var stream = new DbDataReaderArrowStream(connection, command!, reader, ownsConnection: false,
                                                         ownsReader: false);
                _schema ??= WithoutHiddenRowId(stream.Schema);
                RecordBatch? rb;
                while ((rb = stream.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult()) is not null)
                {
                    _batches.Add(WithoutHiddenRowId(rb));
                }
            } while (reader.NextResult());
        }

        public IArrowArrayStream ToStream(SqlServerCatalog catalog, string schemaName, string tableName)
        {
            // nothing affected: an empty stream with the table's own schema
            var schema = _schema ?? catalog.ReturningSchema(schemaName, tableName);
            return new InMemoryArrayStream(schema, _batches);
        }
    }

    /// <summary>
    /// How a statement returns its affected rows (RETURNING). Plain <c>OUTPUT …</c> unless the table has an enabled
    /// trigger: SQL Server then refuses an OUTPUT without INTO (Msg 334), so the rows go INTO a table variable that
    /// the same batch selects afterwards. Its columns are the table's, as <c>sp_describe_first_result_set</c>
    /// reports them (a rowversion becomes <c>binary(8)</c>, which a table variable can take a value into).
    /// </summary>
    private (string Prefix, string Into, string Suffix) ReturningShape(SqlConnection connection,
                                                                     SqlTransaction? transaction, string schemaName,
                                                                     string tableName)
    {
        string qualified = Quote(schemaName) + "." + Quote(tableName);
        using (var probe = connection.CreateCommand())
        {
            probe.Transaction = transaction;
            probe.CommandText = "SELECT COUNT(*) FROM sys.triggers WHERE parent_id = OBJECT_ID(@obj) AND is_disabled = 0";
            probe.Parameters.AddWithValue("@obj", qualified);
            if (Convert.ToInt32(probe.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
            {
                return ("", "", "");
            }
        }
        var columns = new List<string>();
        using (var describe = connection.CreateCommand())
        {
            describe.Transaction = transaction;
            describe.CommandText = "EXEC sys.sp_describe_first_result_set @tsql";
            describe.Parameters.AddWithValue("@tsql", "SELECT * FROM " + qualified);
            using var reader = describe.ExecuteReader();
            while (reader.Read())
            {
                if (reader["is_hidden"] is bool hidden && hidden)
                {
                    continue;
                }
                string type = (string)reader["system_type_name"];
                if (type.Equals("timestamp", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("rowversion", StringComparison.OrdinalIgnoreCase))
                {
                    type = "binary(8)";
                }
                string collation = reader["collation_name"] is string c && c.Length > 0 ? " COLLATE " + c : "";
                columns.Add(Quote((string)reader["name"]) + " " + type + collation + " NULL");
            }
        }
        return ("DECLARE @__fab_returned TABLE (" + string.Join(", ", columns) + "); ",
                " INTO @__fab_returned",
                "; SELECT * FROM @__fab_returned;");
    }

    private Schema ReturningSchema(string schemaName, string tableName)
    {
        var (connection, transaction, owns) = BeginWrite();
        try
        {
            return ReadTableSchema(connection, transaction, Quote(schemaName) + "." + Quote(tableName));
        }
        finally
        {
            if (owns)
            {
                connection.Dispose();
            }
        }
    }

    private long ExecuteDeleteCore(string schemaName, string tableName, IArrowArrayStream keys, ReturnedRows? returned)
    {
        RecordTouch(schemaName, tableName, schemaChanged: false);
        // slice D: a detected external DELTA table's rowid is its Delta IDENTITY column — the DELETE routes
        // to storage (identity -> transient rowid resolution + the delta provider's own rowid DELETE).
        if (DetectExternalTable(schemaName, tableName) is { IdentityColumn: { } delIdCol } extDel)
        {
            // Inside an explicit transaction the rows are buffered in the transaction's Delta session and deleted
            // at COMMIT; in autocommit the DELETE is its own Delta commit.
            long delTxn = AmbientTransaction.Current;
            return ExternalSession(delTxn) is { } delSession
                ? ExternalTableRouting.DeleteByIdentity(extDel.StorageUri!, delIdCol, keys, delTxn, delSession)
                : ExternalTableRouting.DeleteByIdentity(extDel.StorageUri!, delIdCol, keys, delTxn);
        }
        // Cancel a long rowid DELETE (many chunked batches) on query interrupt. The opener is fresh here (the
        // modify operator's Finalize calls FabricatorSetActiveTxn -> SetActiveOpener). See docs/cancellation.md.
        using var interrupt = new InterruptScope(AmbientOpener.Current);
        var token = interrupt.Token;
        var (connection, transaction, owns) = BeginWrite();
        try
        {
        string qualified = Quote(schemaName) + "." + Quote(tableName);
        var keyColumns = keys.Schema.FieldsList.Select(f => f.Name).ToList();
        // the keys as JSON blocks joined with the table (§5.4); keys of a type JSON does not carry exactly keep the OR
        // terms below
        if (Profile.SupportsOpenJson &&
            OpenJsonRows.Columns(connection, transaction, qualified, keys.Schema.FieldsList) is { } jsonKeys)
        {
            long deleted = DeleteByJson(connection, transaction, qualified, keyColumns, jsonKeys, keys, token,
                                        schemaName, tableName, returned);
            Fabricator.Bridge.MemoryProbe.Mark("mssql delete: rowid DML complete", deleted);
            return deleted;
        }
        var keyBindings = DateTimeBindings(connection, transaction, schemaName, tableName, keys.Schema.FieldsList);
        // a warehouse has no OUTPUT: its RETURNING reads the rows back on this connection (ReadBackReturning)
        var shape = returned is null || Profile.IsWarehouse
            ? ("", "", "") : ReturningShape(connection, transaction, schemaName, tableName);

        using var reader = new ArrowDataReader(keys);
        long total = 0;
        var batch = new List<object?[]>();

        void Flush()
        {
            if (batch.Count == 0)
            {
                return;
            }
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandTimeout = ResolveCommandTimeout();
            // RETURNING: the deleted rows, from the statement itself (no second read) — or, on a warehouse,
            // from a SELECT of the same rows just before it, in the same batch and transaction
            bool readBack = returned is not null && Profile.IsWarehouse;
            var sb = new StringBuilder();
            int p = 0;
            for (int r = 0; r < batch.Count; r++)
            {
                if (r > 0)
                {
                    sb.Append(" OR ");
                }
                sb.Append('(');
                for (int c = 0; c < keyColumns.Count; c++)
                {
                    if (c > 0)
                    {
                        sb.Append(" AND ");
                    }
                    string pn = "@p" + p++;
                    sb.Append(Quote(keyColumns[c])).Append(" = ").Append(pn);
                    cmd.Parameters.Add(BindColumnValue(pn, batch[r][c], keyBindings[c]));
                }
                sb.Append(')');
            }
            string where = sb.ToString();
            cmd.CommandText = readBack
                ? "SELECT * FROM " + qualified + " WHERE " + where + "; DELETE FROM " + qualified + " WHERE " + where
                : shape.Item1 + "DELETE FROM " + qualified
                  + (returned is null ? "" : " OUTPUT DELETED.*" + shape.Item2) + " WHERE " + where + shape.Item3;
            if (Log.IsEnabled(LogLevel.Debug))
                Log.LogDebug("dml {Schema}.{Table}: {Sql}", schemaName, tableName, Trunc(cmd.CommandText));
            if (returned is null)
            {
                total += cmd.ExecuteNonQueryAsync(token).GetAwaiter().GetResult();
            }
            else
            {
                using (var rdr = cmd.ExecuteReaderAsync(token).GetAwaiter().GetResult())
                {
                    returned.ReadAll(connection, cmd, rdr);
                }
            }
            batch.Clear();
        }

        while (reader.Read())
        {
            var row = new object?[keyColumns.Count];
            for (int c = 0; c < keyColumns.Count; c++)
            {
                row[c] = reader.IsDBNull(c) ? null : reader.GetValue(c);
            }
            batch.Add(row);
            if (batch.Count >= 500)
            {
                Flush();
            }
        }
        Flush();
        // Row-scaling: this path issues per-row parameterized DML on the pinned connection, so heap must
        // NOT grow with rows. The rowid keys ARE materialized upstream, which is what the mark checks.
        Fabricator.Bridge.MemoryProbe.Mark("mssql delete: rowid DML complete", total);
        return total;
        }
        finally
        {
            if (owns)
            {
                connection.Dispose();
            }
        }
    }

    /// <summary>Whether a DELETE or UPDATE on this table may run as ONE predicate statement (ABI v93/v94). Not
    /// for an EXTERNAL table: its DML is routed to storage by identity (ExecuteDelete/ExecuteUpdate), and a
    /// plain T-SQL statement against it fails. <see cref="DetectExternalTable"/> is cached and answers null at once on a
    /// warehouse engine, so this costs at most one probe per table, at the first DELETE planned.</summary>
    internal bool SupportsDeleteWhereCore(string schemaName, string tableName) =>
        DetectExternalTable(schemaName, tableName) is not { } ext || IsRoutableDelta(ext);

    /// <summary>The UPDATE twin keeps the old rule: an external table's UPDATE goes by identity or not at all.</summary>
    internal bool SupportsUpdateWhereCore(string schemaName, string tableName) =>
        DetectExternalTable(schemaName, tableName) is null;

    /// <summary>An external table whose storage is a Delta table this process can write (s3:// or adls://).</summary>
    internal bool IsExternalDeltaCore(string schemaName, string tableName) =>
        DetectExternalTable(schemaName, tableName) is { } ext && IsRoutableDelta(ext);

    private static bool IsRoutableDelta(ExternalTableInfo ext) =>
        ext.IsDelta && ext.StorageUri is not null && ExternalTableRouting.CanRoute;

    /// <summary>One <c>DELETE FROM [s].[t] WHERE …</c> for an EXACT predicate (ABI v93) — no scan, no rowid.
    /// Same connection routing (the transaction's pinned connection via BeginWrite), the same interrupt scope
    /// and the same parameterized renderer (<see cref="FilterWhereBuilder"/>) as the rowid DELETE and the
    /// scan, so the three cannot drift on how a value is bound.</summary>
    /// <remarks>⚠ The renderer throws on any node it cannot render, and that must stay so: the host sends this
    /// path only predicates it already proved exact, so a silently dropped node would delete rows nobody
    /// named. The returned count is SqlClient's, which — exactly like the rowid path's — includes rows a
    /// trigger affected.</remarks>
    internal long DeleteWhereCore(string schemaName, string tableName, FilterNode? filter,
                                  IArrowArrayStream? filterValues)
    {
        // An external Delta table: the predicate runs against its STORAGE — no identity column needed, which is
        // what the rowid path needs (and what a table SQL Server reads through PolyBase usually lacks).
        if (DetectExternalTable(schemaName, tableName) is { } ext)
        {
            if (!IsRoutableDelta(ext))
            {
                filterValues?.Dispose();
                throw new NotSupportedException(
                    $"fabricator: DELETE on external table {schemaName}.{tableName} is not supported "
                    + "(only an external DELTA table on s3:// or adls:// can be written)");
            }
            RecordTouch(schemaName, tableName, schemaChanged: false);
            long txnId = AmbientTransaction.Current;
            return ExternalSession(txnId) is { } session
                ? ExternalTableRouting.DeleteWhere(ext.StorageUri!, filter, filterValues, txnId, session)
                : ExternalTableRouting.DeleteWhere(ext.StorageUri!, filter, filterValues);
        }
        return DmlWhereCore(schemaName, tableName, null, filter, filterValues);
    }

    /// <summary>One <c>UPDATE [s].[t] SET … WHERE …</c> for exact trees (ABI v94) — no scan, no rowid. Same
    /// routing, interrupt scope and parameter rule as <see cref="DeleteWhereCore"/>; the SET values are rendered
    /// by the same <see cref="FilterWhereBuilder"/>, so a constant is bound exactly as a predicate constant is.
    /// </summary>
    internal long UpdateWhereCore(string schemaName, string tableName, IReadOnlyList<SetAssignment> set,
                                  FilterNode? filter, IArrowArrayStream? filterValues) =>
        DmlWhereCore(schemaName, tableName, set, filter, filterValues);

    private long DmlWhereCore(string schemaName, string tableName, IReadOnlyList<SetAssignment>? set,
                              FilterNode? filter, IArrowArrayStream? filterValues)
    {
        RecordTouch(schemaName, tableName, schemaChanged: false);
        var values = ReadFilterValues(filterValues); // consumes + disposes the stream
        using var interrupt = new InterruptScope(AmbientOpener.Current);
        var (connection, transaction, owns) = BeginWrite();
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandTimeout = ResolveCommandTimeout();
            var qualified = Quote(schemaName) + "." + Quote(tableName);
            // ONE builder for the SET values and the predicate: they share the constant batch, and the builder
            // numbers its parameters itself, so the two cannot collide.
            var builder = new FilterWhereBuilder(values, Profile.SupportsOpenJson);
            var sql = new StringBuilder();
            if (set is null)
            {
                sql.Append("DELETE FROM ").Append(qualified);
            }
            else
            {
                sql.Append("UPDATE ").Append(qualified).Append(" SET ");
                for (int i = 0; i < set.Count; i++)
                {
                    sql.Append(i == 0 ? "" : ", ").Append(Quote(set[i].Col)).Append(" = ")
                       .Append(builder.BuildValue(set[i].Value));
                }
            }
            if (filter is not null)
            {
                sql.Append(" WHERE ").Append(builder.Build(filter));
            }
            cmd.Parameters.AddRange(builder.Parameters.ToArray());
            cmd.CommandText = sql.ToString();
            if (Log.IsEnabled(LogLevel.Debug))
                Log.LogDebug("dml {Schema}.{Table}: {Kind}-where {Sql} [params={Count}]", schemaName, tableName,
                             set is null ? "delete" : "update", Trunc(cmd.CommandText), cmd.Parameters.Count);
            return cmd.ExecuteNonQueryAsync(interrupt.Token).GetAwaiter().GetResult();
        }
        finally
        {
            if (owns)
            {
                connection.Dispose();
            }
        }
    }

    /// <summary>Rows per SqlBatch in the rowid UPDATE (one statement each, one round trip per batch). Measured on
    /// 20,000 rows: 500, 2048 and 10000 are within noise of each other, box and Fabric SQL database alike — from
    /// 500 on the round trips no longer count and the per-statement execution on the server does.</summary>
    private const int UpdateBatchRows = 500;

    /// <summary>A row id as text, for finding the rows of one row id in a block: the values from
    /// <paramref name="start"/> on, each with its type and in full precision (a DateTime to the tick — two keys that
    /// differ in their microseconds are two row ids).</summary>
    private static string RowIdKey(object?[] row, int start)
    {
        var key = new StringBuilder();
        for (int c = start; c < row.Length; c++)
        {
            key.Append(row[c] switch
            {
                null => "\u0000",
                byte[] b => "b:" + Convert.ToBase64String(b),
                DateTime d => "d:" + d.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                DateTimeOffset d => "o:" + d.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                IFormattable f => f.GetType().Name + ":" + f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                var o => o.GetType().Name + ":" + o,
            }).Append('\u0001');
        }
        return key.ToString();
    }

    /// <summary>The rowid DELETE as <c>DELETE t FROM … AS t JOIN OPENJSON(@j) WITH (…) AS j ON &lt;key&gt;</c>, one
    /// statement per <see cref="OpenJsonRows.BlockRows"/> keys (docs/duckdb-2.0-remote-execution.md §5.4). A key that
    /// appears twice deletes its row once, as the OR terms do. RETURNING: the deleted rows from the statement's OUTPUT
    /// (through a table variable when the table has a trigger), on a warehouse from a SELECT of the same join just
    /// before the DELETE, in the same batch.</summary>
    private long DeleteByJson(SqlConnection connection, SqlTransaction? transaction, string qualified,
                              List<string> keyColumns, OpenJsonRows.Column[] jsonKeys, IArrowArrayStream keys,
                              CancellationToken token, string schemaName, string tableName, ReturnedRows? returned)
    {
        var join = new StringBuilder(qualified).Append(" AS t JOIN ").Append(OpenJsonRows.Source("@j", jsonKeys))
            .Append(" ON ");
        for (int c = 0; c < keyColumns.Count; c++)
        {
            join.Append(c > 0 ? " AND " : "").Append("t.").Append(Quote(keyColumns[c])).Append(" = j.[c").Append(c).Append(']');
        }
        bool readBack = returned is not null && Profile.IsWarehouse;
        var shape = returned is null || readBack ? ("", "", "") : ReturningShape(connection, transaction, schemaName, tableName);
        string text = readBack
            ? "SELECT t.* FROM " + join + "; DELETE t FROM " + join
            : shape.Item1 + "DELETE t" + (returned is null ? "" : " OUTPUT DELETED.*" + shape.Item2) + " FROM " + join
              + shape.Item3;
        if (Log.IsEnabled(LogLevel.Debug))
            Log.LogDebug("dml {Schema}.{Table}: {Sql}", schemaName, tableName, Trunc(text));
        using var reader = new ArrowDataReader(keys);
        var rows = new List<object?[]>();
        long total = 0;
        void Flush()
        {
            if (rows.Count == 0)
            {
                return;
            }
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandTimeout = ResolveCommandTimeout();
            cmd.CommandText = text;
            cmd.Parameters.Add(OpenJsonRows.Parameter("@j", rows, jsonKeys));
            if (returned is null)
            {
                total += cmd.ExecuteNonQueryAsync(token).GetAwaiter().GetResult();
            }
            else
            {
                using var rdr = cmd.ExecuteReaderAsync(token).GetAwaiter().GetResult();
                returned.ReadAll(connection, cmd, rdr);
            }
            rows.Clear();
        }
        while (reader.Read())
        {
            var row = new object?[keyColumns.Count];
            for (int c = 0; c < keyColumns.Count; c++)
            {
                row[c] = reader.IsDBNull(c) ? null : reader.GetValue(c);
            }
            rows.Add(row);
            if (rows.Count >= OpenJsonRows.BlockRows)
            {
                Flush();
            }
        }
        Flush();
        return total;
    }

    /// <summary>The rowid UPDATE as <c>UPDATE t SET … FROM … AS t JOIN OPENJSON(@j) WITH (…) AS j ON &lt;key&gt;</c>, one
    /// statement per <see cref="OpenJsonRows.BlockRows"/> rows (docs/duckdb-2.0-remote-execution.md §5.4). A row id
    /// that appears twice keeps its LAST row, as the per-row statements do: within a block the earlier one is dropped
    /// (two matches in one join would let the server pick either), across blocks the later statement runs later.
    /// RETURNING then reports the row once, with its final values — as DuckDB does (measured: a double match in a local
    /// UPDATE … FROM returns one row), where one statement per row returned it twice. From the statement's OUTPUT
    /// (through a table variable when the table has a trigger), on a warehouse from a SELECT of the same join just
    /// after the UPDATE, in the same batch — so there a row's key must not change.</summary>
    private long UpdateByJson(SqlConnection connection, SqlTransaction? transaction, string qualified,
                              List<string> columns, int setColumnCount, OpenJsonRows.Column[] jsonColumns,
                              IArrowArrayStream data, CancellationToken token, string schemaName, string tableName,
                              ReturnedRows? returned)
    {
        var join = new StringBuilder(qualified).Append(" AS t JOIN ").Append(OpenJsonRows.Source("@j", jsonColumns))
            .Append(" ON ");
        for (int c = setColumnCount; c < columns.Count; c++)
        {
            join.Append(c > setColumnCount ? " AND " : "").Append("t.").Append(Quote(columns[c])).Append(" = j.[c")
               .Append(c).Append(']');
        }
        bool readBack = returned is not null && Profile.IsWarehouse;
        var shape = returned is null || readBack ? ("", "", "") : ReturningShape(connection, transaction, schemaName, tableName);
        var sql = new StringBuilder(shape.Item1).Append("UPDATE t SET ");
        for (int c = 0; c < setColumnCount; c++)
        {
            sql.Append(c > 0 ? ", " : "").Append(Quote(columns[c])).Append(" = j.[c").Append(c).Append(']');
        }
        if (returned is not null && !readBack)
        {
            sql.Append(" OUTPUT INSERTED.*").Append(shape.Item2);
        }
        sql.Append(" FROM ").Append(join).Append(shape.Item3);
        if (readBack)
        {
            sql.Append("; SELECT t.* FROM ").Append(join);
        }
        string text = sql.ToString();
        // a warehouse reads the rows back by their key: under RETURNING DuckDB assigns every column, the key included
        // (`id = id`), so a key column's new value must equal its old one, row by row
        var keyAssignments = new List<(int Set, int Key)>();
        if (readBack)
        {
            for (int c = 0; c < setColumnCount; c++)
            {
                for (int k = setColumnCount; k < columns.Count; k++)
                {
                    if (string.Equals(columns[c], columns[k], StringComparison.OrdinalIgnoreCase))
                    {
                        keyAssignments.Add((c, k));
                    }
                }
            }
        }
        if (Log.IsEnabled(LogLevel.Debug))
            Log.LogDebug("dml {Schema}.{Table}: {Sql}", schemaName, tableName, Trunc(text));
        using var reader = new ArrowDataReader(data);
        var rows = new List<object?[]>();
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        long total = 0;
        void Flush()
        {
            if (rows.Count == 0)
            {
                return;
            }
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandTimeout = ResolveCommandTimeout();
            cmd.CommandText = text;
            cmd.Parameters.Add(OpenJsonRows.Parameter("@j", rows, jsonColumns));
            if (returned is null)
            {
                total += cmd.ExecuteNonQueryAsync(token).GetAwaiter().GetResult();
            }
            else
            {
                using var rdr = cmd.ExecuteReaderAsync(token).GetAwaiter().GetResult();
                returned.ReadAll(connection, cmd, rdr);
                if (readBack)
                {
                    total += Math.Max(0, rdr.RecordsAffected);
                }
            }
            rows.Clear();
            byKey.Clear();
        }
        while (reader.Read())
        {
            var row = new object?[columns.Count];
            for (int c = 0; c < columns.Count; c++)
            {
                row[c] = reader.IsDBNull(c) ? null : reader.GetValue(c);
            }
            foreach (var (set, keyCol) in keyAssignments)
            {
                if (!Equals(row[set], row[keyCol]))
                {
                    throw new NotSupportedException(
                        $"UPDATE ... RETURNING that changes the key column '{columns[keyCol]}' is not supported on a "
                        + "warehouse engine (it has no OUTPUT clause, so the rows are read back by their key).");
                }
            }
            string k = RowIdKey(row, setColumnCount);
            if (byKey.TryGetValue(k, out int earlier))
            {
                rows[earlier] = row; // the last row of a row id wins
                continue;
            }
            byKey[k] = rows.Count;
            rows.Add(row);
            if (rows.Count >= OpenJsonRows.BlockRows)
            {
                Flush();
            }
        }
        Flush();
        return total;
    }

    public long ExecuteUpdate(string schemaName, string tableName, int setColumnCount, IArrowArrayStream data)
        => ExecuteUpdateCore(schemaName, tableName, setColumnCount, data, returned: null);

    /// <summary>
    /// The rowid UPDATE on a warehouse engine: ONE set-based statement per block of rows,
    /// <c>UPDATE t SET … FROM t JOIN (VALUES …) v ON &lt;key&gt;</c>. A warehouse has no index, so every per-row
    /// statement of the regular path is a scan plus a write of its own — measured on Fabric Warehouse: 10 rows in
    /// 5.3 s (docs/warehouse-support.md §6.8a). A row id that appears twice keeps its LAST row, as the per-row
    /// statements do; two matches in one join would let the server pick either. RETURNING (<paramref name="returned"/>)
    /// reads the updated rows back by the same VALUES in the same batch: a warehouse has no OUTPUT clause, and its
    /// write transaction (SNAPSHOT) sees its own update.
    /// </summary>
    private long UpdateByValuesJoin(SqlConnection connection, SqlTransaction? transaction, string qualified,
                                    List<string> columns, int setColumnCount, System.Data.SqlDbType?[] bindings,
                                    ArrowDataReader reader, CancellationToken token, string schemaName, string tableName,
                                    ReturnedRows? returned)
    {
        int rowsPerStatement = Math.Max(1, 2000 / columns.Count);
        var head = new StringBuilder("UPDATE t SET ");
        for (int c = 0; c < setColumnCount; c++)
        {
            head.Append(c > 0 ? ", " : "").Append(Quote(columns[c])).Append(" = v.[c").Append(c).Append(']');
        }
        head.Append(" FROM ").Append(qualified).Append(" AS t JOIN ");
        var tail = new StringBuilder(" AS v(");
        for (int c = 0; c < columns.Count; c++)
        {
            tail.Append(c > 0 ? ", " : "").Append("[c").Append(c).Append(']');
        }
        tail.Append(") ON ");
        for (int c = setColumnCount; c < columns.Count; c++)
        {
            tail.Append(c > setColumnCount ? " AND " : "").Append("t.").Append(Quote(columns[c])).Append(" = v.[c")
                .Append(c).Append(']');
        }

        // RETURNING reads the rows back by their key, so a row must keep its key. Under RETURNING DuckDB assigns
        // EVERY column, the key included (`id = id`, BindUpdateConstraints), so the test is per row: a key column's
        // new value must equal its old one.
        var keyAssignments = new List<(int Set, int Key)>();
        if (returned is not null)
        {
            for (int c = 0; c < setColumnCount; c++)
            {
                for (int k = setColumnCount; k < columns.Count; k++)
                {
                    if (string.Equals(columns[c], columns[k], StringComparison.OrdinalIgnoreCase))
                    {
                        keyAssignments.Add((c, k));
                    }
                }
            }
        }

        long total = 0;
        // key -> the row's values; insertion order kept so a block's statement is stable
        var block = new Dictionary<string, object?[]>();
        var order = new List<string>();
        void Flush()
        {
            if (block.Count == 0)
            {
                return;
            }
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandTimeout = ResolveCommandTimeout();
            var values = new StringBuilder("(VALUES ");
            int p = 0;
            for (int r = 0; r < order.Count; r++)
            {
                var row = block[order[r]];
                values.Append(r > 0 ? ", (" : "(");
                for (int c = 0; c < row.Length; c++)
                {
                    string pn = "@p" + p++;
                    values.Append(c > 0 ? ", " : "").Append(pn);
                    cmd.Parameters.Add(BindColumnValue(pn, row[c], bindings[c]));
                }
                values.Append(')');
            }
            values.Append(')');
            cmd.CommandText = head + values.ToString() + tail
                + (returned is null ? "" : "; SELECT t.* FROM " + qualified + " AS t JOIN " + values + tail);
            if (Log.IsEnabled(LogLevel.Debug))
                Log.LogDebug("dml {Schema}.{Table}: {Sql}", schemaName, tableName, Trunc(cmd.CommandText));
            if (returned is null)
            {
                total += cmd.ExecuteNonQueryAsync(token).GetAwaiter().GetResult();
            }
            else
            {
                using var rdr = cmd.ExecuteReaderAsync(token).GetAwaiter().GetResult();
                returned.ReadAll(connection, cmd, rdr);
                total += Math.Max(0, rdr.RecordsAffected);
            }
            block.Clear();
            order.Clear();
        }

        while (reader.Read())
        {
            var row = new object?[columns.Count];
            for (int c = 0; c < columns.Count; c++)
            {
                row[c] = reader.IsDBNull(c) ? null : reader.GetValue(c);
            }
            foreach (var (set, keyCol) in keyAssignments)
            {
                if (!Equals(row[set], row[keyCol]))
                {
                    throw new NotSupportedException(
                        $"UPDATE ... RETURNING that changes the key column '{columns[keyCol]}' is not supported on a "
                        + "warehouse engine (it has no OUTPUT clause, so the rows are read back by their key).");
                }
            }
            var k = RowIdKey(row, setColumnCount);
            if (!block.ContainsKey(k))
            {
                if (block.Count >= rowsPerStatement)
                {
                    Flush();
                }
                order.Add(k);
            }
            block[k] = row;
        }
        Flush();
        return total;
    }

    private long ExecuteUpdateCore(string schemaName, string tableName, int setColumnCount, IArrowArrayStream data,
                                   ReturnedRows? returned)
    {
        RecordTouch(schemaName, tableName, schemaChanged: false);
        // slice D: identity-keyed UPDATE routes to storage (see ExecuteDelete). SET of the identity column
        // itself is rejected — it is engine-assigned.
        if (DetectExternalTable(schemaName, tableName) is { IdentityColumn: { } updIdCol } extUpd)
        {
            // A refusal must not leak the imported update stream (finalizer segfault) — dispose it.
            for (int j = 0; j < setColumnCount; j++)
            {
                if (string.Equals(data.Schema.FieldsList[j].Name, updIdCol, StringComparison.OrdinalIgnoreCase))
                {
                    data.Dispose();
                    throw new NotSupportedException(
                        $"UPDATE of the identity column '{updIdCol}' on external table "
                        + $"{schemaName}.{tableName} is not supported (engine-assigned).");
                }
            }
            long updTxn = AmbientTransaction.Current;
            return ExternalSession(updTxn) is { } updSession
                ? ExternalTableRouting.UpdateByIdentity(extUpd.StorageUri!, updIdCol, setColumnCount, data, updTxn,
                    updSession)
                : ExternalTableRouting.UpdateByIdentity(extUpd.StorageUri!, updIdCol, setColumnCount, data);
        }
        // Cancel a long rowid UPDATE (one statement per matched row, batched) on query interrupt. Opener is fresh (the
        // modify Finalize's FabricatorSetActiveTxn -> SetActiveOpener). See docs/cancellation.md.
        using var interrupt = new InterruptScope(AmbientOpener.Current);
        var token = interrupt.Token;
        var (connection, transaction, owns) = BeginWrite();
        try
        {
        string qualified = Quote(schemaName) + "." + Quote(tableName);
        var columns = data.Schema.FieldsList.Select(f => f.Name).ToList();
        int keyStart = setColumnCount;
        // the rows as JSON blocks joined with the table (§5.4), on a warehouse too; columns of a type JSON does not
        // carry exactly keep the paths below
        if (Profile.SupportsOpenJson &&
            OpenJsonRows.Columns(connection, transaction, qualified, data.Schema.FieldsList) is { } jsonColumns)
        {
            long updated = UpdateByJson(connection, transaction, qualified, columns, setColumnCount, jsonColumns, data,
                                        token, schemaName, tableName, returned);
            Fabricator.Bridge.MemoryProbe.Mark("mssql update: rowid DML complete", updated);
            return updated;
        }
        var bindings = DateTimeBindings(connection, transaction, schemaName, tableName, data.Schema.FieldsList);
        if (Profile.IsWarehouse)
        {
            using var rows = new ArrowDataReader(data);
            long n = UpdateByValuesJoin(connection, transaction, qualified, columns, setColumnCount, bindings, rows,
                                        token, schemaName, tableName, returned);
            Fabricator.Bridge.MemoryProbe.Mark("mssql update: rowid DML complete", n);
            return n;
        }

        // One statement per row, the same text for every row, sent UpdateBatchRows at a time as one SqlBatch: one
        // round trip per block instead of per row, while each row keeps its own statement — so a row id that
        // appears twice still means "the last one wins", exactly as row by row.
        // a warehouse has no OUTPUT: its RETURNING reads the rows back on this connection (ReadBackReturning)
        var shape = returned is null || Profile.IsWarehouse
            ? ("", "", "") : ReturningShape(connection, transaction, schemaName, tableName);
        var sb = new StringBuilder(shape.Item1).Append("UPDATE ").Append(qualified).Append(" SET ");
        for (int c = 0; c < setColumnCount; c++)
        {
            if (c > 0)
            {
                sb.Append(", ");
            }
            sb.Append(Quote(columns[c])).Append(" = @s").Append(c);
        }
        // RETURNING: each row's new values, from the statement itself
        sb.Append(returned is null ? "" : " OUTPUT INSERTED.*" + shape.Item2).Append(" WHERE ");
        for (int c = keyStart; c < columns.Count; c++)
        {
            if (c > keyStart)
            {
                sb.Append(" AND ");
            }
            sb.Append(Quote(columns[c])).Append(" = @k").Append(c);
        }
        sb.Append(shape.Item3);
        string sql = sb.ToString();
        if (Log.IsEnabled(LogLevel.Debug))
            Log.LogDebug("dml {Schema}.{Table}: {Sql}", schemaName, tableName, Trunc(sql));

        using var reader = new ArrowDataReader(data);
        long total = 0;
        var batch = new SqlBatch(connection, transaction) { Timeout = ResolveCommandTimeout() };
        try
        {
            void Flush()
            {
                if (batch.BatchCommands.Count == 0)
                {
                    return;
                }
                if (returned is null)
                {
                    total += batch.ExecuteNonQueryAsync(token).GetAwaiter().GetResult();
                }
                else
                {
                    // one OUTPUT result set per statement of the batch
                    using var rdr = batch.ExecuteReaderAsync(token).GetAwaiter().GetResult();
                    returned.ReadAll(connection, null, rdr);
                }
                batch.BatchCommands.Clear();
            }

            while (reader.Read())
            {
                var cmd = new SqlBatchCommand(sql);
                for (int c = 0; c < columns.Count; c++)
                {
                    string pn = (c < keyStart ? "@s" : "@k") + c;
                    cmd.Parameters.Add(BindColumnValue(pn, reader.IsDBNull(c) ? null : reader.GetValue(c), bindings[c]));
                }
                batch.BatchCommands.Add(cmd);
                if (batch.BatchCommands.Count >= UpdateBatchRows)
                {
                    Flush();
                }
            }
            Flush();
        }
        finally
        {
            batch.Dispose();
        }
        Fabricator.Bridge.MemoryProbe.Mark("mssql update: rowid DML complete", total);
        return total;
        }
        finally
        {
            if (owns)
            {
                connection.Dispose();
            }
        }
    }

    public IArrowArrayStream InsertReturning(string schemaName, string tableName, IArrowArrayStream rows)
    {
        if (Profile.ReturnsByReadBack)
        {
            return InsertReturningComputed(schemaName, tableName, rows);
        }
        if (Profile.IsWarehouse)
        {
            // refused BEFORE any statement reaches the server: on a warehouse a failing statement aborts the
            // whole transaction (warehouse-support.md §6.5)
            rows.Dispose();
            throw new NotSupportedException(
                "INSERT ... RETURNING is not supported on Synapse (no OUTPUT clause) — use a plain INSERT.");
        }
        RecordTouch(schemaName, tableName, schemaChanged: false);
        if (DetectExternalTable(schemaName, tableName) is not null)
        {
            rows.Dispose(); // never leak the imported stream to the finalizer
            throw new NotSupportedException(
                $"INSERT ... RETURNING is not supported on external table {schemaName}.{tableName} "
                + "(the write routes to storage, which returns no OUTPUT INSERTED rows) — "
                + "use a plain INSERT.");
        }
        var (connection, transaction, owns) = BeginWrite();
        try
        {
            string qualified = Quote(schemaName) + "." + Quote(tableName);
            var columns = rows.Schema.FieldsList.Select(f => f.Name).ToList();
            string columnList = string.Join(", ", columns.Select(Quote));
            var bindings = DateTimeBindings(connection, transaction, schemaName, tableName, rows.Schema.FieldsList);
            var shape = ReturningShape(connection, transaction, schemaName, tableName);

            using var reader = new ArrowDataReader(rows);
            var batch = new List<object?[]>();
            Schema? outputSchema = null;
            var outputBatches = new List<RecordBatch>();

            void Flush()
            {
                if (batch.Count == 0)
                {
                    return;
                }
                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                var sb = new StringBuilder(shape.Item1).Append("INSERT INTO ").Append(qualified).Append(" (")
                    .Append(columnList).Append(") OUTPUT INSERTED.*").Append(shape.Item2).Append(" VALUES ");
                int p = 0;
                for (int r = 0; r < batch.Count; r++)
                {
                    if (r > 0)
                    {
                        sb.Append(", ");
                    }
                    sb.Append('(');
                    for (int c = 0; c < columns.Count; c++)
                    {
                        if (c > 0)
                        {
                            sb.Append(", ");
                        }
                        string pn = "@p" + p++;
                        sb.Append(pn);
                        cmd.Parameters.Add(BindColumnValue(pn, batch[r][c], bindings[c]));
                    }
                    sb.Append(')');
                }
                sb.Append(shape.Item3);
                cmd.CommandText = sb.ToString();
                var rdr = cmd.ExecuteReader();
                // The OUTPUT result set is the inserted rows; materialize them as Arrow
                // batches (borrowed connection — only the reader/command are disposed).
                using var stream = new DbDataReaderArrowStream(connection, cmd, rdr, ownsConnection: false);
                outputSchema ??= WithoutHiddenRowId(stream.Schema);
                RecordBatch? rb;
                while ((rb = stream.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult()) is not null)
                {
                    outputBatches.Add(WithoutHiddenRowId(rb));
                }
                batch.Clear();
            }

            while (reader.Read())
            {
                var row = new object?[columns.Count];
                for (int c = 0; c < columns.Count; c++)
                {
                    row[c] = reader.IsDBNull(c) ? null : reader.GetValue(c);
                }
                batch.Add(row);
                if (batch.Count >= 1000) // SQL Server's row-constructor VALUES limit
                {
                    Flush();
                }
            }
            Flush();

            // No rows inserted: return an empty stream carrying the table's schema.
            outputSchema ??= ReadTableSchema(connection, transaction, qualified);
            return new InMemoryArrayStream(outputSchema, outputBatches);
        }
        finally
        {
            if (owns)
            {
                connection.Dispose();
            }
        }
    }

    // Reads a table's column layout (zero rows) as an Arrow schema.
    private static Schema ReadTableSchema(SqlConnection connection, SqlTransaction? transaction, string qualified)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"SELECT * FROM {qualified} WHERE 1 = 0";
        using var rdr = cmd.ExecuteReader();
        using var stream = new DbDataReaderArrowStream(connection, cmd, rdr, ownsConnection: false);
        return stream.Schema;
    }

    // ── catalog discovery (the five dedicated list members — ABI v72; the kind multiplexer is gone). All
    // use ExecuteMetadataQuery (read-your-writes: routed through the pinned write connection when one
    // exists, regardless of MARS) so a table/columns just created in this transaction are visible —
    // otherwise the self-healing cache would evict a freshly CREATEd table on a non-MARS engine (Fabric).
    // The per-TABLE questions do not live here at all any more: they are the typed ITableBinding members
    // (SqlServerTable.cs), reached through the host's table_* session. The 4c re-encoders
    // (NameStream/RowCountStream/NdvStream) died with the transport they encoded for; the ABSENCE contract
    // (error 208 → ObjectNotFoundException) lives on ColumnsSchemaCore.

    /// <summary>SQL Server error 208, "Invalid object name" — the server's own statement that the object is
    /// not there (or not visible to this principal, which it reports identically on purpose).</summary>
    internal const int InvalidObjectNameError = 208;

    // schema_filter/table_filter (ATTACH options) are applied here so discovery sees only matches —
    // the provider owns its filtering (the C++ core does not know these option names). No filter set =>
    // stream the query directly (no materialization).
    public IArrowArrayStream GetSchemas() => SchemasMetadata();

    // ⚠ THE ONE HOOK THAT MEANS "the host is (re)discovering this catalog", and the comment and DEFAULT
    // cache is dropped here because of it. GetTables is reached from exactly two places —
    // the ATTACH (where the cache is unset anyway) and FabricatorCatalog::RefreshCache, i.e.
    // fabricator_refresh_cache / fabricator_invalidate_cache. Entry MATERIALIZATION does not come through
    // here (that is table_open/table_info), so this costs nothing per enumeration.
    //
    // ⚠⚠ Without it the documented escape hatch does not work: the cache is loaded ONCE per table,
    // so a comment or default changed OUT OF BAND — or a whole table created out of band — stayed invisible
    // for the life of the ATTACH, with fabricator_refresh_cache appearing to do the job because it really
    // does refresh everything ELSE. Found 2026-09-09 by a mutant that SURVIVED: the gate's "a non-literal
    // default is withheld" row was passing because the stale cache had never heard of the column at all.
    public IArrowArrayStream GetTables()
    {
        InvalidateMetadata();
        return _schemaFilter is null && _tableFilter is null
            ? ExecuteMetadataQuery(TablesSql)
            : FilteredTables();
    }

    /// <summary>Discovered routines (user functions and procedures, plus each one's <c>_each</c> form), the bespoke
    /// session-tag function and the provider's declared catalog functions. <c>function_filter</c> applies to all of
    /// them by NAME; <c>schema_filter</c> is applied by the host, which registers only functions whose schema it
    /// registered.</summary>
    public IEnumerable<FunctionDeclaration> GetFunctions()
    {
        var all = new List<FunctionDeclaration>();
        foreach (var r in ReadMetadataRows(FunctionsSql, 6))
        {
            all.Add(new FunctionDeclaration(r[0]!, r[1]!, r[2]!,
                int.Parse(r[3] ?? "0", System.Globalization.CultureInfo.InvariantCulture), r[4] ?? "", r[5] ?? ""));
        }
        all.AddRange(Functions.Declarations(ExpandAllSchemas));
        return _functionFilter is null ? all : all.FindAll(d => _functionFilter.IsMatch(d.Name));
    }

    // Provider-declared CATALOG-BOUND macros (schema, name, create_sql) — bound by the host into this
    // catalog's schemas as db.schema.m(...). Note this deliberately does NOT go through
    // FunctionsMetadataSql: a macro body is a local declaration, so embedding it in a T-SQL literal to send
    // to the server and read back would be pure waste, and would make the declaration depend on server
    // reachability. Gated by schema_filter host-side (a macro whose schema was not registered is dropped).
    public IEnumerable<CatalogMacroDefinition> GetMacros() => CustomFunctions.CatalogMacros;

    public IEnumerable<ViewDefinition> GetViews() => CustomFunctions.CatalogViews;

    // The detected capability profile as (property, value) rows — the fabricator_server_info() diagnostic.
    // Built from the in-memory profile (not a re-query), so it surfaces the derived flags.
    public IArrowArrayStream GetServerInfo() => ServerInfoStream();

    /// <summary>Ambient-transaction resolution for a table BIND: an EXISTING transaction only (TryGet) —
    /// lazy creation preserved exactly, an autocommit metadata read allocates nothing (the first write /
    /// read-isolation pin still GetOrCreates through its own paths).</summary>
    public ITransaction? ResolveTransaction(long txnId) => txnId != 0 ? _txns.TryGet(txnId) : null;

    // The host-consumed capability doc (ABI v71, read once at ATTACH). Derived from the SAME Profile field
    // the diagnostic ServerInfoStream row reads, so the two surfaces cannot drift. Accessing Profile detects
    // it on first use — the first connection this path always paid (the old host-side FetchBinaryCollation
    // triggered the identical detection through the kind-7 stream). `exact_filter_pushdown` is deliberately
    // absent (= false): this provider's filter pushdown is best-effort/superset and DuckDB must re-apply.
    /// <summary>
    /// ATTACH-time init (ABI v78): connect once and detect the engine profile, HERE, where a failure is
    /// attributable to the ATTACH rather than to whichever metadata call happened to run first.
    /// </summary>
    /// <remarks>
    /// It costs nothing new — this connection was already paid inside the ATTACH statement, because
    /// <see cref="CapabilitiesJson"/> reads <c>Profile.IsBinaryCollation</c> and the discovery SQL follows
    /// immediately. What changes is WHERE it happens and therefore what a failure says.
    ///
    /// <para>⚠ <see cref="EnsureProfile"/> KEEPS its double-checked lazy guard and must: a catalog reached
    /// through <c>fabricator_query</c>/<c>fabricator_exec</c> with a raw connection string never goes through
    /// the host's catalog load, so it never receives this call. This is an eager trigger, not a replacement.
    /// </para>
    /// </remarks>
    public void Initialize() => EnsureProfile();

    // `remote_select`: the host may hand this catalog a whole SELECT as a Substrait plan
    // (src/catalog/fabricator_remote_select.cpp, ABI v96). Opt-in through the `remote_pushdown` ATTACH option,
    // not on a warehouse engine (measured against box SQL Server only), and only where UTF-8 collations exist
    // (SQL Server 2019+, Azure SQL): exact string semantics rest on them (docs/duckdb-2.0-remote-execution.md §3.6).
    // bind_schema_cacheable: the scan's schema-only describe (`SELECT * … WHERE 1 = 0`) has no side effect here —
    // it pins nothing and reads nothing — so the host may reuse a table entry's first describe for later binds
    // of that entry. Every DDL through this catalog already REPLACES the entry, so the reuse lives exactly as
    // long as the entry's own column list. (Delta does not declare it: its describe seeds the statement's
    // snapshot pin, see verify_delta_autocommit_pin.)
    // default_schema: the login's SCHEMA_NAME(), which the host reports as the catalog's DuckDB default schema
    // (FabricatorCatalog::GetDefaultSchema), so `db.t`, `USE db` and DuckLake's metadata schema resolve to it
    // instead of DuckDB's `main`, which a SQL Server database normally does not have. Serialized, not
    // spliced: a schema name is user-controlled text.
    public string CapabilitiesJson
        => "{\"bind_schema_cacheable\":true," +
           $"\"superset_filter_pushdown\":{(_dynamicFilters ? "true" : "false")}," +
           // RETURNING comes from T-SQL OUTPUT, which a warehouse engine does not have (measured on Fabric Warehouse:
           // "OUTPUT is not supported." on DELETE, UPDATE, INSERT and MERGE alike) — the host then refuses at plan time
           $"\"dml_returning\":{(!Profile.IsWarehouse || Profile.ReturnsByReadBack ? "true" : "false")}," +
           $"\"default_schema\":{JsonSerializer.Serialize(Profile.DefaultSchema)}," +
           $"\"pushdown_boundary\":\"{_pushdownBoundary}\"," +
           // schema_by_name: with a schema_filter set, a schema it left out is still reachable when a statement
           // names it (ISchemaByName) — the filter bounds enumeration, never access by name. Without a filter
           // discovery returns every schema there is, so the host need not ask.
           $"\"schema_by_name\":{(_schemaFilter is not null ? "true" : "false")}," +
           $"\"is_binary_collation\":{(Profile.IsBinaryCollation ? "true" : "false")}," +
           $"\"remote_select\":{(_remotePushdown && !Profile.IsWarehouse && HasUtf8Collations ? "true" : "false")}}}";

    private bool HasUtf8Collations
        => Profile.EngineEdition == ServerProfile.EditionAzureSqlDatabase || Profile.ProductMajorVersion >= 15;

    // IGNORE NULLS in LAG/LEAD/FIRST_VALUE/LAST_VALUE: SQL Server 2022+ and Azure SQL.
    private bool HasIgnoreNulls
        => Profile.EngineEdition == ServerProfile.EditionAzureSqlDatabase || Profile.ProductMajorVersion >= 16;

    /// <summary>
    /// A scalar function of this catalog in a pushed plan (schema, name) as the T-SQL name to call it by, or null when it
    /// does not run on the server. Every scalar function of this catalog is a discovered SQL routine except the ones the
    /// provider implements itself (the CatalogFunctionSet: C#-authored, Fabric API, CDC) — those run here, never there.
    /// </summary>
    private string? ServerFunctionName(IReadOnlyList<string> path)
    {
        if (path.Count != 2 || Functions.TryScalar(new SchemaPath(path[0]), path[1], out _))
        {
            return null;
        }
        return $"{Quote(path[0])}.{Quote(path[1])}";
    }

    /// <summary>
    /// A table function of this catalog in a pushed plan (schema, name) as the T-SQL name to call it by in a FROM
    /// clause, or null when it does not run on the server: one the provider implements itself (the CatalogFunctionSet),
    /// or a stored procedure (no result columns in ROUTINE_COLUMNS — a procedure cannot be selected from).
    /// </summary>
    private string? ServerTableFunctionName(IReadOnlyList<string> path)
    {
        var schema = new SchemaPath(path.Count == 2 ? path[0] : "");
        if (path.Count != 2 || Functions.TryTable(schema, path[1], out _) || Functions.TrySqlTable(schema, path[1], out _) ||
            FunctionOutputColumns(path[0], path[1]).Count == 0)
        {
            return null;
        }
        return $"{Quote(path[0])}.{Quote(path[1])}";
    }

    /// <summary>The pushed plan as T-SQL (Substrait → the vendored emitter, ABI v96); refuses what it cannot write exactly.</summary>
    public RemoteQuery? TranslateRemotePlan(byte[] substraitPlan)
    {
        if (!_remotePushdown || Profile.IsWarehouse || !HasUtf8Collations)
        {
            return null;
        }
        string sql;
        int columnCount;
        List<bool> orderDescending;
        (int Op, IReadOnlyList<string> Table, IReadOnlyList<string> Columns, IReadOnlyList<string>? Source)? write;
        // A plan that reads the same rows more than once (a CTE the host read once, inlined per reference) needs one
        // statement to read consistently. Where the database does not (no READ_COMMITTED_SNAPSHOT) but allows snapshot
        // isolation, and no transaction connection is pinned, the query runs on a pooled connection at SNAPSHOT.
        bool atSnapshot = false;
        bool ConsistentReads()
        {
            if (ConsistentStatementReads())
            {
                return true;
            }
            if (!HasPinnedConnection() && SnapshotIsolationAllowed())
            {
                atSnapshot = true;
                return true;
            }
            return false;
        }
        try
        {
            var special = UncollatableColumns();
            var bounded = BoundedStringColumns();
            sql = Clast.Drivers.SqlServer.Substrait.SqlServerSubstrait.TranslatePushdown(
                substraitPlan, HasIgnoreNulls, out columnCount, out orderDescending, out write,
                names => names.Count == 2 && special.TryGetValue(ExternalKey(names[0], names[1]), out var c) ? c : null,
                ServerFunctionName, ServerTableFunctionName, ConsistentReads,
                names => names.Count == 2 && bounded.TryGetValue(ExternalKey(names[0], names[1]), out var b) ? b : null,
                Profile.SupportsOpenJson);
        }
        catch (Clast.Drivers.SqlServer.Substrait.SubstraitTranslationException ex)
        {
            return RemoteQuery.Declined(ex.Message); // what the emitter refuses is an answer, not a failure
        }
        if (write is { } target)
        {
            // A write runs on the transaction's own connection (the host's fabricator_remote_dml), so the no-MARS
            // concern below does not apply; what must hold instead is that it does what the host's insert would.
            return WriteDeclineReason(target.Op, target.Table, target.Columns, target.Source) is { } reason
                ? RemoteQuery.Declined(reason)
                : new RemoteQuery(sql, columnCount, orderDescending) { ChangesRows = true };
        }
        // The pushed query runs through fabricator_query, i.e. as a plain pooled read. Inside a transaction
        // that holds a connection without MARS (and without the read_isolation pin), that read would sit
        // beside the transaction's own uncommitted writes and wait forever for its locks. The local scan
        // knows that case (EnsureScanCannotSelfBlock), so leave the query to it.
        if (AmbientTransaction.Current != 0 && !TxnMars() && string.IsNullOrEmpty(ResolveReadIsolation()) &&
            _txns.TryGet(AmbientTransaction.Current) is { } state)
        {
            lock (state)
            {
                if (state.Connection is not null)
                {
                    return RemoteQuery.Declined("this transaction holds a connection without MARS");
                }
            }
        }
        if (atSnapshot)
        {
            if (write is not null)
            {
                return RemoteQuery.Declined("a write that reads the same rows more than once needs READ_COMMITTED_SNAPSHOT");
            }
            if (_snapshotQueries.Count >= 256)
            {
                _snapshotQueries.Clear();
            }
            _snapshotQueries[sql] = true;
        }
        return new RemoteQuery(sql, columnCount, orderDescending);
    }

    // Pushed queries that must run at SNAPSHOT (see ConsistentReads in TranslateRemotePlan), by their text: the host
    // runs each through fabricator_query, which hands this provider nothing but the SQL.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _snapshotQueries = new();

    // limitation 1.45. A temporal table read AS OF an instant (FOR SYSTEM_TIME AS OF) is two reads, the current table and
    // its history, and at READ COMMITTED with locks they are not one view: a transaction that moves a row from the table
    // into the history between them makes the row count twice or not at all. MEASURED 2026-12-19 on the rig (50,000 rows,
    // three writers updating 20 random rows per transaction, the table read as of an instant before every update): 25 of
    // 25 reads wrong through AT (TIMESTAMP => ...) (50,113 to 50,177 rows, 50,000 distinct ids) and 25 of 25 through a
    // raw FOR SYSTEM_TIME AS OF (49,873 to 49,943 rows); with READ_COMMITTED_SNAPSHOT 0 of 25 either way. So such a scan
    // reads at SNAPSHOT, on a pooled connection, unless one statement reads consistently already (a warehouse,
    // READ_COMMITTED_SNAPSHOT, a pinned transaction at SERIALIZABLE / SNAPSHOT), the mssql_read_isolation opt-in puts
    // every read of the transaction on its own connection, or the transaction holds a connection of its own (it wrote:
    // the read stays there and sees its rows, as the pushed query's snapshot route does; which table it wrote is not
    // always known, a pushed-down write records none). Where the database does not allow snapshot isolation the read
    // stays as it was and a WARNING says why it can be wrong (user decision 2026-12-19: no refusal, a quiet table reads
    // right).
    private bool TemporalReadAtSnapshot(string table)
    {
        if (ConsistentStatementReads())
        {
            return false;
        }
        if (AmbientTransaction.Current != 0 && !string.IsNullOrEmpty(ResolveReadIsolation()))
        {
            return false;
        }
        if (HasPinnedConnection())
        {
            return false;
        }
        if (SnapshotIsolationAllowed())
        {
            return true;
        }
        if (_temporalReadWarned.TryAdd(table, 0))
        {
            Log.LogWarning(
                "AT (TIMESTAMP => ...) on {Table}: this database neither reads with READ_COMMITTED_SNAPSHOT nor allows "
                + "snapshot isolation, so the read of the table and its history is not one view: while other "
                + "transactions update the table a row can be counted twice or not at all. ALTER DATABASE <db> SET "
                + "ALLOW_SNAPSHOT_ISOLATION ON (or READ_COMMITTED_SNAPSHOT ON) makes it exact.", table);
        }
        return false;
    }

    private readonly ConcurrentDictionary<string, byte> _temporalReadWarned = new(StringComparer.OrdinalIgnoreCase);

    private bool HasPinnedConnection()
    {
        if (AmbientTransaction.Current != 0 && _txns.TryGet(AmbientTransaction.Current) is { } state)
        {
            lock (state)
            {
                return state.Connection is not null;
            }
        }
        return false;
    }

    // ALLOW_SNAPSHOT_ISOLATION for this database, probed once. A failed probe answers FALSE: not knowing must not let a
    // query read the same rows twice at READ COMMITTED.
    private bool SnapshotIsolationAllowed()
    {
        if (_snapshotAllowed is null)
        {
            try
            {
                using var conn = OpenConnection();
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()";
                _snapshotAllowed = cmd.ExecuteScalar() is byte state && state == 1;
            }
            catch
            {
                return false;
            }
        }
        return _snapshotAllowed == true;
    }

    private bool? _snapshotAllowed;

    /// <summary>
    /// Why a pushed <c>INSERT … SELECT</c> into <paramref name="table"/> would NOT do what the host's own insert
    /// (the bulk copy) does — null when it would. The bulk copy is the reference, so each difference declines
    /// rather than changing behaviour: an IDENTITY column the statement names (KeepIdentity there; an INSERT
    /// would need IDENTITY_INSERT), an external table (its rows go
    /// to storage, not to SQL Server), and <c>mssql_keep_nulls = false</c> (the bulk copy then writes a
    /// column's default for a NULL).
    /// </summary>
    private string? WriteDeclineReason(int op, IReadOnlyList<string> table, IReadOnlyList<string> columns,
                                       IReadOnlyList<string>? source = null)
    {
        if (table.Count != 2 || source is { Count: not 2 })
        {
            return "the write target is not a schema-qualified table";
        }
        if (source is not null)
        {
            // DELETE … OUTPUT … INTO: the deleting half is a DELETE like any other (only an external table differs),
            // and T-SQL refuses an OUTPUT INTO table with enabled triggers, a FOREIGN KEY on either side or a CHECK
            // constraint — decline those up front rather than fail the statement. The insert half then gets the
            // INSERT rules below (a named IDENTITY, keep_nulls).
            if (string.Equals(source[0], table[0], StringComparison.OrdinalIgnoreCase) &&
                string.Equals(source[1], table[1], StringComparison.OrdinalIgnoreCase))
            {
                return "the rows move into the table they are deleted from";
            }
            if (DetectExternalTable(source[0], source[1]) is not null)
            {
                return $"{source[0]}.{source[1]} is an external table";
            }
            const string outputInto =
                "SELECT N'enabled trigger', name FROM sys.triggers WHERE parent_id = OBJECT_ID(@obj) AND is_disabled = 0 " +
                "UNION ALL SELECT N'foreign key', name FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(@obj) OR referenced_object_id = OBJECT_ID(@obj) " +
                "UNION ALL SELECT N'check constraint', name FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(@obj)";
            var target = new[] { new SqlParameter("@obj", Quote(table[0]) + "." + Quote(table[1])) };
            foreach (var row in ReadMetadataRows(outputInto, 2, target))
            {
                return $"{table[0]}.{table[1]} has the {row[0]} {row[1]}, which OUTPUT … INTO does not allow";
            }
        }
        if (op == Clast.Drivers.SqlServer.Substrait.SubstraitFields.WriteOp_FabricatorMerge)
        {
            // MERGE against the host's rowid MERGE: that one runs UPDATE / DELETE statements (triggers fire per
            // statement) and inserts through the bulk copy (fired per batch) — a T-SQL MERGE fires each action's
            // trigger once, so an enabled trigger declines. Its INSERT then follows the INSERT rules below.
            const string mergeProbe =
                "SELECT N'external', name FROM sys.external_tables WHERE object_id = OBJECT_ID(@obj) " +
                "UNION ALL SELECT N'trigger', name FROM sys.triggers WHERE parent_id = OBJECT_ID(@obj) AND is_disabled = 0";
            var mergeTarget = new[] { new SqlParameter("@obj", Quote(table[0]) + "." + Quote(table[1])) };
            foreach (var row in ReadMetadataRows(mergeProbe, 2, mergeTarget))
            {
                return row[0] == "external"
                    ? $"{table[0]}.{table[1]} is an external table"
                    : $"{table[0]}.{table[1]} has the enabled trigger {row[1]}, which a T-SQL MERGE fires differently";
            }
            if (columns.Count == 0)
            {
                return null; // no INSERT action
            }
        }
        else if (op != Clast.Drivers.SqlServer.Substrait.SubstraitFields.WriteOp_Insert)
        {
            // A DELETE / UPDATE is compared with the host's ROWID path, which is itself T-SQL DELETE / UPDATE
            // statements: triggers fire and a NULL is a NULL there too. Only an external table differs — its rowid
            // DML is routed to storage, where a T-SQL statement cannot reach.
            return DetectExternalTable(table[0], table[1]) is not null
                ? $"{table[0]}.{table[1]} is an external table"
                : null;
        }
        if (!ResolveKeepNulls())
        {
            return "mssql_keep_nulls = false replaces a NULL by the column default, an INSERT … SELECT does not";
        }
        // An enabled trigger no longer declines: the bulk copy fires it too since 2026-11-02 (FireTriggers), once per
        // statement like the pushed INSERT … SELECT.
        const string probe =
            "SELECT N'external', name FROM sys.external_tables WHERE object_id = OBJECT_ID(@obj) " +
            "UNION ALL SELECT N'identity', name FROM sys.columns WHERE object_id = OBJECT_ID(@obj) AND is_identity = 1";
        var named = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
        var parameters = new[] { new SqlParameter("@obj", Quote(table[0]) + "." + Quote(table[1])) };
        foreach (var row in ReadMetadataRows(probe, 2, parameters))
        {
            switch (row[0])
            {
                case "external":
                    return $"{table[0]}.{table[1]} is an external table";
                case "identity" when row[1] is { } identity && named.Contains(identity):
                    return $"the insert names the IDENTITY column {identity}";
            }
        }
        return null;
    }

    // Builds a two-column (property, value) stream from the detected ServerProfile. Accessing Profile
    // detects it (via the non-MARS probe) on first use; for an attached catalog it is already cached.
    private IArrowArrayStream ServerInfoStream()
    {
        // `supports_mars` is the SERVER's capability; `mars_enabled` is what a connection opened by THIS
        // SESSION gets (capability ∧ the mssql_mars setting/ATTACH option), which was observable from SQL
        // nowhere at all. That gap had teeth: `verify_mars_off_same_catalog` exists to exercise the no-MARS
        // path and its own header warns that getting the SET/ATTACH order wrong "silently produced a MARS-ON
        // catalog and a vacuously passing suite" — with no assertion able to tell the difference. This is
        // that assertion's observable.
        //
        // ⚠ SESSION-DEPENDENT since change B — two connections on one catalog can legitimately report
        // different values, which is the feature, not an inconsistency to normalise away.
        var rows = Profile.Properties().Concat(new[] { ("mars_enabled", EffectiveMars() ? "true" : "false") })
                          .ToList();
        var schema = new Schema(new[]
        {
            new Field("property", StringType.Default, nullable: false),
            new Field("value", StringType.Default, nullable: true),
        }, metadata: null);
        var properties = new StringArray.Builder();
        var values = new StringArray.Builder();
        foreach (var (property, value) in rows)
        {
            properties.Append(property);
            values.Append(value);
        }
        var batch = new RecordBatch(schema, new IArrowArray[] { properties.Build(), values.Build() }, rows.Count);
        return new InMemoryArrayStream(schema, new[] { batch });
    }

    // Reads a metadata query's result rows as strings (small result sets: schema/table discovery). Uses the
    // metadata connection (read-your-writes when in a write transaction), mirroring GetMetadata.
    // `parameters` is for the CDC surface, whose queries take a user-supplied source name; the discovery
    // callers pass none. Read-your-writes either way (it routes through the transaction's pinned connection
    // when one exists), so `cdc.tables()` sees a capture instance this transaction just enabled.
    private List<string?[]> ReadMetadataRows(string sql, int columnCount,
                                             IReadOnlyList<SqlParameter>? parameters = null)
    {
        var rows = new List<string?[]>();
        using var src = ExecuteQuery(sql, parameters, readYourWrites: true);
        while (true)
        {
            var batch = src.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult();
            if (batch is null)
            {
                break;
            }
            using (batch)
            {
                var cols = new StringArray[columnCount];
                for (int c = 0; c < columnCount; c++)
                {
                    cols[c] = (StringArray)batch.Column(c);
                }
                for (int i = 0; i < batch.Length; i++)
                {
                    var row = new string?[columnCount];
                    for (int c = 0; c < columnCount; c++)
                    {
                        row[c] = cols[c].GetString(i);
                    }
                    rows.Add(row);
                }
            }
        }
        return rows;
    }

    /// <summary>
    /// The advertised schemas: the server's own, optionally <c>schema_filter</c>ed (icase regex, substring),
    /// plus the synthetic
    /// <c>fabric</c> FUNCTION namespace on a Fabric endpoint.
    /// </summary>
    /// <remarks>
    /// <para><b>⚠ Without the synthetic name the whole Fabric function set silently disappears.</b> The host
    /// drops a declared function whose schema it did not register
    /// (<c>FabricatorCatalog::LoadCatalog</c>) — no error, just ~50 missing functions — and <c>fabric</c> is not
    /// a real SQL schema, so <c>sys.schemas</c> will never return it.</para>
    /// <para><b>It is deliberately NOT subject to <c>schema_filter</c></b>, matching
    /// <c>DeltaCatalog.CatalogSchemaNames</c> (which appends it after the already-filtered list). That filter
    /// scopes DATA discovery; silently removing the entire Fabric API because someone narrowed which tables they
    /// wanted would be a surprising coupling, and <c>function_filter</c> is the option that exists for functions.
    /// </para>
    /// <para>The no-filter, non-Fabric case still STREAMS the query with no materialization — the common path is
    /// unchanged.</para>
    /// </remarks>
    private IArrowArrayStream SchemasMetadata()
    {
        bool addFunctionSchema = IsFabricEndpoint(_baseConnectionString);
        // ⚠ `cdc` differs from `fabric` in one way that matters: it is a REAL schema that SQL Server creates
        // on sp_cdc_enable_db, so most of the time the server returns it and this appends nothing. It has to
        // be appended for the case where it does NOT exist yet — CDC not enabled — because that is exactly
        // when the enable functions are needed, and the host silently DROPS a declared function whose schema
        // it never registered. See docs/mssql-cdc.md §3.1.
        bool addCdcSchema = Profile.SupportsCdc;
        if (_schemaFilter is null && !addFunctionSchema && !addCdcSchema)
        {
            return ExecuteMetadataQuery(SchemasSql);
        }
        var schema = new Schema(new[] { new Field("name", StringType.Default, nullable: false) }, metadata: null);
        var names = new StringArray.Builder();
        int n = 0;
        bool haveFunctionSchema = false;
        bool haveCdcSchema = false;
        foreach (var row in ReadMetadataRows(SchemasSql, 1))
        {
            if (row[0] is { } name && (_schemaFilter is null || _schemaFilter.IsMatch(name)))
            {
                names.Append(name);
                n++;
                haveFunctionSchema |= string.Equals(name, FabricApiFunctions.SchemaName,
                                                    StringComparison.OrdinalIgnoreCase);
                haveCdcSchema |= string.Equals(name, SqlServerCdcFunctions.SchemaName,
                                               StringComparison.OrdinalIgnoreCase);
            }
        }
        // A real SQL schema actually NAMED "fabric" already covers it; appending would advertise a duplicate,
        // which the host's ensure_schema treats as a collision rather than a merge.
        if (addFunctionSchema && !haveFunctionSchema)
        {
            names.Append(FabricApiFunctions.SchemaName);
            n++;
        }
        // Same duplicate rule, and here it fires often: once CDC is enabled the server's own `cdc` schema is
        // in the list above. ⚠ Also appended OUTSIDE schema_filter, like `fabric`: that filter scopes DATA
        // discovery, and deleting the whole CDC surface because someone narrowed which tables they wanted
        // would be a surprising coupling — function_filter is the option that exists for functions.
        if (addCdcSchema && !haveCdcSchema)
        {
            names.Append(SqlServerCdcFunctions.SchemaName);
            n++;
        }
        var batch = new RecordBatch(schema, new IArrowArray[] { names.Build() }, n);
        return new InMemoryArrayStream(schema, new[] { batch });
    }

    /// <summary>A schema a statement names that discovery did not return (ABI v100): exists, and is not one of the
    /// system schemas discovery never serves (<see cref="ExcludedSchemas"/>), whatever <c>schema_filter</c> says.
    /// Compared case-insensitively, as the host looks names up.</summary>
    public bool SchemaExists(IReadOnlyList<string> path)
    {
        if (path.Count != 1 || string.IsNullOrEmpty(path[0]))
        {
            return false;
        }
        var rows = ReadMetadataRows(
            "SELECT s.name FROM sys.schemas s WHERE s.name NOT IN (" + ExcludedSchemas + ") " +
            "AND UPPER(s.name) = UPPER(@name)", 1,
            new[] { new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = path[0] } });
        return rows.Count > 0;
    }

    // schema_filter + table_filter applied: a table is kept only if its schema matches schema_filter (or none
    // set) AND its name matches table_filter (or none set) — parity with the former C++ CatalogFilters.
    private IArrowArrayStream FilteredTables()
    {
        var schema = new Schema(new[]
        {
            new Field("schema_name", StringType.Default, nullable: false),
            new Field("table_name", StringType.Default, nullable: false),
            new Field("table_type", StringType.Default, nullable: false),
        }, metadata: null);
        var schemas = new StringArray.Builder();
        var tables = new StringArray.Builder();
        var types = new StringArray.Builder();
        int n = 0;
        foreach (var row in ReadMetadataRows(TablesSql, 3))
        {
            if (row[0] is not { } sn || row[1] is not { } tn)
            {
                continue;
            }
            if ((_schemaFilter is null || _schemaFilter.IsMatch(sn)) &&
                (_tableFilter is null || _tableFilter.IsMatch(tn)))
            {
                schemas.Append(sn);
                tables.Append(tn);
                types.Append(row[2]);
                n++;
            }
        }
        var batch = new RecordBatch(schema, new IArrowArray[] { schemas.Build(), tables.Build(), types.Build() }, n);
        return new InMemoryArrayStream(schema, new[] { batch });
    }

    // Discovered routines (user scalar/table functions + procedures), uniform shape
    // (schema_name, name, kind, param_count, return_type, varargs). For scalar functions the
    // return value is sys.parameters.parameter_id = 0; input params are parameter_id > 0.
    private const string FunctionsSql =
        "SELECT s.name AS schema_name, o.name AS name, " +
        "CASE o.type WHEN 'FN' THEN 'scalar' WHEN 'FS' THEN 'scalar' " +
        "WHEN 'IF' THEN 'table' WHEN 'TF' THEN 'table' WHEN 'FT' THEN 'table' " +
        "WHEN 'P' THEN 'proc' WHEN 'PC' THEN 'proc' ELSE 'other' END AS kind, " +
        "CAST((SELECT COUNT(*) FROM sys.parameters p WHERE p.object_id = o.object_id AND p.parameter_id > 0) " +
        "AS VARCHAR(10)) AS param_count, " +
        "ISNULL((SELECT t.name FROM sys.parameters p JOIN sys.types t ON p.user_type_id = t.user_type_id " +
        "WHERE p.object_id = o.object_id AND p.parameter_id = 0), '') AS return_type, " +
        // A discovered SQL routine is never variadic -- T-SQL has no varargs -- so this is a literal ''.
        "'' AS varargs " +
        "FROM sys.objects o JOIN sys.schemas s ON o.schema_id = s.schema_id " +
        "WHERE o.type IN ('FN','FS','IF','TF','FT','P','PC') AND o.is_ms_shipped = 0 " +
        // THIS PROVIDER'S per-row form for a stored procedure: `<proc>_each`, an EXEC per input row. It is
        // declared HERE, as an ordinary in-out function, because it is a SQL-Server semantic: the host used to
        // invent a `_each` alias for every table-kind function of every provider, which produced entries that
        // could only fail on providers with nothing to apply per row (30 dead siblings on a Fabric attach alone).
        // A TVF has no `_each` any more: it is called correlated directly, `FROM t, db.s.tvf(t.a)` (the lateral
        // session, SqlServerTvfLateral). Only procs that TAKE parameters get one.
        "UNION ALL " +
        "SELECT s.name AS schema_name, o.name + '_each' AS name, 'inout' AS kind, '0' AS param_count, " +
        "'' AS return_type, '' AS varargs " +
        "FROM sys.objects o JOIN sys.schemas s ON o.schema_id = s.schema_id " +
        "WHERE o.type IN ('P','PC') AND o.is_ms_shipped = 0 " +
        "AND EXISTS (SELECT 1 FROM sys.parameters p WHERE p.object_id = o.object_id AND p.parameter_id > 0) " +
        "ORDER BY schema_name, name";

    // Per-column distinct-value estimate (NDV) from existing statistics — (column,
    // ndv) rows. Derived from the leading-column histogram of a stats object: one per
    // step boundary (the NULL step excepted) + the distinct values strictly inside the
    // steps. Where several stats objects lead with the column, the one that sampled the
    // most rows (then the newest) answers — not the largest, which a stale object can
    // be (the rule mssql-adbc's GetStatistics uses). Cheap (metadata, no scan); only
    // columns that are a leading stat key appear (others => no row => unknown). Used
    // ONLY for selectivity estimation, so stale/approximate is safe (never drives
    // pruning); min/max and null counts are deliberately not exposed (docs/duckdb-2.0-
    // remote-execution.md §4.19). Box only (a warehouse refuses NOLOCK and never gets here);
    // read WITH (NOLOCK) for the reason given at RowCountSql.
    private static string ColumnNdvSql(string schema, string table)
    {
        string objectLiteral = "N'" + (schema + "." + table).Replace("'", "''") + "'";
        return
            "SELECT c.name AS column_name, CAST(b.ndv AS VARCHAR(32)) AS ndv FROM (" +
            "SELECT sc.column_id, h.ndv, ROW_NUMBER() OVER (PARTITION BY sc.column_id " +
            "ORDER BY p.rows_sampled DESC, p.last_updated DESC) AS rn " +
            "FROM sys.stats s WITH (NOLOCK) " +
            "JOIN sys.stats_columns sc WITH (NOLOCK) ON sc.object_id = s.object_id AND sc.stats_id = s.stats_id AND sc.stats_column_id = 1 " +
            "CROSS APPLY (SELECT COUNT_BIG(*) - MAX(CASE WHEN hist.range_high_key IS NULL THEN 1 ELSE 0 END) " +
            "             + SUM(hist.distinct_range_rows) AS ndv " +
            "             FROM sys.dm_db_stats_histogram(s.object_id, s.stats_id) hist) h " +
            "CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) p " +
            "WHERE s.object_id = OBJECT_ID(" + objectLiteral + ")) b " +
            "JOIN sys.columns c WITH (NOLOCK) ON c.object_id = OBJECT_ID(" + objectLiteral + ") AND c.column_id = b.column_id " +
            "WHERE b.rn = 1 AND b.ndv > 0";
    }

    // Approximate row count (one VARCHAR cell) from the partition catalog — a cheap
    // metadata read (not COUNT(*)) used for the optimizer's cardinality estimate.
    // sys.partitions, not sys.dm_db_partition_stats: the DMV needs VIEW DATABASE
    // PERFORMANCE STATE, the catalog view only what makes the table visible at all
    // (measured: a user denied that permission gets an error from one, the count from
    // the other). An object without partitions — a view — yields NULL, i.e. unknown:
    // a 0 told DuckDB a view over a million rows was EMPTY (est=0), which made it the
    // build side of a hash join.
    //
    // ⚠ WITH (NOLOCK), and that is what keeps parallel DDL transactions alive (2026-11-19). This runs inside the
    // user's transaction, on its pinned connection, and sys.partitions is answered by SCANNING sys.sysrowsets
    // (clustered on rowsetid, not object_id) — so it takes a shared lock on every other table's row, including
    // the row another transaction's uncommitted ALTER holds X on. Two transactions each altering their OWN table
    // and then binding it therefore DEADLOCKED (graph: both waiting S on the other's sysrowsets key), SQL Server
    // rolled the victim back, and the failure was swallowed as "statistics unavailable": the victim's next
    // statement ran WITHOUT a transaction against a table that no longer had the new column (207). A row count
    // is an estimate; reading it dirty is harmless, a lock is not. Box only — the warehouse path is separate.
    /// <summary>The row count on a warehouse engine, where sys.partitions answers NULL and the partition-stats DMV does
    /// not exist: COUNT_BIG(*), which Fabric answers from its metadata — MEASURED 0.09 s warm (up to 0.9 s on the first
    /// call) for 180 and for 6 001 215 rows alike. Only for a user TABLE: a view's count would run the view. Written so it
    /// cannot fail (an object dropped meanwhile reads as NULL): on a warehouse a failed statement aborts the
    /// transaction (docs/warehouse-support.md §6.5). Without a count DuckDB planned TPC-DS q72 with a 1.2 billion row
    /// join (24 s; 0.4 s with the counts) and q64 ran out of memory (docs/duckdb-2.0-remote-execution.md §5.6).</summary>
    private static string WarehouseRowCountSql(string schema, string table)
    {
        string objectLiteral = "N'" + (schema + "." + table).Replace("'", "''") + "'";
        return "IF OBJECTPROPERTY(OBJECT_ID(" + objectLiteral + "), 'IsUserTable') = 1 " +
               "SELECT CAST(COUNT_BIG(*) AS VARCHAR(32)) AS n FROM " + Quote(schema) + "." + Quote(table) +
               " ELSE SELECT CAST(NULL AS VARCHAR(32)) AS n";
    }

    private static string RowCountSql(string schema, string table)
    {
        string objectLiteral = "N'" + (schema + "." + table).Replace("'", "''") + "'";
        return "SELECT CAST(SUM(p.rows) AS VARCHAR(32)) AS n " +
               "FROM sys.partitions p WITH (NOLOCK) " +
               "WHERE p.object_id = OBJECT_ID(" + objectLiteral + ") AND p.index_id IN (0, 1)";
    }

    // Slice 4c: ScanTable is the transport ADAPTER onto the object model — the scan is ITableBinding.Scan on the
    // ambient-bound (thin) table, which delegates back to ScanTableCore. The connection ROUTING stays
    // ambient inside ScanFromSource (pinned/pooled/drained/snapshot — SqlServerScanRoute's business);
    // slice 4d aligns it with the binding's transaction when the ABI carries table handles.
    public IArrowArrayStream ScanTable(string schemaName, string tableName, string? specJson,
                                       IArrowArrayStream? filterValues) =>
        BindAmbient(schemaName, tableName).Scan(specJson, filterValues);

    internal IArrowArrayStream ScanTableCore(string schemaName, string tableName, string? specJson,
                                             IArrowArrayStream? filterValues)
    {
        var qualified = $"{Quote(schemaName)}.{Quote(tableName)}";
        return ScanFromSource(qualified, System.Array.Empty<SqlParameter>(), specJson, filterValues,
                              touchKey: qualified);
    }

    /// <summary>
    /// Refuses a scan that would DEADLOCK AGAINST ITS OWN TRANSACTION instead of letting it hang forever.
    /// </summary>
    /// <remarks>
    /// <para>With MARS off a data scan cannot share the transaction's pinned connection, so it takes a
    /// POOLED one. Reading a table this same transaction has already written then waits on locks only that
    /// transaction can release — and it cannot, because it is blocked waiting for this very scan. It is a
    /// genuine self-deadlock across two connections, invisible to SQL Server's deadlock monitor (one session
    /// waits, the other merely sits idle), and <c>mssql_command_timeout</c> defaults to 0 = infinite, so the
    /// symptom is an unbounded hang with no error. Measured: docs/known-limitations.md 1.15.</para>
    /// <para><b>⚠ The check is ordered so the only expensive step runs LAST</b> — the RCSI probe is a round
    /// trip, and every condition before it is false in normal operation (MARS is on by default on box, and
    /// off only where reads are versioned anyway). In the shipped configuration this method returns at the
    /// first test.</para>
    /// <para><b>⚠ Why DATA writes and SCHEMA writes differ.</b> Row versioning versions ROWS, so with RCSI
    /// on a pooled read no longer blocks on uncommitted rows and there is nothing to refuse. It does NOT
    /// version METADATA: an uncommitted `ALTER` holds Sch-M, which blocks a reader's Sch-S at every
    /// isolation level. So a schema change is refused regardless of RCSI.</para>
    /// </remarks>
    /// <summary>
    /// Would a POOLED read of <paramref name="qualified"/> wait on locks only THIS transaction can release?
    /// Returns the reason, or null when the read is safe.
    /// </summary>
    /// <remarks>
    /// Factored out of <see cref="EnsureScanCannotSelfBlock"/> because two callers need the same question and
    /// give it opposite answers: the precheck REFUSES the scan, while <see cref="SinkRequiresDrainedScan"/>
    /// uses it to decide whether draining is worth its cost — the drain pins the scan onto the transaction's
    /// own connection, which is exactly the remedy for this hazard. Sharing one predicate is what keeps
    /// "when do we drain" and "when do we refuse" from drifting into disagreement, which would show up as a
    /// scan that is refused although the drain would have saved it, or drained although nothing needed it.
    /// </remarks>
    /// <summary>Has the CURRENT transaction written <paramref name="qualified"/> on its own pinned
    /// connection? <paramref name="schemaChanged"/> distinguishes a DDL touch from a data write.</summary>
    private bool TransactionHasWritten(string qualified, out bool schemaChanged)
    {
        schemaChanged = false;
        long txnId = AmbientTransaction.Current;
        if (txnId == 0 || _txns.TryGet(txnId) is not { } state)
        {
            return false; // nothing pinned => no uncommitted work of ours
        }
        lock (state)
        {
            return state.Connection is not null && state.Touched.TryGetValue(qualified, out schemaChanged);
        }
    }

    private (string Why, bool SchemaChanged)? PooledScanSelfBlockReason(string qualified, bool schemaProbe)
    {
        if (TxnMars())
        {
            return null; // the scan shares the pinned connection — same session, owns the locks
        }
        if (!string.IsNullOrEmpty(ResolveReadIsolation()))
        {
            // The mssql_read_isolation opt-in routes this scan onto the transaction's OWN connection (and
            // drains it, since MARS is off here), so it runs in the session that holds the locks and cannot
            // wait on them. This hazard and the opt-in are alternative answers to the same problem; leaving
            // both armed would refuse a scan that now works.
            return null;
        }
        if (!TransactionHasWritten(qualified, out bool schemaChanged))
        {
            return null; // nothing pinned, or this transaction has not written THIS table
        }
        if (schemaProbe && !schemaChanged)
        {
            return null; // a `WHERE 1 = 0` probe reads no rows, so uncommitted ROWS cannot block it
        }
        if (!schemaChanged && VersionedReads())
        {
            return null; // RCSI (or a snapshot engine): the pooled read sees a version, never a lock
        }
        return (schemaChanged
            ? "this transaction has an uncommitted schema change on it (an uncommitted ALTER holds a "
              + "schema-modification lock, which blocks readers at EVERY isolation level — row versioning "
              + "does not version metadata)"
            : "this transaction has uncommitted writes to it and this database does not have "
              + "READ_COMMITTED_SNAPSHOT enabled", schemaChanged);
    }

    private void EnsureScanCannotSelfBlock(string qualified, bool materialize, bool snapshotRead,
                                           bool schemaProbe)
    {
        if (TxnMars())
        {
            return; // the scan shares the pinned connection — same session, owns the locks
        }
        if (materialize || snapshotRead)
        {
            return; // materialise => pinned + drained; snapshotRead => pooled at SNAPSHOT. Neither blocks.
        }
        if (PooledScanSelfBlockReason(qualified, schemaProbe) is not { } block)
        {
            return;
        }
        var (why, schemaChanged) = block;
        throw new System.InvalidOperationException(
            $"fabricator: cannot read {qualified} — {why}, and mssql_mars is off, so the scan would run on a "
            + "separate connection and wait forever for locks only this transaction can release. Remedies: "
            + "SET mssql_mars='auto' before ATTACH (the default on SQL Server, which lets the scan share the "
            + "transaction's connection)"
            // The read_isolation opt-in is a remedy here too, and for a DIFFERENT reason than the others: it
            // does not make the pooled read safe, it stops the read being pooled at all (the scan joins the
            // transaction's own connection, drained). Offered last because it changes the transaction's
            // isolation and holds a connection for its life — a bigger commitment than turning MARS back on.
            + "; SET mssql_read_isolation='snapshot' (puts the read on this transaction's own connection)"
            + (schemaChanged
                ? "; or COMMIT the schema change before reading the table."
                : "; ALTER DATABASE <db> SET READ_COMMITTED_SNAPSHOT ON; or COMMIT before reading."));
    }

    // is_read_committed_snapshot_on for THIS database, probed once per catalog. A warehouse engine
    // (Fabric/Synapse) reads at SNAPSHOT by construction and is reported versioned without a round trip.
    // ⚠ A FAILED probe answers TRUE (= "assume versioned, do not refuse"): this gate only ever turns a hang
    // into an error, so being unable to establish the fact must not manufacture a refusal.
    private bool VersionedReads()
    {
        if (_versionedReads is { } cached)
        {
            return cached;
        }
        bool result = true;
        try
        {
            if (_profile?.IsWarehouse != true)
            {
                using var conn = OpenConnection();
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT CAST(is_read_committed_snapshot_on AS INT) FROM sys.databases WHERE database_id = DB_ID()";
                result = System.Convert.ToInt32(cmd.ExecuteScalar() ?? 1) != 0;
            }
        }
        catch
        {
            result = true;
        }
        _versionedReads = result;
        return result;
    }

    private bool? _versionedReads;

    // Whether one statement reads consistently — every read in it sees the same committed data — on the connection a
    // pushed query runs on: a warehouse engine (snapshot by construction), a database with READ_COMMITTED_SNAPSHOT, or
    // an explicit transaction at SERIALIZABLE / SNAPSHOT. Unlike VersionedReads, a failed probe answers FALSE: this one
    // decides whether a query may read the same rows twice, and not knowing must not allow it.
    private bool ConsistentStatementReads()
    {
        if (Profile.IsWarehouse)
        {
            return true;
        }
        if (_rcsi is null)
        {
            try
            {
                using var conn = OpenConnection();
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT CAST(is_read_committed_snapshot_on AS INT) FROM sys.databases WHERE database_id = DB_ID()";
                _rcsi = System.Convert.ToInt32(cmd.ExecuteScalar() ?? 0) != 0;
            }
            catch
            {
                return false;
            }
        }
        if (_rcsi == true)
        {
            return true;
        }
        if (AmbientTransaction.Current != 0 && _txns.TryGet(AmbientTransaction.Current) is { } state)
        {
            lock (state)
            {
                if (state.Transaction is { } txn &&
                    (txn.IsolationLevel == IsolationLevel.Serializable || txn.IsolationLevel == IsolationLevel.Snapshot))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private bool? _rcsi;

    // Builds + runs a projected/filtered SELECT over an arbitrary FROM <source> — a table
    // (`[s].[t]`) or a parameterized TVF call (`[s].[f](@a0, ...)`). `sourceParams` are
    // bound for the source (TVF args, named @a* so they never collide with the filter's
    // @p*). Projection / TOP / ORDER BY / filter come from the scan spec; the filter is
    // best-effort — on any failure we fall back to no WHERE (DuckDB re-applies every
    // predicate, so correctness holds).
    internal IArrowArrayStream ScanFromSource(string source, IReadOnlyList<SqlParameter> sourceParams, string? specJson,
                                             IArrowArrayStream? filterValues, string? touchKey = null,
                                             bool recompileFiltered = false)
    {
        var stream = ScanFromSourceCore(source, sourceParams, specJson, filterValues, touchKey, recompileFiltered);
        // A `SELECT *` (no projection: the bind-time describe, or a scan that names no columns) returns the hidden
        // row-id column too, and the host maps those columns BY POSITION against the table's schema — so with the
        // column anywhere but last (an ALTER ADD COLUMN puts new columns after it) every later column shifts and
        // DuckDB fails with "Vector::Reference used on vector of different type". An explicit projection keeps it:
        // that is how the host asks for it as the virtual rowid.
        return touchKey is not null && ScanSpec.Parse(specJson)?.Columns is not { Count: > 0 }
            ? new HiddenRowIdStream(stream)
            : stream;
    }

    private IArrowArrayStream ScanFromSourceCore(string source, IReadOnlyList<SqlParameter> sourceParams,
                                                 string? specJson, IArrowArrayStream? filterValues,
                                                 string? touchKey, bool recompileFiltered = false)
    {
        var spec = ScanSpec.Parse(specJson);
        // An AS OF read of a temporal table that reads rows at SNAPSHOT (TemporalReadAtSnapshot, limitation 1.45).
        bool atSnapshot = touchKey is not null && spec?.At is { } atClause && spec.SchemaOnly != true
                          && string.Equals(atClause.Unit, "timestamp", StringComparison.OrdinalIgnoreCase)
                          && !Profile.IsWarehouse && TemporalReadAtSnapshot(touchKey);
        // Only a CATALOG TABLE scan passes a touchKey — a TVF source has no table identity to compare.
        // ⚠ A SCHEMA PROBE IS CHECKED TOO, and excluding it was measured wrong: it reads no rows, so ROW
        // locks cannot block it, but `WHERE 1 = 0` still needs Sch-S and an uncommitted ALTER holds Sch-M.
        // The probe was the query that actually hung. It is exempted only from the data-write case.
        if (touchKey is not null)
        {
            bool drains = spec?.HasSink == true &&
                          SinkRequiresDrainedScan(spec.Sink!, touchKey, spec?.SchemaOnly == true);
            EnsureScanCannotSelfBlock(touchKey, drains && ResolveMaterialize() && !atSnapshot,
                                      (drains && !ResolveMaterialize()) || atSnapshot,
                                      schemaProbe: spec?.SchemaOnly == true);
        }

        // Time travel (DuckDB AT clause). Only a catalog table scan carries it (AT is a base-table feature; a
        // TVF source never sets it). "version" (and any other unit) has no SQL Server equivalent -> a clean error.
        // TWO timestamp mechanisms by engine:
        //  - box / Azure SQL: FOR SYSTEM_TIME AS OF @__at — a per-table clause, requires a system-versioned
        //    (temporal) table.
        //  - Fabric Warehouse / Synapse: OPTION (FOR TIMESTAMP AS OF '<literal>') — a statement-level hint that
        //    works on ANY table (no temporal setup). UTC only; at most 3 fractional-second digits (Fabric errors
        //    on more). The literal is a fixed-format datetime (no injection) since OPTION takes no parameter.
        string optionClause = "";
        if (spec?.At is { } at)
        {
            if (!string.Equals(at.Unit, "timestamp", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    $"fabricator: AT ({at.Unit} => ...) time travel is not supported by the SQL Server provider; " +
                    "use AT (TIMESTAMP => ...) (a temporal table on box, or any table on Fabric Warehouse)");
            }
            // UTC, whatever the client's zone: a TIMESTAMPTZ arrives with its offset, and DateTime.Parse turned it
            // into LOCAL time (an hour off on a UTC+1 client) while system versioning and FOR TIMESTAMP AS OF are UTC.
            var ts = AtTimestamp.ToUtc(at.Value);
            if (Profile.IsWarehouse)
            {
                // Truncate to milliseconds (>= 4 fractional digits is rejected by Fabric, error 22440).
                var literal = ts.ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
                optionClause = $" OPTION (FOR TIMESTAMP AS OF '{literal}')";
            }
            else
            {
                var asOf = new SqlParameter("@__at", SqlDbType.DateTime2) { Value = ts };
                source = $"{source} FOR SYSTEM_TIME AS OF @__at";
                sourceParams = new List<SqlParameter>(sourceParams) { asOf };
            }
        }

        // Fabric's result set cache off for this scan (mssql_result_set_caching = false): one more hint in the same OPTION
        if (Profile.IsFabricWarehouse && !ResolveResultSetCaching())
        {
            const string noCache = "USE HINT ('DISABLE_RESULT_SET_CACHE')";
            optionClause = optionClause.Length == 0
                ? $" OPTION ({noCache})"
                : optionClause.Substring(0, optionClause.Length - 1) + ", " + noCache + ")";
        }

        // Projection: SELECT only the requested columns (absent/empty => SELECT *).
        var columns = spec?.Columns is { Count: > 0 } cols
            ? string.Join(", ", cols.Select(Quote))
            : "*";

        // LIMIT pushdown: SELECT TOP (n). The host only sets this when there is no
        // pushed filter and no offset, so it is safe (DuckDB still re-applies LIMIT).
        var top = spec?.Top is long n and >= 0 ? $"TOP ({n}) " : "";

        // ORDER BY pushdown (paired with TOP for TopN). The host only sets this for
        // safe keys (strings only under a binary collation, NULL-order compatible, no filter); DuckDB
        // re-sorts. ⚠ OrderKey.NullsFirst is deliberately NOT rendered: T-SQL cannot spell NULLS
        // FIRST/LAST, which is exactly why this provider does not declare `null_order_expressible` — so the
        // host has already filtered the keys down to ones matching SQL Server's built-in convention
        // (NULLs first for ASC, last for DESC). Reading the field here would be redundant; rendering it
        // would be a syntax error.
        var orderBy = spec?.OrderBy is { Count: > 0 } keys
            ? " ORDER BY " + string.Join(", ", keys.Select(k => $"{Quote(k.Col)}{(k.Desc ? " DESC" : " ASC")}"))
            : "";

        // DESCRIBE ONLY: the bind-time probe wants this scan's Arrow schema and no rows. `WHERE 1 = 0` is a
        // constant-false predicate, so the server returns the result-set METADATA without reading the table
        // — where the same probe without it starts a full scan that the bind then cancels. Placed ahead of
        // the filter branch because a schema request never carries one.
        //
        // ⚠ Routing is deliberately UNCHANGED (readYourWrites: false), so this stays an ordinary data read
        // on the same connection it used before. Marking it a metadata read would move it to the pinned
        // connection — arguably right, since it drains immediately — but that is a connection-routing change
        // with its own consequences and does not belong in a change about not reading the table.
        if (spec?.SchemaOnly == true)
        {
            filterValues?.Dispose();
            return ExecuteQuery($"SELECT {columns} FROM {source} WHERE 1 = 0{optionClause}",
                                sourceParams.Count > 0 ? sourceParams : null,
                                readYourWrites: false, materialize: false, snapshotRead: false);
        }

        // Filter pushdown: render spec.Filter into a parameterized WHERE. This is
        // best-effort — DuckDB re-applies every predicate above the scan — so if we
        // can't read a value or render a node, omit the WHERE and let DuckDB filter.
        if (spec?.Filter is not null)
        {
            try
            {
                var values = ReadFilterValues(filterValues);
                filterValues = null; // consumed + disposed by ReadFilterValues
                var builder = new FilterWhereBuilder(values, Profile.SupportsOpenJson, superset: true,
                                                     tableVariables: !Profile.IsWarehouse);
                var where = builder.Build(spec.Filter);
                var allParams = new List<SqlParameter>(sourceParams);
                allParams.AddRange(builder.Parameters); // source @a* + filter @p* are disjoint
                bool drainF = spec.HasSink && SinkRequiresDrainedScan(spec.Sink!, touchKey, spec.SchemaOnly);
                // long key lists in table variables: declared and filled first, and the statement recompiled so the
                // optimizer sees their row counts (FilterWhereBuilder.Prelude)
                string prelude = builder.Prelude.Count == 0 ? "" : "SET NOCOUNT ON; " + string.Join(" ", builder.Prelude) + " ";
                string option = (recompileFiltered || prelude.Length > 0) && optionClause.Length == 0
                    ? " OPTION (RECOMPILE)" : optionClause;
                return ExecuteQuery($"{prelude}SELECT {top}{columns} FROM {source} WHERE {where}{orderBy}{option}", allParams,
                                    readYourWrites: false, materialize: drainF && ResolveMaterialize(),
                                    snapshotRead: drainF && !ResolveMaterialize(), atSnapshot: atSnapshot);
            }
            catch
            {
                // Fall through to an unfiltered scan; correctness preserved by DuckDB.
            }
        }

        filterValues?.Dispose();
        var marked = spec?.HasSink == true &&
                     SinkRequiresDrainedScan(spec.Sink!, touchKey, spec?.SchemaOnly == true);
        return ExecuteQuery($"SELECT {top}{columns} FROM {source}{orderBy}{optionClause}",
                            sourceParams.Count > 0 ? sourceParams : null,
                            readYourWrites: false, materialize: marked && ResolveMaterialize(),
                            snapshotRead: marked && !ResolveMaterialize(), atSnapshot: atSnapshot);
    }

    // Reads the one-row filter value batch (column i == value i) into CLR values.
    private static List<object?> ReadFilterValues(IArrowArrayStream? stream)
    {
        if (stream is null)
        {
            return new List<object?>();
        }
        using (stream)
        {
            var batch = stream.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult();
            if (batch is null)
            {
                return new List<object?>();
            }
            using (batch)
            {
                var values = new List<object?>(batch.ColumnCount);
                for (int i = 0; i < batch.ColumnCount; i++)
                {
                    values.Add(ParameterValue(batch.Column(i), 0));
                }
                return values;
            }
        }
    }

    // Whether a created table should get an auto BIGINT IDENTITY surrogate key: the mssql_add_identity SET
    // setting wins when set (true/false), else the per-catalog add_identity ATTACH option.
    private bool ResolveAddIdentity() =>
        ProviderSettingsStore.Instance.GetBool(SqlServerBackend.ProviderName, "mssql_add_identity")
        ?? _addIdentityOnCreate;

    // ---- S3 external tables: write routing (docs/create-table-with-options.md slice C) -----------------
    // SQL Server external tables are READ-ONLY for SQL Server itself (no INSERT into an S3 external table;
    // CETAS exports parquet/CSV only and can never write Delta). When the INSERT target is a detected
    // DELTA/PARQUET external table over an s3:// data source, the write routes DIRECTLY to storage —
    // a Delta append via a transient delta-provider catalog / one new parquet file — and SQL Server keeps
    // serving the reads. See ExternalTableRouting (Bridge) for the endpoint-asymmetry + atomicity rules.

    private sealed record ExternalTableInfo(string? TableLocation, string? DataSourceLocation, string? FormatType,
                                            string? IdentityColumn)
    {
        public string? StorageUri => ExternalTableRouting.ComposeStorageUri(DataSourceLocation, TableLocation);
        public bool IsDelta => string.Equals((FormatType ?? "").Trim(), "DELTA", StringComparison.OrdinalIgnoreCase);
    }

    // Lazy per-table cache (positive AND negative — a normal table's INSERT must not pay a metadata query
    // per statement). Invalidated on DROP/CREATE through this catalog; an out-of-band conversion of an
    // already-probed table is picked up on re-ATTACH (documented staleness).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ExternalTableInfo?> _externalInfo =
        new(StringComparer.OrdinalIgnoreCase);

    private static string ExternalKey(string schemaName, string tableName) => schemaName + "." + tableName;

    private ExternalTableInfo? DetectExternalTable(string schemaName, string tableName) =>
        _externalInfo.GetOrAdd(ExternalKey(schemaName, tableName), _ => ProbeExternalTable(schemaName, tableName));

    private ExternalTableInfo? ProbeExternalTable(string schemaName, string tableName)
    {
        // NEVER ISSUE THIS ON A WAREHOUSE ENGINE. Fabric/Synapse reject sys.external_file_formats outright
        // (error 15871 "'external_file_formats' is not supported"), and on Fabric a statement that ERRORS
        // inside an explicit transaction ABORTS THAT TRANSACTION. Because this probe's failure is swallowed
        // as "treated as not external", the transaction was poisoned SILENTLY and the next real statement
        // failed with a bewildering error instead — measured as dbt table models dying at their swap with
        // `15225: No item by the name of '[dbo].[<model>__dbt_tmp]' could be found`, and as `208: Invalid
        // object name` for a plain INSERT after a CREATE in the same transaction. A matched control (the same
        // sequence with a SUCCEEDING probe) completed fine, which is what pinned the cause.
        //
        // Warehouse engines have no PolyBase-style external tables at all, so skipping is also correct on the
        // merits — and saves a per-table round trip. See docs/warehouse-support.md §6.5.
        if (Profile.IsWarehouse)
        {
            return null;
        }
        // sys.external_tables → data source location + file format. LEFT JOIN: an external table without a
        // file format (RDBMS connectors) is detected but not routable. Profile-tolerant: an engine without
        // the catalog views (or without data virtualization) probes as "not external".
        string sql =
            "SELECT et.location, eds.location, eff.format_type " +
            "FROM sys.external_tables et " +
            "JOIN sys.external_data_sources eds ON eds.data_source_id = et.data_source_id " +
            "LEFT JOIN sys.external_file_formats eff ON eff.file_format_id = et.file_format_id " +
            $"WHERE et.object_id = OBJECT_ID({ObjectLiteral(schemaName, tableName)})";
        try
        {
            foreach (var row in ReadMetadataRows(sql, 3))
            {
                var info = new ExternalTableInfo(row[0], row[1], row[2], IdentityColumn: null);
                // slice D: a Delta IDENTITY column on the target enables identity-keyed UPDATE/DELETE —
                // it becomes the entry's rowid (a real, PolyBase-readable data column). One `_delta_log`
                // open, cached with the probe.
                if (info.IsDelta && info.StorageUri is { } uri)
                {
                    info = info with { IdentityColumn = ExternalTableRouting.FindDeltaIdentityColumn(uri) };
                }
                Log.LogInformation(
                    "external table {Schema}.{Table}: location={Loc} source={Src} format={Fmt} identity={Id}",
                    schemaName, tableName, row[0], row[1], row[2], info.IdentityColumn ?? "<none>");
                return info;
            }
        }
        catch (Exception ex)
        {
            Log.LogDebug("external-table probe failed for {Schema}.{Table} (treated as not external): {Msg}",
                schemaName, tableName, ex.Message);
        }
        return null;
    }

    // The Delta side of an explicit transaction's writes to external Delta tables, created on the first one; null
    // in autocommit, where each statement is its own Delta commit.
    private ExternalDeltaSession? ExternalSession(long txnId)
    {
        if (!IsExplicitTxn(txnId))
        {
            return null;
        }
        var state = _txns.GetOrCreate(txnId);
        lock (state)
        {
            return state.External ??= new ExternalDeltaSession(txnId);
        }
    }

    private long ExternalTableInsert(ExternalTableInfo ext, string schemaName, string tableName,
                                     IArrowArrayStream data, bool checkConstraints, long txnId)
    {
        bool isExplicit = IsExplicitTxn(txnId);
        bool isDelta = string.Equals((ext.FormatType ?? string.Empty).Trim(), "DELTA", StringComparison.OrdinalIgnoreCase);
        if (isExplicit && !isDelta)
        {
            // A parquet file is visible to SQL Server the moment it exists, so it cannot wait for COMMIT.
            throw new NotSupportedException(
                $"INSERT into the parquet external table {schemaName}.{tableName} writes a file SQL Server "
                + "reads immediately and cannot roll back with an explicit transaction — COMMIT first "
                + "(autocommit only).");
        }
        var uri = ExternalTableRouting.ComposeStorageUri(ext.DataSourceLocation, ext.TableLocation)
            ?? throw new NotSupportedException(
                $"external table {schemaName}.{tableName} over data source location "
                + $"'{ext.DataSourceLocation}' is not routable — writable external tables need an "
                + "s3:// or adls:// data source. (abs:// names the same ADLS account through the blob "
                + "endpoint; deriving its DFS host would be a guess, so use adls:// to write. Reads work "
                + "on either.)");
        if (!ExternalTableRouting.CanRoute)
        {
            throw new NotSupportedException(
                "external-table INSERT needs the host query surface (host_query) — unavailable here.");
        }
        switch ((ext.FormatType ?? string.Empty).Trim().ToUpperInvariant())
        {
            case "DELTA":
                // Inside an explicit transaction the Delta commit waits for the DuckDB COMMIT (EndTransaction); a
                // ROLLBACK discards the files.
                return ExternalSession(txnId) is { } session
                    ? ExternalTableRouting.AppendDelta(uri, data, checkConstraints, txnId, session)
                    : ExternalTableRouting.AppendDelta(uri, data, checkConstraints, txnId);
            case "PARQUET":
                return ExternalTableRouting.AppendParquet(uri, data);
            default:
                throw new NotSupportedException(
                    $"INSERT into a '{ext.FormatType}' external table is not supported (DELTA/PARQUET "
                    + "only) — SQL Server itself cannot INSERT into S3 external tables at all.");
        }
    }

    // CREATE TABLE [AS] ... WITH (location=..., table_type=..., data_source=... [, file_format=...]) —
    // the CETAS-analog (docs/create-table-with-options.md slice B): the DATA is written CLIENT-SIDE to the
    // S3 location (Delta — which SQL Server could never write — or parquet), then the EXTERNAL TABLE is
    // provisioned over it. `data_source` names a pre-provisioned EXTERNAL DATA SOURCE (the recommended,
    // no-secret-material posture; credential auto-provisioning from a DuckDB secret is deferred). Unknown
    // keys are rejected — a WITH option is never silently ignored.
    private sealed record ExternalCreateSpec(string Location, string TableType, string DataSource,
                                             string? FileFormat);

    /// <summary>Everything a SQL Server <c>CREATE TABLE … WITH (…)</c> can say. Two disjoint shapes share the
    /// key <c>table_type</c>, and its VALUE decides which:
    /// <list type="bullet">
    /// <item><c>DELTA</c> / <c>PARQUET</c> — the EXTERNAL-table CETAS analog. Needs <c>location</c> +
    /// <c>data_source</c>; carried in <see cref="External"/>.</item>
    /// <item><c>CLUSTERED COLUMNSTORE</c> / <c>CCI</c> / <c>HEAP</c> / <c>ROWSTORE</c> — the storage form of an
    /// ORDINARY table, i.e. the per-table form of <c>mssql_default_table_type</c>. Must NOT carry
    /// <c>location</c>.</item>
    /// </list>
    /// Sharing the key is deliberate rather than a collision: the two vocabularies do not overlap, so a value
    /// determines its own branch and <c>location</c> corroborates it. Keeping the per-table spelling equal to
    /// the SETTING it mirrors beats inventing a second key that means the same thing.</summary>
    private sealed record SqlServerWithOptions(
        ExternalCreateSpec? External = null,
        string? TableType = null,      // regular-table storage form (per-table mssql_default_table_type)
        long? VarcharLength = null,    // per-table mssql_default_varchar_length
        string? TextType = null,       // per-table mssql_ctas_text_type
        TemporalSpec? Temporal = null); // WITH (system_versioning = true, ...)

    /// <summary>A system-versioned (temporal) table as <c>WITH (system_versioning = true, ...)</c> asks for it.
    /// The period columns are always added by us and HIDDEN, so the table looks to DuckDB exactly like its
    /// declared columns: a visible GENERATED ALWAYS column would make every INSERT that names all columns fail.
    /// <paramref name="HistoryColumnstore"/> null = follow the table's own storage form (a clustered
    /// columnstore table gets a clustered columnstore history, any other the rowstore history SQL Server
    /// creates itself).</summary>
    private sealed record TemporalSpec(string? HistorySchema, string? HistoryTable, bool? HistoryColumnstore,
                                       string? Retention, string PeriodStart, string PeriodEnd);

    /// <summary>The EXTERNAL values of <c>table_type</c>. Anything else falls to the regular branch, so a typo
    /// surfaces as "not a valid storage form" rather than being silently treated as external.</summary>
    private static bool IsExternalTableType(string v) => v is "DELTA" or "PARQUET";

    /// <summary>The ORDINARY-table storage forms. The same vocabulary <c>mssql_default_table_type</c> accepts,
    /// so the per-table and per-session spellings cannot drift.</summary>
    private static bool IsRegularTableType(string v)
        => v is "CLUSTERED COLUMNSTORE" or "COLUMNSTORE" or "CCI" or "HEAP" or "ROWSTORE";

    private static SqlServerWithOptions? ParseWithOptions(string? optionsJson)
    {
        if (string.IsNullOrEmpty(optionsJson))
        {
            return null;
        }
        string? location = null, tableType = null, dataSource = null, fileFormat = null;
        string? textType = null;
        long? varcharLength = null;
        string? systemVersioning = null, historyTable = null, historyTableType = null, historyRetention = null,
                periodColumns = null;
        using (var doc = System.Text.Json.JsonDocument.Parse(optionsJson))
        {
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                string value = p.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? p.Value.GetString() ?? string.Empty
                    : p.Value.ToString();
                switch (p.Name.ToLowerInvariant())
                {
                    case "location":
                        location = value;
                        break;
                    case "table_type":
                        tableType = value.Trim().ToUpperInvariant();
                        break;
                    case "format":
                        if (!value.Equals("parquet", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new NotSupportedException(
                                $"WITH format: '{value}' is not supported (data files are parquet).");
                        }
                        break;
                    case "data_source":
                        dataSource = value;
                        break;
                    case "file_format":
                        fileFormat = value;
                        break;
                    case "varchar_length":
                        varcharLength = long.TryParse(value, System.Globalization.NumberStyles.Integer,
                                                      System.Globalization.CultureInfo.InvariantCulture,
                                                      out var vl) && vl > 0
                            ? vl
                            : throw new NotSupportedException(
                                $"WITH varchar_length: expected a positive integer, got '{value}'.");
                        break;
                    case "text_type":
                        textType = value.Trim();
                        break;
                    case "system_versioning":
                        systemVersioning = value.Trim();
                        break;
                    case "history_table":
                        historyTable = value.Trim();
                        break;
                    case "history_table_type":
                        historyTableType = value.Trim().ToUpperInvariant().Replace('_', ' ');
                        break;
                    case "history_retention":
                        historyRetention = value.Trim();
                        break;
                    case "period_columns":
                        periodColumns = value.Trim();
                        break;
                    case "secret":
                        throw new NotSupportedException(
                            "WITH secret: credential auto-provisioning is not supported yet — pre-provision "
                            + "the DATABASE SCOPED CREDENTIAL + EXTERNAL DATA SOURCE once and pass "
                            + "data_source='<name>' instead.");
                    default:
                        throw new NotSupportedException(
                            $"unknown CREATE TABLE WITH option '{p.Name}' for the SQL Server provider "
                            + "(supported: table_type, varchar_length, text_type, system_versioning with "
                            + "history_table, history_table_type, history_retention, period_columns, and for "
                            + "an external table location, data_source, file_format).");
                }
            }
        }
        var temporal = ParseTemporalOptions(systemVersioning, historyTable, historyTableType, historyRetention,
                                            periodColumns);
        // WHICH SHAPE IS THIS? The table_type VALUE decides, and `location` corroborates. Note an ordinary
        // table needs no table_type at all — `WITH (varchar_length=200)` alone is valid — which is why
        // "location is present" also forces the external branch rather than table_type alone.
        bool external = location is not null || (tableType is not null && IsExternalTableType(tableType));
        if (external)
        {
            if (location is null)
            {
                throw new NotSupportedException(
                    $"WITH table_type='{tableType}' describes an S3 external table — "
                    + "location='s3://<sql-endpoint>/<bucket>/<path>' is required with it.");
            }
            if (tableType is null || !IsExternalTableType(tableType))
            {
                throw new NotSupportedException(
                    $"WITH table_type: '{tableType ?? "<missing>"}' is not supported alongside location "
                    + "(DELTA or PARQUET; ICEBERG has no writer). WITHOUT location, table_type instead "
                    + "selects an ordinary table's storage: CLUSTERED COLUMNSTORE or HEAP.");
            }
            if (string.IsNullOrWhiteSpace(dataSource))
            {
                throw new NotSupportedException(
                    "WITH data_source: required — the name of a pre-provisioned EXTERNAL DATA SOURCE over "
                    + "the location's endpoint (credentials never cross this path).");
            }
            // varchar_length / text_type describe how OUR CREATE TABLE spells a column type. An external
            // table's columns come from the storage files, so accepting them here would do nothing — and a
            // write option that silently does nothing is the failure this whole surface is built to avoid.
            if (varcharLength is not null || textType is not null)
            {
                throw new NotSupportedException(
                    "WITH varchar_length / text_type apply to an ordinary CREATE TABLE, not to an external "
                    + "table (its column types follow the storage files).");
            }
            if (temporal is not null)
            {
                throw new NotSupportedException(
                    "WITH system_versioning applies to an ordinary CREATE TABLE, not to an external table "
                    + "(SQL Server keeps no history of files in storage).");
            }
            return new SqlServerWithOptions(
                External: new ExternalCreateSpec(location, tableType!, dataSource!, fileFormat));
        }

        if (tableType is not null && !IsRegularTableType(tableType))
        {
            throw new NotSupportedException(
                $"WITH table_type: '{tableType}' is not supported (CLUSTERED COLUMNSTORE / CCI / HEAP / "
                + "ROWSTORE for an ordinary table; DELTA or PARQUET together with location for an "
                + "external one).");
        }
        if (dataSource is not null || fileFormat is not null)
        {
            throw new NotSupportedException(
                "WITH data_source / file_format describe an external table — pass location and "
                + "table_type='DELTA' (or 'PARQUET') with them.");
        }
        return new SqlServerWithOptions(TableType: tableType, VarcharLength: varcharLength,
                                        TextType: textType, Temporal: temporal);
    }

    /// <summary>The <c>system_versioning</c> keys of a <c>WITH</c>. The history keys alone (without
    /// <c>system_versioning = true</c>) are refused rather than ignored: a history option that does nothing is
    /// the silent failure this surface refuses everywhere else.</summary>
    private static TemporalSpec? ParseTemporalOptions(string? systemVersioning, string? historyTable,
                                                      string? historyTableType, string? historyRetention,
                                                      string? periodColumns)
    {
        bool on = false;
        if (systemVersioning is not null)
        {
            on = systemVersioning.ToLowerInvariant() switch
            {
                "true" or "on" or "1" or "yes" => true,
                "false" or "off" or "0" or "no" => false,
                _ => throw new NotSupportedException(
                    $"WITH system_versioning: expected true or false, got '{systemVersioning}'."),
            };
        }
        if (!on)
        {
            if (historyTable is not null || historyTableType is not null || historyRetention is not null
                || periodColumns is not null)
            {
                throw new NotSupportedException(
                    "WITH history_table / history_table_type / history_retention / period_columns describe a "
                    + "system-versioned table — add system_versioning = true.");
            }
            return null;
        }

        string? historySchema = null, historyName = null;
        if (historyTable is not null)
        {
            var parts = SplitOptionNames(historyTable, '.');
            if (parts.Count is < 1 or > 2)
            {
                throw new NotSupportedException(
                    $"WITH history_table: expected 'table' or 'schema.table', got '{historyTable}'.");
            }
            historySchema = parts.Count == 2 ? parts[0] : null;
            historyName = parts[^1];
        }

        bool? columnstore = null;
        if (historyTableType is not null)
        {
            columnstore = historyTableType switch
            {
                "CLUSTERED COLUMNSTORE" or "COLUMNSTORE" or "CCI" => true,
                "ROWSTORE" => false,
                _ => throw new NotSupportedException(
                    $"WITH history_table_type: '{historyTableType}' is not supported (CLUSTERED COLUMNSTORE "
                    + "or ROWSTORE)."),
            };
        }

        string? retention = null;
        if (historyRetention is not null)
        {
            var m = System.Text.RegularExpressions.Regex.Match(
                historyRetention, @"^\s*(?:(infinite)|(\d+)\s*(day|days|week|weeks|month|months|year|years))\s*$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                throw new NotSupportedException(
                    $"WITH history_retention: expected 'INFINITE' or '<n> DAYS|WEEKS|MONTHS|YEARS', got "
                    + $"'{historyRetention}'.");
            }
            retention = m.Groups[1].Success
                ? "INFINITE"
                : m.Groups[2].Value + " " + m.Groups[3].Value.ToUpperInvariant();
        }

        string start = "valid_from", end = "valid_to";
        if (periodColumns is not null)
        {
            var names = SplitOptionNames(periodColumns, ',');
            if (names.Count != 2 || string.Equals(names[0], names[1], StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    $"WITH period_columns: expected two distinct names 'start, end', got '{periodColumns}'.");
            }
            start = names[0];
            end = names[1];
        }
        return new TemporalSpec(historySchema, historyName, columnstore, retention, start, end);
    }

    /// <summary>Names in an option value, split on <paramref name="separator"/>, trimmed and unbracketed
    /// (<c>[a]</c> / <c>"a"</c>). Empty parts are kept so a malformed value fails the caller's count.</summary>
    private static List<string> SplitOptionNames(string value, char separator)
    {
        var list = new List<string>();
        foreach (var part in value.Split(separator))
        {
            var t = part.Trim();
            if (t.Length >= 2 && ((t[0] == '[' && t[^1] == ']') || (t[0] == '"' && t[^1] == '"')))
            {
                t = t.Substring(1, t.Length - 2);
            }
            if (t.Length == 0)
            {
                throw new NotSupportedException($"WITH: an empty name in '{value}'.");
            }
            list.Add(t);
        }
        return list;
    }

    // Splits the SQL-visible location (s3://<host>/<bucket>/<path>) into the CLIENT-side URI
    // (s3://<bucket>/<path> — host discarded, the DuckDB s3 secret's ENDPOINT is authoritative) and the
    // external table's LOCATION (/<bucket>/<path>, relative to the data source).
    private static (string ClientUri, string RelLocation) ParseExternalLocation(string location)
    {
        const string prefix = "s3://";
        var trimmed = location.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"WITH location: '{location}' — only s3:// locations are supported.");
        }
        var rest = trimmed.Substring(prefix.Length).TrimEnd('/');
        int slash = rest.IndexOf('/');
        var rel = slash >= 0 ? rest.Substring(slash + 1).Trim('/') : string.Empty;
        if (slash < 0 || rel.IndexOf('/') < 0)
        {
            throw new NotSupportedException(
                $"WITH location: '{location}' must be s3://<endpoint>/<bucket>/<path> "
                + "(at least a bucket + a table folder).");
        }
        return (prefix + rel, "/" + rel);
    }

    // The external table's column declarations from the write schema — ONE source of truth, no drift.
    // Text columns get an explicit length instead of (MAX): external-table declarations reject MAX on some
    // engines, and the cap DIFFERS by type — VARCHAR(8000) but NVARCHAR(4000) (its max explicit length; a
    // larger value is error 2717). Declaration-only — the parquet/delta data holds full values.
    private string BuildExternalColumnList(Schema schema)
    {
        var parts = new List<string>(schema.FieldsList.Count);
        foreach (var f in schema.FieldsList)
        {
            string type = MapArrowToSqlType(f.DataType, Profile);
            if (type.EndsWith("(MAX)", StringComparison.OrdinalIgnoreCase))
            {
                string prefix = type.Substring(0, type.Length - "(MAX)".Length);
                bool isN = prefix.TrimEnd().EndsWith("NVARCHAR", StringComparison.OrdinalIgnoreCase)
                           || prefix.TrimEnd().EndsWith("NCHAR", StringComparison.OrdinalIgnoreCase);
                type = prefix + (isN ? "(4000)" : "(8000)");
            }
            parts.Add(Quote(f.Name) + " " + type);
        }
        return string.Join(", ", parts);
    }

    // Provision the SQL side over data already written to storage: the (optional auto-created) file
    // format + the external table. Runs on the write connection (autocommit — external DDL rejects user
    // transactions anyway).
    private void ProvisionExternalTable(ExternalCreateSpec spec, string schemaName, string tableName,
                                        string relLocation, string columnList)
    {
        string ff = spec.FileFormat ?? (spec.TableType == "DELTA" ? "FabricatorDeltaFormat" : "FabricatorParquetFormat");
        if (spec.FileFormat is null)
        {
            ExecuteNonQuery(
                $"IF NOT EXISTS (SELECT 1 FROM sys.external_file_formats WHERE name = '{ff}') "
                + $"CREATE EXTERNAL FILE FORMAT {Quote(ff)} WITH (FORMAT_TYPE = {spec.TableType})");
        }
        ExecuteNonQuery(
            $"CREATE EXTERNAL TABLE {Quote(schemaName)}.{Quote(tableName)} ({columnList}) "
            + $"WITH (LOCATION = '{relLocation.Replace("'", "''")}', DATA_SOURCE = {Quote(spec.DataSource)}, "
            + $"FILE_FORMAT = {Quote(ff)})");
        _externalInfo.TryRemove(ExternalKey(schemaName, tableName), out _); // probe fresh (now external)
    }

    public void CreateTable(string schemaName, string tableName, Schema columns, bool ifNotExists, string? primaryKey,
                            string? uniques, string? defaults, IReadOnlyList<string>? partitionColumns,
                            IReadOnlyList<string>? sortColumns, IReadOnlyList<string>? identityColumns,
                            string? optionsJson)
    {
        RecordTouch(schemaName, tableName, schemaChanged: true);
        // CETAS-analog, empty-CREATE shape (slice B): commit-0 Delta table + external table. The identity
        // marker rides through to the Delta create (declared plain BIGINT SQL-side — external tables can't
        // carry IDENTITY and don't need to), making the table slice-D DML-capable from birth.
        var withOpts = ParseWithOptions(optionsJson);
        if (withOpts is { External: { } extCreate })
        {
            if (extCreate.TableType != "DELTA")
            {
                throw new NotSupportedException(
                    "an empty CREATE with WITH (location=...) needs table_type='DELTA' (a parquet external "
                    + "table has no file to read until data exists — use CREATE TABLE ... AS instead).");
            }
            if (!string.IsNullOrEmpty(primaryKey) || !string.IsNullOrEmpty(uniques)
                || !string.IsNullOrEmpty(defaults))
            {
                throw new NotSupportedException(
                    "PRIMARY KEY / UNIQUE / DEFAULT cannot be combined with WITH (location=...) — "
                    + "external tables carry no constraints (the IDENTITY marker IS supported).");
            }
            if (IsExplicitTxn(AmbientTransaction.Current))
            {
                throw new NotSupportedException(
                    "CREATE TABLE ... WITH (location=...) writes directly to storage and cannot roll back "
                    + "with an explicit transaction — COMMIT first (autocommit only).");
            }
            var (clientUri, relLocation) = ParseExternalLocation(extCreate.Location);
            ExternalTableRouting.CreateDeltaEmpty(clientUri, columns, partitionColumns, sortColumns,
                                                  identityColumns);
            ProvisionExternalTable(extCreate, schemaName, tableName, relLocation,
                                   BuildExternalColumnList(columns));
            return;
        }
        _externalInfo.TryRemove(ExternalKey(schemaName, tableName), out _); // re-probe after re-create
        // A system-versioned table is checked before any statement is issued (a warehouse engine must never see
        // one it refuses: a failed statement aborts the transaction there).
        var pkColumns = ParseIndexGroup(primaryKey);
        var temporal = ResolveTemporal(withOpts, schemaName, tableName, columns, pkColumns.Count > 0, isCtas: false);
        // partitionColumns is a Delta/lakehouse concept; not applied to SQL Server DDL here (ignored).
        // sortColumns (native SORTED BY) becomes a Fabric Warehouse WITH (CLUSTER BY (cols)) layout — see BuildCreateTable.
        // identityColumns (DuckDB GENERATED-column marker) become IDENTITY columns — see BuildCreateTable.
        // Route through BeginWrite so this participates in the pinned transaction
        // when one is active — without it, CREATE OR REPLACE (DROP pinned + CREATE
        // fresh) would self-deadlock on the dropped table's schema lock.
        var (connection, transaction, owns) = BeginWrite();
        try
        {
            string qualified = Quote(schemaName) + "." + Quote(tableName);
            var pk = pkColumns;
            var uniqueGroups = ParseIndexGroups(uniques);

            // Fabric Warehouse / Synapse reject PRIMARY KEY/UNIQUE declared INLINE in CREATE TABLE (error
            // 24584) and only support them as NONCLUSTERED NOT ENFORCED metadata hints added via ALTER TABLE.
            // So on a warehouse engine emit a plain CREATE then ALTER ADD CONSTRAINT per key. The hints are
            // NOT enforced (Fabric never checks uniqueness) but DO appear in sys.indexes, which seeds our
            // rowid discovery -> UPDATE/DELETE. Box SQL Server keeps the inline form (single statement).
            if (Profile.IsWarehouse && (pk.Count > 0 || uniqueGroups.Count > 0))
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                if (ifNotExists)
                {
                    cmd.CommandText = $"SELECT CASE WHEN OBJECT_ID({ObjectLiteral(schemaName, tableName)}, 'U') IS NULL THEN 0 ELSE 1 END";
                    if (Convert.ToInt32(cmd.ExecuteScalar()) == 1)
                    {
                        return; // table already exists
                    }
                }
                cmd.CommandText = BuildCreateTable(qualified, columns, Profile, null, null, defaults, sortColumns,
                                                   identityColumns, ResolveAddIdentity(), withOpts,
                                                   hiddenRowId: false); // this branch always declares a key
                Log.LogDebug("ddl create [txn={Txn} own={Own}] {Table}: {Sql}",
                            AmbientTransaction.Current, owns, qualified, Trunc(cmd.CommandText));
                cmd.ExecuteNonQuery();
                foreach (var alter in WarehouseConstraintAlters(qualified, tableName, columns, pk, uniqueGroups))
                {
                    cmd.CommandText = alter;
                    cmd.ExecuteNonQuery();
                }
                return;
            }

            string create = BuildCreateTable(qualified, columns, Profile, primaryKey, uniques, defaults, sortColumns,
                                              identityColumns, ResolveAddIdentity(), withOpts,
                                              _hiddenRowId && pk.Count == 0 && uniqueGroups.Count == 0, temporal);
            using var cmd0 = connection.CreateCommand();
            cmd0.Transaction = transaction;
            cmd0.CommandText = temporal is not null
                ? TemporalCreateBatch(ifNotExists ? ObjectLiteral(schemaName, tableName) : null, create, temporal)
                : ifNotExists
                    ? $"IF OBJECT_ID({ObjectLiteral(schemaName, tableName)}, 'U') IS NULL {create}"
                    : create;
            Log.LogDebug("ddl create [txn={Txn} own={Own}] {Table}: {Sql}",
                        AmbientTransaction.Current, owns, qualified, Trunc(cmd0.CommandText));
            cmd0.ExecuteNonQuery();
        }
        finally
        {
            if (owns)
            {
                connection.Dispose();
            }
        }
    }

    // The ALTER TABLE ADD CONSTRAINT statements for a warehouse table's PK/UNIQUE hints (NONCLUSTERED NOT
    // ENFORCED — the only form Fabric/Synapse accept, and only via ALTER, not inline). Names are derived
    // from the table so they're unique within the schema.
    private static IEnumerable<string> WarehouseConstraintAlters(string qualified, string tableName, Schema schema,
                                                                 List<int> pk, List<List<int>> uniqueGroups)
    {
        if (pk.Count > 0)
        {
            yield return $"ALTER TABLE {qualified} ADD CONSTRAINT {Quote("PK_" + tableName)} " +
                         $"PRIMARY KEY NONCLUSTERED ({ColumnList(schema, pk)}) NOT ENFORCED";
        }
        int u = 0;
        foreach (var group in uniqueGroups)
        {
            yield return $"ALTER TABLE {qualified} ADD CONSTRAINT {Quote($"UQ_{tableName}_{u++}")} " +
                         $"UNIQUE NONCLUSTERED ({ColumnList(schema, group)}) NOT ENFORCED";
        }
    }

    public void DropTable(string schemaName, string tableName, bool ifExists)
    {
        RecordTouch(schemaName, tableName, schemaChanged: true);
        string qualified = Quote(schemaName) + "." + Quote(tableName);
        // A detected external table needs the EXTERNAL DDL form (SQL Server rejects plain DROP TABLE for
        // them). Metadata-only — the storage data stays (document; no purge). No IF EXISTS form exists for
        // DROP EXTERNAL TABLE pre-2025, so guard with OBJECT_ID.
        if (DetectExternalTable(schemaName, tableName) is not null)
        {
            ExecuteNonQuery(ifExists
                ? $"IF OBJECT_ID({ObjectLiteral(schemaName, tableName)}, 'U') IS NOT NULL DROP EXTERNAL TABLE {qualified}"
                : "DROP EXTERNAL TABLE " + qualified);
        }
        else
        {
            var kept = ExecuteWriteCommand(DropTableBatch(schemaName, tableName, ifExists), null,
                                           (command, token) => command.ExecuteScalarAsync(token).GetAwaiter().GetResult());
            WarnHistoryKept(schemaName, tableName, kept);
        }
        _externalInfo.TryRemove(ExternalKey(schemaName, tableName), out _);
    }

    public void CreateSchema(string schemaName, bool ifNotExists)
    {
        // CREATE SCHEMA must be the first statement in its batch, so run it via
        // EXEC; that also lets us guard it with IF SCHEMA_ID(...) IS NULL.
        // A caller without a database user of its own runs as principal 0 (public) — an Entra service principal
        // admitted to a Fabric SQL database through its workspace role does (measured). The schema's owner then
        // defaults to a principal SQL Server cannot resolve (33134), so it is owned by dbo instead.
        // ⚠ A warehouse engine has no DATABASE_PRINCIPAL_ID (15871, measured on Fabric Warehouse), and a failing
        // statement there aborts the transaction, so the probe is gated on the profile, not caught.
        string create = "CREATE SCHEMA " + Quote(schemaName).Replace("'", "''");
        string createExec = Profile.IsWarehouse
            ? $"EXEC('{create}')"
            : $"IF DATABASE_PRINCIPAL_ID() = 0 EXEC('{create} AUTHORIZATION [dbo]') ELSE EXEC('{create}')";
        ExecuteNonQuery(ifNotExists
            ? $"IF SCHEMA_ID(N'{schemaName.Replace("'", "''")}') IS NULL BEGIN {createExec} END"
            : createExec);
    }

    public void DropSchema(string schemaName, bool ifExists)
    {
        ExecuteNonQuery((ifExists ? "DROP SCHEMA IF EXISTS " : "DROP SCHEMA ") + Quote(schemaName));
    }

    public void AlterTable(AlterTableSpec spec, string schemaName, string tableName, Field? column)
    {
        RecordTouch(schemaName, tableName, schemaChanged: true);
        string qualified = Quote(schemaName) + "." + Quote(tableName);
        Log.LogDebug("ddl alter [txn={Txn}] {Table}: kind={Kind} column={Column} new_name={NewName}",
                     AmbientTransaction.Current, qualified, AlterTableSpec.WireName(spec.Kind), spec.Column,
                     spec.NewName);
        switch (spec.Kind)
        {
            case AlterTableKind.RenameTable:
                // sp_rename: @objname may be schema-qualified; @newname must NOT be.
                ExecuteNonQuery($"EXEC sp_rename N'{(Quote(schemaName) + "." + Quote(tableName)).Replace("'", "''")}', " +
                                $"N'{spec.RequireNewName().Replace("'", "''")}'");
                break;
            case AlterTableKind.RenameColumn:
                ExecuteNonQuery(
                    $"EXEC sp_rename N'{(Quote(schemaName) + "." + Quote(tableName) + "." + Quote(spec.RequireColumn())).Replace("'", "''")}', " +
                    $"N'{spec.RequireNewName().Replace("'", "''")}', 'COLUMN'");
                break;
            case AlterTableKind.AddColumn:
            {
                var field = RequireField(column, "added column");
                string name = spec.RequireColumn();
                string sqlType = MapArrowFieldToSqlType(field, Profile);
                string colDef = Quote(name) + " " + sqlType +
                                (field.IsNullable ? " NULL" : " NOT NULL");
                // ⚠⚠ THE DEFAULT AND `WITH VALUES`, and BOTH halves are measured (2026-09-08).
                //
                // Without the default the clause was SILENTLY DROPPED: the column appeared, and every later
                // insert omitting it produced NULL where DuckDB's own table produces the default.
                //
                // ⚠ WITH VALUES is what BACKFILLS the existing rows, and it is needed because DuckDB
                // backfills and SQL Server does not: MEASURED, `ADD l INT DEFAULT 10` leaves existing rows
                // NULL while `… DEFAULT 10 WITH VALUES` makes them 10, matching DuckDB's own answer for the
                // same statement. It is O(table) rather than metadata-only, which is the price of that
                // agreement and is what the caller asked for by writing DEFAULT on an ADD COLUMN.
                //
                // ⚠ Unconditional, and that is safe rather than lucky: SQL Server backfills a NOT NULL
                // default on its own (measured), and `NOT NULL DEFAULT 10 WITH VALUES` is valid T-SQL
                // (measured) — but the NOT NULL shape cannot reach here at all, because DuckDB refuses
                // `ADD COLUMN … NOT NULL DEFAULT` outright ("Adding columns with constraints not yet
                // supported"). So the only possible shape is a NULLABLE column, which is exactly the one
                // that needs WITH VALUES.
                if (spec.HasDefault)
                {
                    colDef += " DEFAULT (" + RenderDefaultBySqlType(sqlType, spec.DefaultLiteral) + ") WITH VALUES";
                }
                string add = $"ALTER TABLE {qualified} ADD {colDef}";
                ExecuteNonQuery(spec.Guard
                    ? $"IF COL_LENGTH({ObjectLiteral(schemaName, tableName)}, N'{name.Replace("'", "''")}') IS NULL " +
                      $"EXEC('{add.Replace("'", "''")}')"
                    : add);
                break;
            }
            case AlterTableKind.DropColumn:
                ExecuteNonQuery($"ALTER TABLE {qualified} DROP COLUMN {(spec.Guard ? "IF EXISTS " : string.Empty)}" +
                                Quote(spec.RequireColumn()));
                break;
            case AlterTableKind.ColumnType:
            {
                // SQL Server defaults an ALTER COLUMN with no NULL/NOT NULL to NULLable,
                // so restate the column's current nullability explicitly.
                if (spec.Path is { Count: > 0 })
                {
                    throw new NotSupportedException(
                        $"ALTER COLUMN {string.Join(".", spec.Path)} TYPE: SQL Server tables have no struct "
                        + "columns, so a nested column path cannot be altered.");
                }
                string col = spec.RequireColumn();
                bool nullable = ColumnIsNullable(schemaName, tableName, col);
                ExecuteNonQuery($"ALTER TABLE {qualified} ALTER COLUMN {Quote(col)} " +
                                MapArrowFieldToSqlType(RequireField(column, "column type"), Profile) +
                                (nullable ? " NULL" : " NOT NULL"));
                break;
            }
            case AlterTableKind.SetNotNull:
            case AlterTableKind.DropNotNull:
            {
                // SQL Server ALTER COLUMN must restate the type; reconstruct the
                // column's current type from the catalog and toggle nullability.
                string col = spec.RequireColumn();
                string type = ColumnTypeInfo(schemaName, tableName, col).fullType;
                ExecuteNonQuery($"ALTER TABLE {qualified} ALTER COLUMN {Quote(col)} {type} " +
                                (spec.Kind == AlterTableKind.SetNotNull ? "NOT NULL" : "NULL"));
                break;
            }
            case AlterTableKind.SetDefault:
            {
                // SQL Server defaults are named constraints: replace any existing one.
                string col = spec.RequireColumn();
                using var connection = OpenConnection();
                connection.Open();
                DropColumnDefault(connection, schemaName, tableName, col);
                string dataType = ColumnTypeInfo(schemaName, tableName, col).dataType;
                // spec.DefaultLiteral is null exactly for DEFAULT NULL — the doc's `default` key is required
                // by this kind, so null here is a value and never "unset".
                string literal = RenderDefaultBySqlType(dataType, spec.DefaultLiteral);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = $"ALTER TABLE {qualified} ADD DEFAULT ({literal}) FOR {Quote(col)}";
                cmd.ExecuteNonQuery();
                break;
            }
            case AlterTableKind.DropDefault:
            {
                string col = spec.RequireColumn();
                using var connection = OpenConnection();
                connection.Open();
                DropColumnDefault(connection, schemaName, tableName, col);
                break;
            }
            case AlterTableKind.SetComment:
                SetExtendedDescription(schemaName, tableName, column: null, spec.Comment);
                break;
            case AlterTableKind.SetColumnComment:
                SetExtendedDescription(schemaName, tableName, spec.RequireColumn(), spec.Comment);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(spec), AlterTableSpec.WireName(spec.Kind),
                                                      "fabricator: unsupported ALTER TABLE kind on SQL Server");
        }
        // ⚠ UNCONDITIONAL, and only after the switch has SUCCEEDED. The per-table cache holds comments
        // AND column defaults, so an ALTER can invalidate it in three different ways: it can move a default
        // (ADD COLUMN … DEFAULT, SET/DROP DEFAULT), it can remove the column a cached entry is keyed to, and
        // a RENAME changes the (schema, table) key itself — leaving the new name with nothing cached and the
        // old name holding the entry forever. Reloading on the next read is one query; getting any of those
        // three wrong is a stale answer that survives the session.
        InvalidateMetadata();
    }

    /// <summary>
    /// COMMENT ON, as the <c>MS_Description</c> extended property — the only thing SQL Server has, and the
    /// one SSMS's "Description" box reads. <paramref name="column"/> null = the TABLE's comment;
    /// <paramref name="comment"/> null = REMOVE it.
    /// </summary>
    private void SetExtendedDescription(string schemaName, string tableName, string? column, string? comment)
    {
        // Capability-gated, NOT attempted-and-caught: see ServerProfile.SupportsExtendedProperties for why a
        // probe would be worse than a refusal on a warehouse engine.
        if (!Profile.SupportsExtendedProperties)
        {
            throw new NotSupportedException(
                "fabricator: COMMENT ON is not supported on this engine (engine_edition "
                + Profile.EngineEdition + "). A comment is stored as the MS_Description extended property, "
                + "which Fabric Warehouse, the Fabric Lakehouse SQL endpoint and Synapse dedicated pools do "
                + "not provide. fabricator_server_info() reports this as supports_extended_properties.");
        }

        // ⚠ THREE procs, not one, and that is SQL Server's shape rather than ours: sp_addextendedproperty
        // FAILS when the property already exists (15233), sp_updateextendedproperty FAILS when it does not,
        // and removal is a third proc. COMMENT ON is an upsert-or-remove, so the existence test and the
        // branch are unavoidable — composed as ONE batch so it costs one round trip and cannot race between
        // a separate check and act.
        //
        // ⚠ Guarded on BOTH sides: removing a comment that is not there is a NO-OP rather than an error,
        // which is what `COMMENT ON … IS NULL` means on DuckDB's own tables.
        string level2 = column is null
            ? string.Empty
            : ", @level2type=N'COLUMN', @level2name=" + NLiteral(column);
        // ⚠ Plain concatenation, NOT string.Format with a {0} placeholder: `level2` and the level0/level1
        // names are user-supplied identifiers spliced in BEFORE any formatting would run, so an identifier
        // containing a brace would make the format string itself malformed. A quoted DuckDB identifier can
        // legally contain one.
        string levels =
            ", @level0type=N'SCHEMA', @level0name=" + NLiteral(schemaName)
            + ", @level1type=N'TABLE', @level1name=" + NLiteral(tableName) + level2;
        // minor_id addresses the COLUMN within the object (0 = the object itself); class 1 = OBJECT_OR_COLUMN.
        // OBJECT_ID parses its argument as a multi-part NAME, so the identifiers must be BRACKETED inside the
        // literal - a table whose name contains a dot would otherwise be read as schema.table and resolve to
        // nothing (a silent 0 rows, i.e. the batch would take the ADD branch and fail as a duplicate).
        // The @levelNname arguments are the OPPOSITE: sp_addextendedproperty wants the RAW name, unbracketed.
        string objectId = "OBJECT_ID(" + NLiteral(Quote(schemaName) + "." + Quote(tableName)) + ")";
        string minorId = column is null
            ? "0"
            : "COLUMNPROPERTY(" + objectId + ", " + NLiteral(column) + ", 'ColumnId')";
        string exists =
            "EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 AND major_id = " + objectId
            + " AND minor_id = " + minorId
            + " AND name = N'MS_Description')";

        if (comment is null)
        {
            ExecuteNonQuery("IF " + exists
                            + " EXEC sys.sp_dropextendedproperty @name=N'MS_Description'" + levels);
            InvalidateMetadata();
            return;
        }
        string named = "@name=N'MS_Description', @value=" + NLiteral(comment) + levels;
        ExecuteNonQuery("IF " + exists
                        + " EXEC sys.sp_updateextendedproperty " + named
                        + " ELSE EXEC sys.sp_addextendedproperty " + named);
        // The read-back cache is loaded once per table, so a write through this catalog must drop it or
        // `COMMENT ON t IS 'x'` followed by a read of duckdb_tables() would report the PREVIOUS value.
        // AFTER the write, never before: dropping it first would let a concurrent read reload the OLD state
        // and cache that instead.
        InvalidateMetadata();
    }

    /// <summary>
    /// A T-SQL <c>N'…'</c> literal. Doubling the single quote is the COMPLETE escape for a T-SQL string
    /// literal — there is no backslash escaping to also account for — which is what makes composing these
    /// calls safe even though a comment is arbitrary user text.
    /// </summary>
    private static string NLiteral(string value) => "N'" + value.Replace("'", "''") + "'";

    // Reconstructs a column's current SQL type (with length/precision) from the
    // catalog, e.g. "nvarchar(max)", "decimal(10,2)", "datetime2(7)", "int".
    private (string fullType, string dataType) ColumnTypeInfo(string schemaName, string tableName, string columnName)
    {
        using var connection = OpenConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, DATETIME_PRECISION " +
            "FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t AND COLUMN_NAME = @c";
        cmd.Parameters.AddWithValue("@s", schemaName);
        cmd.Parameters.AddWithValue("@t", tableName);
        cmd.Parameters.AddWithValue("@c", columnName);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            throw new ArgumentException($"fabricator: column '{columnName}' not found on {schemaName}.{tableName}");
        }
        string dataType = reader.GetString(0);
        int? charLen = reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1));
        int? numPrec = reader.IsDBNull(2) ? null : Convert.ToInt32(reader.GetValue(2));
        int numScale = reader.IsDBNull(3) ? 0 : Convert.ToInt32(reader.GetValue(3));
        int? dtPrec = reader.IsDBNull(4) ? null : Convert.ToInt32(reader.GetValue(4));

        return (BuildSqlType(dataType, charLen, numPrec, numScale, dtPrec), dataType);
    }

    // Reconstructs a SQL Server type string (e.g. "varchar(50)", "decimal(10,2)") from
    // INFORMATION_SCHEMA size/precision columns. Shared by column + parameter type queries.
    private static string BuildSqlType(string dataType, int? charLen, int? numPrec, int numScale, int? dtPrec) =>
        dataType.ToLowerInvariant() switch
        {
            "char" or "varchar" or "nchar" or "nvarchar" or "binary" or "varbinary" =>
                $"{dataType}({(charLen == -1 ? "max" : charLen?.ToString())})",
            "decimal" or "numeric" => $"{dataType}({numPrec},{numScale})",
            "datetime2" or "time" or "datetimeoffset" => dtPrec is null ? dataType : $"{dataType}({dtPrec})",
            _ => dataType,
        };

    // A scalar function's parameters from INFORMATION_SCHEMA.PARAMETERS: input params
    // (ORDINAL_POSITION > 0) or, when wantReturn, the return value (ORDINAL_POSITION = 0).
    // Each carries a reconstructed SQL type; names are de-@'d (blank => positional fallback).
    internal List<(string name, string sqlType)> FunctionParameters(string schemaName, string functionName,
                                                                    bool wantReturn)
    {
        using var connection = OpenConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT PARAMETER_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, " +
            "DATETIME_PRECISION FROM INFORMATION_SCHEMA.PARAMETERS " +
            "WHERE SPECIFIC_SCHEMA = @s AND SPECIFIC_NAME = @f AND ORDINAL_POSITION " +
            // Input params only: PARAMETER_MODE='IN'. Functions are always IN (no-op); for
            // a proc this excludes OUTPUT params (mode 'INOUT'), which are handled separately.
            (wantReturn ? "= 0" : "> 0 AND PARAMETER_MODE = 'IN' ORDER BY ORDINAL_POSITION");
        cmd.Parameters.AddWithValue("@s", schemaName);
        cmd.Parameters.AddWithValue("@f", functionName);
        var result = new List<(string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = (reader.IsDBNull(0) ? "" : reader.GetString(0)).TrimStart('@');
            if (string.IsNullOrEmpty(name))
            {
                name = wantReturn ? "result" : $"arg{result.Count}";
            }
            int? charLen = reader.IsDBNull(2) ? null : Convert.ToInt32(reader.GetValue(2));
            int? numPrec = reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3));
            int numScale = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4));
            int? dtPrec = reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5));
            result.Add((name, BuildSqlType(reader.GetString(1), charLen, numPrec, numScale, dtPrec)));
        }
        return result;
    }

    /// <summary>
    /// Suffix of the per-row form of a discovered routine. A PROVIDER convention, not a host one: the host no
    /// longer synthesises these, so stripping the suffix to find the underlying routine is this class's job.
    /// </summary>
    internal const string EachSuffix = "_each";

    private static string StripEach(string functionName) =>
        functionName.EndsWith(EachSuffix, StringComparison.OrdinalIgnoreCase)
            ? functionName.Substring(0, functionName.Length - EachSuffix.Length)
            : functionName;

    // SQL Server schemas do not nest and this catalog never declares supports_nested_schemas, so the host only
    // ever sends one-segment paths. A deeper one is refused rather than resolved by its leaf, which would
    // address a different, same-named schema.
    private static string Flat(SchemaPath path) => path.Depth == 1
        ? path.Leaf
        : throw new NotSupportedException($"fabricator: SQL Server schemas do not nest (asked for {path})");

    public Schema GetFunctionParamSchema(SchemaPath schemaName, string functionName)
    {
        // A custom function of any kind answers from the set (which tags a table/sqlgen function's NAMED
        // parameters, so an optional argument can be written `fn(x, flag := true)`); otherwise it is a
        // discovered routine and its parameters come from INFORMATION_SCHEMA.
        // The per-row form declares exactly one parameter: the INPUT TABLE. Its per-row argument values come
        // from the input's COLUMNS, not from constant args, so there is nothing else to declare — and
        // answering here keeps its signature coming from a declaration like every other function's, instead of
        // the host special-casing a name it no longer knows about.
        if (functionName.EndsWith(EachSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return new Schema(new[] { Params.TableInput("input") }, metadata: null);
        }
        var custom = Functions.ParamSchema(schemaName, functionName);
        if (custom is not null)
        {
            return custom;
        }
        using var s = RoutineParamSchemaQuery(Flat(schemaName), functionName);
        return s.Schema;
    }

    /// <summary>
    /// Generates the replacement SQL for a catalog-bound SQL-generating table function — the host parses it and
    /// substitutes it for the call (bind_replace). <paramref name="catalogName"/> is this catalog's DuckDB
    /// ATTACH alias, so a generator can emit references back into it; BIND-time only and possibly repeated, so
    /// the generator must be deterministic and side-effect-free. See docs/macros-and-sqlgen-functions.md §2.
    /// </summary>
    public string GenerateTableSql(SchemaPath schemaName, string functionName, string catalogName, RecordBatch? args)
    {
        return Functions.GenerateTableSql(schemaName, functionName,
                                                  new SqlGenContext(catalogName, this), args)
               ?? throw new NotSupportedException(
                   $"fabricator: no SQL-generating table function '{schemaName}.{functionName}'");
    }

    // Zero-row Arrow stream of a routine's input parameters (typed-NULL SELECT reconstructed from
    // INFORMATION_SCHEMA.PARAMETERS). General over scalar/table/proc; shared by GetFunctionParamSchema and
    // SqlServerScalarFunction.Parameters.
    internal IArrowArrayStream RoutineParamSchemaQuery(string schemaName, string functionName)
    {
        var parms = FunctionParameters(schemaName, functionName, wantReturn: false);
        if (parms.Count == 0)
        {
            return new InMemoryArrayStream(new Schema(System.Array.Empty<Field>(), null),
                                           System.Array.Empty<RecordBatch>());
        }
        var sb = new StringBuilder("SELECT ");
        for (int i = 0; i < parms.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }
            sb.Append("CAST(NULL AS ").Append(parms[i].sqlType).Append(") AS ").Append(Quote(parms[i].name));
        }
        sb.Append(" WHERE 1 = 0");
        return ExecuteQuery(sb.ToString());
    }

    public Schema GetFunctionReturnSchema(SchemaPath schemaName, string functionName)
    {
        // A pure custom scalar's field carries the CONSISTENT tag (constant folding) — see
        // ScalarFunctionMetadata; discovered SQL UDFs below never tag (remote bodies stay VOLATILE).
        var custom = Functions.ReturnSchema(schemaName, functionName);
        if (custom is not null)
        {
            return custom;
        }
        using var s = RoutineReturnSchemaQuery(Flat(schemaName), functionName);
        return s.Schema;
    }

    // Zero-row Arrow stream of a scalar function's single return field (typed-NULL SELECT). Throws if the
    // routine has no return (e.g. a TVF/proc). Shared by GetFunctionReturnSchema and SqlServerScalarFunction.Result.
    internal IArrowArrayStream RoutineReturnSchemaQuery(string schemaName, string functionName)
    {
        var ret = FunctionParameters(schemaName, functionName, wantReturn: true);
        if (ret.Count == 0)
        {
            throw new ArgumentException($"fabricator: '{schemaName}.{functionName}' is not a scalar function");
        }
        return ExecuteQuery($"SELECT CAST(NULL AS {ret[0].sqlType}) AS result WHERE 1 = 0");
    }

    // Resolves a scalar function to its IScalarFunction implementation: a provider-authored custom
    // function if registered, else a SqlServerScalarFunction wrapping the discovered SQL UDF. One uniform
    // dispatch (created on demand — the wrapper just holds the catalog + name). Returns the base
    // IScalarFunction: binding + execution need only Bind/Invoke/Parameters/Result, not the catalog SchemaName.
    private IScalarFunction ResolveScalar(string schemaName, string functionName) =>
        Functions.TryScalar(schemaName, functionName, out var custom)
            ? custom
            : new SqlServerScalarFunction(this, schemaName, functionName);

    // The host binds whatever this resolves (ABI v80): a custom C# function may resolve its result type
    // from the call's constants via its own Bind, and a discovered SQL UDF takes the default binding, which
    // defers to the DECLARED type — deliberately, since reading SqlServerScalarFunction.Result is a round
    // trip to INFORMATION_SCHEMA and the host already holds that type from registration.
    public IScalarFunction GetScalarFunction(SchemaPath schemaName, string functionName) =>
        ResolveScalar(Flat(schemaName), functionName);

    // A table-valued function's output columns from INFORMATION_SCHEMA.ROUTINE_COLUMNS
    // (the result-set columns of inline + multi-statement TVFs), each with a
    // reconstructed SQL type. Empty => not a TVF (e.g. a stored procedure).
    internal List<(string name, string sqlType)> FunctionOutputColumns(string schemaName, string functionName)
    {
        using var connection = OpenConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, " +
            "DATETIME_PRECISION FROM INFORMATION_SCHEMA.ROUTINE_COLUMNS " +
            "WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @f ORDER BY ORDINAL_POSITION";
        cmd.Parameters.AddWithValue("@s", schemaName);
        cmd.Parameters.AddWithValue("@f", functionName);
        var result = new List<(string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.IsDBNull(0) ? $"col{result.Count}" : reader.GetString(0);
            int? charLen = reader.IsDBNull(2) ? null : Convert.ToInt32(reader.GetValue(2));
            int? numPrec = reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3));
            int numScale = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4));
            int? dtPrec = reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5));
            result.Add((name, BuildSqlType(reader.GetString(1), charLen, numPrec, numScale, dtPrec)));
        }
        return result;
    }

    // A stored procedure's first result-set columns via sp_describe_first_result_set (late-binding).
    // We use the sp (over `EXEC [s].[p] @a=@a, …` with the proc's input params declared NULL — sp_describe
    // analyzes statically, no execution) rather than the dm_exec_describe_first_result_set_for_object DMV
    // because Fabric Warehouse does NOT support that DMV (error 15871) but does support the sp; the sp works
    // on box SQL Server too, so one path serves both. system_type_name is the full SQL type, used directly.
    // Empty => no determinable result set (e.g. a proc that only does work). Only called for procs WITHOUT
    // OUTPUT params (those take the ProcOutputParams path), so an IN-params-only EXEC is correct.
    internal List<(string name, string sqlType)> ProcResultColumns(string schemaName, string functionName)
    {
        var inputs = FunctionParameters(schemaName, functionName, wantReturn: false);
        string exec = $"EXEC {Quote(schemaName)}.{Quote(functionName)}";
        if (inputs.Count > 0)
        {
            exec += " " + string.Join(", ", inputs.Select(p => $"@{p.name}=@{p.name}"));
        }
        string? paramDecls = inputs.Count > 0
            ? string.Join(", ", inputs.Select(p => $"@{p.name} {p.sqlType}"))
            : null;

        using var connection = OpenConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "EXEC sys.sp_describe_first_result_set @tsql = @__tsql, @params = @__params, @browse_information_mode = 0";
        cmd.Parameters.AddWithValue("@__tsql", exec);
        cmd.Parameters.AddWithValue("@__params", (object?)paramDecls ?? DBNull.Value);
        var result = new List<(string, string)>();
        using var reader = cmd.ExecuteReader();
        int iHidden = reader.GetOrdinal("is_hidden");
        int iName = reader.GetOrdinal("name");
        int iType = reader.GetOrdinal("system_type_name");
        while (reader.Read())
        {
            if (!reader.IsDBNull(iHidden) && Convert.ToBoolean(reader.GetValue(iHidden)))
            {
                continue; // skip hidden (browse-key) columns
            }
            var name = reader.IsDBNull(iName) ? $"col{result.Count}" : reader.GetString(iName);
            var sqlType = reader.IsDBNull(iType) ? "sql_variant" : reader.GetString(iType);
            result.Add((name, sqlType));
        }
        return result;
    }

    // A stored procedure's OUTPUT parameters (PARAMETER_MODE 'INOUT'), each with a
    // reconstructed SQL type, in ordinal order. De-@'d names. Empty => none.
    internal List<(string name, string sqlType)> ProcOutputParams(string schemaName, string functionName)
    {
        using var connection = OpenConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT PARAMETER_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, " +
            "DATETIME_PRECISION FROM INFORMATION_SCHEMA.PARAMETERS " +
            "WHERE SPECIFIC_SCHEMA = @s AND SPECIFIC_NAME = @f AND PARAMETER_MODE = 'INOUT' ORDER BY ORDINAL_POSITION";
        cmd.Parameters.AddWithValue("@s", schemaName);
        cmd.Parameters.AddWithValue("@f", functionName);
        var result = new List<(string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = (reader.IsDBNull(0) ? "" : reader.GetString(0)).TrimStart('@');
            if (string.IsNullOrEmpty(name))
            {
                name = $"out{result.Count}";
            }
            int? charLen = reader.IsDBNull(2) ? null : Convert.ToInt32(reader.GetValue(2));
            int? numPrec = reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3));
            int numScale = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4));
            int? dtPrec = reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5));
            result.Add((name, BuildSqlType(reader.GetString(1), charLen, numPrec, numScale, dtPrec)));
        }
        return result;
    }

    public Schema GetFunctionOutputSchema(SchemaPath schemaName, string functionName, RecordBatch? args = null)
    {
        // A custom table function's output schema may depend on the constant args (bound per call, then the
        // binding is discarded). `args` is null only for the in-out `_each` base-schema probe, which does not
        // apply to a pure-C# table function; a static function ignores it.
        var custom = Functions.OutputSchema(schemaName, functionName, args);
        if (custom is not null)
        {
            return custom;
        }
        // Custom in-out functions resolve their output schema through InOutBind (the exchange path), not here.
        // A discovered TVF (its result columns are in ROUTINE_COLUMNS) resolves its full output schema via
        // SqlServerTableValuedFunction; else a stored proc (OUTPUT params + return_value, else
        // sp_describe_first_result_set) via the SqlServerProcedure wrapper.
        if (FunctionOutputColumns(Flat(schemaName), functionName).Count > 0)
        {
            return new SqlServerTableValuedFunction(this, Flat(schemaName), functionName).OutputSchema;
        }
        using var procBinding = new SqlServerProcedure(this, Flat(schemaName), functionName).Bind(args!);
        return procBinding.OutputSchema;
    }

    // Phase 5 session model: bind a table-function call into an ITableFunctionSession (the host then runs it via
    // tablefn_execute and frees it via tablefn_close). Classifies the function the same way
    // GetFunctionOutputSchema does — a custom (pure-C#) table function, else a discovered TVF (its result
    // columns are in ROUTINE_COLUMNS; pushdown), else a stored proc (no pushdown). The binding resolves the
    // output schema once and is reused across (prepared) re-executions.
    public ITableFunctionSession TableFnBind(SchemaPath schemaName, string functionName, RecordBatch? args)
    {
        // supportsPushdown = !is_proc (preserves the prior push_projection): a custom function maps its full
        // result by NAME (true); a discovered TVF pushes the projection into SQL (true); a stored proc is
        // projected positionally above the scan (false).
        var custom = Functions.TableFnBind(schemaName, functionName, args);
        if (custom is not null)
        {
            return custom;
        }
        if (FunctionOutputColumns(Flat(schemaName), functionName).Count > 0)
        {
            return new TvfTableFunctionSession(new SqlServerTableValuedFunction(this, Flat(schemaName), functionName), args!);
        }
        return new TableFunctionBindingAdapter(new SqlServerProcedure(this, Flat(schemaName), functionName).Bind(args!), supportsPushdown: false);
    }

    // Phase 6 streaming-exchange bind for every `_each` form. A custom C# in-out (ICatalogInOutFunction —
    // directly or via the StaticInOutFunction base) binds itself; a discovered TVF `_each` CROSS APPLYs on a
    // read-only connection (SqlServerTvfEach); a stored-proc `_each` EXECs once per input row on DuckDB's
    // pinned write transaction (SqlServerProcEach). Proc vs TVF is classified the same way as elsewhere — a
    // TVF has result columns in ROUTINE_COLUMNS, a proc doesn't.
    public IInOutFunctionBinding InOutBind(SchemaPath schemaName, string functionName, RecordBatch? args, Schema inputSchema)
    {
        // A custom COLLECTOR (pipeline breaker) is tried before a streaming in-out inside the set: the host
        // registered it on the Sink+Source collector operator (kind='collector'), which feeds a NON-gated
        // buffered input stream, so its Collect reading all input before yielding (no sentinels) is safe.
        // Not a custom function ⇒ a discovered `_each`, classified as everywhere else.
        // Not a custom function => this provider's per-row form, `<routine>_each`. THIS CLASS strips the
        // suffix, because THIS CLASS chose it: the host used to resolve the alias and hand us the base name,
        // which is exactly the coupling that made a SQL-Server semantic the host's business.
        var routine = StripEach(functionName);
        var binding = Functions.InOutBind(schemaName, functionName, args, inputSchema)
                      ?? new SqlServerProcEach(this, Flat(schemaName), routine, inputSchema);
        // Resolve the SQL isolation for this in-out call and set it on the binding (if it honors isolation):
        // a SET mssql_isolation_level (pushed to the provider settings store) overrides this catalog's ATTACH
        // isolation_level default; pure-C# / proc bindings ignore it. Replaces the former C++
        // ResolveInOutIsolation + inout_exchange_open's isolation arg (docs/provider-extensibility.md §3).
        if (binding is IInOutIsolation iso)
        {
            var setLevel = ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName, "mssql_isolation_level");
            iso.IsolationLevel = string.IsNullOrEmpty(setLevel) ? _isolationLevel : setLevel;
        }
        return binding;
    }

    // Row-mapped (correlated LATERAL) bind: a provider-AUTHORED lateral function, else a discovered TVF called
    // with a column argument (`FROM t, db.s.tvf(t.a)` — one CROSS APPLY per input chunk). Its isolation follows
    // the in-out rule: a SET mssql_isolation_level overrides the ATTACH isolation_level.
    public ILateralFunctionBinding LateralBind(SchemaPath schemaName, string functionName, RecordBatch? args, Schema inputSchema)
    {
        if (Functions.LateralBind(schemaName, functionName, args, inputSchema) is { } binding)
        {
            return binding;
        }
        if (FunctionOutputColumns(Flat(schemaName), functionName).Count == 0)
        {
            throw new ArgumentException($"fabricator: '{schemaName}.{functionName}' is not a lateral function");
        }
        var setLevel = ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName, "mssql_isolation_level");
        return new SqlServerTvfLateral(this, Flat(schemaName), functionName, inputSchema,
                                       string.IsNullOrEmpty(setLevel) ? _isolationLevel : setLevel);
    }

    // 4h custom aggregate (UDAF): open a session mapping DuckDB's per-group int64 state ids to live C#
    // accumulators (IAggregateFunction). Only provider-authored aggregates exist (SQL Server has no
    // DuckDB-aggregate to discover), so this requires a registered aggregate in the custom function set.
    public IAggregateSession AggOpen(SchemaPath schemaName, string functionName) =>
        // The session impl lives in Fabricator.Bridge (shared with connection-free global aggregates).
        Functions.AggOpen(schemaName, functionName)
        ?? throw new ArgumentException(
            $"fabricator: '{schemaName}.{functionName}' is not a custom aggregate function");

    // (AggregateSession — the id->accumulator UDAF session — now lives in Fabricator.Bridge, shared by
    // catalog-bound aggregates (AggOpen above) and connection-free global aggregates.)

    // Effective SqlCommand.CommandTimeout (seconds; 0 = infinite) for scans / DML / bulk: a SET
    // mssql_command_timeout (provider settings store) wins if set, else this catalog's command_timeout ATTACH
    // option, else 0. Per-round-trip in ADO.NET (aborts a hung round-trip; a long-but-progressing scan is fine).
    // See docs/cancellation.md. Complements the InterruptScope token (Ctrl+C) — this is the non-interactive/hung
    // safety net; the token is user/query cancellation.
    internal int ResolveCommandTimeout()
    {
        var set = ProviderSettingsStore.Instance.GetLong(SqlServerBackend.ProviderName, "mssql_command_timeout");
        long v = set ?? _commandTimeout;
        return v < 0 ? 0 : (int)v;
    }

    // Maps an isolation_level string (ATTACH option / SET mssql_isolation_level) to ADO.NET. Empty =>
    // Unspecified (connection/provider default); a genuinely unknown name throws.
    private static IsolationLevel ParseIsolationLevel(string? level)
    {
        switch ((level ?? string.Empty).Trim().ToLowerInvariant().Replace(" ", string.Empty))
        {
            case "":
                return IsolationLevel.Unspecified;
            case "readuncommitted":
                return IsolationLevel.ReadUncommitted;
            case "readcommitted":
                return IsolationLevel.ReadCommitted;
            case "repeatableread":
                return IsolationLevel.RepeatableRead;
            case "serializable":
                return IsolationLevel.Serializable;
            case "snapshot":
                return IsolationLevel.Snapshot;
            default:
                throw new ArgumentException(
                    $"fabricator: unknown isolation level '{level}' (expected read uncommitted / read committed / " +
                    "repeatable read / serializable / snapshot)");
        }
    }

    // Begin the transaction scope for a table-in-out call: open a dedicated connection and begin one
    // transaction at the requested isolation so all per-chunk queries share one consistent view, committed
    // at the in-out's finish / rolled back on abort. Uses an ADO.NET SqlTransaction (MARS-compatible — a
    // raw BEGIN TRANSACTION can't span batches under the forced MARS). NOTE: independent of any surrounding
    // DuckDB transaction — a per-row stored proc that must participate in DuckDB's BEGIN/COMMIT (write
    // atomicity) will instead reuse the catalog's pinned transaction; that path is added with proc support.
    internal (SqlConnection connection, SqlTransaction transaction) BeginInOutScope(string isolation)
    {
        var connection = OpenConnection();
        connection.Open();
        var level = ParseIsolationLevel(isolation);
        var txn = level == IsolationLevel.Unspecified ? connection.BeginTransaction() : connection.BeginTransaction(level);
        return (connection, txn);
    }

    /// <summary>Ends a <see cref="BeginInOutScope"/>: commit (it read only), then the connection goes back to the
    /// pool AT READ COMMITTED when the scope ran at another level — a level set by <c>BeginTransaction</c> outlives
    /// the transaction and the pool keeps it (see <see cref="SqlServerSnapshotStream"/>).</summary>
    internal void ReleaseInOutScope(SqlConnection? connection, SqlTransaction? transaction)
    {
        bool restore = transaction is not null && LeavesIsolation(transaction.IsolationLevel);
        try
        {
            transaction?.Commit(); // read-only: releases the view
        }
        catch
        {
            // best-effort: a broken connection has nothing left to release
        }
        transaction?.Dispose();
        if (connection is not null)
        {
            if (restore)
            {
                SqlServerSnapshotStream.RestoreReadCommitted(connection);
            }
            connection.Dispose();
        }
    }

    /// <summary>
    /// True when <paramref name="sql"/> may change the session's transaction isolation level, which then travels
    /// with the connection back into the pool and into whatever runs on it next — other statements, other users
    /// of this process (MEASURED 2026-12-16: after <c>fabricator_query(db, 'SET TRANSACTION ISOLATION LEVEL
    /// SERIALIZABLE; SELECT …')</c> every later unrelated query ran at SERIALIZABLE; sp_reset_connection does not
    /// reset the level).
    /// </summary>
    /// <remarks>Only the BATCH text matters: SQL Server itself restores a level set inside a procedure,
    /// <c>sp_executesql</c> or <c>EXEC(…)</c> when that call returns. A false positive (the word in a string or a
    /// comment) costs one reset round trip.</remarks>
    internal static bool MayChangeIsolation(string sql) =>
        sql.Contains("ISOLATION", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a connection that ran at <paramref name="level"/> must be reset before the pool gets it
    /// back. Never on a warehouse engine: SNAPSHOT is the only level there, and a reset statement there would be
    /// one issued in order to swallow its failure (warehouse-support.md §6.5).</summary>
    private bool LeavesIsolation(IsolationLevel level) =>
        level is not (IsolationLevel.Unspecified or IsolationLevel.ReadCommitted) && !Profile.IsWarehouse;

    /// <summary>Marks the transaction <paramref name="txnId"/> as one whose pinned connection may carry another
    /// isolation level when it goes back to the pool (see <see cref="SqlServerTransaction.IsolationMayHaveChanged"/>).
    /// </summary>
    private void MarkIsolationChanged(long txnId)
    {
        if (!Profile.IsWarehouse && _txns.TryGet(txnId) is { } state)
        {
            lock (state)
            {
                state.IsolationMayHaveChanged = true;
            }
        }
    }

    // Drops any DEFAULT constraint bound to a column (no-op if none).
    private static void DropColumnDefault(SqlConnection connection, string schemaName, string tableName, string column)
    {
        using var find = connection.CreateCommand();
        find.CommandText =
            "SELECT dc.name FROM sys.default_constraints dc " +
            "JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id " +
            "WHERE dc.parent_object_id = OBJECT_ID(@obj) AND c.name = @col";
        find.Parameters.AddWithValue("@obj", schemaName + "." + tableName);
        find.Parameters.AddWithValue("@col", column);
        if (find.ExecuteScalar() is string name)
        {
            using var drop = connection.CreateCommand();
            drop.CommandText = $"ALTER TABLE {Quote(schemaName)}.{Quote(tableName)} DROP CONSTRAINT {Quote(name)}";
            drop.ExecuteNonQuery();
        }
    }

    // (DecodeDefaultArg died at ABI v74: the "-" / "b"+base64 encoding existed ONLY because a C string
    //  cannot tell an empty literal from an absent one. The doc's `default` key is a JSON string or JSON
    //  null, which spells both natively — AlterTableSpec.DefaultLiteral is what this decoded to.)

    // Renders a literal DEFAULT, quoting by the column's SQL data type.
    private static string RenderDefaultBySqlType(string dataType, string? value)
    {
        if (value is null)
        {
            return "NULL";
        }
        string dt = dataType.ToLowerInvariant();
        if (dt == "bit")
        {
            return value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                   value.Equals("t", StringComparison.OrdinalIgnoreCase) || value == "1"
                ? "1"
                : "0";
        }
        switch (dt)
        {
            case "tinyint":
            case "smallint":
            case "int":
            case "bigint":
            case "decimal":
            case "numeric":
            case "real":
            case "float":
            case "money":
            case "smallmoney":
                return value; // numeric literal, no quoting
            default:
                return "N'" + value.Replace("'", "''") + "'";
        }
    }

    // Reads a column's current nullability from the catalog (defaults to nullable
    // if the column can't be found, matching SQL Server's ALTER COLUMN default).
    private bool ColumnIsNullable(string schemaName, string tableName, string columnName)
    {
        using var connection = OpenConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS " +
                          "WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t AND COLUMN_NAME = @c";
        cmd.Parameters.AddWithValue("@s", schemaName);
        cmd.Parameters.AddWithValue("@t", tableName);
        cmd.Parameters.AddWithValue("@c", columnName);
        var result = cmd.ExecuteScalar() as string;
        return !string.Equals(result, "NO", StringComparison.OrdinalIgnoreCase);
    }

    // (RequireArg died with the positional arg1/arg2 — AlterTableSpec's Require* accessors name the missing
    //  FIELD of the doc, which is what a malformed request is actually missing. RequireField stays: the
    //  TYPE CHANNEL is a separate Arrow stream, not part of the doc.)
    private static Field RequireField(Field? field, string what) =>
        field ?? throw new ArgumentException($"fabricator: ALTER TABLE missing {what}");

    private static string ObjectLiteral(string schemaName, string tableName) =>
        "N'" + (schemaName + "." + tableName).Replace("'", "''") + "'";

    /// <summary>
    /// The schemas discovery must NOT enumerate — system schemas and the fixed database roles.
    /// </summary>
    /// <remarks>
    /// <para><b>⚠⚠ ONE CONSTANT BECAUSE THE POLICY USED TO BE WRITTEN TWICE AND ONE COPY FORGOT.</b>
    /// <see cref="SchemasSql"/> excluded these from the start; <see cref="TablesSql"/> joined
    /// <c>sys.tables</c>/<c>sys.views</c> to <c>sys.schemas</c> with NO predicate at all, so the two
    /// queries disagreed about what the catalog contains — objects were listed in schemas that were never
    /// discovered.</para>
    /// <para><b>⚠⚠ ON BOX THAT WAS INVISIBLE AND ON FABRIC IT WAS FATAL, which is why it survived.</b>
    /// MEASURED: on SQL Server 2025 the same <c>TablesSql</c> returns <c>dbo</c> and nothing else — a real
    /// SQL Server does not surface its system views through <c>sys.views</c> for a user database — so the
    /// missing predicate changed no answer. On a Fabric Warehouse it returns <c>dbo</c> 53,
    /// <b><c>sys</c> 7</b> and <c>queryinsights</c> 6, and the seven are Fabric's internal Delta plumbing
    /// (<c>managed_delta_tables</c>, <c>managed_delta_table_forks</c>, <c>external_delta_tables</c>, …).
    /// Fabric then REFUSES to describe one of them — <c>Msg 15871 … 'managed_delta_table_forks' is not
    /// supported</c>, reproduced directly with <c>SELECT TOP 0 *</c> — so materializing the catalog threw
    /// and <b>FULL ENUMERATION WAS BROKEN</b>: <c>duckdb_tables()</c>, <c>information_schema.tables</c>,
    /// a cache refresh, and therefore every dbt run, which introspects before it builds.</para>
    /// <para><b>⚠ THE FIX IS TO NOT ASK, NOT TO SWALLOW THE ANSWER.</b> A <c>try</c>/<c>catch</c> around
    /// the per-table schema fetch is the obvious shape and it is the one this codebase forbids: on a
    /// warehouse engine a statement that fails INSIDE an explicit transaction aborts the whole transaction
    /// (warehouse-support.md §6.5 — the dbt <c>15225</c> defect came from exactly that), so swallowing the
    /// error would leave a poisoned transaction and surface somewhere unrelated. Filtering keeps the
    /// statement from being issued at all.</para>
    /// <para>⚠ <c>queryinsights</c> is deliberately KEPT. It is Fabric's documented query-history surface,
    /// not internal plumbing, and a user may legitimately read it; it is not in this list because it is not
    /// a system schema in the sense the list means.</para>
    /// </remarks>
    private const string ExcludedSchemas =
        "'sys','INFORMATION_SCHEMA','guest','db_owner','db_accessadmin'," +
        "'db_securityadmin','db_ddladmin','db_backupoperator','db_datareader','db_datawriter'," +
        "'db_denydatareader','db_denydatawriter'";

    // User schemas only (exclude system / fixed database roles).
    private const string SchemasSql =
        "SELECT s.name FROM sys.schemas s " +
        "WHERE s.name NOT IN (" + ExcludedSchemas + ") ORDER BY s.name";

    // Base tables and views across all schemas, with a uniform (schema, table, type) shape.
    // ⚠ The schema predicate is the SAME one SchemasSql uses, and it must stay that way: an object in a
    // schema discovery never returns is an entry nothing can resolve, and on Fabric one of them cannot even
    // be described. See ExcludedSchemas.
    private const string TablesSql =
        "SELECT s.name AS schema_name, t.name AS table_name, 'BASE TABLE' AS table_type " +
        "FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id " +
        "WHERE s.name NOT IN (" + ExcludedSchemas + ") " +
        "UNION ALL " +
        "SELECT s.name, v.name, 'VIEW' " +
        "FROM sys.views v JOIN sys.schemas s ON v.schema_id = s.schema_id " +
        "WHERE s.name NOT IN (" + ExcludedSchemas + ") " +
        "ORDER BY 1, 2";

    // Row-identity columns in key order: the primary key if present, else the
    // unique index with the fewest columns (tie-break by index_id).
    private static string RowIdSql(string schema, string table, ServerProfile profile)
    {
        string objectLiteral = "N'" + (schema + "." + table).Replace("'", "''") + "'";
        // The rowid = the PK, else the smallest unique index (fewest columns), by key ordinal.
        string keyIndexQuery =
               "SELECT c.name FROM sys.indexes i " +
               "JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id " +
               "JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id " +
               "WHERE i.object_id = OBJECT_ID(" + objectLiteral + ") AND i.index_id = (" +
               "  SELECT TOP 1 i2.index_id FROM sys.indexes i2 " +
               "  JOIN sys.index_columns ic2 ON ic2.object_id = i2.object_id AND ic2.index_id = i2.index_id " +
               "  WHERE i2.object_id = OBJECT_ID(" + objectLiteral + ") AND (i2.is_primary_key = 1 OR i2.is_unique = 1) " +
               "  GROUP BY i2.index_id, i2.is_primary_key " +
               "  ORDER BY i2.is_primary_key DESC, COUNT(*) ASC, i2.index_id ASC) " +
               "ORDER BY ic.key_ordinal";

        // An IDENTITY column is a fine single-column rowid too (engine-generated, effectively unique), so it lets
        // UPDATE/DELETE work on a table with no PK/UNIQUE at all. Precedence differs by engine:
        //  - Fabric Warehouse / Synapse: PK/UNIQUE are NON-ENFORCED hints (weak uniqueness), so the IDENTITY column
        //    is the BETTER rowid — prefer it, fall back to the PK/unique index.
        //  - Box / Azure SQL: enforced PKs are the intended key — prefer PK/unique, fall back to an IDENTITY column
        //    only when the table has no key constraint.
        string identityQuery = "SELECT c.name FROM sys.columns c WHERE c.object_id = OBJECT_ID(" + objectLiteral +
                               ") AND c.is_identity = 1";
        string identityExists = "EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(" + objectLiteral +
                                ") AND is_identity = 1)";
        string keyExists = "EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(" + objectLiteral +
                           ") AND (is_primary_key = 1 OR is_unique = 1))";
        return profile.IsWarehouse
            ? "IF " + identityExists + " " + identityQuery + " ELSE " + keyIndexQuery
            : "IF " + keyExists + " " + keyIndexQuery + " ELSE " + identityQuery;
    }

    // IDENTITY column names of an existing table (case-insensitive set).
    /// <summary>The target's IDENTITY columns; its <c>uniqueidentifier</c> columns go into
    /// <paramref name="guidColumns"/> in the same round trip (system_type_id 36).</summary>
    private static HashSet<string> GetIdentityColumns(SqlConnection connection, SqlTransaction? transaction,
                                                      string schemaName, string tableName,
                                                      HashSet<string>? guidColumns = null)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT c.name, c.is_identity FROM sys.columns c WHERE c.object_id = OBJECT_ID(@obj) "
                          + "AND (c.is_identity = 1 OR c.system_type_id = 36)";
        cmd.Parameters.AddWithValue("@obj", schemaName + "." + tableName);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetBoolean(1))
            {
                result.Add(reader.GetString(0));
            }
            else
            {
                guidColumns?.Add(reader.GetString(0));
            }
        }
        return result;
    }

    internal static string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    private static string BuildCreateTable(string qualified, Schema schema, ServerProfile profile) =>
        BuildCreateTable(qualified, schema, profile, null, null, null, null, null, false);

    // IDENTITY column clause. Fabric Warehouse supports only bare BIGINT IDENTITY (no seed/increment); box /
    // Azure SQL take IDENTITY(1,1). Identity columns are always BIGINT here (Fabric requires it) and implicitly
    // NOT NULL, and can carry no DEFAULT.
    /// <summary>The reserved name of the hidden row-id column (see the hidden_rowid ATTACH option). A column with
    /// this name is left out of every table schema reported to DuckDB, whether or not the option is set, so a
    /// catalog attached without it still sees the same columns. Its rowid then resolves to no visible column,
    /// which the host treats as a VIRTUAL BIGINT rowid.</summary>
    internal const string HiddenRowIdColumn = "__fabricator_rowid";

    private static string IdentityClause(ServerProfile profile) =>
        profile.IsWarehouse ? " BIGINT IDENTITY" : " BIGINT IDENTITY(1,1)";

    private static string BuildCreateTable(string qualified, Schema schema, ServerProfile profile, string? primaryKey,
                                           string? uniques, string? defaults,
                                           IReadOnlyList<string>? clusterColumns = null,
                                           IReadOnlyList<string>? identityColumns = null, bool addIdentity = false,
                                           SqlServerWithOptions? with = null, bool hiddenRowId = false,
                                           ResolvedTemporal? temporal = null)
    {
        var defaultMap = ParseDefaults(defaults);
        // Columns in a PRIMARY KEY / UNIQUE constraint. A text or binary column there cannot be MAX (1919: "of a
        // type that is invalid for use as a key column"), and MAX is what VARCHAR / BLOB map to unless a length
        // is in force, so such a column gets a bounded type instead (KeyColumnSqlType).
        var keyColumns = new HashSet<int>(ParseIndexGroup(primaryKey));
        foreach (var group in ParseIndexGroups(uniques))
        {
            keyColumns.UnionWith(group);
        }
        // Columns marked IDENTITY (a DuckDB GENERATED-column marker), matched by name (case-insensitive).
        var identitySet = identityColumns is { Count: > 0 }
            ? new HashSet<string>(identityColumns, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existingNames = new HashSet<string>(schema.FieldsList.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        // add_identity auto surrogate key: only when the option is on, no column was explicitly marked IDENTITY,
        // and no column already carries the target name (<table>_id). Skipped otherwise ("ignored if present").
        string autoIdentityName = TableNameFromQualified(qualified) + "_id";
        bool autoIdentity = addIdentity && identitySet.Count == 0 && !existingNames.Contains(autoIdentityName);
        // hidden_rowid: only for a table that would otherwise have no row identity at all. The caller has already
        // ruled out PRIMARY KEY / UNIQUE (on a warehouse they arrive as separate ALTERs, not as arguments here).
        bool hiddenIdentity = hiddenRowId && identitySet.Count == 0 && !autoIdentity
                              && !existingNames.Contains(HiddenRowIdColumn);

        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ").Append(qualified).Append(" (");
        for (int i = 0; i < schema.FieldsList.Count; i++)
        {
            var field = schema.FieldsList[i];
            if (i > 0)
            {
                sb.Append(", ");
            }
            if (identitySet.Contains(field.Name))
            {
                // A marked IDENTITY column: BIGINT IDENTITY (no NULL/DEFAULT — identity is NOT NULL, engine-assigned).
                sb.Append(Quote(field.Name)).Append(IdentityClause(profile));
                continue;
            }
            sb.Append(Quote(field.Name)).Append(' ')
              .Append(keyColumns.Contains(i)
                  ? KeyColumnSqlType(field, profile, with)
                  : MapArrowFieldToSqlType(field, profile, with?.TextType, with?.VarcharLength))
              .Append(field.IsNullable ? " NULL" : " NOT NULL");
            if (defaultMap.TryGetValue(i, out var defaultValue))
            {
                sb.Append(" DEFAULT ").Append(RenderDefault(field.DataType, defaultValue));
            }
        }
        // add_identity: append the auto surrogate-key column (engine-generated; absent from the source data, so
        // SqlBulkCopy's name-based mapping simply skips it on INSERT/CTAS).
        if (autoIdentity)
        {
            sb.Append(", ").Append(Quote(autoIdentityName)).Append(IdentityClause(profile));
        }
        if (hiddenIdentity)
        {
            sb.Append(", ").Append(Quote(HiddenRowIdColumn)).Append(IdentityClause(profile));
        }
        // System versioning: the two period columns, HIDDEN so DuckDB sees the declared columns only (SELECT *
        // leaves them out, and an INSERT naming every column does not name them). datetime2(7) is SQL Server's
        // own precision for them.
        if (temporal is not null)
        {
            sb.Append(", ").Append(Quote(temporal.PeriodStart))
              .Append(" DATETIME2 GENERATED ALWAYS AS ROW START HIDDEN NOT NULL")
              .Append(", ").Append(Quote(temporal.PeriodEnd))
              .Append(" DATETIME2 GENERATED ALWAYS AS ROW END HIDDEN NOT NULL")
              .Append(", PERIOD FOR SYSTEM_TIME (").Append(Quote(temporal.PeriodStart)).Append(", ")
              .Append(Quote(temporal.PeriodEnd)).Append(')');
        }
        // Clustered columnstore (mssql_default_table_type='clustered columnstore'). Box / Azure SQL only:
        // emit an inline INDEX … CLUSTERED COLUMNSTORE so the table is columnstore. Fabric/Synapse tables
        // are columnstore implicitly and reject an inline INDEX, so it is a no-op there (IsWarehouse gate).
        // When the clustered index IS the columnstore, PK/UNIQUE must be NONCLUSTERED.
        // The per-table WITH (table_type=...) outranks the session default. An explicit HEAP/ROWSTORE is
        // therefore a real OPT-OUT, not merely "unset" — which is the whole point of having it per table when
        // the session default is columnstore.
        bool cci = TableIsColumnstore(profile, with);
        if (cci)
        {
            sb.Append(", INDEX ").Append(Quote(ColumnstoreIndexName(qualified))).Append(" CLUSTERED COLUMNSTORE");
        }
        // The hidden row id is what every rowid UPDATE/DELETE looks rows up by, so it gets a unique index: on a
        // heap each lookup is a full scan (measured, 200k rows: UPDATE of 2000 rows 115 s -> 1.8 s, DELETE of 5000
        // 6.7 s -> 0.46 s). Clustered — the values only grow, so inserts append — unless the columnstore is the
        // clustered index. Not on a warehouse, which has no indexes. RowIdSql finds it as the smallest unique
        // index, i.e. the same column it resolved before.
        if (hiddenIdentity && !profile.IsWarehouse)
        {
            sb.Append(", INDEX ").Append(Quote("ix" + HiddenRowIdColumn)).Append(" UNIQUE")
              .Append(cci ? " NONCLUSTERED" : " CLUSTERED").Append(" (").Append(Quote(HiddenRowIdColumn)).Append(')');
        }
        string keyKind = cci ? " NONCLUSTERED" : "";
        var pk = ParseIndexGroup(primaryKey);
        if (pk.Count > 0)
        {
            sb.Append(", PRIMARY KEY").Append(keyKind).Append(" (").Append(ColumnList(schema, pk)).Append(')');
        }
        foreach (var group in ParseIndexGroups(uniques))
        {
            sb.Append(", UNIQUE").Append(keyKind).Append(" (").Append(ColumnList(schema, group)).Append(')');
        }
        sb.Append(')');
        if (temporal is not null)
        {
            sb.Append(" WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = ").Append(temporal.HistoryQualified);
            if (temporal.Retention is not null)
            {
                sb.Append(", HISTORY_RETENTION_PERIOD = ").Append(temporal.Retention);
            }
            sb.Append("))");
        }

        // Fabric Warehouse / Synapse data-layout clustering: CREATE TABLE x (...) WITH (CLUSTER BY (c1, c2)).
        // Columns come from a native SORTED BY clause (clusterColumns), else the mssql_cluster_by setting.
        // Box SQL Server has no such syntax, so it is emitted ONLY on a warehouse profile (ignored otherwise).
        var cluster = ResolveClusterColumns(clusterColumns);
        if (profile.IsWarehouse && cluster.Count > 0)
        {
            sb.Append(" WITH (CLUSTER BY (");
            for (int i = 0; i < cluster.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }
                sb.Append(Quote(cluster[i]));
            }
            sb.Append("))");
        }
        return sb.ToString();
    }

    /// <summary>Whether a table created with <paramref name="with"/> is a clustered columnstore table: the
    /// per-table <c>table_type</c>, else <c>mssql_default_table_type</c>. Never on a warehouse engine (its tables
    /// are columnstore implicitly and take no index clause).</summary>
    private static bool TableIsColumnstore(ServerProfile profile, SqlServerWithOptions? with)
        => !profile.IsWarehouse
           && IsClusteredColumnstore(with?.TableType
                  ?? ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName,
                                                              "mssql_default_table_type"));

    /// <summary>The longest text a key column gets when no length is in force: 450 characters, i.e. 900 bytes
    /// as NVARCHAR, SQL Server's limit for a clustered index key.</summary>
    private const int KeyTextLength = 450;

    /// <summary>The SQL type of a column in a PRIMARY KEY / UNIQUE constraint: the ordinary mapping, except that
    /// a text or binary column whose mapping would be MAX gets a bounded length, because SQL Server refuses a MAX
    /// column as an index key (1919). An explicit length (<c>varchar_length</c>, the session default) or an
    /// explicit text type is kept as it is: the caller chose it. A longer value then fails at the insert (SQL
    /// Server never truncates silently).</summary>
    private static string KeyColumnSqlType(Field field, ServerProfile profile, SqlServerWithOptions? with)
    {
        string mapped = MapArrowFieldToSqlType(field, profile, with?.TextType, with?.VarcharLength);
        bool explicitTextType = !string.IsNullOrWhiteSpace(
            with?.TextType ?? ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName,
                                                                       "mssql_ctas_text_type"));
        if (!mapped.EndsWith("(MAX)", StringComparison.OrdinalIgnoreCase)
            || (explicitTextType && field.DataType.TypeId != ArrowTypeId.Binary))
        {
            return mapped;
        }
        int bound = field.DataType.TypeId == ArrowTypeId.Binary ? 2 * KeyTextLength : KeyTextLength;
        return mapped.Substring(0, mapped.Length - "(MAX)".Length) + "(" + bound + ")";
    }

    /// <summary>A system-versioned table as it will be created: the history table resolved and quoted, its
    /// storage form decided.</summary>
    private sealed record ResolvedTemporal(string HistoryQualified, string HistoryLiteral, string HistoryName,
                                           bool HistoryColumnstore, string? Retention, string PeriodStart,
                                           string PeriodEnd);

    /// <summary>Checks a <c>WITH (system_versioning = true)</c> against the table it is for, before any statement
    /// is issued, and resolves the history table: <c>&lt;schema&gt;.&lt;table&gt;_history</c> unless
    /// <c>history_table</c> names one. A table of that name that already exists becomes the history if its columns
    /// fit (SQL Server's own rule, checked by SQL Server).</summary>
    private ResolvedTemporal? ResolveTemporal(SqlServerWithOptions? with, string schemaName, string tableName,
                                              Schema columns, bool hasPrimaryKey, bool isCtas)
    {
        if (with?.Temporal is not { } spec)
        {
            return null;
        }
        if (Profile.IsWarehouse)
        {
            throw new NotSupportedException(
                "WITH system_versioning: a warehouse engine (Fabric Warehouse, Synapse) has no system-versioned "
                + "tables; it keeps time travel itself (FROM t AT (TIMESTAMP => ...)).");
        }
        if (isCtas)
        {
            throw new NotSupportedException(
                "WITH system_versioning: SQL Server needs a PRIMARY KEY on a system-versioned table, and CREATE "
                + "TABLE ... AS cannot declare one. Declare the table with its key, CREATE TABLE t (..., PRIMARY "
                + "KEY (...)) WITH (system_versioning = true), then INSERT INTO t SELECT ....");
        }
        if (!hasPrimaryKey)
        {
            throw new NotSupportedException(
                "WITH system_versioning: SQL Server needs a PRIMARY KEY on a system-versioned table; declare one.");
        }
        foreach (var name in new[] { spec.PeriodStart, spec.PeriodEnd })
        {
            if (columns.FieldsList.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new NotSupportedException(
                    $"WITH system_versioning: the table already has a column '{name}', which is the name of a "
                    + "period column; name the period columns with period_columns = 'start, end'.");
            }
        }
        string historySchema = spec.HistorySchema ?? schemaName;
        string historyName = spec.HistoryTable ?? tableName + "_history";
        if (string.Equals(historySchema, schemaName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(historyName, tableName, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("WITH history_table: the history table cannot be the table itself.");
        }
        string historyQualified = Quote(historySchema) + "." + Quote(historyName);
        return new ResolvedTemporal(historyQualified, QuotedObjectLiteral(historySchema, historyName), historyName,
                                    spec.HistoryColumnstore ?? TableIsColumnstore(Profile, with), spec.Retention,
                                    spec.PeriodStart, spec.PeriodEnd);
    }

    /// <summary><c>N'[schema].[table]'</c>: an object name for OBJECT_ID that survives dots and quotes in the
    /// names (<see cref="ObjectLiteral"/> joins the bare names).</summary>
    private static string QuotedObjectLiteral(string schemaName, string tableName)
        => "N'" + (Quote(schemaName) + "." + Quote(tableName)).Replace("'", "''") + "'";

    /// <summary>The batch that creates a system-versioned table: the CREATE, then (for a columnstore history)
    /// the history's clustered index made a clustered columnstore index. SQL Server always creates the history
    /// table with a clustered ROWSTORE index, also for a columnstore table (measured), and converting it while it
    /// is empty costs nothing. One transaction of its own unless the caller's is open (<c>@@TRANCOUNT</c>), so a
    /// failed conversion leaves no table behind. <paramref name="ifNotExistsLiteral"/> non-null = CREATE TABLE IF
    /// NOT EXISTS.</summary>
    private static string TemporalCreateBatch(string? ifNotExistsLiteral, string create, ResolvedTemporal t)
    {
        var sb = new StringBuilder();
        if (ifNotExistsLiteral is not null)
        {
            sb.Append("IF OBJECT_ID(").Append(ifNotExistsLiteral).Append(", 'U') IS NULL ");
        }
        sb.Append("BEGIN DECLARE @fx_own bit = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END; ")
          .Append("DECLARE @fx_hnew bit = CASE WHEN OBJECT_ID(").Append(t.HistoryLiteral)
          .Append(", 'U') IS NULL THEN 1 ELSE 0 END; ")
          .Append("IF @fx_own = 1 BEGIN TRANSACTION; BEGIN TRY ")
          .Append(create).Append("; ");
        if (t.HistoryColumnstore)
        {
            // Inside an N'' literal the quoted names need their quotes doubled.
            string hist = t.HistoryQualified.Replace("'", "''");
            string newIndex = Quote("ix_" + t.HistoryName).Replace("'", "''");
            sb.Append("DECLARE @fx_h int = OBJECT_ID(").Append(t.HistoryLiteral).Append(", 'U'); ")
              .Append("DECLARE @fx_ix sysname = (SELECT name FROM sys.indexes WHERE object_id = @fx_h AND index_id = 1); ")
              .Append("DECLARE @fx_sql nvarchar(max) = CASE ")
              .Append("WHEN @fx_ix IS NULL THEN N'CREATE CLUSTERED COLUMNSTORE INDEX ").Append(newIndex)
              .Append(" ON ").Append(hist).Append("' ")
              .Append("WHEN EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @fx_h AND index_id = 1 AND type = 5) THEN NULL ")
              .Append("ELSE N'CREATE CLUSTERED COLUMNSTORE INDEX ' + QUOTENAME(@fx_ix) + N' ON ").Append(hist)
              .Append(" WITH (DROP_EXISTING = ON)' END; ")
              .Append("IF @fx_sql IS NOT NULL EXEC (@fx_sql); ");
        }
        // A history table this CREATE made (not one history_table named that already existed) is marked, and only
        // a marked one goes with its table on DROP (DropTableBatch). Inside the transaction, so a ROLLBACK takes the
        // mark with the table.
        sb.Append("IF @fx_hnew = 1 BEGIN DECLARE @fx_hid int = OBJECT_ID(").Append(t.HistoryLiteral).Append(", 'U'); ")
          .Append("DECLARE @fx_hs sysname = OBJECT_SCHEMA_NAME(@fx_hid), @fx_hn sysname = OBJECT_NAME(@fx_hid); ")
          .Append("EXEC sys.sp_addextendedproperty @name = N'").Append(CreatedHistoryProperty).Append("', ")
          .Append("@value = N'created by fabricator as the history of its table; dropped with it', ")
          .Append("@level0type = N'SCHEMA', @level0name = @fx_hs, @level1type = N'TABLE', @level1name = @fx_hn; END ");
        sb.Append("IF @fx_own = 1 COMMIT TRANSACTION; END TRY BEGIN CATCH ")
          .Append("IF @fx_own = 1 AND @@TRANCOUNT > 0 ROLLBACK TRANSACTION; THROW; END CATCH END");
        return sb.ToString();
    }

    /// <summary>The extended property that marks a history table fabricator created (see <see cref="TemporalCreateBatch"/>).</summary>
    private const string CreatedHistoryProperty = "fabricator_created_history";

    /// <summary>Logs that a DROP kept the history table of a system-versioned table (<see cref="DropTableBatch"/>
    /// answers with its name then).</summary>
    private void WarnHistoryKept(string schemaName, string tableName, object? kept)
    {
        if (kept is string history)
        {
            Log.LogWarning(
                "DROP TABLE {Schema}.{Table}: its history table {History} was not created by fabricator, so it is kept "
                + "(as SQL Server keeps it): it now is an ordinary table. Drop it with fabricator_exec when it is no "
                + "longer needed.", schemaName, tableName, history);
        }
    }

    /// <summary>The DROP for a table. SQL Server refuses DROP TABLE on a system-versioned table (13552), so such a
    /// table is first switched to an ordinary one. Its history table goes with it only when fabricator created it
    /// (the <see cref="CreatedHistoryProperty"/> mark): a history table of a temporal table created otherwise is
    /// kept, as SQL Server keeps it, and the batch answers with its name (<see cref="WarnHistoryKept"/>). Before
    /// 2026-12-28 every history table was dropped, also one a DBA had set up for audit (MEASURED on 0.2.28: a
    /// T-SQL temporal table's history and its rows were gone; a dbt table model whose target is such a table drops
    /// its backup on every run). One transaction of its own unless the caller's is open. On a warehouse engine the
    /// plain DROP, unchanged (it has no temporal tables, and a probe it refuses would abort the transaction).</summary>
    private string DropTableBatch(string schemaName, string tableName, bool ifExists)
    {
        string qualified = Quote(schemaName) + "." + Quote(tableName);
        string plain = (ifExists ? "DROP TABLE IF EXISTS " : "DROP TABLE ") + qualified;
        if (Profile.IsWarehouse)
        {
            return plain;
        }
        return "DECLARE @fx_t int = OBJECT_ID(" + QuotedObjectLiteral(schemaName, tableName) + ", 'U'); "
             + "IF @fx_t IS NOT NULL AND OBJECTPROPERTY(@fx_t, 'TableTemporalType') = 2 BEGIN "
             + "DECLARE @fx_h int = (SELECT history_table_id FROM sys.tables WHERE object_id = @fx_t); "
             + "DECLARE @fx_hist nvarchar(600) = QUOTENAME(OBJECT_SCHEMA_NAME(@fx_h)) + N'.' + QUOTENAME(OBJECT_NAME(@fx_h)); "
             + "DECLARE @fx_ours bit = CASE WHEN EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 "
             + "AND major_id = @fx_h AND minor_id = 0 AND name = N'" + CreatedHistoryProperty + "') THEN 1 ELSE 0 END; "
             + "DECLARE @fx_own bit = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END; "
             + "IF @fx_own = 1 BEGIN TRANSACTION; BEGIN TRY "
             + "ALTER TABLE " + qualified + " SET (SYSTEM_VERSIONING = OFF); "
             + "DROP TABLE " + qualified + "; "
             + "IF @fx_ours = 1 BEGIN DECLARE @fx_sql nvarchar(max) = N'DROP TABLE ' + @fx_hist; EXEC (@fx_sql); END "
             + "IF @fx_own = 1 COMMIT TRANSACTION; END TRY BEGIN CATCH "
             + "IF @fx_own = 1 AND @@TRANCOUNT > 0 ROLLBACK TRANSACTION; THROW; END CATCH "
             + "IF @fx_ours = 0 SELECT @fx_hist AS kept_history; END "
             + "ELSE " + plain + ";";
    }

    // The effective CLUSTER BY columns: a native SORTED BY clause wins; otherwise the mssql_cluster_by session
    // setting (comma-separated column names). Empty when neither is set.
    private static IReadOnlyList<string> ResolveClusterColumns(IReadOnlyList<string>? sortColumns)
    {
        if (sortColumns is { Count: > 0 })
        {
            return sortColumns;
        }
        var setting = ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName, "mssql_cluster_by");
        if (string.IsNullOrWhiteSpace(setting))
        {
            return System.Array.Empty<string>();
        }
        var list = new List<string>();
        foreach (var part in setting.Split(','))
        {
            var t = part.Trim().Trim('[', ']', '(', ')');
            if (t.Length > 0)
            {
                list.Add(t);
            }
        }
        return list;
    }

    // mssql_default_table_type values that select a clustered columnstore table (case/underscore tolerant).
    private static bool IsClusteredColumnstore(string? tableType)
    {
        var t = (tableType ?? string.Empty).Trim().ToLowerInvariant().Replace("_", " ");
        return t is "clustered columnstore" or "columnstore" or "cci";
    }

    // The table identifier out of a quoted "[schema].[table]" (last bracketed segment).
    private static string TableNameFromQualified(string qualified)
    {
        int close = qualified.LastIndexOf(']');
        int open = qualified.LastIndexOf('[', close < 0 ? qualified.Length - 1 : close);
        return (open >= 0 && close > open) ? qualified.Substring(open + 1, close - open - 1) : qualified;
    }

    // Clustered-columnstore index name, schema-qualified for database-wide uniqueness: cc_<schema>_<table>
    // (from the quoted "[schema].[table]"). Falls back to cc_<table> if the schema can't be parsed.
    private static string ColumnstoreIndexName(string qualified)
    {
        int e1 = qualified.IndexOf(']');
        int s1 = qualified.IndexOf('[');
        int s2 = e1 >= 0 ? qualified.IndexOf('[', e1 + 1) : -1;
        int e2 = qualified.LastIndexOf(']');
        if (s1 >= 0 && e1 > s1 && s2 > e1 && e2 > s2)
        {
            string schema = qualified.Substring(s1 + 1, e1 - s1 - 1);
            string table = qualified.Substring(s2 + 1, e2 - s2 - 1);
            return $"cc_{schema}_{table}";
        }
        return "cc_" + TableNameFromQualified(qualified);
    }

    private static string ColumnList(Schema schema, List<int> indices) =>
        string.Join(", ", indices.Select(i => Quote(schema.FieldsList[i].Name)));

    // "0,1" -> [0,1]; null/empty -> [].
    private static List<int> ParseIndexGroup(string? group) =>
        string.IsNullOrEmpty(group)
            ? new List<int>()
            : group.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();

    // "2;3,4" -> [[2],[3,4]]; null/empty -> [].
    private static List<List<int>> ParseIndexGroups(string? groups) =>
        string.IsNullOrEmpty(groups)
            ? new List<List<int>>()
            : groups.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(ParseIndexGroup).ToList();

    // "0 aGVsbG8= 2 -" -> {0:"hello", 2:null}. Payload is base64(value-text), or
    // "-" for DEFAULT NULL. Key present => the column has a default.
    private static Dictionary<int, string?> ParseDefaults(string? spec)
    {
        var map = new Dictionary<int, string?>();
        if (string.IsNullOrEmpty(spec))
        {
            return map;
        }
        var tokens = spec.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < tokens.Length; i += 2)
        {
            int index = int.Parse(tokens[i]);
            string payload = tokens[i + 1];
            map[index] = payload == "-"
                ? null
                : System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        }
        return map;
    }

    // Renders a literal DEFAULT for a column, quoting by Arrow type.
    private static string RenderDefault(IArrowType type, string? value)
    {
        if (value is null)
        {
            return "NULL";
        }
        switch (type.TypeId)
        {
            case ArrowTypeId.Boolean:
                return value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                       value.Equals("t", StringComparison.OrdinalIgnoreCase) || value == "1"
                    ? "1"
                    : "0";
            case ArrowTypeId.Int8:
            case ArrowTypeId.UInt8:
            case ArrowTypeId.Int16:
            case ArrowTypeId.UInt16:
            case ArrowTypeId.Int32:
            case ArrowTypeId.UInt32:
            case ArrowTypeId.Int64:
            case ArrowTypeId.UInt64:
            case ArrowTypeId.Float:
            case ArrowTypeId.Double:
            case ArrowTypeId.Decimal128:
                return value; // numeric literal, no quoting
            default:
                return "N'" + value.Replace("'", "''") + "'";
        }
    }

    // Arrow type -> SQL Server column type, adapted to the connected engine's ServerProfile:
    //  - text: VARCHAR under a UTF-8 collation (holds full Unicode, lossless; the only option on Fabric),
    //    else NVARCHAR where it exists, else VARCHAR; an explicit mssql_ctas_text_type override still wins.
    //  - datetime2/time fractional scale: 7 (box) vs 6 (Fabric).
    //  - timestamptz: DATETIMEOFFSET where it exists, else UTC DATETIME2 (Fabric has no DATETIMEOFFSET).
    // Box SQL Server (HasNVarchar, HasDatetimeOffset, scale 7) reproduces the previous fixed mapping exactly.
    /// <param name="textTypeOverride">The statement's <c>WITH (text_type=…)</c>, if any. Null keeps the old
    /// behaviour exactly — read <c>mssql_ctas_text_type</c> from the session store.</param>
    /// <param name="varcharLengthOverride">The statement's <c>WITH (varchar_length=…)</c>, if any. Null keeps
    /// reading <c>mssql_default_varchar_length</c>.</param>
    /// <remarks>⚠ Both are OPTIONAL and default to the session settings ON PURPOSE: this mapper serves the
    /// ALTER paths too, and an ALTER carries no <c>WITH</c>. Only the CREATE path passes them.</remarks>
    /// <summary>
    /// <see cref="MapArrowToSqlType"/> for a whole field, so an extension type carried in the field metadata
    /// is seen: a DuckDB VARIANT becomes <c>sql_variant</c>, whose values are written exactly or refused one by
    /// one (VariantClrValue — an object or array, an over-long string, a timestamp datetime would round).
    /// Fabric Warehouse and Synapse have no sql_variant.
    /// </summary>
    private static string MapArrowFieldToSqlType(Field field, ServerProfile profile,
                                                 string? textTypeOverride = null,
                                                 long? varcharLengthOverride = null)
    {
        if (VariantMarker.IsVariantArrowField(field))
        {
            if (profile.IsWarehouse)
            {
                throw new NotSupportedException(
                    $"Column '{field.Name}' is a DuckDB VARIANT, and this engine has no sql_variant "
                    + "(cast it to JSON first, e.g. v::JSON).");
            }
            return "SQL_VARIANT";
        }
        return MapArrowToSqlType(field.DataType, profile, textTypeOverride, varcharLengthOverride);
    }

    private static string MapArrowToSqlType(IArrowType type, ServerProfile profile,
                                            string? textTypeOverride = null,
                                            long? varcharLengthOverride = null)
    {
        int scale = profile.MaxDateTime2Scale;
        switch (type.TypeId)
        {
            case ArrowTypeId.Boolean: return "BIT";
            case ArrowTypeId.Int8: return "SMALLINT"; // signed; SQL TINYINT is unsigned
            case ArrowTypeId.UInt8: return "TINYINT";
            case ArrowTypeId.Int16: return "SMALLINT";
            case ArrowTypeId.UInt16: return "INT";
            case ArrowTypeId.Int32: return "INT";
            case ArrowTypeId.UInt32: return "BIGINT";
            case ArrowTypeId.Int64: return "BIGINT";
            case ArrowTypeId.UInt64: return "DECIMAL(20,0)";
            case ArrowTypeId.Float: return "REAL";
            case ArrowTypeId.Double: return "FLOAT";
            case ArrowTypeId.Decimal128:
            {
                var d = (Decimal128Type)type;
                return $"DECIMAL({d.Precision},{d.Scale})";
            }
            case ArrowTypeId.Date32:
            case ArrowTypeId.Date64:
                return "DATE";
            case ArrowTypeId.Time32:
            case ArrowTypeId.Time64:
                return $"TIME({scale})";
            case ArrowTypeId.Timestamp:
                return ((TimestampType)type).Timezone != null && profile.HasDatetimeOffset
                    ? $"DATETIMEOFFSET({scale})"
                    : $"DATETIME2({scale})";
            case ArrowTypeId.Binary:
                return "VARBINARY(MAX)";
            case ArrowTypeId.String:
            default:
                // mssql_ctas_text_type: explicit whole-type override wins. Read from the provider settings
                // store (see docs/settings-architecture.md) — no per-method ABI param. Now also applies to
                // CTAS/COPY (the bulk-create path shares this mapper), not just explicit CREATE TABLE.
                // The per-statement WITH (text_type=...) outranks the session setting, on the same reasoning
                // as the Delta write tuning: the more specific layer wins, and a stray SET must not silently
                // override what a statement asked for by name.
                var textType = textTypeOverride
                    ?? ProviderSettingsStore.Instance.GetString(SqlServerBackend.ProviderName, "mssql_ctas_text_type");
                if (!string.IsNullOrWhiteSpace(textType))
                {
                    return textType!;
                }
                // VARCHAR-vs-NVARCHAR is driven by the COLLATION, not the edition (the §4 principled rule):
                // a UTF-8 collation makes VARCHAR hold full Unicode, so DuckDB's UTF-8 strings round-trip
                // losslessly as VARCHAR (and it's the only option on Fabric). A non-UTF-8 collation makes
                // VARCHAR a legacy single-byte codepage, so Unicode strings MUST go to NVARCHAR where it
                // exists; if NVARCHAR is also unavailable, VARCHAR is the only choice. This also correctly
                // handles a box SQL Server DB that opted into a UTF-8 collation (VARCHAR, not NVARCHAR).
                string baseType = profile.IsUtf8Collation ? "VARCHAR"
                                : profile.HasNVarchar ? "NVARCHAR"
                                : "VARCHAR";
                // mssql_default_varchar_length bounds every text column (unset => MAX). Read straight from
                // the provider settings store (see docs/settings-architecture.md) — no per-method ABI param.
                long? len = varcharLengthOverride
                    ?? ProviderSettingsStore.Instance.GetLong(SqlServerBackend.ProviderName, "mssql_default_varchar_length");
                return len is long n && n > 0 ? $"{baseType}({n})" : $"{baseType}(MAX)";
        }
    }

    public void Dispose()
    {
        // Roll back and release any still-open transactions (e.g. on DETACH mid-txn). Drain unregisters
        // first, so a concurrent EndTransaction cannot complete the same instance twice.
        foreach (var txn in _txns.Drain())
        {
            try
            {
                txn.Complete(commit: false);
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }
}
