// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using Apache.Arrow;
using Apache.Arrow.Ipc;
using Fabricator.Bridge;

namespace Fabricator.Ivm;

/// <summary>
/// SQL on the hosting DuckDB. Every query runs on its own connection (IHostQuery), so it reads COMMITTED state:
/// exactly what pinning a source's version needs. ⚠ Call it only from bind or from the eager part of Execute: a
/// batch pull carries no ambient client context.
/// </summary>
internal static class HostSql
{
    public static IHostQuery Host =>
        FabricatorServices.Get<IHostQuery>()
        ?? throw new InvalidOperationException(
            "ivm_delta needs the hosting DuckDB (the host query service), which is not available here.");

    /// <summary>Runs a query in a neutral session (DuckDB's defaults, UTC), so a caller's Arrow settings cannot
    /// change the types the view is compiled against.</summary>
    public static IArrowArrayStream Open(string sql) => Host.Query(sql, parameters: null, inheritSession: false);

    public static Schema SchemaOf(string sql)
    {
        using var stream = Open(sql);
        return stream.Schema;
    }

    /// <summary>The batches of a query; the caller disposes them.</summary>
    public static List<RecordBatch> ReadAll(string sql)
    {
        using var stream = Open(sql);
        var batches = new List<RecordBatch>();
        while (stream.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult() is { } batch)
        {
            if (batch.Length == 0)
            {
                batch.Dispose();
                continue;
            }

            batches.Add(batch);
        }

        return batches;
    }

    /// <summary>Column 0 of row 0, or null when there is no row or the value is NULL.</summary>
    public static object? Scalar(string sql)
    {
        var batches = ReadAll(sql);
        try
        {
            if (batches.Count == 0)
            {
                return null;
            }

            var column = batches[0].Column(0);
            if (column.IsNull(0))
            {
                return null;
            }

            return column switch
            {
                Int64Array a => a.GetValue(0),
                Int32Array a => (long?)a.GetValue(0),
                StringArray a => a.GetString(0),
                BooleanArray a => a.GetValue(0),
                _ => throw new NotSupportedException(
                    $"ivm_delta: unexpected result type {column.Data.DataType.Name} from: {sql}"),
            };
        }
        finally
        {
            foreach (var b in batches)
            {
                b.Dispose();
            }
        }
    }

    /// <summary>Row 0 with every column as text (the query casts them), or null when there is no row.</summary>
    public static string?[]? FirstRowStrings(string sql)
    {
        var batches = ReadAll(sql);
        try
        {
            var b = batches.FirstOrDefault(x => x.Length > 0);
            if (b is null)
            {
                return null;
            }

            return Enumerable.Range(0, b.ColumnCount)
                .Select(i => b.Column(i) is StringArray s && !s.IsNull(0) ? s.GetString(0) : null)
                .ToArray();
        }
        finally
        {
            foreach (var b in batches)
            {
                b.Dispose();
            }
        }
    }

    public static long ScalarLong(string sql) =>
        Scalar(sql) is long v ? v : throw new InvalidOperationException($"ivm_delta: no value from: {sql}");
}
