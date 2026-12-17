# 10 — An Iceberg source for `ivm_delta` through v3 row lineage (design draft, 2026-12-17)

> **Status: BUILT (2026-12-17), see §8; §3 is corrected there (new files are told by path).** The idea is the user's
> (2026-12-17): require Iceberg v3 row lineage, and use
> `_row_id` and `_last_updated_sequence_number` as the watermark. This note works it out as a Z-set change feed for
> `ivm_delta` (doc 09). Evidence tags as in the other reports: READ / DOCUMENTED / MEASURED / INFERRED.

## 1. Why Iceberg needs this at all

Iceberg has no counterpart to Delta's change data feed. A Delta writer puts the changed rows of a commit into change
files (`_change_data/`); `delta.changes` reads them. Iceberg records changes only as the difference between two
snapshots: data files added and removed, and delete files (position deletes, equality deletes, v3 deletion vectors).

- Iceberg Java has `IncrementalChangelogScan` (task kinds: added rows, deleted data file, deleted rows), and Spark
  builds `create_changelog_view` on it (insert / delete / update_before / update_after; updates only with
  identifier columns, which also cancel rows that a copy-on-write rewrite carried over unchanged). DOCUMENTED.
- Snapshots with delete files (merge-on-read) were long out of reach of the changelog scan; Palantir still documents
  that limit, and the work ran through Iceberg PR #10935. Its state in Iceberg 1.10 is NOT checked.
- engineered-wood (pin `5921d7f9`) has no changelog or incremental scan. READ: its `ManifestEntry` (status, snapshot
  id, data and file sequence number), `DataFile.FirstRowId` and the manifest readers are public. Reading the history
  since a snapshot exists only internally (`ConflictValidator`, for commit validation).
- What fabricator measured about row lineage (docs/iceberg-provider.md, branch `exp/iceberg-ew`): `_row_id` and
  `_last_updated_sequence_number` of every v3 state of the Spark, iceberg-rust and iceberg-go corpora read equal
  through engineered-wood (48 of 48); engineered-wood's own writes keep every surviving row's `_row_id` through
  DELETE / UPDATE / MERGE. DuckDB's iceberg extension reads `_row_id` for 11 of 12 Spark v3 tables.

## 2. The idea

Require a v3 table (row lineage is part of v3). The cursor is a SNAPSHOT: its id, and its sequence number `S`. A run
reads from the cursor snapshot `s1` to the pinned current snapshot `s2` of the table's main branch (`s2` must
descend from `s1`).

Row lineage gives every row two values (DOCUMENTED, the v3 spec's writer rules):
- `_row_id`: assigned once from the data file's `first_row_id` + position, and kept when a writer copies the row
  into a new file unchanged;
- `_last_updated_sequence_number`: the sequence number of the snapshot that last changed the row. A writer that
  copies a row unchanged keeps it; a changed row gets null in the file, which a reader fills from the file's data
  sequence number.

## 3. The change between `s1` and `s2` as a Z-set

**+1 (new row versions):** the live rows of `s2` with `_last_updated_sequence_number > S(s1)`.
- Only files added after the cursor can hold such rows. ⚠ CORRECTED in §8: tell them by PATH (live at `s2`, not at
  `s1`), not by "data sequence number `> S(s1)`": a compaction may commit its files with the data sequence number of
  the snapshot it started from (engineered-wood's and Java's rewrite do), and the ids those files carry over must
  still cancel the old copies.
- In those files, rows a rewrite carried over unchanged keep their old `_last_updated_sequence_number` and fall out
  of the filter. A compaction therefore adds nothing.
- `s2`'s deletes apply (only live rows count).

**−1 (old row versions, deleted rows):** the rows that were live at `s1` and are not live-and-unchanged at `s2`.
Candidates are found from metadata:
- (a) rows of data files live at `s1` and removed by a snapshot in `(s1, s2]` (copy-on-write, compaction, overwrite);
- (b) rows of data files live at both snapshots, newly masked by a delete added in `(s1, s2]`. For a deletion vector
  this is `s2`'s vector minus `s1`'s; for position deletes, those with a data sequence number `> S(s1)`.

A candidate whose `_row_id` is live in `s2` with `_last_updated_sequence_number <= S(s1)` was moved unchanged and is
dropped. The values of the rest are read from `s1`, whose files still exist as long as the snapshot has not been
expired.

An UPDATE is then a −1 of the old version (from `s1`) and a +1 of the new one (from `s2`). A Z-set needs no pairing by
`_row_id`; the id is only used to drop the unchanged moves.

**Robust to an imprecise writer:** a writer that gives an unchanged row a new `_row_id` or a new sequence number only
produces a −1 and a +1 of identical values, which cancel in the Z-set. The result stays exact; only the work grows.

What exactness rests on:
- a `_row_id` is never reused for a different row (the spec's `first-row-id` ranges);
- a writer that CHANGES a row does not keep its old sequence number (a spec violation, which would lose the change).

**A shortcut:** a snapshot whose summary says `operation = replace` (compaction, rewrite of data files) by contract
changes no data. A window made only of such snapshots can be skipped without reading a file, as Delta's
`dataChange = false`. Whether every writer keeps that contract is INFERRED, not measured; the read in §3 gives the
right result either way, so the shortcut can be switched off.

## 4. Refused or reset (first version)

- A table below v3: no lineage. A v2 window made only of `append` snapshots could still be read (every added row is a
  +1); anything else on v2 is refused.
- Equality deletes in the window (Flink and other streaming writers): the −1 would mean matching every older row
  against the delete keys. Refused at first.
- `s1` expired (`expire_snapshots`): reset with the reason, as for a Delta source whose version is gone.
- The table dropped and created again (another `table-uuid`), or `s2` not a descendant of `s1` (a rollback, a
  replaced branch): reset.
- An upgrade from v2 to v3 inside the window: rows written before the upgrade only get lineage values with their
  next write (DOCUMENTED by AWS). Reset across the upgrade.
- Schema evolution: rows of `s1` are read with `s2`'s projection by field id. A column added since reads as its
  `initial-default` or null.

## 5. Where it could be built

1. **`ewiceberg` (Fabricator.Iceberg, opt-in):** a table function `<cat>.iceberg.changes(table, from := <snapshot>,
   to := <snapshot>)` with `_change_type` and the row values, built on engineered-wood's public manifest API, and an
   `IcebergSource` in `Fabricator.Ivm` reading it like `delta.changes`. Recommended first: everything it needs is
   public.
2. **engineered-wood upstream:** an incremental changelog scan driven by row lineage. The history reading exists
   internally (`ConflictValidator`). This is an issue for upstream; posting it is the user's call.
3. **DuckDB's iceberg extension:** not checked whether it exposes `_last_updated_sequence_number` and snapshot
   ranges; it reads `_row_id` (§1).

A UniForm table (a Delta table with Iceberg metadata) already has a change feed on its Delta side; the converter
maps Delta's row tracking onto `_row_id` and `_last_updated_sequence_number` (READ: engineered-wood
`IcebergUniversalFormatConverter`). OneLake's virtual Iceberg tables (converted from Delta by XTable) are v2 without
lineage; their source should be the Delta side.

## 6. How it would be checked

- Truth as in doc 09: after every run, the view equals the view recomputed over the table `AT (VERSION => s2)`
  (EXCEPT ALL both ways).
- Writers:
  - engineered-wood (copy-on-write and merge-on-read DELETE / UPDATE / MERGE, a compaction);
  - DuckDB's iceberg extension (its deletion vectors);
  - the Spark v3 corpus states.
- Mutants:
  - no sequence-number filter on +1 (a compaction counts every row twice);
  - no `_row_id` drop on −1 (the same);
  - deletion vectors not diffed (a second DELETE in the same file retracts the first one's rows again).

## 7. Open questions

- Does Iceberg Java's changelog scan read delete files in 1.10 (PR #10935)? It would be the reference to compare
  with.
- Which writers keep `_row_id` through an UPDATE (Spark copy-on-write does, by the spec's rule; DuckDB's writer and
  engineered-wood's merge-on-read UPDATE: measured for engineered-wood only, §1). For exactness it does not matter
  (§3); for the amount read it does.
- Cost of reading `s1`'s rows for −1 on a large rewrite that is not marked `replace`.

## 8. As built (2026-12-17)

**fabricator** (branch `feat/ewiceberg-changes` in `fx-v2-pick`, docs/iceberg-provider.md §0n): an `iceberg` function
schema on every ewiceberg catalog with `iceberg.changes('ns.t', start_snapshot_id := s1 [, end_snapshot_id := s2])`
(insert/delete rows with `_row_id` and `_last_updated_sequence_number`), `iceberg.snapshots`, `iceberg.metadata` and
`iceberg.rewrite_data_files`. §3 is implemented as written except that the new files are those live at `s2` and not at
`s1` (by path), and a file live at both counts as changed when the set of delete files applying to it differs; the
`replace` shortcut is not built. Gate `verify_ewiceberg_changes` (347): copy-on-write and merge-on-read, writes by
engineered-wood and by DuckDB's iceberg extension, a compaction, a schema change; exact feed after every snapshot plus
the Z-set check against DuckDB's extension. Four mutants caught, among them "new files by sequence number", which only
the compaction exposes: with it, a compaction read as every row deleted.

**ivm_delta** (`Fabricator.Ivm/IvmIcebergSource.cs`): a source whose catalog has `iceberg.changes` is an
`IcebergSource`. Cursor: the current snapshot id (`_ivm_cursor.sources.<alias>.snapshot`; null while the table has no
snapshot, and the first snapshot after that is read whole). Identity: the table uuid (a table dropped and created again
resets with that reason). Invalidated: a cursor snapshot no longer on the current lineage (expired or rolled back).
Reset reads `AT (VERSION => snapshot)`; a run reads `iceberg.changes` from the cursor to the pinned snapshot. A source
below format version 3 is refused. Gate `test/verify_ivm_iceberg.test` (224, gated `FABRICATOR_IVM` +
`FABRICATOR_EWICEBERG`, the iceberg rig): a join + GROUP BY view over a merge-on-read and a copy-on-write table, writes
by ewiceberg and DuckDB's iceberg extension, no change, a compaction, two deletes in one file, a recreated source, a
v2 source refused, a source empty at its first run; after every run the target equals the view recomputed by DuckDB's
iceberg extension at the reported snapshots. Mutants caught: the first rows after an empty source dropped, no identity
(the reset reason changes), deletes dropped.

Not measured: equality deletes, a table upgraded from v2, an expired cursor snapshot (no expire function exposed yet),
the cost of a large compaction window, Fabric's OneLake Iceberg catalog as a source.
