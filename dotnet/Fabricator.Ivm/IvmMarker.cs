// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using Fabricator.Bridge;

namespace Fabricator.Ivm;

/// <summary>
/// Where a target keeps its committed run id (<c>target :=</c>), so ivm_delta reads it itself instead of being
/// given <c>committed_run</c>. The function only READS it, from committed state; WRITING it with a compare-and-set
/// belongs to the caller's transaction, beside the merge (docs/ivm/09-table-function.md §2).
/// </summary>
/// <remarks>
/// <para><b>delta_txn</b>, a Delta target of the fabricator provider: Delta's own application transaction,
/// <c>&lt;cat&gt;.delta.set_transaction_version('&lt;schema.table&gt;', 'fabricator.ivm', run, expected := base)</c> in
/// the caller's transaction. The compare-and-set happens at COMMIT and the version lands in the merge's commit.</para>
/// <para><b>table</b>, any other target: a row <c>(target, run)</c> in a marker table in the target's catalog (one
/// DuckDB transaction writes one attached catalog), by default <c>&lt;cat&gt;.&lt;schema&gt;.ivm_state</c>. The
/// caller inserts the row on the first run and otherwise updates it <c>WHERE run = base</c>, then checks that it now
/// holds the new run.</para>
/// </remarks>
internal sealed class IvmMarker
{
    public const string AppId = "fabricator.ivm";

    private IvmMarker(string kind, string target, string catalog, string schemaName, string table, string? markerTable)
    {
        Kind = kind;
        Target = target;
        Catalog = catalog;
        SchemaName = schemaName;
        Table = table;
        MarkerTable = markerTable;
    }

    /// <summary><c>delta_txn</c> or <c>table</c>.</summary>
    public string Kind { get; }

    /// <summary>The target as <c>catalog.schema.table</c>: the key of its row in a marker table.</summary>
    public string Target { get; }

    public string Catalog { get; }

    public string SchemaName { get; }

    public string Table { get; }

    /// <summary>The marker table (kind <c>table</c>), qualified for DuckDB.</summary>
    public string? MarkerTable { get; }

    public static IvmMarker Resolve(string target, string? markerTable)
    {
        var parts = IvmSource.SplitName(target);
        if (parts.Count != 3)
        {
            throw new ArgumentException($"{IvmDeltaFunction.FunctionName}: target '{target}' must name catalog.schema.table.");
        }

        var (catalog, schemaName, table) = (parts[0], parts[1], parts[2]);
        var name = catalog + "." + schemaName + "." + table;

        // The target must exist (its columns are what the caller merges into).
        HostSql.SchemaOf($"SELECT * FROM {DuckSql.QuoteName(catalog, schemaName, table)} LIMIT 0");

        if (markerTable is null)
        {
            var isDelta = HostSql.ScalarLong(
                "SELECT count(*) FROM duckdb_functions() WHERE database_name = " + DuckSql.QuoteString(catalog)
                + " AND schema_name = 'delta' AND function_name = 'get_transaction_version'") > 0;
            if (isDelta)
            {
                return new IvmMarker("delta_txn", name, catalog, schemaName, table, null);
            }

            markerTable = DuckSql.QuoteName(catalog, schemaName, "ivm_state");
        }
        else
        {
            var m = IvmSource.SplitName(markerTable);
            if (m.Count != 3)
            {
                throw new ArgumentException(
                    $"{IvmDeltaFunction.FunctionName}: marker '{markerTable}' must name catalog.schema.table.");
            }

            if (!string.Equals(m[0], catalog, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"{IvmDeltaFunction.FunctionName}: marker '{markerTable}' must be in the target's catalog "
                    + $"'{catalog}': one DuckDB transaction writes one attached catalog, and the marker is written "
                    + "with the merge.");
            }

            markerTable = DuckSql.QuoteName(m[0], m[1], m[2]);
        }

        return new IvmMarker("table", name, catalog, schemaName, table, markerTable);
    }

    /// <summary>The committed run id, as of now (committed state: the host query has its own connection).</summary>
    public long? ReadCommitted()
    {
        if (Kind == "delta_txn")
        {
            return HostSql.Scalar(
                $"SELECT version FROM {DuckSql.QuoteIdent(Catalog)}.delta.get_transaction_version("
                + $"{DuckSql.QuoteString(SchemaName + "." + Table)}, {DuckSql.QuoteString(AppId)})") as long?;
        }

        var sql = $"SELECT count(*), max(run) FROM {MarkerTable} WHERE target = {DuckSql.QuoteString(Target)}";
        List<Apache.Arrow.RecordBatch> rows;
        try
        {
            rows = HostSql.ReadAll(sql);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new InvalidOperationException(
                $"{IvmDeltaFunction.FunctionName}: cannot read the committed run of '{Target}' from {MarkerTable}: "
                + $"{e.Message}\nCreate the marker table: CREATE TABLE {MarkerTable} (target VARCHAR PRIMARY KEY, "
                + "run BIGINT NOT NULL)", e);
        }

        try
        {
            var count = ((Apache.Arrow.Int64Array)rows[0].Column(0)).GetValue(0) ?? 0;
            if (count > 1)
            {
                throw new InvalidOperationException(
                    $"{IvmDeltaFunction.FunctionName}: {MarkerTable} holds {count} rows for '{Target}'; it must hold at "
                    + "most one (make target its primary key).");
            }

            var run = rows[0].Column(1);
            return run.IsNull(0) ? null : ((Apache.Arrow.Int64Array)run).GetValue(0);
        }
        finally
        {
            foreach (var r in rows)
            {
                r.Dispose();
            }
        }
    }

    /// <summary>What the caller needs to write the marker, for the result's <c>_ivm_cursor</c>.</summary>
    public object Describe() => Kind == "delta_txn"
        ? new { kind = Kind, target = Target, table = SchemaName + "." + Table, app_id = (string?)AppId }
        : new { kind = Kind, target = Target, table = MarkerTable!, app_id = (string?)null };
}
