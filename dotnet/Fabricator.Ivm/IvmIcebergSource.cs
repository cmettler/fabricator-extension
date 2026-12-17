// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Globalization;
using Apache.Arrow;
using Fabricator.Bridge;

namespace Fabricator.Ivm;

/// <summary>
/// A format-3 Iceberg table of the ewiceberg provider. Its cursor is a snapshot id; its changes are read through row
/// lineage by <c>cat.iceberg.changes</c> (docs/ivm/10-iceberg-row-lineage-source.md, fabricator docs/iceberg-provider.md
/// §0n). The table's uuid is its identity, so a table dropped and created again resets.
/// </summary>
internal sealed class IcebergSource : IvmSource
{
    private IcebergSource(string alias, string given, string catalog, string schemaName, string table, Schema columns)
        : base(alias, given, catalog, schemaName, table, columns)
    {
    }

    public override string Kind => "iceberg";

    public override string CursorName => "snapshot";

    private string TableArg => DuckSql.QuoteString(SchemaName + "." + Table);

    private string IcebergFunction(string name) => DuckSql.QuoteIdent(Catalog) + ".iceberg." + name;

    internal static IcebergSource Resolve(string alias, string given, string catalog, string schemaName, string table)
    {
        var probe = new IcebergSource(alias, given, catalog, schemaName, table, new Schema(new List<Field>(), metadata: null));
        var version = HostSql.ScalarLong($"SELECT format_version FROM {probe.IcebergFunction("metadata")}({probe.TableArg})");
        if (version < 3)
        {
            throw new NotSupportedException(
                $"ivm_delta: source '{alias}' = '{given}' is an Iceberg table of format version {version}; its changes "
                + "are read through row lineage, which format version 3 has. Upgrade it (ALTER TABLE ... SET "
                + "(format_version = 3)) and rewrite its data files, or use a v3 table.");
        }

        var columns = HostSql.SchemaOf($"SELECT * FROM {probe.Qualified} LIMIT 0");
        return new IcebergSource(alias, given, catalog, schemaName, table, columns);
    }

    /// <summary>The table's uuid: another one means the table was dropped and created again.</summary>
    public override string? Identity() =>
        HostSql.Scalar($"SELECT table_uuid FROM {IcebergFunction("metadata")}({TableArg})") as string;

    /// <summary>The current snapshot, or null while the table has none (created without rows).</summary>
    public override string? Pin(IvmPins pins) =>
        HostSql.Scalar($"SELECT CAST(current_snapshot_id AS VARCHAR) FROM {IcebergFunction("metadata")}({TableArg})")
            as string;

    public override object? CursorJson(string? cursor) =>
        cursor is null ? null : long.Parse(cursor, CultureInfo.InvariantCulture);

    /// <summary>A cursor snapshot that is no longer on the lineage of the current one: expired, or the table rolled
    /// back past it. The changes from it cannot be read.</summary>
    public override string? Invalidated(string? cursor)
    {
        if (cursor is null)
        {
            return null;
        }

        var onLineage = HostSql.ScalarLong(
            $"SELECT count(*) FROM {IcebergFunction("snapshots")}({TableArg}) "
            + $"WHERE snapshot_id = {cursor} AND is_current_ancestor");
        return onLineage > 0
            ? null
            : $"source '{Alias}' = '{Given}' has no snapshot {cursor} on its current lineage any more (expired, or the "
              + "table was rolled back past it)";
    }

    public override SourceRead ReadAll(string? pinned)
    {
        var chunks = new List<SourceChunk>();
        if (pinned is not null)
        {
            foreach (var batch in HostSql.ReadAll($"SELECT {ColumnList} FROM {Qualified} AT (VERSION => {pinned})"))
            {
                var weights = new long[batch.Length];
                System.Array.Fill(weights, 1L);
                chunks.Add(new SourceChunk(batch, weights, batch));
            }
        }

        return new SourceRead(chunks, pinned);
    }

    /// <summary>The changes after the committed snapshot up to and including the pinned one. A source that had no
    /// snapshot at the committed run contributes all rows of the pinned one.</summary>
    public override SourceRead ReadChanges(string? from, string? pinned, long committedRun)
    {
        if (from is null)
        {
            return ReadAll(pinned);
        }

        if (pinned is null)
        {
            throw new InvalidOperationException(
                $"{IvmDeltaFunction.FunctionName}: source '{Alias}' = '{Given}' has no current snapshot, the state of run "
                + $"{committedRun} is at snapshot {from}. Rebuild from nothing (committed_run := NULL, or reset the "
                + "target's marker).");
        }

        if (pinned == from)
        {
            return new SourceRead(new List<SourceChunk>(), from);
        }

        var sql = $"SELECT {ColumnList}, _change_type FROM {IcebergFunction("changes")}({TableArg}, "
                  + $"start_snapshot_id := {from}, end_snapshot_id := {pinned})";
        var n = Columns.FieldsList.Count;
        var chunks = new List<SourceChunk>();
        foreach (var batch in HostSql.ReadAll(sql))
        {
            chunks.Add(new SourceChunk(DataColumns(batch, n), WeightsByChangeType((StringArray)batch.Column(n)), batch));
        }

        return new SourceRead(chunks, pinned);
    }
}
