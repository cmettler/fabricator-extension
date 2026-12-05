// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EngineeredWood.Iceberg;
using EngineeredWood.Iceberg.Manifest;
using EngineeredWood.IO;
using Fabricator.Bridge;
using Microsoft.Extensions.Logging;

namespace Fabricator.Iceberg;

/// <summary>
/// <para>An explicit DuckDB transaction (<c>BEGIN ... COMMIT</c>) on an ewiceberg catalog: every table it changes gets
/// an Iceberg BRANCH of its own (write-audit-publish), and <c>COMMIT</c> moves <c>main</c> to the branch head in one
/// catalog commit per table. Nothing the transaction writes is on <c>main</c> before that; <c>ROLLBACK</c> removes the
/// branches (their files are left for Iceberg's orphan-file cleanup).</para>
/// <list type="bullet">
/// <item><b>Reads.</b> A table's first real read pins <c>main</c>'s snapshot at that moment; later reads see that
/// snapshot, or the branch head once the transaction has written to the table (its own changes). Each table is pinned
/// on its own: there is no one instant for all tables, as Delta's provider has.</item>
/// <item><b>Writes.</b> The first write creates the branch at the pinned snapshot (or, for a table not read yet, at
/// <c>main</c>'s current one), and every write after it goes to the branch, whose head engineered-wood's operations
/// read: a DELETE or UPDATE sees the rows the transaction inserted.</item>
/// <item><b>COMMIT.</b> <c>main</c> still at the snapshot the branch started from: <c>main</c> becomes the branch head
/// (every snapshot of the transaction, made visible at once). <c>main</c> moved meanwhile: a transaction that only
/// appended to the table and never read it appends its files again onto the new <c>main</c>; anything else is a
/// conflict, and the transaction fails with nothing of that table committed. Tables are committed one after the other,
/// so a conflict on one leaves the ones before it committed (as with Delta: no atomicity across tables).</item>
/// <item><b>DDL.</b> CREATE TABLE is immediate (other sessions see the empty table) and dropped again on ROLLBACK, as
/// the Delta provider does. ALTER TABLE is refused: an Iceberg schema belongs to the whole table, not to a branch.
/// DROP TABLE and CREATE OR REPLACE are immediate, and refused on a table the transaction has changed.</item>
/// </list>
/// </summary>
internal sealed class IcebergTxn
{
    private static readonly ILogger Log = FabricatorLog.CreateLogger("Fabricator.Iceberg");

    private readonly object _gate = new();
    private readonly Dictionary<TableIdentifier, TableState> _tables = new();
    private readonly List<TableIdentifier> _created = new();

    /// <summary>The name of this transaction's branch, the same in every table it changes.</summary>
    public string Branch { get; } = "fabricator_txn_" + Guid.NewGuid().ToString("N");

    private sealed class TableState
    {
        public bool Pinned;              // the snapshot below is set (a first read or write happened)
        public long? Snapshot;           // main's snapshot when pinned; null: the table had none
        public bool HasBranch;
        public long? Base;               // the snapshot the branch started from
        public bool Read;                // the transaction read the table (not only bound it)
        public bool RowLevel;            // a DELETE / UPDATE / MERGE went to the branch
        public readonly List<DataFile> Appended = new();
        public StorageResolver? Resolver;
    }

    private TableState State(TableIdentifier id)
    {
        if (!_tables.TryGetValue(id, out var state))
        {
            _tables[id] = state = new TableState();
        }
        return state;
    }

    /// <summary>What a read of <paramref name="id"/> sees: the branch head once the transaction wrote to the table, else
    /// the snapshot pinned at the first read (which this call takes when there is none). <c>Empty</c>: the table had no
    /// snapshot then.</summary>
    public (long? Snapshot, bool Empty) Read(TableIdentifier id, TableMetadata current)
    {
        lock (_gate)
        {
            var state = State(id);
            state.Read = true;
            if (state.HasBranch && current.Refs.TryGetValue(Branch, out var head))
            {
                return (head.SnapshotId, false);
            }
            if (state.HasBranch)
            {
                // created by the first write but holding no snapshot yet: the table was empty
                return (state.Base, state.Base is null);
            }
            if (!state.Pinned)
            {
                state.Pinned = true;
                state.Snapshot = current.CurrentSnapshotId;
            }
            return (state.Snapshot, state.Snapshot is null);
        }
    }

    /// <summary>Whether the transaction has written to <paramref name="id"/> (a DROP or REPLACE of it is refused).</summary>
    public bool Changed(TableIdentifier id)
    {
        lock (_gate)
        {
            return _tables.TryGetValue(id, out var state) && state.HasBranch;
        }
    }

    /// <summary>The branch for a write to <paramref name="id"/>, created at the pinned snapshot by the first write. A
    /// table not read yet is pinned now, at <c>main</c>'s current snapshot. A table that was empty when the
    /// transaction read it and is not any more is a conflict: the write would see rows the reads did not.</summary>
    public string BranchFor(ICatalog catalog, TableIdentifier id, StorageResolver resolver, bool rowLevel)
    {
        lock (_gate)
        {
            var state = State(id);
            state.Resolver = resolver;
            state.RowLevel |= rowLevel;
            if (state.HasBranch)
            {
                return Branch;
            }
            var current = catalog.LoadTableAsync(id).GetAwaiter().GetResult().Metadata;
            if (!state.Pinned)
            {
                state.Pinned = true;
                state.Snapshot = current.CurrentSnapshotId;
            }
            if (state.Snapshot is long pin)
            {
                catalog.CommitWithRetryAsync(id, (m, _) =>
                {
                    if (m.Snapshots.All(s => s.SnapshotId != pin))
                    {
                        throw TxnConflict(id, $"the snapshot {pin} this transaction read is gone (expired)");
                    }
                    return new ValueTask<TableMetadata>(SnapshotRefs.SetBranch(m, Branch, pin));
                }).GetAwaiter().GetResult();
            }
            else if (current.CurrentSnapshotId is not null)
            {
                throw TxnConflict(id, "the table was empty when this transaction read it, and another writer has committed to it since");
            }
            // An empty table: engineered-wood's first operation on the branch creates it, from no snapshot.
            state.HasBranch = true;
            state.Base = state.Snapshot;
            Log.LogDebug("iceberg {Table}: transaction branch {Branch} at {Base}", id, Branch, state.Base);
            return Branch;
        }
    }

    /// <summary>Records the files an append on the branch added (appended again on COMMIT when <c>main</c> moved and
    /// the transaction only appended).</summary>
    public void Appended(TableIdentifier id, IReadOnlyList<DataFile> files)
    {
        lock (_gate)
        {
            State(id).Appended.AddRange(files);
        }
    }

    public void Created(TableIdentifier id)
    {
        lock (_gate)
        {
            _created.Add(id);
        }
    }

    public void Dropped(TableIdentifier id)
    {
        lock (_gate)
        {
            _created.Remove(id);
            _tables.Remove(id);
        }
    }

    /// <summary>COMMIT: each changed table's <c>main</c> moves to its branch head (or gets the appended files again),
    /// and the branch goes. A conflict removes the remaining branches and fails the transaction.</summary>
    public void Commit(ICatalog catalog)
    {
        List<(TableIdentifier Id, TableState State)> changed;
        lock (_gate)
        {
            changed = _tables.Where(kv => kv.Value.HasBranch).Select(kv => (kv.Key, kv.Value))
                .OrderBy(t => t.Key.ToString(), StringComparer.Ordinal).ToList();
        }
        var published = new List<TableIdentifier>();
        for (int i = 0; i < changed.Count; i++)
        {
            var (id, state) = changed[i];
            try
            {
                Publish(catalog, id, state);
                published.Add(id);
            }
            catch (Exception e)
            {
                foreach (var (rest, _) in changed.Skip(i))
                {
                    RemoveBranch(catalog, rest);
                }
                string before = published.Count == 0
                    ? string.Empty
                    : $" The transaction's changes to {string.Join(", ", published)} were committed before it (Iceberg " +
                      "commits each table on its own).";
                throw new InvalidOperationException(
                    $"ewiceberg: transaction conflict on {id}: {e.Message} Nothing of this transaction was committed to " +
                    $"{id}; retry the transaction.{before}", e);
            }
        }
    }

    private void Publish(ICatalog catalog, TableIdentifier id, TableState state)
    {
        var append = state.Appended.Count > 0 && state.Resolver is { } resolver ? new AppendFiles(resolver) : null;
        foreach (var file in state.Appended)
        {
            append!.AppendFile(file);
        }
        if (!catalog.LoadTableAsync(id).GetAwaiter().GetResult().Metadata.Refs.ContainsKey(Branch)
            && state.Appended.Count == 0 && !state.RowLevel)
        {
            return; // wrote nothing to an empty table (an INSERT of no rows): engineered-wood made no branch
        }
        catalog.CommitWithRetryAsync(id, async (m, ct) =>
        {
            if (!m.Refs.TryGetValue(Branch, out var head))
            {
                throw Conflict($"its branch {Branch} is gone");
            }
            if (head.SnapshotId == state.Base || m.CurrentSnapshotId == state.Base)
            {
                // nothing on the branch, or main still where the branch started: main becomes the branch head
                var published = head.SnapshotId == state.Base ? m : SnapshotRefs.PublishBranch(m, Branch);
                return SnapshotRefs.RemoveRef(published, Branch);
            }
            if (!state.RowLevel && !state.Read)
            {
                // only appended, never read: the files go onto the new main, as a plain INSERT's would
                var appended = append is null ? m : await append.ApplyAsync(m, ct).ConfigureAwait(false);
                return SnapshotRefs.RemoveRef(appended, Branch);
            }
            throw Conflict("another writer committed to it since this transaction " +
                           (state.RowLevel ? "changed rows of it" : "read it"));
        }).GetAwaiter().GetResult();
        Log.LogDebug("iceberg {Table}: transaction branch {Branch} published", id, Branch);
    }

    /// <summary>ROLLBACK: the branches go, and the tables the transaction created are dropped (best effort).</summary>
    public void Rollback(ICatalog catalog)
    {
        List<TableIdentifier> branches;
        List<TableIdentifier> created;
        lock (_gate)
        {
            branches = _tables.Where(kv => kv.Value.HasBranch).Select(kv => kv.Key).ToList();
            created = _created.ToList();
        }
        foreach (var id in branches.Where(b => !created.Contains(b)))
        {
            RemoveBranch(catalog, id);
        }
        foreach (var id in created)
        {
            try
            {
                if (catalog.TableExistsAsync(id).GetAwaiter().GetResult())
                {
                    catalog.DropTableAsync(id).GetAwaiter().GetResult();
                }
            }
            catch (Exception e)
            {
                Log.LogWarning(e, "iceberg {Table}: ROLLBACK could not drop the table the transaction created", id);
            }
        }
    }

    private void RemoveBranch(ICatalog catalog, TableIdentifier id)
    {
        try
        {
            if (!catalog.LoadTableAsync(id).GetAwaiter().GetResult().Metadata.Refs.ContainsKey(Branch))
            {
                return;
            }
            catalog.CommitWithRetryAsync(id, (m, _) => new ValueTask<TableMetadata>(
                m.Refs.ContainsKey(Branch) ? SnapshotRefs.RemoveRef(m, Branch) : m)).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            Log.LogWarning(e, "iceberg {Table}: could not remove the transaction branch {Branch}", id, Branch);
        }
    }

    // Raised inside a commit's update (not retried there), and worded by Commit.
    private static CommitValidationException Conflict(string why) => new($"{why}.");

    // Raised by a statement: the transaction cannot go on.
    private static InvalidOperationException TxnConflict(TableIdentifier id, string why) =>
        new($"ewiceberg: transaction conflict on {id}: {why}. Retry the transaction.");
}
