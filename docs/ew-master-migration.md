# Migration: re-pin fabricator onto clast-project/engineered-wood master

Branch: `migrate/ew-clast-master` (off `main`). Status: **COMPLETE (2026-07-22) — pin moved to
`fabricator-patches` @ `7fecc2b` (pushed), 49/49 suites green, live OneLake/Spark validated.
Remaining: merge this branch to `main` (user's call) + the Curt upstream bundle.**

> **This is a SNAPSHOT of that migration, not the current patch set.** Two upstream bumps on 2026-07-26
> shrank the patches from 8 to 4 by diff (four were reimplemented upstream), and the `0bfd020`
> DeltaFilePruner-public patch named below was RETIRED and replaced by a real `DeltaTable.PlanFiles`
> API. CLAUDE.md's "EW BUMP" + "`PlanFiles`" subsections are the live record; read this one for the
> original migration's reasoning only.

## Compile-stage outcome (supersedes the dry-compile inventory below)

The dry compile had been SHALLOW — the real build surfaced 8 causes, 3 of which needed **additive EW
patches** (the anticipated "fabricator patches on top of clast master" model). EW branch
**`fabricator-patches`** (= `e48f449` + 2 commits, local): `0bfd020` DeltaFilePruner → public;
`6ddfcc1` CreateAsync/OpenOrCreateAsync gain `configuration` (merged into commit-0, `delta.enable*`
keys enable + declare their features — incl. NEW inCommitTimestamp/changeDataFeed derivation) +
`preAssignedSchema` (buffered-CTAS pre-assigned mapping) + OpenOrCreate gains `columnMappingMode`;
and WriteDataFilesAsync gains `materializedRowIds` (buffered-UPDATE stable-id bake, attached under the
DECLARED materialized column name, nullable — master's convention). EW Table.Tests 411/411 +
DeltaLake.Tests 210/210 green on the branch. Bridge-side (fabricator `d17db9a`): rewriter removal per
guide §1 (+ the UPDATE SQL-join substitution block deleted — EW's rewriteFile callback is the path;
the `UpdateByRowIdsAsync(RecordBatch updates)` host-join overload is a follow-up), UPDATE loses
`rowLevelRetry` (master CoW UPDATE aborts on conflict; DV DELETE keeps it), writer seam →
IAsyncEnumerable (first-batch peek + stream), **`VariantMarker`** (Bridge-owned `ew.variant_transport`
detector — master models variant as canonical `VariantType`, so the blob⇄struct TRANSPORT at the EW
boundary is an OPEN follow-up; expect verify_delta_catalog_variant red), WriteChangeDataFileAsync →
single CdcFile (buffered CDC on PARTITIONED tables re-guarded to autocommit — the fork's in-EW split
is gone), NoWarn EWDELTA0001/EWPARQUET0002 (fabricator IS the in-tree impl of the Experimental seams).
Authoritative upstream guide: `engineered-wood@e48f449:doc/pr4-to-master-migration.md` — written by Curt
FOR fabricator, with a 7-step checklist. This doc = the fabricator-side state + scoping results.

## Why now
Curt landed PR#4 parity on clast/master in 23 commits (`45cced1..e48f449`): row-tracking milestones 1–3
(+rebase; the write fence is now narrow — only rewrites of tables WITHOUT declared materialized column
names refuse, and `materializedRowIdColumnName` is honored → OUR tables pass), the complete
buffered-transaction seam (M-A..M-D3 incl. `SetSchemaAsync`), rowid DML with our fork's names +
`(ordinal<<40)|pos` encoding + the `_metadata.row_id` column, NEW host-join `UpdateByRowIdsAsync`
overloads (one source-compatible with our callback; one takes a RecordBatch of rowid+SET columns),
nested-field ALTER, CDF spec-conformance. The fork/adapter strategy is dead; direct retarget is on.

## Runtime-triage outcome (2026-07-21, sweep rounds 1–5) — near-complete

EW `fabricator-patches` grew to **e48f449 + 4 commits** (`0bfd020` pruner public / `6ddfcc1` create-config
+ preAssignedSchema + materializedRowIds / `2007c39` rowIdsOut + derived-id fallback + CoW-CDF capture +
plural `WriteChangeDataFilesAsync` + DV-aware CDF inference / `7981487` schema-evolved-compaction fixes:
name-matched `WidenBatch` [positional pairing RELABELED one column's data as another's — silent-corruption
class], per-batch reconcile in `CompactionExecutor`, rename-only array reuse in `ColumnMappingRecursive`).
EW Table.Tests 412/412 + DeltaLake.Tests 210/210. Bridge rounds (fabricator `bb10e5b` + `5c0e7e3` + this):
decimal widening via master's `DecimalOutput=Decimal128` read option centralized in
`DeltaWriter.ReadOptions()` (narrow Decimal32/64 corrupt the Arrow C crossing — the 10.4<>1.5 class, hit
~20 suites); UPDATE moved to the host-join `UpdateByRowIdsAsync(RecordBatch)`; **composed merge-on-read
UPDATE** from master's primitives (DV-delete compute + post-image `WriteDataFilesAsync` with original ids
+ CDF pre/post capture + one fused `CommitDataFilesAsync`) — restores the fork's MoR shape, feed
exactness, and id preservation; read-backs re-keyed on `rowIdsOut` (master yields NO trailing rowid
column — the old blind last-column drop was silently removing a USER column from CDC capture); two pins
updated to the master append shape (appends materialize nothing — readers derive baseRowId+position).

**FINAL SWEEP (2026-07-21): 48/49 delta files green, variant the ONLY red** (variant CLOSED in the
follow-up session — see "Variant transport port" below; the sweep is now 49/49). Full fork counts:
transactions 941, row_tracking_virtual 299, column_mapping 251, s3 161, native_write 147,
clustered_optimize 138, alter 116, nested_alter 100, copy_format 109, partition_overwrite 90,
changes 73, row_level 74 (with the abort pins), update 63, verify_delta 60, dv_default 58,
late_materialization 57, txn_version 51, + every other delta suite. Cross-provider spot-check green:
**verify_mssql_s3_polybase 252/252** (the SQL-Server↔S3-Delta full circle — protocol-1.0 CoW DML now
WITH CDF capture, identity slices, external-table DDL), with_options 68, SQL function suites
(scalar 26 / custom 89 / table 33 / procs 24 / global 63).

**`fabricator-patches` IS PUSHED to the fork** (cmettler/engineered-wood; the variant-port commits of
the follow-up session extend it — push on the next explicit "push"). The VARIANT TRANSPORT port is
**DONE** (see the section below), and the **LIVE OneLake/Spark spot-checks PASSED (2026-07-22)** —
see "Live spot-checks" below. Remaining before the pin move: the pin/gitlink move + CLAUDE.md
rewrite (EW workflow + the superseded fork-era notes) — the user's call.
Upstream-discussion bundle for Curt = the fabricator-patches branch + the design questions recorded
here (booleans-vs-configuration on CreateAsync; a separate entry point for preAssignedSchema; the
buffered remap-across-rewrite follow-up; whether the marker-keyed variant transport + the three
relabeling/width codec fixes belong upstream — the narrow-int corruption certainly does).

## Variant transport port — DONE (2026-07-21 follow-up session); the sweep is 49/49

**verify_delta_catalog_variant: GREEN at 144** (fork was 133; +11 = NEW positive coverage — see the
capability gain below). Ported the fork's `VariantTransport` onto master's canonical-`VariantType` flow
as EW `fabricator-patches` commits — the branch is now e48f449 + 7 (`ee7ee02` parquet narrow-int fix /
`a622297` pass-through source-field fixes / `7fecc2b` the variant transport; LOCAL, push on explicit
authorization) — adapted to master's architecture (the fork's INTERNAL representation
was the blob with conversion at the parquet codec; master's internal representation stays the canonical
`VariantArray` with conversion at the HOST boundary):

- **EW `SchemaConverter`**: `VariantTransportExtensionName = "ew.variant_transport"` +
  `IsVariantTransportField`; `FromArrowField` maps a marker-tagged BINARY → `variant` (top-level +
  struct-nested via the recursive field conversion; list/map inner markers rejected — the fork's
  degradation guard); `FilterArrowMetadata` also drops `ARROW:extension:*` (transport hints never
  persist into the Delta schema — fork parity).
- **EW `VariantTransport`** (ported, over master's `VariantArray`): `ToVariantArrays` (write ingress,
  marker-keyed — a no-op for canonical input, so master's own hosts/tests are unaffected) +
  `ToTransportBlobs` (read egress: `VariantArray` incl. shredded input, bare struct, and
  seam-delivered blob passthrough with marker re-tagging).
  **SHREDDING ITSELF IS NO LONGER HERE (2026-07-28 — Curt's gap 8, "a general-purpose passenger worth
  separating"):** both directions moved to the parquet layer's public
  `EngineeredWood.Parquet.Data.VariantShredding` (`TryShred` beside the pre-existing `Reassemble`), so
  **`Apache.Arrow.Operations` is off `DeltaLake.Table` entirely** — and at zero net cost, because
  `EngineeredWood.Parquet` already referenced it for shredded-read reassembly. `VariantTransport` now
  decodes/encodes blobs only (`Apache.Arrow.Scalars` rides along with `Apache.Arrow` core) and delegates
  the layout decision. Full record incl. the namespace-capture trap it exposed: CLAUDE.md
  "THE SHREDDING SPLIT".
- **EW `DeltaTableOptions.VariantTransportBlob`** (default false = canonical): selects the read
  direction; wired at the `ProcessFileBatchesAsync` coercion point (replaces `VariantColumnCoercion.
  Coerce` when set). The 4 write sites' CODEC branches call `ToVariantArrays` then re-apply the
  `EmitVariantLogicalType` policy; the `IDataFileWriter` SEAM branches pass blobs through untouched
  (the host writer produced the marker — it encodes the layout itself via the C++ ArrowTypeExtension).
- **Bridge**: `DeltaWriter.Options()` sets `VariantTransportBlob = true`; `VariantMarker.
  ToTransportSchema` (recursive `VariantType` → tagged BINARY) wraps the three EW-advertised schema
  returns (`GetSchema`/`GetSchemaAndRowTracking`/`GetSchemaAt`) + the buffered-ALTER
  `PendingArrowSchema`; the `EnsureVariantWritable` gates (nested placement, CDF) unchanged.
- **THREE more genuine master bugs found + fixed en route** (same silent-relabeling/width class as the
  compaction fixes): (1) `ValueWidener.WidenBatch` relabeled an UNCONVERTED column with the target type
  when `WidenArray` passed an unsupported pair through (the blob-vs-VariantType pair leaked a canonical
  extension label onto blob data → the seam writer's schema export failed registration); (2)
  `SchemaEvolution.BackfillMissingColumns` relabeled PRESENT pass-through columns with the expected
  field — now keeps the SOURCE field (only rebuilt/backfilled columns take the expected label); (3)
  **`ColumnChunkWriter` narrow-int corruption (pre-existing, variant-independent!)**: 1-/2-byte Arrow
  arrays (Int8/UInt8/Int16/UInt16 — Int32 parquet physical) were reinterpreted AT THE PHYSICAL WIDTH by
  the value extraction (dictionary + PLAIN + V2 encoders), packing four int8 values per int read —
  SILENT corruption whenever Arrow's 64-byte buffer padding hid the overrun (probed: a plain Int8
  column wrote "successfully" then failed to read back). Fixed at the one chokepoint
  (`WidenNarrowIntArray` in `WriteColumnCore`, beside the FLBA byte-reversal precedent); pinned by a
  new `NarrowIntColumns_RoundTrip` theory (dictionary + plain paths, min/max/null values). This very
  likely affected the FORK too (same encoder lineage) — TINYINT/SMALLINT Delta columns via the EW codec
  were simply never test-covered. Upstream-candidate material, all three.
- **CAPABILITY GAIN over the fork: pure-codec variant REWRITES work.** The fork gated codec-path
  UPDATE/CoW/OPTIMIZE on variant tables ("not supported yet" backstops); master's variant-native codec
  + the transport at its boundary handle them — the suite's gate pin flipped to positive coverage
  (codec MoR UPDATE incl. SET of the variant value + codec OPTIMIZE, all read back exactly).
- **New EW test `VariantTransportTests` (4)**: marker→variant schema mapping (+ no metadata pollution),
  transport-written → canonical readback (byte-exact `VariantArray`), canonical-written → transport
  readback (byte-exact blobs, SQL-null as null row), uniform-column shred + reassembly round-trip
  (value halves byte-exact; reassembly may re-encode metadata header flag bits — asserted accordingly).

**Gates (all green):** verify_delta_catalog_variant 144; EW DeltaLake.Table.Tests 416 + DeltaLake.Tests
210; extension regression at full counts — transactions 941, row_tracking_virtual 299, column_mapping
251, native_write 147, clustered_optimize 138, alter 116, nested_alter 100, native_read 88, changes 73,
struct_filter 67, update 63, temporal 63, verify_delta 60 (global fabricator_delta_scan, blob-form reads),
dv_default 58, late_materialization 57, decimal 47, optimize 40, native_write_streaming 29,
compaction_rowtracking 24, materialize_rowtracking 12. (EW Parquet.Tests: the parquet-testing corpus
submodule is NOT initialized in this checkout — its corpus-dependent tests fail on missing files
independent of any code change; A/B'd with the narrow-int fix stashed: 114 failed on BOTH sides —
zero new failures, +2 new passing NarrowInt pins with the fix.)

## Live spot-checks — FULL PASS (2026-07-22, workspace Test / LH, Fabric Spark via Livy)

Both directions, on the EW-master engine (fabricator-patches @ 7fecc2b), validation tables left on
LH for inspection (`sparkprobe verifymigration` re-runs the Spark half; sparkprobe's secret path was
fixed to the fabricator-extension repo root):

- **`lake.dbo.fabricator_mig`** (pure defaults: DV + row tracking + name mapping; native seams):
  our CTAS + INSERT + composed merge-on-read UPDATE + DV DELETE over OneLake → our
  `__delta_row_id`/`__delta_row_commit_version` readback shows id 2 with **row_id 1 preserved,
  version 3** and id 5 gone; **Spark reads the identical cut** (`_metadata.row_id` 0,1,2,3,5 /
  ver 3 on the updated row; DV-deleted row invisible); **Spark wrote back** (UPDATE id 3 — Spark
  itself preserved row_id 2 honoring our materialized declaration; INSERT id 7 → fresh row_id 8,
  correctly consuming the HWM past our post-image allocations) and **our provider re-read Spark's
  writes exactly** — both engines agree on every row id, byte-for-byte.
- **`lake.dbo.fabricator_migvar`** (VARIANT through the PURE EW CODEC — the new VariantTransport
  over OneLake, no native flags): create + insert (object/NULL/array/string) + **codec MoR UPDATE
  of the variant value** → our readback exact (incl. dot access + SQL-NULL semantics); **Spark
  decodes the codec-written files exactly** — `to_json` all rows, `variant_get` on the object AND
  on the MoR-updated value, `WHERE v IS NULL` matches only the SQL-NULL row.

**Open workstreams: NONE — the last one closed 2026-07-23.**
1. **Row-level rebase across rewrites — DONE (2026-07-23, EW-only, on `fabricator-patches`).** The
   regression was never missing machinery, only a missing ROUTE: clast master already ships the full
   stable-id remap as `RemapRowLevelDeletesAsync` (its "Layer 3 (B)", private, Spark-interop-validated)
   serving master's own autocommit/`DeltaTransaction` surfaces — the buffered surface's
   `RebaseDvDmlActionsAsync` just threw on a vanished path ("the explicit buffered remap-across-rewrite
   is a follow-up"). The fix routes that case through the existing remap: vanished touched paths are
   collected as `DeleteDvEdit`s (row tracking required — without it the clean rewrite conflict remains),
   their staged DV pairs are dropped from the rebase, and the remap's new-file DV pairs are appended
   (they keep the new files' own `baseRowId` — no HWM impact). No Bridge/ABI change — the flush's
   rebase→check→commit loop is untouched (`CheckLogicalRebaseAsync`'s delete/delete check validates the
   REMAPPED removes against the same snapshot). The fork's bespoke `RemapRowsAcrossRewriteAsync` stays
   retired; buffered and autocommit now share ONE remap. EW `BufferedTransactionTests` +3
   (compose-through-compaction, same-row row-level conflict, no-row-tracking conflict; Table.Tests 421);
   `verify_delta_row_level_concurrency` back at the fork-era **70** (§5 buffered DELETE + §8 buffered
   UPDATE compose through a concurrent OPTIMIZE, §9 same-row-through-rewrite = the precise "row-level
   conflict"). This closes PR #4's "Known follow-up".

## Branch / working-tree state
- fabricator: `migrate/ew-clast-master` (this branch). **The pin IS moved** (2026-07-22): gitlink
  `7fecc2b` = fork `fabricator-patches` (pushed), `.gitmodules` `branch = fabricator-patches`.
  NOTE `main` still pins the fork lineage (`99e2c3a`) — checking out `main` needs
  `git submodule update` to flip the EW tree back; merge this branch to `main` to retire that.
- EW submodule working tree: branch **`fabricator-patches`** @ `7fecc2b` (= `upstream/master`
  e48f449 + 7), in sync with the pin.
- Parked EW branches (pushed to cmettler fork): `proto/metadata-dml` (`0db9507` — the _metadata RFC +
  prototype, revisit post-migration), `fix/vacuum-dv-orphans` (`1ecf28d` — fork-only; master's vacuum is
  already better). Local-only: `reconcile/clast` (superseded, deletable).
- fabricator `feat/delta-engine-contract` (`9b05f82`): parked — the IDeltaEngine seam is no longer needed
  for this migration (name parity ⇒ direct retarget), but that branch's `delta-engine-contract.md` per-op mapping
  table is the verified inventory of all 37 EW methods the Bridge calls — useful as this migration's checklist.

## Dry-compile result (Bridge vs e48f449, net8.0): 7 errors, 3 root causes — tiny
Everything else compiles as-is: rowid DML incl. `DeleteByRowIdsViaVectorsAsync`/`UpdateByRowIdsAsync`
(callback overload), `ReadAllWithRowIdsAsync`/`ReadRowsByRowIdsAsync`, `WriteDataFilesAsync`,
`CommitDataFilesAsync` with ALL named params, the rebase/compute methods, identity seams, nested ALTER,
`SetSchemaAsync`, `SetClusteringColumnsAsync`, `WriteChangeDataFileAsync`.

1. **`IDataFileRewriter` gone** (deliberate — guide §1): `NativeParquetDataFileRewriter.cs` (:31),
   `DeltaReader.cs` (:1961/:1968 — the options wiring), `DeltaGlobalTableFunction.cs` (:386 — options).
   → Checklist step 1: DELETE `NativeParquetDataFileRewriter` + the `DataFileRewriter` option wiring.
   The CoW DELETE/UPDATE read+transform moves into EW's rowid DML (the join stays in DuckDB); consider
   the new `UpdateByRowIdsAsync(RecordBatch updates)` overload for `ExecuteUpdate` (join result direct,
   zero substitution code).
2. **`RowTrackingRewrite` gone** (:67/:114 — the rewriter's record param): master preserves row-tracking
   ids through rewrites ITSELF (milestone 2) — our id-projection SQL is obsolete. Falls out with #1.
3. **`IDataFileWriter.WriteAsync` drift**: master takes `IAsyncEnumerable<RecordBatch>` (was our list).
   `NativeParquetDataFileWriter.cs` (:24) — small adapt (`.ToAsyncEnumerable()` or reshape RunCopy feed).

## Expected BEHAVIORAL deltas (compile-parity ≠ behavior parity) — what the sweep will surface
- **MoR UPDATE is gone** (`UpdateViaVectorsAsync` dropped; master's rowid UPDATE is CoW-only). Fabricator's
  autocommit UPDATE on DV tables changes shape: full file rewrite instead of DV-delete + small post-image
  append. Suites that PIN the MoR shape (dv_default 58 "append is small", update 63, row_tracking_virtual
  299 MoR sections) will fail on SHAPE, not correctness. Options per guide §2: accept CoW (ids preserved by
  milestone 2), compose MoR from `DeleteByRowIdsViaVectorsAsync` + post-image via
  `CommitDataFilesAsync(extraActions)` (the buffered path already composes this), or propose the additive
  `UpdateByRowIdsViaVectorsAsync` upstream (Curt invites it).
- **Variant marker**: our C++ (`fabricator_variant.cpp`) + EW-fork keyed the Arrow extension name
  `ew.variant_transport`; master uses its own variant extension registry (`VariantExtensionDefinition`) +
  `DeltaTableOptions.EmitVariantLogicalType`. Verify the extension NAME crossing the C ABI matches what the
  C++ registry expects — likely the first variant-suite failure to chase.
- **Clustered OPTIMIZE / ZCube**: `CommitDataFilesAsync(dataChange:, clusteringProvider:)` + `Tags` compiled,
  but the guide doesn't mention the clustering arc — verify verify_delta_clustered_optimize 138 end-to-end.
- **Row-tracking OCC caveat** (DeltaTransaction doc): a row-tracking table's staged work "aborts rather
  than rebase" on contention (baseRowId recompute not implemented) — the transactions racer sections
  (§6e etc.) may see aborts where the fork rebased. Fabricator default tables ARE row-tracking.
- **On-disk DV legacy fallback**: master REMOVED the legacy `_delta_log/`-located DV read fallback (their
  slice 2 note: "library never shipped"); any OLD local test tables written by our fork's pre-fix writer
  would be unreadable — irrelevant for fresh-provisioned suites.

## Run order
1. Fix the 3 compile causes (checklist 1–2 + the writer signature). Bridge builds.
2. `pwsh scripts/publish-managed.ps1`; C++ rebuild NOT needed unless ABI touched (it isn't — C#-only).
3. Full `verify_delta_*` sweep (docker rig + FABRICATOR_DELTA_WRITE_DIR; see CLAUDE.md test-env block).
   Triage failures against the behavioral-deltas list above; decide MoR (compose vs accept vs propose).
4. Live spot-checks: OneLake CTAS/DML + a Spark read (row-tracking preservation now via master's impl).
5. Move the pin: commit the submodule gitlink at e48f449 (or a cmettler-fork mirror of it — decide URL
   posture: .gitmodules currently points at cmettler; either mirror master to the fork or switch URL to
   clast-project), update CLAUDE.md (EW workflow section + status), retire stale notes.
6. Post-migration: revisit `proto/metadata-dml` (the parked _metadata RFC) + the additive
   `UpdateByRowIdsViaVectorsAsync` proposal.

---

## Staying in sync with an ACTIVE upstream — the working model (2026-07-28)

Both sides move now: Curt fixes general-purpose bugs and reimplements our patches; we add
Fabricator-shaped seams. Three bumps in, each easier than the last, the model that keeps the burden
low for both is **one branch we keep, offers we generate.**

### Measured divergence (2026-07-28, after merging clast master `b1de9d8`)

`git diff --shortstat upstream/master..HEAD` → **15 files, +3725 / −141**, 18 non-merge commits ahead,
**0 behind**. The shape is what matters:

- **~3,100 lines are NEW FILES + tests** (`FileRowSelection`, `MetadataPredicate`, `VariantTransport`,
  seven test files). These have produced **zero conflicts across four bumps** — a file upstream does not
  have cannot conflict. (`PlannedFile` left this list at the fourth bump: we adopted upstream's
  `PlanFiles` and deleted ours.)
- Only **five shared source files** carry our edits: `DeltaTable.cs` (the bulk, and the ONLY conflicted
  file in each of the four bumps), `DeltaTransaction.cs` (+171, the `Stage*` additions),
  `SchemaConverter.cs` (+50), `DeltaTableOptions.cs` (+15), and `DeltaFilePruner.cs` (+4, doc only).
- **143 deletions total** — we are almost purely additive, which is what makes the patch set offerable.

**Re-measured 2026-07-28 after the shredding split AND the `9669796` bump:** **20 files, +4680 / −143**, 26
non-merge commits ahead, **0 behind** — the insertion count went DOWN across a bump that added upstream code,
because conforming `_metadata`'s locator to his flat shape deleted more of ours than it added (no struct type,
no struct walking, no duplicated identity resolution). That is the shape of a patch set converging rather than
accreting. The split ADDED a shared file outside the Delta layer —
`EngineeredWood.Parquet/Parquet/Data/VariantShredding.cs` (+173) — and that is the point rather than a
cost: it is the file Curt asked for (gap 8), it removed `Apache.Arrow.Operations` from
`DeltaLake.Table`, and it is the most independently-offerable thing in the set, since it touches no
Delta concept at all.

### The two branch roles

| branch | purpose | lifecycle |
|---|---|---|
| `fabricator-patches` | what the submodule pin tracks; our integration branch | **permanent.** Merge `upstream/master` periodically. **NEVER rebase or force-push** — published release tags pin shas on it (`v0.0.1-duckdb1.5.5` → EW `8aa7cfb`), and orphaning one makes a downloadable release unbuildable from source. |
| `offer/<feature>` | ONE upstream PR each: cut fresh off `upstream/master`, one curated commit | **disposable. Regenerate, never maintain.** |

**Why offers are generated, not maintained** — this is the load-bearing decision. Curt lands our patches
INDEPENDENTLY (three of eight by the second bump, two more by the third), so a long-lived offer branch
decays the moment he does. PR #4 went **48 commits behind** exactly that way, until its diff read as
deleting 17,150 lines of his own newer work. A branch generated on demand from the current
`fabricator-patches` is current by construction and costs a couple of minutes to recreate.

### Offer queue as of 2026-07-28 — five open, three to go

All five are **draft**, each cut fresh off `upstream/master` per generate-never-maintain, and each
**built and tested against PRISTINE upstream** (not merely against our tree) before opening:

| PR | offer | validated |
|---|---|---|
| [#6](https://github.com/clast-project/engineered-wood/pull/6) — **MERGED 2026-07-31** (`6745de0`) | variant shredding, write direction (his gap 8) | Parquet builds; +7 tests × {net8.0, net472}; all 17 `Variant*` green |
| [#7](https://github.com/clast-project/engineered-wood/pull/7) | `ReadAllWithMetadataAsync` — the `_metadata` locator | Table.Tests 643 × {net8.0, net472} |
| [#8](https://github.com/clast-project/engineered-wood/pull/8) | `StartTransaction(snapshot)` | 640 × 2 TFMs; **mutant** (ignore the arg) fails 2/4 |
| [#9](https://github.com/clast-project/engineered-wood/pull/9) | `StageAppTransaction` (idempotent-producer CAS) | 642 × 2 TFMs; **mutant** (drop the per-attempt check) fails exactly 1/6 |
| [#10](https://github.com/clast-project/engineered-wood/pull/10) | `StageDataFilesAsync` + `SetOperation` | 642 × 2 TFMs; **mutant** (ignore the identity bypass) fails 1/6 |
| [#12](https://github.com/clast-project/engineered-wood/pull/12) | **the isolation bound** on row-level reconciliation | 637 × 2 TFMs; **mutant** (ungate it) fails with *"No exception was thrown"* — upstream lets the second delete COMMIT under `Serializable` |
| [#13](https://github.com/clast-project/engineered-wood/pull/13) | `StageReadPredicate` / `StageWholeTableRead` | 640 × 2 TFMs; **two** mutants, each killed by its own test (1:1, neither covering for the other) |
| [#14](https://github.com/clast-project/engineered-wood/pull/14) | **`FileRowSelection`** — a DML key that fails loudly | 640 × 2 TFMs, and **all 636 of upstream's own tests pass through the rowid adapter**; **mutant** (loud error → silent skip) fails both path-keyed tests |

**Mutation-test every load-bearing claim ON THE OFFER BRANCH, not from our history.** It has paid for
itself three times: it produced the sharpest line in each PR body (*which* test carries the weight), and
on #10 a mutant **SURVIVED** — dropping `StatsWithLooseBounds` failed nothing, so the spec's
`tightBounds=false` on a DV-bearing add was unpinned in OUR suite too (fixed both places, EW `7639414`).

**Two integration findings that our tree HID** — the argument for splicing against pristine master rather
than assuming portability: (1) upstream builds `latestSnapshot` only when `rowLevel || rowTrackingEnabled`,
so #9's CAS had nothing to read on a plain append (surfaced as an NRE in the twin-producer test, not by
review; `hasAppTransactions` now joins that condition and the PR flags it as his call); (2) upstream's
`CommitDataFilesAsync` **already carries** the `identityValuesPreGenerated` bypass, so #10 argues literal
parity rather than new policy — checked before proposing, and it reframed the whole PR.

**~~Remaining three~~ — the first is DONE (both halves, #12 and #13, split on purpose so an API review cannot
hold up a correctness fix). Two remain, and the first needs SCOPING before it is started:**

1. ~~**Read declaration + the ISOLATION GATE**~~ — **SHIPPED as #12 (the gate) + #13 (the API).** The split
   was right: `ReadSet` already had `Predicates` AND `WholeTable`, so #13 is two public methods + a flag +
   one field, changing no semantics; #12 is ~2 lines changing them. The `#9 trick` worked for BOTH test sets
   (call `StartTransaction()` BEFORE the concurrent commit — the handle's own snapshot is then already the
   pre-concurrent version), so neither depends on #8.
2. **`FileRowSelection` — MEASURED 2026-07-28 as TOO BIG for one offer; scope it as below.** The whole
   surface is **33 references / 8 public-or-internal methods in `DeltaTable.cs` / a 491-line test file**, and
   three of those methods (`UpdateBySelectionViaVectorsAsync` ×2 + `UpdateBySelectionAsync`) belong to item 3
   rather than here. **Scope the offer to the minimum that carries the ARGUMENT:**
   - `FileRowSelection.cs` (the type, 38 lines — a `path → positions` dictionary, no Arrow shape);
   - **ONE** conversion: `DeleteBySelectionViaVectorsAsync` becomes the path-keyed core and upstream's
     `DeleteByRowIdsViaVectorsAsync` becomes a thin adapter over `SelectionFromRowIds`. That is the path the
     decisive test exercises;
   - `ResolveSelection` — the shared ordinal→path mapping, the LOUD error on a path that is not active, and
     the note that it materialises one `HashSet` per file (the copy-on-write loop probes
     `targets.Contains(abs)` once per ROW, so passing the caller's `IReadOnlyCollection` through compiles
     fine and silently binds those probes to LINQ's O(n) `Contains`);
   - **three** tests: the wrong-row test, the silent-loss test, and unknown-path-throws.
   **Lead with `OrdinalKeyed_AfterAConcurrentRemoveRenumbersTheSet_DeletesTheWRONGRow`** — silent WRONG DATA
   is the argument, and neither a range check nor `TransientRowAddress` can catch it. Pitch: *"the address
   type is right; the DML boundary needs a key that fails loudly."* ⚠ **Every fixture needs THREE files** —
   with one file the ordinal is always 0, so a single-file fixture cannot fail these tests. And the intended
   ordinal in the wrong-row test must be **1, not 2**: removing ordinal 0 shifts old ordinal 2 INTO slot 1,
   so aiming at 2 goes out of range while aiming at 1 hits the wrong file.
3. **`UpdateBySelectionViaVectorsAsync` — BUILT AND HELD (2026-07-29): `offer/mor-update` @ `ae17594`, one
   commit on top of `offer/file-row-selection`, NOT PUSHED.** Waiting on #14's verdict is about the KEY, not
   about having the work ready — so it is built, gated and parked; pushing it is one command whenever he
   rules. Gates: `MergeOnReadUpdateTests` (6) green on **net10.0, net8.0 AND net472**, Table.Tests **646** on
   all three (upstream's own + #14's 6 + these 6), build 0 warnings, and **mutation-tested** — passing
   `materializedRowIds: null` kills exactly `PreservesTheStableRowId` and no other test, so the capability
   claim is load-bearing and isolated. Diff vs master: **+907/−25** across 4 files, of which #14 is
   +250/−19; this commit alone is **+555/−6**.
   **THREE findings from actually porting it, none of them in the scope note:**
   - **The tests could NOT be ported.** Ours read through `ReadMetaAsync` → `ReadAllWithMetadataAsync`, which
     is offer #7 and not on this branch. Rebuilt on upstream's OWN surfaces instead —
     `ReadAllWithRowIdsAsync` + `PlanFiles` for the locator (`_ew_row_address` → ordinal → path) and
     `ReadAllWithRowTrackingAsync` for identity — which is better for the offer anyway: it demonstrates the
     feature against his API, not ours.
   - **It needed ONE MORE re-key than the note said**, and this is the load-bearing discovery: our tree's
     `ComputeDeletionVectorActionsAsync` is selection-keyed, but #14 deliberately left it ordinal-keyed
     (#14 converts only the DELETE). A path-keyed UPDATE that converted its selection BACK to ordinals to
     compute its mask would defeat its own argument, so the offer adds a `FileRowSelection` overload. Kept
     strictly additive: upstream's body became a shared `ComputeDvActionsForFilesAsync` (everything after a
     file is identified is independent of how it was named), the ordinal-keyed public signature and its
     documented skip-out-of-range leniency are untouched, `DeltaTransaction` is untouched, and upstream's
     **11 ordinal call sites** cover the old form unchanged.
   - **One public API DROPPED from the offer:** our `WriteChangeDataFilesAsync` (public, partition-aware) was
     verified BEHAVIOURALLY IDENTICAL to upstream's internal `WriteChangeDataFilesForAsync` — independent
     convergence, like the `configuration` parameter — so the CDF capture calls HIS. His shape is better here
     too: it takes the snapshot explicitly, which this path already holds.
   **Historical scope note (what was expected before building):** ~184 lines
   (two overloads + core) and it TAKES a `FileRowSelection`, so its branch must stack on #14 rather than cut
   from master. That is the real reason to wait rather than a context one: **#14 asks him to accept that key,
   and building a new OPERATION on a key he has not judged means rebuilding it if he prefers a different
   one.** When it goes: cut off `offer/file-row-selection`, say plainly in the body that it contains #14's
   commit, and lead with the fact that it is the one genuine CAPABILITY gain — the one genuine CAPABILITY gain, and his own landing notes record
   merge-on-read UPDATE as **unowned** upstream after the PR rewrite dropped it. Offer it last but flag that
   status, since it is the only item filling a hole he has named.

### Why per-feature and not one draft

He triages by **who each gap serves** (`doc/upstream-landing-notes.md` upstream) and lands the
general-purpose ones immediately. One omnibus PR forces all-or-nothing review; separate ones let him
take what he wants now and leave the Fabricator-shaped seams — which is how he already behaves. Keep
PR #4 open regardless: upstream's own notes reference it.

### Two habits that keep OUR side cheap

1. **Stay additive.** 141 deletions is the number to protect. A deletion in our diff turns an offer
   into "I removed your API", the least upstreamable shape there is, and it becomes a permanent conflict
   point against an active upstream.
2. **Prefer a NEW FILE over editing `DeltaTable.cs`.** Every new file we added has cost zero merge
   conflicts; `DeltaTable.cs` has been the single conflicted file in all three bumps. When a feature can
   live beside it rather than inside it, that is worth real weight.

### Bump checklist (what the three bumps converged on)

1. `git fetch upstream` → read the commit SUBJECTS **and the doc hunks** — an absorbed semantic may
   announce itself only in documentation (the caller-supplied materialized-name semantic did exactly that).
2. `git merge-tree --write-tree --merge-base=$(git merge-base HEAD upstream/master) HEAD upstream/master`
   to predict conflicts before touching the tree.
3. Merge; resolve **by class** (take upstream where it reimplemented us — its version has been better
   every time; keep ours where it is genuinely absent upstream; combine where both improved one line).
4. Watch for **auto-merged duplicates**: our code that sat OUTSIDE a conflict hunk can end up saying the
   same thing twice beside upstream's. Markers show textual DISAGREEMENT, not redundancy. Two kinds, and
   the second is the dangerous one:
   - a duplicate **declaration** → `CS0128`/`CS0111`, the compiler catches it (bump 3: `dvEnabled`);
   - a duplicate **STATEMENT** → nothing catches it (bump 4: upstream moved the materialized-row-id
     re-attach later in `WriteDataFilesAsync`, our old placement stayed, and the id column was appended
     TWICE; `AddRowIdColumn` appends unconditionally, so every materialized file would carry two
     identically-named `__delta_row_id` columns. **EW Table.Tests was 656/656 green with it present** —
     a reader resolving by name gets a correct value from one of the two copies).
5. **After taking a method wholesale from upstream, diff it against upstream's copy and require
   byte-identity.** That is what found the duplicate above. Any surviving difference must be one you can
   name — ours are `RebaseDvDmlActionsAsync` (path-keyed) and `ReadRowsByRowIdsAsync` (our derived-id
   fallback, which upstream measured redundant in ITS tree and we keep as defensive).
6. **On any upstream COLUMN-NAME rename, grep the Bridge for string-keyed column lookups.** The compiler
   cannot see them, and the C ABI hides the mismatch: `ScanCodec` declares its stream schema with OUR
   names while the batches carry EW's, and `arrow_ingest` reads the DECLARED schema then works
   positionally — so DuckDB is unaffected and the hermetic tier passes. Bump 4's `_metadata.row_id` →
   `_ew_row_address` rename surfaced in exactly ONE place, `ExternalTableRouting`'s
   `b.Schema.GetFieldIndex` (service tier only). Fix at the source so declared and actual schemas agree,
   and reference a constant rather than a literal.
7. Verify both directions: our patches still present, upstream's new work arrived, superseded code gone.
8. Gate: EW suites × all three TFMs, then fabricator hermetic + service. **Unchanged fabricator counts
   are the signal** that the bump is behaviour-neutral for what we pin.
9. Verify every historically-pinned EW sha is still an ancestor — especially any a PUBLISHED release depends on.


---

## PENDING BUMP — upstream landed ALL FIVE #15 slices in one day (measured 2026-07-31, NOT started)

**Read this before touching the pin.** This is the largest bump of the five so far, and it lands squarely on
the file our patch set is most concentrated in. Every number below is measured (`git merge-tree`, `git diff
--stat`, public-name diffs, call-site greps with a zero control), not estimated.

**Where we are:** pin `5272681` on `fabricator-patches`; merge-base with `upstream/master` is `7ab5d4f`.
Upstream is **8 commits ahead**; we carry **39 commits** on top (`git cherry` counts 31 by patch-id).

| upstream commit | slice / subject |
|---|---|
| `e314af5` #22 | slice 4 — `Stage*` / `Require*` / `Declare*` split (a precondition and an effect shared a prefix) |
| `6f3033e` #21 | slice 5 — a transaction validating against the latest version validates nothing |
| `c66a55e` #20 | slice 3 — an identity table's appends could not be staged |
| `98407ea` #19 | slice 1 — eight read methods collapse into one |
| `db45c82` #18 | slice 2 — four places could address the wrong file (the stale-ordinal sites) |
| `8054040` #17 | shredded-variant output measured against Spark, DuckDB and pyarrow |
| `f0fea65` #16 | shredding becomes a caller decision, one batch at a time |
| `6745de0` #6 | **OUR variant-shredding PR, merged** (authored "Christoph") |

Curt's decisions on #15, both in our favour: **open question 1 resolved** — `ReadAllAsync` /
`ReadAtVersionAsync` STAY as thin wrappers (verified present in master, so our 4 call sites on them are
safe); **open question 4 (the transaction-level exemption opt-in) DEFERRED** by him until slices 1–5 are in
— so that thread is parked by upstream, not by us, and the measurement stays recorded in the issue body.
Build order he published: **2, 1, then 5 and 3, with 4 whenever**. On our porting offer: *"I'll come back to
your porting offer once there is a branch worth porting against."*

### The cost, measured

`git merge-tree --write-tree` (no working-tree change) reports **4 conflicts**:
`DeltaTable.cs`, `DeltaTransaction.cs`, `Parquet/Data/VariantShredding.cs` (**modify/delete**), and
`test/…/VariantShreddingTests.cs` (add/add). Churn on the same files — upstream **+1325** lines in
`DeltaTable.cs` against our **+1165** in it; `DeltaTransaction.cs` +216 vs +188.

**15 public `DeltaTable` methods removed, 6 added, and our Bridge calls 12 of the removed ones across 24
call sites** (counted with a zero-control grep):

| removed upstream | our call sites | successor |
|---|---|---|
| `DeleteByRowIdsAsync` 3, `DeleteByRowIdsViaVectorsAsync` 2, `DeleteBySelectionAsync` 1, `DeleteBySelectionViaVectorsAsync` 1 | 7 | `DeleteRowsAsync(RowSelection, RowDeleteMode, rowLevelRetry, …)` |
| `UpdateByRowIdsAsync` 3, `UpdateBySelectionAsync` 1, `UpdateBySelectionViaVectorsAsync` 3 | 7 | `UpdateRowsAsync(RowSelection, rewriteFile, …)` |
| `ReadAllWithRowIdsAsync` 3, `ReadAllWithRowTrackingAsync` 1, `ReadAtVersionWithRowIdsAsync` 1, `ReadRowsByRowIdsAsync` 3 | 8 | `ReadAsync(DeltaReadOptions)` + `ReadRowsAsync` + `GetReadSchema(DeltaReadOptions)` |
| `WriteChangeDataFilesAsync` | 2 | **no direct successor — investigate** |

`DeltaTransaction` likewise: `SetOperation`, `StageAppTransaction`, `StageReadPredicate`,
`StageWholeTableRead` are gone; `RequireAppTransaction`, `DeclareRead`, `DeclareWholeTableRead` replace
them. The rename encodes a real contract difference, so it is not purely mechanical: `Stage*` = an EFFECT
(rebased and retried), `Require*` = a PRECONDITION (re-checked before EVERY attempt; violation throws
`InvalidOperationException` and is NOT retried), `Declare*` = a DECLARATION (widens the read set, subject
to isolation policy). Our buffered-DML code must land each call in the right one of the three.

**Unaffected, and worth knowing before pricing the work:** `PlanFiles` SURVIVED as public API upstream, and
`PlannedFile` took a **documentation-only** change — so our 8 `PlanFiles` call sites need nothing. The
removals above are mostly overload consolidation rather than semantic change, which is what makes 24 call
sites tractable.

### Two traps specific to THIS bump

1. **`git cherry` is useless here for finding redundant patches.** It reports 0 of our 31 as upstream — yet
   the shredding work demonstrably IS upstream (#6 is ours, merged), because #16 then reworked it and the
   patch-ids no longer match. Judge redundancy by READING, not by tooling. Concretely: the shredding patch
   we still carry is the modify/delete conflict, and it should be **dropped, not merged** — that removes a
   conflict rather than resolving one.
2. **Do not entangle this with unrelated work.** The Fabric-API commits sitting unpushed when this was
   measured have nothing to do with EW; a bump this size wants its own branch and its own sweep.

### FIRST ATTEMPT — started 2026-08-01, merge ABORTED deliberately; five findings that change the plan

Branches exist and are the designated place to resume: **`bump/upstream-2026-08`** (EW, off
`fabricator-patches` at `cbe5bb6`) and **`bump/ew-upstream-2026-08`** (parent, off `v1.5-variegata`).
Both are EMPTY of commits — the merge was aborted once its true size was measured, because a
half-resolved merge sitting in a submodule across a session boundary is the state most likely to be
lost or half-repeated. Re-running `git merge upstream/master` reproduces the identical 4 conflicts;
what was expensive was the DECISIONS below, not the mechanics.

**1. The measurement UNDERCOUNTED: there is a second migration, roughly as large as the 24 call sites.**
Upstream's `RowSelection` (slice 2, #18) is the successor to our `FileRowSelection`, and
`FileRowSelection` is **GONE upstream** (`git grep` on `upstream/master` returns nothing). Ours is used
at **38 sites in EW `src/`, 5 in EW tests, and 5 in the Bridge** — none of which the original table
lists, because that table only counted removed `DeltaTable` METHODS. Budget for ~48 more edit sites.
Upstream's type is a strict superset in capability (`ByPath` / `FromLocatorColumns` /
`FromRowAddresses` / `Paths` / `PositionsFor`), so this is a rename-and-widen, not a redesign.

**2. Upstream EXPLICITLY DECLINED our row-level read exemption, and said what it would take.** This is
the one place where taking upstream wholesale silently REVERTS shipped behaviour of ours, so it is the
hunk to be most careful with. `DeclareWholeTableRead`'s own remark upstream reads: *"It is NOT
implemented here: today the declaration is honoured at both levels … if it is ever adopted it should be
an explicit per-transaction opt-in rather than an inference — a library must not claim on a host's
behalf that it read less than it declared."* Our branch DOES implement it, as an inference, in the
commit loop (`effectiveReads = rowLevel && isolation != Serializable ? reads with { WholeTable = false }
: reads`).

**⚠ CORRECTION (measured 2026-08-01): the claim that `verify_delta_row_level_concurrency` depended on it
was FALSE, and the suite has now been given the section that makes it true.** Mutation testing showed
every one of §1–§10 passing with the exemption REMOVED *and* with it INVERTED (`WholeTable = true`
forced) — with an env-gated tripwire throw proving the line is REACHED, so this was a real null result
and not a skipped code path. Two structural reasons, both properties of the suite rather than of the
feature: every scenario used a PUSHABLE predicate (`WHERE id = 2`), so the scan declares a PREDICATE and
never sets `ReadWholeTable`, and the exemption only ever drops `WholeTable`; and the fixture is ONE
file, so a racer can only touch a file the transaction also touched — which row-level resolution has
already put in `resolvedPaths`, and the checker skips those BEFORE consulting reads at all. **That skip,
not this exemption, is what makes §1–§9 compose** — a distinction worth keeping straight, because it is
the one that makes concurrent disjoint-row DML work.

**The exemption IS load-bearing, for a narrower case than advertised.** New §11 supplies what was
missing — a table with THREE files, a NON-pushable predicate (`id % 100 = 2` ⇒ `StageWholeTableRead`),
and a racer landing a `dataChange=true` remove on a DIFFERENT file (⇒ not in `resolvedPaths`). With the
exemption the buffered COMMIT lands; with `effectiveReads = reads` it fails with a conflict, and the
mutant fails at exactly that COMMIT and nowhere else. Suite 82 → 93.

So the decision above stands, but now on evidence rather than on an assumed gate — and the offer is much
stronger for it, since upstream's stated objection is partly that this is an inference *"a host cannot
observe from the outside"*. §11 is precisely an outside observation of it.

**DECISION, revised — adopt the OPT-IN DURING the merge rather than preserving the inference.** The
first call here was "keep our behaviour, redesign later", on entanglement grounds. That was too
cautious once the size was checked: `rowLevel` is only `rowLevelDeletes is { Count: > 0 }`, so the
opt-in is a field + a public property on `DeltaTransaction`, ONE condition in the commit loop
(the inference becomes the PRECONDITION rather than the trigger:
`_exemptRowLevel && rowLevel && isolation != Serializable`), and the Bridge setting it at the one flush
site that gets the behaviour implicitly today.

Three reasons it beats preserving the inference:

- **It touches the most contested file ONCE.** `DeltaTable.cs` is where upstream wrote +1325 lines
  against our +1165; resolving the hunk and then re-opening it for a redesign pays that cost twice.
- **It converts a behavioural MODIFICATION into an ADDITIVE patch.** That is the difference that
  matters for every future bump — and it removes this exact hazard, because a modification of
  upstream's own lines is what makes "take upstream wholesale" compile, pass most suites, and silently
  revert us. That nearly happened on the first attempt.
- **It is what upstream ASKED FOR**, so it is offerable, and an absorbed patch is one we stop carrying.

**The OFFER still has to wait for the bump to land**, per generate-never-maintain: an offer is cut off
`upstream/master`, and writing it against the pre-bump API means writing against methods upstream has
already replaced — the same mistake flagged for the isBlindAppend write half. Order: bump → opt-in
during resolution → offer cut from the result.

**Fallback, kept deliberately:** if upstream's restructured commit loop does not leave `effectiveReads`
in a shape where the gate drops in cleanly, preserve the inference exactly as today and correct
upstream's `DeclareWholeTableRead` remark on our branch so it describes what we actually do. Decide by
reading the merged loop, not in advance.

**3. Hunk-wise resolution is REQUIRED, not a matter of taste.** A plain `git checkout --theirs` on
`DeltaTransaction.cs` looks equivalent and is not: it discards our changes that auto-merged OUTSIDE the
conflict regions. Verified by resolving hunk-wise, then diffing against the `--theirs` content — they
differ, and the difference was real code of ours. Resolve with:
`awk '/^<<<<<<< HEAD/{s=1;next} /^=======$/{if(s==1){s=2;next}} /^>>>>>>> upstream\/master/{s=0;next} s!=1{print}'`

**4. Dropping the shredding patch is CONFIRMED safe, by measurement rather than by the commit subject.**
Upstream did not delete the file, it MOVED it (`Parquet/Data/VariantShredding.cs` →
`Parquet/VariantShredding.cs`, namespace `EngineeredWood.Parquet.Data` → `EngineeredWood.Parquet`) and
its surface is a superset of ours (adds `InferSchema`/`Shred`). For the add/add test conflict, upstream
has **11** tests to our **7** and **every one of our test names is present upstream** (`comm -23` on the
method names returns empty) — so `--theirs` loses no coverage. Our `VariantTransport.cs` calls
`VariantShredding.TryShred`/`.Reassemble` and will need the namespace updated.

**5. `StageActions`' extra `operation` parameter is ours and UNUSED** — the Bridge's single call site
(`DeltaCatalog.cs:3459`) passes one argument — so upstream's narrower `StageActions(actions)` can be
taken without a shim.

Everything else matched the measurement exactly: 8 commits, 4 conflicts, 30 hunks in `DeltaTable.cs`,
6 in `DeltaTransaction.cs`, and the hunks are the predicted overload consolidation
(`Delete*`/`Update*`/`Read*` families → `DeleteRowsAsync`/`UpdateRowsAsync`/`ReadCoreAsync`).

### SECOND ATTEMPT (2026-08-01) — merged, EW SRC BUILDS; the exact remaining mapping

Branch `bump/upstream-2026-08`: `50839f0` (merge + conflicts resolved) → `f496526` (src builds on
net10.0/net8.0/net472) → `9d616c9` (`ReadAllWithMetadataAsync` retired). **`fabricator-patches` is
untouched and nothing is pushed.** What is left is the EW TEST project, then the Bridge.

**FIVE auto-merge grafts were found in total, and every one differed from upstream by ONE LINE** — git
welded our method's body into upstream's method of the same name, so they read as correct and compile
or nearly compile. `StageRowDeletesAsync`, `BuildStagedAppendActionsAsync`, `DeleteRowsViaVectorsAsync`,
`ComputeDvActionsWithEditsAsync`, `ComputeDeletionVectorActionsAsync`. Each was replaced with upstream's
version WHOLESALE and diffed to byte-identity. **Never hand-merge these.** Also removed a duplicated
block in `CommitTransactionAsync` that would have emitted every `txn` action TWICE.

**The exemption is back as `DeltaTransaction.ExemptRowLevelFromWholeTableRead`** (default `false`),
consumed by `CommitOccAsync` via a defaulted parameter. ⚠ **THE BRIDGE DOES NOT SET IT YET**, so as of
`9d616c9` our shipped behaviour is DISABLED and `verify_delta_row_level_concurrency` §11 would fail.
The wiring is one line in `DeltaCatalog`'s flush, beside the existing `DeclareRead` /
`DeclareWholeTableRead` calls (~3483): `txn.ExemptRowLevelFromWholeTableRead = true;`. It was left until
after the Bridge's 24 call sites because the Bridge cannot compile against the new EW API before then,
and a flag wired into a non-building file is unverifiable.

**`FileRowSelection` is deleted** in favour of upstream's `RowSelection`. The recorded "38 src sites"
was wrong — it counted doc-comment mentions; there were NINE real occurrences. `RowSelection.ByPath`
takes exactly the dictionary our record wrapped; `Paths` / `PositionsFor` / `TotalPositions` cover every
use of `RowsByFile`.

**The remaining test migration is NOT a sed**, and the compiler proves it: our `Update*` returned
`(RowsUpdated, Version)` TUPLES while upstream's `UpdateRowsAsync` returns a plain `long` version, so
every `var (rows, _) = await …` site needs `rows` obtained another way (`selection.TotalPositions` where
the updater touches every selected row — check each, two sites in `MetadataColumnTests` at ~496 and
~590). The mapping, all in `test/EngineeredWood.DeltaLake.Table.Tests`:

| ours (gone) | upstream successor | note |
|---|---|---|
| `UpdateBySelectionAsync(sel, updater)` | `UpdateRowsAsync(sel, updater)` | returns `long`, not a tuple |
| `UpdateBySelectionAsync(batch)` | `UpdateRowsAsync(batch)` | locator-carrying batch form |
| `UpdateBySelectionViaVectorsAsync(…)` | `UpdateRowsAsync(…)` | upstream COLLAPSED MoR + CoW update into one entry point |
| `DeleteBySelectionAsync(sel)` | `DeleteRowsAsync(sel, RowDeleteMode.CopyOnWrite)` | tuple return survives |
| `DeleteByRowIdsViaVectorsAsync(ids)` | `DeleteRowsAsync(RowSelection.FromOrdinals(…, StaleAddressPolicy.Skip, …), RowDeleteMode.DeletionVector)` | needs the snapshot to resolve ordinals |
| `DeleteByRowIdsAsync(ids)` | same, `RowDeleteMode.CopyOnWrite` | |
| `ReadAllWithRowIdsAsync()` | `ReadAsync(new DeltaReadOptions { Metadata = DeltaRowMetadata.RowAddress })` | |
| `ReadAllWithRowTrackingAsync()` | `… DeltaRowMetadata.RowTracking` | |
| `ReadAllWithMetadataAsync()` | `… DeltaRowMetadata.Locator` | DONE in `9d616c9` |

One assertion also needs re-pointing: `MetadataColumnTests` ~637 asserts an error message names
`UpdateBySelectionAsync` as the alternative; upstream's message names the read option instead.

### THIRD ATTEMPT — DONE (2026-08-01). What the plan below did NOT predict

The bump is complete: EW `df4f918`, parent `597e97a` + the pin move. Everything in the order below
happened roughly as written. Four things did not appear in it at all, and they are the reusable part.

**1. `upstream/master` IS STALE — the branch is `upstream/main` now.** Upstream renamed it (`8caf8d8`,
"ci: follow the branch rename from master to main"), so a merge of `upstream/master` lands on a branch
upstream has moved off. The first merge here did exactly that and had to be extended by 12 commits
(4 code) afterwards. **`git fetch upstream` then read `upstream/main`, and do not trust a `master`
remote-tracking ref that still resolves.** `upstream/HEAD -> upstream/master` still points at the old
name locally, which is what makes this quiet.

**2. THE MERGE SILENTLY DROPPED ONE OF OUR PATCHES, and no test said so.** Conflict resolution took an
upstream region wholesale that contained `UpdateBySelectionViaVectorsAsync` — our MERGE-ON-READ UPDATE.
Upstream has no equivalent: `DELETE` has `RowDeleteMode.DeletionVector`, `UPDATE` always rewrites
(`UpdateRowsCoreAsync` → `RewriteRowsToNewFileAsync`). It was found by TRIPPING over it — the MoR tests
would not compile — and the reflex fix (point them at `UpdateRowsAsync`) would have converted five
merge-on-read tests into copy-on-write tests. **The audit that should have run first:** diff the PUBLIC
surface of the pre-merge `DeltaTable` against the merged one, then classify each absent method by
whether it existed in the MERGE BASE. That separates upstream's consolidation from our losses in one
pass — 14 absent, 10 upstream's, 3 ours-with-a-successor, 1 genuinely lost.

```bash
sig() { grep -oE '^ +public (async )?[A-Za-z0-9_<>,?\.\(\) ]+ [A-Za-z0-9_]+\(' \
        | sed 's/.* \([A-Za-z0-9_]*\)($/\1/' | sort -u; }
T=src/EngineeredWood.DeltaLake.Table/DeltaTable.cs
git show <pre-merge-sha>:$T | sig > /tmp/ours.txt
sig < $T > /tmp/now.txt
comm -23 /tmp/ours.txt /tmp/now.txt          # then check each against the MERGE BASE
```

**3. BUILDING THE BRIDGE is what finds the host's needs — reading the diff is not.** Two upstream
consolidations dropped things only a caller notices: `ReadRowsAsync` could no longer surface the
transient address (the host's row identifiers ARE that address, and the method exposes no absolute
position, so it cannot be reconstructed from outside), and the app-transaction precondition throws a
bare `InvalidOperationException` that cannot be told from any other commit-time failure. Both are back
as additive patches.

> **⚠ THE FIRST FIX WAS THE WRONG SHAPE, and finding out took one question.** I added a bespoke
> `rowAddressesOut` out-param, and assessed the resulting offer as the weakest of the three because
> upstream's doc points callers at `DeltaRowMetadata.Locator` instead. Asked whether the locator might
> already carry what we needed, I actually READ the enum — and **`DeltaRowMetadata.RowAddress` has been
> a first-class metadata kind the whole time**, emitting exactly the packed address as a column. The
> address was never missing from the library; it was missing from ONE read:
>
> | read | metadata support |
> |---|---|
> | `ReadAsync` | `DeltaReadOptions.Metadata` — all three kinds, as columns |
> | `ReadChangesAsync` | `DeltaChangeReadOptions.Metadata` — same |
> | `ReadRowsAsync` | **none** — instead `sourceRowTrackingOut`, a bespoke out-param DUPLICATING `DeltaRowMetadata.RowTracking` |
>
> So `ReadRowsAsync` was already the odd one out, and a second out-param beside the first made it
> worse. Rewritten as the `DeltaRowMetadata` parameter the other two reads take (`f9d1827`), mirroring
> `ReadCoreAsync`'s own helpers rather than a parallel path. That turned the weakest offer into the
> strongest — a consistency fix upstream can motivate without reference to us, justified by the enum's
> own words ("asking for two kinds costs ONE pass").
>
> **The lesson is narrow and repeatable: before adding a parameter, read the enum/options type the
> neighbouring methods already accept.** The bespoke out-param compiled, passed, and was defensible in
> isolation; it was only wrong relative to a convention sitting one file away.
>
> The Bridge adapts the column back to the out-param its own callers want, at the `ReadRowsByRowIds`
> seam — its buffered-UPDATE consumer indexes columns positionally against the pending schema, so a
> trailing metadata column would shift every index. Stripped BY NAME, never by position.

**4. A COMPILING BRIDGE IS NOT A MIGRATED ONE.** Two behaviour changes survived the compiler and were
caught only by the suites: upstream's `RequireAppTransaction` documents `expectedPrevious: null` as
"do not check", where OUR `fabricator_delta_set_transaction_version` means "must not exist yet" — a
replayed first batch would have gone from a failed CAS to an unconditional write, DUPLICATING DATA on a
user-facing exactly-once mechanism (fixed with an additive `requireAbsent`); and `SelectionFromRowIds`
is loud about an unresolvable ordinal, which is right for every DML path and wrong for the CDF
read-back, whose caller legitimately passes rows of this transaction's own pending files.

**And the reason the opt-in had a gate at all:** `ExemptRowLevelFromWholeTableRead` was wired LAST, and
until it was, nothing failed. `verify_delta_row_level_concurrency` §11 was written BEFORE the migration
for exactly that reason (82 → 93).

**`DeclareFilesRead` (#25) does NOT retire our exemption — I suggested it might, and that was wrong.**
The two solve different problems. Our whole-table declaration is made when a scan pushes NO predicate,
i.e. it genuinely read every file; declaring those files instead would keep the delete/read rule and
DROP the append rule, which is precisely the phantom-row protection `serializable` exists for — and
`serializable` is our catalog default since 2026-08-01. Upstream says as much in #25's own message
("it buys no protection against concurrent ADDS ... a host that also cares about phantom rows declares
BOTH"). The exemption is narrower and correctly scoped: WriteSerializable only, row-level DML only.
`DeclareFilesRead` remains available for a future scan that reads SOME files and wants precision.

### Suggested order when it is taken

**Updated after the first attempt** — the ordering below still holds, with the `FileRowSelection` →
`RowSelection` migration inserted BEFORE the Bridge call sites (the Bridge sites consume the type, so
doing it the other way means touching them twice), and EW building + its own suites passing as a
committable checkpoint before the Bridge is touched at all:

1. Merge `upstream/master` into `bump/upstream-2026-08`; take the shredding delete and upstream's test
   file (finding 4); resolve `DeltaTransaction.cs` and `DeltaTable.cs` hunk-wise (finding 3), taking
   upstream on every hunk — including the row-level exemption one, which is then RE-ADDED as the
   explicit opt-in rather than as our inference (finding 2, revised). Fallback if the restructured loop
   fights it: preserve the inference and fix upstream's remark instead.
2. Delete our `FileRowSelection` type and its duplicate `StageRowDeletesAsync` overload; migrate the
   38 EW `src/` + 5 EW test sites to `RowSelection` (finding 1).
3. Correct upstream's `DeclareWholeTableRead` remark on our branch so it describes what we actually do.
4. **Checkpoint: EW builds and EW's own suites pass on net472 + net8.0 — commit the merge here.**
   The Bridge is still broken at this point and that is fine; EW compiles standalone.
5. Migrate the 24 Bridge call sites + its 5 `FileRowSelection` uses → resolve `WriteChangeDataFilesAsync`
   → full `verify_delta_*` sweep → hermetic tier → fast-forward `fabricator-patches`, re-pin the parent.

Original wording, kept because the dependency reasoning in it is still the right one:
Drop the superseded shredding patch → merge `upstream/master` into `fabricator-patches` → migrate the 24
Bridge call sites (Delete/Update first: they share `RowSelection`, which slice 2 introduced and slice 5
consumes) → resolve `WriteChangeDataFilesAsync` → full `verify_delta_*` sweep. Then the standing rules from
this doc apply unchanged: **diff any method taken wholesale against upstream and demand byte-identity** (the
auto-merged duplicate-statement trap), **only the net472 leg proves a change offerable**, and **fast-forward
the pin, never force-push** (release tags pin EW shas).

## THE 2026-08-02 BUMP — DONE, pin `3b95599`. The cheapest bump so far, and it says why

Eight upstream commits the day after the last one: **#40, #41, #43, #46, #48, #49, #50 — and #39, which is
OURS, merged.** Five conflicted files, and every one of them sat exactly where one of our three superseded
patches was. Nothing else conflicted at all.

**That is the branch model paying out.** Three of the eight commits ARE our offers, taken and re-cut; the
conflicts were the cost of having them absorbed, not of having diverged. Total hands-on resolution: three
files taken wholesale, one property spliced back, two hunks merged by hand.

| upstream | what it does to us |
|---|---|
| **#43** | `expectedPrevious`/`requireAbsent` → the `AppTransactionPrecondition` union (None/Absent/Exactly/NotApplied). **Supersedes our #37, subsumes #38.** One Bridge call site |
| **#39 + #48** | `ReadRowsAsync` gains `DeltaRowReadOptions` and LOSES `sourceRowTrackingOut`. #39 is ours; #48 retired the out-param. One Bridge call site |
| **#40** | `GetLatestVersionAsync` now counts CHECKPOINT versions, not only commits |
| **#41** | four `_delta_log` walks per snapshot build → one |
| **#46 + #49** | `DeltaTransaction` gets `AbortAsync`/`IAsyncDisposable`; the six auto-committing paths collect their own orphans |
| **#50** | a write whose batch carries an UNDECLARED column is now refused |

### Resolution, and the two hunks a `--theirs` would have broken

Taken wholesale (upstream re-cut them better): `AppTransactionPreconditionException` + the precondition
validation, and `ReadRowsAsync`. Kept and spliced back onto upstream's file:
`DeltaTransaction.ExemptRowLevelFromWholeTableRead` (26 lines, 0 deletions).

**Two were BOTH-SIDES changes, where picking either side loses something silently:**
- `CommitOccAsync` — ours added `exemptRowLevelFromWholeTableRead`, upstream added the `written` ledger. It
  now takes both. `--theirs` drops our isolation exemption; `--ours` drops #49's orphan collection.
- `DeleteAsync` — ours added the `MetadataPredicate` lowering, upstream added `await using`. It now has
  both. (The lowered route reaches `DeleteRowsAsync`, which owns its own ledger under #49, so it needs no
  transaction of its own to clean up — worth stating, because the asymmetry looks like an oversight.)

**⚠ And ONE hunk auto-merged WRONG without conflicting.** Our `requireAbsent && expectedPrevious` mutual-
exclusion check was an addition relative to the merge base and upstream did not touch that exact text, so
git kept it silently — referencing two parameters that no longer exist. The compiler caught it here, but it
is the same auto-merge trap this doc already records, in a new place: **a conflict-free region inside a
conflicted method is not evidence of anything.**

### Our test that the TYPE SYSTEM retired

`RequireAbsentAndExpectedPrevious_Together_IsRejected` pinned that asking for both throws an
`ArgumentException`. With the union, the contradiction is UNREPRESENTABLE — no call can reach that throw.
Deleted, with the reason in the file. **A test whose failure mode the type system has made impossible is
not coverage; it would only assert that C# still has one parameter.** Distinguish this from deleting a test
because it became inconvenient — the behaviours it guarded are pinned by Absent/Exactly upstream.

### The migration the compiler could NOT have caught

`kv.Value.Expected is null` had to map to **`Absent`, not the union's `None`.** Both compile. `None` writes
UNCONDITIONALLY, so a replayed first batch of `fabricator_delta_set_transaction_version` would commit a
SECOND time and rewrite the recorded version with the same value — leaving nothing in the table to say it
happened. Same class as the last bump's `requireAbsent` finding, which is the point: **the precondition's
default is the dangerous answer, and it is what an unthinking migration picks.**
(`NotApplied` — Delta-Spark's monotonic rule — is a plausible third mode to expose later. It is a CONTRACT
change and does not belong in a bump.)

### `sourceRowTrackingOut`'s removal, and the mutation test that indicted the PAIRING

The out-param became `DeltaRowMetadata.RowTracking`, so both identities now arrive as COLUMNS in one pass
and `StripRowAddress` generalised to `StripMetadata`. Two things this had to get right:
- **Ask for RowTracking only when a caller wants it.** On a table WITHOUT row tracking the column form is
  REFUSED where the out-param quietly returned all-nulls (#48's whole argument). Our one caller allocates
  `sourceTrackingOut` only under `TxnDmlProfile.MaterializeRowIds`, so the conditions line up — but that is
  now LOAD-BEARING rather than incidental, and the code says so.
- **Strip every metadata column.** The buffered-UPDATE consumer indexes positionally, and since #50 an
  un-stripped column would be a REFUSED WRITE rather than the silent extra parquet column it used to be.

**The mutation test is the part worth carrying forward.** The rewrite sits on identity preservation across
an UPDATE, so a green suite was not enough. First attempt: mutate the stable-id read (`+1000`), run
`verify_delta_catalog_materialize_rowtracking` — **the mutant SURVIVED.** The tempting reading is "this code
is untested". It was the wrong suite. Instrumenting the branch with a hard throw settled it in one run:
`materialize_rowtracking` and `compaction_rowtracking` never reach it; **`verify_delta_row_tracking_virtual`
does** (line 70). Re-run there and the mutant dies at line 76, which asserts an updated row still carries
its ORIGINAL `__delta_row_id`. ⇒ **a surviving mutant indicts the PAIRING of test and code, not the code**,
and the suite whose NAME matches the feature was not the one that covers it.

### #50 does not fire on us, checked structurally rather than by a green run

The Bridge asks for metadata columns in exactly three places: two scan paths that rename the address to
DuckDB's rowid and hand it to DuckDB, and the read-back, which strips. There is no route by which a
metadata column reaches a write. (A green hermetic tier says the guard did not fire; the enumeration says
it cannot.)

### `await using` on the buffered flush — deferred out of the bump, then TAKEN as its own change (same day)

Held back from the bump on purpose ("rollback leaves invisible orphans for VACUUM" is documented
behaviour, and a bump is the wrong place to change behaviour), then done separately. ⚠ The dependency is
real: this line was UNSAFE at #46 — `CommitOccAsync` refreshed the snapshot AFTER the commit json was
durable and inside the same `try`, so a commit that LANDED and then threw still named its live files and
disposal would have deleted committed data. #49 empties the ledger the instant `WriteCommitAsync` returns.

**What it collects is narrower than "orphans", and the split is by WHO WROTE THE FILE.** Our eagerly-written
DATA files are written before the flush's transaction exists, and EW's provenance rule never collects a
host-written file — so §7 of [delta-transactions.md](delta-transactions.md) still describes them exactly.
What is collected is what EW's own writers stage during the flush, above all the **deletion vector of a
buffered DELETE**: `StageRowDeletesAsync` writes it before the precondition is judged.

**⚠ THE FIRST PROBE SAID THERE WAS NOTHING TO COLLECT, AND IT WAS VOID.** 100 rows, `DELETE … WHERE
id % 3 = 0`, refused commit: zero `.bin` files before and after — which reads as "this change is
pointless". EW stores a vector **INLINE in the commit json** below a 1 KB roaring-bitmap threshold, so a
small delete has no file to leak. At 500k rows the orphan appears and survives forever. **A cleanup whose
target is size-conditional cannot be probed at a convenient size** — the same "negative result is not a
measurement" rule, wearing the threshold as its disguise.

Gate: `verify_delta_txn_version` §9 (51 → **65**), mutation-tested — reverting to `var` fails exactly the
"the vector is GONE" assertion and nothing else. It asserts ZERO vectors BEFORE the refused flush as a
positive control, so the later zero cannot be read as "never written", and its comment says the delete must
exceed the inline threshold or the section passes while testing nothing. Hermetic floor 5640 → **5654**.

### `MetadataPredicate` REMOVED the same day (EW `141bd98`) — the patch set is 1133 → 867

The predicate lowering (`_metadata.file_path` + `_metadata.row_index` → a `RowSelection`, and a loud refusal
for a `_metadata` predicate that cannot lower) is gone, with `MatchedRowsUpdater`,
`DeleteBySelectionViaVectorsOrRewriteAsync` and its seven tests. `DeleteAsync`/`UpdateAsync` return to
upstream's exact shape.

**Not because it was wrong — because we can never reach it, structurally.** The lowering exists to PRODUCE
a `RowSelection`, and DuckDB's rowid IS our key, so the Bridge holds the selection before EW sees the
statement; routing a predicate through it could only hand back what we started with. Measured: zero Bridge
references, and its two call sites are entry points we never call (our DML goes through
`DeleteRowsAsync(RowSelection)` / `UpdateRowsAsync` / `UpdateBySelectionViaVectorsAsync`).
`Expressions.Predicate` IS used by the Bridge — for scan pushdown and the read-set declaration only.

⚠ **The deciding question was WHICH `_metadata` columns it lowers, and it is TWO of the four**:
`file_path` and `row_index` — NOT `row_id`, NOT `row_commit_version`. Physical address only, which is
exactly what a DuckDB rowid already decodes to. **Had it lowered the STABLE id the answer would flip**: a
`DELETE WHERE _metadata.row_id IN (…)` cannot be resolved to `(path, position)` without reading, so that
lowering WOULD give a rowid-keyed host something it cannot derive. It does not exist, and such a predicate
is refused outright by `ThrowIfReferencesMetadata` — so even the hypothetical future need points AWAY.

- **Tests: seven removed, the rest MIGRATED not deleted.** The other `MetadataColumnTests` uses were
  `MetadataPredicate.FilePathColumn` / `.RowIndexColumn` as COLUMN-NAME CONSTANTS, not the lowering →
  repointed at `DeltaMetadataColumns`, which is where the names belong. 875 → **868** on all three TFMs,
  exactly the seven, nothing collateral.
- **Removal does NOT foreclose the offer**, and arguably strengthens it: `offer/*` branches cut fresh off
  `upstream/main` and git history keeps the file, while "we do not use this ourselves" is the honest lead
  for a reviewer who triages by WHO EACH GAP SERVES. The hazard is real and still present upstream.
- Historical description of the feature (measurement tiers included) survives in
  [rowid-dml-seam.md](rowid-dml-seam.md) §6.3, flagged as removed.

### Upstream #52 + #53 taken the same day (pin `d9d204b`) — and the merge was CLEAN

The last two of the uncommitted-file set #46/#47/#49 opened. **Zero conflicts**, which is the
`MetadataPredicate` removal paying off within the hour: our `DeltaTable.cs` footprint is what had been
colliding with upstream's edits there, and dropping 190 lines of it removed the overlap.

**#53 — a rebased delete kept every losing attempt's deletion vector. A free win on a path WE drive.**
Our buffered flush stages `DeleteDvEdit`s through `txn.StageRowDeletesAsync`, and EW's commit loop rebases
exactly those on a collision, writing fresh `.bin` files each attempt. A FAILING run collected them via the
ledger; a SUCCEEDING one did not — the commit empties the ledger wholesale, correctly protecting the
winner's files and in the same motion forgetting every earlier attempt's. So a fabricator buffered DELETE
that hit contention and then succeeded leaked one vector per losing attempt.
- ⚠ **Our suites could not have found this, and neither could our multi-writer races.** sqllogictest runs
  connections SEQUENTIALLY, so every row-level scenario we test has no window between scan and commit —
  the same gap already recorded for the autocommit `rowLevelRetry` path. And the fuse/abfss races are no
  help despite their 90 and 19 REAL retries: those were APPEND commits, with no deletion vectors at all.
  Worth stating because reaching for those numbers here would be the wrong evidence for the right claim.

**#52 — `DiscardDataFilesAsync(files, ct)`, additive, nothing consumes it yet.** A VERB for reclaiming
files that `WriteDataFilesAsync` wrote and no version will ever name. Upstream chose a verb over a disposal
deliberately: the write is meant to outlive the call and may be committed by a later unrelated one, so only
the HOST knows the commit is not coming.
- **It is the tool for the orphan class `await using` deliberately did NOT cover** — our eagerly-written
  DATA files, which EW's provenance rule excludes precisely because the host wrote them. Adopting it would
  narrow §7 of [delta-transactions.md](delta-transactions.md) a second time, from "invisible orphans for
  VACUUM" to "reclaimed at rollback", which is a documented-behaviour change and therefore NOT part of a
  bump. Tracked as a follow-up.
- ⚠ Its guard, when we do adopt it: it **REFUSES a file the table references**, checked against a FRESHLY
  READ log rather than the cached snapshot (the commit that made them live may have come from another
  handle), validate-then-apply so a list with one committed file does not half-delete the rest.

Surface audit clean; EW Table.Tests 868 → **877** × {net10.0, net8.0, net472} (+9 upstream); Bridge builds
unchanged; fabricator hermetic **63/63 — 5654**, service **44/44 — 1444**. Patch set unchanged at
**+867 / −44 across 8 files**.

### Gates

EW Table.Tests **875/875 × {net10.0, net8.0, net472}** at the bump, **868/868** after the
`MetadataPredicate` removal; fabricator hermetic **63/63 — 5640** at the bump and **5654** after the
`await using` gate; service **44/44 — 1424**, then **1444** with the S3 attach warning. Every tier at
exactly its floor at each step.

**Harness gap found: the CLAUDE.md copy-paste block does not run the service tier.** It is missing
`MSSQL_TESTDB_URI`, `MSSQL_TEST_PASS`, `MSSQL_BINCOLL_DSN` and `FABRICATOR_PLUGIN_DIR`; `run-suites.sh`
names them and refuses to start, which is the good failure. The bad one is `FABRICATOR_PLUGIN_DIR`: it must
be the **RID-qualified** `bin/Release/net10.0/win-x64`, and pointing it one level up at `net10.0` (which
holds only the RID subdirectory) makes the suite fail with *"Scalar Function with name plug_greet does not
exist"* — **indistinguishable from a plugin that loaded and failed to register.** The plugin SPI has no
"found nothing to load" signal. Block corrected in CLAUDE.md.

## Appendix — the CLAUDE.md journal (moved verbatim 2026-07-29)

> Moved VERBATIM out of `CLAUDE.md` on 2026-07-29 (conservative split — see the commit message).
> Append-only as-built history; the live summary + pointers stay in `CLAUDE.md`.
> Paths/links inside are REPO-ROOT-relative (the text was written for `CLAUDE.md`).

### Sync-over-async cleanup — CONVENTION established, remainder is incremental

The documented shape (thin sync ABI wrapper that blocks ONCE on a private `async` core using
`ConfigureAwait(false)` throughout) is now demonstrated + verified on the leaf `DeltaReader.GetActiveFileUris`
(exemplar with an inline doc comment; native_read suite green — confirms the AsyncLocal ambients flow across the
pool-thread hops). **`DeltaReader.cs` is now FULLY converted (2026-07-15, C#-only)**: every leaf ABI-facing method
(the read-only log probes `GetSchema`/`GetSchemaAndRowTracking`/`IsDeletionVectorsEnabled`/`IsColumnMapped`/
`GetTxnDmlProfile`/`GetAppTransactionVersion`/`GetOrderedActiveBaseRowIds`/`ComputeSchemaChange`/`ResolveVersionAsOf`/
`GetSchemaAt`; the DML/maintenance ops `DeleteByRowIds`/`DeleteByRowIdsViaVectors`/`UpdateByRowIds`/`Optimize`/
`Vacuum`/`AddColumn`/`AddField`/`RenameField`/`DropField`/`RenameColumn`/`DropColumn`; the list/read-back paths
`ListNativeScanFiles`/`ListScanFilesJson`/`ReadRowsByRowIds`) is now a thin sync wrapper (`=> XxxAsync(...).GetAwaiter().GetResult()`)
over a private `XxxAsync` core using `ConfigureAwait(false)` at every await — retiring the per-await
`.GetAwaiter().GetResult()`/`.AsTask().GetAwaiter().GetResult()` form. (The `Stream*`/`GetChanges`/`GetSnapshots`
paths already had async cores; their remaining single blocking points are deliberate schema-peeks, not per-await.)
Verified: the FULL delta sweep green (24 suites, ~2500 assertions — write/delete/update/optimize/alter/native_read/
native_write/native_write_streaming/transactions 941/time_travel/row_tracking_virtual 299/txn_version/late_mat/
column_mapping/partition/partition_overwrite/dv/dv_default/variant 133/nested_alter/struct_filter/dynamic_filter/
compaction_rowtracking/copy_format/decimal/temporal/schemas/constraints/rename). **`DeltaWriter` (in
`DeltaGlobalTableFunction.cs`) + the self-contained `DeltaCatalog` flush helpers are ALSO converted (2026-07-15):**
DeltaWriter `Write`/`Create`/`Materialize`/`MergeSchema` + `TryWriteStreaming` (the `out rowsWritten` case → its async
core returns a `(long? Result, long RowsWritten)` tuple, the sync wrapper unpacks the out — the compiler enforces
every return is a tuple, so a missed conversion is a build error not a silent bug; `TryStreamCreateFiles` was already
sync — RunCopy is synchronous). **`DeltaCatalog.cs` is now FULLY converted too**: the flush helpers
(`FlushDeferredFiles`/`WriteCdcFiles`/`TryEagerWriteBatches`), the orchestrators (`FlushDmlTransaction` — the
~200-line buffered-DML commit/rebase hot path — and `FlushCreateTransaction`), and the stream-consuming paths
(`ReadFilterValues`; `ExecuteDelete`/`ExecuteUpdate` — their rowid/update-stream drains extracted into
`CollectRowIds`/`ParseUpdateStream` async-core helpers so the txn/rewrite branching stays sync; the S3-rename
copy+delete fallback → `MoveFilesByCopy`). All open EW directly (or block once on a DeltaReader/DeltaWriter leaf
wrapper). **The `DeltaGlobalTableFunction` reader filter-loop (`ReadValues`) is converted too, and `OneLakeForwardFs`
was found ALREADY conformant** — every one of its methods has a SINGLE async call blocked once at the top (the
documented block-once shape; `Glob` is already a proper wrapper→core), which IS the convention (the per-await
anti-pattern only arises in MULTI-await methods; a single-await method blocking once is correct as-is). **⇒ the Delta
bridge sync-over-async cleanup is COMPLETE** (DeltaReader / DeltaWriter / DeltaCatalog / DeltaGlobalTableFunction all
converted; OneLakeForwardFs conformant) — verified the FULL delta sweep green after each increment (commits `38a9e7f`
DeltaReader+EW-variant-fix / `382eda2` DeltaCatalog helpers / `a2fdb98` DeltaWriter / `97ca5f8` DeltaCatalog
orchestrators+stream-loops / + this final `ReadValues`). Any remaining `.GetAwaiter().GetResult()` in the Delta bridge
is now a single-blocking-point sync wrapper, not a per-await site. The ambient-loss landmine stays disarmed
(AsyncLocal, `0533eb7`). Adopt the sync-wrapper→async-core shape for NEW code now.
**Whole-codebase scan (2026-07-15) — the anti-pattern was DELTA-ONLY; nothing else needs converting:** a sweep of
every bridge assembly found the deeply-async-blocked-at-every-await anti-pattern existed ONLY in the Delta/EW bridge
(now done). The rest are NOT the anti-pattern and should be LEFT ALONE (converting is zero-value churn — no deadlock
risk since the hostfxr CLR has no `SynchronizationContext`, and the sync backend work dominates the thread anyway):
**`SqlServerBackend`** uses SYNC `Microsoft.Data.SqlClient` (38 sync `Execute*`/`WriteToServer`, 0 async) — its only
async touchpoints are Arrow C-stream boundary reads (`ReadNextRecordBatchAsync`), already block-once-per-batch in
otherwise-synchronous methods (e.g. `ExecuteScalar`'s loop body is a pure-sync `fn.Invoke`); **DAX/`Fabricator.AnalysisServices`**
is sync ADOMD (`ExecuteReader`, 0 async); **`Fabricator.DeltaRs`** already routes its delta-dotnet async ops through a
`Run()`/`Run<T>()` block-once helper (15 uses); **`FabricLakehouse`** uses proper wrapper→core + single-await block-once;
**`BulkSession`/`Bootstrap`** are single-await ABI-marshaling handlers (block-once). So the RAW `.GetAwaiter().GetResult()`
grep counts across the bridges are now ALL either single-blocking-point sync wrappers or already-conformant
Arrow-boundary reads — do NOT treat a nonzero count as remaining work. The sync-over-async initiative is DONE.


#### EW BUMP 2026-07-26 — clast master `babdb00` merged (clean); two silent-corruption fixes inherited, one NEW fabricator-side guard required

`git merge-tree` predicted clean and the merge was clean: 10 upstream commits, overlap with our patches in
exactly 3 files (`DeltaTable.cs`, `SchemaConverter.cs`, `ColumnChunkWriter.cs`) and no conflicts — upstream's
ColumnChunkWriter edit only threads the new `options.MaxLiteralGroups`, disjoint from our narrow-int widening.
**Our patch set is still all 8 commits — none absorbed upstream yet**, including the narrow-int
write-corruption fix (still an upstream candidate, alongside the `PlanFiles` proposal).

**Two data-correctness fixes we INHERIT — both were silently wrong for us before:**
- `525bf94` `LiteralValue.CompareTo` compared strings with `string.CompareOrdinal` = UTF-16 code UNITS, while
  Parquet/Delta/Iceberg all define string min/max over UTF-8 BYTES. They disagree wherever a supplementary
  character (≥U+10000, surrogate-encoded) meets U+E000..U+FFFF. That comparator is what our pushed filters
  reach through `DeltaFilePruner`, so we could **skip a file containing matching rows** — silent missing data.
  New `StringOrdering.cs`.
- `937eac1` truncated string stats now cut on CODE POINT boundaries (previously could split a surrogate pair,
  so we *wrote* invalid stats).

**Timestamp precision hardening (`6cb60fa`/`adb920d`/`b8a3aa3`/`babdb00`) — a real behaviour change.** EW now
REFUSES nanosecond and second Arrow timestamps at write instead of mislabelling them (a second-unit column
read back a MILLION times too small; ns lost its sub-µs digits). Guards sit in `SchemaConverter`, two
`DeltaTable` chokepoints, the parquet writer and partition-value formatting. **Reachable from fabricator:**
`SqlArrowMapping` maps `datetime2(7)`/`time(7)` → Arrow NANOSECOND, so a SQL→Delta CTAS of such a column now
errors. Our `WriteDataFilesAsync` seam is covered for free (upstream put a guard in that method, which is
THEIRS — our patch only added a `materializedRowIds` parameter).

**But the merge does NOT close the equivalent gap on our side, so we added `DeltaWriter.EnsureTimestampUnitsWritable`.**
Under `native_write` the data files are produced by DuckDB's COPY and EW only ever sees the finished files
(`CommitDataFilesAsync`), never the Arrow batches — so its guard *structurally cannot* fire there. DuckDB's
parquet writer DOES support NANOS, so without our check we would emit a NANOS-annotated file inside a table
whose Delta schema declares micros: readable by DuckDB, wrong for every other reader. The check recurses into
struct/list/map, and is called from `TryWriteStreaming` (the native chokepoint) and `DeltaCatalog.BulkInsert`
(so every INSERT/CTAS/COPY is checked once, early). Like EW we REFUSE rather than round — which rounding is
right is the caller's call. Coverage added to `verify_granular_types` (24, was 18): the ns write is refused
AND the documented `CAST(dt2_7 AS TIMESTAMP)` works (`.123456` — DuckDB truncates). That suite also gained the
`require parquet` its new native_write section needs (finding-3 class: undeclared, it passes on a developer box
and fails on a bare runner).

**Parquet read perf + a follow-up** (`082aa63` fixed-length-list fast path, `68761d8` opt-in batching of
bit-packed literal runs → new `ParquetReadOptions.MaxLiteralGroups`, `370493e` fixes batched NESTED reads,
`8ac71a9` restores the net472 test build): all opt-in, no TFM/csproj changes, so our build and behaviour are
untouched — available if we ever want them.

**Gates:** EW Table.Tests 444 (was 421) / DeltaLake 210 / Expressions 139 green. EW Parquet.Tests shows 115
failures, ALL `DirectoryNotFoundException` on `parquet-testing/data` — the nested corpus we deliberately do
not init (115 failures, 115 mentions of that path); zero regressions. Plus the full fabricator hermetic +
service sweeps.

#### EW BUMP 2026-07-26 (second, same day) — clast master `8ef4a7c`: FOUR OF OUR PATCHES ARE NOW UPSTREAM; pin `4588594`

Curt reimplemented four of the eight patches we were carrying, so **the patch set shrinks 8 → 4 by diff**
(the commits stay in history — a merge does not remove them; the honest measure is
`git diff upstream/master..HEAD`, which is also what a PR would show). This is the fork-avoidance strategy
working exactly as intended.

All **6 conflicts** sat precisely where upstream had reimplemented us, and every one was resolved by TAKING
UPSTREAM: `ColumnChunkWriter` (`ee7ee02` → `6eff6c4`, and upstream's is BETTER — it guards on
Int8/UInt8/Int16/UInt16 where ours widened every Int32-physical array and relied on the helper to no-op, and
it uses the shared `ArrowCompute.Widen`); `CompactionExecutor` + `ColumnMappingRecursive` + `SchemaEvolution`
(**comment-only** conflicts — the code was identical on both sides); `ValueWidener` (rewritten onto
`ArrowCompute`); `CdfReader` (our DV-inference part → `ac9a003`, better factored with a shared
`DeletionVectorReader`; upstream already carried the partition re-add too).

**A trap worth remembering: `git checkout --theirs <file>` takes the whole FILE, not just the conflicted
hunks** — so it silently discards our non-conflicting edits to that file. Before overwriting each one we
verified that the ONLY commits touching it were the superseded ones; none is touched by `7fecc2b` (variant
transport), `d8b041e` (row-level remap), `6ddfcc1` (create-time seams) or `0bfd020` (pruner public).

**One deliberate behaviour change, settled empirically.** Upstream's `WidenBatch` returns
`new Schema(fields, null)`; ours preserved `batch.Schema.Metadata` (the pre-merge base used `targetSchema`
wholesale — the bug both sides fixed). We took upstream rather than carry a one-line permanent conflict
point, and the suites decided it: `variant` at its full 144 is the case where schema-level metadata would
bite, and it passes — the variant tag rides FIELD metadata, so schema-level metadata is unused on our paths.

**BREAKING API, migrated in the same increment:** `04eaac4` consolidated four row-take implementations into
**`EngineeredWood.Arrow.ArrowCompute`** and deleted `DeletionVectorFilter.TakeRowsPublic` (a seam that
existed for us). Fabricator called it at two sites — `DeltaReader` (the merge-on-read post-image build) and
`DeltaTxnBuffer` (the pending-delete exclusion) — now on `ArrowCompute.Take(IArrowArray, List<int>)`, same
signature. `EngineeredWood.Core` reaches the Bridge transitively through `DeltaLake.Table`, so no new
reference was needed. **This is a compile break, not a deprecation: it must land WITH the pin bump.**

Also inherited: `72c128f` sliced Arrow columns wrote the WRONG ROWS (nulls right, values wrong,
self-consistent) — assessed as NOT live for us (we make no `IArrowArray.Slice` calls and DuckDB hands us
offset-0 arrays) but a real trap removed, since `ArrowColumnMappingRename` faithfully preserves
`data.Offset`; `6407c20` two decimal partition defects; `dc1e43b`/`8ef4a7c` `Take` now handles
list/map/fixed-size-list. **Still NOT implemented upstream: the Delta `PlanFiles` API** — Curt endorsed the
shape ("yes! This shape is nice") but `DeltaFilePruner` is still `internal` there. (The
`PlanFiles`/`PlannedFile` hits in upstream are **Iceberg**'s pre-existing `TableScan.PlanFiles`, which is
probably why the shape landed well — it asks Delta to gain the API Iceberg already has.) **We implemented
it ourselves on 2026-07-26 — see the next subsection; the `0bfd020` visibility patch is now retired.**

#### `PlanFiles` — DONE (2026-07-26, EW + Bridge): the pruner-visibility patch is RETIRED, replaced by a real API

`DeltaTable.PlanFiles(filter?, snapshot?, pruneSchema?) -> IReadOnlyList<PlannedFile>` (new
`PlannedFile.cs`: a `readonly record struct (AddFile File, int Ordinal)`) returns the snapshot's
active files **path-sorted, each carrying its ordinal, with provably-matchless files pruned out** —
the Delta counterpart of Iceberg's `TableScan.PlanFiles`, in the shape Curt endorsed. Sync and NOT
DV-resolving by design (everything it needs is already in the snapshot; resolving DVs means I/O,
which we do ourselves from the returned `add`s). All three load-bearing parameters are there: the
**PRE-prune** ordinal (pruning leaves GAPS, so two plans over one snapshot agree regardless of their
filters — a filter must not change what a rowid means), the **prune-schema override** (a buffered
txn's PENDING schema), and the **caller-supplied snapshot**.

**Why it is a correctness fix, not tidying.** Our `DeltaReader.BuildNativeScanListAsync` re-sorted the
active set and drove `DeltaFilePruner` by hand, so the ordinal in `(ordinal << 40) | file_row_number`
was **encoded by our copy of the rule and decoded by EW's** (`ComputeDeletionVectorActionsAsync`,
`ReadRowsByRowIdsAsync`), with nothing enforcing agreement — a THIRD site being EW's own encoder in
`ReadWithTransientRowIdsAsync`. That method is now also on `PlanFiles`, so the planner is the single
source of the ordering and the drift is structurally impossible. `0bfd020` (pruner `public`) is
reverted — the class is `internal` again, matching upstream, with only a doc paragraph pointing at
`PlanFiles`; `InternalsVisibleTo` already covered EW's own `NestedStatsPruningTests`.

**One regression caught in review, worth remembering: `NativeScanList.AnyUri` is PRE-prune by
contract** — it is the schema probe's fallback *when every file pruned away*, i.e. exactly when
`PlanFiles` returns empty. Taking it from the plan silently broke that; it now comes from the active
set directly (path-sorted minimum in one pass, so it is still the same file and still deterministic).
A planner that returns only survivors cannot serve a pre-prune question.

**Also fixed en route — our variant patch had re-broken the net472 test build.** Upstream's `8ac71a9`
deliberately restored it, and `VariantTransportTests.cs:190` used an array range indexer (`blob[n..]`),
which lowers to `RuntimeHelpers.GetSubArray` — absent on net472 (CS0656). Pre-existing (proven by
building a pristine HEAD), invisible because the gates ran net10.0/net8.0. Now `System.Array.Copy`
(`System.` qualified — bare `Array` is `Apache.Arrow.Array` in that file), and **Table.Tests runs 523
on ALL THREE TFMs including net472**, which previously did not compile. Anything we send upstream has
to build on the TFMs upstream declares.

`PlanFilesTests` (7) pins the properties that justify the API: dense ordinals unfiltered + path-sorted
order; the pre-prune ordinal survives a prune (a post-prune implementation would report 0 whenever one
file survives); ordinals agree across filters; **an ordinal decoded from a rowid names the file that
actually HOLDS the row** — asserted against file CONTENT (the add's recorded min/max must bracket the
row's id, and the three id ranges are disjoint) rather than against another ordinal, because once EW's
own encoder moved onto `PlanFiles` an ordinal-vs-ordinal check would only compare the API with itself;
caller-supplied snapshot; the prune-schema override changing whether a reference resolves; no active
files. Gates: EW Table.Tests **523** × {net10.0, net8.0, net472}.

**Gates:** EW Table.Tests **517** (was 444) / DeltaLake 211 / Expressions 139 / the NEW `Core.Tests` **430**,
all green; EW builds 0 warnings. Fabricator hermetic 53/53 @ **4152 (unchanged)** and service 42/42 @ 1227 —
the unchanged hermetic count being the signal that the bump is behaviour-neutral for everything we pin.
Merged with a **fast-forward, never a force-push**: the release tag `v0.0.1-duckdb1.5.5` pins `253e834`, and
orphaning that commit would make the tagged release unbuildable from source (`git submodule update` cannot
reliably fetch an unreachable sha). Verified `253e834` is still an ancestor after the merge.

#### EW BUMP 2026-07-27 — clast master `e28f70e`: COW CDF HANDED OFF UPSTREAM; two CreateAsync semantics we had to KEEP; pin `8aa7cfb`

10 upstream commits, 2 conflicted files, **14 hunks**. Three more of our patches are reimplemented
upstream and leave our diff: **CoW CDF capture** (`c9a29b1` — its own message says it is a port of
PR #4's branches onto master's read path, i.e. our work, MEASURED against Spark 4.0.1 on a
partitioned CDF table), the **partitioned-CDF lost-column fix** (`8e86061`), and **`configuration`
on `CreateAsync`**. Upstream's CDF is BETTER than what it replaces: it writes each change file per
rewritten SOURCE FILE with that file's `partitionValues` — which ours omitted, exactly the defect
`8e86061` fixes — and carries FIVE CDF tests where we had one (partitioned, whole-file, pre/post).
Three blocks of ours were DELETED as redundant rather than merged.

**The `configuration` collision was CONVERGENCE, not reimplementation** (checked, and it changes how to
pitch this upstream): `git log -S` shows upstream added the parameter in **`d9a913a`, the CHECKPOINT
commit** — Curt needed a way to set `delta.checkpoint.writeStatsAsJson` for his own tests — and upstream
has NEVER had feature-derivation, so he did not remove it. Two people needed a `configuration` parameter
for unrelated reasons and landed on the same name and position. That makes our derivation ADDITIVE rather
than a disagreement about precedence, so it is a coherent thing to offer upstream.

**Two `CreateAsync` differences were NOT taken — upstream's version is not equivalent despite the
identical signature, and taking it wholesale would have broken us SILENTLY:**
- **A `delta.enable*` property no longer ENABLES its feature upstream** (the boolean argument is the
  sole source of truth). But `inCommitTimestamps` and `changeDataFeed` have NO boolean argument, so a
  property is the only route, and our Bridge sets exactly those keys in the config dict
  (`DeltaGlobalTableFunction.cs` ~499-509). A property recorded WITHOUT its writer feature declared is
  the metadata/protocol mismatch Spark rejects outright. Kept the derivation, wired to the declaration
  so the two cannot come apart. Note upstream's doc says the boolean "remains the source of truth", but
  its default is FALSE and an omitted argument is indistinguishable from an explicit `false` — so under
  that rule the property is simply UNREACHABLE for DV/row tracking, which reads as a gap rather than a
  policy. Ours only ADDS an enabling route; it never overrides an argument that was explicitly true.
- **Upstream ALWAYS overwrites the row-tracking materialized column names with a fresh
  `_row_id_<guid>`.** Ours lets a caller-supplied name win, and must: `__delta_row_id` is a
  USER-VISIBLE queryable column we advertise (`verify_delta_row_tracking_virtual`, 299), not an
  internal name. A random per-table name would change what is written to disk and break those pins.

Also kept: `preAssignedSchema`, `PlanFiles`, the variant transport, the buffered row-level remap.
`PlanFiles` now threads the new `PreferTypedCheckpointStats` — otherwise the one path would quietly
serve typed columns to a caller who set it false to force the JSON path (the documented escape hatch).

**Inherited worth naming:** pruning from a checkpoint's **typed** stats (`9b8831c`; upstream measures
~14× faster with ~100× less allocation over a 100,000-file checkpoint — `DeltaFileStats` now parses
the JSON LAZILY, so a file answered from typed columns never touches its stats string), **checkpoints
Spark could not read** + a `stats_parsed` nothing could use (`d9a913a` — note the new
`CheckpointStatsMode` is `internal` and driven by `delta.checkpoint.writeStatsAsJson`/`...AsStruct`,
BOTH defaulting true, so checkpoints now carry both forms and no Bridge change is needed; reach the
keys via `fabricator_delta_set_tblproperties` if a strict reader ever needs JSON-only), **wide mark
bounds wherever a DV is attached** (`71547af`), a **CoW rewrite writing the partition column into the
file** (`54ba3e3`), and ORC/Avro/Lance fixes.

**Gates:** EW Table.Tests **549** × {net10.0, net8.0, net472} (was 523) / DeltaLake **217** /
Expressions 139 / Core 430 / Orc 235 / Avro 294. **The Bridge builds with NO change** (upstream kept
`configuration`'s name and position). Fabricator hermetic 53/53 @ **4152 — the same count as before
the merge**, which is the signal that a checkpoint-writer rewrite + a new pruning path + a CoW CDF
reimplementation are all behaviour-neutral for everything we pin; service 42/42 @ 1227 with
`verify_delta_catalog_s3` 161 and `verify_mssql_s3_polybase` 252 at full counts — the two that read
these checkpoints back THROUGH SQL Server, which is where a checkpoint regression would surface (it
has before: the snappy empty-payload bug once failed every read crossing an EW checkpoint).
Fast-forward, never a force-push; verified `253e834`/`4588594`/`b06b782`/`e5d6f04` are all still
ancestors, `e5d6f04` being the pin the current release tag depends on.

#### PATH-KEYED DV DML — DONE (2026-07-27, EW + Bridge, no ABI): the deletion-vector DML boundary stops speaking DuckDB's rowid

The deferred DV-DML entry points are now keyed by **`(path, absolute positions)`** — a new
`FileRowSelection` (`IReadOnlyDictionary<string /*add.path*/, IReadOnlyCollection<long>>`, taken verbatim
from the parked `proto/metadata-dml` proposal so the shape stays compatible with it) — instead of by a
file's PATH-SORTED ORDINAL in a snapshot's active set. `ComputeDeletionVectorActionsAsync` and
`RebaseDvDmlActionsAsync` take it as their CORE; the ordinal-keyed signatures survive as thin adapters
(`SelectionFromOrdinals` resolves and delegates), so upstream's callers and its 11 test call sites
(`BufferedTransactionTests` / `ReadWithRowIdsTests` / `SparkInteropTests`) keep working — and now give the
adapter free coverage. Design + the remaining rowid-keyed entry points:
[docs/rowid-dml-seam.md](docs/rowid-dml-seam.md) §3.1; concepts: [docs/rowid-concepts.md](docs/rowid-concepts.md).

**This is a correctness fix, not tidying, and two verified facts are why.** (1) The ordinal round-trip was
a **pure detour**: `RebaseDvDmlActionsAsync`'s very first act with `newPositionsByOrdinal` was to build an
`oursByPath` dictionary and use only that — the caller encoded path→ordinal and EW immediately decoded
ordinal→path, with a lossy integer in between; `ComputeDeletionVectorActionsAsync` used the ordinal for
nothing but `ordered[ordinal]`. (2) An unresolvable ordinal was **SILENTLY SKIPPED** by both
(`if (ordinal < 0 || ordinal >= ordered.Count) continue;`), so row identifiers captured against the wrong
snapshot did not fail — they deleted NOTHING, with no error. A path that is not active is recognisably
wrong, so the path-keyed core THROWS (and the rebase additionally throws if a selected path was not active
in `from`, the snapshot the selection claims to come from). The ordinal adapters KEEP the old leniency
deliberately — that is their historical contract.

**Bridge:** the buffered flush (`DeltaCatalog.FlushDmlTransaction`) and the merge-on-read UPDATE
(`DeltaReader.MergeOnReadUpdateAsync`) now do the rowid→path decode THEMSELVES via **`PlanFiles`**
(`PathsByOrdinal`), erroring loudly on an ordinal that names no active file (message carries the version
+ active count). The ordinal is OUR encoding of OUR rowid, so the decode belongs on our side.
**The loop is now closed through ONE planner on BOTH read paths** (verified): the native minting path is
`BuildNativeScanListAsync` → `PlanFiles`, and the CODEC minting path is EW's
`ReadWithTransientRowIdsAsync`, which iterates `PlanFiles(filter, snapshot)` directly (moved there by the
`PlanFiles` increment above) — so every ordinal that exists was produced by `PlanFiles` and every ordinal
consumed is resolved by `PlanFiles`; encode and decode cannot drift. **This is also where the PRE-PRUNE
ordinal contract earns its keep a second time:** the codec minting scan plans WITH a filter (pruning
leaves gaps) while the decode plans UNFILTERED, and that is only sound because the ordinal indexes the
*unfiltered* path-sorted set — the unfiltered plan is a superset of every ordinal any filtered plan could
emit. A post-prune ordinal would force the DML side to reproduce the scan's filter, which it does not
have.
**`CommitDataFilesAsync`'s `deletedPositionsByFileIndex` correctly STAYS index-keyed** — a different index
space (our `0x780000+` pending eager files), which are in no snapshot, so no path can name them. Not a gap.

**Same day, second slice — the AUTOCOMMIT DELETEs too:** `DeleteBySelectionViaVectorsAsync` (DV) and
`DeleteBySelectionAsync` (copy-on-write) are now the cores; `DeleteByRowIdsViaVectorsAsync` /
`DeleteByRowIdsAsync` are adapters. Both fabricator call sites decode via `PlanFiles` on our side
(`DeltaReader.SelectionFromRowIds`), so the loud error covers the autocommit paths too, and increment 1's
core was refactored onto a shared `ResolveSelection` (one mapping, one error shape). **Be honest about the
value here: the hazard is WEAKER than the buffered case** — autocommit is scan-then-mutate in ONE statement
against ONE snapshot, and `rowLevelRetry`'s reload re-validates through already-path-keyed `DeleteDvEdit`
records, so there was no live silent-loss bug on these paths. The win is uniformity + removing a
DuckDB-shaped 64-bit packing (and its ~8.4M-file ceiling) from a Delta library's public API.
**Trap caught by reading, not by the compiler:** the copy-on-write loop probes the selected positions ONCE
PER ROW (`targets.Contains(abs)`); the decode had always handed it a `HashSet<long>`, and passing the
caller's `IReadOnlyCollection<long>` through compiles fine but silently binds those probes to **LINQ's O(n)
`Contains`** → O(rows × selected). `ResolveSelection` materialises one `HashSet` per file and its doc says why.

**The REMAINING blocker is not a file key — it is PER-ROW identity (verified 2026-07-27).**
`UpdateByRowIdsAsync` and `ReadRowsByRowIdsAsync` carry packed rowids ACROSS the boundary per ROW:
`UpdateByRowIdsCoreAsync`'s `rewriteFile` callback gets `rowIdsPerBatch` (an `Int64Array` of packed rowids
per source row, for O(1) substitution), and the overload we actually use IGNORES the file-ordinal argument
entirely; `ReadRowsByRowIdsAsync` fills `rowIdsOut` with packed rowids, its own comment explaining that
"emission order alone cannot key a lookup". So path-keying only their INPUT would remove nothing. Converting
them = replacing per-row identity with `(file_path, row_index)` — **exactly the parked `proto/metadata-dml`
`_metadata` shape** — so it should be scheduled as the prototype revival, not as "two more overloads".
Corollary: a §4 STRUCT rowid would not help either; it is the same problem one layer in.
See [docs/rowid-dml-seam.md](docs/rowid-dml-seam.md) §3.2/§3.3.

**Tests:** EW `FileRowSelectionTests` (6) — the two keyings name the same rows; a path-keyed delete removes
exactly the selected rows across files; **the silent-loss case** (identifiers resolved against a snapshot an
overwrite shrank ⇒ the ordinal form reports 0 rows deleted with no error, the path form throws); unknown
path; the row-level rebase composing with a concurrent same-file delete; a rebase selection naming a
non-`from` file. **Every fixture has THREE files** — with one file the ordinal is always 0, so a
single-file fixture cannot fail these tests (the trap recorded in rowid-dml-seam.md §6).
**Gates:** EW Table.Tests **555** × {net10.0, net8.0, net472} (was 549) / DeltaLake 217 / Expressions 139 /
Core 430; `verify_delta_catalog_transactions` 941 / `verify_delta_row_level_concurrency` 70 /
`verify_delta_row_tracking_virtual` 299; hermetic **53/53 @ 4152** AND service **42/42 @ 1227** — both the
SAME counts as before the change, which is the signal that re-keying the DV-DML boundary is
behaviour-neutral for everything pinned (a re-key that quietly dropped or mistargeted a row would MOVE a
count, not merely fail a suite). The service tier matters here specifically because
`verify_delta_catalog_s3` runs the buffered DML flush over S3, where the `add.path` keys are the ones a
path-keyed selection is built from.
**Trap re-learned:** `Dictionary.TryAdd` does NOT exist on **netstandard2.0** → it broke the net472 leg
only (same class as the earlier `blob[n..]` range-indexer break). Only the net472 leg proves a change is
offerable upstream.

#### THE `_metadata` SURFACE — BUILT (2026-07-27, EW-only, no ABI/Bridge change): one per-row identity column

The parked `proto/metadata-dml` design is ported, in the shape the user settled: a trailing **`_metadata`
STRUCT** with **FOUR** members, not the prototype's two — `file_path` + `row_index` (non-null **LOCATOR**, a
physical address valid for this snapshot) and `row_id` + `row_commit_version` (**nullable IDENTITY**, durable
across rewrites). That is Spark's own vocabulary for a row-tracking Delta table, which our live Fabric/Spark
validation has been querying all along (`_metadata.row_id` ×22 in this file). Full record + what remains:
[docs/rowid-dml-seam.md](docs/rowid-dml-seam.md) §5.1/§6.

**Why one struct.** It collapses THREE surfaces that were inconsistent: EW's trailing column (which held the
TRANSIENT locator under the stable id's spec name — the fossil), EW's stable-id **out-params**
(`sourceRowTrackingOut`/`strippedRowIdsOut`/`strippedVersionsOut` — verified upstream's, not ours), and
fabricator's SQL-reconstructed `__delta_row_id` virtuals, which exist only because the first took the name.
The **nullability split is load-bearing, not defensive**: the locator always exists; the ids are NULL wherever
underivable (a file predating row tracking, a row rewritten from one, an add with no `baseRowId`) — the
existing `COALESCE` story expressed as a type. Shape is FIXED at four members even with row tracking off (ids
all-null), so a consumer binds one schema whatever the table config (Spark varies its shape; we chose stability).

**NOT a port of the prototype's reader — deliberately.** That hand-rolls its own parquet open, mapping rename
and DV filter, and its own note conceded "full schema, no projection, partition columns not re-added". The
current base computes every member on the MAINTAINED read path (`ReadFileAsync`'s `strippedAbsPositionsOut` =
`row_index`, `strippedRowIdsOut`/`strippedVersionsOut` = the ids, path from the planned add), so
`ReadAllWithMetadataAsync` is ~25 lines of pure assembly that inherits projection, column mapping, partition
re-add, schema reconciliation and DV semantics for free.

**UPDATE is now path-keyed — §3.3's UPDATE half is CLOSED.** `UpdateBySelectionCoreAsync` hands the rewriter
`(filePath, sourceBatches, positionsPerBatch)` instead of `(fileOrdinal, …, rowIdsPerBatch)`. Two entry
points: `UpdateBySelectionAsync(selection, rewriteFile)` and — the payoff —
`UpdateBySelectionAsync(RecordBatch updates)`, a **round trip** (read with `_metadata`, change values, hand the
batch back; no substitution code, no ordinal, no packed rowid) which reuses the rowid-keyed substitution helper
VERBATIM because within one file a position is already a unique key. All three `UpdateByRowIdsAsync` overloads
became re-packing adapters; the `RecordBatch`-keyed one stays rowid-keyed BY CONTRACT (its input carries a
rowid column).

**Predicate lowering + a MEASURED zero-read DELETE.** `MetadataPredicate` (self-contained) is wired at the head
of `DeleteAsync(predicate)`: a physically-addressing predicate lowers to a `FileRowSelection`; one that MENTIONS
`_metadata` but cannot lower is **rejected loudly** rather than handed to the row mask, which binds data columns
only and would delete the wrong rows silently. `UpdateAsync(predicate)` is **symmetric** (added after review
caught that a DELETE-only guard left UPDATE passing `_metadata` straight to a data-column row mask — a live
mis-evaluation hazard); `MatchedRowsUpdater` adapts the predicate surface's matched-rows-only updater onto the
selection primitive. Data-column predicates are untouched (`TryLower` returns false; the guard no-ops).
**The zero-data-reads claim is MEASURED and SCOPED — it holds in ONE configuration only**, and three tests
pin the boundary rather than prose describing it: **DV on + CDF off ⇒ 0 data-parquet opens** (the real fast
path); **DV on + CDF on ⇒ reads only the SELECTED file(s)** for change-feed content; **DV off ⇒ copy-on-write,
reads AND rewrites the affected files — NOT a fast path**. In the lower two tiers the lowering still helps but
differently in kind (it names files directly instead of evaluating a mask over pruning candidates).

**Gates:** EW Table.Tests **571** × {net10.0, net8.0, net472} (was 555 pre-`_metadata`) / DeltaLake 217 /
Expressions 139 / Core 430; fabricator hermetic **53/53 @ 4152** and service **42/42 @ 1227**, BOTH unchanged.

**FABRICATOR IS MIGRATED OFF EW's ROWID UPDATE SURFACE (same day, no ABI change):** `DeltaReader`'s
copy-on-write UPDATE calls `UpdateBySelectionAsync`, re-keying the DuckDB updates batch onto the `_metadata`
struct (`ReKeyUpdatesOntoMetadata`; fills only the two LOCATOR members — EW resolves each row's own stable id
from the file it rewrites, so passing ids would assert identity we do not own). ⚠ **Unlike the rest of this
work it is NOT behaviour-neutral by construction** — it re-keys a LIVE path — so it was gated targeted-first
(`update` 63 / `dv_default` 58 / `native_write` 147) before the full tiers, and the service tier matters
because `verify_mssql_s3_polybase` is protocol 1.0 ⇒ DV off ⇒ exactly this copy-on-write path.
**The packing did not vanish, it RELOCATED**: `(ordinal << 40) | position` now exists ONLY in fabricator's
DuckDB adapter — where it belongs, since DuckDB's own `rowid` is a single BIGINT — and no longer in a Delta
library's public API. That is §1's "we should own the translation", achieved. **`UpdateByRowIdsAsync` itself
is NOT ours to delete**: upstream's public surface, exercised by upstream's `RowIdDmlTests` /
`SparkInteropTests` / `PartitionedRewriteLayoutTests`; removing it would delete upstream tests and make the
patch set LESS upstreamable. The `_metadata` READ surface still has no fabricator consumer — wiring that is
really the §4 STRUCT-rowid question in disguise.

**The LAST rowid-keyed API is `ReadRowsByRowIdsAsync`**, and it is the interesting one: it both TAKES rowids and
EMITS them (`rowIdsOut`) beside `sourceRowTrackingOut`, so converting it collapses **three out-params into the
one struct** — finishing the unification. It reaches the Bridge's buffered UPDATE read-back and CDF delete
capture, so it is its own increment, not a tail to sweep up.

#### EW BUMP 2026-07-27 (second, same day) — clast master `b1de9d8`: TWO MORE PATCHES ABSORBED; Curt has published a TRIAGE of our PR

14 upstream commits, **one** conflicted file (`DeltaTable.cs`, 13 hunks), pin → EW `5c5f99f`.

**Both `CreateAsync` semantics the FIRST bump recorded as "deliberately KEPT" are now upstream:**
- **`7df0b42`** absorbs the feature-derivation. Upstream now enables a feature from its `delta.enable*`
  PROPERTY as well as its boolean argument — and **wider than ours**: `deletionVectors`, `rowTracking`,
  `inCommitTimestamps`, `changeDataFeed`, **`icebergCompatV1/V2`** and **`columnMapping.mode`**, each
  declared in the commit-0 protocol, with the same precedence we chose (argument beats property;
  enablement is one-directional). It also fixes something worse than we knew: `delta.columnMapping.mode`
  passed as a PROPERTY produced an **UNREADABLE table** — metadata claiming name-mapping over a schema
  whose fields were never assigned physical names or ids.
- **The materialized-NAME semantic too** — found in a DOC hunk, not in any commit subject: upstream's
  `CreateAsync` doc now states "caller-supplied row-tracking materialized column names win". That is the
  second thing we were carrying for `__delta_row_id`'s sake. **Lesson: read the doc hunks of a conflict,
  not just the commit messages — an absorbed semantic can announce itself only there.**
- **`9258706` is OUR projected-read fix, ported and CORRECTED** ("Ported from PR #4 commit `2007c39`"):
  minus its "read one column the file does have so row counts survive" guard, which upstream MEASURED as
  unnecessary — its reader takes the row count from the ROW GROUP, not from the columns returned.
  ⚠ **Do NOT propagate that correction to our seam reader** — and this is now MEASURED, not merely
  suspected (2026-07-28): `SELECT FROM read_parquet(…)` is `Parser Error: SELECT clause without selection
  list`, so a zero-column result set is NOT EXPRESSIBLE in DuckDB SQL. `NativeParquetDataFileReader` gets
  its row counts from the returned batches, so our "read one column the file does have" guard is load-bearing
  on this seam even though upstream's own reader (which takes the count from the ROW GROUP) does not need it.
  Settled: a real divergence, not a redundancy.

**Resolution by class, not by reflex:** hunks 1–8 (the `CreateAsync` feature-declaration region) take
UPSTREAM as a strict superset; 9–10 keep OURS (`preAssignedSchema` is still not upstream); 11 COMBINES
(our positions-builder semantics + upstream's `.Reserve(length)`); 12–13 take UPSTREAM's corrected fix.
**Merge hazard worth remembering: our `dvEnabled`/`rowTrackingOn` derivation sat OUTSIDE any conflict
hunk, so git auto-merged it into a DUPLICATE declaration beside upstream's** (`CS0128` caught it).
Conflict markers show where two sides DISAGREE textually — not where they have begun saying the same
thing twice. Verified after resolving: all 8 of our patches still present, upstream's IcebergCompat /
enable-property work arrived, `rowTrackingOn` gone to 0.

**Inherited:** `d0b7bf8` (a union ANYWHERE in a nested subtree broke `MakeNullArray` — shapes this
library itself writes via ORC), six parquet/delta PERF commits on paths we hammer (dictionary
double-copy, oversized string dictionaries, constant-column discovery by hashing every row,
high-cardinality analysis skipped, the CDF `_change_type` column appended row-at-a-time, the identity
column built straight into its Arrow buffer), and `b1de9d8` (assemblies now strongly named, new
`Clast.snk` + root `Directory.Build.props` — our build is unaffected, .NET Core does not enforce
strong-name identity).

**⭐ THE FIND: `doc/upstream-landing-notes.md` now carries Curt's OWN triage of our nine PR commits,
"classified by who they serve, because that is the question that decides whether they land."** Read it
before offering anything upstream — it is the roadmap written by the reviewer, and it revises what to
lead with: he names the **buffered rebase remap** "the strongest non-Fabricator argument of this group:
two public surfaces currently answer the same conflict differently"; he asks for **`VariantTransport` to
be SPLIT** because variant **shredding on write** is "a general-purpose passenger worth separating";
his gap 9 (public `DeltaFilePruner`) is **stale — we retired that ask for `PlanFiles`**; and he
understands why we need `rowIdsOut` ("without it a caller cannot key returned rows back to the rowids it
requested"). He also **independently confirms the PR #4 hazard** — "merging as-is would revert
run-end-encoded definition levels, per-column dictionary control, `ArrowCompute.MakeNullArray`, the
shared DV-reader reuse and the compaction builder `Reserve`" — which is the same finding as its diff
reading −17150 lines. **And he records that "merge-on-read UPDATE is no longer on offer from upstream"**
after the PR rewrite dropped it: it appears nowhere in his gap list, so our
`UpdateBySelectionViaVectorsAsync` fills a hole he has flagged as unowned.
**One thing to report back:** his new open-decision item says the codec seam's read path hands its
projection to a host decoder, so "a host codec faces the schema-evolution problem itself, unstated" —
we already intersect it (`NativeParquetDataFileReader`), which is evidence for that audit.

**Gates:** EW Table.Tests **613** × {net10.0, net8.0, net472} (was 583, +30 upstream tests) / DeltaLake
217 / Expressions 139 / Core **452** (was 430 — the union arms) / Orc **237** / Avro 294 passed **+ 7
newly skipped** (new upstream skips, not failures); fabricator hermetic **53/53 @ 4152** unchanged.

#### MERGE-ON-READ UPDATE MOVED INTO EW — `UpdateBySelectionViaVectorsAsync` (2026-07-27, no ABI change)

**The only piece of the 2026-07-27 Delta work that adds a CAPABILITY rather than re-keying an existing one.**
Every prior UPDATE entry point in EW paid a FULL FILE REWRITE, because Delta has no "row updated" bitmap — so
the cheap shape (DV-mask the old rows, APPEND their post-images, one fused commit) existed only as a
composition fabricator had worked out and was assembling by hand in `MergeOnReadUpdateAsync`. Full record:
[docs/rowid-dml-seam.md](docs/rowid-dml-seam.md) §6.6.

A **LIFT, not a fresh implementation**: the four primitives and their ordering
(`ComputeDeletionVectorActionsAsync` + `WriteDataFilesAsync(materializedRowIds:)` +
`WriteChangeDataFilesAsync` + `CommitDataFilesAsync(extraActions:, expectedVersion:)`) were already proven by
`update` 63 / `dv_default` 58 / `row_tracking_virtual` 299 and by live Fabric/Spark validation — what changed
is where the semantics live. **Row tracking is PRESERVED** (each moved row keeps its ORIGINAL stable id,
materialised into the post-image file — copy-on-write cannot, since its rewrite re-derives every row's id; an
underivable id abandons materialisation for the WHOLE statement rather than baking a wrong one). CDF rides as
the `update_preimage`/`update_postimage` pair. DV required + IcebergCompat refused, both clean errors NAMING
the copy-on-write alternative — never a silent fallback, since the IO costs differ by orders of magnitude.

**TWO overloads, and the KEYED one is load-bearing:** `updater(matched)` suits a transform that is a FUNCTION
of the row (`salary * 2`); `updater(filePath, matched, positions)` suits values from a host-side JOIN, keyed by
`(file, position)`. Fabricator could NOT use the simple form — its values come from a DuckDB join, so aligning
them by EMISSION ORDER would be wrong (the same fragility the parked prototype's `updater(matchBatch)` has).
So the keyed form is demonstrably necessary, not speculative.

⚠ **INVOCATION GRANULARITY differs between the two selection UPDATE surfaces** (undocumented until this pass,
and our own code was correct only by accident of keying): the merge-on-read updater fires once per SOURCE BATCH
containing a match — possibly several times per file — while `UpdateBySelectionAsync`'s `rewriteFile` fires once
per FILE with all its batches. **Key by `(filePath, position)`; never accumulate state per call.**

**Bridge: `MergeOnReadUpdateAsync` delegates to it, −26 lines net.** What remains is only what is genuinely
ours: decode DuckDB's packed rowid → `(add.path, absolute position)`, substitute the join's values. Gated
targeted-first as a re-key of the LIVE autocommit DV UPDATE path (`update` 63 / `dv_default` 58 /
`row_tracking_virtual` 299 / `changes` 73), then hermetic **53/53 @ 4152** + service **42/42 @ 1227**, both
unchanged. EW Table.Tests **583** × {net10.0, net8.0, net472}.

#### EW BUMP 2026-07-28 — clast master `fe74b0c`: THREE MORE PATCHES ABSORBED, and the `_metadata.row_id` name is now FREE for our surface

10 upstream commits, 4 conflicted files, **23 hunks** in `DeltaTable.cs`. Curt has worked through his own
triage doc, so the upstream offer sequence collapses from seven items to three.

**Three more of our patches are reimplemented upstream and leave our diff:**
- **`88adb02` = `PlanFiles`**, whose message names it *"the alternative to making DeltaFilePruner public that
  PR #4 proposed"*. He arrived at the SAME signature and BOTH extra parameters independently, including the
  PRE-prune gapped-ordinal invariant pinned by a test that fails if you renumber survivors.
- **`d7c9d73` = the buffered rebase remap** — *"Ported from PR #4 d8b041e, adapted to master"*, with 6 tests
  where we had 3. This was item 2 of our offer sequence, the one he called the strongest non-Fabricator
  argument of the group.
- **`e20af70` = `preAssignedSchema` + `materializedRowIds` + `rowIdsOut`** — *"the last of PR #4's additive
  seams, all three"*.

**⭐ `72b3888` (BREAKING) renames the transient column `_metadata.row_id` → `_ew_row_address`** behind a new
`TransientRowAddress` type owning the encoding and the pack/unpack helpers. He found the fossil we had
documented, independently and by measurement ("a helper reading stable ids from that column returned 2^40 for
the first row of file 1"), and his reason is the one that matters to us: *"When the read side eventually
exposes real row-tracking ids, the only correct name for that column is `_metadata.row_id`, and it is
occupied."* **That read side is our `ReadAllWithMetadataAsync`** — so he has cleared the runway for our
`_metadata` surface rather than colliding with it, and our four-member struct now occupies a name upstream
deliberately vacated.

**Why we took HIS `PlanFiles` rather than keeping ours** (checked, not assumed): ours differed in exactly two
ways, and the first is DEAD — our `filter is null or TruePredicate` short-circuit only avoided constructing
the pruner, because `DeltaFilePruner.ShouldInclude` already short-circuits `TruePredicate` on its first line,
and our Bridge never passes one (zero sites). The second is one test he lacks (empty table). Against that his
has 11 tests to our 7 (DV-reported-not-resolved, unknown-column-keeps-every-file, after-dispose-throws) and a
sharper doc on the `schemaOverride` trust boundary: a name mapped to the WRONG physical name reads another
column's statistics and can prove `AlwaysFalse` for a file that does hold matching rows — silent data loss,
which ours only implied. Cost of adopting: `PlannedFile` is `(int FileOrdinal, AddFile File)` — fields swapped
AND renamed — so every deconstruction needed touching. The compiler caught all of them.

**⚠ THE TRAP OF THIS BUMP — an auto-merged duplicate STATEMENT, which the compiler CANNOT catch.** The
previous bump's trap was a duplicate *declaration* (`CS0128`). This one was a duplicate *statement*: upstream
moved the materialized-row-id re-attach to AFTER the variant-annotation strip (its comment explains why — the
column name comes from table metadata and is already physical, so passing it through the mapping would rename
it), while our old placement sat in non-conflicting context. The merge kept both, so
`WriteDataFilesAsync` appended the id column TWICE — `RowTrackingWriter.AddRowIdColumn` appends
unconditionally, so every materialized data file would have carried two identically-named `__delta_row_id`
columns. **EW Table.Tests ran 656/656 green WITH the duplicate present** — verified both ways — including
upstream's brand-new `HostRowIdentityTests` and its two-partition-split case, because a reader resolving by
name gets a correct value from one of the two copies. Silent, and invisible to both suites.
**The habit that found it, worth keeping: after taking a method wholesale from upstream, diff it against
upstream's copy and demand BYTE-IDENTITY.** `WriteDataFilesAsync` and `CreateAsync` are now identical to
upstream's; the two methods that still differ (`RebaseDvDmlActionsAsync`, `ReadRowsByRowIdsAsync`) differ
for reasons we can name. A one-line test asserting exactly ONE materialized id column is a cheap upstream offer.

**Three breaking changes migrated.** (1) `RowTrackingConfig.VirtualRowIdColumn` is gone — and the three Bridge
sites did NOT want its replacement: the rowid column in the updates batch is named by OUR DuckDB-facing
constant, and the two strings were only ACCIDENTALLY equal until upstream separated them. Now
`DeltaCatalog.RowIdColumn` (widened to `internal`, with the reasoning on it). (2) `PlannedFile` field order +
name. (3) `rowIdsOut` is `List<long[]>` and moved after the cancellation token — his shape and the better one,
since a plain value array leaves the caller no Arrow buffer lifetime to manage, which is exactly what
`2348d69` argues for.

**⚠ THE SECOND TRAP, and the one that justifies the service tier's existence: a COLUMN-NAME rename breaks
STRING-KEYED lookups, and the C ABI MASKS the mismatch.** EW's `ReadAllWithRowIdsAsync` now emits
`_ew_row_address`, but `DeltaCatalog.ScanCodec` DECLARES its stream schema with `RowIdColumn`
(`_metadata.row_id`) — so the declared schema and the batch schemas disagreed. `arrow_ingest` reads the
DECLARED schema and is positional thereafter, so **DuckDB never noticed and hermetic passed 53/53 @ 4152**.
The only consumer that looks at a *batch's* schema in C# is `ExternalTableRouting`'s identity→rowid resolution
(`b.Schema.GetFieldIndex`), which fails LOUDLY — so the break surfaced in exactly one suite,
`verify_mssql_s3_polybase` (slice D, identity-keyed UPDATE on a detected external Delta table), which is
service-tier-only. Fixed at the SOURCE — `DeltaReader.RenameRowAddressToDuckDbRowId` renames EW's column to
DuckDB's at the boundary in both `StreamWithRowIds*` paths, so the declared and actual schemas agree again —
and the four hardcoded `"_metadata.row_id"` literals in `ExternalTableRouting` now reference
`DeltaCatalog.RowIdColumn` so the next rename cannot break it silently. **Lesson: after an upstream column
rename, grep for string-keyed column lookups; a declared-schema/batch-schema disagreement is invisible across
the C ABI and therefore invisible to almost every test.**

**~~Kept deliberately~~ — DELETED 2026-07-28: our derived-id fallback in `ReadRowsByRowIdsAsync` was DEAD
CODE, verified in OUR tree rather than taken on trust.** Upstream declined to port it and said why, having
measured it. We kept it as "cheap and behaviour-identical wherever the claim holds" — but the claim holds
unconditionally here: `ReadFileAsync` (~line 7465) computes
`id = mid ?? (BaseRowId is {} ab ? ab + thisBatchStart + i : null)` / `ver = mv ?? DefaultRowCommitVersion`,
and its own doc says `strippedRowIdsOut` carries the per-row **RESOLVED** value. Our fallback re-applied that
identical derivation to a value already through it, so a null there means the source genuinely predates row
tracking and nothing remains to derive. **Worth checking before deleting rather than after**: had it been
load-bearing, removal would have produced null stable ids SILENTLY, and the buffered UPDATE would then abandon
materialization for the whole statement instead of preserving ids. ⇒ `ReadRowsByRowIdsAsync` is now
**byte-identical to upstream's**, retiring one of the two methods that still differed (`RebaseDvDmlActionsAsync`
is the remaining one). The reasoning lives HERE and deliberately not as a comment in `DeltaTable.cs` — a comment
in the file that conflicts on every bump is a permanent conflict point for no behavioural gain.

**Inherited worth naming:** **`2348d69`** — a span over a caller's Arrow buffer outliving its
`NativeMemoryManager`, whose finalizer frees the native memory a span does not root. It took an
`AccessViolationException` in CI *on a docs-only commit*, and the reason it is worth more than a one-line fix
is that **the span still READS CORRECTLY after the free** (freed HGlobal pages stay mapped), so the common
outcome is silent wrong data and the AV is the lucky case. He audited all 325 sites and drew the line by
PROVENANCE, not by which code reads: EW builds every buffer it owns with `new ArrowBuffer(byte[])` (no
`ArrowBuffer.Builder` anywhere in `src/`), so the whole read/decode path is managed-backed and safe by
construction; only the write/analysis path receives caller arrays, and it is rooted at the OUTERMOST method
that receives one. Also **`f1a64f5`** — a host-facing `Stage*` API on `DeltaTransaction` (`StageDataFiles`,
`StageRowDeletesAsync`, `StageSchemaChange`, `StageChangeDataAsync`, `StageActions`) plus a public
`DeltaTransaction.Snapshot`, which fixed a PRE-EXISTING row-id double-reservation bug (two staged appends of 3
rows each both got `baseRowId=3`; the mark ended at 6 for 9 rows, and nothing failed at commit). **We are
immune — we never touch `DeltaTransaction`** (verified) and our fused flush assigns every baseRowId in ONE
`CommitDataFilesAsync`. That API is nonetheless an OPPORTUNITY: it could replace our hand-rolled ~200-line
`FlushDmlTransaction` loop, whose invariants (re-rebase from the ORIGINAL actions on retry, pass
`rowLevelDml` or silently get file-granularity conflicts) are exactly the ones he says are enforced by no type.
And **`e86b5a6`** — `AddColumnAsync`/`ComputeAddColumn` overloads taking a Delta `StructField` directly, plus
`CodecSeamValueBlindnessTests` MEASURING that the write path never inspects a column's values, so a host may
present its own physical representation for a declared Delta type (the read direction is deliberately NOT
symmetric and that asymmetry is asserted too).

**A DECISION IS OPEN, and it is ours to make.** `e86b5a6` ends: *"Together with preAssignedSchema this is what
PR #4's variant transport needs from the library: two overloads and a documented contract, instead of a new
file, an Apache.Arrow.Operations reference, a public VariantTransportBlob option, and a marker string naming a
specific downstream project. Whether that is enough is cmettler's call; the seam is now measured rather than
inferred either way."* Taking it would retire our LARGEST remaining patch (`VariantTransport.cs` + its tests +
the `DeltaTableOptions` option) by moving blob⇄`VariantArray` — and the shredding built on
`Apache.Arrow.Operations` — to the Bridge, which also removes the one thing in our patch set that is least
defensible upstream: a marker string naming `fabricator` inside a general-purpose library. Not done here; it
is a scoped follow-up, not part of a pin bump.

#### THE VARIANT-TRANSPORT DECISION — KEEP the transport, RENAME the marker (2026-07-28; EW + Bridge + C++)

Curt's `e86b5a6` put it to us directly (*"whether that is enough is cmettler's call"*): retire our
`VariantTransport` patch in favour of his `StructField` overloads + the measured codec-seam contract, moving
blob⇄`VariantArray` to the Bridge. **Answer: no, and the reason is structural.** His framing — *"two overloads
and a documented contract, instead of a new file, an Apache.Arrow.Operations reference, a public option, and a
marker string"* — assumes the transport is ONE boundary. It is **five call sites**
(`ComputeUpdateActionsAsync`, `ComputeWriteActionsAsync`, `WriteDataFilesAsync`, `RewriteRowsToNewFileAsync`,
`ProcessFileBatchesAsync`), and the read-side one sits at the BOTTOM of a pipeline with **14 `ReadFileAsync`
callers** — the plain reader, the predicate UPDATE, `ReadRowsByRowIdsAsync`, CDF capture, merge-on-read UPDATE,
compaction. One gated conversion point is what keeps host-facing and EW-INTERNAL paths consistent across all of
them; moving it out means converting at N boundaries (two of them a CALLBACK and an async STREAM nested inside
EW operations) and guaranteeing no internal path sees the wrong form. **The failure mode is silent** — a variant
column reads as a bare struct-of-binary — on the feature with our most extensive live validation.

**What we DID instead kills the actual objection for one line.** His complaint is specific and narrow: *"a
marker string naming a specific downstream project."* That string was ONE constant, so
`SchemaConverter.VariantTransportExtensionName` is now **`ew.variant_transport`** — named for the library whose
boundary form it is, mirroring the `_ew_` prefix upstream chose for `_ew_row_address`. No general-purpose
library file mentions a downstream project any more, and the placement that makes 14 consumers correct is
untouched. **Safe because the marker is BOUNDARY-ONLY**: in-memory Arrow field metadata, while the Delta schema
records `variant` and the parquet file carries the canonical annotation — nothing persisted references it, so no
table written under the old name needs migration.
**Chosen over making it configurable**: a `DeltaTableOptions` setting would have to reach `FromArrowSchema`
(static, 8 call sites) for no behavioural gain — the value only has to be AGREED between a host and the library,
and a neutral constant agrees as well as a threaded parameter.
**⚠ A MARKER RENAME IS THE QUIET FORM OF THE STALE-BINARY TRAP.** The stale-binary note in "Build & test"
covers C++ BEHAVIOUR changes; this was a change to a STRING that must match across the ABI, so a stale binary
does not fail — it silently degrades the type (VARIANT → BLOB), and every variant operation then reports a
plausible-looking conversion error. Cost real time: only `unittest` had been rebuilt, so probing in
`duckdb.exe` looked like a code defect until CREATE and ALTER failing IDENTICALLY gave it away (a genuine
ALTER-specific bug cannot break CREATE). **After such a rename rebuild ALL THREE — `unittest`, `shell`,
`fabricator_loadable_extension` — and check MTIMES, not exit codes.** All three are current as of 2026-07-28.
**⚠ The rename is a THREE-LAYER lockstep and needs a C++ REBUILD, not just a republish:** the same string is
`VariantMarker.ExtensionName` (Bridge) and `kVariantExtensionName` (`fabricator_variant.cpp`), and the C++ one
is the name registered in DuckDB's Arrow extension registry — it must match what crosses the ABI, so a stale
`unittest`/loadable would mismatch a fresh bridge. Also updated `engineered-wood/doc/codec-seam-investigation.md`,
which is HIS doc and referenced the old name.
**HIS `StructField` OVERLOAD IS NOT NEEDED BY US — and checking that found a real bug (2026-07-28).** His
premise, *"ADD COLUMN can only ever say Delta `binary`, permanently"*, holds for a host WITHOUT a marker
mechanism — i.e. exactly the host we would have become had we moved the transport out. Under our marker,
`ALTER TABLE … ADD COLUMN v VARIANT` already commits a Delta `variant`, because
`SchemaConverter.FromArrowField` checks the marker BEFORE the storage type and the ALTER path crosses the new
column as an ordinary single-field Arrow schema. So the overload buys us nothing — which is one more (small)
argument for the placement we kept. `CodecSeamValueBlindnessTests` we take for free: it is a guarantee, not code.
**But the capability was UNPINNED, and probing it hit `delta native read: no NULL-backfill type mapping for
'variant'`** — `DeltaNativeReader.TypeText` renders `CAST(NULL AS <type>)` for a column absent from an older
file and had no `variant` case (a deliberate throw from the nested-variant gating era). So the metadata commit
and new rows worked while READING the table failed whenever any file predated the added column.
`CAST(NULL AS VARIANT)` is valid DuckDB, so it is one line; now pinned by 13 assertions
(`verify_delta_catalog_variant` **157**, was 144) including a re-ATTACH, which proves the DELTA SCHEMA says
variant rather than just this session's binding. **Diagnostic trap worth remembering: `duckdb_columns()`
reports BLOB for a variant column on BOTH the CREATE and ALTER paths** — that is the storage type and the scan
resolves the marker at bind, so it is not a signal about this at all; reading it as one sent the first
investigation down a false path.
**Gates (marker rename):** variant **144** (pre-backfill-fix) / native_write **147**; EW Table.Tests 678 ×3
TFMs / DeltaLake 217; hermetic **53/53 @ 4152** and service **42/42 @ 1227**, both unchanged.

#### THE SHREDDING SPLIT — DONE (2026-07-28, EW-only, no Bridge/ABI change): gap 8's "general-purpose passenger", separated

He asked for variant **shredding on write** to be separated as *"a general-purpose passenger worth
separating"*, noting it "is also what drags in the new `Apache.Arrow.Operations` dependency on the Delta
layer". Both halves are done and **the dependency half costs nothing**: `EngineeredWood.Parquet` ALREADY
referenced Operations (upstream's own project) for shredded-read reassembly — we had only added it to
`DeltaLake.Table` — so the split lands in Parquet, where shredding belongs anyway (a physical-layout
concern, the VariantShredding spec), and **`Apache.Arrow.Operations` is now GONE from
`EngineeredWood.DeltaLake.Table` with zero net dependency change across the repo.**
**Verified, not assumed, that this is a real −1 and not a swap:** `Apache.Arrow.Scalars` — where
`VariantValue`/`VariantReader`/`VariantBuilder` live — is a dependency of **`Apache.Arrow` itself**
(checked in the nuspec), so the Delta layer keeps blob encode/decode with no package of its own.

**The target class ALREADY EXISTED** — `EngineeredWood.Parquet.Data.VariantShredding`, `internal`, holding
only `Reassemble` (the read half, used by `NestedAssembler`/`VariantNestedWrapper`). It is now `public` with
the write half beside it, so the pair reads as one owner of the layout decision. Three shape decisions, each
pinned by a test rather than described (`VariantShreddingTests`, 7):
- **`TryShred` takes already-DECODED `VariantValue`s** + a separate SQL-null mask, NOT a `VariantArray`. A
  host arriving with an encoded form must parse each row to decide anything, so passing the parsed values
  keeps the decode at ONE per row; a `VariantArray`-only entry point would force it to encode a canonical
  array and have us decode it again. `TryShred(VariantArray, out …)` is the convenience overload for a
  caller that genuinely starts canonical (it uses `GetLogicalVariantValue`, so a shredded input re-shreds).
- **It returns `false` rather than an unshredded array** when no schema applies — building one would
  re-encode every row and discard bytes the caller already holds. Our transport then builds the unshredded
  array from its ORIGINAL blobs, exactly as before.
- **The null mask is a separate parameter** because SQL null-ness rides storage VALIDITY and is distinct
  from a variant JSON null in the value bytes; conflating them changes what `IS NULL` means. One test
  asserts both in a single column (masked row → `IsNull`, `VariantValue.Null` row → present value).

**A bonus simplification on the read side:** `VariantTransport.ToTransportBlobs` no longer hand-rolls a
per-row `GetLogicalVariantValue` + `VariantBuilder.Encode` loop for shredded input — it normalises through
`Reassemble` and falls into the SAME metadata‖value concat the unshredded path already used, so two branches
became one. The reassembly is followed by a **checked post-condition** (a surviving `typed_value` throws)
because the concat would otherwise read the RAW `value` child, which is EMPTY for every shredded row — the
silent-empty-variant trap `VariantShredding`'s own remarks warn about.

**⚠ THE TRAP OF THIS CHANGE — MOVING CODE BETWEEN NAMESPACES CAN SILENTLY REBIND A TYPE NAME.** The moved
`WithValidity` calls `ArrowArrayFactory.BuildArray`. In its old home that bound to
**`Apache.Arrow.ArrowArrayFactory`** (handles struct); inside `namespace EngineeredWood.Parquet.Data` the
same unqualified name binds to **that namespace's own internal `ArrowArrayFactory`** (`ArrowArrayBuilder.cs`),
which throws `NotSupportedException: Cannot construct Arrow array for type 'struct'` — a type in the
enclosing namespace beats an imported one. It COMPILED (same method name and signature shape) and failed only
at runtime, and only on the SQL-null path, so only the null-mask test caught it. Both directions are now
explicitly `Apache.Arrow.`-qualified with the reason on them, including the two surviving call sites in
`VariantTransport` — those bind correctly today only because the Parquet type is `internal` and
`DeltaLake.Table` is not in its `InternalsVisibleTo`, i.e. adding one later would silently rebind them.
**Habit: after moving code into a different namespace, grep the moved block for unqualified type names and
check whether the destination namespace declares any of them.** Same class as the marker rename — a
compile-clean change that degrades behaviour rather than failing.
**Gates:** EW Table.Tests **678** × {net10.0, net8.0, net472} and DeltaLake **217** — the SAME counts as
before the split, which is the signal that relocating the shredder is behaviour-neutral for EW;
`Parquet.Tests` +7 (`VariantShreddingTests`) with its `parquet-testing` corpus failures unchanged at **115**
(the nested corpus we deliberately do not init — an unchanged failure COUNT is what proves no regression
there, since the tier can never be green); fabricator variant **157** / native_write **147** and hermetic
**53/53 @ 4165**, all exact.

**We also ADDED one thing upstream will want:** a `StageRowDeletesAsync(FileRowSelection)` overload beside his
ordinal-keyed one, both feeding the now selection-keyed core. His public API and its 11 test call sites are
untouched; the composition of hunks 11–13 is the interesting part of this merge — we BOTH re-cored
`ComputeDeletionVectorActionsAsync`, he to report `DeleteDvEdit`s + touched paths for `DeltaTransaction`, we to
key it by path, and those compose (his internal core, our key).

#### EW BUMP 2026-07-28 (second, same day) — clast master `9669796`: the FIRST CLEAN merge in four bumps, and `_metadata` CONFORMS to upstream's shape

Spotted while cutting the shredding offer off a freshly fetched master, not by looking for it. `git merge-tree`
predicted clean and delivered: **`DeltaTable.cs` did NOT conflict — the first bump where it didn't.** All 7 patch
symbols present after; Table.Tests **696** × {net10.0, net8.0, net472} (was 678, +18 upstream tests) / DeltaLake
**217**. **Inherited and worth naming: `519f695` makes `ReadFileAsync` ASK for the materialized row-tracking
columns when the read PROJECTS** — and a partitioned read always projects, so ids were previously resolved off
the wrong values. That reaches our codec read-back paths (`ReadRowsByRowIdsAsync`, the buffered-UPDATE
pre-image), so it is a free correctness fix, same class as the `525bf94` comparator find.

**`_metadata` NOW CONFORMS TO HIS SHAPE (user's call, and the right one).** His `9669796` emits the identity
pair as **two FLAT columns whose NAMES are literally** `"_metadata.row_id"` / `"_metadata.row_commit_version"`
(`RowTrackingConfig.RowIdColumnName`; dots INSIDE the name, not struct nesting). Ours was a four-member STRUCT
carrying the same identity plus the locator — one namespace, two encodings. Now:
`ReadAllWithMetadataAsync` appends **`_metadata.file_path` + `_metadata.row_index`, flat, both non-null**, and
**no longer re-emits the identity pair** (his columns, his resolution — one concept, one owner; our copy was
duplicating a resolution we do not own). `UpdateBySelectionAsync(RecordBatch)` reads the two flat columns
instead of walking a struct; the Bridge's `ReKeyUpdatesOntoMetadata` builds them.
**The signal that conforming was right rather than deferential: `MetadataPredicate` ALREADY used the flat
dotted names** (`FilePathColumn = "_metadata.file_path"`), so the struct was the odd one out — and those
constants are now the single source of the names, in EW and in the Bridge.
**Nothing capability-level moved.** The locator is what the selection APIs consume: `UpdateBySelectionAsync`
reads `file_path` + `row_index` and ignores identity entirely (a stable row id cannot say which file/position to
DV-mask), and `FileRowSelection` is a `path → positions` dictionary with no Arrow shape at all.
**Framing to keep for the offer:** these two columns are the **UNPACKED, spec-named form of
`_ew_row_address`** — the same physical address, spelled as the file that HOLDS the row rather than as its
ordinal in a path-sorted set — which is exactly what lets a DML boundary VALIDATE what it was handed (an
inactive `add.path` is recognisably wrong; a stale ordinal is indistinguishable from a fresh one). Conforming
turns the offer from a COMPETING shape into an EXTENSION of his convention, which is why it is now much more
offerable than the struct was.
**Two test changes are improvements, not translations:** the helper reads the locator from our surface and
identity from his and **ASSERTS the two streams align row-for-row** (the only thing making a zip legitimate);
and `WithoutRowTracking_ShapeIsUnchanged_AndTheIdsAreNull` became
`WithoutRowTracking_TheLocatorStillWorks_AndTheIdentitySurfaceRefuses` — asserting his deliberate refusal beats
asserting all-null ids, because "this table does not track identity" is the truth all-null columns would
misstate. (His other adoptable refusal, on a user column colliding with a generated name, comes for free.)
**Gates, targeted-first because the Bridge's copy-on-write UPDATE is a LIVE consumer:** `update` **63** /
`dv_default` **58** / `native_write` **147** / `row_tracking_virtual` **299**, all exact; then hermetic
**53/53 @ 4165** and service **42/42 @ 1227**, both unchanged. **The service tier matters specifically here** —
`verify_mssql_s3_polybase` is protocol 1.0 ⇒ DVs off ⇒ UPDATE takes exactly the copy-on-write path whose input
was re-keyed, and it is service-tier-only.
**⚠ PROCESS TRAP RE-HIT: a no-match sqllogictest filter exits ZERO.** I ran
`verify_delta_catalog_row_tracking_virtual` for a suite actually named `verify_delta_row_tracking_virtual` and <!-- check-docs:ignore (the wrong name IS the subject here) -->
got a silent blank, which reads exactly like a pass. Already recorded under CI; re-recording because it bit
during a LIVE-path gate, where a false pass is worst. Always read the assertion COUNT, never the absence of a
failure.

**⭐ CURT WROTE US A MIGRATION GUIDE — `doc/upstream-landing-notes.md` is no longer the only doc to read.**
A PR #4 comment (2026-07-28 03:05) plus a NEW **`doc/embedding-host-guide.md`** walk through what changed on
OUR side, "in the order I'd tackle it": (1) the `_ew_row_address` rename + `TransientRowAddress`; (2)
`PlanFiles` instead of a public pruner; (3) **stage work on a `DeltaTransaction` instead of driving the commit
loop — "this is the big one"**; (4) the create-time/row-identity parameters; (5) the buffered rebase relocating
rather than aborting; (6) a row-id bug; (7) the variant transport. **Items 1–5 were all already done on our
side** when it arrived, and two of his open questions are now CLOSED: his offer to *"prioritize implementing"*
the stable row-tracking id is moot (he built it in `9669796`), and item 6's question — did we write tables with
DUPLICATE stable ids, because every staging call restarted its row-id reservation — is **no, twice over**: our
flush makes exactly ONE `StageDataFilesAsync` call per transaction (his bug needed two staged appends) and
everything before the move used a single `CommitDataFilesAsync`. Reply:
[PR #4 comment](https://github.com/clast-project/engineered-wood/pull/4#issuecomment-5105893565).
**His `>> 40` note was the one real actionable, and for us it is a correctness matter rather than style
(fixed, parent `b1fe4c4`):** we carried **FOUR** copies of the split — `DeltaCatalog`, `DeltaReader`,
`DeltaNativeReader`, `DeltaRowIdFilter` — one with a comment conceding it "MUST match engineered-wood's". It
must, because the codec read path renames EW's `_ew_row_address` to `RowIdColumn` and passes ITS packed value
straight through to DuckDB, so a moved `PositionBits` would silently mis-decode (wrong ordinal, wrong position,
no error) — the same compile-clean-but-wrong shape as the variant marker rename and the `ArrowArrayFactory`
namespace capture. All four now derive from `TransientRowAddress.PositionBits`, with decodes via
`.FileOrdinal`/`.Position`. **Use his helpers for anything touching HIS column; our own DuckDB-side packing
(`PendingOrdinalBase` and up) deliberately shares that space, so it follows the same split by construction.**
**Item 7 is where I had answered the WRONG question and corrected it:** his version is MEASURED — the write
direction already passes the codec seam untouched, and the read side can split blob → `(metadata, value)` →
struct-of-binary in our `IDataFileReader`, with the library returning a canonical `VariantArray` we convert on
our side. Accepted his Delta-typed `ComputeAddColumn`/`AddColumnAsync` overloads as the better ALTER fix (no
marker in his wire contract), and told him about the **DuckDB PR the user filed to fix VARIANT over the Arrow C
interface** before he spends the 30 lines — if `ArrowAppender::FinalizeChild` learns nested extension types the
canonical struct crosses the ABI and most of the transport question dissolves, our marker included.

**Historical (the note as first written, before the merge):** two commits landed past `fe74b0c`, both touching
**`DeltaTable.cs`** — the file that had conflicted in every single bump:
- **`9669796` overlaps `ReadAllWithMetadataAsync` on the IDENTITY half ONLY — and the overlap is in the two
  members our own consumer IGNORES, so the offer is in better shape than it first looks.** His new
  `ReadAllWithRowTrackingAsync`/`ReadAtVersionWithRowTrackingAsync` append **two FLAT top-level columns whose
  NAMES are literally the strings** `"_metadata.row_id"` / `"_metadata.row_commit_version"`
  (`RowTrackingConfig.RowIdColumnName`; dots INSIDE the column name, not struct nesting; materialized value
  else `baseRowId + position` / `defaultRowCommitVersion`, both nullable, appended AFTER the read pipeline so
  `ProcessFileBatchesAsync`'s reconciliation never sees them). Ours is **ONE STRUCT named `_metadata` with
  FOUR members** — the same two identity members PLUS the non-null LOCATOR pair (`file_path`, `row_index`).
  **Checked, because it decides the offer: the LOCATOR is what the selection APIs consume, and upstream emits
  it NOWHERE in any shape.** `UpdateBySelectionAsync(RecordBatch updates)` — the round trip — does
  `GetFieldIndex(MetadataColumnName)`, REQUIRES a struct, and reads only `file_path` + `row_index`, with the
  identity members explicitly ignored (`DeltaTable.cs` ~6056/6072-6091); the Bridge's `ReKeyUpdatesOntoMetadata`
  fills only those two for the same reason. Identity cannot substitute — a stable row id does not say which
  file and position to DV-mask. `FileRowSelection` itself is a `path → positions` dictionary with no Arrow
  shape at all, so it is untouched either way. ⇒ the additive part (locator, + the struct the round trip
  binds) is unopposed; the DISAGREEMENT is confined to the identity pair. **An argument for our shape worth
  making: Spark's `_metadata` genuinely IS a struct**, so a flat column named `_metadata.row_id` reads
  identically in SQL while being a different schema — ours is the Spark-faithful encoding, his the pragmatic
  one. Note he refuses a non-row-tracking table rather than serving all-null columns, and refuses a user
  column colliding with a generated name — both worth adopting regardless of which shape wins. He also names
  the methods for the FEATURE deliberately (`…WithRowTracking` = durable IDENTITY vs `…WithRowIds` =
  snapshot-scoped ADDRESS), the same distinction `72b3888` drew at the column level.
- **`519f695` "a partitioned table's read never asked for the materialized row ids"** — a real bug fix, and
  our partitioned row-tracking/MoR paths are the ones that would be exposed to it. Evaluate against our tree
  at the bump rather than assuming we are immune.

**How that resolved (so the historical block is not mistaken for guidance): we CONFORMED to his flat shape.**
The Spark-is-a-struct argument above is real but was outweighed — extending his convention makes the locator
offerable where a competing struct would not be, and `MetadataPredicate` had been using the flat dotted names
all along. See the bump subsection above for the as-built.

**What remains ours after this bump:** the `FileRowSelection` selection-DML (V9/V10), `ReadAllWithMetadataAsync`'s
**LOCATOR pair** (`_metadata.file_path` / `_metadata.row_index` — reshaped to his convention; the identity pair
is now HIS) + `MetadataPredicate`, `UpdateBySelectionViaVectorsAsync`, `VariantTransport` (decision settled —
KEPT, marker renamed), and `VariantShredding`'s write half in the parquet layer. All five verified still absent
upstream. **Offerability order changed on 2026-07-28:** the shredding split went out as draft PR #6 (Curt asked
for it by name, it touches no Delta concept, and it removes the `Apache.Arrow.Operations` reference he objected
to); the **locator is now second**, because conforming turned it from a competing shape into a two-column
extension of a convention he just established.

#### THE BUFFERED FLUSH IS ON EW's `DeltaTransaction` — our OCC loop is GONE (2026-07-28, EW + Bridge, no ABI)

`DeltaCatalog.FlushDmlTransactionAsync` no longer hand-rolls the commit loop: it stages onto a
`DeltaTransaction` and calls `CommitAsync()` ONCE. **234 → 187 lines, and `CheckLogicalRebaseAsync` /
`RebaseDvDmlActionsAsync` now have ZERO Bridge callers** — the conflict check, the rebase, the retry, the
row-level DV remap and the per-attempt idempotency guard are engineered-wood's to keep correct. That matters
because upstream named the hazard itself: those invariants (re-rebase from the ORIGINAL staged actions, never
from a prior attempt's; pass `rowLevelDml` or silently get file-granularity conflicts) are enforced by no type.

**Four EW additions were required, each a real gap for a host that owns its data plane, each mutation-tested:**
- **`StartTransaction(snapshot)`** — `StartTransaction()` pins `CurrentSnapshot`; our base is the version the
  transaction READ (statements earlier, and we cannot hold the table open across ABI calls). From the latest
  version the set of "commits landed since" is EMPTY, so the validation would be VACUOUS — not merely
  mis-pinned. The ctor already took a snapshot; this is the 4th instance of a pattern upstream established
  (`PlanFiles(snapshot:)`, `ComputeDeletionVectorActionsAsync(resolveAgainst:)`, `RebaseDvDmlActionsAsync(from:)`).
  Mutant (ignore the argument) fails 2 of 4 tests.
- **`StageAppTransaction(appId, version, expectedPrevious)`** — the idempotent-producer CAS must be
  re-validated on EVERY attempt, which `StageActions` + a hand-built `TransactionId` cannot do; its own doc
  rules itself out ("anything carrying snapshot-relative state belongs in a typed method"). The failure needs
  two producers running one batch: ours loses the race, the retry's read-set check PASSES (a concurrent append
  invalidates nothing we read), and the batch commits a SECOND time. Mutant (keep only the base pre-check,
  drop the per-attempt one) fails exactly the twin-producer test — i.e. the check a caller *could* write for
  itself is not the one that matters.
- **`StageDataFilesAsync` + `SetOperation`** — `StageDataFiles` was a REDUCED peer of `CommitDataFilesAsync`,
  missing `identityValuesPreGenerated` (so an identity table's appends could not be staged AT ALL),
  `deletedPositionsByFileIndex` (the same-txn INSERT-then-DELETE inline DV, slice C3), and the operation name
  (his inference yields `"WRITE"` for anything mixed; our suites pin `"TRANSACTION"`/`"UPDATE"`/`"ADD COLUMNS"`).
  Kept ADDITIVE: his sync `StageDataFiles` is untouched, the new one is a sibling — async for the same reason
  `StageRowDeletesAsync` is, because hiding rows means WRITING a vector, and that write is hoisted into
  `BuildInlineDeletionVectorsAsync` so the action builder stays sync.
- **`StageReadPredicate` / `StageWholeTableRead` + the isolation gate** — see below; the only place we changed
  his semantics rather than extending them.

**⚠ THE SEMANTIC FIND: row-level reconciliation ignored the isolation level, in BOTH directions.** Upstream's
loop derives `rowLevel` purely from "are there DV edits", so (a) under **`serializable`** two deletes touching
one file reconciled because their rows were disjoint — admitting exactly the interleaving that level exists to
forbid, since there commit order IS the logical order; and (b) under **`write_serializable`** the read-check
exemption was NARROWER than the level's definition — only the RECONCILED paths were exempt, so a file we
merely READ and never touched could be compacted away by a concurrent writer and abort us, though no row we
delete was invalidated. Ours had always been the full skip (reads don't serialize under WS — Databricks' WS
matrix). Both halves now hang off ONE gate: `rowLevel` is true only under write_serializable. **Our suite
caught both** (`row_level_concurrency:162` "Query unexpectedly succeeded" = (a); `transactions:537`
concurrentDeleteRead = (b)) — the value of pinning both isolation levels rather than just the default.

**Process notes worth keeping.** (1) A first attempt reworded EW's row-level conflict message to match ours
and broke FOUR upstream tests that pin the substring `"row level"`; reverted, and OUR three `.test` pins moved
to upstream's wording instead — aligning the two phrasings upstream uses for one condition
(`RebaseDvDmlActionsAsync` says "row-level conflict on file", `ResolveRowLevelDeletesAsync` says "conflicts at
row level") is something to SUGGEST, not impose. (2) **`immediate_transaction_mode` does NOT help the pin
question** (asked + analysed): it controls when DuckDB starts ITS transaction, while our pin is per TABLE at
first scan — at `BEGIN` we do not yet know which tables a transaction will touch, and resolving a version for
every table in the catalog is the enumeration cost we avoid. (3) **Holding the `DeltaTable` open across ABI
calls would be a real perf win** but the blocker is NOT statefulness: `DuckDbTableFileSystem` CAPTURES the
per-call opener (`ClientContext*`), and the rollback path gets no opener at all — so the prerequisite is making
the FS resolve `AmbientOpener.Current` lazily per call. Not needed for CORRECTNESS since the pinned-snapshot
overload, but **the cost is bigger than "N× per multi-statement transaction" — it is per TABLE REFERENCE per
STATEMENT, and MEASURED (2026-07-29):**

| statement (local codec catalog, `native_read` off = the default) | snapshot constructions |
|---|---|
| `SELECT sum(id) FROM t` (steady state) | **4** |
| `SELECT … FROM t a JOIN t b` (self-join) | **8** |
| three references to `t` in one statement | **12** |
| `INSERT INTO t SELECT … FROM t a JOIN t b` (autocommit) | **10** (8 scan + 2 write) |
| the same INSERT inside `BEGIN … COMMIT` | **13** |
| any of the above with `native_read true` | **+1** (the shared version pin) |

Dead linear at **4 per reference**, decomposed and confirmed as **2 `ScanTable` calls per reference** (the
bind-time `spec == null` schema probe + the execution) **× 2 opens per call** (`GetSchema`/`GetSchemaAt`, then
`Stream`/`StreamAt` on the codec path or the file listing on the native one). Method: every
`DeltaTable.OpenAsync` is preceded by `TableFileSystems.Create`, so ONE temporary debug line there counts opens
exactly; a second Delta table scanned between the statements under test delimits them in the log (its own opens
show up under its own path). Probe reverted after measuring. Each open costs a `_delta_log` LIST — which
`ExternalFileCache` does NOT serve (it caches file CONTENT ranges, not listings) — plus the commit/checkpoint
reads and the replay CPU, so on OneLake/S3 the repeated listing dominates. **Only the resolved VERSION is
shared** (`SnapshotPinning` caches a `long` per (txn, table), never a `DeltaTable`).

**A CONSISTENCY GAP found by the same measurement — FIXED the same day (2026-07-29, C#-only, no ABI); the
diagnosis is kept because it explains the shape.** Fix: the codec path's schema fetch already opens the table
at latest, so `DeltaReader.GetSchemaAndVersion` (new; mirrors the existing `GetSchemaAndRowTracking`
same-open pattern) reports the version it saw and `ScanCodec` seeds `SnapshotPinning` with it — **zero extra
IO**, deliberately NOT via `ResolveVersionAsOf`, which would open the log again. `ScanTable`'s pin READ lost
its `IsExplicit` gate so later references consume the seed; reading the pin BEFORE the schema fetch is
load-bearing (it makes schema and data come from one version, which seeding alone would not guarantee if a
concurrent ALTER landed). The explicit-transaction pin is instant-resolved and untouched — `PinVersion`'s
`GetOrAdd` never overwrites it. **`verify_delta_autocommit_pin` (34)**: the seeding branch runs at most ONCE
per (txn, table), so the "delta codec pin" log-line COUNT *is* the sharing property — exactly one however
many times the statement names the table (self-join, three-way, `UNION ALL`, correlated re-scan,
`INSERT INTO t … FROM t JOIN t`), plus a native_read catalog emitting none. **MUTATION-TESTED**: restoring
the `IsExplicit` gate makes a SINGLE-reference statement log **2** (bind probe + execution each seeding
independently) and the suite fails — so the assertion distinguishes all three states (0 = never pinned,
2-per-reference = seeded but not shared, 1 = correct). Deliberately NOT attempted: an end-to-end racer for
the interleaving itself — a concurrent commit cannot be scheduled BETWEEN two scans of one statement from
sqllogictest, so it would be flaky rather than load-bearing; that reading AT a pinned version yields that
version's data is already covered by the explicit-txn snapshot sections. **The diagnosis, for the record:**
The version pin was consulted
on the codec read path ONLY when `_txnBuffer.IsExplicit(scanTxn)` (`DeltaCatalog.cs` ~1171), so in AUTOCOMMIT
`pinnedReadValue` is null and **each scan opens at LATEST independently** — the +1 pin open appears in the
table above only for the `BEGIN` row, which is the empirical proof. Two references to one table can therefore
straddle a concurrent commit (reference `a` reads v5, `b` v6): a self-join, `t UNION ALL t`, a correlated
subquery re-scanning `t`, or `INSERT INTO t … FROM t JOIN t`. `native_read` is UNAFFECTED — it pins whenever
`txn != 0` (~1434), autocommit included. The in-code comment "autocommit statements keep reading latest (a
single codec statement is one snapshot anyway)" is true for ONE reference and false for two. **The gate is
INHERITED, not decided — and it must STAY for DML, for a CAPABILITY reason, so do not "simplify" it away:**
`MarkExplicit` (`7cf1f8a`, ABI v60) exists because the buffered DML path is strictly LESS CAPABLE than the
direct per-statement one — it expresses a DELETE as buffered DV actions and CANNOT express a COPY-ON-WRITE
rewrite, so a `deletion_vectors false` table (the protocol-1.0 PolyBase/SQL-Server-readable recipe) can only
be deleted from directly; `EnsureBufferedDmlEligible`'s first guard still says exactly that ("run it in
autocommit (copy-on-write)"). CDF capture was the SECOND such capability at the time (slice C2 later taught
the buffered path eager `_change_data` files, so the residual CDF guard now covers only identity/IcebergCompat).
Routing autocommit through the buffer would therefore have BROKEN working capabilities — it was never a cost
optimization (in autocommit one statement is one commit either way, so there is nothing to win). **That
reasoning is entirely about WRITES.** The codec READ pin was later written INSIDE that pre-existing
explicit-only block (`20ec7d5`, "snapshot reads by default") and none of it applies to a read: the block is
correctly explicit-only because read predicates feed a COMMIT-time conflict check, but the PIN rode along. ⚠ Note what
this means for any future "simplification": **dropping the `IsExplicit` gate from the DML side would be a
capability regression** (autocommit DELETE on a `deletion_vectors false` table would lose copy-on-write), which
is why the fix seeds the pin instead of touching that gate — only the pin's READ was ungated.

**Still hand-rolled, by upstream's own constraint** ("append-shaped only: the overwrite family removes the
active set, which is exactly what a rebase cannot re-derive"): `FlushCreateTransaction`, CREATE OR REPLACE,
partition overwrite, and the pending-CREATE path (no table exists yet to open a transaction on).

**Gates:** EW Table.Tests **678** × {net10.0, net8.0, net472} (was 656 after the bump); targeted-first
`transactions` **941** / `txn_version` **51** / `row_level_concurrency` **70** — all three at their exact
historical counts — then hermetic **53/53 @ 4152** and service **42/42 @ 1227**, both unchanged. For a rewrite
of the buffered-DML commit path, unchanged counts across all five are the signal.

#### `TransientRowAddress` does NOT retire the selection APIs — and here is the test that decides it

Asked directly (2026-07-28) whether upstream's new address type makes our path-keyed `*BySelection*` surface
redundant. It does not, but **the argument changed**: we neither eliminated ordinals nor should want to —
`TransientRowAddress` makes them a documented first-class concept, and DuckDB's `rowid` genuinely IS one
BIGINT, so a host must mint and decode a packed address regardless. What survives is narrower:

> An ordinal is a fine **address** for a host to mint and decode. It is the wrong **key** for a library's DML
> boundary to accept, because at that boundary a stale address is indistinguishable from a fresh one.

Neither motivating defect is touched by the new type: the lossy round-trip is still there (the type names the
integer in the middle), and so is the silent skip. **The cheap alternative — keep ordinals, make them strict —
was evaluated and does NOT work**, which is now pinned rather than argued: our existing coverage only had the
OUT-OF-RANGE case ("deletes nothing"), which a range check would catch. The new
`OrdinalKeyed_AfterAConcurrentRemoveRenumbersTheSet_DeletesTheWRONGRow` does the case it cannot — a concurrent
commit REMOVING an earlier file renumbers the path-sorted set, so a captured ordinal still EXISTS (nothing can
reject it) and names a DIFFERENT file: the delete succeeds and removes **a row nobody selected**. Silent WRONG
DATA, strictly worse than a silent no-op. (Construction gotcha: the intended ordinal must be **1**, not 2 —
removing ordinal 0 shifts old ordinal 2 INTO slot 1, so aiming at 2 goes out of range while aiming at 1 hits
the wrong file. The first draft got this backwards and the test failed, correctly.)
Upstream's own doc supplies the argument: the address "says WHERE a row sits rather than promising an identity
it cannot keep", and a concurrent append renumbers ordinals.
**Shape to keep:** selection forms are the CORES, rowid forms are thin adapters retaining the historical
leniency (upstream's callers + its 11 test call sites). `ReadRowsByRowIdsAsync` stays rowid-keyed and SHOULD —
it carries per-ROW identity across the boundary (`rowIdsOut` beside `sourceRowTrackingOut`), so path-keying its
input alone removes nothing; that is the `_metadata` question, not the selection one.
**Upstream pitch, revised:** not "replace ordinals" (he just invested in the type) but "the address type is
right; the DML boundary needs a key that fails loudly — here is a test where the ordinal form deletes the wrong
row and neither a range check nor the new type can see it."

**UPSTREAM: this is the STRONGEST candidate of the whole seam effort** — a capability EW genuinely lacks, proven
in production against Spark, additive, no magic strings (unlike the predicate lowering). Offer it ahead of the
rest. **Process lesson recorded twice in one day:** a callback-carrying overload added to satisfy a caller gets
tested "by proxy" through that caller and its OWN contract (row-alignment, absoluteness, granularity) stays
unpinned — which is exactly what silently breaks a keyed consumer while every existing assertion stays green.
Both times the gap was found by review, not by the suite.


---

## FULL PATCH-SET AUDIT vs `upstream/main` = `v0.2.0` = `a99cc41` (2026-08-03)

Our pin `d9d204b` on `fabricator-patches`. **Only 2 upstream commits behind** (`#58` CI, `#59` docs — both
non-functional, so a bump gains nothing but is free).

**⚠ Read the diff with `--stat=200` or no `--stat` at all. A `| tail -N` on `git diff --stat` silently drops
the head of the file list, and doing exactly that in this session produced a confident, wrong claim that
`DeltaTable.cs` had been absorbed upstream.** It has not.

Totals: **19 files, +3389/−47** — of which **9 production files, +868/−45**; the remaining 10 are tests.

### Every production file, with a verdict

| file | +/− | what it is | verdict |
|---|---|---|---|
| `Concurrency/ConflictChecker.cs` | +42 | `IsBlindAppend` consumes `commitInfo.isBlindAppend`; old logic renamed `InferBlindAppend` | **OFFER** — general correctness, see §isBlindAppend |
| `DeltaTable.cs` | +409/−38 | 3 new members + 2 modified (below) | **SPLIT** — see below |
| `VariantTransport.cs` | +322 | whole file, `internal static class VariantTransport` | **KEEP OURS** — temporary, DuckDB #24157 |
| `Schema/SchemaConverter.cs` | +50 | `VariantTransportExtensionName = "ew.variant_transport"`, `IsVariantTransportField` | **KEEP OURS** — variant transport |
| `DeltaTransaction.cs` | +26 | `ExemptRowLevelFromWholeTableRead` | **OFFERABLE** — see caution below |
| `DeltaTableOptions.cs` | +15 | `VariantTransportBlob` | **KEEP OURS** — variant transport |
| `EngineeredWood.DeltaLake.Table.csproj` | +5 | **a COMMENT ONLY** (why Apache.Arrow suffices, why the shredding toolkit is deliberately not referenced). No PackageReference change | **OFFER or DROP** — free either way |
| `DeltaFilePruner.cs` | +4 | **a doc comment ONLY** (`<para>` saying callers reach it via `PlanFiles`) | **OFFER or DROP** — free either way |
| `doc/codec-seam-investigation.md` | +2/−2 | doc text | trivial |

So ~**392 of the 868 lines (45%) are the variant transport** (322 + 50 + 15 + 5), which is ours by design.
Another **9 lines are pure comments** in two files. The real negotiable surface is `DeltaTable.cs` (409) plus
`ConflictChecker` (42) plus `DeltaTransaction` (26).

### `DeltaTable.cs` — NEW vs MODIFIED, established by grepping `upstream/main`

| member | in main? | notes |
|---|---|---|
| `UpdateBySelectionViaVectorsAsync` (public, ×2 overloads) | **NO — ours** | the merge-on-read UPDATE |
| `WriteChangeDataFilesAsync` (public) | **NO — ours** | CDF file writing |
| `BuildInlineDeletionVectorsAsync` (internal) | **NO — ours** | inline DV construction |
| `UpdateAsync` | yes (16 hits) | we MODIFIED it |
| `RebaseDvDmlActionsAsync` | yes (3 hits) | we MODIFIED it (the buffered-DML-through-OPTIMIZE remap) |

## ⚠ THE `*BySelection*` QUESTION — **RESOLVED 2026-08-03 THE OTHER WAY: IT MOVED TO THE BRIDGE, AND IS GONE FROM EW**

**The section below is the SUPERSEDED verdict. Its three "blockers" were wrong, and the reason they were wrong
is the transferable part: it asked whether the METHOD BODY could be RELOCATED — which does need its `internal`
callees — instead of whether the EFFECT could be COMPOSED from the public seams.** `DeltaTransaction` **is** that
seam, and it was built for this shape.

**What made it possible, all PUBLIC and all UPSTREAM (verified byte-identical signatures against `upstream/main`):**

| need | public upstream API | note |
|---|---|---|
| the `internal` DV core | **`DeltaTransaction.StageRowDeletesAsync(RowSelection)`** | calls `ComputeDvActionsWithEditsAsync` FOR us (`DeltaTransaction.cs:442`) and records `_dvEdits`/`_removedPaths` — so blocker 1 was a public door all along |
| scoped read of the matched rows + their identities | **`DeltaTable.ReadRowsAsync(RowSelection, DeltaRowReadOptions)`** | NOT a whole-table read. Its own doc says `DeltaRowMetadata.RowTracking` is *"the one to hand back to `WriteDataFilesAsync`' `materializedRowIds`"* — upstream DOCUMENTS this composition |
| post-images keeping their ORIGINAL stable ids | **`WriteDataFilesAsync(…, materializedRowIds:)`** | already public upstream; this is the piece expected to block and did not |
| one atomic version | `StageDataFilesAsync` + `StageChangeDataAsync` + `CommitAsync`, `Operation = "UPDATE"` | `StageChangeDataAsync`'s doc names "an update's pre- and post-images" explicitly |
| `ActiveFilesByPath` (internal) | `PlanFiles` | the Bridge already used it for ordinal→path |

**It is also the shape the BUFFERED path already used**, which is the argument that should have settled it
immediately: `DeltaCatalog.BufferUpdateRows` reads pre-images, substitutes SET values, collects original stable
ids and stages DV-delete + co-staged append into one commit — entirely on public primitives. Autocommit was the
OUTLIER calling a bespoke EW entry point. This removes a divergence rather than creating one.

**Three things the move BUYS, because the retired method committed via `CommitDataFilesAsync(expectedVersion:)`:**
that is a bare compare-and-set, so ANY concurrent commit failed the statement; `DeltaTable.cs:5479` reads
`catch (DeltaConflictException) when (attempt < 16 && expectedVersion is null)`, so **the OCC retry loop was
disabled outright**; and no per-file DV edits were recorded, so **there was no row-level reconciliation on this
path at all**. It also now honours the TABLE's `delta.isolationLevel` (the retired method hardcoded nothing and
simply CAS'd) — resolved from the configuration the update path already reads, so no extra `_delta_log` LIST,
via a shared `DeltaReader.EffectiveSerializable` that `DeltaCatalog` now delegates to so the precedence rule
stays expressed ONCE.
- ⚠ **The concurrency gain is a MECHANISM claim, not a measured one — see
  [delta-transactions.md](delta-transactions.md) §8.5 for why measurement was not available on this box**, and do
  not upgrade the wording without a measurement.
- ⚠ **ONE deliberate narrowing, and it is not covered by any suite.** Validation now comes from
  `StageRowDeletesAsync` → `ValidateWritable(snapshot, isAppend: false)`, which is `ProtocolVersions.
  ValidateWriteSupport` + **`RejectRowTrackingWrite`** + `HonorWriterFeatures` (`DeltaTable.cs:4228`). The retired
  method called `HonorWriterFeatures` ALONE — as does the autocommit DV `DeleteRowsAsync` — so the new path is
  stricter by exactly `RejectRowTrackingWrite`: a table with row tracking ON but the two spec-required
  materialized column names ABSENT (spec-invalid; anything `CreateAsync` makes has them) is now REFUSED where it
  previously proceeded with `materialize = false`, i.e. **silently reassigned row identity**. The refusal is the
  better answer and it matches what every DML through a `DeltaTransaction` already does, which is the point of
  the migration — but it is a behaviour change, it is reachable only via a foreign writer, and the hermetic tier
  (5686, unchanged) does not exercise it. Noted rather than "verified".

**What was REMOVED from EW (218 lines):** `UpdateBySelectionViaVectorsAsync` (both overloads, 196) and
`BuildInlineDeletionVectorsAsync` (22). **`WriteChangeDataFilesAsync` (45) STAYS for now** — the first removal
attempt took it too and the Bridge failed to compile: the BUFFERED CDF path (`DeltaCatalog.WriteCdcFilesAsync`)
needs it. ⚠ A grep of EW alone said "3 occurrences, all inside the island"; the second consumer was in the
BRIDGE. **Grep both trees before calling a member self-contained.**

### Why `StageChangeDataAsync` does NOT replace `WriteChangeDataFilesAsync` — and what does (2026-08-03)

The obvious question, since the autocommit MoR UPDATE now uses `StageChangeDataAsync` — and sharper still once you
notice `StageChangeDataAsync` CALLS the very method we want. It cannot serve the buffered path, and the reason is
visible in its four-line body:

```csharp
public async ValueTask StageChangeDataAsync(...)          // ← ValueTask: returns NOTHING
{
    EnsureOpen();                                          // ← requires a LIVE transaction
    var files = await _table.WriteChangeDataFilesForAsync(_baseSnapshot, …, written: _written);
    StageInternal(files);                                  // ← the actions vanish INTO this transaction
}
```

It is `WriteChangeDataFilesForAsync` **plus two things we specifically do not want:**

1. **`EnsureOpen()`** — an instance method on a transaction, and the buffered path has none at statement time (it
   is created at FLUSH, `DeltaCatalog.cs:3653`).
2. **`StageInternal(files)` with a `void` return** — it files the actions into THAT transaction and keeps no
   receipt. We need the `CdcFile` list RETURNED, to park on `pending.PendingCdc` and re-stage later via
   `txn.StageActions(baseExtra)` (`DeltaCatalog.cs:3352` → `3721`) — into whatever transaction the flush creates,
   **including a fresh one after an OCC reopen**. This is the crisp reason: "it calls the method we want" is not
   enough when it then swallows the result.

The second consequence: deferring the call to flush would hold the pre/post-image **ROWS** in memory until COMMIT,
exactly what eager CDC capture (slice C2) exists to avoid.

**⚠ CORRECTION (2026-08-03) — an earlier version of this section gave a THIRD reason that is FALSE, and the
question that exposed it was "would an OCC retry rewrite the CDF parquets?".** It claimed that creating the
transaction early "fights the flush's OCC retry, which reopens at latest — parked actions survive a reopen, a
consumed staging call does not". **`FlushDmlTransactionAsync` has NO retry loop.** The retry is INSIDE
`txn.CommitAsync`, which re-rebases from the ORIGINAL staged actions and never re-runs staging — the comment at
`DeltaCatalog.cs:3777` says so: *"ONE call replaces what used to be a hand-rolled OCC loop here … re-rebase from
the ORIGINAL staged actions, never from a prior attempt's — are engineered-wood's to keep now."* The false reason
described that retired hand-rolled loop; it was written after mistaking the OTHER retry loop
(`DeltaCatalog.cs:2720`, around `CommitDataFilesAsync` on the eager-write path) for the flush's.
- **So: a retry does NOT rewrite CDF files, in either design.** Staging happens once; only the commit is retried.
- **And an early-created, long-lived `DeltaTransaction` per (txn, table) COULD use `StageChangeDataAsync`** —
  write eagerly per statement, stage into it, commit at flush. That is an ARCHITECTURAL change (one open EW
  transaction per table for the whole DuckDB transaction, each pinning a snapshot, all needing abort on ROLLBACK),
  not an impossibility. State the offer as **"the smallest change that preserves the current architecture"**, never
  as "no alternative exists".

#### Why there is no `DeltaTransaction` at statement time (the recurring question)

There IS a DuckDB transaction. An EW one needs something DuckDB's does not guarantee — **a table that already
exists on storage** — plus three softer things:

1. **CREATE-in-transaction makes it IMPOSSIBLE, not merely awkward.** `StartTransaction()` is an instance method on
   `DeltaTable`, and `DeltaTable.OpenAsync` reads `_delta_log`. Inside
   `BEGIN; CREATE TABLE t …; INSERT INTO t …; COMMIT;` there is no `_delta_log` until the flush writes version 0,
   so at the INSERT there is no object to call it on. This is why the buffer carries `PendingCreate`
   (`DeltaCatalog.cs:2165/2181`) and why reads inside the transaction are served by our own `ScanPendingCreated`
   (`:1476/:1777`) rather than by EW.
2. **Scope mismatch.** A DuckDB transaction spans MANY tables; an EW transaction is PER TABLE ⇒ N of them, created
   lazily, each with its own lifecycle.
3. **Resource lifetime.** The Bridge opens and disposes the `DeltaTable` per operation; holding one open per table
   for the DuckDB transaction's life keeps filesystem + snapshot state alive — live remote state on OneLake/S3.
4. **Read-your-writes — and this is the loop back to the no-getter finding.** Because staged actions cannot be read
   back out of a `DeltaTransaction`, one CANNOT serve reads of its own pending state. The buffer can.

⇒ **The buffer is not a substitute for a transaction; it is what makes CREATE-in-transaction and read-your-writes
possible, neither of which a `DeltaTransaction` can do.** It therefore has to exist regardless, and once it holds
the pending state anyway, staging at flush is the natural design rather than a workaround. A long-lived transaction
beside it would duplicate what the buffer already tracks.

**⚠ AND THE CLEVER WORKAROUND DOES NOT WORK — "create a throwaway transaction, `StageChangeDataAsync`, take the
actions, dispose it".** It fails twice, and the second failure is destructive:

1. **There is no way to read the actions back out.** Every action-related public member on `DeltaTransaction` is a
   SETTER (`StageDataFiles`, `StageDataFilesAsync`, `StageActions`, `StageChangeDataAsync`); `_dataActions` has no
   getter and `Written` is `internal` (`DeltaTransaction.cs:144`). The "take the actions" step has no API.
2. **Disposing the throwaway DELETES the CDC files it just wrote.** `StageChangeDataAsync` registers them in the
   transaction's ledger (`:500`, `written: _written`), and `AbortAsync` collects that ledger
   (`:847`, `DeleteWrittenFilesAsync`) — with `DisposeAsync() => AbortAsync(...)`. So `await using` on the
   throwaway destroys the output. NOT disposing "works" only by abandoning a transaction and trusting that nobody
   ever adds a `finally` — the inverse of the `await using` discipline adopted at EW #49, where one stray dispose
   is silent data loss. (`_written.Clear()` at `:808` is the COMMIT path: after a real commit the files belong to
   the table. That is the only other way out of the ledger, and a throwaway never commits.)

**This is what validates dropping `WrittenFileLedger?` from the proposed public overload** — not cosmetics. For
this caller the CDC files must NOT be owned by a transaction that can abort: they are owned by the DuckDB
transaction's lifecycle and reclaimed on ROLLBACK by `DiscardDataFilesAsync` (§7). `written: null` is the
semantically correct call, and no transaction-mediated route can express it.

**⚠ FIRST, A CORRECTION WORTH KEEPING: EW's own autocommit DML does NOT use `StageChangeDataAsync`.** Its
`DeleteRowsAsync` / `UpdateRowsAsync` / append paths call the internal `ChangeDataFeed.CdfWriter.WriteAsync`
**directly** (7 sites: `DeltaTable.cs` 3148, 3502, 3511, 6134, 6288, 6743, 6747) and fuse the cdc actions into
their own commit. `StageChangeDataAsync` is a HOST-facing API — inside EW its only use is its own body
(`DeltaTransaction.cs:499`). The one autocommit path that uses it is OURS, the new MoR UPDATE, because we assemble
that commit ourselves. Do not describe the two as one mechanism.

**THE OFFER: make the internal PLURAL public. Upstream already HAS it.**
`WriteChangeDataFilesForAsync` (`DeltaTable.cs:5760`, **`internal`**) is the partition-splitting plural, and it is
what `StageChangeDataAsync` calls. **Our 45-line patch is essentially a PUBLIC DUPLICATE of it.**

```csharp
internal async ValueTask<IReadOnlyList<CdcFile>> WriteChangeDataFilesForAsync(
    Snapshot snapshot, RecordBatch rows, string changeType, CancellationToken ct,
    Int64Array? rowIds = null, Int64Array? rowCommitVersions = null,
    WrittenFileLedger? written = null)      // ← `internal sealed class` (WrittenFileLedger.cs:24)
```

One blocker on exposing it VERBATIM: the trailing `WrittenFileLedger` parameter is an internal type, so the offer
is a **public overload without it** — that ledger is for abort-time orphan reclamation, which a caller parking
actions on a buffer does not have anyway (we would pass null). Bonus: the signature already takes
`rowIds`/`rowCommitVersions`, i.e. the CDF identity our feed currently leaves NULL, so taking it also opens the
route to fixing that later.

**Ranked, because an earlier version of this section recommended the WORSE one:**

| offer | result |
|---|---|
| **public overload of `WriteChangeDataFilesForAsync`** | our 45 lines go, **zero duplication anywhere** — the Bridge just calls it |
| public `PartitionUtils` (`internal static class`, `PartitionUtils.cs:14`) | our 45 lines go, but ~25 lines of split + logical→physical re-key get DUPLICATED in the Bridge. Strictly worse |

For completeness, the pieces our wrapper is built from and their reachability from the Bridge: the SINGULAR
`WriteChangeDataFileAsync` (`DeltaTable.cs:3720`) is **public** — and its doc already describes the eager-capture
pattern verbatim (*"the caller's to fuse into a later commit via `CommitDataFilesAsync`' `extraActions`"*) —
`ColumnMapping.GetMode`/`BuildLogicalToPhysicalMap` are **public** (`ColumnMapping.cs:41/225`), and
`PartitionUtils.SplitByPartition` is **not** (internal class). So the public workflow upstream documents is
completable only on an UNPARTITIONED table; that is the completeness gap to name in the offer.

⚠ **Do NOT hand-roll the split in the Bridge instead.** The risk is not the grouping, it is Delta's
partition-value STRING ENCODING (nulls, dates, timestamps, decimals) having to agree byte-for-byte with what EW
writes for DATA files, or a CDF file's `partitionValues` will not match its data siblings. The Bridge's existing
partition handling READS those values from DuckDB's `RETURN_STATS.partition_keys`
(`DeltaGlobalTableFunction.cs:961/1043`) and never FORMATS them, so this would be new formatting code duplicating
EW's — the drift shape this patch set exists to avoid.

**Measured result.** Production patch set **867 → 649 insertions** (`DeltaTable.cs` **447 → 229** changed lines);
EW Table.Tests **877 → 872** (exactly the 5 tests of the retired member, deleted from our own
`MetadataColumnTests.cs`; the two `UpdateBySelection_*` tests that survive exercise upstream's
`UpdateRowsAsync`). Equivalence gate: hermetic **63/63 — 5686**, byte-identical to the pre-change count, plus
`verify_delta_catalog_update` 63 / `_changes` 73 / `_row_level_concurrency` 93 / `_row_tracking_virtual` 299 on
BOTH engines.

**Consequence for the upstream plan: `RowUpdateMode` is SOLVED BY REMOVAL and is OFF the offer list.** There is no
divergence left for it to retire and we have no need for it, so do NOT bring it — the API gap it would close (EW's
`DeleteRowsAsync` takes a `RowDeleteMode` while `UpdateRowsAsync` has none) is EW's business, not ours, and
spending credibility on a request we do not need weakens the ones we do.

**THE LIVE OFFERS (sizes are the RE-FRAMED asks, not our patch sizes — see §THE REFRAME PASS):**

| offer | ask | nature |
|---|---|---|
| **`ConflictChecker`** — consume `commitInfo.isBlindAppend` | 42 lines, `internal` class, no API surface | correctness |
| **public overload of `WriteChangeDataFilesForAsync`** | ~5 lines (visibility; drop the `internal`-typed `WrittenFileLedger?` param) | inconsistency — public singular, internal plural ⇒ their documented eager-capture workflow completes only on an unpartitioned table. **Replaces** offering our 45-line wrapper |
| **`ExemptRowLevelFromWholeTableRead` AS-IS** | 26 lines | **NOT an inconsistency — a DEPARTURE from Delta's `concurrentDeleteRead` rule**, and already the "explicit per-transaction opt-in" shape upstream said it would require. ⚠ The facet-split alternative is **RETRACTED**; see the section below, and note our opt-in is currently UNCONDITIONAL (a real, untested hazard) |
| a transaction that can CREATE a table | new API | see §7.1 of [delta-transactions.md](delta-transactions.md) — makes `BEGIN; CREATE; INSERT; COMMIT` one version |

**NOT offers, and label them honestly if they ever come up:** `RowUpdateMode` (solved by removal, above);
`VariantTransport` (ours by design, expires with DuckDB #24157); "readable staged state" — a `ReadAsync` that
overlays a transaction's own uncommitted actions, which is a genuine new CAPABILITY rather than an inconsistency,
and the precondition for replacing the buffer with a long-lived transaction.

### THE STRATEGY — how the fork-vs-upstream question actually resolves (2026-08-04)

**The goal** (user, 2026-08-04): run on ORIGINAL upstream engineered-wood, with our needs met by PRs that have a
high probability of being merged. Only if that proves impossible do we maintain our own — and then **it must be
clear IN THE CODE what our amendments are.**

**The variant transport is 392 of the 649 production lines (60%)** — `VariantTransport.cs` 322 +
`SchemaConverter` 50 + `DeltaTableOptions` 15 + csproj 5 — and exists only because DuckDB cannot carry a nested
VARIANT across the C data interface (duckdb/duckdb#24157). Upstream would be right to decline a workaround for
another project's bug, so it is **OURS-BY-DESIGN** and must never be offered.

**⚠ BUT IT DOES NOT HAVE TO LIVE IN EW — VERIFIED 2026-08-04, and this supersedes an earlier claim in this section
that a `PackageReference` was "gated on DuckDB #24157, not on Curt".** That framing was wrong: the transport is a
BOUNDARY conversion, and the boundary that matters is ours, not EW's.

The patch's real cost is that it **replaces** upstream's variant handling rather than running after it:

```csharp
cleanResult = _options.VariantTransportBlob
    ? VariantTransport.ToTransportBlobs(cleanResult, snapshot.Schema)   // ours — normalises FOUR layouts
    : VariantColumnCoercion.Coerce(cleanResult, expectedSchema);        // upstream's — same normalisation
```

Hence the 322 lines: it must handle canonical `VariantArray`, **shredded**, bare struct-of-binary (an unannotated
file from Spark 4.0.x) and a seam-delivered blob, keyed off the DELTA schema because an unannotated variant is
indistinguishable from a real struct at the Arrow level. **Upstream's `Coerce` already does that normalisation** —
to canonical. So: let it run unpatched, and convert **canonical ⇄ blob in the Bridge at the DuckDB boundary**. One
layout in, one out.

**The C-interface crash is irrelevant to this** — EW hands the Bridge RecordBatches as in-process .NET objects; the
crash only occurs on export to DuckDB, so the Bridge can hold a canonical `VariantArray` and flatten it late.

**Three checks, all passed (2026-08-04):**

| | result |
|---|---|
| a single read exit? | ✅ ONE site (`DeltaTable.cs:7796`, inside `ProcessFileBatchesAsync`). `ReadChangesAsync` (CDF) does not touch variant handling at all — a pre-existing EW gap, unaffected by the move |
| can the Bridge convert both ways? | ✅ **COMPILE-PROVEN** both directions. `VariantArray.Builder`/`VariantReader`/`VariantValue` are `Apache.Arrow.Scalars.Variant`; `VariantShredding` is EW's but `public static` and transitively referenced via the `DeltaLake.Table` ProjectReference. ⚠ The `ArrowArrayFactory` collision `VariantTransport.cs` warns about does NOT apply to the Bridge — it has no `InternalsVisibleTo` on `EngineeredWood.Parquet` |
| write sites interceptable? | ✅ all four are documented **"no-op for canonical input"**, so handing EW canonical arrays lets them be DELETED |

**⇒ Revised target: patch set == the ~257 upstreamable lines, and then ZERO — without waiting on DuckDB.**

#### DONE: the READ half has moved (2026-08-04). 649 → 469 insertions.

Built and gated. The Bridge now owns the canonical⇄blob conversion in
`Fabricator.Delta/VariantTransport.cs` (~330 lines, one layout each way instead of four) and applies it at
**three** boundaries — not the two originally planned:

| boundary | direction |
|---|---|
| the 5 data-read exits in `DeltaReader` | canonical → transport blob |
| `NativeParquetDataFileReader` (native-read seam → EW) | blob → canonical |
| **`NativeParquetDataFileWriter`** (EW → DuckDB's COPY) | canonical → transport blob |

**⚠ The third was NOT in the plan and the suite is what caught it.** `verify_delta_catalog_variant` failed at
the OPTIMIZE section: the native writer hands EW's batches to DuckDB's `COPY`, so with EW now producing
canonical arrays that path needed flattening too — **including the PEEKED first batch**, whose schema is what
the COPY is built from. Converting only the stream would have described the file with a variant struct and then
fed it blobs.

**Removed from EW:** `ToTransportBlobs` (~160 lines) — dead the moment `VariantTransportBlob` stopped being set,
so the deletion was mechanical — plus the `DeltaTableOptions.VariantTransportBlob` flag (15) and the read-side
branch in `ProcessFileBatchesAsync`, which reverts to upstream's single `VariantColumnCoercion.Coerce` line
byte-for-byte. `VariantTransport.cs` 322 → **163** (write direction only).

**Test moves:** EW's `CanonicalWritten_ReadsBackAsTransportBlobs` is deleted (it tested the removed read
direction; the end-to-end is covered by our 157-assertion suite), and
`TransportRoundTrip_UniformColumnShredsAndReassembles` was **adapted rather than deleted** — its real subject is
that a uniform column SHREDS on write and REASSEMBLES on read, which is still this library's concern, so it now
reads back canonically and asserts the `value` child plus `typed_value` being absent (proving reassembly ran).
EW Table.Tests 872 → **871** × {net10.0, net472}.

**Gates:** hermetic **63/63 — 5686** after the wiring (identical to baseline), variant suite **157**.

#### THE WRITE HALF — DONE (2026-08-04). **The patch set is now 221 insertions across 4 files, with ZERO variant divergence.**

Both directions of the variant transport now live in the Bridge. What left EW in this pass:
`VariantTransport.ToVariantArrays` + helpers (163), the `SchemaConverter` marker support (50), the four codec
call sites in `DeltaTable.cs`, the csproj comment block, two `DeltaTable.cs` comments, and
`VariantTransportTests.cs` (164). **469 → 221 insertions, 8 files → 4** (`ConflictChecker` 42,
`DeltaTable` 183, `DeltaTransaction` 26, `DeltaFilePruner` 4). Gates: EW Table.Tests **868 × {net10.0, net8.0,
net472}** (871 − exactly the 3 deleted tests), host hermetic **63/63 — 5686** byte-identical to baseline,
variant suite **157** — measured BOTH with the EW patch still present (proving the new conversions break
nothing) and with it removed (proving they are what does the work; the first alone proves neither).

**The shape: the Bridge canonicalises what it hands EW, and nothing else moves.** New
`VariantMarker.ToCanonicalSchema`/`ToCanonicalField` (the inverse of `ToTransportSchema`) and a list overload of
`VariantTransport.ToCanonical`. Every helper returns its argument reference-identical when no variant is
present, so a non-variant write allocates nothing.

Conversion points, by kind:

| kind | where | note |
|---|---|---|
| **funnel** | `DeltaWriter.WriteAsync` (schema + batches) | covers the three `DeltaWriter.Write` sites AND the `OverwritePartitions`/`DynamicOverwrite`/`WriteAsync` trio, which are inside it |
| **funnel** | `DeltaWriter.CreateAsync` (schema) | covers both `DeltaWriter.Create` sites |
| **funnel** | `DeltaCatalog.AlterTable` (the `Field?` parameter) | covers ADD COLUMN and ADD FIELD, buffered *and* immediate — the field arrives from the C ABI here and every consumer below hands it to EW |
| batch | `WriteChangeDataFilesAsync`, three `WriteDataFilesAsync`, `UpdateRowsAsync`, both `StageChangeDataAsync` | |
| **schema only** | `TryStreamCreateFiles` + `TryWriteStreamingCoreAsync` (`ewSchema`) | the STREAM stays transport — it feeds DuckDB's COPY |
| **schema only** | the four `SchemaConverter.FromArrowSchema` calls | their inputs are bind-dialect schemas |

**Why ONE funnel is right at `DeltaWriter.WriteAsync` and was wrong at `BulkInsert`:** `WriteAsync` has a single
sink. Its `native_write` variant reaches DuckDB's COPY *through* EW — `NativeParquetDataFileWriter` flattens back
to transport itself — so no second consumer of those batches wants the blob form. At ingest, both dialects were
live at once.

**⚠ THE 13-SITE ENUMERATION WAS INCOMPLETE, and the missing ones were the dangerous kind.** A systematic grep
for every EW entry point taking Arrow data (`OpenOrCreateAsync|SetSchemaAsync|AddColumnAsync|AddFieldAsync|
ComputeAdd*|MergeSchemaAsync|Write*Async|Stage*Async|UpdateRowsAsync|ToDeltaField`) found **four more**: the
STREAMING native-write path's `OpenOrCreateAsync` and its **two** `SetSchemaAsync(data.Schema)` calls, plus the
copy-on-write `UpdateRowsAsync`. Three of those four hand EW a SCHEMA, i.e. they are exactly the
`binary`-recorded-durably failure below. **Enumerate by grepping the callee side, never by listing call sites
from memory** — and note the green intermediate could not have caught this, because the `SchemaConverter` patch
was still in place to cover for a missed site. Only step 3 tests completeness.

**⚠ The failure mode it protects against, restated because it is the worst in the variant surface:** with the
`SchemaConverter` patch gone, a transport-marked field that reaches EW maps to Delta **`binary`**. A `metaData`
commit is not revisable, so a CREATE/CTAS/ADD COLUMN would record the wrong type DURABLY and SILENTLY, surfacing
far away as an insert that cannot convert VARIANT to BLOB. (An INSERT into an *existing* variant table would more
likely error on the mismatch — it is the schema-writing paths that fail quietly.)

**⚠ Two entanglements found while reverting, neither in the plan:**
1. **Each of the four codec sites carried a SECOND `StripAnnotation`**, and it existed only to undo the
   annotation `ToVariantArrays` re-introduced — upstream already strips on `physicalBatch` before the writer
   branch. So the revert deletes both lines and restores upstream's single one. Deleting only the conversion
   would have left a stray double strip; keeping the strip "to be safe" would have diverged. **Read the
   surrounding upstream hunk, not just the line you added.**
2. **A latent hazard now noted in `NativeParquetDataFileWriter`:** the canonical→transport conversion there
   assumes `EmitVariantLogicalType` stays TRUE (its default; nothing of ours sets it). With it FALSE, EW's own
   `StripAnnotation` flattens the `VariantArray` to a bare struct BEFORE our writer sees it, at which point it is
   indistinguishable from an ordinary struct — so the conversion would silently not fire and the COPY would write
   a struct instead of a parquet VARIANT. Unreachable today; if that option is ever set, the fix is to pass the
   Delta schema in, not to guess from the Arrow type.

**One site the plan listed that must NOT be converted:** `ExternalTableRouting.cs:273`'s `Materialize(data)`.
Reading the call site shows its batches go back INTO `DeltaCatalog.ExecuteUpdate` via an `InMemoryArrayStream` —
the same dialect boundary as the C ABI — so converting there would break it. Only that file's
`FromArrowSchema` needed the wrap.

**The runtime cost is one extra materialisation per batch on variant tables** (build canonical, then flatten for
the COPY). Performance, not correctness; unmeasured. The live Spark/kernel round trip has NOT been re-run since
this change.

#### The superseded ingest-funnel attempt — kept because the diagnosis generalises

The first attempt canonicalised once at `BulkInsert(IArrowArrayStream data, …)`, whose own comment says
*"EVERY write (INSERT / CTAS / COPY, codec or native) passes exactly once"*. It was built and reverted whole.

**That stream has TWO SINKS WITH OPPOSITE DIALECT NEEDS.** The codec path materialises it for engineered-wood
(wants CANONICAL); `native_write` hands the SAME stream straight BACK to DuckDB's `COPY` via
`DeltaWriter.TryStreamCreateFiles` (wants TRANSPORT — the leaf blob is the only form DuckDB can carry).
Symptom: `complete_bulk failed: … INTERNAL Error: Attempted to access index 2 within vector of size 2` — the
COPY, not engineered-wood, and nothing naming variants. Second confirmation: the txn buffer holds two dialects
on purpose (`PendingArrowSchema` TRANSPORT for binds, `BatchSchema` matching the batches), so the funnel needed
FOUR compensating conversions. **Needing that many to keep one funnel honest is the signal it is in the wrong
place** — the generalisable lesson, and the reason the as-built version funnels at `DeltaWriter.WriteAsync`
(one sink) instead.

**Answering "stick with the branch and fix features, then clean up / decide?" — yes, with ONE thing pulled
forward.** Offering and building are NOT sequential: the branch model already handles both at once, and the
2026-08-02 bump proved it (three of eight upstream commits were our own offers coming back, re-cut). So keep
building on `fabricator-patches`. But do the MARKING now, because it is cheap, needs nobody's agreement, and it is
the thing that makes the eventual decision mechanical instead of archaeological.

#### Step 1 (do first, no upstream dependency): make the amendments SELF-DESCRIBING

Today the only way to answer "is this ours?" is `git diff upstream/main`. `DeltaTable.cs` alone carries **27
hunks**, largest 45 lines and a long tail of 25/17/14/10/8/8/7 — invisible at the point of use. Mark each with a
greppable comment carrying a STATUS, so `git grep FABRICATOR-PATCH` enumerates the whole divergence:

```csharp
// [FABRICATOR-PATCH: OFFER-READY] why it exists; what would retire it
// [FABRICATOR-PATCH: OFFERED #123]
// [FABRICATOR-PATCH: OURS-BY-DESIGN] expires with duckdb/duckdb#24157
```

Three categories are enough: **OFFER-READY**, **OFFERED #n**, **OURS-BY-DESIGN** (+ its expiry condition). The
prize is that a bump can enumerate our amendments without a diff, and a reader sees provenance where the code is.

#### Step 2 (in parallel): offer, ordered by probability × independence

| # | offer | ask | why this order |
|---|---|---|---|
| 1 | **public overload of `WriteChangeDataFilesForAsync`** | ~5 lines (visibility; drop the `internal`-typed `WrittenFileLedger?`) | ZERO behaviour change, names an inconsistency in their own API, and blocks nothing on our side — the ideal first PR |
| 2 | **`ConflictChecker`** — consume `commitInfo.isBlindAppend` | 42 lines, `internal` class, 7 tests, no API surface | correctness, but it DOES change behaviour ⇒ present both shapes (believe-flag-then-infer vs Delta parity) and let upstream choose |
| 3 | **`ExemptRowLevelFromWholeTableRead`** | 26 lines | **only after §2.2 is fixed** — offering an opt-in we apply more widely than we justify is how credibility goes. And it is a DEPARTURE from Delta, not an inconsistency: pitch it as one |
| 4 | a transaction that can CREATE a table | new API | a design conversation, not a PR ([delta-transactions.md](delta-transactions.md) §7.1) |
| — | variant transport | — | **never offer.** OURS-BY-DESIGN |

#### Step 3: the decision gate, so "decide later" has a trigger

Drop the branch for a `PackageReference` when **both** hold: the patch set is variant-transport-only, AND DuckDB
#24157 is fixed (or the transport is otherwise retired). Until then the branch is the correct answer, not a
failure — and with Step 1 done, "what is ours" is a grep rather than an investigation.

⚠ **What NOT to do while waiting:** do not let the patch set grow unmarked, and do not batch offers into one large
PR. Every offer above is independently mergeable, and the 2026-08-02 experience says small independent offers come
back re-cut and improved, which is the outcome we want.

### THE REFRAME PASS — do this BEFORE writing any upstream PR

Two of the three live offers above are not what we originally intended to send, and both improved the same way:
we stopped asking *"will they take our patch?"* and asked **"why is our patch shaped this way?"** The answer names
an upstream primitive we worked around, and that is usually an INCONSISTENCY in upstream's own surface — a much
smaller and more persuasive ask than our workaround.

| our patch | the inconsistency it reveals | ask shrank |
|---|---|---|
| 45-line CDF wrapper | public **singular** `WriteChangeDataFileAsync`, `internal` **plural** ⇒ their own documented eager-capture workflow completes only on an unpartitioned table | 45 → ~5 |
| 26-line `ExemptRowLevelFromWholeTableRead` | `ReadSet.WholeTable` conflates two facets the same record models separately (`Predicates` for adds, `Files` for removes) | 26 → ~2 |
| buffered CREATE (§7.1) | protocol permits `protocol`+`metaData`+`add` in v0, but `StartTransaction` is an INSTANCE method ⇒ inexpressible | — |

**The test: can the offer be stated in one sentence as "your API is inconsistent here", WITHOUT mentioning
fabricator?** Yes ⇒ it is a bug report, and small. No ⇒ it is a feature request; that is legitimate, but pitch it
differently, bring different evidence, and **do not disguise it as an inconsistency** — doing that on a request we
do not need (see `RowUpdateMode`) spends credibility on the ones we do.

**Questions that actually produced these** (all from the user, all reusable):
- *"X calls the function we want — so why isn't X enough?"* → exposes ownership / return-value mismatches
  (`StageChangeDataAsync` calls the right method and discards its result).
- *"Isn't upstream's Y the replacement for our Z?"* → exposes that Z NARROWS Y, and why one flag cannot say two
  things.
- *"Couldn't this just be metadata in memory?"* → exposes where an API SHAPE, not the format, is the constraint.

⚠ **Stop treating our patch's line count as the interesting number.** It measures our divergence, not the size of
the ask; every re-framed offer above collapsed to ≤5 lines while the DIAGNOSIS was the real work. The audit table's
useful column is "what upstream inconsistency does this reveal?", not "+N lines".

---

### The superseded `*BySelection*` verdict — one paragraph, because only the lesson survives

An earlier audit concluded **"do not move the merge-on-read UPDATE to the Bridge"**, on three blockers
(`ComputeDvActionsWithEditsAsync` is `internal` and shared; `ActiveFilesByPath`/`HonorWriterFeatures`/
`StaleSelectionPath` unreachable; it would reverse a consolidation) and proposed offering
`UpdateRowsAsync(…, RowUpdateMode)` upstream instead. **All three blockers were wrong and the offer is
withdrawn** — see the top of this section for what was actually done and why.

**The lesson, which is the only durable part:** it asked whether the METHOD BODY could be RELOCATED (which does
need the internal callees) instead of whether the EFFECT could be COMPOSED from the public seams. Ask the second
question first. `StageRowDeletesAsync` was a public door onto the very `internal` method the audit called a
blocker.

### ⚠⚠ `ExemptRowLevelFromWholeTableRead` — THE FACET SPLIT IS **RETRACTED**; OFFER THE PROPERTY AS-IS (2026-08-03)

**Read this before the facet-split argument below, which is kept only as a worked example of getting it wrong.**
Writing the actual CALL SITE killed it, and the reversal has three grounds, in increasing severity:

1. **We cannot make the judgment the split hands us.** `ReadWholeTable` is set by ANY scan with no pushable filter
   (`DeltaCatalog.cs:1412`) — it cannot distinguish a row-local `DELETE … WHERE x = 5` from a decision that
   depended on whole-table state. `forRemoves:` would just be EW's internal gate copied outward, not a better
   answer.
2. **It is not a read-set fact, and upstream pre-emptively rejected that framing.** `forRemoves: false` asserts
   "I did not read those files for removal purposes" — but we DID read them. The real justification is that our
   WRITES are row-local, a claim about the write path. Upstream, in `DeclareWholeTableRead`'s own remarks:
   *"a library must not claim on a host's behalf that it read less than it declared."*
3. **Our existing property is ALREADY the shape upstream said it would accept:** *"if it is ever adopted it should
   be an **explicit per-transaction opt-in** rather than an inference."* `ExemptRowLevelFromWholeTableRead` is
   exactly that.

⇒ **Offer the property AS-IS**, pitched as what it is: a **DEPARTURE** from Delta's `concurrentDeleteRead` rule
(Delta and EW both honour a whole-table read declaration at BOTH isolation levels; Spark gates only
`concurrentAppend` on the level), explicitly opt-in, with the row-level reasoning attached. This restores the
original CLAUDE.md guidance, which was right.

**⚠ This is the reframe pass's own caveat, violated while writing it:** a semantic departure was dressed up as an
API inconsistency. Re-read §THE REFRAME PASS's test — *"can it be stated as 'your API is inconsistent here'?"* — and
note that here the answer is NO, so it is a feature/semantics request and must be pitched as one.

**⚠ AND AN OVER-BROAD OPT-IN IN WHAT WE SHIP, identified by the same question — reasoned, NOT measured, untested.**
The Bridge sets `ExemptRowLevelFromWholeTableRead = true` **unconditionally** (`DeltaCatalog.cs:3775`), so it is not
limited to row-local predicates. **EW's gate is three-way** (`DeltaTable.cs:2404`):

```csharp
exemptRowLevelFromWholeTableRead && rowLevel && isolationLevel != IsolationLevel.Serializable
```

**⇒ INERT UNDER OUR DEFAULT.** Since the 2026-08-01 flip the catalog default is `serializable`, so the third
condition is false and the full read set is kept. **Do not describe this as broken out of the box** — a first draft
of this note did exactly that by omitting the isolation qualification.

| configuration | behaviour |
|---|---|
| default (`serializable`) | flag ignored entirely — correct, full read set |
| `write_serializable` (ATTACH option or `delta.isolationLevel`) **+** a txn that staged DV deletes | exemption applies — and is **over-broad** |

The over-broad case:

```sql
BEGIN;
SELECT avg(x) FROM t;          -- no pushable filter ⇒ ReadWholeTable = true
DELETE FROM t WHERE x > 42;    -- the threshold came from that avg; stages DV deletes ⇒ rowLevel = true
COMMIT;                        -- under write_serializable a concurrent remove of UNTOUCHED rows does not conflict
```

EW's own justification is that the row-level validation "has already established that no row this transaction
REMOVES was concurrently removed or moved" — which covers the removed rows and says nothing about a threshold
derived from a whole-table read. So the exemption is applied on reasoning that does not cover this shape.

**Verdict: not wrong answers by default; an opt-in applied more widely than its own justification supports, in one
non-default configuration, with no test coverage.** A fix would set the flag only when the whole-table read came
from a DML statement's own scan rather than an arbitrary `SELECT` — the buffer cannot tell today, since
`ReadWholeTable` is a single bool with no provenance. Small to add; a behaviour change needing its own test, so it
was not folded into the merge-on-read work.

---

### The retracted facet-split argument — kept to two lines

It proposed `DeclareWholeTableRead(forAppends:, forRemoves:)`, on the grounds that `ReadSet.WholeTable` conflates
two facets the same record models separately (`Predicates` drives the ADD check, `Files` the REMOVE check) and is
read in exactly two places, so splitting it is a two-line upstream change. **Retracted** for the three reasons at
the top of this section — chiefly that `forRemoves: false` asserts something about the READ set that is really a
claim about the WRITE path, which is the *"a library must not claim on a host's behalf that it read less than it
declared"* objection upstream had already written down.

### The as-shipped property — offerable as-is, with a caution

`DeltaTransaction.cs` +26. Per the §2026-08-01 record it was wired LAST and nothing failed until it was;
`DeclareFilesRead` (#25) does **not** retire it, because declaring the files a scan touched drops the APPEND
rule, which is the phantom-row protection `serializable` exists for. Offer it only with that reasoning attached
— on its own it looks like a way to weaken isolation.

## isBlindAppend — an UPSTREAM OFFER and an OPEN FINDING (2026-08-01)

Written down before the context that produced it is lost. Two separable items: a fix that is ready to
offer, and a defect that is measured but not yet built.

### 1. UPSTREAM OFFER — **MERGED as #32, then CORRECTED TWICE (2026-08-01). Ours is retired.**

> **Read this box before the account below it**, which describes the offer as it was WRITTEN. Upstream
> merged it (`12b0d39`, #32) and then found two things wrong with it. Our copy on `fabricator-patches`
> is gone — dropped at the `upstream/main` merge and replaced wholesale, byte-identical.
>
> **`b8d1452` (#33) — "a guard that starts one line late, and stops one level short".** Two defects in
> what we shipped: (a) the `Exists` probe ran BEFORE the `try`, so a store that failed the EXISTENCE
> check still failed the caller — the exact outcome the fix existed to remove. The probe is gone
> entirely now (absence throws out of the read like any other unusable hint, and it saves a round-trip
> per snapshot build). (b) Guarding root KIND and field PRESENCE covers neither field TYPE nor the
> NESTED `v2Checkpoint`; seven shapes were measured still throwing, two of them the very
> "`TryGetProperty` throws on a non-object" trap our own §6 comment named — one level down. One
> try/catch around the whole read-and-decode subsumes all six guards and is 50 lines shorter. Our
> `data.Length == 0` fast path went with them, on the strength of our own note that it killed no test.
> **The lesson generalises: shape-by-shape guarding of a parse is the wrong instrument.** We enumerated
> the shapes an interrupted overwrite plausibly leaves; the seam is `ITableFileSystem`, a PUBLIC one, so
> a host can fail in ways this layer cannot enumerate — a better argument for the broad guard than the
> one we gave.
>
> **`b50f6bb` (#35) — the argument we both rested on was not implemented.** #32 and #33 justify
> returning null with "a reader can always recover by listing the log". **Nothing listed the log.**
> `SnapshotBuilder` read a null hint as `replayFrom = 0`, and `TransactionLog.ListCheckpointVersionsAsync`
> — the one method that could have found a checkpoint without the hint — had ZERO callers. That is not
> merely slow: once Delta's metadata cleanup has removed the commits a checkpoint subsumes, the surviving
> log carries no protocol or metadata action, so replaying it rebuilds nothing. Measured on three new
> `SnapshotBuilder` tests against the previous code: all three fail with *"Table has no metadata
> action"*. **The table is UNREADABLE, not silently short** — and OneLake, where we measured the original
> failure, is exactly where cleanup runs. `FindLatestCheckpointAsync(maxVersion)` now backs the fallback,
> including for a STALE hint (naming a deleted checkpoint) and one ABOVE a time-travel target.
>
> **Method note worth keeping: a fix whose justification names a fallback should verify the fallback
> exists.** Both we and upstream asserted "the protocol requires readers to fall back to listing" and
> neither checked that this code did. It is the same shape as the standing rule about instrumenting B to
> prove A never reaches it.
>
> Our host-side half (read small files in ONE request rather than Azure's lazy ETag-pinned ranged
> stream) is untouched by all of this and remains ours, as does `verify_delta_last_checkpoint`.

Committed on `fabricator-patches` as `14a74a9`. **Engine-agnostic, spec-conformant, and not
fabricator-specific — this is a bug in EW for every user, so it should go upstream as-is.**

`_last_checkpoint` is an optimization HINT: it only saves the reader from listing `_delta_log` to find
the newest checkpoint, and the Delta protocol requires readers to fall back to that listing when it is
absent **or unusable**. `ReadLastCheckpointAsync` handled only "absent", so anything else propagated to
the caller — and the caller is frequently a COMMIT.

Reachable because the file is updated by non-atomic OVERWRITE (`WriteAllBytesAsync` →
`UploadAsync(overwrite: true)`), so a concurrent reader can observe it mid-change:

| observed | old behaviour |
|---|---|
| zero bytes | `JsonDocument.Parse` → *"The input does not contain any JSON tokens"* |
| truncated | `JsonException` |
| valid JSON missing `version`/`size` | `KeyNotFoundException` |
| the READ itself fails (ADLS 412 on a torn ranged read) | raw Azure exception |

All four now mean "no hint". MEASURED on Fabric OneLake: 8 concurrent writers × 12 commits (checkpoint
interval 10) killed 2 of 8, then 1 of 8; a 10 × 15 run reproduced the torn-read variant in 2 of 10.
A single-writer run can never reach any of it. Gate:
`test/verify_delta_last_checkpoint.test` (39, hermetic, mutation-tested) — it writes each corrupt state
directly rather than depending on a race that only sometimes collides.

The host-side half (read whole small files in ONE request instead of Azure's lazy ETag-pinned ranged
stream) lives in the Bridge and is NOT part of the offer.

**OFFERED 2026-08-01 — branch `offer/last-checkpoint` on the `cmettler/engineered-wood` fork**, one
commit on top of `upstream/master` (`e314af5`). `CheckpointReader.cs` had not been touched upstream since
our merge-base, so the cherry-pick was clean. Opening the PR is a manual step (`gh` is not installed on
this box): https://github.com/cmettler/engineered-wood/pull/new/offer/last-checkpoint

**Writing the offer changed the fix, which is the argument for writing offers properly.** Our evidence
was a fabricator sqllogictest upstream cannot run, so the offer needed an EW-level suite
(`LastCheckpointToleranceTests`, 11 cases). Two things fell out of writing it:

- **A FIFTH unhandled shape, and a real second bug.** Valid JSON that is not an OBJECT (`[1,2,3]`) still
  threw: the guard read the required fields off the root assuming it was one, and `TryGetProperty` does
  not return `false` for a non-object — it throws `InvalidOperationException` ("requires an element of
  type 'Object'"). So the hint could still fail a caller through the very guard meant to stop that.
  Not a shape an interrupted overwrite plausibly leaves behind (the file is always written as an object),
  which is exactly why only a completeness-driven suite would find it — ours tests plausible shapes.
  Fixed with a `ValueKind` check, ported back to `fabricator-patches`, and pinned in our suite as §6.
- **An over-claim in the original commit message, corrected.** Per-guard mutation testing shows
  `data.Length == 0` kills NO test: `Parse("")` already raises `JsonException`, so the catch covers empty
  too. The check stays as a deliberate fast path and is now documented as that rather than as
  load-bearing. The other four guards each kill at least one test.

**METHOD NOTE — the mutation run was VOID TWICE before it measured anything, both times looking clean.**
First, CRLF: the `perl -0` patterns used `\n`, matched nothing, and reported all five mutants "passing",
i.e. five runs of the unmodified baseline. Second, a mutant that did not COMPILE — with `--no-build` the
test command happily re-ran the previous binary and again reported green. Both are the standing
"a negative result is not a measurement" rule wearing new clothes, and both are cheap to prevent: assert
the file actually changed (`cmp`), and assert the build SUCCEEDED, before believing any result.

### 2. OPEN FINDING (measured, NOT built): blind-append classification is wrong in BOTH directions

Delta defines a blind append as *the transaction read nothing*
(`readPredicates.isEmpty && readFiles.isEmpty`) and the WRITER declares it in
`commitInfo.isBlindAppend`. EW does neither half the way the spec expects:

| half | what EW does | direction of the error |
|---|---|---|
| **writing** | never emits `commitInfo.isBlindAppend` | **too strict** — other engines treat our appends as changed-data and check them under EVERY isolation level. **STILL OPEN**; cleared to build, see §4a |
| **reading** | `ConflictChecker.IsBlindAppend(actions)` INFERS it from "only AddFiles, no removes/metadata/protocol" | **too lenient** — an `INSERT … SELECT` from the same table produces only adds but DID read, so we may skip a check we owe. **FIXED 2026-08-01**, see below |

The writing half is measured end to end against Fabric Spark 4.1.1.5.5 / Delta-Lake 4.2.0 — a live A/B
where Spark's `DELETE` aborted with `DELTA_CONCURRENT_APPEND` against our concurrent append under
**both** `Serializable` and `WriteSerializable`, overlap proven each time by Spark naming our commit
version. Delta's own code is why:

```scala
val blindAppendAddedFiles = if (commitInfo.flatMap(_.isBlindAppend).getOrElse(false)) addedFiles else Seq()
```

Full record + method notes: [delta-transactions.md](delta-transactions.md) §10.6.

**Is a truthful emission possible?** Yes, if the writer knows whether the transaction read — and the
buffered transaction does, since it already tracks a read set for its own OCC check. The rule that keeps
it safe: emit `true` ONLY when no read is provable, otherwise OMIT. A wrong `true` makes other engines
SKIP a check (unsafe); a missing flag only costs spurious aborts (safe, and is today's behaviour). So
the change is monotone — it can only remove false conflicts, never create silent ones.

**The reading half is BUILT (2026-08-01, EW `fabricator-patches`):** `ConflictChecker.IsBlindAppend` now
**consumes `commitInfo.isBlindAppend` when present** and falls back to the action-shape inference —
renamed `InferBlindAppend`, unchanged — only when it is absent (legacy commits, or writers that omit it,
which still includes us until the write half lands). A non-boolean value counts as absent: a declaration
we cannot read is worth no more than one that was never made.

Three things that pass for detail and are not:

- **The declaration outranks the inference in BOTH directions**, and each direction has its own test. The
  unsafe one is the point (`isBlindAppend: false` on an adds-only commit — the `INSERT … SELECT` shape —
  must now be examined, where inference alone called it blind and skipped the check). The permissive one
  matters too: a commit containing a remove but declaring `true` stays exempt, because the writer knows
  what it read and we do not.
- **Absent must keep meaning "infer", not "not blind".** Almost every commit in the wild omits the flag,
  so defaulting a missing flag to `false` would start conflicting on ordinary concurrent appends — a
  behaviour change dressed as a correctness fix. Pinned by its own test.
- **The declaration has to SURVIVE the log round trip or the whole change is dead code.** The verdict
  tests hand `ConflictChecker` a `CommitInfo` directly, which proves the decision and nothing about
  reachability; the checker's real input comes from `TransactionLog.ReadCommitAsync`. So a round-trip
  test writes a commit carrying the flag, reads it back, and asserts it is readable exactly the way the
  checker reads it. It is — `CommitInfo.Values` keeps arbitrary keys as `JsonElement`, so no model change
  was needed.

Mutation-tested: replacing the consumption with the bare inference kills exactly the two direction tests.
EW `ConflictCheckerTests` 16, DeltaLake.Table.Tests 727 on net472 + net8.0.

### 3. Upstream state at the time of writing

`upstream/master` is **8 commits ahead** — `#6`, `#16`–`#22`, i.e. exactly the pending bump already
recorded above (variant shredding + the five #15 slices). **None of them touch isolation, conflict
checking, or blind-append handling**, so neither item here is at risk of colliding with that bump, and
neither should wait for it. The two isolation-related upstream commits (`ffb89e5`,
`1ba52a4` "row-level reconciliation ignored the isolation level") are **already in `fabricator-patches`**.

To be explicit, because it was asked: **EW has NOT lost WriteSerializable support.**
`StartTransaction`'s default is still `IsolationLevel.WriteSerializable`, and `ConflictChecker` still
implements the relaxation (`examineAdds = isolation == Serializable || !concurrentIsBlindAppend`). What
is missing is the interop plumbing in item 2, not the semantics.

### 4. Upstream PR #24 — TEST-ONLY (does not break us), but it changes the plan's risk

`test(delta): "what does Spark do at WriteSerializable" has no answer — the level is not in OSS Delta`,
merged upstream 2026-07-31. Adds `ConflictSemanticsInteropTests`; **no public API change, so the pin
bump is unaffected and nothing of ours breaks.**

Upstream independently reached our DDL finding (`requirement failed: delta.isolationLevel must be
Serializable`) and concluded the question is unanswerable for OSS Delta. **Our measurement goes
further and contradicts that framing** — the level cannot be SET from Spark, but a table can still
CARRY it if another engine stamps it (we do), and Fabric Spark then reads it, commits at it, and
records it in its own `commitInfo`. So the question is answerable, and §10.6 of
[delta-transactions.md](delta-transactions.md) answers it. That is worth offering upstream alongside
the `_last_checkpoint` fix.

**⚠ The caveat that must be checked BEFORE building the isBlindAppend write half.** Upstream's tests
report that *a whole-table read declaration conflicts even with a blind append that removes nothing*.
If that holds in Delta 4.2.0, then a Spark statement whose predicate is non-prunable (exactly our
`DELETE … WHERE id % 7 = 3`, and the common case) declares a whole-table read and will abort against a
concurrent append **whether or not it is marked blind** — i.e. emitting `isBlindAppend` would NOT stop
the aborts we measured, because the exemption is dodged by a different check
(`checkForDeletedFilesAgainstCurrentTxnReadFiles` / the read-declaration path) rather than
`checkForAddedFilesThatShouldHaveBeenReadByCurrentTxn`.

This is READ FROM A SUMMARY OF UPSTREAM'S TESTS, NOT VERIFIED — do not act on it either way. The cheap
check is to re-run `sparkprobe conflict WriteSerializable` with a PRUNABLE predicate (e.g.
`WHERE id = <literal>`, which declares a narrow read) and see whether Spark still aborts against our
append. If a narrow read commits and a whole-table read aborts, the exemption is real and the write
half is worth building; if both abort, the write half buys nothing against Spark and only the READING
half (§2, the unsafe direction) is worth doing.

### 4a. THE CAVEAT IS RESOLVED — it does NOT apply at WriteSerializable, so the write half PAYS (2026-08-01)

**Settled by reading Delta's source at the `v4.2.0` tag** (the Fabric build) rather than by a live run,
because the source names which branch executes and the live A/B had already measured the
flag-absent case. `ConflictChecker.scala`, verbatim:

```scala
val blindAppendAddedFiles: Seq[AddFile]   = if (isBlindAppendOption.getOrElse(false)) addedFiles else Seq()
val changedDataAddedFiles: Seq[AddFile]   = if (isBlindAppendOption.getOrElse(false)) Seq() else addedFiles

val addedFilesToCheckForConflicts = isolationLevel match {
  case WriteSerializable if !currentTransactionInfo.metadataChanged =>
    winningCommitSummary.changedDataAddedFiles
  case Serializable | WriteSerializable =>
    winningCommitSummary.changedDataAddedFiles ++ winningCommitSummary.blindAppendAddedFiles
  case SnapshotIsolation => Seq.empty
}
val fileMatchingPartitionReadPredicates =
  getFirstFileMatchingPartitionPredicates(addedFilesToCheckForConflicts)
```

**The predicate check never runs on a declared blind append at WriteSerializable.** The list handed to
`getFirstFileMatchingPartitionPredicates` is EMPTY, so how broad the reader's declaration was — narrow
predicate, whole-table, anything — cannot matter. The caveat imagined the exemption being dodged by a
different check; it is not dodged, it is applied one step EARLIER than the predicate comparison.
**⇒ the prunable-predicate experiment (item 3 of the old order) is MOOT and was not run: predicates are
not consulted on that path at all.**

What this predicts for the two levels we measured, and it matches both observations exactly:

| table's level | our append today (no flag) | our append WITH a truthful `isBlindAppend: true` |
|---|---|---|
| `WriteSerializable` | `getOrElse(false)` ⇒ our adds land in `changedDataAddedFiles` ⇒ examined ⇒ **Spark ABORTS** (measured) | `changedDataAddedFiles` empty ⇒ nothing examined ⇒ **Spark COMMITS** |
| `Serializable` | examined ⇒ **Spark ABORTS** (measured) | blind appends are examined too, BY DESIGN ⇒ **still aborts** |

So the Serializable abort is CORRECT and unfixable by any flag — that is what the level means — while
the WriteSerializable abort is ours to fix and is caused precisely by the missing flag. The write half
pays, for `WriteSerializable` tables specifically, and the honest scope claim is that narrow one rather
than "it fixes the interop aborts".

Note this also means the write half's value is gated on a table DECLARING `WriteSerializable` — which
Fabric Spark's DDL validator refuses to set (§10.6 of [delta-transactions.md](delta-transactions.md)),
so in practice such a table is one WE stamped. Spark honours a stamped value; it just cannot write one.

**Still to MEASURE after building it:** that Spark actually commits in the A/B once we emit the flag.
The source says it must; the standing rule here is that a source-derived prediction is a prediction.

**⚠ THE CRUX FOR WHOEVER BUILDS IT — and it is an AUTOCOMMIT problem specifically, which is narrower and
more fixable than "the host never tells EW".** The shape that decides the design is
`INSERT INTO t SELECT … FROM t …` — an anti-join insert ("insert only rows not already there"), the
standard dbt-incremental / dedupe pattern. It **reads the target**, so it is NOT a blind append, yet it
emits **only AddFiles**, so any action-shape derivation calls it blind. It is therefore both the reason
the reading half needed fixing and the trap the writing half must not fall into: a wrong `true` makes
every other engine SKIP a `concurrentAppend` check it owes.

Whether EW can see the read depends on the transaction, and this is the part worth checking before
designing anything (measured 2026-08-01 by reading `DeltaCatalog.cs:1232`, whose scan-time recording is
gated on `_txnBuffer.IsExplicit(scanTxn)`):

| statement | recorded read set | can EW derive `isBlindAppend`? |
|---|---|---|
| `BEGIN; INSERT INTO t SELECT … FROM t …; COMMIT` | the scan stages a predicate, or `StageWholeTableRead` when nothing pushed | **yes, safely** — the read set is non-empty, so the anti-join case comes out "not blind" correctly |
| autocommit `INSERT INTO t SELECT … FROM t …` | **none** — reads are only tracked inside an explicit transaction | **no** — indistinguishable from `INSERT … VALUES`, and deriving would emit the lie |

So a derivation from `DeltaTransaction` state is legitimate for the **buffered/explicit** path and
unsound for **autocommit**. Two workable designs, in preference order: extend the scan-time read
recording to autocommit statements (it is the same call site, currently gated), which makes the
derivation uniformly safe; or leave autocommit alone and OMIT the field there, which is today's
behaviour and costs only spurious aborts.

Whichever is chosen, keep the asymmetry: a declaration may be DOWNGRADED to "not blind" by staged reads,
never UPGRADED to "blind" by their absence — because absence of evidence is exactly what the autocommit
row above is.

**Recommended order, updated again:** (1) offer the `_last_checkpoint` fix upstream — DONE, branch
`offer/last-checkpoint` on the fork; (2) fix the READING half — DONE, and it found that the writer's
declaration must outrank our inference in BOTH directions; (3) the prunable-predicate check — MOOT, see
above; (4) build the WRITING half — cleared to proceed, scoped as in the table above, with the live A/B
re-run as its gate.
### 2b. THE READING HALF AS SHIPPED — and it does **NOT** match Delta (established 2026-08-03)

The reading half is on `fabricator-patches` (`ConflictChecker.cs` +42) and is the piece being offered upstream.
Recorded here in full because the earlier note called it "FIXED" without qualifying what it fixes.

**What it does.** `IsBlindAppend(actions)` now scans for a `CommitInfo` carrying `isBlindAppend`; if the value is
an actual JSON boolean it is returned. Otherwise it falls through to `InferBlindAppend(actions)` — the previous
logic, renamed and byte-unchanged ("at least one add, and no remove/metadata/protocol").

**Three decisions, none symmetric:**

| case | behaviour | why |
|---|---|---|
| flag PRESENT | believed, in **both** directions | a declaration outranks any inference — including a declared `false` on an adds-only commit, which is the read-then-append case |
| flag ABSENT | fall back to the inference | almost every writer in the wild omits it (**EW included**), so "not blind" would conflict on ordinary appends |
| flag NON-BOOLEAN | treated as absent | a hint we cannot read is no better than one that is not there |

**How EW consumes the verdict** (unchanged by us):
`bool examineAdds = isolation == IsolationLevel.Serializable || !concurrentIsBlindAppend;`

**⚠ TWO DIVERGENCES FROM DELTA — do NOT describe this as "matching Delta".** Read from
`delta-io/delta` `ConflictChecker.scala` at the **`v4.2.0`** tag:

1. **The ABSENT case, and ours is the WEAKER one.** Delta is
   `val blindAppendAddedFiles = if (isBlindAppendOption.getOrElse(false)) addedFiles else Seq()` — **absent means
   NOT blind**, so those adds stay in `changedDataAddedFiles` and ARE examined even under WriteSerializable.
   Delta even computes the same shape predicate we infer from —
   `val onlyAddFiles = actions.collect { case f: FileAction => f }.forall(_.isInstanceOf[AddFile])` — and
   **pointedly does not use it** for blind-append. So our fallback is precisely the inference Delta declined to
   make. Ours is a deliberate back-compat choice, not parity: EW emits no flag itself, so `getOrElse(false)`
   would make ordinary EW-to-EW concurrent appends start conflicting.
   ⇒ **"FIXED" means fixed for DECLARED commits only.** The undeclared case is exactly as permissive as before.
2. **The metadata guard (uninvestigated).** Delta's WriteSerializable branch is
   `case WriteSerializable if !currentTransactionInfo.metadataChanged => winningCommitSummary.changedDataAddedFiles`,
   falling through to `changedDataAddedFiles ++ blindAppendAddedFiles` otherwise — so a metadata change in **our
   own** transaction re-examines blind appends. EW's `examineAdds` has no such condition. Not investigated; do
   not claim equivalence before it is.

**Delta's full usage, for reference:**
```scala
val addedFilesToCheckForConflicts = isolationLevel match {
  case WriteSerializable if !currentTransactionInfo.metadataChanged =>
    winningCommitSummary.changedDataAddedFiles
  case Serializable | WriteSerializable =>
    winningCommitSummary.changedDataAddedFiles ++ winningCommitSummary.blindAppendAddedFiles
  case SnapshotIsolation => Seq.empty
}
```

**Tests (7, in `ConflictCheckerTests.cs` +157):** `DeclaredNotBlind_OnAddsOnlyCommit_Conflicts_WriteSerializable`,
`DeclaredBlind_Passes_WriteSerializable`, `DeclaredBlind_OutranksInference_WhenCommitAlsoRemoves`,
`DeclaredBlind_StillConflicts_Serializable`, `AbsentFlag_FallsBackToInference`, `MalformedFlag_FallsBackToInference`,
`IsBlindAppend_SurvivesTheLogRoundTrip`. **The last is load-bearing**: without it the six verdict tests could all
pass while pinning dead code, because nothing would establish that a real commit's flag reaches the checker.

**The WRITING half is still absent — verified by grep, not memory:** `isBlindAppend` appears nowhere in our EW
tree outside `ConflictChecker`. We read the flag and never emit one, which is why Fabric Spark aborts against our
concurrent appends (absent ⇒ not blind in Delta, so our adds land in `changedDataAddedFiles` under both levels).

**When offering upstream, offer BOTH shapes and let Curt choose:** (1) as we run it — believe the flag, fall back
to the inference (backwards-compatible); (2) Delta parity — believe the flag, absent means not blind (safer, but
changes conflict behaviour for every flag-less writer, so it wants a release note).


## THE 2026-10-23 BUMP — `e515a2b → 987a0ce`, SIXTY-NINE commits, still ZERO patches (a fast-forward). ⚠⚠ IT IS NOT A HOUSEKEEPING BUMP: it carries a SILENT-CORRECTNESS FIX for files our own codec writer produced, and it BROKE sixteen hermetic suites on arrival.

**Gates.** Compile cost **zero** (no errors, no new warnings — every warning is a pre-existing Fluid
obsolescence one). EW `DeltaLake.Tests` **608/608, ZERO skipped, × 3 TFMs** (was 593 — the suite grew).
EW `DeltaLake.Table.Tests` **1345 passed / 124 skipped / 0 failed × 3 TFMs** (was 853/114; the suite grew
by 515 tests, and every skip is under `Tests.Interop.*`, the pyspark/delta-rs tier — counted, not assumed,
because "more skips on a bump" is the shape a real regression takes). Hermetic **82/82 — 10082** and
service **60/60 — 3586**, BOTH assertion-identical to the previous pin, which is the behaviour-neutrality
claim; `verify_mssql_s3_polybase` at its full **263**, which is the foreign-reader half a hermetic run
cannot give you.

### ⚠⚠ THE METHOD IS THE MOST REUSABLE THING HERE — classify a change by HOW IT WOULD FAIL, not by what it touches

Three classes, and only the third needs human work:

| class | caught by | cost |
|---|---|---|
| A — signature/API removal | the compiler | free |
| B — behaviour on a path a suite exercises | the tiers | free |
| **C — everything else** | **nothing** | **the whole job** |

Class C is: a new OPT-IN hook we do not subscribe to (compiles AND tests clean), a flipped DEFAULT, a new
refusal on an untested path, and pruning changes that leave results correct. **Reading 69 commit subjects
is a poor detector for class C, and this bump proves it**: the maintenance-failure hook (below) was IN the
first subject grep's output and got skimmed past; the USER found it by reading `doc/delta-concurrency.md`.

⇒ **the sweep that works, in order:**
1. **A PUBLIC-SURFACE DIFF of the option records we construct** — mechanical and EXHAUSTIVE over our
   contact area, which subject-reading is not. Extract `public … { get` from `DeltaTableOptions`,
   `DeltaReadOptions`, `ParquetReadOptions`, `ParquetWriteOptions` at both revisions and diff. Then read
   each new member's DEFAULT: a new opt-in is inert, a flipped default reaches us. This is the same
   technique §RUN THE PUBLIC-SURFACE AUDIT FIRST records for a merge, applied to options rather than methods.
2. **The changed `*.md`** (`git diff --stat <old>..<new> -- '*.md'`). EW's docs explain WHY, which is what
   decides reachability — and `doc/known-issues.md` is where it keeps what is BROKEN. The biggest finding
   in this bump came from there and from nowhere else.
3. **Tests: SKIP as a sweep.** They prove EW works; they do not say what WE must change. Read one only to
   settle the exact semantics of something we already know we use.

**What the surface diff found — SEVEN new members, and the defaults are the whole story:**

| member | default | reaches us? |
|---|---|---|
| `DeltaTableOptions.OnPostCommitMaintenanceFailure` | null | **YES** — see below; now subscribed |
| `DeltaTableOptions.AllowWritesWithoutUniversalFormatConversion` | false | no — the escape hatch for the new UniForm write refusal (`879c370`), and UniForm is unreachable for us: nothing in our source sets `icebergCompat`, and every "uniform" hit in the tree is the English word |
| `DeltaTableOptions.ChangeFeedSchemaFromVersionChecksum` | false | no — opt-in |
| `ParquetWriteOptions.WritePageIndex` | **true** | **YES** — WRITE side, so it changes what we produce, checkpoints included (EW writes those on EVERY engine, `native_write` too). Covered for real rather than vacuously: `verify_mssql_s3_polybase` passed at 263 with it on |
| `ParquetReadOptions.FilterUsePageIndex` | **true** | **YES** — codec read pruning (`ff57020`) |
| `ParquetReadOptions.FilterUseDictionaries` | **true** | **YES** — codec read pruning (`f6dccff`) |
| `ParquetReadOptions.MaxPageUncompressedSize` | null | no — but ⚠ it is an AVAILABLE decompression-bomb guard we do not use: a compressed page declares its own uncompressed size and zstd has no useful bound, so one page can ask for 2 GiB. Worth setting if we ever read parquet we did not write |
| `ParquetReadOptions.ColumnChunkFilePath` | **`Refuse`** | a new REFUSAL default — a chunk whose `file_path` says it lives in another file. Unreachable for valid Delta (one file per `add`), so it is a safety net rather than a behaviour change |

⚠ `c466fb6` also flipped `DataPageRowCountLimit` to **20,000 rows** (write side, matching parquet-mr and
parquet-cpp, so it moves our output TOWARD what foreign readers expect; files +0.1–0.3%). **Its gate passes
VACUOUSLY** — it only splits a row group ABOVE 20,000 rows and the interop tables are far smaller;
`verify_delta_clustered_optimize` at 80,000 rows is the nearest thing to real coverage. Say so rather than
claiming the foreign-reader gate covered it.

### ⚠⚠⚠ THE FINDING THAT MATTERS MOST: FILES OUR CODEC WRITER ALREADY PRODUCED CAN HAVE INVERTED STATISTICS

`doc/known-issues.md`: *"Files written by EngineeredWood 0.3.0 and earlier can have inverted decimal and
unsigned-integer statistics."* Until `#398` the writer ordered chunk min/max by PHYSICAL type, comparing
FIXED_LEN_BYTE_ARRAY decimals (every `Decimal128`/`Decimal256` column) as unsigned bytes and
`UInt32`/`UInt64` as signed. **A chunk holding decimals of BOTH SIGNS, or unsigned values on both sides of
2^31 / 2^63, recorded a minimum ABOVE its maximum.** The values are correct; only the statistics are wrong.

- **THE DATE ARITHMETIC IS THE POINT, and it was MEASURED with `git merge-base --is-ancestor`, not read off
  a changelog.** The fix is `edabc29`, **2026-09-26**. Our previous pin `e515a2b` is **2026-09-18** ⇒ it
  PREDATES the fix. ⇒ **every file our codec writer produced up to and including the `v0.1.0-duckdb2.0.0`
  artifact can carry them.** This bump fixes FUTURE writes only.
- **EW's own reader is SAFE** — `StatisticsEvaluator` treats a minimum above the maximum as unknown and
  reads the row group. **Every other reader is not**, and upstream MEASURED it: DataFusion 54 *"skips these
  row groups and silently returns none of their rows"*. That means **our own default read path is exposed**:
  `PROVIDER 'delta'` reads through DuckDB's `read_parquet`, which prunes on statistics — as do Spark and
  SQL Server PolyBase.
- **WHAT BOUNDS IT:** data files on the DEFAULT path are written by DuckDB's COPY under `native_write`, so
  EW's writer never runs on them. The exposure is the **codec engine** (`PROVIDER 'engineeredwooddelta'`),
  a decimal column of precision > 18 (FLBA) holding both signs in one row group, or a straddling uint.
  Checkpoints are EW-written on every engine but the Delta action schema has no decimal/uint column.
- ⚠ **`created_by` CANNOT IDENTIFY AN AFFECTED FILE** — released builds say just `EngineeredWood` on both
  sides of the fix. So there is no cheap detector; the discriminator is provenance (which engine wrote it)
  plus schema (does it have such a column).
- ⇒ **the remedy for an existing table is to REWRITE it** (`OPTIMIZE` does), and that is a judgement call
  about real tables, not something a bump performs. The rig's MinIO bucket holds affected files and they
  are regenerable, so nothing there needs doing.

### ⚠⚠ WHAT BROKE ON ARRIVAL: `DeltaTableOptions.ParquetReadOptions.Filter` IS NOW REFUSED — sixteen hermetic suites, ONE cause

> *"it would apply to every read of a data file, including compaction and DML rewrites. Set
> `DeltaReadOptions.Filter` on the read instead, which prunes files and row groups."*

Upstream turned a real footgun into an error: a predicate on the TABLE's options would be applied during
compaction and DML rewrites too, i.e. a rewrite would SILENTLY DROP the rows the predicate excludes. We had
been setting it at four call sites. Chase the CLASS, not the suite — all sixteen were this.

- **The migration is small because the filter was already being passed twice.** Every call site already
  routes it through `DeltaReadOptions`: two build one explicitly, and `ReadAllAsync(columns, filter)` is
  literally `ReadAsync(new DeltaReadOptions { Columns = columns, Filter = filter })`. **All four were
  CHECKED, not assumed** — dropping it where it was not already passed would have lost pruning silently.
- **⚠⚠ THE TRAP: `FilterUseBloomFilters` DEFAULTS TO FALSE AND LIVED ON THE HAD-A-FILTER BRANCH.** The
  naive fix deletes that branch, which would have retired bloom refinement entirely — a pruning regression
  with NO message, the exact class this file keeps paying for. It is set UNCONDITIONALLY now; the knob is
  policy, not predicate, and `DeltaReadOptions`' own doc says its Filter probes blooms *"when
  ParquetReadOptions.FilterUseBloomFilters is set"*. With no filter there is nothing to probe, so always
  setting it costs nothing.

### ⚠⚠ A FAILURE THAT STOPPED BEING LOUD: POST-COMMIT MAINTENANCE (`987a0ce`, #226)

A version checksum, an interval checkpoint and log cleanup all run AFTER the commit is durable. EW used to
THROW on their failure — failing a write that had already succeeded, which is the wrong answer — and now
reports them through `DeltaTableOptions.OnPostCommitMaintenanceFailure`. **An unsubscribed callback reports
nothing, so the bump silently converted wrong-and-loud into SILENT.**

- **Why it matters here specifically, in EW's own words:** *"log cleanup only deletes what a checkpoint
  covers, so such a table never reclaims anything and every open replays from its last good checkpoint, or
  from version 0. Without a listener nothing says so."* That is EXACTLY the pathology this project measured
  on S3 — ~10 ms per dead commit, ~85 ms per active file — and the note that an hourly dbt model would
  accrue ~90 s of pure metadata per scan over a year. It would be diagnosed as "Delta is slow".
- Subscribed in the ONE central helper (`DeltaWriter.Options()`, which every Delta path goes through) as a
  `Fabricator.Delta.Write` **WARNING** — warning, not error, because the write succeeded; one failure is
  noise and a repeated one is the disease.
- **⚠ SYNCHRONOUS BY CONTRACT.** An `async` lambda there compiles to `async void`: what it throws after its
  first `await` reaches the thread pool and ENDS THE PROCESS. EW swallows a synchronous throw, so our
  logging cannot fail a committed write.
- ⚠ **NOT GATED, and the honest reason:** forcing a post-commit checkpoint failure needs the filesystem to
  fail at one specific moment. Wired for the contract, not proven by a test — the same status as the third
  `projection_pushdown` flag.

### ⚠⚠ ISOLATION: `delta.isolationLevel` IS HONOURED NOW, AND THE "NEVER WEAKER" RULE EXPOSED US

`8c95642` — *"A table setting `delta.isolationLevel=Serializable` demands it of every data-changing commit,
but EW never read the property: `StartTransaction()` defaulted to `WriteSerializable`, and could commit past
a concurrent blind append matching its predicate, which Spark aborts."*

- **OUR LAYER WAS ALREADY RIGHT and the first write-up of this overstated it.** `DeltaCatalog` reads the
  table's own property (`EffectiveSerializable`) to decide the row-level DV retry, with a comment recording
  that this was deliberately changed so an attach-time option cannot weaken a table's declaration. What was
  broken was EW's own commit level. ⇒ the accurate claim is narrow: for a table that DECLARES Serializable,
  our conflict CHECKING diverged from Spark under concurrency. A table declaring nothing is unaffected —
  EW kept `absent = WriteSerializable`, which is our catalog default too.
- **⚠⚠ THE RULE THAT REACHED US: a caller may ask for a STRONGER level, never a WEAKER one** — refused with
  `ArgumentException`, deliberately BEFORE the contention check so it cannot read as intermittent. We passed
  an EXPLICIT `WriteSerializable` at two `StartTransaction` sites, which staked every write on OUR parser
  agreeing with EW's about what the table declares; a disagreement (an unusual key casing, a spelling one
  side strips and the other does not) would have failed EVERY write to that table.
  ⇒ we now pass **`null`** when we do not need Serializable, delegating the question to EW, which reads the
  property itself. Asking for Serializable stays safe BY CONSTRUCTION — a table can only demand
  WriteSerializable or Serializable, so Serializable is never the weaker request — which keeps the
  ATTACH-level `isolation_level 'serializable'` raising an undeclared table.
- **⚠ THE SERIALIZABLE ROW-LEVEL CHECK GOT STRICTER, AND THE TWO CHANGES COMPOSE.**
  `KeepOnlyDataPreservingResolutions` became `EnsureNoDataChangeInResolvedLineage`: it THROWS rather than
  narrowing, and follows a file's LINEAGE through `dataChange=false` rewrites, so compaction→UPDATE and
  UPDATE→compaction are both caught. Before `8c95642` a declared-Serializable table never reached this path
  at all, because the declaration was ignored. ⇒ such a table now sees MORE `DeltaConflictException`s; our
  OCC retry loops absorb them, so the cost is availability, not correctness.
- **⚠ THE `concurrentAppend` / `OpaquePredicate` PASSAGE DOES NOT REACH US — checked rather than assumed.**
  It describes `DeltaTable.DeleteAsync(predicate)` / `UpdateAsync` and their delegate overloads (two
  delegate UPDATEs on different files conflict, because each post-image is a non-blind add). **We call
  neither family**: our only two `DeleteAsync` call sites are `ITableFileSystem.DeleteAsync(path)`,
  filesystem deletes. Our DML composes `StageDataFilesAsync` / `CommitDataFilesAsync` /
  `StageRowDeletesAsync` / `WriteAsync`, so our read-set is the UNCHANGED rule one bullet above it in
  `delta-concurrency.md`: *"a DELETE's read-set is exactly the files it rewrites."*
- ⚠ **ALL OF THE ABOVE IS REASONED, NOT MEASURED. No suite can produce a concurrent commit** — the same
  standing limitation the `isBlindAppend` work carries. The tiers prove only that the single-writer path is
  unbroken.

### Other commits worth knowing, each with its reachability established by one grep

- `93751de` — *"BufferedParquetWriter writes decimals big-endian; low-cardinality decimals were corrupt"*,
  a genuine silent corruption. **It does NOT reach us**: `BufferedParquetWriter` appears nowhere in our
  source. ⚠ The first grep for it said otherwise because it matched `bin/Release/*.dll` and the XML docs —
  **build output is not a call site**, and an evidence grep must exclude `/bin/` and `/obj/`.
- `65a69a6` — per-column parquet write options now translate LOGICAL → PHYSICAL names against the snapshot.
  **This is the exact bug we REFUSED in August** (`parquet_bloom_filter_columns` was a silent no-op on a
  column-mapped table — 0 of 10 chunks got a filter with mapping on, 10 of 10 with it off) and recorded as
  *"the real fix is an upstream-shaped ask and is the right thing to do later."* Upstream did it. ⇒ the
  refusal in the `WITH` layer can now be lifted; NOT done in this bump, and it wants its own gate.
  **✅ LIFTED 2026-10-24** with that gate: `verify_with_options` §9c reads the files and requires the filter on
  `id`'s chunks and on no other column's, across a CTAS, a later INSERT (the persisted property) and an UPDATE
  rewrite — measured before writing it, every `id` chunk bloomed and none of the other column's.
- `a684678`-class pruning fixes, the eight ALP commits and the vortex/Lance work: INERT. We reference
  exactly ONE EW project, `EngineeredWood.DeltaLake.Table` (established by grepping the csprojs), set no
  `ByteArrayEncoding`, and declare none of the new feature flags. ⚠ The standing rule is unchanged: do NOT
  enable FSST/ALP/PFOR — unratified, and they contest encoding slots.

## THE 2026-08-11 BUMP — onto a FRESH branch off `upstream/main` (`154f800`), because the patch set RETIRED

The branch model's stated goal, reached: **every one of our seven patches is upstream**, so the bump was not a
merge but a `git checkout -b fabricator-patches-v3 upstream/main`. What we carry now is ONE new patch, found
by running the tier rather than by reading the diff (§4).

### 1. The patch set is subsumed — established by CONTENT, not by PR state

`upstream/main` = `154f800`, **22 commits** ahead of the merge base `fa9b556`. Ours were +448/−30 across seven
files. Each landed re-cut:

| ours | landed as |
|---|---|
| `c46a70a` + `98cf471` + `1422ce6` isBlindAppend (read + write halves) | **#125** (`56ff960`) |
| `83133cd` vacuum below the table root / hidden names | **#121** (`107b858`) |
| `a3eadba` `LogCleanup` + the `LogCommitter` call | **#112** (`3f936cc`) |
| `83133cd` `delta.checkpointInterval` honoured as declared | **#110** (`5a1f280`) |
| `d3a1301` + `618f3dc` the interval reached one trigger of two | **#108** (`2cbc497`) |

⚠ **Checked semantically rather than by reading PR titles**, because a re-cut can drop the part that mattered:
`_checkpointInterval` resolved ONCE into a field (the `618f3dc` fix, whose whole point is that the two triggers
cannot drift), `InferBlindAppend` surviving as the fallback, the vacuum rule's **partition-column exception**
(the subtle half — a partition column may be named `_region`), and `LogCleanup.RunAsync` called from
`LogCommitter`. `LogCommitRequest.IsBlindAppend`'s doc comment and `CommitDataFilesAsync`'s parameter list came
back **byte-identical**, so no Bridge call site changed.

**Upstream extended two of them, which is the branch model's better half.** #125 did what we could not: measured
delta-spark's actual `isBlindAppend` across five commit shapes and confirmed the claim we had derived from
reading Delta's source, including that `INSERT INTO t SELECT ... FROM t` records `false` while emitting only
adds. **#116 fixed a gap in our `LogCleanup`**: it reclaimed commits and checkpoint bodies but left V2
**sidecars** — the megabytes, on exactly the large tables cleanup exists for — and never parsed Spark's
`<version>.crc` at all. We had documented the sidecar limitation; the `.crc` one we never saw.

### 2. What the other 17 commits are

- **Seven are a new Spark SQL expression parser** (#105/#106/#114/#118/#120/#123/#128, `7a6b381`), entirely
  additive under `EngineeredWood.Expressions/Sql/`. We consume only `Expressions.Predicate`. No impact.
- **Five are checkpoint work** — V2 sidecars read (#98), the checkpoint writer made callable (#99), kernel's
  V1-on-a-V2-table rule (#100), plus `CheckpointFormat`/`CheckpointPolicy` as new init-only
  `DeltaTableOptions` properties with defaults. `DeltaTable`'s public method surface is **unchanged** (audited
  base vs upstream: nothing added, nothing removed).
  - **A capability GAIN worth knowing: EW now decodes a Parquet-bodied V2 checkpoint.** `SnapshotBuilder`'s
    error text went from "This implementation decodes only the NDJSON V2 body" to naming a body that is
    *neither* of the two legal forms — i.e. a table another engine checkpointed in the V2 Parquet form used to
    fail to build a snapshot and now reads. It also detects a TORN multi-part checkpoint instead of silently
    loading a prefix.
- **Two are partition-path escaping** (#89, #95) — the only ones with teeth for us, §3.
- **Three are hygiene** — BOM removal, and an interop CI tier that *reported PASSED when it could not reach its
  toolchain*.

### 3. The entire compile cost was ONE new interface member, on three classes

`ITableFileSystem` gained a required `PathNameConstraints PathConstraints { get; }`. Measured by building the
Bridge against `upstream/main`: **exactly three errors, all that member, nothing else.**

It has **one consumer** — `DeltaTable.cs:4003`, deriving the Hive partition directory name — and under the
default `PartitionPathSpelling.SparkCompatible` **only `Win32ReservedCharacters` is read at all** (control
characters are escaped unconditionally there; the trailing-dot / dot-only / trailing-space flags are consulted
only under `Portable`). That collapses the design question: the answer matters iff it decides Win32.

| our filesystem | answers | why |
|---|---|---|
| `S3CommitFileSystem` | `None` | upstream's own measured S3 answer; stated directly rather than delegated to `_inner`, since this class is only ever constructed for an `s3://` root |
| `AdlsGen2TableFileSystem` | `NoControlCharacters \| NoTrailingDot` | upstream's own `AzureTableFileSystem` answer — same backend, different SDK surface. Inert under `SparkCompatible` |
| `DuckDbTableFileSystem` | per ROOT: `scheme://` gets the object-store union; local gets `Win32` on Windows, else `None` | DuckDB's `FileSystem` is a dispatcher, so this one object fronts a local volume or an object store depending on the path it was constructed with |

⚠ **The native write path is immune BY CONSTRUCTION and this is worth not re-deriving.** Under `native_write`
the partition directory is written by DuckDB's `COPY ... PARTITION_BY` and `add.path` comes from
`RETURN_STATS.filename`, so `DeltaPath.EscapePathName` is never consulted and the directory cannot disagree
with the log. Only the **codec** engine derives the name.

⚠ **On the codec engine this IS a behaviour change on a local Windows root.** At the merge base EW escaped a
fixed set and never touched `< > |` or a space; now those are percent-escaped (and `}` stops being escaped,
matching Spark's actual list). Correct — Win32 silently strips a trailing space from a component, so the old
unescaped form created `region=a b` and then failed to open the file under it — but a value like `a b ` now
lands in a different directory than it did before.

**Nothing in the tier covered it in either direction**, so it got its own gate:
`test/verify_delta_partition_escaping.test` (**56**, hermetic). ⚠ Its assertions are about the ROUND TRIP and
never the spelling, because the correct name is PLATFORM-DEPENDENT and sqllogictest cannot branch on the
platform — pinning `region=a%20b%20` would fail on Linux, where the literal name is right. What holds
everywhere is that the value survives and the file OPENS; on Windows that can only be true if the escaping
happened, and on Linux the section is a control that passes either way. ⚠ The count/sum is the load-bearing
assertion, not the value: Delta reads partition values from `add.partitionValues`, so `SELECT region` returns
the right string even when the file is unreachable. Mutation-tested — making `DuckDbTableFileSystem` report
`None` for a local root kills it at exactly section 2's CREATE, with section 1's ordinary-value control passing
first.

### 4. ⚠ THE REGRESSION THE TIER FOUND, WHICH READING THE DIFF DID NOT — `WriteAsync` now claims `isBlindAppend` ON THE CALLER'S BEHALF

`verify_delta_catalog_transactions` failed on the **codec** leg only. Root cause, measured:
`CommitWriteAsync` hardcodes `isBlindAppend: true` for any plain append (#125), reasoning that "a plain append
takes its rows from the caller and reads no file of this table to decide what to write". That is true of what
the library does and false of what the field means — Delta's `isBlindAppend` describes the **transaction**, and
a host with its own data plane that scanned the table and staged the result made a read EW never saw.

**#125's own `DeltaTransaction.IsBlindAppend` says exactly that, one file away** ("This library cannot derive it
for a host with its own data plane..."), and `WriteAsync` IS the host-facing surface. So the derivation upstream
got right on the staged surface was skipped on the auto-committing one.

MEASURED, codec engine, autocommit, `write_serializable`:

| version | statement | recorded |
|---|---|---|
| 2 | `INSERT INTO t VALUES (100)` | `true` — correct |
| 3 | `INSERT INTO t SELECT max(id) + 1 FROM t` | **`true` — WRONG** |

v3 is the anti-join incremental shape — reads the target, emits nothing but adds — i.e. the `insert_select_self`
row **#125's own interop tier singled out** as the one the recorded flag alone can tell apart from a genuine
blind append. So #125 taught the reader to believe the flag and, on this path, made the writer emit a false one
for precisely the shape it exists to distinguish. Under WriteSerializable another engine then SKIPS the
`concurrentAppend` check it owed — the unsafe direction, which #125 itself names as the one that matters.

**The patch (the whole of `fabricator-patches-v3`, +37/-13 in `DeltaTable.cs`, OFFER-READY):** `bool?
isBlindAppend = null` threaded through the two public `WriteAsync` overloads into `WriteCoreAsync` and
`CommitWriteAsync`, replacing the hardcode. Default null = absent = the pre-#125 behaviour for a caller that
says nothing. The overwrite branch keeps its hardcoded `false` — that one EW genuinely knows, because it reads
the active-file set to decide what to remove. `DeltaTransaction.EffectiveIsBlindAppend` is untouched: its
one-directional derivation is right and is the model this mirrors.

**Bridge side:** the parked-batch flush branch now passes the SAME `wasExplicit ? !pending.HasReads : null` the
files branch already passed. ⚠ That branch is not an edge case — it is every write on the codec engine, plus
identity / iceberg / pending-ALTER on the native one.

⚠ **Two engines now legitimately DISAGREE on a version neither of us declares for**: a CTAS's data write records
`false` on the codec engine (it takes the overwrite branch, which reads the active-file set — a fact) and
nothing on the native engine, where the files are DuckDB's and the commit goes through `CommitDataFilesAsync`.
Both are safe; Delta reads absent and `false` identically (`getOrElse(false)`).

**Gate: `verify_delta_catalog_transactions` section 42 restructured** (1042 to 1040 per leg) into a declaration
pin (42a: the two versions the host declares for, byte-identical on both engines), a positive control (42b:
exactly one blind claim), a completeness check (42c), and the SAFETY PROPERTY (42d: no other version claims
blind). ⚠ The old form pinned an exact five-row table including versions neither engine controls — that pinned
an ENGINE, not a behaviour, and is what an engine-doubled suite cannot do. It also gained the autocommit
anti-join, the actual unsafe shape, which the original section 42 never had (its autocommit row was
`INSERT ... VALUES`, genuinely blind). Mutation-tested by restoring the hardcode: dies at **42b** with three
blind claims where one is true.

Offer draft (not yet sent): the argument is upstream's own, from `DeltaTransaction.IsBlindAppend` and #125's
interop measurement.


## THE 2026-12-27 BUMP — `13827e89 → 4004b004`, 34 commits (9 merges) past `v0.5.0`, zero patches (a fast-forward)

User: "aktualisiere nochmal upstream ew. aktualisiere auch fluid" (Fluid: docs/fluid-templating.md §47, same commit
series). No open upstream PRs; nine merged since the `v0.5.0` tag.

What changed for us:
- **#1279 / #1269 (EW `980b5002`): the UniForm converter maps a Delta VARIANT to Iceberg v3's variant**, with the
  per-path bounds Delta's statistics hold. Under V1 it still refuses the column ("an Iceberg table below format version 3
  cannot hold: variant"). MEASURED: a UniForm V3 table with a VARIANT column now gets an Iceberg v3 table that DuckDB's
  iceberg extension reads as the Delta read does. So the 0.2.27 refusal (`DeltaUniForm.VariantRefusal`, UniForm with
  VARIANT under any version) was narrowed to UniForm below V3 plus V2, and the property setter now judges the
  configuration a change LEAVES (docs/iceberg-provider.md §0q, known-limitations 1.46).
- **#1277 / #1276 (EW `17faceab`): IcebergCompat V1/V2 make delta-spark's checks**, at every commit: one version at a
  time, column mapping, types (V2's allow-list, no `variant`), no deletion vectors, no change to a partitioned table's
  partition columns, no type change Iceberg cannot follow. `DeltaTable.EnsureSingleIcebergCompatVersion` folded into
  `IcebergCompat.Validate`. Our ALTER `iceberg_compat` (one version set, the others removed) and our V2 VARIANT refusal
  (before anything is written) are unaffected; `verify_delta_tblproperties` §11 and `verify_delta_iceberg_compat` pass.
  `e39f6dd7`: a renamed partition column is matched by id as well as physical name.
- #1281 / #1280: a conversion whose replay of missed commits fails converts the current table in one snapshot
  (`IcebergConversionResult.ReplayFailure`, `IcebergFullConversionReason.CommitNotConvertible`, additive).
- #1282 / #1270: column defaults carried into the Iceberg schema as write-default.
- Iceberg only (`Fabricator.Iceberg`, opt-in): MERGE schema evolution (#1283 / #1121), a write to a column dropped and
  re-added meanwhile is refused (#1285 / #1284), UUID bounds used only from writers known to order them unsigned and
  written only where Java's order agrees (#1287 / #1261), UUID corpus tables from iceberg-go and Iceberg Java (#1286).
- `chore(release): post-0.5.0 baseline reset` (#1274): package validation baselines; `<Version>` stays 0.5.0, so the
  EW assemblies still report 0.5.0.0.

The sweep:
- Option records we construct (`DeltaTableOptions`, `DeltaReadOptions`, `ParquetReadOptions`, `ParquetWriteOptions`):
  unchanged. `IcebergConversionOptions`: `ReplayFailure` + the enum value above, additive.
- `known-issues.md`: the variant entry now says V3 converts it; the V1/V2 entry describes the new checks (one deviation:
  a partition column may be renamed under V1/V2, which delta-spark refuses); the UUID-bounds and MERGE-schema entries;
  no new Delta or Parquet correctness entry.
- EW's corpus gained two tables (`v3_uuid` from iceberg-go, `uuid_row_groups` from Spark/Java):
  `scripts/gen_ewiceberg_corpus_test.py` regenerates `verify_ewiceberg_corpus` 850 -> 873; DuckDB 2.0.1's iceberg
  extension reads both, so they are compared with it like the rest.

The default payload and `Fabricator.Iceberg` compiled unchanged, same 458 files. dbsp-net's EW connector (fx-ivm
`spikes/EwConnectorProbe`) compiles against `4004b004`, 0 warnings. ⚠ The build now warns "System.IO.Hashing 11.0.0
doesn't support net8.0": it comes from AWSSDK.Core 4.1.100.2 (the floating `AWSSDK.S3 4.*`), was already in the 0.2.27
payload, and is .NET 11 package support ending for net8.0, not EW.

Measured (fx-v2-pick branch `ew-bump-4004b004`; payloads `build/scratch/ew4004d` = the bump alone, `ew4004i` with
`-IncludeIceberg`, `ew4004f` / `ew4004v` with the narrowed refusal and Fluid 3.0.1):
- Bridge.Tests 526 (net8, net10, net11);
- on the bump alone: service 98/98 - 138620 (= floor); hermetic 109/110, the one failure `verify_plugin_fluid`, which
  is Fluid's (§47 of the Fluid doc); ewiceberg 231 / 777 / 377 / 452, changes 347, `verify_delta_uniform` 1040 x2, the
  corpus failing only on its table count until regenerated;
- on the final payload (with Fluid 3.0.1 and its MAP variant): hermetic 110/110 - 15090 (floor raised),
  `verify_plugin_fluid` 1011, `verify_plugin_fluid_provider` 22,
  `verify_delta_uniform` 1093 x2 (§15 new: a VARIANT under V3 through INSERT, UPDATE, DELETE, ADD COLUMN and OPTIMIZE),
  corpus 873;
- the UniForm S3 race (`test/repro/delta_uniform_s3_race.py`, 6 writers x 8 commits): V3 insert 48/48 rows, 48
  snapshots, row ids equal; V3 mixed 24/24, row ids equal; its S3 prefixes removed afterwards.

Found while adding VARIANT to the UniForm suite, NOT new (the same on 0.2.27): the codec engine cannot UPDATE a VARIANT
column of an IcebergCompat V3 table (known-limitations 1.47). Not changed here.

## THE 2026-12-23 BUMP — `21116aed → 13827e89` = the `v0.5.0` tag, 19 commits, zero patches (a fast-forward)

User: "ja, auf v0.5.0 ziehen und messen". EW tagged its 0.5.0 release on 2026-12-21, two days after the previous pin
(`21116aed`, the bump below), so the pin moves onto the release tag.

What changed in the source: Iceberg only, plus the version. `TimeTravel.CherryPick` is gone, replaced by a
`CherryPick` snapshot producer that follows Iceberg Java's `CherryPickOperation` (#1265; we never called it); the
Iceberg metadata reader refuses a missing or null required member on net8.0 too (#1273); `Directory.Build.props`
moves `<Version>` from 0.4.0 to 0.5.0, so every EW assembly now reports 0.5.0.0 (it reported 0.4.0.0 through more
than a thousand commits since the 0.4.0 tag). The Delta and Parquet sources are byte-identical to `21116aed`, so the
codec-seam timing of the bump below was not repeated.

The sweep:
- Option records we construct (`DeltaTableOptions`, `DeltaReadOptions`, `ParquetReadOptions`, `ParquetWriteOptions`)
  and `IcebergConversionOptions`: unchanged.
- `known-issues.md`: brought up to date for 0.5 (the UniForm converter covers V3 and does not convert column
  defaults, and a `variant` column stops it; the Iceberg writer writes Parquet only; MERGE has no schema evolution;
  cherry-pick); no new Delta or Parquet correctness entry. The Iceberg packages
  moved from Experimental to Functional in the docs.
- EW's corpus unchanged: `scripts/gen_ewiceberg_corpus_test.py` regenerates `verify_ewiceberg_corpus` byte-identical.

The default payload and `Fabricator.Iceberg` compiled unchanged (the six warnings that were there before), same 358
entries; `Fabricator.Iceberg` references the EW assemblies at 0.5.0.0. dbsp-net's EW connector (fx-ivm
`spikes/EwConnectorProbe`: its sources against our EW source) compiles against 0.5.0 with no change, 0 warnings.

Measured on the bump (fx-v2-pick branch `ew-bump-v0.5.0`, payloads `build/scratch/ew05d` default and `ew05i` with
`-IncludeIceberg`):
- Bridge.Tests 526 (net8, net10, net11);
- hermetic 110/110 - 14934 and service 98/98 - 138620, both at the floors;
- ewiceberg 231 / 777 / 377 / 452, corpus 850, `verify_ewiceberg_changes` 347, `verify_delta_uniform` 1040 on both
  engines;
- the UniForm S3 race (`test/repro/delta_uniform_s3_race.py`, 6 writers x 8 commits) V3 insert and V3 mixed both
  OK: 48 Iceberg snapshots for 48 commits, rows and row ids equal; its S3 prefix removed afterwards;
- the IVM side (fx-ivm with EW 0.5.0 checked out, not committed; payload `fx-ivm/build/scratch/ivm24`): IVM suites
  304 / 284 / 175 / 101 / 114, iceberg 221, `verify_mssql_cdc` 799, `verify_temporal_at_snapshot_mssql` 50, the CDC
  race final = live, dbt drivers Delta 210 and SQL Server 174 on a second run. The first SQL Server run failed one
  check, 2b "seg_totals changed rows > 0: got 0", while every correctness check of that step passed: the driver
  assumes step 2 leaves seg_totals behind its source (the source's write falls inside the one-second seal), and on
  a loaded machine (another session's tests on about four cores) step 2 already took everything. A timing
  assumption of the driver, not EW.

Found while reading the known-issues entry, NOT new (measured the same on 0.2.25, EW `8da32a17`): a Delta table
with `iceberg_compat = 'v3'` and UniForm accepts a VARIANT column at CREATE, the Delta writes succeed, and every
commit then warns "delta maintenance UniversalFormatConversion failed ... NotSupportedException: Column 'v' has the
Delta type 'variant'" and writes no Iceberg metadata at all. Not changed here.

## THE 2026-12-21 BUMP — `8da32a17 → 21116aed`, 104 commits (28 merges), zero patches (a fast-forward)

User: "upstream ew gibt es neue PRs" (no open PRs that day; 28 merged since our pin, 2026-12-17 to 2026-12-21). Most of
it is Iceberg (Avro and ORC data and delete files, variant writes and bounds, table statistics, UUID partition ranges,
`iceberg-version` in snapshot summaries) and Parquet-writer performance.

What reaches us:
- **#1217 (fix): a codec-seam unit's first reservation is sized by the scan.** Through a host `IDataFileReader` (ours is
  `NativeParquetDataFileReader`, used by the native engine's rowid DELETE/UPDATE, the rowid read-back and OPTIMIZE) a
  file had no footer to size its first decode by, so every file in the window decoded at once whatever the budget. Now
  only the front unit reads until one decode is measured, then each unit reserves the largest measured decode. The
  host guide says it costs one decode's latency at a scan's start. MEASURED, old payload (0.2.25 = EW `8da32a17`, same
  Delta code) against the bump, native engine, 64 files x 100,000 rows locally, five interleaved pairs: OPTIMIZE min
  3.70 / 3.76 s, median 4.04 / 4.21 s; a rowid UPDATE touching every file min 3.13 / 3.25 s, median 3.45 / 3.38 s. On
  S3 (RustFS, 32 files x 50,000 rows, three pairs) OPTIMIZE 2.71 / 2.77 / 2.72 s against 2.40 / 2.61 / 3.34 s, UPDATE
  2.74 / 2.26 / 2.25 s against 1.94 / 2.38 / 2.47 s. No consistent difference; same checksums. ⚠ Another session's
  test host used about four cores during the first local series, so only the five-pair series and S3 count.
- **#1219 / #1222 / #1224 / #1227 (perf): the coalescer hands a lone member its buffer uncopied; the Parquet writer
  remembers a column's dictionary refusal across row groups and decides small chunks' dictionaries early.** Encoding
  choices only, not values. The codec engine's OPTIMIZE came out faster in all three runs of the first (noisy) series:
  2.46 / 4.22 / 3.02 s old against 1.05 / 2.57 / 1.99 s new. Not attributed to one of the PRs.
- **#1201 (feat): a commit that mixes `dataChange` values is refused** (PROTOCOL.md since Delta 4.5). Our own commit
  sites never mix them: clustered OPTIMIZE stages adds and removes with `dataChange = false`, and the DuckLake sync sets
  every action of a commit together (true, or all false when no row changed).
- **#1213 (feat): `IDataFileViewReader`**, an opt-in interface for a host reader whose batches share buffers. We do not
  implement it, so our reader keeps being charged per batch, as before.
- **#1235 / #1236 / #1237 / #1238 (fixes): staged schema changes compose with identity appends, later schema changes,
  replaceWhere and host-written files** (`StageDataFilesAsync` now builds its adds against the pending snapshot). We
  call `StageDataFilesAsync` (the buffered flush and the merge-on-read UPDATE) and never `StageSchemaChange`; the tiers
  are unchanged.
- **#1198 / #1204 (UniForm): a decimal partition column is allowed under IcebergCompat V2 and V3** (delta-spark 4.5)
  and **UniForm snapshot ids are random**, as delta-spark's are. `verify_delta_uniform` is unchanged at 1040 per engine.
- **#1252 (fix): a shredded decimal's precision and scale are fixed per file** (a file written from batches with
  different scales used to FAIL, loudly) plus two new `ParquetWriteOptions` members. Our `ShredVariants` is our native
  writer's own property; we set no EW shredding option.

The sweep:
- Option records we construct: `DeltaTableOptions`, `DeltaReadOptions`, `ParquetReadOptions` and
  `IcebergConversionOptions` unchanged; `ParquetWriteOptions` gains `VariantShredSchemaInference` (default null) and
  `VariantShredSampleRows` (default null = the file's first batch), both inert for us.
- `known-issues.md`: the UniForm entries (#1198, #1204), table statistics (#1239), summary properties (#1260); no new
  Delta or Parquet correctness entry. `embedding-host-guide.md` documents #1213, #1217, the staged schema changes and a
  streamed append into a transaction (`OpenDataFileWriter`, #1232), which we do not use.

The default payload and `Fabricator.Iceberg` compiled unchanged (the six warnings that were there before); the payload
has the same 358 entries.

One suite needed a change, and it is the corpus, not the code: EW's Spark corpus grew from 23 to 31 tables (Avro and
ORC data files, #1241 / #1243). `verify_ewiceberg_corpus` failed on its table count. DuckDB 2.0.1's iceberg extension
cannot read the eight new tables ("File format 'AVRO' / 'ORC' not supported, only supports 'parquet' currently" on any
read of a data file; `count(*)` still answers, from the manifests, which is what made a first probe look readable), so
the generator holds them to Spark's rows only. That needed typed literals for Spark's values (struct, list, map,
timestamp, timestamptz, date, decimal, float, double, variant) and maps compared as their sorted entries (a map keeps
the file's order); a first run with the untyped literals found 51 rows of `avro_v3` differing in both directions, all
rendering. `require json` added (the variant literal). 638 -> 850 assertions. No defect in EW's or our reading of them.

Measured on the bump (fx-v2-pick branch `ew-bump-21116aed`, payloads `build/scratch/ewb21d` default and `ewb21i` with
`-IncludeIceberg`):
- Bridge.Tests 526 (net8, net10, net11);
- hermetic 110/110 - 14934 and service 98/98 - 138620, both at the floors;
- ewiceberg 231 / 777 / 377 / 452, corpus 850 (was 638, above), `verify_ewiceberg_changes` 347, `verify_delta_uniform`
  1040 on both engines;
- the UniForm S3 race (`test/repro/delta_uniform_s3_race.py`, 6 writers x 8 commits) V3 insert and V3 mixed both
  OK: 48 Iceberg snapshots for 48 commits, rows and row ids equal. The S3 prefixes of the measurements removed
  afterwards.

## THE 2026-12-18 BUMP — `90b849fc → 8da32a17`, 10 commits (3 merges), zero patches (a fast-forward)

User: "there are some fixes in upstream ew". All ten commits are from 2026-12-17.

What reaches us:
- **#1212 (fix): span readers rooted.** EW's span-lifetime sweep found entry points that read an Arrow array through a
  span without keeping the array alive (the arrow-dotnet #397 class: a collection mid-read can free the buffer under
  the span). The ones on our paths: `ColumnChunkWriter.WriteColumn` (both overloads, until `Finish`) and
  `EmitValuePage` in the Parquet writer, which our codec writes, checkpoints and change files go through, and
  `StatsBounds`' `TryInt32` / `TryInt64` / `FindString` / `FindDecimal128` (Delta statistics). The Iceberg
  equality-delete sets (`EqualityDeleteSet.Add` / `ClearDeleted`) were the reproducer, on net472. Not seen by us; our
  GC-stress run of 2026-11-16 found nothing in the hermetic paths, but it had no positive control.
- **#1208 (perf): a batch with few deleted rows is sliced or run-copied instead of gathered row by row** (scan,
  `ReadRowsAsync`, the seam, the change feed; DML reads, compaction and `DeletionVectorFilter.Filter` run-copy only).
  Its review fix (#1209) also keeps a failed gather off the source's memory and drops deleted rows before a
  date-to-timestamp widening (which would fail on a deleted row) — both problems of #1208 itself, not of our pin.
- **#1210 / #1211 (perf + fixes): a nested row group's views of one decode are charged to the scan budget once**,
  with review fixes to the reservation bookkeeping (`OrderedScan`, `ScanMemoryBudget`, `SharedRunTail`,
  `DroppedViews`).

The sweep:
- Option records we construct (`DeltaTableOptions`, `DeltaReadOptions`, `ParquetReadOptions`,
  `ParquetWriteOptions`) and `IcebergConversionOptions`: unchanged.
- `known-issues.md`: unchanged. The only doc change is `doc/arrow-span-lifetime.md` (the #1212 sweep and how to make
  the hazard show deterministically: a poisoning allocator, a thread collecting young generations, each column built
  in its own method).

The default payload and the opt-in `Fabricator.Iceberg` compiled unchanged (only the six warnings that were there
before).

Measured on the bump (fx-v2-pick branch `ew-bump-8da32a17`, payloads `build/scratch/ew8da3d` default and
`ew8da3` with `-IncludeIceberg`):
- Bridge.Tests 526;
- hermetic 109/109 - 14613, every suite at its previous count, and service 97/97 - 138525, both at the floors;
- ewiceberg 231 / 777 / 377 / 452 / 638, `verify_ewiceberg_changes` 347, `verify_delta_uniform` 1040 on both
  engines, all unchanged;
- the UniForm S3 race (`test/repro/delta_uniform_s3_race.py`, 6 writers x 8 commits) V3 insert and V3 mixed both
  OK: 48 Iceberg snapshots for 48 commits, rows and row ids equal.

⚠ The first hermetic run, on the `-IncludeIceberg` payload, failed `verify_plugin_fluid` at its provider-list check
("Registered providers: adbc, dax, engineeredwooddelta, sqlserver") because that payload also registers `ewiceberg`.
A rig artifact: on the default payload the suite passes with its 1003 assertions. Run the hermetic tier on the
DEFAULT payload, as CI does.

## THE 2026-12-17 BUMP — `5921d7f9 → 90b849fc`, 176 commits (34 merges), zero patches (a fast-forward)

User: "bevor wir iceberg ivm starten, sollten wir ew upstream neu ziehen". Most of it is Iceberg table maintenance:
- rewrite data files (also sorted and z-order), rewrite and merge manifests;
- expire snapshots with orphan files and reference assertions, partition statistics, removing dangling deletes;
- `write.metadata.path`, a typed and cached equality-delete path;
- cleanup of failed writes and of lost commit replies.

What reaches the Delta provider:
- **#1178:** a lost Delta commit reply is settled by reading the version back. `TransactionLog` decides whether its
  own commit landed instead of reporting a conflict or retrying into a duplicate. It concerns our commit file systems
  (`S3CommitFileSystem`, the host file system's exclusive create) only when a write's outcome is ambiguous.
- **#1149:** known table configs are stored in Spark's spelling at creation.
- **#1147:** `AlterTablePropertiesAsync` (set / unset properties in one commit). Not used by us yet.
- **#1131:** UniForm expiry. After a Delta OPTIMIZE the conversion expires Iceberg snapshots older than the shorter of
  `delta.logRetentionDuration` and `delta.deletedFileRetentionDuration` (new `IcebergConversionResult
  .SnapshotsExpired`). The delta-spark lane and a user guide (`doc/delta-uniform-iceberg.md`) came with it.
- **#1110:** `BufferedParquetWriter.DeclareSchema` for zero-row files.
- K4os LZ4 1.3.10 on every target.

The sweep:
- Option records we construct (`DeltaTableOptions`, `DeltaReadOptions`, `ParquetReadOptions`,
  `ParquetWriteOptions`): unchanged. `IcebergConversionOptions` unchanged; only its result record gained
  `SnapshotsExpired`.
- `known-issues.md` (+472 lines): Delta property changes (#1147: a concurrent append always loses to a property
  change with `DELTA_METADATA_CHANGED`; unknown `delta.` keys are kept; `delta.columnMapping.mode` stored lower-case),
  UniForm expiry and property removal, and Iceberg maintenance entries. No new Delta or Parquet correctness entry.

The default payload compiled unchanged. The opt-in `Fabricator.Iceberg` needed one member: `ICatalog` gained
`CommitTableAsync(Table, TableMetadata, IReadOnlyList<TableRequirement>, CancellationToken)`, which the read-only
`CorpusCatalog` refuses like every write.

Measured on the bump (fx-v2-pick branch `ew-bump-90b849fc`, payloads `build/scratch/ewbump` and `ewbump-ice`):
- Bridge.Tests 526;
- hermetic 109/109 - 14444 and service 97/97 - 138525, both at the floors;
- ewiceberg 231 / 777 / 377 / 452 / 638 and `verify_delta_uniform` 802 on both engines, all unchanged;
- the UniForm S3 race (`test/repro/delta_uniform_s3_race.py`, 6 writers x 8 commits) V3 insert and V3 mixed both
  OK: 48 Iceberg snapshots for 48 commits, row ids equal.

⚠ The first ewiceberg run failed (and two suites SKIPPED, because their errors carried "HTTP"). The cause was the rig,
not the bump: iceberg-rest's SQLite catalog answered `SQLITE_BUSY` after the container's unclean stop 6 days earlier,
the same as on 2026-12-09. Recreated with `docker compose -f docker/docker-compose.yml --profile iceberg up -d
--force-recreate --no-deps iceberg-rest`.

## THE 2026-12-09 BUMP — `3549b3bc → 5921d7f9`, 26 commits, zero patches (a fast-forward)

(The steps `63a3ea26 → 294110d4 → 37e05187 → 3549b3bc` were taken on the ewiceberg experiment and are recorded in
[iceberg-provider.md](iceberg-provider.md) §0d-§0l; they reached `v2.0-cyanoptera` with its integration, v0.2.17.)

Three strands: UniForm for IcebergCompatV3 (#1130 / #1141 / #1142: Iceberg v3, row lineage from Delta's row tracking,
deletion vectors as Puffin files, `RewriteFiles` + kept row ids in `EngineeredWood.Iceberg`), the UniForm commit
replay (#1129 / #1139 / #1140: each missed Delta commit its own Iceberg snapshot, a one-snapshot fallback with a named
reason), and an LZ4 decoder fix (netstandard2.0 only, not ours). The sweep: of the option records we construct
nothing changed; NEW is `IcebergConversionOptions` (`MaxPendingCommits` = 100, `OnConverted`), which we now pass to
log each conversion. `DeltaTable` writes an IcebergCompat table's booleans PLAIN whatever `BooleanEncoding` says —
measured to change nothing here (our files were PLAIN before, with and without IcebergCompat). `known-issues.md`: the
"V3 is reported as a failed conversion" entry is gone, the "ONE snapshot per conversion" difference replaced by the
replay and its fallbacks, two delta-spark 4.4.1 V3 bugs EW does not share (CTAS with data at version 0, OPTIMIZE on V3).
Our code compiled unchanged; the CREATE refusal of V3 with UniForm was lifted in the same change. Tiers on the bump
at the floors (hermetic 105/105 - 13725, service 94/94 - 138165), ewiceberg suites unchanged, the UniForm suite
313 -> 802 on both engines. Record: [iceberg-provider.md](iceberg-provider.md) §0m.

## THE 2026-12-03 BUMP — `feda5cdd → 63a3ea26`, 467 commits, zero patches (a fast-forward). ⚠⚠ It carries a fix for WRONG VALUES our own writes produced.

Mostly Iceberg (EW's phases 0-2 closed: reader, writer, REST catalog client; see [iceberg-provider.md](iceberg-provider.md)),
Lance and storage locations in Core; a few Delta changes; and a run of Parquet fixes from EW's "sibling divergence"
audit of its two writers. The Bridge compiled unchanged (0 errors).

**Option surface** (the sweep's step 1): `DeltaTableOptions.StorageResolver` (new, default `null`) and
`ParquetWriteOptions.BooleanEncoding` (default `Rle` = what was written before). `DeltaReadOptions` and
`ParquetReadOptions` unchanged.

### ⚠⚠ The finding: a top-level column took the type of an earlier NESTED field with the same name (EW `e1b4d683`)

EW's Parquet writer looked up a flat column's schema element by NAME anywhere in the schema. Measured on `feda5cdd`,
all with `column_mapping 'none'` (with column mapping, our CREATE default, the physical names are unique and nothing
collides):

- codec write of `[s struct<id int>, id bigint]`: `id` read back as `-69311815, -1454759936, 2112827392, …` instead of
  `1e12 … 5e12`. **Silent.**
- a MAP column followed by `value` / `key`, or a LIST column followed by `item` / `element` / `l`: files DuckDB refuses
  (`DELTA_BINARY_PACKED should only be INT32 or INT64`).
- **the Change Data Feed under the DEFAULT engine**: EW writes the change files itself, so with `native_write` on, the
  table data was right and the UPDATE's images were `update_preimage -727379968` / `update_postimage 232` instead of
  `1000000000000` / `1000000000001`; a copy-on-write DELETE's change file the same (`-1454759936` for
  `2000000000000`).
- not affected: data written by DuckDB (`native_write`), OPTIMIZE (it went through the native writer, measured), and
  checkpoints (every top-level checkpoint column is a struct).

Exposure: tables without column mapping, which is what Spark and Fabric usually create, and what the SQL Server
interop needs (`column_mapping 'none'`). Files already written stay wrong; change files can only be regenerated by
rewriting history, i.e. not at all.

Gates added, both FAIL on `feda5cdd` with exactly the values above and pass on `63a3ea26`:
`verify_delta_mixed_engines` §4 (codec write, read back by both engines; struct, list and map shapes) and the last
section of `verify_delta_catalog_changes` (CDF under the default engine).

### Other Parquet fixes that reach our CODEC read path (EW's reader pruning; DuckDB's native reader is unaffected)

- `4ae03aec`: a UTF-8 chunk MINIMUM was cut at 64 raw bytes, possibly inside a character; EW's reader decoded the
  dangling byte as U+FFFD, which sorts ABOVE the real character, so a filter for that value pruned its row group.
  The new reader reads old files safely (an invalid minimum keeps its longest valid prefix, an invalid maximum is no
  bound), so the bump repairs the READS of files written before it.
- `743976e9`: statistics of columns with only a legacy `converted_type` (Spark 2.x, parquet-mr < 1.11) were decoded by
  the bare physical type: DECIMAL bounds as integers, UINT_32 as signed; filters pruned matching row groups.
- `2b81180f`: INTERVAL bounds (undefined order) were used for pruning.
- `1c94e4d3`: a Bloom filter for `''` pruned row groups holding it; `ext<uint64>` bounds decoded signed.
- not reaching us: the fixed-list fast path fixes (`5082e1f3`, `84a506f9`) — it is opt-in
  (`ParquetReadOptions.FixedListFastPath`), and neither we nor EW's Delta code set it.

### Behaviour changes no compiler catches

- **Absolute `add`/`remove`/`cdc` paths** (shallow clones) are refused with `UnregisteredStorageLocationException`
  unless a `StorageResolver` is registered. Our native read path composes `root + "/" + path` itself
  (`DeltaReader.FileUri`) and never handled absolute paths, so those tables did not work before either.
- **`ITableFileSystem` contract (#962)**: an implementation must refuse a path outside its root. Our three
  (`DuckDbTableFileSystem`, `S3CommitFileSystem`, `AdlsGen2TableFileSystem`) do not; `RootRelativePath` has the checks.
  None of them implements `ILocatedFileSystem` either, so VACUUM of a table with absolute paths throws
  `NotSupportedException` (relative paths are unaffected; the vacuum suites pass).
- A rooted path without a scheme in an action (`/data/x.parquet`) is refused (`DELTA_INVALID_FILE_PATH`).
- `_commit_timestamp` of the change feed and the history timestamps follow in-commit timestamps as time travel
  resolves them (#1024, #1032).
- The `System.IO.Hashing 11.0.0 doesn't support net8.0` build warning is NOT from this bump (the old pin resolves the
  same version).

### Gates

Hermetic on the trial payload (before the two gates were added): 102/102 — 13420, identical to the floor. Service:
93/93 — 138052, identical to the floor. With the gates: hermetic 102/102 — 13455 (floor raised by 35).

**CI broke on Windows at CHECKOUT, not at build**: the bump brings EW's Iceberg Spark test corpus, whose paths exceed
260 characters (`Filename too long`, then `Unable to checkout ... in submodule path 'engineered-wood'`). It never
showed locally because `core.longpaths` is set in the user's global git config. `extension.yml` and
`distribution.yml` now set it on Windows before the checkout (`ffacc5b`). Released as v0.2.15 from `ffacc5b`.

## THE 2026-11-08 BUMP — `089959f → 3dadb69`, twenty commits, zero patches (a fast-forward)

- **#740 is in: #746 (`6a5f0d0`) recognises a log replaced under a held snapshot, #749 (`3dadb69`) opens a
  `DeltaTable` from a held snapshot** (`DeltaTable.OpenAsync(fs, Snapshot startFrom, …)`: one listing plus the commits
  after it, a full open wherever continuing is not provably right). Our issue; it is what the snapshot cache builds on.
  ⚠ The replaced-log check compares the log files' identity: equal ETags, or without them equal size AND a known,
  equal time (`LogFileIdentity`). `TableFileInfo` gained an optional `ETag` that EW's own Azure/S3/GCS listings fill;
  OUR file systems must fill it themselves, or every reopen from a snapshot rebuilds.
- **#739 (`8d2d418`): a vector delete that hides a file's last live row removes the file** instead of re-adding it
  under a full vector, as Spark does. Broke `verify_delta_partition_stats` §3, whose files held one row each: the
  delete left no vector, so MAX legitimately came from the log. The vector case moved to a ten-row file.
- **#722 (`72b90c8`): a parquet data file opens in two round trips** (`ParquetReadOptions.FooterReadSize`, 64 KB
  default); #717 plans a scan's files concurrently; #720 uploads Azure blocks / S3 parts in the background; #719 a
  shared `MemoryBudget` (opt-in, null by default); change-feed and MERGE change-file work (#723, #725, #729, #732).
- **#681: row-level `variant_get`** in DML predicates and CHECK constraints (known-issues lists three refusals and
  two differences to Spark).
- Unchanged and still worth an issue: `DeltaTable.OpenAsync(fs)` lists `_delta_log` twice and always reads
  `_last_checkpoint` (draft `scratchpad/upstream/ew_open_round_trips_issue.md`, not filed).
- Sweep: option records diffed (`MemoryBudget` x2, `FooterReadSize`, nothing else); `known-issues.md` and the host
  guide's "Opening a handle per transaction" read.
- Gates: compile zero; EW `DeltaLake.Tests` **834/834** and `DeltaLake.Table.Tests` **2793 passed / 309 skipped**
  (net10.0); hermetic **94/94 — 12610**.

## THE 2026-11-05 BUMP — `3d3be76 → 5165c13`, two commits, zero patches (a fast-forward)

- **#676 (`f0f90fd`, issue #675): per-path variant min/max for files EW shreds itself**, derived from the footer it
  just wrote as delta-spark 4.3 does, plus a Variant group for variant bounds in a checkpoint's `stats_parsed` on
  tables that support shredding. ⚠ **Only files EW's own writer wrote**: a host's `IDataFileWriter` returns no
  footer and files committed with `StageDataFilesAsync`/`CommitDataFilesAsync` carry the host's stats, so OUR
  DuckDB-written files keep `nullCount` only for a variant (measured on a 12-commit shredded table: the checkpoint has
  the `stats_parsed.minValues.<v>.{metadata,value}` group, empty for our files). Upstream ask drafted:
  `scratchpad/upstream/ew_variant_stats_host_files.md` (public encoder for the staged path from DuckDB's
  `RETURN_STATS`, footer-derived bounds for `IDataFileWriter` files). No engine prunes on these bounds yet (#677).
- **#678 (`5165c13`): a shredded write without the VARIANT annotation is refused** (`EmitVariantLogicalType = false`
  with `ShredVariants`). Not reachable from us: we set neither.
- From the thread: delta-spark 4.3.1 declares `variantShredding-preview` again by default
  (`forceUsePreviewTableFeature`), while EW (and we) declare the GA `variantShredding`. Both valid; a reader knowing
  only one name refuses the other's tables. Fabric Spark reads ours (user-confirmed 2026-11-05).
- Sweep: no change to the public option records; `known-issues.md` read (variant section rewritten, matches the above).
- Gates: compile zero; EW `DeltaLake.Tests` **823/823 × 3 TFMs**; `DeltaLake.Table.Tests` **2273 passed / 219 skipped /
  0 failed** (net10.0, net8.0; net472 2271/219), all 219 skips under `Tests.Interop` (counted); hermetic
  **94/94 — 12599** and service **91/91 — 137706**, both identical to the previous pin; a shredded table across a
  checkpoint reads exactly on both engines.

## THE 2026-11-04 EVENING BUMP — `b644f50 → 3d3be76`, fourteen commits, zero patches (a fast-forward)

- **Why now: #672 implements our issue #671** (`variantShredding` / `-preview` as reader and writer features;
  `delta.enableVariantShredding = true` declares it; EW's own writer shreds only then, else
  `DELTA_SHREDDING_TABLE_PROPERTY_DISABLED`; checkpoints unshredded). Variant statistics moved to #675. Two limits in
  `doc/known-issues.md` are ours to carry: files a HOST commits are not inspected for shredding (our `native_write`,
  where DuckDB shreds by default), and there is no ALTER for the property.
- **Compile cost: zero.** The option records gained no member; the read-concurrency default now comes from an
  `IReadConcurrencyHint` the file system may implement — ours do not, so it stays `min(4, cores)`.
- **#653 / #595 — the ONE behaviour change, and the right one: a value supplied for a `GENERATED ALWAYS` identity
  column is refused** (Spark's rule), an explicit NULL included. Before, the table silently replaced it with a
  generated value, i.e. stored a key other than the one the statement named. Gate `verify_delta_catalog_identity`
  (38 -> 40, both engines). `INSERT … (v) VALUES` without the column is unchanged.
- Tiers: hermetic 94/94 — 12407 (+2, that gate), service 91/91 — 137690 IDENTICAL.
- **Found on the way, PRE-EXISTING (the refusal is in `b644f50` too):** an autocommit UPDATE on a Delta table with an
  identity column failed on BOTH paths (`WriteDataFilesAsync` / `StageDataFiles` want `identityValuesPreGenerated`).
  Fixed separately in the commit after this bump.

## THE 2026-11-04 BUMP — `957d24d → b644f50`, twenty-five commits, zero patches (a fast-forward)

- **Compile cost: one line.** `DeletionVectorWriter.CreateAsync(positions, cardinality)` is gone; the cardinality
  now comes from the vector itself (`CreateAsync(DeletionVectorBitmap)` / `CreateAsync(IEnumerable<long>)`).
  Our one caller was `DuckLakeDeltaSync.CreateDv`.
- **#648 / #649 — constraints (gate `verify_delta_tblproperties` §8, 150 → 158).** A DELETE on a table declaring
  `delta.constraints.*` / invariants / generated columns is no longer refused (it writes no new values), on both
  table shapes. `UpdateRowsAsync` evaluates the post-image, so our COPY-ON-WRITE UPDATE (`deletion_vectors false`)
  now commits a legal post-image and refuses a violating one by evaluation. Our MERGE-ON-READ UPDATE (the default)
  is still refused — we write the post-image files ourselves. The old gate died at exactly the DELETE row; on the
  old payload the new gate dies there too, so it pins the change. known-limitations 1.19 and the README rewritten.
- **#616 — deletion vectors are written container by container, WITH RUN CONTAINERS** (cookie 12347). A range
  delete of 249001 rows is now a 77-byte INLINE vector. ⚠ The question a bump cannot answer by itself is whether
  every reader takes them. MEASURED LIVE on Fabric (workspace Test / LH, schema `ewdv`): three tables of 300k rows
  written by us to OneLake, the DV checked in the log, then read by Fabric's own SQL analytics endpoint —
  `dv_range` (inline, runs), `dv_mix` (DV FILE of 32835 bytes, runs + bitmap containers) and the control `dv_sparse`
  (inline, no runs) all returned count / sum / max IDENTICAL to our read (endpoint sync up to 128 s). Spark and
  delta-kernel-rs read them per upstream; SQL Server PolyBase is moot (it refuses any materialized DV, 19726).
  Harness: session scratchpad `ewbump/fabric_dv.py`.
- **#629 / #630 / #631 — a file's row groups are read IN PARALLEL** (`MaxConcurrentRowGroups`, default
  min(4, cores)), and a scan is split by (file, row group). ⇒ one `IRandomAccessFile` handle now sees CONCURRENT
  reads. Ours tolerate it: reads are positional (pread / overlapped IO locally, stateless ranged GETs in httpfs and
  ADLS), and the lazy small-file buffer only ever goes null → complete copy. The `DuckDbRandomAccessFile` comment
  that said "a handle is used by one reader" was false now and is rewritten; the buffer is read into a local once.
  Applies to EW's own reader — the codec engine, log/checkpoint replay, DV reads; the default native read is
  DuckDB's `read_parquet`.
- **#639 / #640 — `delta.minReaderVersion` / `minWriterVersion` / `delta.feature.<name>` are now a protocol
  floor**, not stored text — what Spark does. Reaches our `CREATE … WITH ("delta.…")`.
- **#645 — `delta.enableTypeWidening` declares the `typeWidening` feature at create**, which `DuckLakeDeltaSync`
  sets on a type change. #637 declares `generatedColumns` for a generated column.
- **#650 / #621 — OPTIMIZE joins row groups and rolls files on WRITTEN size**, and skips row groups no row can come
  from. Our OPTIMIZE suites unchanged.
- The rest: DV reads in place / only the DV's byte range (#615, #628), row groups a DV deletes in full are skipped
  (#620), batched page fetches (#622–#627), expression kernels (#643), ORC fixes (we do not use ORC).
- Gates: hermetic 93/93 (`verify_delta_tblproperties` +8) and service **91/91 — 137659**, IDENTICAL to the
  previous pin (PolyBase 297, S3 222 per engine leg).

## THE 2026-11-02 BUMP — `805c91b → 957d24d`, five commits, zero patches (a fast-forward)

- **#613 `957d24d` — a deletion vector with RUN containers was misread.** The portable roaring format writes an
  offset header after the run cookie once a bitmap has 4+ containers; EW assumed it never did, so such a bitmap
  threw or — worse — parsed into WRONG positions. EW and Delta Spark 4.0 never write run containers; CRoaring-based
  writers do. ⇒ a foreign table's DV could hide the wrong rows on BOTH our read paths (both decode DVs through EW).
  A fix we inherit.
- **#611 `4980107` — a scan reads up to `min(4, cores)` data files at once** (`DeltaTableOptions
  .MaxConcurrentFileReads`, byte budget `MaxBufferedReadBytes` 256 MiB), batches still in file order. Applies to the
  built-in reader only — through our `IDataFileReader` seam it stays serial unless the option is set. MEASURED on the
  codec engine (40 files × 250k rows, best of 5): `count + sum` 0.34 → 0.26 s, `GROUP BY` 0.36 → 0.29 s, identical
  answers. The default `PROVIDER 'delta'` (native_read) is unaffected.
- #609 local log listing without a second stat (EW's `LocalTableFileSystem` — ours lists through DuckDB) and
  `ArrowCompute.Filter`; #602 opt-in `mergeSchema` (we do not pass it); #606 benchmarks.
- Sweep: option records gained only the two read options above; `known-issues.md` changed only for mergeSchema.
- Gates: compile zero; EW Core 540/540, DeltaLake.Tests 646/646, Table.Tests 1944 passed / 166 skipped (all under
  `Tests.Interop`) on net10.0; hermetic **92/92 — 11923** and service **89/89 — 137441**, both IDENTICAL to the
  previous pin.

## THE 2026-08-25 BUMP — `3a31d9e → bab9a89`, THIRTY-NINE commits, still ZERO patches

A fast-forward, not a merge. The user's framing was *"most parquet fixes and a few delta"* and the shape is
`git log`'s: 8 ALP, 8 other parquet, 9 expressions, 5 delta, 4 io/cloud, 5 ci/test/bridge. **What that
framing understates is the delta five** — between them they add a FILE TO EVERY COMMIT, a new conflict
class, and a protocol declaration — **and what it overstates is the parquet count**, because 8 of the 16
are ALP, which we never opt into.

**Compile cost ZERO** — `Fabricator.Delta` is the only project referencing EW and it built with **0 errors**
and 8 warnings, all pre-existing and none EW-shaped (two `ManagedIdentityCredential` obsolescences, two AWS
`FallbackCredentialsFactory`, one CS8604 of our own, each × 2 TFMs). No EW API we call changed signature.

### ⚠⚠ THE HEADLINE: WE NOW WRITE A `.crc` BESIDE EVERY COMMIT, BY DEFAULT

`f54b269` adds `DeltaTableOptions.WriteVersionChecksums`, **defaulting to true**, so every commit is
followed by a `_delta_log/<version>.crc` summarising the table state at the version it landed on. MEASURED
on a fresh table — twelve commits, twelve `.crc` files, v0 included, and the NATIVE provider does it too, so
it is not scoped to the codec engine:

```
00000000000000000000.crc   00000000000000000010.checkpoint.parquet
00000000000000000000.json  00000000000000000010.crc
…                          _last_checkpoint
```

- **NOTHING OF OURS TRIPS OVER IT, checked rather than hoped.** Our object-store discovery globs
  `*/_delta_log/*.json` (a `.crc` does not match); the local fast path tests `Directory.Exists(_delta_log)`;
  VACUUM's hidden-name rule excludes `_delta_log` wholesale because it begins `_`. And **`LogCleanup`
  already reclaimed `.crc` files before this bump** — it learned to during the retention work, back when
  its own doc comment said *"nothing here writes one"*; this commit's only change there is deleting that
  sentence. So they do not grow without bound.
- **THE COST IS ONE EXTRA CREATE-IF-ABSENT REQUEST PER COMMIT, and that is not free where we care.** On
  OneLake a request is ~180 ms (measured under the host-FS instrument) and on `s3://` the same per-request
  cost is what the micro-GET fix was about. It is a WRITE-path cost, so it lands on the buffered flush and
  on every eager-write statement, never on reads.
- **Left ON, deliberately.** PROTOCOL.md says writers SHOULD produce one, delta-spark writes one by default
  and delta-kernel-rs's documented post-commit pattern writes one — so turning it off would make us the odd
  writer on a shared table, which is the exact condition the feature exists to end (a table we and Spark
  write in turn had checksums only for Spark's versions, so a divergence introduced across OURS was
  invisible). `WriteVersionChecksums = false` is one init-only property away if a remote-write measurement
  ever argues for it.

### ⚠⚠ AND IT EXPOSED A COERCION IN **OUR** CHECKPOINTS — a fourth entry in the silent-corruption ledger

`CheckpointWriter` coerced four optional fields when building the checkpoint parquet — `m.Name ?? ""`,
`m.Description ?? ""`, `m.CreatedTime ?? 0`, `t.LastUpdated ?? 0` — so **the same table read back
differently depending on whether a reader used the log or the checkpoint**: `name: null` from one,
`name: ""` from the other. Nothing could see it, because nothing compared the two.

**A version checksum IS that comparison**, and delta-spark's `computedState` fails the WHOLE READ when they
differ — `DELTA_STATE_RECOVER_ERROR`, *"Did you manually delete files in the _delta_log directory?"*, which
names nothing that is actually wrong — and upstream saw it surface as a **600 s hang** rather than a fast
failure.

- **OUR EXPOSURE IS REAL AND IT IS TRANSITIONAL. Established by reading the file, not by reasoning:** a
  `.crc` we now write records `"metadata"` with **no `name` and no `description` key at all** — measured
  verbatim — because we never set either. `createdTime` IS present, so the divergence is bounded to those
  two of the four coerced fields. So a table carrying a PRE-bump checkpoint (which coerced them to
  `""`) and a POST-bump checksum is exactly the disagreeing pair. The coercion is fixed, so every checkpoint
  written from here on is correct, and the window closes at each table's next checkpoint — default interval
  10 commits.
- **The general lesson is upstream's and worth keeping: a second independent copy of the same state is what
  finds a round-trip coercion, so expect a new summary file to expose old ones.** Three of the four earlier
  entries in our parquet-corruption ledger were found the same way — by something else reading the bytes.

### ⚠⚠ `ARROW:schema` IS NOW WRITTEN INTO EVERY EW-WRITTEN FILE, CHECKPOINTS INCLUDED

`56ad9d7` adds `ParquetWriteOptions.WriteArrowSchema`, **default true**, recording the Arrow schema in the
footer under `ARROW:schema` — the convention PyArrow and Polars use, and what lets a
`timestamp[us, tz=America/New_York]` or a `timestamp[s]` survive a round trip at all. MEASURED present in
both an EW-written data file and the `.checkpoint.parquet`.

**⚠ MEASURED, and the size number is the one worth carrying: it is a FIXED PER-FILE cost, so it is noise on
a large file and material on a small one.** On a two-column table the entry is **480 bytes in a 949-byte
data file — half of it** — and **4568 bytes on the checkpoint**, where it is the ONLY footer key. EW writes
ONE PARQUET FILE PER INPUT BATCH, so a table built from single-row `INSERT … VALUES` statements is exactly
the shape that pays it repeatedly; the cost scales with COLUMN COUNT, not row count. ⚠ DuckDB's own parquet
reader reads both the checkpoint and the data files unchanged (13 actions, 2010 rows), so the addition is
benign for the reader we ship with — which is evidence about DuckDB and says nothing about SQL Server.

**⚠ Checkpoints are written by EW ON EVERY ENGINE, `native_write` included** — so this is not scoped to the
codec provider, and CHECKPOINT CONTENT IS WHERE OUR SQL-SERVER INTEROP HAS BROKEN BEFORE (the 0-byte snappy
payload for an all-null chunk broke *every* SQL Server read that crossed an EW checkpoint). The gate is
`verify_mssql_s3_polybase` in the service tier, which is why this bump is not believable on the hermetic
tier alone.

### The five delta commits, and which of them reach us

- **`95aa633` — OPTIMIZE, the seven metadata-only schema changes, `SetClusteringColumnsAsync`,
  `SetDomainMetadataAsync` and `RemoveDomainMetadataAsync` now commit through `LogCommitter` and REBASE.**
  Each used to compute `snapshot.Version + 1`, make ONE attempt and propagate the collision — so a single
  concurrent append failed an ALTER TABLE, or threw away an OPTIMIZE that had already rewritten its whole
  candidate set. **We call two of the five** (`SetClusteringColumnsAsync` from `SET SORTED BY`,
  `CompactAsync` from OPTIMIZE), and neither of our call sites is a retry loop — they translate a conflict
  into `ConcurrentModification("SET SORTED BY")` or let it propagate — so the win is that those catches now
  fire far less often. **Nothing of ours double-retries**: our two OCC loops (`FlushDeferredFilesAsync`,
  `DeltaGlobalTableFunction.WriteAsync`) wrap neither call.
- **`ConflictType.DomainMetadataChanged` is NEW, and its row-tracking EXEMPTION is load-bearing FOR US.**
  Every commit that adds files to a row-tracking table advances `delta.rowTracking`, and our default table
  has row tracking ON — measured on BOTH the codec and the NATIVE provider, whose v0 protocols are byte-for-
  byte identical, and the `.crc` above carries
  `{"domain":"delta.rowTracking","configuration":"{\"rowIdHighWaterMark\":2009}"}`. Without the exemption
  two ordinary concurrent appends to one of our tables would conflict on a domain neither writer named.
  Upstream included it, matching delta-spark's `checkIfDomainMetadataConflict`; if it ever regresses the
  symptom is spurious conflicts on plain concurrent INSERTs.
- **`7376d96` — the `domainMetadata` writer feature is now declared by the commit that writes a domain.**
  ⚠ Its stated cost — *"the FIRST domain written to a table is now a protocol change too, so two writers
  racing to it no longer both land"* — **does not reach us**: our default create already declares
  `domainMetadata` in `writerFeatures` at v0 (measured), so there is no first-domain upgrade to race. Nor
  does the "fourth site" it fixes (a host staging a `domainMetadata` through `StageActions`): our one
  `StageActions` call stages **only** `protocol` and `metaData`.
- **`515c8ce` — checksum VALIDATION, and it cannot regress a read**: nothing is served out of a checksum,
  nothing is on by default, and nothing throws. A disagreement reports; it does not decide.
- **`455f4e4`** — `ConflictChecker` stops returning shared mutable empty collections. Hygiene.

### The parquet and expressions changes, sorted by whether they can reach us

- **⚠ `a684678` — PRUNING ACTED ON LOSSY COMPARISONS, so a row group holding a match could be SKIPPED.**
  `StatisticsEvaluator.SafeCompare` caught values that could not be compared but not values that compared
  LOSSILY, and a lossy widening does not throw — it returns a confident answer about the ROUNDED values.
  Measured upstream on `9007199254740993` (2^53+1): `b > 9007199254740992.0` ⇒ `AlwaysFalse`, row group
  skipped, **row lost with no error anywhere**. **It reaches us**: `DeltaFilePruner` calls
  `StatisticsEvaluator.Evaluate`. Reachability is narrow rather than nil — DuckDB normally casts a literal
  to the column's type at bind, so the exposed shape is an integer or decimal column against a
  floating-point constant that survives that — but the direction is the dangerous one, and this is a FIX we
  inherit rather than a risk we take on.
- **`657930d` — a TIMESTAMP annotation on a non-INT64 physical type read as plausible-looking wrong dates**,
  and the deprecated `min`/`max` were emitted for FLBA columns compared unsigned-lexicographically. Both are
  latent until an Arrow timestamp can map to FLBA(12); they matter for FOREIGN files, the interop direction.
- **`1f271f5`** nested leaves filtered by the first leaf's levels; **`89fccee`** INT96 read as a timestamp;
  **`d2912af`** a zero-row table keeps its columns; **`7c37306`** fixed-size lists are now WRITTEN (they
  were refused outright) as ordinary three-level lists — a capability GAIN, and no suite of ours pinned the
  refusal (checked); **`6d6ad44`** an adjusted timestamp's zone is named `UTC` rather than `+00:00`, a
  read-path SPELLING change that no suite pins (checked).
- **`037c0e4` does NOT reach us** — it needs `ByteArrayOutputKind.ViewType`, and we ask for view columns
  nowhere.
- **THE EIGHT ALP COMMITS DO NOT REACH US, for the reason the last bump recorded about FSST**: it is opt-in
  via `ByteArrayEncoding`, and we set no `ByteArrayEncoding` at all (grepped). ⚠ **Still do not enable ALP
  or FSST** — both are unratified proposals contesting encoding slot 10, so enabling either makes our
  parquet unreadable by Spark/DuckDB/PyArrow. Two of the eight (`d81983f`, `78bbcb0`) are *"ALP wrote pages
  larger than PLAIN"*, a good reminder that the encoding is still settling.
- **THE FOUR CLOUD-BACKEND COMMITS DO NOT REACH US EITHER, and one grep established that rather than a
  guess**: `Fabricator.Delta` project-references `EngineeredWood.DeltaLake.Table` and nothing else, so EW's
  own `S3TableFileSystem` / `GcsTableFileSystem` / Azure backends are not in our closure — we use our own
  `S3CommitFileSystem` and `AdlsGen2TableFileSystem`. ⚠ Note what we therefore never inherited:
  `S3TableFileSystem.ListAsync` threw `EntryPointNotFoundException` on **net472**, every time, so no .NET
  Framework host could list an S3 table at all — and our Bridge is `net10.0;net8.0`.

### ⚠⚠ EW Table.Tests: `922/922` BECAME `841 passed / 113 SKIPPED`, AND THAT IS AN HONESTY FIX, NOT A REGRESSION

`8fc2d66` and `aa90d86` reclassify tiers that cannot run in this environment from **Passed** to **Skipped**.
The suite GREW (922 → 954 total); what fell is the number reported as passing.

**Verified rather than assumed, because "81 fewer passing on a bump" is exactly the shape a real regression
takes**: all **113** skips are under `EngineeredWood.DeltaLake.Table.Tests.Interop.*` — the delta-spark /
delta-rs tier, which needs pyspark installed — counted with
`grep -c "^  Skipped EngineeredWood.DeltaLake.Table.Tests.Interop\."`, which returns exactly 113.
**0 failed, on all three TFMs** (net10.0, net8.0, net472).

⚠ The uncomfortable corollary: **the previous bump's "922/922 × 3 TFMs" was partly a vacuous pass** — those
interop tests were reported green while never executing. Upstream fixing that is this file's own
methodology arriving from the other direction.


### Gates

| gate | result |
|---|---|
| compile cost | **0 errors**, 8 warnings, all pre-existing and none EW-shaped |
| EW `DeltaLake.Tests` (log / conflict / checksum — where the five delta commits land) | **575 / 575, 0 skipped, × {net10.0, net8.0, net472}** |
| EW `DeltaLake.Table.Tests` | **841 passed / 0 failed / 113 skipped × 3 TFMs** — see above for why the skips are honest |
| codec-engine smoke (5000 rows, nullable string + double, UPDATE + DELETE) | correct — 4992 rows, 10 updated |
| fabricator hermetic | **74 / 74 — 8003 ALL GREEN**, IDENTICAL to the previous pin |
| fabricator service | **54 / 54 — 2992 ALL GREEN**, IDENTICAL to the previous pin |

**`DeltaLake.Tests` is the load-bearing one here and `Table.Tests` is not**, which is the opposite of the
last bump: this bump's delta work is in the log layer, and that suite has **zero skips**, so its 575 is a
real pass rather than a partly-reclassified one.

**Identical fabricator counts are the behaviour-neutrality claim** — the same signal the bump checklist
asks for. What they do NOT cover is stated rather than implied: no suite writes a table large enough for a
checkpoint to auto-split, no suite reads one of our checkpoints from delta-spark, and nothing in either tier
can observe the extra `.crc` request's cost on a remote root. The checkpoint-coercion window is therefore
REASONED from the file contents, not measured end to end against Spark.


### ⚠⚠ LIVE FABRIC VALIDATION (2026-08-25, user-directed) — and it is the gate the tiers cannot be

Neither CI tier writes to OneLake or is read by a foreign engine, so the two things this bump changes about
what we WRITE — a `.crc` per commit and `ARROW:schema` in every file including checkpoints — were untested
by everything above. Run against the live tenant:

| leg | result |
|---|---|
| dbt `lakehouse` target, single 200k-row CTAS to OneLake Delta | **PASS**, 5.86 s |
| dbt `lakehouse` target, `load_a…d` at `--threads 4` (4 × 200k concurrent CTAS, and a re-run so it also takes the table-swap RENAME path) | **PASS=4/4**, 13.1 s |
| `.crc` really lands on a remote root | **yes** — globbed on OneLake, one per version |
| **Fabric's OWN SQL analytics endpoint reading those four tables** | **800,000 rows**, and `sum(doubled)` = 39,999,800,000 — the exact closed-form answer |
| **Fabric's own engine reading a table THROUGH a checkpoint written by the new EW** | **59 rows / sum 30810, exact** |

**⚠⚠ THE CHECKPOINT LEG IS THE ONE THAT MATTERS, because it is the shape that has broken before.** A
checkpoint carries `ARROW:schema` now (4568 bytes of it), and the last time checkpoint CONTENT changed under
us — EW's 0-byte snappy payload for an all-null column chunk — **every SQL Server read that crossed a
checkpoint failed**. So a table was driven past the interval on OneLake (v0…v10, checkpoint present, `.crc`
at every version) and read back by Fabric. It reads.

**⚠⚠ AND THE FIRST ANSWER WAS WRONG IN A WAY THAT LOOKS EXACTLY LIKE CORRUPTION — 55 rows / 18720 against a
truth of 59 / 30810.** That is the Lakehouse SQL endpoint's asynchronous metadata sync, i.e. a
stale-but-CONSISTENT snapshot at v5, and it **converged to the exact truth after 45 s**. Reported at the
first reading it would have been a false alarm about a data-integrity bug; taken as "probably lag" without
waiting it would have been an unearned pass. **Poll to convergence and say which reading you took** — the
numbers are in the table above because both were measured.

### ⚠ The Fabric WAREHOUSE half failed — PRE-EXISTING, not EW’s, and FIXED separately the same day

`dbt run --target fabric` dies before building any model:

```
IO Error: Fabricator: table_schema failed: 15871:  'managed_delta_table_forks' is not supported.
```

**Split by hand, and the split is the evidence:** ATTACH succeeds; `fabricator_query` against the warehouse
answers (`SELECT COUNT(*) FROM sys.tables` ⇒ 52); a TARGETED read `w.dbo.load_a` returns **200,000**; only
`duckdb_tables()` — full catalog ENUMERATION — fails. dbt introspects before it builds, so it never reaches
a model.

**Three independent grounds that this is not the bump**, none of which is "it looks unrelated":
1. **The record**: CLAUDE.md has carried this exact error string since **2026-08-09**, sixteen days and two
   EW pins earlier, with its own note that it "deserves its own pass".
2. **The path**: it fails in `table_schema` on a **SqlServer** catalog over TDS. `managed_delta_table_forks`
   is a Fabric-internal object and 15871 is the SERVER refusing a query — nothing engineered-wood does can
   change which T-SQL the SQL Server provider sends.
3. **The control, which was running at the time**: the service tier does full catalog enumeration against
   box SQL Server in dozens of suites and came back **54/54 — 2992**. Same code, same call, different server.

**✅ AND IT WAS THEN CHASED AND FIXED THE SAME DAY, IN ITS OWN COMMIT — the cause was OURS, not Fabric's.**
`TablesSql` had no schema predicate while `SchemasSql` one line above it had one, so the `sys` schema's
seven Fabric-internal views were enumerated and one of them cannot be described. `dbt run --target fabric
--threads 4` is now **PASS=4/4 in 49 s**, which it has never been. Full record: CLAUDE.md §"CATALOG
DISCOVERY ENUMERATED SCHEMAS IT HAD ALREADY EXCLUDED". ⚠ It is deliberately NOT part of this bump — it is a
SqlServer-provider defect that the bump's Fabric validation merely walked into, and mixing it in would make
the pin's behaviour-neutrality claim untestable.

## THE 2026-08-20 BUMP — `2c51cd7 → 3a31d9e`, twelve commits, ALL PARQUET, still zero patches

fast-forward, not a merge). ⚠ TWO of them are SILENT WRITE CORRUPTIONS on paths we use, and one can
already be in written data.** `git ls-tree HEAD engineered-wood` remains the authority for the pin; this
prose is not.
- **⚠⚠ `69ed857` — A NULLABLE COLUMN AUTO-SPLIT ACROSS ROW GROUPS TOOK ITS VALIDITY UNSHIFTED. The bytes
  on disk were wrong (PyArrow and ParquetSharp read back the same wrong answer), values SHIFTED rather
  than merely going null, and it bit from the first row-group boundary onward.** Cause: `CopyArray` chose
  its bitmap branch on `data.NullCount`, and a SLICE whose parent had nulls carries an UNKNOWN (negative)
  count — so neither `> 0` nor `== 0` held and the fallthrough handed back the ORIGINAL bitmap.
  - **OUR EXPOSURE, established rather than assumed — DATA FILES ARE SAFE, CHECKPOINTS ARE NOT.** EW's
    `WriteDataFilesAsync` writes **one parquet file per input BATCH** and our batches are ≤122880 rows
    (`FABRICATOR_HOST_QUERY_BATCH_ROWS`; ~2048 unaccumulated), so a data file never reaches the 1,000,000
    `RowGroupMaxRows` default and never auto-splits. **`CheckpointWriter` is the opposite shape**: it
    builds ONE batch for the whole snapshot (`BuildCheckpointBatch`) and hands it to
    `ParquetFileWriter.WriteRowGroupAsync`, which auto-splits — and checkpoint columns are heavily
    nullable by construction (a row is an `add` OR a `remove`, so the other struct is null). ⇒ **any
    checkpoint of a table with >1M actions written on the CODEC engine was corrupt**, and a corrupt
    checkpoint is read by every engine.
  - ⚠ We set `RowGroupMaxRows` in exactly ONE place — `DeltaGlobalTableFunction.cs:511`, 122880 — so
    EVERYTHING else, checkpoints included, ran at EW's 1M default.
  - Same class as the two EW parquet bugs we found ourselves (the narrow-int physical-width corruption;
    the 0-byte snappy payload for an all-null chunk that broke SQL Server reads THROUGH a checkpoint).
    Three now. **EW's parquet writer is where our silent-corruption history lives** — treat a parquet
    release note as a data-integrity question, not a dependency bump.
- **⚠ `cbd0d0f` — FLOAT/DOUBLE DICTIONARY KEYED ON VALUE, NOT BITS, so a column holding both `+0.0` and
  `-0.0` lost the sign of whichever came second.** Bytes on disk again. `IEquatable<double>.Equals(-0.0,
  0.0)` is TRUE, which is LOOSER than "the encoded bytes match" — the only equality a dictionary entry may
  use. Reaches us through `DictionaryEncoder.TryEncodeFixed` on the codec write path. (Its
  `BufferedParquetWriter` half does NOT: **nothing in EW or our tree references that class**, which also
  makes `3a31d9e`'s dictionary-statistics fix irrelevant to us.)
- **Read-path hardening, all "refuse instead of corrupt":** `83c96ca` a nested column whose levels
  disagree used to hand back a `ListArray` with offsets PAST its child (`[0,1,3]` over two values) as an
  ordinary array; `8491ba7` four silent integer overflows on an oversized BYTE_ARRAY chunk;
  `147cd34` a MAP with a key and no value child. These matter for FOREIGN files — the interop direction.
- **`2cf59fe` — `ParquetWriteOptions.WriteStatistics` (+ a `ColumnWriteStatistics` per-column override and
  a `GetWriteStatistics` resolver), the same global-plus-map-plus-resolver shape as `ColumnCodecs` /
  `BloomFilterColumns`.** Not surfaced by us. ⚠ If it ever is, it inherits the bug recorded for
  `parquet_bloom_filter_columns`: EW matches those per-column maps against the PARQUET path, which on a
  column-mapped table (the DEFAULT) is the PHYSICAL name, so a logical-name list silently matches nothing.
- **FSST (5 commits: `5b16915`, `b8a2d48`, `60d16ba`, `8946e76`, `452ebcb`) — NO interop risk for us,
  because it is opt-in and we never opt in.** `[Experimental("EWPARQUET0003")]`, selected by
  `ByteArrayEncoding.Fsst`; grep confirms we set no `ByteArrayEncoding` at all. ⚠ **Do NOT enable it, nor
  ALP:** both are unratified proposals claiming encoding slot 10, EW gives ALP 10 and FSST **11**, and its
  own commit says files "will not interoperate with an implementation that settles on 10 until the spec
  picks a winner". Enabling either makes our parquet unreadable by Spark/DuckDB/PyArrow.
- **Gates: the compile cost was ZERO** (no EW API we call changed — the Bridge built with no new errors);
  **EW Table.Tests 922/922 × {net10.0, net8.0, net472}** (868 at the previous pin); the new fixes' own
  tests **114/114**; codec-engine smoke (5000 rows with a nullable string + a double, UPDATE + DELETE)
  correct; and our hermetic tier at its floor.
  - ⚠ **EW `Parquet.Tests` reports 119 FAILURES and every one is the uninitialised `parquet-testing`
    corpus** (`DirectoryNotFoundException: Could not find parquet-testing/data/`), which we deliberately do
    not init (~½ GB). 818 pass. Verified by reading the failure reason rather than assuming, because "119
    failed" on a parquet bump is exactly the shape a real regression would take.

## THE 2026-08-12 PIN ONTO UPSTREAM — the fork branch is GONE, the submodule points at clast-project

The 2026-08-11 bump cut `fabricator-patches-v3` off `upstream/main` carrying ONE patch. That patch is now
upstream (#137), so the set is empty **again**, and this time there was nothing left to put on a branch:
the submodule `url` moved from the `cmettler` fork to **`https://github.com/clast-project/engineered-wood`**
with `branch = main`, pin **`9d204d7`**. This is the branch model's stated goal in its final form — not
"a small patch set on top of upstream" but *upstream*.

⚠ **Getting back is one command, and `.gitmodules` records it**: `git remote add fork …`, carry the patch on
a FRESH `fabricator-patches-v<n>` off `upstream/main`, push it, and point `url`+`branch` at the fork for as
long as the set is non-empty. A pin nobody can fetch breaks every clone, and release tags pin EW shas forever.

### 1. The patch is subsumed — established by CONTENT, at six surface points

`upstream/main` = `9d204d7`, **14 commits** past `154f800`. Ours was `6dec2b4`, +37/−13 in `DeltaTable.cs`,
landed as **#137 (`d382aa1`)** — authored by us, merged by upstream. Verified against
`git show upstream/main:src/EngineeredWood.DeltaLake.Table/DeltaTable.cs` rather than against the PR state:

| our hunk | upstream |
|---|---|
| `WriteAsync(…, bool? isBlindAppend = null)` (public, batches) | :4810, forwarded :4812 |
| `WriteCoreAsync(…, bool? isBlindAppend = null)` | :4849, forwarded :4873 |
| `CommitWriteAsync(…, bool? isBlindAppend = null)` | :5279 |
| the `isBlindAppend: true` hardcode replaced by the parameter | :5320 |
| the overwrite branch KEEPS its hardcoded `false` | :5329 |
| the `IEnumerable` overload threads it | :7967, :7975 |

**Upstream extended it TWICE, and the first extension fixes a corruption our own patch made reachable.**
- **#143 (`bafc38e`)** — `rebaseSafe: isBlindAppend != false` (:5319). Ours passed `rebaseSafe: true`
  unconditionally, so `CommitOccAsync` would rebase a collision and re-commit the staged actions verbatim —
  *"valid precisely because nothing the commit read or removed was touched"*, which is exactly what a caller
  passing `false` has just denied. For `INSERT INTO t SELECT max(id)+1 FROM t`: scan, compute, declare false,
  a concurrent append lands, no conflict against `ReadSet.Blind`, rebase, commit a row derived from the OLD
  max. No error, wrong row. Upstream's words: *"worse than the bug #137 fixes, which only misled other
  engines — this one corrupts our own table."*
- **#144 (`a69870b`)** — `InferBlindAppend` now reads a `cdc` action as POSITIVE evidence of a read. Every
  other clause it had reads an ABSENCE, so *"nothing here says it read"* had become *"it did not read"*. It
  fires on the one shape that emits `add` + `cdc` and no `remove`: an insert-only MERGE on a CDF table,
  measured against delta-rs 1.6.2. Affects only commits that declare NOTHING, so not ours — but it is the
  fallback we rely on when READING another engine's log.

### 2. The compile cost was ZERO — and that is precisely when a bump looks finished and is not

14 commits, `dotnet build dotnet/Fabricator.Bridge -c Release`: **0 errors, 8 warnings — the same 4
pre-existing ones × 2 TFMs**, no new. The 2026-08-11 bump cost one new `ITableFileSystem` member; this one
cost nothing. Per that bump's own lesson the tier was run anyway, and §4 is what it was worth.

### 3. What the other 13 commits are

- **Five are the Spark expression work continuing** (#129/#130/#132/#134/#141, plus #135 docs) under
  `EngineeredWood.Expressions/`. We consume only `Expressions.Predicate`. No impact.
- **Four are CONSTRAINT ENFORCEMENT** — #136 evaluates CHECK constraints and column invariants, #138
  computes generated columns, #139 re-validates an UPDATE's post-image, #140 lets a host commit a
  constrained table by declaring `constraintsEnforcedByCaller`. Before these, EW refused every write to a
  table that had one. **See §6 — this needed measuring, and the two things I wrote before measuring were
  both wrong.**
- **One is #145**, a docs fix (net472 is Windows-only to RUN, not to build).

### 4. WHAT THE BUMP EXPOSED IN OUR CODE: we were throwing away the signal #143 added

⚠ **`FlushDeferredFilesAsync` and `DeltaGlobalTableFunction.WriteAsync` both caught EVERY
`DeltaConflictException` and replayed.** #143 makes a declared-`false` append surface as
`RebaseUnsafe` / `ConflictRecovery.Replan` — *"rebuild these actions, do not re-commit them"* — and both
loops swallowed it, reopened at latest, and re-committed **the same already-written data files**. Nothing in
either loop can recompute a row; the rows were computed by DuckDB before the call. So the corruption #143
closed one layer down was reopened one layer up, for `BEGIN; INSERT INTO t SELECT max(id)+1 FROM t; COMMIT;`.

- **NOT introduced by the bump — pre-existing, and invisible before it.** EW used to rebase internally and
  commit the same stale rows with no signal at all. What the bump adds is the exception; what we added is
  listening to it.
- Fix: `when (attempt < maxAttempts && isBlindAppend != false)` on both catches.
- ⚠ **Null still retries, deliberately.** It means the caller said NOTHING — autocommit records no reads —
  not that it read. Same permissive reading of absence as the flag itself.
- ⚠ **It costs the reopen that clears a concurrent `metaData` conflict** (§4b.1) for this one shape. Accepted:
  reopening and replaying a read-dependent append is wrong for a metadata conflict too, so the alternative
  was a silent wrong answer rather than a loud one.
- ⚠ **The read set is PER TABLE, not per transaction** (`_byTxn[txn][tablePath]`, *"the pushed predicate of
  every in-transaction scan of THIS table"*), so reading an unrelated table does NOT disable this append's
  retry. It IS over-broad in the conservative direction within one table — `BEGIN; SELECT * FROM t;
  INSERT INTO t VALUES (1); COMMIT;` declares false and loses the retry although the VALUES rows depend on
  nothing. That over-application is Delta's own: `isBlindAppend` is defined on the TRANSACTION
  (`readPredicates.isEmpty && readFiles.isEmpty`), so matching the spec here costs a spurious conflict and
  narrowing it would cost a wrong row.
- ⚠ **REASONED, NOT MEASURED.** sqllogictest drives connections sequentially, so no suite can produce the
  concurrent commit, and the window is microseconds — a multi-process rig would need many trials. What IS
  gated is that it changes nothing without contention. To measure it later: `scratchpad/s3_race.sh`'s shape
  against MinIO with a NAMED secret (a local Windows root is not multi-writer safe, §8.5), one writer running
  the anti-join insert inside BEGIN/COMMIT.

**Two comments went stale in the same place, and both justified a live line with a dead mechanism.** Both
said EW *"claims `true` on our behalf unless told otherwise"* — the #125 hardcode our own #137 deleted. The
line is still right and the reason is now #143's, so both were rewritten rather than removed: a comment that
explains a line by a mechanism that no longer exists is how a correct line gets deleted later.

### 5. Gates

Run in TWO passes on purpose, so the bump and the fix are separately attributable — the first pass ran
against the managed dir published BEFORE §4's edits:

| pass | what it isolates | result |
|---|---|---|
| bump only (`9d204d7`, no retry guard) | 14 upstream commits are behaviour-preserving | hermetic **69/69 — 6993** |
| bump + retry guard | the guard is inert without contention | hermetic **69/69 — 6993** |

Both **byte-identical to the pre-bump tier**, which is the whole claim. `verify_delta_catalog_transactions`
holds at **1040 per leg** — §42's declaration pins (v2 `true`, v3 `false`, autocommit absent) pass against
upstream's re-cut, which is the content check §1 asks for expressed as a test rather than as a diff.

### 6. `SupportsExternalDataFileCommit` — what the constraint commits actually changed for us

I wrote this up twice before measuring it and was wrong both times: first *"nothing changes for us"* (the
`constraintsEnforcedByCaller` opt-in defaults to false, so our commit paths get the refusal they got
before), then *"a capability gain worth revisiting"*. The truth is narrower than the second and much larger
than the first. **Measured on a table declaring `delta.constraints.pos = 'id > 0'`, on BOTH table shapes
(deletion vectors on — the default — and `deletion_vectors false, column_mapping 'none'`), identical
results:**

| statement | result |
|---|---|
| `INSERT` satisfying | **works** |
| `INSERT` violating | refused BY EVALUATION — *"CHECK constraint 'delta.constraints.pos' (id > 0) is violated by a row being written. No data was committed."* |
| `UPDATE` | **REFUSED**, even when the post-image satisfies the constraint — *"…this write path cannot evaluate it against the rows; write rejected."* |
| `DELETE` | **REFUSED** likewise, though a delete has no post-image to check at all |
| `CREATE OR REPLACE` | works, and **copies the declaration forward** |

⇒ **a constrained Delta table is INSERT-ONLY through fabricator.** Before the bump it was fully unwritable
(`HonorWriterFeatures` threw for any `delta.constraints.*` key), so this is a real gain — just not the one
"constraint enforcement landed" suggests.

**The mechanism is the property, and it is a fallback gate rather than a check of ours.** #140 found
`SupportsExternalDataFileCommit` reporting `true` for a constrained table while the commit refused — sending
a caller off to write files it could not then commit, the orphan its own docs promise to prevent. It is now
`false` there. We read it in FIVE places, all fallback gates, so an INSERT is steered off the streaming
external-commit path onto engineered-wood's `WriteAsync`, where the rows exist to be checked. Our
UPDATE/DELETE are COMPOSED from file-level staging APIs (`StageDataFilesAsync` / `CommitDataFilesAsync`)
which are handed FINISHED FILES, so engineered-wood refuses them rather than commit unvalidated.

⚠ **THE `created_by` PROBE DOES NOT DISCRIMINATE — I ran it and nearly recorded its answer.** Comparing a
constrained table's data files against an unconstrained twin's, both report `DuckDB`: under `native_write`
BOTH paths hand the file writing to DuckDB's COPY, and only the COMMIT differs. The discriminator is the
Debug log — `delta stream-write … deferred 1 file(s) … to the transaction commit` (external commit) versus
`delta write … mode=Append rows=1 batches=1 writer=native-duckdb` (`WriteAsync`) — captured on one catalog
with an unconstrained control taking identical statements. **The file WRITER is not the COMMIT PATH.**

#### 6a. It was a ONE-WAY DOOR, and that is the part that had to be fixed

`fabricator_delta_set_tblproperties` commits through `CommitDataFilesAsync` with an **EMPTY file list** plus
a `metaData` extra action. engineered-wood applies its constraint refusal to the CALL rather than to the
rows, so a constrained table rejected **every property edit — including the one that removes the
constraint**. MEASURED: the unset failed with *"this write path cannot evaluate it against the rows"*, and
the only escape from our side was DROP + re-create, since a `CREATE OR REPLACE` copies the declaration
forward (also measured).

Fixed by passing `constraintsEnforcedByCaller: true` on the **two metadata-only commits** (`SET
TBLPROPERTIES` and the partitioned `SET`/`RESET SORTED BY`), where the claim is **VACUOUSLY TRUE**: the file
list is `Array.Empty`, so no rows are written and nothing can violate anything.

⚠ **Legitimate ONLY while the file list is empty.** On a call that writes files this would be a claim we
cannot support, and a wrong one poisons the table for every later reader — engineered-wood spells the
parameter as an assertion for exactly that reason. The two sites are the only `CommitDataFilesAsync` calls
in the Bridge passing `Array.Empty<WrittenDataFile>()`; that is a checkable property, not a convention.

#### 6b. Gate and controls

`verify_delta_tblproperties` §8, **102 → 132**, on the DEFAULT table shape (a constrained-table gate on a
non-default shape would be testing the wrong user).

- **The unconstrained twin is the load-bearing control**: an identical table taking identical statements.
  Without it every refusal would pass equally if negative ids had stopped being writable, or if UPDATE and
  DELETE had broken on this provider altogether.
- **The violating-INSERT assertion is the fix's positive control**, which is why it sits BEFORE the unset:
  the property is declared through the very call that now asserts enforcement, so a leak of the vacuous
  assertion into the row-writing paths would show up there as an accepted violating row.
- **Mutation-tested**: reverting `constraintsEnforcedByCaller` to `false` survives **124 assertions** and
  dies at exactly the unset.
- ⚠ The property assertion is FILTERED to the constraint key — the default attach declares deletion-vector,
  row-tracking and column-mapping properties beside it, and a first version asserting the whole list failed
  for that reason alone.

#### 6c. Two upstream observations, both from one root

The refusal keys on the CALL rather than on whether rows exist. So:

1. **A commit writing ZERO data files cannot violate a row constraint.** Ours is now papered over by an
   honest assertion, but every host that edits table properties this way hits the same wall, and the
   consequence — an unremovable constraint — is severe out of proportion to the cause.
2. **A DELETE produces no post-image either.** Neither the deletion-vector form (which writes no rows at
   all) nor the copy-on-write form (whose survivors were already in the table) can introduce a violating
   row.

The UPDATE refusal is right in general. But our composed path HOLDS the post-image batches before it writes
files, so a public way to evaluate a table's constraints against batches — engineered-wood has
`DeltaConstraintEnforcer`, `internal` — would let us assert honestly instead of being refused. That is the
shape of a self-contained offer: it needs nothing of ours, and it is what the seam already does one layer up.

### 7. The 2026-08-13 follow-on — `9d204d7 → 2c51cd7`, two commits

Pulled the day after the pin. Compile cost ZERO again (0 errors, the same 8 pre-existing warnings), and the
patch set is still empty — `git diff upstream/main HEAD -- src/` is silent, and HEAD *is* `upstream/main`.

#### 7a. #146 (`b00bde5`) closes a divergence THIS FILE'S OWNER RECORDED AND NEVER CHASED

CLAUDE.md carried it as a loose end beside the isBlindAppend work:

> Second, smaller divergence: Delta's WriteSerializable branch is guarded by
> `!currentTransactionInfo.metadataChanged` … EW's `examineAdds = isolation == Serializable ||
> !concurrentIsBlindAppend` has no such guard. Not investigated; note it before offering the reading half
> upstream as "Delta-equivalent".

Upstream implemented exactly that third term. Delta's gate:

```scala
case WriteSerializable if !currentTransactionInfo.metadataChanged => winningCommitSummary.changedDataAddedFiles
case Serializable | WriteSerializable => winningCommitSummary.changedDataAddedFiles ++ blindAppendAddedFiles
```

⚠ **IT BITES US, because the catalog default is `write_serializable` again** (reversed 2026-08-11). A
transaction of OURS carrying a `metaData` action — a buffered ALTER, an identity append fusing its
high-water mark, `set_tblproperties`/`SET SORTED BY`, a CREATE — now conflicts with a concurrent blind
append where it used to commute. Safe direction and Delta parity, so this is a correctness gain, not a
regression to work around.

⚠ **Invisible to every suite**, for the reason that keeps recurring here: sqllogictest drives connections
sequentially, so no gate can produce the concurrent commit. Both tiers being byte-identical is evidence the
change is inert WITHOUT contention, and evidence of nothing else.

⚠ **METADATA only, NOT protocol** — upstream checked against the `v4.0.0` tag rather than assuming. Delta's
`metadataChanged` is `newMetadata.nonEmpty`, assigned by a loop whose only case is `case m: Metadata`, and no
separate protocol term feeds the gate. Issue #126 had proposed deriving it from "a MetadataAction or
ProtocolAction", which would have been STRICTER than Delta — a transaction merely enabling a table feature
would start conflicting with concurrent appends. Worth keeping: erring strict is still erring.

⚠ **Derived from the actions, not declared — the OPPOSITE of `isBlindAppend`, and the distinction is the
reusable part.** Whether a commit carries a `Metadata` action is fully visible in what is about to be
written, so the library can and should derive it. Blind-append is a property of the transaction's READS,
which the actions do not record, so that one must be told. Two adjacent terms of one gate, with opposite
answers to "may the library work this out itself?".

`ConflictChecker.CheckAsync` swapped `ISet<string> plannedRemovePaths` for the full
`IReadOnlyList<DeltaAction> currentActions` (removes are now read off the actions, post-rebase). No compile
impact here — we call `CommitDataFilesAsync` / `WriteAsync` / `DeltaTransaction.CommitAsync`, never the
checker.

#### 7b. #147 ships XML documentation, and 1.1 MB of it lands in OUR payload

Six `EngineeredWood.*.xml` files now appear in the published managed directory, which is what the
single-file distribution artifact packs. Beside the 768 KB of `.pdb` already there that is ~1.6% of a 118 MB
self-contained payload.

FLAGGED, NOT FIXED. `<AllowedReferenceRelatedFileExtensions>none</AllowedReferenceRelatedFileExtensions>`
in `Fabricator.Bridge.csproj` drops reference-related `.xml` and `.pdb` in one line, but it changes what
ships, and a packaging change does not belong in a dependency bump — the same rule this journal applies to
behaviour changes. Do it as its own commit, against the distribution smoke tests.

#### 7c. Gates

Hermetic **69/69 — 7023** and service **50/50 — 2028**, both byte-identical to the run against `9d204d7`.

---

## Appendix — the `CLAUDE.md` EW subsections, moved verbatim (2026-08-23)

> These four subsections each declared themselves HISTORY, superseded by the "we now run on
> ORIGINAL upstream engineered-wood, zero patches" box that stays in `CLAUDE.md`. They are the
> per-bump record — the retired `fabricator-patches-v3` set, the clast-master re-pin, and the
> 2026-08-01 / 2026-08-02 bumps — kept in full because the standing rules distilled from them
> (run the surface audit FIRST; a compiling Bridge is not a migrated one; a fix whose
> justification names a fallback must verify the fallback exists) were each paid for once.

### ⚠ THE PATCH SET RETIRED — 2026-08-11, branch `fabricator-patches-v3` off `upstream/main` (`154f800`). HISTORY — superseded by the box above.

**Every one of the seven patches described below is UPSTREAM.** The bump was therefore not a merge but a
`git checkout -b fabricator-patches-v3 upstream/main` — the branch model's stated goal, reached. Full record
(commit-by-commit, with the semantic check that each re-cut kept the part that mattered):
[docs/ew-master-migration.md](docs/ew-master-migration.md) §THE 2026-08-11 BUMP.
- Landed: **#125** isBlindAppend (both halves) / **#121** vacuum below the root / **#112**
  `logRetentionDuration` / **#110** `checkpointInterval` declared / **#108** the interval's second trigger.
  Upstream then EXTENDED two of them — #125 measured delta-spark's real flag across five commit shapes, and
  **#116 fixed a gap in our `LogCleanup`** (V2 sidecars, and Spark's `<version>.crc`, which we never saw).
- **What v3 carries is ONE new patch, +37/−13 in `DeltaTable.cs`:** `WriteAsync` must not claim
  `isBlindAppend` on its caller's behalf. #125 hardcoded `true` for any plain append, which is a claim only
  the caller can make — MEASURED: an autocommit `INSERT INTO t SELECT max(id)+1 FROM t` on the codec engine
  recorded `true`, the unsafe direction, for exactly the shape #125's own interop tier singled out. Upstream's
  own `DeltaTransaction.IsBlindAppend` doc says the library cannot derive this for a host with its own data
  plane; `WriteAsync` is that surface. OFFER-READY, argument is upstream's own.
- **The whole compile cost of 22 upstream commits was ONE new `ITableFileSystem` member** —
  `PathNameConstraints PathConstraints` — on our three filesystems. Its only consumer is the Hive
  partition-directory name, and under the default spelling only the Win32 flag is read at all. New gate
  `test/verify_delta_partition_escaping.test` (**56**, hermetic), because the escaping change was covered by
  nothing in either direction; ⚠ it asserts the ROUND TRIP, never the spelling, since the right name is
  platform-dependent and sqllogictest cannot branch on the platform.
- ⚠ **The regression was found by RUNNING THE TIER, not by reading the diff** — `DeltaTable`'s public method
  surface is unchanged and the Bridge compiled after three one-line additions, which is exactly the state in
  which a bump looks finished.

### THE EW CLAST-MASTER RE-PIN (2026-07-22 — HISTORY as of 2026-08-11, see the box above; full record: [docs/ew-master-migration.md](docs/ew-master-migration.md))

The engineered-wood submodule pin moved from our long-lived fork lineage (`99e2c3a`) onto
**clast-project/engineered-wood master (`e48f449`, Curt's PR#4-parity landing) + the additive
`fabricator-patches` branch** (7 commits, pushed to the cmettler fork, pin `7fecc2b`;
`.gitmodules` `branch = fabricator-patches`). The strategy: fabricator-specific needs live as a
SMALL upstreamable patch set ON TOP of clast master — never a fork again — so future EW bumps are
merge-upstream-into-fabricator-patches + re-pin. **⚠ That upstream branch is now
`upstream/main`, NOT `master`** — upstream renamed it (`8caf8d8`) and the stale `upstream/master`
remote-tracking ref still resolves, so a merge of it silently lands on an abandoned branch.
~~**Current pin: `1422ce6`**~~ (⚠ the line here went stale THREE times — **`git ls-tree HEAD
engineered-wood` is the authority, this prose is not**. The live pin is `9d204d7` on
clast-project/`main`, with NO patches; see the box at the top of "Next up").
**Patch set MEASURED 2026-08-08 (`git diff upstream/main --shortstat -- src/`): +448 / −30 across SEVEN
files** — `DeltaTable.cs`, `VacuumExecutor`, `ConflictChecker`, `LogCleanup` (new), `LogCommitter`,
`LogCommitRequest`, `InCommitTimestamp`. It was 4 files / +175 on 2026-08-04 and +867 across 8 on 2026-08-03; the variant
transport was ~60% of that and has left entirely (§THE UPSTREAM STRATEGY).
- **⚠ THE PATCH SET GREW ON PURPOSE, and every new line is OFFER-READY rather than divergence.** Three of
  the five files are the 2026-08-08 work, each open upstream as a draft the same day it was written:
  [#92](https://github.com/clast-project/engineered-wood/pull/92) `VacuumExecutor` (**fixes #54**),
  [#93](https://github.com/clast-project/engineered-wood/pull/93) `LogCleanup` + `LogCommitter`
  (`delta.logRetentionDuration`), [#94](https://github.com/clast-project/engineered-wood/pull/94) the
  `DeltaTable` checkpoint-interval hunk. With #90/#91 that is **five drafts covering the whole patch set** —
  i.e. if all land, the branch retires. That is the branch model's stated goal, not an accident of timing.
- **⚠ Two of the three are things WE NEED, which is what makes them offerable rather than favours to ask.**
  The vacuum rule is REQUIRED by our own recursion fix (without it VACUUM deletes other engines' sidecars);
  `checkpointInterval` is a property we advertise in the `WITH` surface. `logRetentionDuration` is the one
  that is purely a spec gap — and it is the one upstream's own comments already point at.
- **⚠ THE MERGE-ON-READ UPDATE LEFT EW (2026-08-03) — the audit's "DO NOT MOVE IT TO THE BRIDGE" verdict was
  WRONG and is reversed. Full record: [docs/ew-master-migration.md](docs/ew-master-migration.md) §THE
  `*BySelection*` QUESTION.** `UpdateBySelectionViaVectorsAsync` + `BuildInlineDeletionVectorsAsync` (218 lines)
  are GONE; the Bridge now COMPOSES the same effect from PUBLIC, UPSTREAM API —
  `ReadRowsAsync(RowSelection, …)` + `WriteDataFilesAsync(…, materializedRowIds:)` +
  `DeltaTransaction.StageRowDeletesAsync`/`StageDataFilesAsync`/`StageChangeDataAsync` + `CommitAsync`. The
  error to not repeat: the audit asked whether the METHOD BODY could be RELOCATED (which does need EW's
  `internal` DV core) instead of whether the EFFECT could be COMPOSED — and `StageRowDeletesAsync` is a PUBLIC
  door onto exactly that core. The **buffered path already did it this way**, so autocommit was the outlier.
  Gains, because the retired method CAS'd on `expectedVersion`: the OCC retry loop was *disabled* by that
  argument, no DV edits were recorded (⇒ **no row-level reconciliation on this path at all**), and the table's
  own `delta.isolationLevel` was ignored — now honoured via a shared `DeltaReader.EffectiveSerializable` that
  `DeltaCatalog` delegates to, resolved from the config the path already reads (no extra `_delta_log` LIST).
  ⚠ The concurrency gain is a MECHANISM claim, NOT measured — see the substrate finding below.
  ~~**`WriteChangeDataFilesAsync` (45 lines) STAYS for now**~~: **DELETED 2026-08-04 by the hoist** — the
  buffered CDF path now calls `StageChangeDataAsync` at statement time, so its second consumer is gone.
  ⚠ The grep lesson still stands, and applied at deletion time too: a grep of EW alone called it
  self-contained; **the second consumer was in the Bridge — grep both trees.**
  - **`StageChangeDataAsync` does not fit the buffered path** (asked 2026-08-03) — ⚠ **SUPERSEDED
    2026-08-04: it fits, and all three reasons below were CONSEQUENCES OF OUR OWN BUFFERING rather than
    properties of the API.** The hoist created the transaction at statement time, which dissolved reason 1;
    reason 2 was backwards (`StageChangeDataAsync` writes the parquet IMMEDIATELY, so rows were never going
    to be held — and the hoist holds LESS, since `PendingCdc` is gone); reason 3 dissolved with the parking
    structure it names. Kept verbatim because the SHAPE of the error is the reusable part: three defensible
    objections, each true about the code as it stood, none about the API.
    [docs/delta-transaction-hoist.md](docs/delta-transaction-hoist.md) §2. Original text: it is a method ON
    `DeltaTransaction` and the buffered path has none at statement time (created at FLUSH,
    `DeltaCatalog.cs:3653`); and deferring the call to flush would hold the pre/post-image ROWS in memory until
    COMMIT, which eager CDC capture (slice C2) exists to avoid. It also RETURNS NOTHING — `StageInternal` files
    the actions into that transaction — while we need the `CdcFile` list back to park on `pending.PendingCdc`.
    - **⚠ A THIRD REASON RECORDED HERE WAS FALSE, exposed by asking "would an OCC retry rewrite the CDF
      parquets?" (answer: NO).** It claimed an early transaction "fights the flush's OCC retry, which reopens at
      latest". **`FlushDmlTransactionAsync` has NO retry loop** — the retry is inside `txn.CommitAsync`, which
      re-rebases from the ORIGINAL staged actions and never re-runs staging (`DeltaCatalog.cs:3777`). The false
      reason described a hand-rolled loop that moved into EW, and came from mistaking the OTHER retry loop
      (`:2720`, around `CommitDataFilesAsync`) for the flush's. ⇒ an early-created, long-lived transaction per
      (txn, table) COULD use `StageChangeDataAsync`; that is an ARCHITECTURAL change (one open EW transaction per
      table for the DuckDB transaction's life, each pinning a snapshot, all aborted on ROLLBACK), not an
      impossibility. **Frame the offer as "the smallest change that preserves the current architecture."**
  - ⚠ **And EW's own autocommit DML does NOT use `StageChangeDataAsync` either** — `DeleteRowsAsync`/
    `UpdateRowsAsync`/appends call the internal `ChangeDataFeed.CdfWriter.WriteAsync` DIRECTLY (7 sites) and fuse
    the actions into their own commit; `StageChangeDataAsync` is HOST-facing (its only in-EW use is its own body,
    `DeltaTransaction.cs:499`). The one autocommit path using it is OURS. Don't state those as one mechanism.
  - ~~**THE OFFER: make the internal PLURAL public — upstream already HAS it.**~~ **RETIRED 2026-08-04, NEVER
    SENT — the hoist deleted the thing it existed to serve.** `WriteChangeDataFilesForAsync`
    (`internal`) IS the partition-splitting plural that `StageChangeDataAsync` calls, so our 45 lines were a
    public duplicate of it; the offer was to expose a public overload without its `internal WrittenFileLedger?`
    param. With CDF staging into a statement-time transaction, the Bridge calls `StageChangeDataAsync` directly
    and **our duplicate is gone** (see the hoist entry under "Next up"). Nothing about the offer was wrong — it
    stopped being needed, which is the cheapest way to retire a patch and the same outcome as `RowUpdateMode`.
    Two facts from it are still live and worth keeping: it takes `rowIds`/`rowCommitVersions`, i.e. **the CDF
    identity our feed still leaves NULL** (now MEASURED and worse than "NULL" — the buffered and autocommit
    paths DIVERGE, [docs/delta-transaction-hoist.md](docs/delta-transaction-hoist.md) §6); and ⚠ **do not
    hand-roll the partition split** — the risk is Delta's partition-value STRING ENCODING matching what EW
    writes for data files, and the Bridge only ever READS those values from `RETURN_STATS.partition_keys`,
    never formats them. (This had already superseded an earlier recommendation to make `PartitionUtils` public.)
  Gates: hermetic **63/63 — 5686** (byte-identical to pre-change ⇒ behaviour-preserving), EW Table.Tests
  **877 → 872** (exactly the 5 tests of the retired member). **`RowUpdateMode` is SOLVED BY REMOVAL and is OFF the
  offer list** — no divergence left for it to retire and no need for it, so do NOT bring it; spending credibility on
  a request we do not need weakens the ones we do.
- **⚠ LOCAL WINDOWS ROOTS ARE NOT MULTI-WRITER SAFE — measured 2026-08-03, INDEPENDENT of the above, found while
  trying to measure it ([docs/delta-transactions.md](docs/delta-transactions.md) §8.5).**
  `fabricator_fs_write_probe` on `D:\` reports `EXCLUSIVE_CREATE` **succeeding on an existing file** AND
  `MoveFile` **overwriting** its target ⇒ neither commit primitive is conditional. Measured: 6 writers × 3
  autocommit INSERTs × 50 rows ⇒ **400 of 900 rows landed, 500 silently lost, every writer exited 0** — the
  secretless-S3 shape. Second symptom on the same cause: a concurrent reader parses a commit **mid-write**
  (`BytePositionInLine: 9` is the length of `{"remove"`), so a log re-read fails with torn JSON rather than a
  conflict. The §8 table's "Local POSIX" row was never wrong — `O_EXCL` is a POSIX guarantee — but nothing said
  anything about Windows and "local" reads as covering it. **Consequence: a local Windows root cannot host any
  multi-writer experiment** (the substrate swamps both legs of an A/B); use OneLake/abfss, S3 with a NAMED
  secret, or WSL. Single-writer behaviour is unaffected (the whole hermetic tier is green).
  - **⚠ ROOT-CAUSED 2026-08-08 — IT IS A DuckDB BUG, NOT A WINDOWS LIMITATION AND NOT OUR MAPPING. Ready to
    file: [docs/duckdb-upstream-issues.md](docs/duckdb-upstream-issues.md) §4.** `FileOpenFlags::ExclusiveCreate()`
    is read in **exactly ONE place in all of DuckDB** — `local_file_system.cpp:370-371`, in the **POSIX** branch
    (`open_flags |= O_EXCL`). The Windows `OpenFile` (`:1069-1075`) consults only `CreateFileIfNotExists()` →
    `OPEN_ALWAYS` and `OverwriteExistingFile()` → `CREATE_ALWAYS`; **`CREATE_NEW` — the Win32 disposition that
    fails with `ERROR_FILE_EXISTS`, i.e. exactly this primitive — appears NOWHERE in the file.** The flag is
    silently dropped, the open falls to `OPEN_ALWAYS` ("open, creating if absent"), and that is what the probe
    reports. ⚠ **§8.5's own guess ("no `CREATE_NEW` … on Windows") read as *the platform lacks it* and was
    wrong** — a plausible cause written into a doc gets read later as a finding.
    - Easy to miss because DuckDB has **two** names containing `CREATE_NEW` with OPPOSITE meanings: the C API's
      `DUCKDB_FILE_FLAG_CREATE_NEW` = exclusive, the internal `FILE_FLAGS_FILE_CREATE_NEW` = TRUNCATE. So the
      Windows branch looks complete while handling the wrong one.
    - Easy to believe because the flag is **public surface** (`Verify()` asserts its combination rules;
      `duckdb_file_system_open` exposes it) with **ZERO internal DuckDB callers** — no upstream test can reach
      it, so the gap is invisible to everyone except extensions. That also means a stock **C-API** repro is
      possible (not yet written) and the fix carries no regression risk for DuckDB proper.
    - Fix is ~3 lines and ORDER-SENSITIVE (test `ExclusiveCreate()` FIRST → `CREATE_NEW`; `Verify()` requires
      `FILE_CREATE` alongside, so every legal caller sets both and testing the other first preserves the bug).
      It would make local Windows as safe as local POSIX **with no change on our side** — hence a local
      workaround (write-temp-then-publish) is deliberately NOT built: it duplicates a fix one layer down.
  - **⚠ AND `fabricator_fs_write_probe` HAS A FALSE-POSITIVE MODE — FOUND, NOT FIXED (§8.5a).** Aimed at a path
    whose parent does not exist, `exclusive_create_existing_fails` reports **`true` ("put-if-absent works")**
    because the exclusive open threw for a MISSING DIRECTORY — the verdict is recorded as "it threw"
    (`fabricator_fs_spike.cpp:534`) without checking that the file exists at all. It fails in the UNSAFE
    direction. `create_directory` and `file_exists` likewise report `ok=true` while their own detail says they
    failed (`run()` records ok = "did not throw", and those two RETURN a failure message instead of throwing).
    Fix is small (gate the verdict on `FileExists`, make the two steps throw on their invariant) and was
    deliberately NOT taken in a C#-only pass. **Found by running the README example verbatim** — the
    "run the README's SQL before committing it" rule paying for itself. Until fixed: confirm `create_directory`
    and `write_create` are both `true` before believing the verdict.
**`MetadataPredicate` (182 lines) is GONE** — the
predicate lowering was unreachable from a rowid-keyed host (its job is to PRODUCE the `RowSelection` we
already hold), so it cost divergence for a path we can never take; removing it does not foreclose OFFERING
it, since `offer/*` branches cut off `upstream/main` and history keeps the file. What the patches carry: the **`DeltaTable.PlanFiles`
planning API** (proposed to Curt 2026-07-25, endorsed, and BUILT by us 2026-07-26 — it REPLACED the
earlier `DeltaFilePruner`-public patch, which is retired; full record in the `PlanFiles` subsection below);
create-time `configuration`/`preAssignedSchema`/`materializedRowIds` params; rowid read-back
`rowIdsOut` correlation + derived-id fallback + CoW CDF capture + partition-aware cdc writes +
DV-aware CDF inference; schema-evolved compaction fixes; the **narrow-int parquet write-corruption
fix** (1-/2-byte Arrow arrays reinterpreted at the 4-byte physical width — silent corruption,
pre-existing, upstream-candidate); pass-through source-field relabel fixes (WidenBatch/
BackfillMissingColumns); and the **variant TRANSPORT** (`SchemaConverter.VariantTransportExtensionName
= "ew.variant_transport"`, `VariantTransport` blob⇄`VariantArray` at EW's host boundary,
`DeltaTableOptions.VariantTransportBlob` — EW's INTERNAL model is now the canonical
`arrow.parquet.variant` `VariantType`; the Bridge sets the option in `DeltaWriter.Options()` and
converts advertised schemas via `VariantMarker.ToTransportSchema`). Bridge-side migration:
`IDataFileRewriter` retired (EW owns rewrite semantics; only the encoding seams remain), UPDATE on
the host-join `UpdateByRowIdsAsync(RecordBatch)` + a composed merge-on-read (`MergeOnReadUpdateAsync`
in DeltaReader), decimal widening via `DecimalOutput=Decimal128` read option, writer seam
`IAsyncEnumerable`. **Capability gain: pure-codec variant REWRITES work** (the fork gated them);
**the one capability regression is CLOSED (2026-07-23, EW-only on fabricator-patches): buffered DML
through a concurrent OPTIMIZE/rewrite now REMAPS again** — clast master already shipped the full
stable-id remap (`RemapRowLevelDeletesAsync`, its "Layer 3 (B)", serving autocommit +
`DeltaTransaction`); the buffered surface's `RebaseDvDmlActionsAsync` just threw on a vanished path.
Now it collects rewritten-away touched paths as `DeleteDvEdit`s and routes them through that SAME
remap (row tracking required — without it the clean rewrite conflict remains; the remap's new-file DV
pairs keep their own baseRowId, no HWM impact; the fork's bespoke `RemapRowsAcrossRewriteAsync` stays
retired). No Bridge/ABI change. EW BufferedTransactionTests +3 (Table.Tests 421);
`verify_delta_row_level_concurrency` back at the fork-era 70 (§5 buffered DELETE + §8 buffered UPDATE
compose through OPTIMIZE; §9 = precise "row-level conflict"); regression transactions 941 /
row_tracking_virtual 299 / optimize 40 / dv_default 58 / update 63 / delete 28 green. This closes
PR #4's "Known follow-up". Original migration validation: 49/49 delta suites at
full counts (variant now 144), EW suites green, and the LIVE OneLake/Spark round-trip incl. row-id
parity both directions + Spark decoding codec-written variant. **Fork-era EW notes below this point
are HISTORICAL** — they describe the retired fork lineage; the mechanisms survive but live in the
fabricator-patches shapes above.

### THE 2026-08-02 BUMP — DONE, pin `3b95599` (full record: [docs/ew-master-migration.md](docs/ew-master-migration.md) §THE 2026-08-02 BUMP)

Eight upstream commits the day after the last bump — **#40, #41, #43, #46, #48, #49, #50, and #39 which is
OURS, merged.** Five conflicted files, every one exactly where one of our three superseded patches sat;
nothing else conflicted. Three of the eight ARE our offers taken and re-cut, so **the conflicts were the
cost of being ABSORBED, not of having diverged** — the branch model paying out. Gates: EW Table.Tests
**875/875 × {net10.0, net8.0, net472}**, hermetic **63/63 — 5640**, service **44/44 — 1424**.

- **#43 supersedes our #37 and subsumes #38**: `expectedPrevious`/`requireAbsent` become the
  `AppTransactionPrecondition` union. **⚠ `Expected is null` maps to `Absent`, NOT the union's `None`** —
  both compile, and `None` writes unconditionally, so a replayed first batch of
  `fabricator_delta_set_transaction_version` would commit TWICE and rewrite the recorded version with the
  same value, leaving nothing in the table to say so. The default is the dangerous answer.
- **#48 deleted `sourceRowTrackingOut`**; both row identities now arrive as COLUMNS via `DeltaRowMetadata`.
  Ask for `RowTracking` ONLY when the table has it — the column form is REFUSED where the out-param quietly
  returned nulls. Our gate is `TxnDmlProfile.MaterializeRowIds`; that alignment is now load-bearing.
- **#50 refuses a write carrying an undeclared column.** It does not fire on us: the Bridge asks for
  metadata columns in three places, two of which are scans feeding DuckDB and the third strips.
- **#46 + #49 give `DeltaTransaction` `AbortAsync`/`IAsyncDisposable` and make the six auto-committing
  paths collect their own orphans.** ⚠ **#49 also closed a data-destruction window #46 opened** (a commit
  that landed but threw could have its live files deleted), so adopting `await using` on our buffered flush
  is safe only from #49 onward — **deliberately NOT taken in this bump**, since "rollback leaves invisible
  orphans for VACUUM" is documented behaviour and a bump is the wrong place to change behaviour.
- **#41 cuts `_delta_log` walks per snapshot build from four to one** — which re-prices the
  [delta-snapshot-caching](docs/delta-snapshot-caching.md) decision gate downward. Its "4 constructions per
  statement" was 16 listings and is now 4; **any future measurement must be retaken against this pin.**

### THE 2026-08-01 BUMP — DONE, onto **`upstream/main`** (full record: [docs/ew-master-migration.md](docs/ew-master-migration.md) §THIRD ATTEMPT)

The pin moved from `7fecc2b` onto upstream's #15 slices (#18–#22) **plus the four commits that landed the
same day** (#24, #25, #32, #33, #35). The mechanical part went as measured — the read/DML overload families
collapsed into `ReadAsync(DeltaReadOptions)` / `DeleteRowsAsync(RowSelection, RowDeleteMode)` /
`UpdateRowsAsync(RowSelection, …)`, and `DeltaTransaction`'s `Stage*` split into `Stage*`/`Require*`/
`Declare*` **by RETRY CONTRACT**, so each call had to be re-classified rather than renamed
(`StageReadPredicate`→`DeclareRead`, `StageWholeTableRead`→`DeclareWholeTableRead`,
`StageAppTransaction`→`RequireAppTransaction`, `SetOperation`→the `Operation` property). Gates:
EW Table.Tests **828/828 on net8.0 AND net472**, DeltaLake.Tests 248, hermetic **63/63 / 5639**.

**Five things this cost real time, none of them in the measurement:**

1. **`upstream/master` IS STALE — the live branch is `upstream/main`** (`8caf8d8` renamed it). A merge of
   `master` lands on a branch upstream has moved off, and `upstream/HEAD -> upstream/master` still resolves
   locally, which is what makes it quiet. **`git fetch upstream` and read `upstream/main`.**
2. **The merge SILENTLY DROPPED one of our patches** — `UpdateBySelectionViaVectorsAsync`, the merge-on-read
   UPDATE (upstream has NO DV mode for UPDATE; it always rewrites). Found by tripping over it, and the
   reflex fix would have converted five MoR tests into copy-on-write tests. **Run the surface audit FIRST:**
   diff the public surface of the pre-merge `DeltaTable` against the merged one, then classify each absent
   method by whether it was in the MERGE BASE — that separates upstream's consolidation from our losses
   (14 absent → 10 upstream's, 3 ours-with-a-successor, 1 lost). Command in the doc.
3. **Building the Bridge is what finds the host's needs; reading the diff is not.** Two consolidations
   dropped things only a caller notices → additive patches: a **`DeltaRowMetadata` parameter on
   `ReadRowsAsync`** and `AppTransactionPreconditionException`.
   - **⚠ And the first one was the WRONG SHAPE at first, which one question exposed.** I added a bespoke
     `rowAddressesOut` out-param; `DeltaRowMetadata.RowAddress` had been a first-class metadata kind all
     along, emitting exactly that packed address as a COLUMN on `ReadAsync`/`ReadChangesAsync`. The
     address was never missing from the library — it was missing from ONE read, which already stood out by
     carrying a bespoke `sourceRowTrackingOut` duplicating `DeltaRowMetadata.RowTracking`. **Standing rule:
     before adding a parameter, read the enum/options type the neighbouring methods already accept.** The
     out-param compiled, passed, and was defensible in isolation; it was wrong only relative to a
     convention one file away.
4. **A COMPILING Bridge is not a migrated one.** Upstream documents `RequireAppTransaction`'s
   `expectedPrevious: null` as "do not check" where our `fabricator_delta_set_transaction_version` means
   "must not exist yet" — a replayed first batch would have gone from a failed CAS to an unconditional
   write, **duplicating data** on a user-facing exactly-once mechanism (fixed by an additive
   `requireAbsent`). And our loud unresolvable-ordinal error is right for every DML path and WRONG for the
   CDF read-back. Both survived the compiler; the suites caught them.
5. **`ExemptRowLevelFromWholeTableRead` was wired LAST and nothing failed until it was.**
   `verify_delta_row_level_concurrency` §11 was written before the migration for exactly that reason
   (82 → 93). **`DeclareFilesRead` (#25) does NOT retire it** — declaring the files a scan touched drops the
   APPEND rule, which is the phantom-row protection `serializable` (our default) exists for.
   - **⚠ AND `DeclareWholeTableRead` DOES NOT REPLACE IT EITHER — that one is UPSTREAM and ours NARROWS it**
     (upstream's own doc calls the narrowing a downstream proposal it has not implemented). They are a pair.
     **OFFER OUR PROPERTY AS-IS**: it is NOT an API inconsistency but a **DEPARTURE** from Delta's
     `concurrentDeleteRead` rule (honoured at BOTH levels by Delta and EW; Spark gates only `concurrentAppend` on
     the level), and it is already the *"explicit per-transaction opt-in rather than an inference"* shape upstream
     said it would require. **A `DeclareWholeTableRead(forAppends:, forRemoves:)` "facet split" was proposed here
     and is RETRACTED** (2026-08-03): writing the call site showed we cannot make the judgment it hands us
     (`ReadWholeTable` is set by ANY unfiltered scan, `DeltaCatalog.cs:1412`), and `forRemoves: false` is precisely
     the *"claim on a host's behalf that it read less than it declared"* upstream objected to. It was the reframe
     pass's own caveat violated — a semantics request dressed as an inconsistency.
   - **⚠ OVER-BROAD OPT-IN IN WHAT WE SHIP (reasoned, NOT measured, untested) — but INERT UNDER OUR DEFAULT.**
     The Bridge sets the opt-in **UNCONDITIONALLY** (`DeltaCatalog.cs:3775`) while the departure is justified by
     ROW-LOCALITY. EW's gate is three-way (`DeltaTable.cs:2404`):
     `exempt && rowLevel && isolationLevel != Serializable` — and since the 2026-08-01 flip our default IS
     `serializable`, so the flag is **ignored by default**; do not call this broken out of the box. It bites only
     on `write_serializable` (ATTACH option or table property) plus a txn staging DV deletes, where
     `BEGIN; SELECT avg(x) FROM t; DELETE FROM t WHERE x > 42; COMMIT;` gets exempted although the row-level
     validation covers only the REMOVED rows, not a threshold derived from a whole-table read. Fixing it needs
     provenance on `ReadWholeTable` (DML's own scan vs an arbitrary SELECT), which the buffer lacks today — a
     behaviour change with its own test, deliberately not folded into the merge-on-read work.

**⚠ OUR `_last_checkpoint` OFFER WAS MERGED (#32) AND THEN CORRECTED TWICE — ours is retired, upstream's is
in.** #33 found the `Exists` probe ran BEFORE the try (so the fix did not fix the case it was written for)
and that guarding root kind + field PRESENCE misses field TYPE and the nested `v2Checkpoint`; one try/catch
around the whole read-and-decode replaces all six guards. #35 is the important one: **the argument both
fixes rested on — "a reader can always recover by listing the log" — was never implemented.** Nothing
listed the log; `SnapshotBuilder` read a null hint as `replayFrom = 0`. Once Delta's metadata cleanup
removes the subsumed commits, replay rebuilds nothing and the table is **UNREADABLE** (measured: *"Table
has no metadata action"*), which is squarely the OneLake shape we were fixing for. **Standing lesson: a fix
whose justification names a fallback must verify the fallback exists.**

Also: **#24 independently CONFIRMS our live isolation measurement** — delta-spark 4.0.0 rejects
`delta.isolationLevel='WriteSerializable'`; it is a Databricks extension and OSS Delta has one level, which
is what we found against Fabric Spark 4.1.1 by another route. It further found EW and Delta agree on the
OUTCOME and disagree on the LABEL (Delta reports `ConcurrentAppend` where EW reports
`ConcurrentDeleteRead`).

**⚠ #36 came in on the same bump and carries TWO USER-VISIBLE behaviour changes** (*"a replay that skipped
a version said nothing about it"* — the follow-on to #35). `SnapshotBuilder` used to apply whatever commits
it happened to find, skipping a missing or unreadable version **in silence** (once via a literal
`catch { /* Skip missing commits */ }`) while still labelling the result with the target version. Both
replay paths now demand contiguous coverage and name the first hole.
- **`AT (VERSION => n)` PAST THE END OF THE LOG now ERRORS** (*"Delta log is incomplete: version 3 is
  missing or unreadable and no checkpoint covers it"*) where it used to return the **newest** snapshot under
  the requested label — so a stale pin or an off-by-one silently got real rows for a version that does not
  exist. **Measured, then pinned** (`verify_delta_catalog_time_travel` 48 → 49); nothing asserted either
  answer before, so it could have flipped back unnoticed in either direction.
- **A transient READ FAILURE of a commit is now a HOLE, not a skip.** **MEASURED LIVE on OneLake
  (2026-08-01) — no spurious failures.** 16 writers × 20 commits: **19 OCC retries** (so the commit guard
  was genuinely under test), 320/320 commits, 320 groups, no short groups, all writers clean, all exited on
  their own. ⚠ **8 × 12 and 10 × 15 both produced ZERO retries that day** and are therefore NOT measurements
  of this — the harness's own void condition ("must be > 0, else the writers serialized and the guard was
  never under test"). Contention varies run to run; **check the retry count before believing a green.**
  (The pre-fix "8 × 12 reproducibly broke writers" line elsewhere in the docs describes the state BEFORE the
  `_last_checkpoint` and 412 fixes — the same table records 96/96 clean after them, so a clean 8 × 12 today
  is the documented behaviour, not a lost baseline.)
- `ListCheckpointVersionsAsync` is deleted upstream, and his message says *"Confirmed absent from
  fabricator before removing"* — checked, and true (only compiled EW DLLs match; no source call site).
  **Upstream is checking our tree before removing API.**

**The bump-by-bump journal** (every EW pin move, `PlanFiles`, the path-keyed DV DML, the `_metadata`
surface, the variant-transport decision + shredding split, the `DeltaTransaction` flush migration, and
the `TransientRowAddress` analysis) **moved verbatim to
[docs/ew-master-migration.md](docs/ew-master-migration.md) §Appendix — read it BEFORE the next EW bump
or upstream offer.** Standing rules distilled there and still binding: merge `upstream/main` (NOT `master` — renamed) into
fabricator-patches (fast-forward pins, NEVER force-push — release tags pin EW shas); after taking a
method wholesale from upstream, diff it against upstream and demand byte-identity (the auto-merged
duplicate-statement trap); only the net472 leg proves a change offerable; check `git log -S` before
assuming upstream reimplemented us (it may be convergence); read the DOC hunks of a conflict, not just
commit subjects.


---

## Appendix 2 — THE UPSTREAM STRATEGY as `CLAUDE.md` carried it, moved verbatim (2026-08-23)

> The goal was reached in its strongest form (we run on ORIGINAL upstream, zero patches), so every
> item on the offer list below LANDED and the whole section is the record of how each was ARGUED
> rather than work outstanding. Kept in full because three things in it are still live guidance:
> what makes an offer land, why the variant transport is OURS-BY-DESIGN and must never be offered,
> and the `LogCleanup` measurement discipline (a negative result needs a control that would have
> produced a positive).

### THE UPSTREAM STRATEGY (user goal, 2026-08-04 — full plan: [docs/ew-master-migration.md](docs/ew-master-migration.md) §THE STRATEGY)

Goal: run on **ORIGINAL upstream engineered-wood** with our needs met by high-probability PRs; maintain our own only
if that is impossible, and then **make our amendments clear IN THE CODE**.
- **THE VARIANT TRANSPORT HAS LEFT EW — DONE 2026-08-04, BOTH DIRECTIONS. Patch set 867 → **221 insertions
  across 4 files**, with ZERO variant divergence.** It was 60% of the patch and is OURS-BY-DESIGN (never offer
  it) — it just did not have to live in EW. The patch **replaced** upstream's `VariantColumnCoercion.Coerce`
  instead of running after it, which is why it had to normalise FOUR layouts (canonical / shredded / bare struct
  from an unannotated file / seam blob) keyed off the Delta schema. Letting `Coerce` run UNPATCHED and converting
  **canonical ⇄ blob in the BRIDGE** is one layout each way, detected by Arrow TYPE rather than by consulting the
  Delta schema. The C-interface crash never applied at that seam: EW hands us in-process .NET objects, so we hold
  a canonical `VariantArray` and flatten only on export. **This also supersedes an earlier note saying zero-patch
  was "gated on DuckDB #24157" — it never was.** What remains in EW: `ConflictChecker` 42 (offer-ready),
  `DeltaTable` 183, `DeltaTransaction` 26, `DeltaFilePruner` 4.
  - **READ half:** `Fabricator.Delta/VariantTransport.cs` owns canonical⇄blob at **THREE** boundaries — the 5
    `DeltaReader` read exits (canonical→blob), the native-read seam (blob→canonical), and
    **`NativeParquetDataFileWriter`** (canonical→blob). ⚠ **The third was not in the plan; the variant suite
    caught it** at the OPTIMIZE section — the native writer feeds DuckDB's `COPY`, so it needs flattening too,
    **including the PEEKED batch whose schema builds the COPY** (converting only the stream would describe the
    file with a variant struct and then feed it blobs).
  - **WRITE half:** new `VariantMarker.ToCanonicalSchema`/`ToCanonicalField` + a list overload of
    `ToCanonical`. **Three FUNNELS** (`DeltaWriter.WriteAsync` schema+batches — which also covers the
    `OverwritePartitions`/`DynamicOverwrite`/`WriteAsync` trio inside it; `DeltaWriter.CreateAsync` schema;
    `DeltaCatalog.AlterTable`'s `Field?`, covering ADD COLUMN/FIELD buffered *and* immediate) plus per-site
    conversions for the CDF/`WriteDataFiles`/`UpdateRows`/`StageChangeData` calls, and **SCHEMA-ONLY** conversion
    where the STREAM must stay transport for DuckDB's COPY (`TryStreamCreateFiles`, `TryWriteStreamingCoreAsync`,
    the four `FromArrowSchema` calls).
    - **⚠ ONE funnel is right at `DeltaWriter.WriteAsync` and was WRONG at `BulkInsert`** — the difference is
      SINK COUNT, not depth. `WriteAsync` has one sink: its `native_write` variant reaches DuckDB's COPY
      *through* EW (`NativeParquetDataFileWriter` flattens back itself). **The ingest-funnel design was built and
      REVERTED — do not retry it**: that stream has TWO sinks with opposite needs (codec wants canonical,
      `native_write` hands the SAME stream back to `COPY` via `TryStreamCreateFiles`, wanting the blob). Symptom
      `complete_bulk failed: … INTERNAL Error: Attempted to access index 2 within vector of size 2` — the COPY,
      naming neither variants nor EW. It needed FOUR compensating conversions; needing that many to keep one
      funnel honest is the signal it is in the wrong place.
    - **⚠ THE 13-SITE ENUMERATION IN THE PLAN WAS INCOMPLETE, and the missed ones were the dangerous kind.** A
      grep of the CALLEE side (`OpenOrCreateAsync|SetSchemaAsync|AddColumnAsync|AddFieldAsync|ComputeAdd*|
      MergeSchemaAsync|Write*Async|Stage*Async|UpdateRowsAsync|ToDeltaField`) found **four more**: the STREAMING
      native-write path's `OpenOrCreateAsync` and its **two** `SetSchemaAsync(data.Schema)`, plus the
      copy-on-write `UpdateRowsAsync`. Three of the four hand EW a SCHEMA — the durable-corruption class below.
      **Enumerate by grepping the callee, never by listing call sites from memory.**
    - **⚠ The failure mode, restated because it is the worst in the variant surface:** with the `SchemaConverter`
      patch gone, a transport-marked field reaching EW maps to Delta **`binary`**, and a `metaData` commit is not
      revisable — a CREATE/CTAS/ADD COLUMN would record the wrong type DURABLY and SILENTLY, surfacing far away
      as an insert that cannot convert VARIANT to BLOB.
    - **⚠ The green intermediate CANNOT prove completeness** (the EW patch is still there to cover a missed
      site) — it separates "my conversions are right" from "the deletion broke something". Only the
      patch-removed run tests completeness. Both were run: variant **157** each time.
    - **⚠ Each of the four EW codec sites carried a SECOND `StripAnnotation`** that existed ONLY to undo the
      annotation `ToVariantArrays` re-introduced (upstream already strips on `physicalBatch` before the writer
      branch). The revert deletes both lines. **Read the surrounding upstream hunk, not just the line you added.**
    - **⚠ Latent, noted in `NativeParquetDataFileWriter`:** the canonical→transport conversion assumes
      `EmitVariantLogicalType` stays TRUE (its default; nothing of ours sets it). With it FALSE, EW's own
      `StripAnnotation` flattens the `VariantArray` to a bare struct BEFORE our writer sees it — indistinguishable
      from an ordinary struct — so the conversion would silently not fire and the COPY would write a struct
      instead of a parquet VARIANT. Unreachable today; the fix would be to pass the Delta schema in.
    - **One site the plan listed that must NOT be converted:** `ExternalTableRouting.cs`'s `Materialize(data)` —
      its batches go back INTO `DeltaCatalog.ExecuteUpdate`, the same dialect boundary as the C ABI. Only that
      file's `FromArrowSchema` needed the wrap.
  - ⚠ **The marker string is still `ew.variant_transport`, and the name now LIES** — engineered-wood knows
    nothing about it; the constant is `VariantMarker.ExtensionName`, ours alone. Renaming it is safe in principle
    (it is an in-memory discriminator that never persists — the Delta schema records `variant` and the parquet
    file carries the canonical annotation) but it must change in LOCKSTEP with the C++ ArrowTypeExtension
    registration in `src/fabricator/fabricator_variant.cpp`, so it is a C++-touching rename, deliberately not <!-- check-docs:ignore (DELETED 2026-10-22 with the variant transport; naming it IS the point) -->
    bundled into this pass.
  - Gates: EW Table.Tests **868 × {net10.0, net8.0, net472}** (871 − exactly the 3 deleted transport tests; the
    one whose SUBJECT is EW's — shred-on-write/reassemble-on-read — is already covered by upstream's own
    `Interop/VariantShreddingInteropTests`, so adapting it would have duplicated upstream rather than preserved
    ours), hermetic **63/63 — 5686** AND service **44/44 — 1458**, both byte-identical to baseline, variant **157**. ⚠ Runtime cost is one extra
    materialisation per batch on variant tables — UNMEASURED; and the live Spark/kernel round trip has NOT been
    re-run since.
- **⚠ THE WHOLE OFFER LIST BELOW IS SETTLED AS OF 2026-08-11 — every item LANDED, and the patch set is empty.
  Read the list as the record of how they were argued, not as work outstanding.** The branch is now
  `fabricator-patches-v3`, cut fresh off `upstream/main`, carrying ONE patch that did not exist when this list
  was written (`WriteAsync` must not claim `isBlindAppend` for its caller — see the box above §THE EW
  CLAST-MASTER RE-PIN). **The marking convention below is what made the audit cheap and stays in force.**
- **Sequencing: offering and building are NOT sequential** — the branch model does both, proved by the 2026-08-02
  bump (three of eight upstream commits were our own offers coming back re-cut) and settled by 2026-08-11, when
  all of them had landed. Stay on the current `fabricator-patches-v<n>` and
  keep building. **Pull ONE thing forward: MARK the amendments** (`// [FABRICATOR-PATCH: OFFER-READY | OFFERED #n |
  OURS-BY-DESIGN]` + why + what retires it). `DeltaTable.cs` alone has **27 unmarked hunks**; today "is this ours?"
  is answerable only by `git diff upstream/main`. Marking needs nobody's agreement and turns the eventual
  fork-vs-upstream decision into a grep.
- **Offer order** (probability × independence): ~~(1) public overload of `WriteChangeDataFilesForAsync`~~ —
  **RETIRED 2026-08-04, NEVER SENT, and this is the branch model working rather than a change of mind.** The
  hoist made `StageChangeDataAsync` callable at statement time, so our 45-line public duplicate is DELETED and
  there is nothing left for the overload to serve. The lesson generalises: an offer that exists to work around
  our OWN architecture should be re-derived after each architectural slice, because the cheapest way to retire
  a patch is to stop needing it — cf. `RowUpdateMode`, solved by removal. Full record:
  [docs/delta-transaction-hoist.md](docs/delta-transaction-hoist.md) §2. So the live list is:
  (1) `ConflictChecker` isBlindAppend — 42 lines, internal, 7 tests, but
  present BOTH shapes; (2) `ExemptRowLevelFromWholeTableRead` — **only after the §2.2 fix**, and pitched as a
  DEPARTURE not an inconsistency; (3) a transaction that can CREATE a table — a design conversation; and
  **(4) LOG CLEANUP — BUILT 2026-08-08 (user-asked), so this is now an OFFER-READY PATCH rather than a gap
  to report.** engineered-wood accepted and stored `delta.logRetentionDuration`, never read it, and never
  deleted a commit a checkpoint subsumed. New `LogCleanup` (`EngineeredWood.DeltaLake/Log/LogCleanup.cs`),
  called from `LogCommitter` immediately after a checkpoint is written — Delta's own trigger point, and the
  one that bounds the cost to once per `CheckpointInterval` rather than a listing per commit.
  - Delta's rule, both halves required: a checkpoint must exist AFTER the file AND it must be older than
    `now - logRetentionDuration`. No `_last_checkpoint` ⇒ deletes NOTHING. Deletion is a contiguous PREFIX,
    because replay demands unbroken coverage and a HOLE reads as corruption (upstream #36 made that loud).
  - **⚠ IT EXPOSED A SHIPPED FAKE, and this is the part worth carrying forward.** `DuckDbTableFileSystem`
    reported a HARDCODED `DateTimeOffset.UnixEpoch` as every file's modification time. Nothing read it, so
    nothing noticed — and the first thing to read it deletes by AGE, under which every commit looks 56 years
    old and a 30-day retention collects one written a second ago. Fixed on both sides (`HostFsGlob` now
    emits `last_modified` from `extended_info`, exactly as it already did for `file_size`; the managed side
    maps an absent value to a sentinel), **plus a guard in `LogCleanup` that declines the whole pass when
    any file cannot be dated** — unknown must stay unknown rather than default to a date. ⚠ C++-TOUCHING, so
    it needed the full rebuild.
  - **⚠ THE ADJUSTMENT ANCHOR.** Delta presents commit timestamps as strictly increasing, adjusting a file
    not newer than its predecessor. A reader doing time-travel-BY-TIMESTAMP depends on that anchor, so
    deleting it changes which version a timestamp query answers with. Ours is immune (in-commit timestamps,
    read from the actions) but a Delta reader is not, so the cut walks BACK over the chain the first
    SURVIVOR depends on — retaining the chain, not the whole log.
  - Gates: `LogCleanupTests` **+13 (364 → 377 × {net10.0, net8.0, net472})**, three mutants each killed at
    its own test; `verify_delta_tblproperties` 84 → **94**, which pins the DANGEROUS direction (a commit
    inside the window is never collected) because that is what a tier can assert deterministically. ⚠ The
    POSITIVE is timing-dependent and is NOT in CI — it lives in the EW tests via an injected clock, plus a
    hand-run end-to-end check (7 commits, a 3 s wait past a 2 s horizon, **v0–v6 collected, 4 survivors,
    table still reads all 10 rows**).
  - ⚠ **`netstandard2.0` has no `DateTimeOffset.UnixEpoch`** — this assembly still targets it for the net472
    leg, and only the all-TFM run catches it. Spell the epoch out.
  - **THE MEASUREMENT (this is what settles it — the two greps below do not):** two local tables, 26 commits
    each, two checkpoints each; one with `delta.logRetentionDuration = 'interval 1 seconds'`, one with the
    property unset. **28 commit JSONs vs 27** — the difference being only the extra `set_tblproperties`
    commit. With a one-second horizon and a checkpoint at v20, an implemented cleanup would have reclaimed
    ~20 files. Nothing was reclaimed, and the property changed nothing.
  - Corroborating, and the stronger of the two static reads: **`IntervalParser`'s ONLY call site is
    `DeltaTable.DeletedFileRetention`**, which reads `delta.deletedFileRetentionDuration` — the VACUUM knob
    for DATA files. The parser whose doc comment names `logRetentionDuration` is wired only to the other one.
  - ⚠ **MY FIRST TWO ARGUMENTS FOR THIS WERE BOTH INADEQUATE, and the sequence is the point.** (a) A
    BACKWARDS GREP for `Cleanup*` / `DeleteAsync`-on-a-log-path — the very search pattern this file records as
    having produced a wrong "we never reach `CommitOccAsync`" conclusion; a cleanup under an unguessed name
    would not appear. (b) Observing `lake/t` go 148 → 151 across an OPTIMIZE + VACUUM — which **does not
    discriminate**, because Delta's default retention is 30 DAYS and every file in the rig is minutes old, so
    a correct implementation would have done nothing either. Only forcing the horizon to one second separates
    the hypotheses. **A negative result needs a control that would have produced a positive.**
  - Cost, MEASURED: ~10 ms per dead commit file per scan on S3, so an hourly dbt model adds ~90 s of pure
    metadata to every scan after a year. The offer needs nothing of ours, is self-contained, and is what the
    spec already says should happen — the three properties that make an offer land. **Never**
  offer the variant transport.
- **Decision gate:** drop the branch for a `PackageReference` when the patch set is variant-transport-only AND
  #24157 is fixed. Until then the branch is correct, not a failure.

## Appendix — records moved verbatim from CLAUDE.md (2026-09-18)

CLAUDE.md carried these as-built records inline until it grew to 10,776 lines — a file loaded into every
session's context. They are moved here VERBATIM; CLAUDE.md keeps each entry's summary head plus a pointer to
this section. The one edit made on the way: a link that pointed into the docs directory is rewritten relative
to this directory, so it still resolves from here.

- **`delta.checkpointInterval` WAS ACCEPTED, STORED AND IGNORED — FIXED 2026-08-08 (one EW patch).**
  MEASURED: `CREATE TABLE … WITH ("delta.checkpointInterval" = '25')` writes the value into the v0 `metaData`
  and the table was still checkpointed at **10 and 20**. It is in `DeltaWithOptions.CanonicalKeys`, so we
  advertise it on the `WITH` surface AND persist it where another engine reads and believes it — which makes
  ignoring it worse than not accepting it: a table declaring 100 got ten times the checkpoint objects its
  owner asked for. `DeltaTable` now resolves the interval from `snapshot.Metadata.Configuration`, falling
  back to the code-level `DeltaTableOptions.CheckpointInterval`.
  - **⚠ THE FIRST VERSION FIXED ONLY ONE OF TWO TRIGGERS, and every test here passed anyway — found by
    CUTTING THE UPSTREAM OFFER (2026-08-08).** `DeltaTable` checkpoints from two independent places: the
    commit loop's `LogCommitOptions`, and `CommitWriteAsync`'s own `_options.CheckpointInterval` check.
    Resolving the property inside the `LogCommitOptions` initialiser covered the first and missed the
    second — and since every path THIS host takes goes through the committer, `verify_delta_tblproperties`
    and the EW tests were all green while the batch write path silently kept ignoring the property.
    Honoured on some writes and not others is harder to notice than ignored everywhere. Now resolved ONCE
    into a `_checkpointInterval` field so the two cannot drift.
    - **The generalisable bit: porting a change to a tree that does NOT share this host's call shape is a
      completeness test.** The identical three tests failed on bare upstream. Nothing about reading our own
      diff would have shown it, because our own callers are not a representative sample of the API's.
  - **⚠ `CheckpointInterval = 0` remains an ABSOLUTE caller override** — it means "never checkpoint", and a
    table property must not switch it back on or a host that owns checkpointing on its own schedule starts
    racing one it did not ask for. Its own test.
  - Resolved once per OPEN, so a later `set_tblproperties` takes effect on the next open — the same
    granularity as every other configuration read there. A malformed value is IGNORED, not fatal: this is a
    declaration read from a table someone else may have written, and refusing to open over it would turn a
    bad property into an unreadable table.
  - Gates: EW `DmlCheckpointTests` 837 → **840 × 3 TFMs** (declared / fallback CONTROL / the zero override;
    two mutants, each killed at its own test) and `verify_delta_tblproperties` 58 → **84**, which pins the
    WITH → table-config → engineered-wood chain the EW tests cannot see, mutation-tested.
    - **⚠ ITS CONTROL IS THE LOAD-BEARING HALF**: two tables take IDENTICAL statements and differ only in the
      property, so "the declaring table has no checkpoint at v10" cannot pass by checkpointing having simply
      stopped working.
    - **⚠ EACH INSERT MUST BE ITS OWN STATEMENT.** One bulk `INSERT … SELECT r FROM range(2, 27)` is ONE
      commit, so the first version of this section reached v2, neither interval fired, and it passed for the
      wrong reason. Counting the on-disk versions is what caught it.
  - ⇒ `delta.logRetentionDuration` was the last accepted-but-unread Delta property, and it was BUILT the
    next day — see the offer list, item 4.

- **VACUUM WAS BLIND BELOW THE TABLE ROOT — FIXED 2026-08-08 (C# + one EW patch). On a PARTITIONED table it
  reclaimed NOTHING.** `ITableFileSystem.ListAsync` globbed `<root>/<prefix>*` — ONE LEVEL — in all three of
  our filesystems, each with a comment justifying it as *"the Delta log is flat"*. True of the log; false of
  the OTHER caller. `VacuumExecutor` lists the whole table ROOT to find files no version references, so it
  only ever collected orphans sitting at the root, and everything under `col=value/` grew forever.
  - **MEASURED both ways**: a backdated orphan in `p=a/` survived `VACUUM RETAIN 0 HOURS` while an identical
    one at the root was collected; after the fix, 3 collected including the partition one, table intact.
  - **⚠ IT IS OURS, NOT UPSTREAM'S — established by reading EW's OWN implementation.** `LocalTableFileSystem`
    enumerates with `SearchOption.AllDirectories`, so RECURSIVE is the contract every consumer is written
    against and EW's suite runs them that way. We narrowed an interface silently, and the only consumer that
    would have noticed is the one nobody tested. **Before deciding whose bug an interface mismatch is, read
    the reference implementation** — the doc comment on `ListAsync` says nothing about recursion.
  - Fix: host FS glob `<root>/<prefix>**`; ADLS `GetPathsAsync(recursive: true)`; S3 delegates to the host FS.
    ⚠ MEASURED that `**` also returns the prefix's own level, and that for a FILENAME-fragment prefix `pre**`
    behaves exactly like `pre*` — so the shape no Delta caller uses cannot change.
  - **⚠ THE RECURSION FIX IS UNSAFE ALONE, and that is what closed upstream issue #54.** With recursion and
    the old two-directory exclusion, VACUUM DELETED a planted `_myindex/i.parquet` (measured). So
    `VacuumExecutor` gained Delta's HIDDEN-NAME rule: a path component beginning `_` or `.` is left alone at
    any depth — applied PER COMPONENT and to FILES as well as directories, which is what Delta does
    (`DeltaFileOperations.recursiveListDirs` filters on `getPath.getName` at every level).
    - **⚠ PARTITION DIRECTORIES ARE THE EXCEPTION and without it the rule silently stops collecting**: a
      partition column may be named `_region`, so `_region=eu/` is a hidden NAME holding live data. Matched
      against the snapshot's declared partition columns, never by looking for `=`.
    - **We diverge from Delta on TWO names, deliberately and conservatively**: Delta UN-hides `_delta_index`
      and `_change_data` so both ARE collected; we keep both. There is no CDF keep-set here (the snapshot
      does not track `cdc` actions) and an index this library does not write is one it cannot know is dead.
      ⚠ So #54's own example (`_delta_index`) is the one case where Delta AGREES with collecting — the real
      exposure was every OTHER `_`-prefixed name.
  - **⚠ THE PROBE NEEDED TWO CORRECTIONS, both the standard traps.** First run: `0 files deleted` — VOID, not
    a negative, because a DV DELETE leaves nothing unreferenced; it needed an OPTIMIZE for a positive
    control. Second: the planted files were seconds old and `RETAIN 0 HOURS` keeps anything not STRICTLY
    older than the cutoff, so they were ineligible rather than protected. Only backdating discriminated.
  - Gates: EW `VacuumTests` 835 → **837 × 3 TFMs** (both mutation-tested; the first-component-only mutant
    also kills the pre-existing CDF-preservation test, which is independent evidence the new rule subsumes
    the old `_change_data` exclusion) and `verify_delta_catalog_optimize` 40 → **56**, mutation-tested by
    reverting the glob. ⚠ **The gate must assert a file INSIDE a partition directory** — an unpartitioned
    VACUUM test passes with the bug fully present. ⚠ And the glob is `*=a/`, not `p=a/`: column mapping is on
    by default, so the partition directory carries the PHYSICAL column name. ⚠ **The ADLS half is in NEITHER
    CI tier** (`verify_delta_catalog_adls` is manual/live-account).

- **⚠ CROSS-ENGINE `commitInfo.isBlindAppend` — BOTH HALVES NOW DONE (reading 2026-08-01, writing
  2026-08-08). Full record: [docs/delta-transactions.md](delta-transactions.md) §10.6 +
  [docs/ew-master-migration.md](ew-master-migration.md) §isBlindAppend §4a, and this entry verbatim in
  delta-transactions.md's Appendix (2026-08-23).**
  - **THE READING half was wrong in the UNSAFE direction and is fixed**: `ConflictChecker.IsBlindAppend`
    INFERRED blind-append from action shape ("only AddFiles"), so another engine's `INSERT … SELECT` from the
    same table — which only adds but READ — was treated as blind and we skipped a check we owe. It now
    CONSUMES the flag when present and falls back to the inference only when absent.
    - **⚠ "FIXED" MEANS FOR *DECLARED* COMMITS ONLY — we still DIVERGE FROM DELTA on the absent case, in the
      weaker direction.** Delta is `getOrElse(false)`: absent ⇒ NOT blind, examined even under
      WriteSerializable. Delta even COMPUTES an `onlyAddFiles` and pointedly does NOT use it for this — so
      our fallback is precisely the inference Delta declined to make. Ours is a deliberate back-compat choice
      (EW emits no flag itself, so `getOrElse(false)` would make ordinary EW-to-EW concurrent appends start
      conflicting), **NOT a claim of parity. Do not describe the reading half as "matching Delta".**
  - **THE WRITING half: we now EMIT the flag, and the blocker was resolved by making the claim EXPLICIT
    rather than derived.** `LogCommitRequest.IsBlindAppend` is a `bool?` the CALLER states; **`null` writes
    NO FIELD.** Sourcing it from EW's read set would have been wrong: `CommitDataFilesAsync` hardcodes
    `Reads = ReadSet.Blind`, and **a DEFAULTED `ReadSet.Blind` means "this caller said nothing", not "this
    caller declares it read nothing"** — writing a spec field off a default turns every silent caller into an
    assertive one.
  - **⚠ THE `false` ROW IS THE LOAD-BEARING ONE.** Delta's definition is CONJUNCTIVE (`onlyAddFiles &&
    !dependsOnFiles`), so the anti-join incremental shape — `INSERT INTO t SELECT … FROM t …`, i.e. the
    standard dbt-incremental/dedupe pattern — emits only AddFiles and is still NOT blind. A wrong `true`
    there is the UNSAFE direction: another engine SKIPS a check it owes. Measured under
    `write_serializable`: buffered blind append ⇒ `true`, that shape ⇒ `false`, autocommit ⇒ absent.
  - **⚠ AUTOCOMMIT DECLARES NOTHING — a REMAINING GAP, not a design choice to admire.** Scan-time read
    recording is gated on `IsExplicit`, so autocommit records nothing and an append there is
    indistinguishable from the anti-join shape. Absent ⇒ Delta reads "not blind" ⇒ spurious aborts, which is
    the SAFE direction. Closing it means extending read recording to autocommit; ours, not upstream's.
  - **⚠ A BUG THE FIRST VERSION HAD, found by measuring rather than review: `_txnBuffer.Remove(txnId)` CLEARS
    the explicit marker, and `CommitTransaction` calls it BEFORE the flush** — so reading `IsExplicit` after
    it is always false and the declaration silently degraded to "say nothing": green, and quietly never
    emitting the flag it exists to emit. (Same ordering fact as the `ITransaction` slice's
    removal-before-completion contract.)
  - **SCOPE, because it is narrower than "fixes the aborts"**: it changes NOTHING under `serializable`
    (Delta examines blind appends there by design — that abort is CORRECT), and **Fabric Spark's DDL REFUSES
    to SET `WriteSerializable`** (`requirement failed: … must be Serializable` — it is a Databricks
    extension), so the tables this helps are ones WE stamped. Spark HONOURS a stamped value, it just cannot
    write one.
  - **⚠ METHOD, and the reason this took four attempts: the experiment was VOID FOUR TIMES and each void
    looked like a clean "no conflict".** The overlap window must be PROVEN (Spark naming the concurrent
    version), never assumed; our end needed ~20 s to fire, most of the DELETE's life, so the writer must be
    PRE-ATTACHED and the DELETE made genuinely expensive (`id % 7 = 3` rewrites nearly every file).
    Re-creating the table did NOT help — the warmth that matters is the SPARK CLUSTER's, so each level needs
    its own run in the cold first slot.

## Appendix — records moved verbatim from CLAUDE.md (2026-11-16)

These were open-thread or reference records in CLAUDE.md. They are closed, so they moved here word for word in the 2026-11-16 cleanup; links inside them are written relative to the repo root, as they were in CLAUDE.md.

### From CLAUDE.md §THE UPSTREAM STRATEGY + the 2026-10-25 fork detour

### THE UPSTREAM STRATEGY — GOAL REACHED, and the whole offer list is SETTLED (moved verbatim to [docs/ew-master-migration.md](docs/ew-master-migration.md) Appendix 2, 2026-08-23)

The user's goal was: run on ORIGINAL upstream engineered-wood, with our needs met by high-probability PRs;
maintain our own only if impossible, and then make our amendments clear IN THE CODE. **It was reached in its
strongest form** — see the box below: upstream, `branch = main`, ZERO patches. Every item that was once on
the offer list LANDED (`ConflictChecker` isBlindAppend, vacuum below the root, `logRetentionDuration`,
`checkpointInterval` and its second trigger, `LogCleanup`, and the `WriteAsync`/`isBlindAppend` fix as #137).
What is worth keeping here rather than in the journal:

- **⛔ NEVER OFFER THE VARIANT TRANSPORT.** It is OURS-BY-DESIGN and it has LEFT engineered-wood entirely
  (patch 867 → 0). `Fabricator.Delta/VariantTransport.cs` owns canonical⇄blob at THREE read boundaries and
  three write FUNNELS; ⚠ the marker string is still `ew.variant_transport` and **the name now LIES** — EW
  knows nothing about it. Renaming is safe in principle but must move in LOCKSTEP with the C++
  ArrowTypeExtension registration in `src/fabricator/fabricator_variant.cpp`. <!-- check-docs:ignore (DELETED 2026-10-22 with the variant transport; naming it IS the point) -->
  - **⚠ THE WORST FAILURE MODE IN THAT SURFACE, restated because it is durable and silent:** a
    transport-marked field reaching EW maps to Delta **`binary`**, and a `metaData` commit is not revisable —
    so a CREATE/CTAS/ADD COLUMN would record the wrong type DURABLY, surfacing far away as an insert that
    cannot convert VARIANT to BLOB. **ENUMERATE THE SITES BY GREPPING THE CALLEE, never by listing call
    sites from memory**: a 13-site enumeration written from memory missed four, and three of those hand EW a
    SCHEMA, i.e. exactly this class.
  - ⚠ **A GREEN INTERMEDIATE CANNOT PROVE COMPLETENESS** while the EW patch is still there to cover a missed
    site — it only separates "my conversions are right" from "the deletion broke something".
- **WHAT MAKES AN OFFER LAND, from the ones that did:** it needs nothing of ours, it is self-contained, and
  it is what the spec already says should happen. Two of the three 2026-08-08 offers were things WE NEEDED,
  which is what made them offerable rather than favours to ask.
- **THE CHEAPEST WAY TO RETIRE A PATCH IS TO STOP NEEDING IT.** Two offers were retired NEVER SENT because
  an architectural slice dissolved them (`RowUpdateMode`, solved by removal; the
  `WriteChangeDataFilesForAsync` overload, dissolved by the transaction hoist). **Re-derive the offer list
  after each architectural slice** — an offer that exists to work around our OWN architecture is the first
  candidate. And do not spend credibility on a request we do not need.
- **⚠ A NEGATIVE RESULT NEEDS A CONTROL THAT WOULD HAVE PRODUCED A POSITIVE** — the `LogCleanup` lesson, and
  the sharpest methodology point in the whole strategy. Two of my three arguments that EW ignored
  `delta.logRetentionDuration` were INADEQUATE: a backwards grep for `Cleanup*` (a cleanup under an
  unguessed name would not appear — the very search pattern this file records as having produced a wrong
  conclusion once already), and observing a table go 148 → 151 files across OPTIMIZE + VACUUM (which does not
  DISCRIMINATE, because Delta's default retention is 30 DAYS and every file in the rig was minutes old, so a
  correct implementation would have done nothing either). Only forcing the horizon to ONE SECOND separated
  the hypotheses: 28 commit JSONs vs 27, nothing reclaimed where ~20 files should have been.
- **⚠ IT EXPOSED A SHIPPED FAKE, which is the part worth carrying:** `DuckDbTableFileSystem` reported a
  HARDCODED `DateTimeOffset.UnixEpoch` as every file's modification time. Nothing read it, so nothing
  noticed — and the first thing to read it deletes BY AGE, under which every commit looks 56 years old and a
  30-day retention collects one written a second ago. Fixed on both sides, **plus a guard that declines the
  whole pass when any file cannot be dated**: unknown must stay unknown rather than default to a date.
- **⚠ `netstandard2.0` HAS NO `DateTimeOffset.UnixEpoch`** — this assembly still targets it for the net472
  leg, and only the all-TFM run catches it. Spell the epoch out.
- **MARK THE AMENDMENTS** (`// [FABRICATOR-PATCH: OFFER-READY | OFFERED #n | OURS-BY-DESIGN]` + why + what
  retires it). The convention is what made the eventual audit cheap and it stays in force for anything new.

### ✅ BACK ON UPSTREAM (2026-10-25, commit `3277084`): Microsoft published System.IO.Pipelines / System.Text.Encodings.Web 9.0.22, the NU1605 resolved itself, and `.gitmodules` points at clast-project/engineered-wood `main` again at `987a0ce`. The fork branch `fabricator-patches-v4` stays on the fork, unused. The paragraph below is the record of the detour.
### (HISTORY) TEMPORARILY ON THE FORK AGAIN (2026-10-25, user-approved): `.gitmodules` → cmettler/engineered-wood `fabricator-patches-v4` = the pin `987a0ce` + ONE commit (`771e39d`, System.Threading.Tasks.Extensions 4.6.0 → 4.6.3 in the two Delta projects), because every fresh restore failed with NU1605 (System.Text.Json `9.*` → 9.0.22, whose System.IO.Pipelines / System.Text.Encodings.Web 9.0.22 are missing on nuget.org). Cut off the PIN, not upstream/main, so no unswept bump rides along. NEXT: CI green on all tiers, THEN offer it upstream (user: CI first), then back to clast-project/main. The box below is the state this returns to.

### From CLAUDE.md §WE NOW RUN ON ORIGINAL UPSTREAM — the per-bump records (2026-08-12 … 2026-10-23)

- **⚠⚠ THE 2026-10-23 EW BUMP — `e515a2b → 987a0ce`, SIXTY-NINE commits, still ZERO patches (a
  fast-forward). NOT housekeeping: it FIXES a silent-correctness bug in files OUR OWN codec writer
  produced, and it BROKE sixteen hermetic suites on arrival. Full record:
  [docs/ew-master-migration.md](docs/ew-master-migration.md) §THE 2026-10-23 BUMP — read it before the
  next bump, because the METHOD it establishes is worth more than the findings.**
  - **⚠⚠⚠ FILES WE HAVE ALREADY WRITTEN CAN HAVE INVERTED DECIMAL STATISTICS, and the fix does not
    repair them.** Until EW `#398` the writer ordered chunk min/max by PHYSICAL type, so a chunk holding
    decimals of BOTH SIGNS (FLBA, i.e. precision > 18) recorded a minimum ABOVE its maximum; same for
    uints straddling 2^31/2^63. The values are fine, the statistics are not. **MEASURED with
    `git merge-base --is-ancestor`, not read off a changelog: the fix `edabc29` is 2026-09-26 and our
    previous pin `e515a2b` is 2026-09-18** ⇒ every file the codec writer produced up to and including
    the `v0.1.0-duckdb2.0.0` artifact can carry them.
    - **EW's own reader is SAFE** (`StatisticsEvaluator` reads a min-above-max row group); **every other
      reader is not**, and upstream measured DataFusion 54 *"silently returning none of their rows"*.
      ⇒ **our DEFAULT read path is exposed** — `PROVIDER 'delta'` reads via DuckDB's `read_parquet`,
      which prunes on statistics, as do Spark and SQL Server PolyBase.
    - **BOUNDED TO THE CODEC ENGINE**: default-path data files are written by DuckDB's COPY under
      `native_write`, so EW's writer never runs on them; checkpoints are EW-written everywhere but the
      Delta action schema has no decimal/uint column.
    - ⚠ **`created_by` CANNOT IDENTIFY AN AFFECTED FILE** (released builds say just `EngineeredWood` on
      both sides of the fix), so the discriminator is provenance + schema. The remedy is REWRITING the
      table (`OPTIMIZE` does it) — a judgement call about real tables, not something a bump performs.
  - **⚠⚠ WHAT BROKE: `DeltaTableOptions.ParquetReadOptions.Filter` IS REFUSED NOW** — it would apply to
    every read of a data file, compaction and DML rewrites included, so a rewrite would silently drop the
    rows it excludes. Sixteen suites, ONE cause. The predicate rides `DeltaReadOptions.Filter` on the READ
    now (where it prunes files AND row groups), which every call site already passed it to.
    ⚠ **The trap in the fix: `FilterUseBloomFilters` defaults to FALSE and lived on the had-a-filter
    branch** — deleting that branch would have retired bloom refinement with no message. Set
    unconditionally now; it is the policy knob, not the predicate.
  - **⚠⚠ A FAILURE THAT STOPPED BEING LOUD: post-commit maintenance.** A version checksum, an interval
    checkpoint and log cleanup run AFTER the commit is durable, so EW stopped throwing on them and reports
    through `OnPostCommitMaintenanceFailure` instead — and **an unsubscribed callback reports nothing**.
    Now subscribed in `DeltaWriter.Options()` as a WARNING. Why it matters here: log cleanup deletes only
    what a checkpoint covers, so a table whose checkpoint keeps failing reclaims nothing and replays its
    whole log on every open — the ~10 ms/dead-commit, ~85 ms/active-file S3 pathology this file already
    measured, diagnosed as "Delta is slow". ⚠ SYNCHRONOUS by contract (an async lambda is `async void` and
    would end the process); NOT gated, because forcing a checkpoint failure needs the FS to fail on cue.
  - **⚠⚠ ISOLATION: `delta.isolationLevel` IS HONOURED NOW, and the "never weaker" rule exposed us.** EW
    never read the property, so a declared-`Serializable` table committed at `WriteSerializable`. ⚠ Our
    OWN layer was already right (`EffectiveSerializable` drives the row-level DV retry), so the accurate
    claim is narrow — for a table that DECLARES Serializable, our conflict CHECKING diverged from Spark
    under concurrency; a table declaring nothing is unaffected, since EW kept `absent = WriteSerializable`.
    - **A caller may now ask for a STRONGER level, never a WEAKER one** (`ArgumentException`, raised
      BEFORE the contention check so it cannot read as intermittent). We passed an explicit
      `WriteSerializable` at two `StartTransaction` sites, staking every write on OUR parser agreeing with
      EW's. ⇒ we pass **`null`** now and let EW read the property; asking for Serializable stays safe by
      construction, which keeps the ATTACH `isolation_level 'serializable'` working.
    - ⚠ The Serializable row-level check also got STRICTER (`EnsureNoDataChangeInResolvedLineage` throws
      and follows a file's lineage through `dataChange=false` rewrites). The two changes COMPOSE: such a
      table now both gets Serializable and gets the stricter check ⇒ more conflicts, absorbed by our OCC
      retry loops. Availability, not correctness.
    - ⚠ The `concurrentAppend`/`OpaquePredicate` passage in `delta-concurrency.md` does NOT reach us: it
      is about `DeltaTable.DeleteAsync(predicate)`/`UpdateAsync` and their delegate overloads, and we call
      NEITHER — our only `DeleteAsync` sites are filesystem deletes. Our DML composes the file-level
      staging APIs, whose read-set rule (*"exactly the files it rewrites"*) is unchanged.
    - ⚠ **ALL OF IT IS REASONED, NOT MEASURED — no suite can produce a concurrent commit.**
  - **⚠⚠ THE SWEEP THAT WORKS, because subject-reading demonstrably does not.** Classify a change by HOW
    IT WOULD FAIL: the compiler catches signature changes, the tiers catch behaviour on paths we exercise,
    and **nothing catches the rest** — a new OPT-IN hook, a flipped DEFAULT, a refusal on an untested path.
    ⇒ (1) **diff the PUBLIC SURFACE of the option records we construct** (`DeltaTableOptions`,
    `DeltaReadOptions`, `ParquetReadOptions`, `ParquetWriteOptions`) and read each new member's DEFAULT —
    mechanical and exhaustive where subject-reading is neither; (2) read the changed `*.md`, especially
    `doc/known-issues.md`, which is where EW keeps what is BROKEN; (3) SKIP the tests as a sweep.
    ⚠ The maintenance hook was IN the first subject grep's output and got skimmed past; the USER found it
    by reading `doc/delta-concurrency.md`, and the inverted-statistics entry came only from `known-issues`.
  - Gates: compile **zero**; EW `DeltaLake.Tests` **608/608, 0 skipped × 3 TFMs**; `DeltaLake.Table.Tests`
    **1345 passed / 124 skipped / 0 failed × 3 TFMs** (all skips under `Tests.Interop.*`, counted);
    hermetic **82/82 — 10082** and service **60/60 — 3586**, both IDENTICAL to the previous pin, with
    `verify_mssql_s3_polybase` at its full **263**.
  - ⚠ `WritePageIndex` now defaults TRUE (write side, checkpoints included) — covered for real by the
    polybase gate. `DataPageRowCountLimit` defaults to 20,000 rows and its gate passes **VACUOUSLY**: it
    only splits a row group above that size, and the interop tables are far smaller.
  - ✅ **`65a69a6` RETIRED A REFUSAL OF OURS — LIFTED 2026-10-24**: per-column parquet write options now
    translate logical → physical names, so `parquet_bloom_filter_columns` works on a column-mapped table.
    Gate `verify_with_options` §9c (234 -> 246) reads the FILES: filter on every `id` chunk and on no other
    column's, through a CTAS, a later INSERT and an UPDATE rewrite (`id`'s physical leaf found by its max).
- **⚠⚠ THE 2026-09-18 EW BUMP — `bab9a89 → e515a2b`, EIGHTY-THREE commits, still ZERO patches (a
  fast-forward; HEAD is exactly `upstream/main`'s tip, so the pin is fetchable by any clone). Mostly
  PARQUET, which is the area this file records as our silent-corruption history — but the exposure check
  says almost none of it reaches us.**
  - **WHAT WE ACTUALLY REFERENCE, established by grep rather than assumed: exactly ONE EW project,
    `EngineeredWood.DeltaLake.Table`.** We set NO `ByteArrayEncoding` and declare none of the new feature
    flags (`EWPARQUET0004` extended-precision timestamps, `EWPARQUET0005` PFOR), and we reference neither
    `EngineeredWood.Vortex` (34 files, a whole new area) nor Lance. ⇒ **`24d94d5` — the BREAKING
    "move FSST off encoding 11, which PFOR now claims" — is INERT for us**, and the standing rule that
    keeps it inert is unchanged: do NOT enable FSST/ALP/PFOR, they are unratified and contest encoding
    slots (the contention has now moved from slot 10 to slot 11).
  - **A FIX WE INHERIT AND SHOULD KNOW WE INHERIT: `5ae1421` — bit-packed values wider than 26 bits were
    SILENTLY TRUNCATED.** Fifth entry in the silent-corruption ledger, and this time on the fixing side.
    Also `1ec2b81` (float columns default to PLAIN, so every reader can decode), `42236b1` (a V1 data page
    honours the encoding options), `1ab4a7c` (ALP vectors bounded at the next offset, not the page end).
  - Gates: compile cost **ZERO** (the managed publish, which is what actually compiles EW, 0 errors);
    EW `DeltaLake.Tests` **593/593, ZERO skipped, × 3 TFMs** (was 575 — the suite GREW); EW
    `DeltaLake.Table.Tests` **853 passed / 114 skipped / 0 failed × 3 TFMs** (was 841/113 — grew too);
    hermetic **79/79 — 9672**, IDENTICAL to the previous pin, which is the behaviour-neutrality claim.
  - **THE FOREIGN-READER GATE PASSED, which is the half a smoke test cannot give you: service
    **59/59 — 3483**, also IDENTICAL to the previous pin, with `verify_mssql_s3_polybase` at its full
    **263**.** That suite is SQL Server reading, through a real EXTERNAL TABLE, parquet this EW wrote — and
    checkpoint content is exactly where our SQL Server interop has broken before (the 0-byte snappy chunk).
  - ⚠ STILL NOT COVERED, and neither CI tier can be it: a LIVE Fabric leg (OneLake write + read back by
    Fabric's own SQL endpoint, incl. through a checkpoint this EW wrote). The 2026-08-25 bump treated that
    as the gate neither tier can be; this bump has not had it.
- **⚠⚠ THE 2026-08-25 EW BUMP — `3a31d9e → bab9a89`, THIRTY-NINE commits, still ZERO patches (a
  fast-forward). The user's framing was "most parquet fixes and a few delta"; the DELTA FIVE are the ones
  that change our behaviour, because between them they add a FILE TO EVERY COMMIT, a new conflict class and
  a protocol declaration.** Full record: [docs/ew-master-migration.md](docs/ew-master-migration.md)
  §THE 2026-08-25 BUMP. `git ls-tree HEAD engineered-wood` remains the authority for the pin, not this prose.
  - **⚠⚠ WE NOW WRITE A `_delta_log/<version>.crc` BESIDE EVERY COMMIT** (`f54b269`,
    `DeltaTableOptions.WriteVersionChecksums` defaulting to **true**). MEASURED on a fresh table:
    twelve commits, twelve `.crc`, v0 included — and on the NATIVE provider too, so it is not codec-only.
    **Nothing of ours trips over it, checked rather than hoped**
    — our object-store discovery globs `*/_delta_log/*.json`, the local fast path tests
    `Directory.Exists(_delta_log)`, VACUUM's hidden-name rule excludes `_delta_log` because it begins `_`,
    and **`LogCleanup` already reclaimed `.crc` files before this bump** (it learned to during the retention
    work, while its own comment still said "nothing here writes one"), so they do not grow without bound.
    ⚠ The COST is one extra create-if-absent request PER COMMIT — ~180 ms on OneLake — on the WRITE path
    only. Left ON deliberately: the spec says SHOULD, delta-spark and kernel both do it, and being the odd
    writer on a shared table is the exact condition it exists to end.
  - **⚠⚠ AND IT EXPOSED A COERCION IN OUR OWN CHECKPOINTS — the FOURTH entry in the silent-corruption
    ledger.** `CheckpointWriter` wrote `m.Name ?? ""`, `m.Description ?? ""`, `m.CreatedTime ?? 0`,
    `t.LastUpdated ?? 0`, so **one table read back differently depending on whether the reader used the log
    or the checkpoint** — and nothing could see it, because nothing compared the two. A checksum IS that
    comparison, and delta-spark's `computedState` fails the WHOLE READ on a mismatch
    (`DELTA_STATE_RECOVER_ERROR`, which names nothing that is wrong; upstream saw a **600 s hang**).
    **OUR EXPOSURE IS REAL AND TRANSITIONAL, and reading the file is what BOUNDED it to two of the four
    fields:** a `.crc` we write carries `"metadata"` with **no `name` and no `description` key** (we never
    set either) while `createdTime` IS present — so those two are the disagreeing pair against a PRE-bump
    checkpoint that coerced them to `""`. Fixed upstream, so the
    window closes at each table's next checkpoint — default interval 10.
  - **⚠⚠ `ARROW:schema` IS NOW IN EVERY EW-WRITTEN FILE, CHECKPOINTS INCLUDED** (`56ad9d7`,
    `ParquetWriteOptions.WriteArrowSchema` default **true**) — MEASURED present in both a data file and the
    `.checkpoint.parquet`. ⚠ It is a FIXED PER-FILE cost — **480 bytes in a 949-byte two-column data
    file, half of it, and 4568 bytes on the checkpoint** — so noise on a large file and material on a small
    one, and EW writes ONE FILE PER INPUT BATCH, which makes single-row INSERTs the shape that pays it.
    DuckDB's own parquet reader reads both unchanged. ⚠ **Checkpoints are written by EW ON EVERY ENGINE,
    `native_write` included**, so
    this is not scoped to the codec provider — and checkpoint content is where our SQL Server interop has
    broken before (the 0-byte snappy chunk). `verify_mssql_s3_polybase` is the gate, which is why this bump
    is not believable on the hermetic tier alone.
  - **`95aa633` — OPTIMIZE, the metadata-only schema changes, `SetClusteringColumnsAsync` and the two
    domain-metadata writers now REBASE instead of making one attempt.** A single concurrent append used to
    fail an ALTER TABLE or throw away an OPTIMIZE that had already rewritten its whole candidate set.
    **We call two of the five** (`SET SORTED BY`, OPTIMIZE) and neither call site is a retry loop, so
    nothing of ours double-retries — the win is that our `ConcurrentModification` translation fires far less
    often. ⚠ Its new `ConflictType.DomainMetadataChanged` carries a ROW-TRACKING EXEMPTION that is
    LOAD-BEARING FOR US: our default table has row tracking on — measured on BOTH the codec and the native
    provider, whose v0 protocols are identical — and every commit adding files
    advances `delta.rowTracking`, so without it two ordinary concurrent INSERTs would conflict on a domain
    neither writer named.
  - **`7376d96`'s stated cost does NOT reach us** — our default create already declares `domainMetadata` in
    `writerFeatures` at v0 (measured), so there is no first-domain protocol upgrade to race; and our one
    `StageActions` call stages only `protocol` and `metaData`, never a domain.
  - **⚠ `a684678` — PRUNING ACTED ON LOSSY COMPARISONS, so a row group holding a match could be SKIPPED**
    with no error anywhere (upstream measured it on 2^53+1). **It reaches us** — `DeltaFilePruner` calls
    `StatisticsEvaluator.Evaluate` — though narrowly, since DuckDB normally casts a literal to the column's
    type at bind. A fix we inherit, not a risk we take on.
  - **THE EIGHT ALP COMMITS AND THE FOUR CLOUD-BACKEND COMMITS DO NOT REACH US, each established by one
    grep**: we set no `ByteArrayEncoding` at all, and `Fabricator.Delta` references
    `EngineeredWood.DeltaLake.Table` and nothing else (our S3/ADLS filesystems are our own). ⚠ **Still do
    not enable ALP or FSST** — both are unratified proposals contesting encoding slot 10, so either makes
    our parquet unreadable by Spark/DuckDB/PyArrow.
  - **⚠⚠ EW Table.Tests went `922/922` → `841 passed / 113 SKIPPED / 0 failed × {net10.0, net8.0, net472}`,
    AND THAT IS AN HONESTY FIX RATHER THAN A REGRESSION.** `8fc2d66`/`aa90d86` reclassify tiers that cannot
    run here from Passed to Skipped; the suite GREW (922 → 954 total). **Verified rather than assumed,
    because "81 fewer passing on a bump" is exactly the shape a real regression takes**: all 113 skips are
    under `…Tests.Interop.*` (the pyspark/delta-rs tier), counted. ⚠ The corollary is uncomfortable — **the
    previous bump's "922/922" was partly a VACUOUS PASS.**
  - **⚠⚠ LIVE FABRIC VALIDATION, and it is the gate NEITHER CI TIER CAN BE** — no tier writes to OneLake or
    is read by a foreign engine, which is exactly what this bump changes. dbt `lakehouse` target: a single
    200k CTAS **PASS** (5.86 s) and `load_a…d` at `--threads 4` **PASS=4/4** (13.1 s, a re-run so it also
    took the table-swap RENAME path); `.crc` confirmed landing on the remote root; **Fabric's OWN SQL
    analytics endpoint read all four tables — 800,000 rows, `sum(doubled)` = 39,999,800,000, the exact
    closed-form answer**; and, the leg that matters, **a table driven past the checkpoint interval ON
    OneLake and read back by Fabric THROUGH a checkpoint the new EW wrote — 59 rows / 30810, exact.** That
    shape is the one that broke last time checkpoint content changed under us (the 0-byte snappy chunk
    failed every SQL Server read that crossed a checkpoint).
    - **⚠⚠ THE FIRST READING WAS WRONG IN A WAY THAT LOOKS EXACTLY LIKE CORRUPTION — 55 rows / 18720
      against a truth of 59 / 30810 — and it was the Lakehouse SQL endpoint's ASYNCHRONOUS METADATA SYNC**,
      i.e. a stale-but-CONSISTENT snapshot at v5 that **converged to the exact truth after 45 s**. Reported
      at first reading it is a false data-integrity alarm; waved through as "probably lag" it is an unearned
      pass. **Poll to convergence and say which reading you took.**
  - **⚠ THE FABRIC WAREHOUSE dbt TARGET FAILED HERE, PRE-EXISTING rather than this bump — and chasing it
    is what found and FIXED the discovery defect (see the top-level entry under "Next up").** `dbt run
    --target fabric` died before any model with *"table_schema failed: 15871: 'managed_delta_table_forks'
    is not supported"*; dbt introspects before it builds. Split by hand: ATTACH succeeded,
    `fabricator_query` answered (52 rows from `sys.tables`), a TARGETED `w.dbo.load_a` returned **200,000**,
    and only `duckdb_tables()` — full ENUMERATION — failed. Three independent grounds that it was not the
    bump: this file had carried the identical error string since **2026-08-09** (two EW pins earlier); it
    fails in `table_schema` on a **SqlServer** catalog over TDS, where nothing EW does can change the T-SQL
    we send; and the service tier enumerates box SQL Server in dozens of suites and came back
    **54/54 — 2992** — same code, same call, different server. ⇒ **the cause was OURS all along**, and the
    target is now PASS=4/4.
  - Gates: compile cost **ZERO** (0 errors, 8 pre-existing unrelated warnings); EW Table.Tests as above;
    EW DeltaLake.Tests (the log/conflict/checksum layer, where the five delta commits land) **575/575, ZERO
    skipped, × 3 TFMs**; a codec smoke (5000 rows, UPDATE + DELETE) correct; hermetic **74/74 — 8003** and
    service
    **54/54 — 2992**, both IDENTICAL to the previous pin, which is the behaviour-neutrality claim.
- **THE 2026-08-20 EW BUMP — `2c51cd7 → 3a31d9e`, twelve commits, all parquet, zero patches. Full record
  moved to [docs/ew-master-migration.md](docs/ew-master-migration.md) §THE 2026-08-20 BUMP (2026-08-25);
  what is worth carrying here is the standing rules it was paid for.**
  - **⚠⚠ TWO of its twelve were SILENT WRITE CORRUPTIONS.** `69ed857` — a nullable column auto-split across
    row groups took its validity UNSHIFTED, so values SHIFTED on disk; **our data files were safe (one
    parquet file per ≤122880-row batch, never reaching the 1M `RowGroupMaxRows` default) and our CHECKPOINTS
    were not**, because `CheckpointWriter` builds ONE batch for the whole snapshot and its columns are
    heavily nullable by construction. `cbd0d0f` — a float/double dictionary keyed on VALUE not BITS, so a
    column holding both `+0.0` and `-0.0` lost the sign of whichever came second.
  - ⇒ **THE STANDING RULE: EW's parquet writer is where our silent-corruption history lives — treat a
    parquet release note as a data-integrity question, not a dependency bump.** Four entries now, and the
    2026-08-25 checkpoint coercion is the fourth.
  - ⚠ **Do NOT enable FSST or ALP** (unratified, both claim encoding slot 10) — the rule the 2026-08-25
    bump's eight ALP commits inherit.
  - ⚠ **EW `Parquet.Tests` reports 119 FAILURES and every one is the uninitialised `parquet-testing` corpus**
    (`DirectoryNotFoundException`), which we deliberately do not init (~½ GB); 818 pass. Verified by reading
    the failure reason, because "119 failed" on a parquet bump is exactly the shape a real regression takes.
  - ⚠ If `ParquetWriteOptions.WriteStatistics` (added there) is ever surfaced, it inherits the
    `parquet_bloom_filter_columns` bug: EW matches per-column maps against the PARQUET path, which on a
    column-mapped table — the DEFAULT — is the PHYSICAL name, so a logical-name list silently matches nothing.
- **The 2026-08-13 follow-on (`9d204d7 → 2c51cd7`) is TWO commits, zero compile cost, and one of them
  changes our concurrency behaviour**: **#146** gives `ExamineConcurrentAdds` Delta's third term (see the
  CLOSED divergence note further down — it is the one this file recorded and never chased), and **#147**
  ships XML documentation.
  - ⚠ **#147 puts 1.1 MB of `EngineeredWood.*.xml` into the managed payload** — six files with no runtime
    purpose, which ride into the single-file distribution artifact. With the 768 KB of `.pdb` already there
    that is ~1.6% of a 118 MB self-contained payload, so it is FLAGGED rather than fixed:
    `<AllowedReferenceRelatedFileExtensions>none</AllowedReferenceRelatedFileExtensions>` would drop both,
    but a packaging change does not belong in a dependency bump.
- **What retired the last patch:** our `WriteAsync`/`isBlindAppend` fix landed as **#137**. Verified by
  CONTENT at six surface points in `upstream/main`'s `DeltaTable.cs`, not by PR state.
- **Upstream then extended it TWICE, and #143 fixes a corruption OUR patch made reachable**:
  `rebaseSafe: isBlindAppend != false`, so a declared-false append is no longer rebased onto a newer
  version and re-committed verbatim. #144 teaches the *inference* to read a `cdc` action as positive
  evidence of a read (matters when we READ another engine's log, not when we write).
- **⚠ THE BUMP EXPOSED A DEFECT OF OURS, and the compile cost was ZERO — 14 commits, 0 errors, no new
  warnings, which is exactly the state in which a bump looks finished.** Both OCC retry loops
  (`DeltaCatalog.FlushDeferredFilesAsync`, `DeltaGlobalTableFunction.WriteAsync`) caught EVERY
  `DeltaConflictException` and REPLAYED the same already-written data files — so #143's new
  `RebaseUnsafe`/`Replan` ("rebuild, do not replay") was swallowed and the corruption reopened one layer
  up. Fixed with `when (… && isBlindAppend != false)` on both. **Pre-existing, not caused by the bump**
  (EW used to rebase silently); what the bump added is the signal. **REASONED, NOT MEASURED** — no suite
  can produce a concurrent commit.
- **⚠ TO OFFER A PATCH AGAIN**: `git -C engineered-wood remote add fork <cmettler url>`, cut a FRESH
  `fabricator-patches-v<n>` off `upstream/main`, push it to the fork, and point `.gitmodules` url+branch
  at the fork while the set is non-empty. A pin nobody can fetch breaks every clone, and release tags pin
  EW shas forever. The v1/v2/v3 lineages are DEAD — never merge into one.
- **⚠ A CONSTRAINED DELTA TABLE IS NOW *INSERT-ONLY* — MEASURED 2026-08-12, and my first two write-ups of
  this were both wrong.** #136/#138/#139/#140 make EW evaluate CHECK constraints and invariants and compute
  generated columns, where it used to REFUSE every write to such a table. I first recorded *"nothing changes
  for us"* (the `constraintsEnforcedByCaller` opt-in defaults to false), then *"a capability gain worth
  revisiting"*. The truth is narrower than the second and much larger than the first, and only running it
  showed that. Gate: `verify_delta_tblproperties` §8 (102 → **132**).

  | statement | on a table declaring `delta.constraints.*` |
  |---|---|
  | `INSERT` | **works**, and a violating row is refused BY EVALUATION (*"CHECK constraint … is violated by a row being written"*) |
  | `UPDATE` | **REFUSED**, even when the post-image would satisfy the constraint |
  | `DELETE` | **REFUSED**, though a delete has no post-image to check at all |
  | `CREATE OR REPLACE` | works — and **copies the declaration forward** |

  - **The mechanism is `SupportsExternalDataFileCommit`, which STOPPED LYING** (#140 found it reported
    `true` for a constrained table while the commit refused — sending a caller off to write files it could
    not commit). We read it in FIVE places, all fallback gates; the false now steers an INSERT off the
    streaming external-commit path onto EW's `WriteAsync`, where rows exist to be checked. Our UPDATE/DELETE
    are COMPOSED from file-level staging APIs (`StageDataFilesAsync`/`CommitDataFilesAsync`) which are handed
    finished files, so EW refuses them — the honest answer and the safe direction.
  - **⚠ THE `created_by` PROBE DOES NOT DISCRIMINATE, and I ran it and nearly believed it.** Under
    `native_write` BOTH paths hand the file writing to DuckDB's COPY, so a constrained and an unconstrained
    table both report `DuckDB`. The discriminator is the Debug log: `delta stream-write … deferred` (external
    commit) vs `delta write … mode=Append` (`WriteAsync`). **The file WRITER is not the COMMIT PATH.**
  - **⚠ AND IT WAS A ONE-WAY DOOR — FOUND AND CLOSED (2026-08-12).** `set_tblproperties` commits through
    `CommitDataFilesAsync` with an **EMPTY file list**, and EW applies the refusal to the CALL rather than to
    the rows — so a constrained table rejected EVERY property edit, **including the one that removes the
    constraint**. Escape was DROP + re-create (a REPLACE copies it forward). Fixed by passing
    `constraintsEnforcedByCaller: true` on the two metadata-only commits (`SET TBLPROPERTIES`, `SET/RESET
    SORTED BY`), where the claim is **VACUOUSLY TRUE** — zero rows are written, so nothing can violate
    anything. ⚠ Legitimate ONLY while the file list is empty; on a call that writes files it would be a claim
    we cannot support, and a wrong one poisons the table for every later reader. Mutation-tested: reverting
    it dies at exactly the unset, after 124 assertions pass. The violating-INSERT assertion EARLIER in the
    section is its positive control — the property is declared through the very call that now asserts
    enforcement, so a leak into the row-writing paths would show up there.
  - **⚠ TWO UPSTREAM OBSERVATIONS worth offering**, both from the same root (the refusal keys on the CALL,
    not on whether rows exist): a commit writing **zero data files** cannot violate a row constraint, and a
    **DELETE** produces no post-image either. Neither can poison a table. The UPDATE refusal is right in
    general — but our composed path HOLDS the post-image batches before writing files, so a public way to
    evaluate a table's constraints against batches (EW has `DeltaConstraintEnforcer`, `internal`) would let us
    assert honestly instead of being refused.
  - We never CREATE such a table (`CHECK` on CREATE is unsupported); the case this serves is a
    **Spark-authored** table, and the gate declares the constraint the way Delta itself stores it — a
    `delta.constraints.<name>` property.


