// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using EngineeredWood.DeltaLake.Table;
using Microsoft.Extensions.Logging;

namespace Fabricator.Bridge;

/// <summary>
/// <c>CREATE OR REPLACE TABLE t (columns)</c> on a Delta table: a new version in the SAME log, like the CTAS form.
/// </summary>
/// <remarks>
/// <para><b>What it replaced (ABI v104).</b> The host used to drop the table and create it again. On Delta that was
/// three defects at once, all MEASURED on 0.2.21: the replace started a NEW log at version 0 (history, time travel
/// and the change data feed gone, and the declaration — deletion vectors, change data feed, tuning — replaced by the
/// ATTACH defaults), while the CTAS form <c>CREATE OR REPLACE TABLE t AS SELECT …</c> has always continued the log;
/// inside a transaction the ROLLBACK dropped the new table as one the transaction had created, so
/// <c>BEGIN; CREATE OR REPLACE TABLE t (…); ROLLBACK;</c> left NO table (documented: an empty one); and a read
/// before the replace pinned a version the new log did not have, so the next DML failed with "Delta log is
/// incomplete".</para>
/// <para><b>What it does now.</b> Exactly the CTAS replace with no rows: the table adopts the declared schema, its
/// active files are removed in an overwrite commit (the change data feed records them as deletes), and the
/// declaration carries forward. So the CTAS form's documented limits apply to this form too: a replace's
/// <c>WITH</c> applies to that statement's write only, PARTITIONED BY repartitions but leaving it out keeps the
/// table's partitioning, and dropping a partition column is refused. Inside a transaction it stays immediate (it
/// was never buffered), so ROLLBACK does not undo it — and now leaves the replaced table rather than none.</para>
/// <para>A table that does not exist, or one THIS transaction created, keeps drop + create: there is no history to
/// keep, and the ownership mark that lets ROLLBACK drop the created table must survive.</para>
/// </remarks>
public sealed partial class DeltaCatalog : IReplaceTableInPlace
{
    public void ReplaceTable(IReadOnlyList<string> schemaPath, string tableName, Schema columns, string? primaryKey,
                             string? uniques, string? defaults, IReadOnlyList<string>? partitionColumns,
                             IReadOnlyList<string>? sortColumns, IReadOnlyList<string>? identityColumns,
                             string? optionsJson)
    {
        var tablePath = TablePath(schemaPath, tableName);
        long txnId = AmbientTransaction.Current;
        bool ownedByTxn = TryTxn(txnId)?.Get(tablePath) is { CreatedInTxn: true };
        if (ownedByTxn || !TableExists(tablePath))
        {
            if (ownedByTxn)
            {
                DropTable(schemaPath, tableName, ifExists: true);
            }
            CreateTable(schemaPath, tableName, columns, ifNotExists: false, primaryKey, uniques, defaults,
                        partitionColumns, sortColumns, identityColumns, optionsJson);
            return;
        }
        ThrowIfPendingAppends(tablePath, "CREATE OR REPLACE TABLE");
        _log.LogInformation("delta replace {Schema}.{Table}: in place (a new version in the same log)",
            SchemaLeaf(schemaPath), tableName);
        using var empty = new EmptyArrowStream(WithIdentityMetadata(columns, identityColumns));
        try
        {
            BulkInsert(schemaPath, tableName, empty, createTable: true, replace: true, checkConstraints: false,
                       txnId: txnId, partitionColumns, sortColumns, schemaMode: null, partitionOverwrite: false,
                       optionsJson);
        }
        catch (EngineeredWood.DeltaLake.DeltaFormatException ex)
            when (ex.ErrorCode == DeltaTableErrorCodes.ColumnNotFound
                  && ex.Message.Contains("partition column", System.StringComparison.Ordinal))
        {
            // The schema adoption refuses before anything is committed. Before v104 this statement dropped the
            // table and so could change the partitioning freely; say what to do instead of only what is missing.
            throw new System.NotSupportedException(
                $"delta: {ex.Message} CREATE OR REPLACE TABLE continues the table (like the AS SELECT form) and "
                + "keeps its partitioning: PARTITIONED BY names a new one, and DROP TABLE first removes it.", ex);
        }
    }

    /// <summary>After an immediate whole-table overwrite inside an explicit transaction, the transaction reads the
    /// version it committed — see <see cref="DeltaTableBinding.RepinAfterOwnReplace"/>.</summary>
    /// <remarks>A binding is created even when the table had none, so the answer does not depend on how the next
    /// statement binds the table: a first bind pins LATEST (the schema probe), but a cached entry resolves at the
    /// transaction's first-read INSTANT, which is before the replace. Not observable today — the host registers
    /// the entry again after a replace, so the next statement always binds it afresh (a mutant pinning only an
    /// existing binding survived verify_delta_create_or_replace §6) — kept so that stays true if that changes.
    /// <para>Only a WHOLE-table overwrite: a partial one (replace_where, dynamic partition overwrite) leaves rows
    /// the transaction read before it in place, and moving the pin past a concurrent commit would drop the read
    /// set's protection for them.</para></remarks>
    private void RepinAfterOwnReplace(long txnId, string tablePath, DeltaWriteMode mode, DeltaWriteSpec? spec,
                                      long version)
    {
        if (mode != DeltaWriteMode.Overwrite || spec?.ReplaceWhere is { Count: > 0 }
            || spec?.DynamicPartitionOverwrite == true || version < 0 || !IsExplicitTxn(txnId))
        {
            return;
        }
        _txns.GetOrCreate(txnId).GetOrCreate(tablePath).RepinAfterOwnReplace(version);
        InvalidateReadCache();
    }

    /// <summary>A stream with a schema and no batches: the input of a replace that writes no rows.</summary>
    private sealed class EmptyArrowStream : IArrowArrayStream
    {
        public EmptyArrowStream(Schema schema) => Schema = schema;

        public Schema Schema { get; }

        public ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default) =>
            new((RecordBatch?)null);

        public void Dispose()
        {
        }
    }
}
