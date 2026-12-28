// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Text;
using Apache.Arrow;
using DbspNet.Arrow;
using Fabricator.Bridge;

namespace Fabricator.Ivm;

/// <summary>
/// One source table of a view, resolved against the hosting DuckDB's catalogs. Three kinds: a Delta table of the
/// fabricator provider with change data feed (<see cref="DeltaSource"/>), a SQL Server system-versioned temporal
/// table (<see cref="TemporalSource"/>) and a SQL Server table captured by CDC (<see cref="CdcSource"/>). Each has
/// its own cursor, kept as a string in the run's snapshot: a Delta version, a sealed UTC instant, a CDC position.
/// </summary>
/// <remarks>
/// A run pins every source first (<see cref="Pin"/>), then reads each one up to its pin: the whole source on a
/// reset (<see cref="ReadAll"/>), the change since the committed cursor otherwise (<see cref="ReadChanges"/>).
/// Both return the cursor the source is at afterwards, which is what the next run starts from. Reads are eager:
/// the caller pushes the chunks into the circuit and disposes them.
/// </remarks>
internal abstract class IvmSource
{
    protected IvmSource(string alias, string given, string catalog, string schemaName, string table, Schema columns)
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

    /// <summary>The columns the view sees, as DuckDB hands them over Arrow, in table order.</summary>
    public Schema Columns { get; }

    /// <summary><c>delta</c>, <c>temporal</c>, <c>cdc</c> or <c>iceberg</c>: how the source delivers its changes.</summary>
    public abstract string Kind { get; }

    /// <summary>The name of the cursor in <c>_ivm_cursor.sources.&lt;alias&gt;</c>.</summary>
    public abstract string CursorName { get; }

    protected string Qualified => DuckSql.QuoteName(Catalog, SchemaName, Table);

    protected string ColumnList =>
        string.Join(", ", Columns.FieldsList.Select(f => DuckSql.QuoteIdent(f.Name)));

    /// <summary>Resolves a <c>sources</c> entry to the kind of source it is, or refuses it with the reason.</summary>
    public static IvmSource Resolve(string alias, string given)
    {
        var parts = SplitName(given);
        if (parts.Count != 3)
        {
            throw new ArgumentException(
                $"ivm_delta: source '{alias}' = '{given}' must name catalog.schema.table.");
        }

        var (catalog, schemaName, table) = (parts[0], parts[1], parts[2]);

        // A Delta catalog of the fabricator provider advertises delta.changes in its synthetic delta schema; a SQL
        // Server catalog has the cdc schema's reader (on SQL Server proper, not on a warehouse).
        if (HasFunction(catalog, "delta", "changes"))
        {
            return DeltaSource.Resolve(alias, given, catalog, schemaName, table);
        }

        if (HasFunction(catalog, "cdc", "changes"))
        {
            return SqlServerSource.Resolve(alias, given, catalog, schemaName, table);
        }

        // An Iceberg catalog of the ewiceberg provider advertises iceberg.changes (read through v3 row lineage).
        if (HasFunction(catalog, "iceberg", "changes"))
        {
            return IcebergSource.Resolve(alias, given, catalog, schemaName, table);
        }

        throw new NotSupportedException(
            $"ivm_delta: source '{alias}' = '{given}': catalog '{catalog}' delivers no changes. A source must be a "
            + "Delta table of the fabricator provider with change data feed, a SQL Server table that is "
            + "system-versioned (temporal) or captured by CDC, or a format-3 Iceberg table of the ewiceberg provider.");
    }

    private static bool HasFunction(string catalog, string schema, string name) =>
        HostSql.ScalarLong(
            "SELECT count(*) FROM duckdb_functions() WHERE database_name = " + DuckSql.QuoteString(catalog)
            + " AND schema_name = " + DuckSql.QuoteString(schema)
            + " AND function_name = " + DuckSql.QuoteString(name)) > 0;

    /// <summary>The table's columns and their DuckDB type names, in table order.</summary>
    internal static List<(string Name, string Type)> CatalogColumns(string catalog, string schemaName, string table)
    {
        var batches = HostSql.ReadAll(
            "SELECT column_name, data_type FROM duckdb_columns() WHERE database_name = " + DuckSql.QuoteString(catalog)
            + " AND schema_name = " + DuckSql.QuoteString(schemaName) + " AND table_name = " + DuckSql.QuoteString(table)
            + " ORDER BY column_index");
        var result = new List<(string, string)>();
        try
        {
            foreach (var b in batches)
            {
                var names = (StringArray)b.Column(0);
                var types = (StringArray)b.Column(1);
                for (var i = 0; i < b.Length; i++)
                {
                    result.Add((names.GetString(i), types.GetString(i)));
                }
            }
        }
        finally
        {
            foreach (var b in batches)
            {
                b.Dispose();
            }
        }

        return result;
    }

    /// <summary>The source's name inside dbsp-net: folded, like every name the view's SQL hands it
    /// (<see cref="IvmNames"/>).</summary>
    public string DbspName => IvmNames.Fold(Alias);

    /// <summary>The CREATE TABLE for dbsp-net. Every name is folded to lower case and quoted, so the view reaches a
    /// column the way DuckDB does: unquoted or quoted, in any case (<see cref="IvmNames"/>). Columns whose names differ
    /// only in case are refused: the view could not tell them apart.</summary>
    public string DbspDdl()
    {
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ").Append(DbspIdent(DbspName)).Append(" (");
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < Columns.FieldsList.Count; i++)
        {
            var f = Columns.FieldsList[i];
            if (!seen.TryAdd(IvmNames.Fold(f.Name), f.Name))
            {
                throw new NotSupportedException(
                    $"ivm_delta: source '{Alias}' = '{Given}': columns '{seen[IvmNames.Fold(f.Name)]}' and '{f.Name}' "
                    + "differ only in case; the view matches names case-insensitively, as DuckDB does.");
            }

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

            sb.Append(DbspIdent(IvmNames.Fold(f.Name))).Append(' ').Append(type.Name);
        }

        return sb.Append(')').ToString();
    }

    /// <summary>The kind, the columns and their types, for the definition fingerprint. A Delta source keeps the form
    /// step 1 wrote, so the snapshots of runs made before the other kinds existed still restore.</summary>
    public string Signature() =>
        (Kind == "delta" ? "" : Kind + ":")
        + Alias + "=" + Given + "(" + string.Join(",", Columns.FieldsList.Select(f => f.Name + ":" + f.DataType)) + ")";

    /// <summary>The cursor this run reads up to, taken now. Sources of one catalog share what the catalog pins
    /// (<paramref name="pins"/>), so a run is one cut across them.</summary>
    public abstract string? Pin(IvmPins pins);

    /// <summary>The whole source as of <paramref name="pinned"/>, every row +1, and the cursor it is at.</summary>
    public abstract SourceRead ReadAll(string? pinned);

    /// <summary>The change after <paramref name="from"/> up to <paramref name="pinned"/>, and the cursor reached.
    /// <paramref name="from"/> is null when the source contributed nothing so far and has no cursor yet.</summary>
    public abstract SourceRead ReadChanges(string? from, string? pinned, long committedRun);

    /// <summary>The cursor as it appears in <c>_ivm_cursor</c>.</summary>
    public virtual object? CursorJson(string? cursor) => cursor;

    /// <summary>Why a committed cursor no longer names a position of THIS source (the table was dropped and created
    /// again, or the position was cleaned up), or null when it still does. Checked before the state is restored: a
    /// state built from another instance of the table would read changes it never saw, so the run starts from
    /// nothing instead.</summary>
    public virtual string? Invalidated(string? cursor) => null;

    /// <summary>What identifies this instance of the source table, recorded with every run and compared before the next
    /// one restores its state: a table dropped and created again under the same name gets another identity, and a
    /// state built from the old one would keep its rows (a temporal source) or fail to read (CDC). Null when the cursor
    /// itself identifies the instance (Delta, see <see cref="Invalidated"/>) or there is nothing to record.</summary>
    public virtual string? Identity() => null;

    /// <summary>Why the source is no longer the instance a run recorded as <paramref name="was"/> (its
    /// <see cref="Identity"/> then), or null when it still is. The reason follows "source 'alias' = 'given' ".</summary>
    public virtual string? IdentityChanged(string was, string? now) =>
        was == now ? null : $"was created again (its table was {was}, now {now ?? "none"})";

    /// <summary>Weights by Delta change type, which <c>cdc.changes</c> spells the same way: an insert or a
    /// postimage +1, a delete or a preimage -1.</summary>
    protected static long[] WeightsByChangeType(StringArray types)
    {
        var weights = new long[types.Length];
        for (var i = 0; i < types.Length; i++)
        {
            weights[i] = types.GetString(i) switch
            {
                "insert" or "update_postimage" => 1,
                "delete" or "update_preimage" => -1,
                var other => throw new InvalidDataException($"ivm_delta: unexpected change type '{other}'."),
            };
        }

        return weights;
    }

    /// <summary>The first <paramref name="n"/> columns of a batch (the data, without trailing metadata). The arrays
    /// stay owned by the batch, which is what the caller disposes after the push.</summary>
    protected static RecordBatch DataColumns(RecordBatch batch, int n) =>
        new(new Schema(batch.Schema.FieldsList.Take(n), metadata: null), Enumerable.Range(0, n).Select(batch.Column),
            batch.Length);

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

/// <summary>A Delta table of the fabricator provider. Its cursor is the table version. Its changes are the change
/// data feed (<c>delta.changes</c>) when the table has one, else the difference between the two versions
/// (<c>delta.diff</c>: the files that changed, read at both versions), e.g. a Fabric Warehouse table, which OneLake
/// publishes as Delta without a change data feed (docs/ivm/07).</summary>
internal sealed class DeltaSource : IvmSource
{
    private readonly bool _changeDataFeed;

    private DeltaSource(string alias, string given, string catalog, string schemaName, string table, Schema columns,
                        bool changeDataFeed)
        : base(alias, given, catalog, schemaName, table, columns)
    {
        _changeDataFeed = changeDataFeed;
    }

    public override string Kind => "delta";

    public override string CursorName => "version";

    private string DeltaArg => DuckSql.QuoteString(SchemaName + "." + Table);

    private string DeltaFunction(string name) => DuckSql.QuoteIdent(Catalog) + ".delta." + name;

    internal static DeltaSource Resolve(string alias, string given, string catalog, string schemaName, string table)
    {
        var probe = new DeltaSource(alias, given, catalog, schemaName, table, new Schema(new List<Field>(), metadata: null),
                                    changeDataFeed: false);
        var cdf = HostSql.Scalar(
            $"SELECT value FROM {probe.DeltaFunction("tblproperties")}({probe.DeltaArg}) "
            + "WHERE property = 'delta.enableChangeDataFeed'") as string;
        var columns = HostSql.SchemaOf($"SELECT * FROM {probe.Qualified} LIMIT 0");
        return new DeltaSource(alias, given, catalog, schemaName, table, columns,
                               string.Equals(cdf, "true", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The cursor is <c>version@commit time</c>: the version alone does not identify a position, because a
    /// table dropped and created again starts a new log at version 0 and reaches the old version numbers again (so did
    /// fabricator's column-list CREATE OR REPLACE before ABI v104; a replace in the same log keeps the identity, see
    /// <see cref="Invalidated"/>). The commit time of the cursor's version tells the two instances apart
    /// (<see cref="Invalidated"/>). A cursor of a run made before that holds the version only and is not checked.
    /// </summary>
    public override string? Pin(IvmPins pins)
    {
        var row = HostSql.FirstRowStrings(
            $"SELECT CAST(version AS VARCHAR), CAST(timestamp AS VARCHAR) FROM {DeltaFunction("snapshots")}({DeltaArg}) "
            + "ORDER BY version DESC LIMIT 1")
                  ?? throw new InvalidOperationException(
                      $"{IvmDeltaFunction.FunctionName}: source '{Alias}' = '{Given}' has no version.");
        return row[0] + "@" + row[1];
    }

    private static long VersionOf(string cursor)
    {
        var at = cursor.IndexOf('@', StringComparison.Ordinal);
        return long.Parse(at < 0 ? cursor : cursor[..at], System.Globalization.CultureInfo.InvariantCulture);
    }

    public override object? CursorJson(string? cursor) => cursor is null ? null : VersionOf(cursor);

    public override string? Invalidated(string? cursor)
    {
        var at = cursor?.IndexOf('@', StringComparison.Ordinal) ?? -1;
        if (at < 0)
        {
            return null;
        }

        var version = VersionOf(cursor!);
        var committedAt = cursor![(at + 1)..];
        var now = HostSql.FirstRowStrings(
            $"SELECT CAST(timestamp AS VARCHAR) FROM {DeltaFunction("snapshots")}({DeltaArg}) WHERE version = {version}");
        if (now is null)
        {
            return $"source '{Alias}' = '{Given}' has no version {version} any more (the table was created again, or "
                   + "its log was cleaned up past it)";
        }

        // A replace in the SAME log (fabricator's CREATE OR REPLACE since ABI v104, either form) keeps this identity and
        // needs no check here: one that keeps the columns is an ordinary change the change data feed carries (deletes of
        // the old rows, inserts of the new), and one that changes them changes the source's columns, which are part of
        // the definition fingerprint, so the run resets for that before any change is read.
        return now[0] == committedAt
            ? null
            : $"source '{Alias}' = '{Given}' was created again (its version {version} was committed at {committedAt}, "
              + $"the table's version {version} now at {now[0]})";
    }

    public override SourceRead ReadAll(string? pinned)
    {
        var version = VersionOf(pinned!);
        var chunks = new List<SourceChunk>();
        foreach (var batch in HostSql.ReadAll($"SELECT {ColumnList} FROM {Qualified} AT (VERSION => {version})"))
        {
            var weights = new long[batch.Length];
            System.Array.Fill(weights, 1L);
            chunks.Add(new SourceChunk(batch, weights, batch));
        }

        return new SourceRead(chunks, pinned);
    }

    /// <summary>The changes of the versions after the committed one up to and including the pinned one: the change data
    /// feed, or without one the difference between the two versions (<c>delta.diff</c>: exact as a bag of rows, an
    /// UPDATE as the old row out and the new one in; it reads the files that changed at both versions, so a big
    /// rewrite such as OPTIMIZE costs a read of the rewritten files although it changes no row).</summary>
    /// <remarks>A table with a feed NOW can have had it switched off for some versions (<c>set_tblproperties</c>
    /// allows that): fabricator's <c>delta.changes</c> refuses a range touching such a version rather than infer its
    /// changes from the files (known-limitations 1.49, since 2026-12-28). That range is read by <c>delta.diff</c>,
    /// which the view takes as well, and the run notes it; the next range after it reads by the feed again. Without
    /// this every run from a cursor before the gap failed, so the view stayed where it was.</remarks>
    public override SourceRead ReadChanges(string? from, string? pinned, long committedRun)
    {
        var fromVersion = VersionOf(from!);
        var toVersion = VersionOf(pinned!);
        if (toVersion < fromVersion)
        {
            throw new InvalidOperationException(
                $"{IvmDeltaFunction.FunctionName}: source '{Alias}' = '{Given}' is at version {toVersion}, the state "
                + $"of run {committedRun} at {fromVersion}. Rebuild from nothing (committed_run := NULL, or reset "
                + "the target's marker).");
        }

        if (toVersion == fromVersion)
        {
            return new SourceRead(new List<SourceChunk>(), from);
        }

        var diff = $"SELECT {ColumnList}, _change_type FROM {DeltaFunction("diff")}({DeltaArg}, "
                   + $"starting_version := {fromVersion + 1}, ending_version := {toVersion})";
        if (!_changeDataFeed)
        {
            return ReadChangeRows(diff, pinned, note: null);
        }
        try
        {
            return ReadChangeRows(
                $"SELECT {ColumnList}, _change_type FROM {DeltaFunction("changes")}({DeltaArg}, "
                + $"starting_version := {fromVersion + 1}, ending_version := {toVersion}) "
                + "WHERE _change_type IN ('insert', 'delete', 'update_preimage', 'update_postimage')",
                pinned, note: null);
        }
        catch (Exception e) when (IsFeedGap(e))
        {
            return ReadChangeRows(diff, pinned,
                $"the change data feed was off for a version in {fromVersion + 1}..{toVersion}: read by delta.diff");
        }
    }

    /// <summary>The rows of a change query with their weights; on a failure the rows read so far are released.</summary>
    private SourceRead ReadChangeRows(string sql, string? pinned, string? note)
    {
        var n = Columns.FieldsList.Count;
        var chunks = new List<SourceChunk>();
        try
        {
            foreach (var batch in HostSql.ReadAll(sql))
            {
                chunks.Add(new SourceChunk(DataColumns(batch, n), WeightsByChangeType((StringArray)batch.Column(n)), batch));
            }
        }
        catch
        {
            foreach (var chunk in chunks)
            {
                chunk.Owner.Dispose();
            }
            throw;
        }

        return new SourceRead(chunks, pinned, note);
    }

    /// <summary>delta.changes refusing a range in which the change data feed was off at some version.</summary>
    private static bool IsFeedGap(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            if (x.Message.Contains("the change data feed was not enabled at version", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>Rows to push with their weights. <see cref="Data"/> may be a projection of <see cref="Owner"/>; dispose
/// the owner (only) once the rows are pushed.</summary>
internal sealed record SourceChunk(RecordBatch Data, long[] Weights, RecordBatch Owner);

/// <summary>What one read of a source returns: its rows and the cursor the source is at afterwards (null: the
/// source has contributed nothing and has no cursor yet).</summary>
internal sealed record SourceRead(List<SourceChunk> Chunks, string? Cursor, string? Note = null);
