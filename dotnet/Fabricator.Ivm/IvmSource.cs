// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Text;
using Apache.Arrow;
using DbspNet.Arrow;
using Fabricator.Bridge;

namespace Fabricator.Ivm;

/// <summary>
/// One source table of a view, resolved against the hosting DuckDB's catalogs. Step 1 reads one kind: a Delta table
/// of the fabricator provider with change data feed. Its cursor is the table version.
/// </summary>
internal sealed class IvmSource
{
    private IvmSource(string alias, string given, string catalog, string schemaName, string table, Schema columns)
    {
        Alias = alias;
        Given = given;
        Catalog = catalog;
        SchemaName = schemaName;
        Table = table;
        Columns = columns;
    }

    /// <summary>The table's name inside the view's SQL.</summary>
    public string Alias { get; }

    /// <summary>The DuckDB table as the caller named it.</summary>
    public string Given { get; }

    public string Catalog { get; }

    public string SchemaName { get; }

    public string Table { get; }

    /// <summary>The table's columns as DuckDB hands them over Arrow, in table order.</summary>
    public Schema Columns { get; }

    private string Qualified => DuckSql.QuoteName(Catalog, SchemaName, Table);

    private string DeltaArg => DuckSql.QuoteString(SchemaName + "." + Table);

    private string DeltaFunction(string name) => DuckSql.QuoteIdent(Catalog) + ".delta." + name;

    private string ColumnList =>
        string.Join(", ", Columns.FieldsList.Select(f => DuckSql.QuoteIdent(f.Name)));

    public static IvmSource Resolve(string alias, string given)
    {
        var parts = SplitName(given);
        if (parts.Count != 3)
        {
            throw new ArgumentException(
                $"ivm_delta: source '{alias}' = '{given}' must name catalog.schema.table.");
        }

        var (catalog, schemaName, table) = (parts[0], parts[1], parts[2]);

        // A Delta catalog of the fabricator provider advertises delta.changes in its synthetic delta schema.
        var isDelta = HostSql.ScalarLong(
            "SELECT count(*) FROM duckdb_functions() WHERE database_name = " + DuckSql.QuoteString(catalog)
            + " AND schema_name = 'delta' AND function_name = 'changes'") > 0;
        if (!isDelta)
        {
            throw new NotSupportedException(
                $"ivm_delta: source '{alias}' = '{given}': catalog '{catalog}' is not a Delta catalog of the "
                + "fabricator provider. Only Delta tables with change data feed can be sources so far.");
        }

        var source = new IvmSource(alias, given, catalog, schemaName, table, new Schema(new List<Field>(), metadata: null));
        var cdf = HostSql.Scalar(
            $"SELECT value FROM {source.DeltaFunction("tblproperties")}({source.DeltaArg}) "
            + "WHERE property = 'delta.enableChangeDataFeed'") as string;
        if (!string.Equals(cdf, "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"ivm_delta: source '{alias}' = '{given}' has no change data feed "
                + "(delta.enableChangeDataFeed is not true). Create it with change_data_feed, or set the property: "
                + $"SELECT * FROM {source.DeltaFunction("set_tblproperties")}({source.DeltaArg}, "
                + "'{\"delta.enableChangeDataFeed\":\"true\"}').");
        }

        var columns = HostSql.SchemaOf($"SELECT * FROM {source.Qualified} LIMIT 0");
        return new IvmSource(alias, given, catalog, schemaName, table, columns);
    }

    /// <summary>The CREATE TABLE for dbsp-net. Names are always quoted, so a column keeps DuckDB's spelling; a view
    /// that names a column unquoted must use its lower-case form (dbsp-net folds unquoted names).</summary>
    public string DbspDdl()
    {
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ").Append(DbspIdent(Alias)).Append(" (");
        for (var i = 0; i < Columns.FieldsList.Count; i++)
        {
            var f = Columns.FieldsList[i];
            DbspNet.Sql.TypeSystem.SqlType type;
            try
            {
                type = ArrowSchemaBridge.FromArrowType(f.DataType, nullable: true);
            }
            catch (NotSupportedException e)
            {
                throw new NotSupportedException(
                    $"ivm_delta: source '{Alias}' = '{Given}', column '{f.Name}' ({f.DataType.Name}): {e.Message}", e);
            }

            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(DbspIdent(f.Name)).Append(' ').Append(type.Name);
        }

        return sb.Append(')').ToString();
    }

    /// <summary>The columns and their types, for the definition fingerprint.</summary>
    public string Signature() =>
        Alias + "=" + Given + "(" + string.Join(",", Columns.FieldsList.Select(f => f.Name + ":" + f.DataType)) + ")";

    public long LatestVersion() =>
        HostSql.ScalarLong($"SELECT max(version) FROM {DeltaFunction("snapshots")}({DeltaArg})");

    /// <summary>The whole table at <paramref name="version"/>, each row with weight +1.</summary>
    public IEnumerable<SourceChunk> ReadAt(long version)
    {
        foreach (var batch in HostSql.ReadAll($"SELECT {ColumnList} FROM {Qualified} AT (VERSION => {version})"))
        {
            var weights = new long[batch.Length];
            System.Array.Fill(weights, 1L);
            yield return new SourceChunk(batch, weights, batch);
        }
    }

    /// <summary>The changes of the versions after <paramref name="fromVersion"/> up to and including
    /// <paramref name="toVersion"/>: an insert or a postimage weighs +1, a delete or a preimage -1.</summary>
    public IEnumerable<SourceChunk> ReadChanges(long fromVersion, long toVersion)
    {
        var sql = $"SELECT {ColumnList}, _change_type FROM {DeltaFunction("changes")}({DeltaArg}, "
                  + $"starting_version := {fromVersion + 1}, ending_version := {toVersion}) "
                  + "WHERE _change_type IN ('insert', 'delete', 'update_preimage', 'update_postimage')";
        var n = Columns.FieldsList.Count;
        foreach (var batch in HostSql.ReadAll(sql))
        {
            var types = (StringArray)batch.Column(n);
            var weights = new long[batch.Length];
            for (var i = 0; i < batch.Length; i++)
            {
                weights[i] = types.GetString(i) switch
                {
                    "insert" or "update_postimage" => 1,
                    _ => -1,
                };
            }

            // The data columns, without _change_type. The arrays stay owned by the batch, which is what the
            // caller disposes after the push.
            var data = new RecordBatch(
                new Schema(batch.Schema.FieldsList.Take(n), metadata: null),
                Enumerable.Range(0, n).Select(batch.Column),
                batch.Length);
            yield return new SourceChunk(data, weights, batch);
        }
    }

    /// <summary>Splits catalog.schema.table, honouring double-quoted parts (as dbt's ref() renders them).</summary>
    internal static List<string> SplitName(string name)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < name.Length && name[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == '.')
            {
                parts.Add(sb.ToString());
                sb.Clear();
            }
            else if (!char.IsWhiteSpace(c))
            {
                sb.Append(c);
            }
        }

        parts.Add(sb.ToString());
        return parts;
    }

    internal static string DbspIdent(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
}

/// <summary>Rows to push with their weights. <see cref="Data"/> may be a projection of <see cref="Owner"/>; dispose
/// the owner (only) once the rows are pushed.</summary>
internal sealed record SourceChunk(RecordBatch Data, long[] Weights, RecordBatch Owner);
