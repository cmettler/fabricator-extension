# Known limitations and unverified claims

**Purpose.** One place that answers *"what does not work, and what have we claimed without proving?"* Written
because those answers were scattered across four documents and a commit message, which made the state
unreadable even to the people who produced it.

**⚠ SCOPE — read this or you will misuse the page.** It covers **storage, concurrency and transaction
behaviour**, plus diagnostics for those. It is **NOT an exhaustive list of the extension's limitations** — the
per-area docs in the index own theirs (SQL Server type mapping, DAX, Fabric API coverage, the distribution
SKUs…). **Absence from this page does not mean "no limitation".**

**How to know what DOES work.** The test tiers, not this page. `scripts/run-suites.sh hermetic` (70 runs /
7478 assertions) and `service` (50 / 2028) are the standing answer, and they fail on a skip, so a green run
means the suites genuinely ran. ⚠ Those numbers go stale; the FLOORS in `scripts/run-suites.sh` are the
authority, and its comments record what each raise bought. Anything they cover works on the substrates they cover — which is
**single-writer** local plus, in the service tier, real SQL Server and MinIO.

---

## 1. Measured — these do not work

| # | limitation | evidence |
|---|---|---|
| 1.1 | **A local WINDOWS path is single-writer only.** Concurrent writers lose commits SILENTLY | 6 processes × 3 INSERTs × 50 rows ⇒ **400 of 900 rows landed, 500 lost, every process exited 0.** `fabricator_fs_write_probe` reports `EXCLUSIVE_CREATE` succeeding on an EXISTING file and `MoveFile` overwriting its target, so neither commit primitive is conditional. **Root-caused 2026-08-08 and it is UPSTREAM'S, not ours or the platform's** — DuckDB's Windows `LocalFileSystem` never maps `EXCLUSIVE_CREATE` to Win32 `CREATE_NEW`, so the flag is silently dropped ([duckdb-upstream-issues.md](duckdb-upstream-issues.md) §4). Full record: [delta-transactions.md](delta-transactions.md) §8.5. **⚠ FIXED UPSTREAM IN DuckDB 2.0 (`v2.0-cyanoptera`) AND NOT BACKPORTED TO THE 1.5 LINE** — verified by content 2026-10-20 (`CREATE_NEW` appears zero times in `v1.5.6`'s `local_file_system.cpp`), so this row stays live for every 1.5.x build we ship, 1.5.6 included. **On the 2.0 line FIXED 2026-10-31** — the
commit is also published atomically there (temp file + move without replace), and measuring it found a DML bug that
affected EVERY multi-writer root: autocommit UPDATE/DELETE resolved their row ids against the latest version instead
of the scanned one and could change ANOTHER writer's rows, silently (§8.5b of delta-transactions.md; 8 processes:
400/400 rows, 2000/2000 after the fix) |
| 1.2 | Same shape on **`s3://` with no NAMED secret** | 8 of 48 commits landed, 40 silently lost ([delta-transactions.md](delta-transactions.md) §8.3) |
| 1.3 | Same shape on **`abfss://` with no NAMED secret** | 41 of 48 landed, six of the seven losses silent (§8.4) |
| 1.4 | **`fabricator_fs_write_probe` can report the commit guard as WORKING when it tested nothing** — it fails in the UNSAFE direction | Aimed at a path whose parent does not exist, `exclusive_create_existing_fails` reads `true` ("put-if-absent works") because the exclusive open threw for a MISSING DIRECTORY. Confirm `create_directory` and `write_create` are both `true` before believing the verdict. §8.5a |
| 1.5 | **A CREATE-plus-data is NOT atomic — it lands as TWO versions, in a transaction AND in plain autocommit.** v0 = `protocol`+`metaData` (an EMPTY table), v1 = the data, so a concurrent reader can observe the empty table. ⚠ **THE FAILURE HALF OF THIS ROW WAS FIXED ON 2026-08-17 and the row said otherwise until then** — it used to read "a failure of the data write leaves an empty committed table behind a statement the user saw fail", which is no longer true of the shape it was written about | `_delta_log` inspected directly for both shapes: `BEGIN; CREATE; INSERT; COMMIT` (via `FlushCreateTransactionAsync`) and a plain **autocommit `CREATE TABLE … AS SELECT`**. §7.1. Not a protocol limit — Delta permits `protocol`+`metaData`+`add` in v0 — but an engineered-wood API-shape one: `StartTransaction` and `CommitDataFilesAsync` are both INSTANCE methods, so "a transaction that creates its table" is inexpressible, which is why the VERSION COUNT is unchanged. **What changed is the ORDER**: an autocommit CTAS on `native_write` (the `PROVIDER 'delta'` default) now writes its data files BEFORE touching the log (`DeltaWriter.TryCreateFilesFirst`), so a failed data write leaves a folder with no `_delta_log` — not a table to any reader — instead of an empty committed one. MEASURED both ways, 3 runs each, one variable: 2M-row CTAS failing at row 1.9M ⇒ before **1 commit file**, after **0**. Residual window: the two ADJACENT log writes, with no data movement between them. Gate `verify_delta_ctas_ordering` §3 |
| 1.6 | **`CREATE TABLE IF NOT EXISTS t AS SELECT …` leaves 1.5's empty table** — correct per its own semantics, but it means the `IF NOT EXISTS` spelling never recovers the orphan | The working recoveries are `CREATE OR REPLACE TABLE … AS SELECT` and a `DROP TABLE` + CREATE. A **plain** `CREATE TABLE … AS SELECT` no longer keeps the old data silently — it now ERRORS (see the note below), so it does not recover the orphan either, but it says so |
| 1.8 | **A `CREATE TABLE` inside `BEGIN … COMMIT` is IMMEDIATE, so a concurrent session sees an EMPTY table for the transaction's life, and a ROLLBACK whose drop FAILS leaves that empty table behind.** Accepted deliberately (it buys ALTER + DELETE on a table created in the same transaction, both of which used to throw) | Pinned by `verify_delta_catalog_transactions` §28/§30 (v0 present mid-transaction, one version, no data commit) and by the rollback sections (folder gone afterwards, with a positive control that it existed first). The drop is best effort BY DESIGN — rollback is already the failure path — and a failure is logged naming the path. ⚠ It can also lose a concurrent writer's rows if someone INSERTed while the table was visible. Rationale + the six build corrections: [delta-transaction-hoist.md](delta-transaction-hoist.md) §3, §4.3 |
| 1.7 | **A change feed built from a BUFFERED append carries NULL row identity, where the same statement in AUTOCOMMIT carries real ids.** The two paths disagree: autocommit writes NO `cdc` action for an append and lets the reader infer it from the `add` (which carries `baseRowId`/`defaultRowCommitVersion`); the buffered path writes a `_change_data` file whose `__delta_row_id` / `__delta_row_commit_version` are **NULL**, and a present `cdc` file SUPPRESSES the inference | `_delta_log` + the change parquet inspected directly on a `change_data_feed true, row_tracking true` catalog: three autocommit `INSERT`s ⇒ `cdc=0` each; `BEGIN; INSERT; COMMIT` ⇒ `cdc=1` with both identity columns NULL beside an `add` carrying `baseRowId:0`, `defaultRowCommitVersion:1`. **Invisible from SQL** — `delta.changes` projects only `id, val, _change_type, _commit_version, _commit_timestamp`, so no query distinguishes them. It is a file-layer fidelity gap and **currently LATENT in every shipping consumer**: Delta's `CDCReader.cdcReadSchema` (read at `v4.0.0`) returns the LOGICAL schema plus exactly `_change_type`/`_commit_version`/`_commit_timestamp`, and the materialized row-tracking columns are hidden physical columns named through configuration keys, so `table_changes()` cannot surface them; our own `delta.changes` does not project them either. ⚠ It is also UNRECOVERABLE rather than merely absent — a `cdc` action carries no `baseRowId`, so a reader has nothing to compute from once a change file exists for that version (inference works only via the `AddFile`). ⇒ fix it as a fidelity task; do NOT describe it as user-visible today. Fix + the trap in the seemingly cheaper alternative: [delta-transaction-hoist.md](delta-transaction-hoist.md) §6 |
| 1.21 | **`COMMENT ON` reads back, but a comment changed OUT OF BAND is not picked up until the catalog cache is refreshed.** Also **refused on Fabric Warehouse / the Fabric Lakehouse SQL endpoint / Synapse dedicated** (no extended properties), on a provider-declared VIEW, and on the DAX provider | ⚠ **THIS ROW USED TO SAY `COMMENT ON` WAS WRITE-ONLY AND THAT NOTHING READ A COMMENT BACK.** The read-back was built 2026-09-08 (`duckdb_tables().comment` / `duckdb_columns().comment`), so that half is GONE and the row is rewritten rather than deleted — the characterization test which pinned `comment IS NULL` is likewise REPLACED, in `verify_comment_on_mssql` §5, because falsifying it is the change announcing itself. What remains is staleness: a comment rides `table_info`, i.e. entry materialization, so it is as fresh as the cached ENTRY — `fabricator_refresh_cache()` or a re-ATTACH picks up a foreign change, and a write through the catalog is visible at once (both cache layers are invalidated, and each is mutation-tested: dropping the host's entry eviction kills both suites at their first read-back row, dropping the provider's database-wide comment cache kills the SQL Server one only, with Delta green at 53 as the control). ⚠ A Delta TIME-TRAVEL (`AT`) entry reports no TABLE comment — its schema comes from `GetSchemaAt`, which does not carry `description`, and reporting the CURRENT comment on a historical entry would be a wrong answer rather than a missing one. **MEASURED UNOBSERVABLE from SQL**, which is why it is recorded here as an internal asymmetry rather than as something to work around: AT entries are cached separately and are NOT enumerated (`duckdb_tables()` shows exactly ONE row for a table referenced with an AT clause), so nothing reads an AT entry's comment. It becomes real only if AT entries ever gain a metadata surface. ⚠ The warehouse refusal is still **UNMEASURED** on those engines |
| ~~1.13~~ | **FIXED 2026-10-26: the buffered deletes are staged copy-on-write on a table without deletion vectors (engineered-wood #525), so this now works there, in one commit.** Remaining: deleting a row inserted in the same transaction still needs deletion vectors. Original entry: **A `MERGE INTO` carrying two or more `UPDATE`/`DELETE` actions is REFUSED on a Delta table with `deletion_vectors=false`.** The price of correctness, not a gap: such a merge is FUSED so its actions cannot invalidate each other, and fusing requires deletion vectors. A merge with at most ONE `UPDATE`/`DELETE` (with or without an `INSERT`) is unaffected and still works on such a table | ⛔ **What it replaced was SILENT DATA DESTRUCTION.** Measured on a ONE-FILE non-DV table `(1,10)(2,20)(3,30)(4,40)` with conditional deletes of id1 and id3: survivors were **`2, 3`** — id3 NOT deleted and **id4 DESTROYED**, exit 0. Cause: both actions consume rowids captured from the merge's ONE join scan, and while they committed separately a copy-on-write DELETE renumbered every row after the one it removed, so the other action's captured `(fileOrdinal, position)` named a different row. Strictly positional, which is why it hid — every earlier test put the rows in SEPARATE files, so the rewrite renumbered nothing, and both tiers were GREEN through it. **Fixed** by forcing such a merge to buffer (execution-time mark, never plan time — prepared plans outlive transactions). ⚠ The count is over `UPDATE`/`DELETE` ONLY: an `INSERT` addresses no existing rows and commits last, and counting it was measured to REFUSE the most common shape (`UPDATE` + `INSERT`) on a non-DV table where it had always been correct — the same boundary [DuckLake documents](https://ducklake.select/docs/stable/duckdb/usage/upserting), except that DuckLake refuses two such actions outright where we fuse them. Gated by `verify_merge_into.test` §11/§11b and **mutation-tested** (disabling the forcing reproduces `2, 3`). Deletion vectors are ON by default. **SQL Server is immune** to the underlying hazard (rowid = a PK VALUE, stable under any rewrite, measured against both corrupting shapes) and is therefore NOT forced at all: the forcing is gated on `HasVirtualRowId()`, i.e. on row identity being a TRANSIENT (file, position) address rather than a key value. That gate was added after MEASURING that forcing on SQL Server refused a 2-action merge into an identity-equipped EXTERNAL table (the pre-existing "storage-side DML cannot roll back with an explicit transaction" guard) for no correctness benefit |
| 1.9 | **An AUTOCOMMIT `MERGE INTO` on Delta is NOT atomic — it produces ONE COMMIT PER ACTION** (measured: two for update+insert, three with a delete), so a concurrent reader can observe the update without the insert. Inside `BEGIN … COMMIT` the buffer fuses them into ONE commit | `_delta_log` counted directly on both shapes and pinned by `verify_merge_into.test` §3 (explicit txn: baseline 2 → **3**) and §3b (autocommit: baseline 2 → **4**). The final DATA is correct either way — only atomicity differs. Instrumented (`FABRICATOR_LOG_LEVEL=Debug`), the two modes are structurally different rather than merely differently-timed: **explicit** stages every action into ONE shared engineered-wood `DeltaTransaction` (`pending.HeldTxn ??=`, keyed per DuckDB-transaction × table) and commits once; **autocommit** commits three times by THREE mechanisms — the DV delete commits directly with NO `DeltaTransaction`, the merge-on-read UPDATE creates its own short-lived one, and the INSERT still routes through the txn buffer (autocommit still has an implicit DuckDB transaction) so it is flushed LAST, after the delete and update. Consequences pinned alongside: the change feed of the fused form is exact and single-version (§5) while the autocommit one is SPLIT across versions (§12), and `commitInfo.operation` reads `TRANSACTION` for the fused commit versus `DELETE`/`UPDATE`/`WRITE` per action (§13) — so **nothing we write ever reports `operation = 'MERGE'`**, which matters to any consumer keying on that string. Not a MERGE-specific defect: a merge is several DML operators and the transaction decides how many commits they cost. **Guidance: wrap a merge in an explicit transaction whenever atomicity matters** — subject to 1.12. |
| ~~1.12~~ | **FIXED 2026-10-26: the buffered deletes are staged copy-on-write on a table without deletion vectors (engineered-wood #525), so this now works there, in one commit.** Remaining: deleting a row inserted in the same transaction still needs deletion vectors. Original entry: **A MERGE carrying an UPDATE or DELETE action is REFUSED inside a transaction on a table with `deletion_vectors=false`, while the SAME statement WORKS in autocommit.** So adding `BEGIN … COMMIT` to gain atomicity can cost you the statement — the two modes differ in CAPABILITY, in the opposite direction from 1.9's guarantee | Measured on a `deletion_vectors=false` table, both directions, with a positive control: autocommit UPDATE+INSERT succeeds (6 rows, checksum verified) and a DELETE action succeeds via copy-on-write; the same merge under `BEGIN` fails with *"UPDATE inside an explicit transaction requires deletion vectors on the table (this table has them disabled) — run it in autocommit (copy-on-write), or COMMIT first"*, leaving the table unchanged. Pinned in BOTH directions by `verify_merge_into.test` §11. **Inherited, not MERGE-specific** — it is the plain buffered UPDATE/DELETE requirement, which is the point of the lowering — and it bites only where deletion vectors were switched OFF (they are on by default) |
| 1.10 | **`INSERT … ON CONFLICT` does not work on ANY provider** — it fails at BIND, and it is unrelated to the MERGE support that now exists | Measured both spellings: with a conflict target ⇒ *"The specified columns as conflict target are not referenced by a UNIQUE/PRIMARY KEY CONSTRAINT or INDEX"*; without one ⇒ *"There are no UNIQUE/PRIMARY KEY constraints that refer to this table"*. Cause is upstream of the merge: DuckDB 1.5.x REWRITES `INSERT … ON CONFLICT` into a MERGE keyed on a unique constraint (`Binder::Bind(InsertStatement&)` → `GenerateMergeInto`), and `FabricatorTableEntry::GetStorageInfo` returns an empty `TableStorageInfo`, so DuckDB finds no uniqueness to conflict on. **On Delta the refusal is also semantically CORRECT** — Delta enforces no unique constraint on user columns, so there is genuinely nothing to conflict against; making it "work" there would mean claiming a guarantee the format does not provide. On SQL Server a real PK/unique index exists, so the remaining work is in `GetStorageInfo`, NOT in the merge hook. Use `MERGE INTO`. Pinned by `verify_merge_into.test` §10 so a change reads as deliberate |
| 1.14 | **A buffered DML transaction CONFLICTS with a concurrent metadata change, while a buffered APPEND does not** — so `BEGIN; DELETE …; COMMIT` fails with *"the table moved from version N while the transaction was open and the concurrent changes do not commute (Concurrent commit M changed the table metadata.)"* if anything edits table properties or the schema in the window, and the transaction is rolled back. Correct per the Delta spec; the ASYMMETRY is the surprising part | Measured on both engine legs with controls, and the cause is where each path's commit base comes from: Delta conflicts on a concurrent `metaData` UNCONDITIONALLY (reads are not consulted, so even a blind append is examined), and the rule fires only over the commits between the commit's BASE version and the version attempted. A buffered **append** opens the table FRESH at COMMIT, so that range is EMPTY; a buffered **DML** holds a `DeltaTransaction` created at STATEMENT time, so it is not. Same table, same isolation, same `delta.set_tblproperties` — only the base differs. Not new at the engineered-wood 0.3.0 pin: the pre-bump `ConflictChecker` carried the identical rule. **What to do:** retry the transaction, or do the property edit outside the write window. Gate `verify_delta_catalog_transactions` §41, mutation-tested. A concurrent `ALTER TABLE … ADD COLUMN` against a buffered append is also measured — it COMMITS and the pre-change file's rows read the new column as NULL, which is Delta schema evolution; ⚠ that argument covers ADD COLUMN and is UNEXAMINED for a type change. **⚠ THE MIRROR HALF ARRIVED 2026-08-13 with engineered-wood #146 and tightens the OTHER direction**: under `write_serializable` (our catalog default) a transaction that ITSELF changes metadata now examines concurrent blind appends too, where it used to exempt them — Delta's third gate term, `case WriteSerializable if !currentTransactionInfo.metadataChanged`. So `BEGIN; ALTER TABLE t ADD COLUMN c INT; INSERT …; COMMIT;` racing someone else's plain append can now conflict. Safe direction and Delta parity; ⚠ REASONED, NOT MEASURED — sqllogictest is sequential, so no gate can produce the concurrent commit. Full record: [ew-upstream-0.3.0-analysis.md](ew-upstream-0.3.0-analysis.md) §4b.2 and [ew-master-migration.md](ew-master-migration.md) §THE 2026-08-12 PIN ONTO UPSTREAM §7a |
| 1.16 | **A DuckDB transaction is NOT a read-consistency boundary over an attached SQL Server catalog.** `BEGIN; SELECT count(*) FROM t; SELECT count(*) FROM t; COMMIT;` returns DIFFERENT answers if another session commits an insert between them — on box **and** on Fabric Warehouse. **⚠ SINCE 2026-08-09 THERE IS AN OPT-IN THAT FIXES IT: `SET mssql_read_isolation='snapshot'` (or the `read_isolation` ATTACH option), measured 4 → 4 while the writer committed a fifth row.** It stays OFF by default because it holds a connection and an open transaction for the DuckDB transaction's life, plus a growing tempdb version store — and on a no-MARS engine (Fabric/Synapse) it BUFFERS every read with no spill: **MEASURED 83 MB peak working set streaming vs 471 MB for a 389 MB result**, i.e. a ceiling of the largest single result the transaction reads. The row below describes the DEFAULT | Measured 2026-08-09 with a verified concurrent committer, three configurations: box `mssql_mars=false` + RCSI + read-only txn **3 → 4**; box MARS on with the transaction having already written, so both reads ran `pinned` inside ONE `SqlTransaction`, **4 → 5**; Fabric Warehouse (default) **3 → 4**. **Two independent causes, and on box both apply**: (a) reads never pin — the `TxnState` is created by `BeginWrite`, so a transaction that has not written has no server-side transaction at all and each scan takes a fresh pooled connection (independent of MARS, which only decides whether an *existing* pin is reused); (b) READ COMMITTED is statement-scoped and **RCSI does not change that** — it makes reads versioned per statement, not per transaction, which is exactly what the 4 → 5 row proves. ⚠ **No knob**: `BeginWrite` uses `ServerProfile.DefaultWriteIsolation`, and `isolation_level` / `SET mssql_isolation_level` are read only by `InOutBind` (table-in-out sessions). ✅ Pinning the reads DOES suffice on Fabric, **measured live 2026-08-09** on a Fabric Warehouse: control 3 → 4, `read_isolation 'snapshot'` **4 → 4** while a second process committed a fifth row (the table held 5 while both reads returned 4), both reads on one pinned connection. This line previously read *"UNKNOWN and untestable through our routing today"* — true until the opt-in made two reads share a Fabric connection. **Workaround:** materialise once into DuckDB (`CREATE TEMP TABLE … AS SELECT`). Full record: [transactions.md](transactions.md) §5.2 |
| 1.17 | **Nor is a single STATEMENT a read-consistency boundary on box SQL Server without RCSI.** One statement referencing a table twice can report two different states of it, and a single scan can return a FRACTION of one committed transaction. `SELECT (SELECT count(a) FROM t), (SELECT count(pad) FROM t)` returned **150000 and 155000** with another session committing 5000 rows mid-statement. Two fixes: enable database-level `READ_COMMITTED_SNAPSHOT` (a DBA action), or **`SET mssql_read_isolation='snapshot'`** — the opt-in of 1.16 fixes this too, without RCSI, because it pins in autocommit as well and puts every scan of a statement in ONE transaction-scoped snapshot (measured 3/3, vs 6/6 divergence without it; costs a BEGIN/COMMIT round trip per statement). Fabric / Synapse-serverless are immune (snapshot-isolated by construction — **MEASURED live 2026-08-09**: the same shape that diverges 6/6 on box returns 155000/155000 there, with the concurrent commit proven inside the window and the table going 155000 → 160000) | Measured 2026-08-09, 12 trials with a verified concurrent committer. **Without RCSI: 6/6 diverge — 3/3 with the scans `pooled` AND 3/3 `pinned`**, so pinning does NOT help: MARS is interleaved-serial, giving the scans one SESSION while each stays its own server STATEMENT, and READ COMMITTED is scoped to the statement. **With RCSI: 6/6 agree**, in both routings, including a 12.4 s scan that did not pick up a commit landing 2.7 s into it. ⚠ Three diverging trials picked up **2036 / 2376 / 3770** of the writer's 5000 rows — torn *within* one scan, so this is not something scan-to-scan coordination on our side could fix. ⚠ **It is NOT the `mssql_materialize=false` opt-out** — a plain `SELECT` is never marked by `MaterializeOwnScans` (called only from `PlanInsert`/`PlanCreateTableAs`), so this is the DEFAULT configuration; and `materialize=false` demands the other prerequisite, `ALLOW_SNAPSHOT_ISOLATION`, which does not cover it. ⚠ RCSI's guarantee is per scan-START instant, so a plan that starts its scans at different times (hash-join build then probe) reopens the spread. **Workaround:** RCSI, or materialise once into DuckDB. Full record: [transactions.md](transactions.md) §5.7 |
| 1.15 | **With `mssql_mars=false` on box SQL Server, a scan of a table the open transaction has already written CANNOT RUN — it is REFUSED (since 2026-08-09; before that it HUNG, unbounded and with no error).** The capability limit is unchanged and inherent: with MARS off the scan takes a separate connection and would wait on locks only its own transaction can release, which it cannot do while blocked on the scan — a self-deadlock SQL Server's monitor cannot see. What changed is that you get an immediate message naming the table and the four remedies (turn MARS back on, enable RCSI, set mssql_read_isolation, or COMMIT first) instead of a process that never returns. Not limited to reading and writing the same catalog in one statement. ⚠ **`SET mssql_read_isolation='snapshot'` LIFTS it** (2026-08-09) — and by a different mechanism than the others: it does not make the pooled read safe, it stops the read being pooled at all (the scan joins this transaction's own connection, drained and serialized). Gated as the load-bearing observable in `verify_read_isolation` §2/§3. Reachable only by explicitly forcing MARS off on box: `auto` (the default) leaves MARS on there, and Fabric/Synapse are immune because they are snapshot-isolated by construction | Measured 2026-08-09 as a four-cell A/B over one script, capped at `mssql_command_timeout=15` purely to observe it (the default is **0 = infinite**). `mars=off` blocks whether `mssql_materialize` is true or false; the same script with `mars=on` completes, and with `mars=off` + database-level **RCSI** completes — so the routing is the cause and RCSI the remedy. **The blocking query was the BIND-time throwaway `SELECT * FROM t`** that every scan opened to read its Arrow schema (`PopulateReturnSchema`): it carried no scan spec, so it was a plain pooled READ COMMITTED read and neither the `materialize` nor the `snapshotRead` route applied to it. ⚠ **Since 2026-08-09 that probe asks for SCHEMA ONLY (`WHERE 1 = 0`) and no longer blocks — but the limitation STANDS, because the block simply moves to the EXECUTION scan, which is still an unversioned pooled read.** Re-measured after the change: same shape, same timeout, one query later. So the cause is the pooled-unversioned routing, not the probe. ⚠ Consequently **`mssql_materialize=false` asks for the wrong prerequisite on box** — `EnsureSnapshotIsolationAllowed` demands `ALLOW_SNAPSHOT_ISOLATION`, which covers only the execution scan; the bind scan needs RCSI. Full trace + evidence table: [transactions.md](transactions.md) §5.1 "the bind-time schema scan"; the refusal is §5.5. ⚠ **The refusal is PRECISE, not blanket** — it fires only for tables this transaction wrote, so reads of other tables inside the same write transaction are unaffected (gated by `verify_read_write_same_catalog` §7's positive control). ⚠ **And it is INCOMPLETE in the safe direction**: a write issued through raw `fabricator_exec` names no table we can see, so a scan of a table written that way is not refused and still hangs. ⚠ An uncommitted `ALTER` is refused **even with RCSI on** — row versioning does not version metadata, so Sch-M blocks a reader at every isolation level; the blocking query there is the bind-time schema probe, and exempting it was measured to reproduce the original hang. |
| 1.18 | **A buffered append that READ the table no longer retries an OCC conflict — it surfaces one.** `BEGIN; INSERT INTO t SELECT max(id)+1 FROM t; COMMIT;` used to reopen at the new latest and re-commit silently when a concurrent writer took its version; since 2026-08-12 it fails and the statement must be re-run. ⚠ **REASONED, NOT MEASURED** — no suite can produce a concurrent commit, and the window is microseconds | The retry was **replaying rows computed against a snapshot that had since moved**: the data files are already written when the flush runs, so nothing in the retry loop can recompute them, and the reopened commit lands a row derived from the OLD `max`. No error, wrong row. engineered-wood **#143** closed the same thing one layer down (a declared-`false` append is no longer rebase-safe there, surfacing as `RebaseUnsafe`/`Replan` = *"rebuild, do not replay"*); both of our OCC loops caught every `DeltaConflictException` and swallowed it, so the fix was to stop retrying when we declared `isBlindAppend: false`. **Pre-existing, not caused by the engineered-wood bump** — EW used to rebase internally and commit the same stale rows with no signal at all. ⚠ It costs the reopen that clears a concurrent `metaData` conflict (1.14) for this one shape, accepted because replaying is wrong there too. ⚠ The read set is per TABLE, so an unrelated read does not disable the retry — but within one table it is over-broad in the conservative direction (`BEGIN; SELECT * FROM t; INSERT INTO t VALUES (1); COMMIT;` loses the retry although the rows depend on nothing). That over-application is Delta's own: `isBlindAppend` is defined on the TRANSACTION. Autocommit is unaffected (it records no reads, declares nothing, and keeps retrying). Full record: [ew-master-migration.md](ew-master-migration.md) §THE 2026-08-12 PIN ONTO UPSTREAM §4 |
| 1.19 | **A Delta table declaring `delta.constraints.*` (or a column invariant, or a generated column) cannot be UPDATEd on the default (deletion-vector) path: the merge-on-read `UPDATE` is REFUSED.** `INSERT` is ENFORCED (a violating row is rejected, nothing committed), `DELETE` works on both table shapes, and on a `deletion_vectors false` table the copy-on-write `UPDATE` is ENFORCED on its post-image. The case it serves is a **Spark-authored** table, since `CREATE TABLE … CHECK (…)` is deliberately unsupported here | Measured 2026-08-12, re-measured 2026-11-04 with engineered-wood `b644f50` (#648 lets DELETE through, #649 makes `UpdateRowsAsync` evaluate the post-image). Today: satisfying `INSERT` lands; violating `INSERT` fails with *"CHECK constraint 'delta.constraints.pos' (id > 0) is violated by a row being written. No data was committed."*; `DELETE` succeeds with and without deletion vectors; copy-on-write `UPDATE` commits a legal post-image and refuses a violating one with the same message as the INSERT; merge-on-read `UPDATE` fails with *"…this write path cannot evaluate it against the rows; write rejected."* even when the post-image satisfies the constraint. **Cause:** our merge-on-read UPDATE writes the post-image files itself and commits them through file-level staging APIs, so engineered-wood has no rows to check and refuses — the safe direction. Until 2026-11-04 DELETE (both shapes) and the copy-on-write UPDATE were refused too. ⚠ `CREATE OR REPLACE` works and **copies the declaration forward**, so it is not an escape. **Workaround:** attach with `deletion_vectors false`, do the UPDATE from Spark, or drop the constraint first. Gate: `verify_delta_tblproperties` §8. Full record: [ew-master-migration.md](ew-master-migration.md) §THE 2026-08-12 PIN ONTO UPSTREAM §6 |
| 1.11 | **`UPDATE … SET col = DEFAULT` is REFUSED** (all providers) — write the default value explicitly | It used to CORRUPT rather than refuse, which is why the refusal is gated rather than merely noted. The operator reads each SET value out of the child chunk at the position the bound expression names; a `DEFAULT` contributes NO column to the binder's projection, so the old positional read shifted every later SET value by one. **Measured before the fix** on `(a BIGINT DEFAULT 99, b BIGINT, c INTEGER)`: `SET a = DEFAULT, b = 5` SUCCEEDED and committed `a=5, b=0` (b got the rowid) where the correct answer is `a=99, b=5`; where the shifted types differ instead, it raised an INTERNAL error and **fatally invalidated the database**. Gate: `verify_delta_catalog_update.test` (the refusal, that the refused statement changed nothing, and a positive control that ordinary multi-column UPDATE still works), mutation-tested |
| 1.22 | **`information_schema.columns.column_default` reports a LITERAL default only.** A SQL Server column whose default is an expression — `getdate()`, `newid()`, `CONVERT(...)`, `(1)+(2)` — reads back as NULL, i.e. indistinguishable from a column with no default at all. Delta reports NO defaults at all | ⚠ **A DECISION, not a shortfall, and the safe half of a choice with no safe middle.** A default on a DuckDB `ColumnDefinition` is not display metadata: `bind_insert.cpp`'s `ExpandDefaultExpression` SUBSTITUTES it for a column an INSERT omits. For a literal that is the value the server would have applied anyway; for `getdate()` it would be the CLIENT's clock instead of the server's — a silently different row — and for a function DuckDB does not have, a bind error on a statement that works today. There is no "report it but stop the binder using it": display (`duckdb_columns`, `pragma_table_info`, the CREATE-SQL renderer) and semantics (`bind_insert`, `bind_create_table`, the Appender) read the SAME field. So the host keeps only what DuckDB parses as a single CONSTANT — the line DuckDB draws for itself in `transform_alter_table.cpp`. ⚠ Withholding COSTS NOTHING at INSERT time: with nothing reported the server applies its own default, which is measured and gated (`verify_alter_default` §5 asserts a withheld `getdate()` column still gets the server's clock). Delta reports none because engineered-wood implements no part of the column-default writer feature — the same reason the write side refuses there. Two mutants, each killed at its own row: honouring a non-constant dies on the withheld row, dropping the cache invalidation dies on the out-of-band row beside it |
| ~~1.23~~ | **FIXED 2026-09-10 by making it a SETTING, because it is not solveable as a policy — user-decided.** The defect: an explicit `NULL` written into a SQL Server column that HAS a default was replaced by that default, so a caller who deliberately wrote NULL got a different value, silently. **`mssql_keep_nulls` now DEFAULTS TRUE** (a NULL is written as NULL) with a `keep_nulls` ATTACH option beside it. ⚠ What REMAINS, and it is the reason no policy can be right: `VALUES (…, DEFAULT)` on a column whose default is an **EXPRESSION** now stores NULL instead of the server's value | **MEASURED with a control that isolates the write path**: through the catalog, `VALUES (4, NULL, NULL)` stored `10` and a `getdate()` timestamp while the byte-identical statement as plain T-SQL through `fabricator_exec` stored `NULL, NULL`; and a COPY of a CSV with a BLANK field stored `99`. Cause: INSERT/CTAS/COPY stream through `SqlBulkCopy`, which without `KeepNulls` replaces a source NULL with the destination default. **⚠⚠ WHY A SETTING RATHER THAN A FIX:** DuckDB's binder collapses an explicit NULL and an explicit `DEFAULT` keyword into the SAME typed NULL before our sink sees the chunk (`ExpandDefaultExpression`), so nothing at this layer can tell them apart — TRUE serves the explicit NULL, FALSE serves `DEFAULT`-on-an-expression-default, and there is no third option (by the time `PlanInsert` runs the substitution has already happened). ⚠ **An OMITTED column is unaffected by either value** — DuckDB's `column_index_map` leaves it out of the batch entirely, so it never becomes a NULL to replace and the server applies its own default; measured on both values, including for a withheld default. ⚠ A `DEFAULT` on a LITERAL default works under either value, because the column-default read-back (1.22) reports it and DuckDB substitutes it itself — so 1.22 genuinely shrinks the affected set. Gate: `verify_keep_nulls` (68), three mutants each killed at its own section. ⚠ **An earlier note here claimed `KeepNulls` "would break the omitted-column case" — that was WRONG** (inferred from `ExpandDefaultExpression` without checking which caller reaches it) and is what made this look unfixable for a day |
| 1.24 | **An object the provider cannot DESCRIBE is omitted from the catalog listing** — most commonly an **INVALID view** on SQL Server (one whose underlying table or column has been dropped or renamed), but equally a table the principal cannot read or one whose types do not map. It is skipped with a WARNING in `duckdb_logs`; a DIRECT reference still fails, loudly | **The alternative is what this replaced, and it was worse in three ways (user-reported against a production database, fixed 2026-09-11).** Enumeration used to FAIL: `duckdb_tables()` segfaulted — MEASURED on 3 runs in 4 over a catalog of 20 invalid views — because SQL Server's error **208 names the object that is MISSING, which for an invalid view is the REFERENT, not the view**; the host read that as "this view is absent" and ERASED it from the catalog *while the enumeration was iterating the map it erases from*. Two use-after-frees (the freed node's key was also still being used as the erase argument) plus a wrong answer about a live object. ⚠ **A listing is what dbt and every BI tool run BEFORE they do anything**, so a single broken view made the whole catalog unusable. Now: 208 is classified by ASKING the server whether the object itself exists (`OBJECT_ID`, one round trip on the failure path only), enumeration tolerates a per-table failure, and a direct reference reports SQL Server's own message naming the real culprit instead of "does not exist". ⚠ An undescribable object therefore cannot appear in `duckdb_tables()` / `information_schema.tables` at all — a catalog entry needs columns — which is the residual limitation; the WARNING is what keeps it from being silent. Gate: `verify_invalid_objects` (36) |
| ~~1.25~~ | **FIXED 2026-09-12.** A `LIMIT` satisfied BEFORE a streaming in-out operator was pulled again used to fail with `Invalid Error: resource deadlock would occur` — `SELECT … FROM my_inout(…) LIMIT 1` — on `fluid_query_inout`, the first-party global in-outs and every provider-declared `_each`. ⚠ It was never "any bare `LIMIT`": over a 4-row input `LIMIT` 1/3/4 failed and **`LIMIT 10` was fine**, because the operator is then pulled again, hits END and releases; `ORDER BY … LIMIT` was fine for the same reason (a pipeline breaker drains it to END first), which is why no suite caught it | **The operator holds its gate across a `HAVE_MORE_OUTPUT` return and releases it only on its NEXT invocation, so an early-stopped pipeline ABANDONED the tenure and the finalize hook then blocked on it.** Fixed by releasing from the in-out's LOCAL STATE DESTRUCTOR — no new primitive, no thread-identity assumption, `FinishEof` untouched. ⚠⚠ **THE FIRST ATTEMPT WAS STRICTLY WORSE THAN THE BUG AND IS WORTH KNOWING ABOUT:** having `FinishEof` recognise and ADOPT its own tenure fixes only the case where the finalize hook runs on the holding thread — MEASURED to be the MINORITY (`verify_plugin_fluid`: 15 calls, `owns=1` **zero** times) — and converts the rest from a loud `EDEADLK` into a silent HANG (that suite hung at 400 s where it had merely failed). It was built, measured and reverted. ⚠⚠ **THREE MEASUREMENTS MADE THE DESTRUCTOR THE RIGHT PLACE**, and the second is what avoided a concurrency-primitive swap: a local state dies BEFORE `OperatorFinalize`; it dies ON THE THREAD THAT TOOK ITS OWN LOCK (so `unlock()` there is legal, since a `std::mutex` may only be unlocked by its owner); and `FinishEof` runs on a FOREIGN thread. ⚠ Gate: `verify_global_functions` 178 → **189**, one mutant dying at the `LIMIT 1` row after 178 pass — and its LOAD-BEARING row is the FOREIGN-THREAD case (a `LIMIT` over a parallel `UNION ALL`), because every single-branch probe was green while the first attempt hung. Full record: [fluid-templating.md](fluid-templating.md) §37.5-§37.7 |
| ~~1.20~~ | **WITHDRAWN 2026-08-22 — there was no defect. The raw loadable loads fine in a stock DuckDB 1.5.5 wheel; what crashed was MY TEST VENV.** Kept as a row rather than deleted because the methodology lesson is worth more than the row was: **before recording a defect seen in a local environment, verify the environment is the one users have.** | Bounded by loading a CI-BUILT artifact (the v0.0.11 windows Standalone asset) on this machine — it segfaulted too, which excluded our build tree — and then in a FRESH venv holding only the official `duckdb==1.5.5` wheel, where **both** the CI artifact and our local loadable load and report `0.0.11`. The culprit: the probe venv had duckdb pip-installed **from a local source tree** (`direct_url.json` = `file:///.../scratchpad/pyduck`, a `project(duckdb_python)` checkout), so its engine is a different build of the same version — 41,451,008 bytes against the official wheel's 37,374,464, and `Requires-Python >=3.11` against `>=3.10`. A version MATCH with an ABI MISMATCH is exactly a crash at load. ⚠ Note the sequence of my own errors: probe -> record a limitation -> narrow it twice -> discover it was never real. The CI evidence that made me downgrade it was right, and still not the same thing as bounding it. ⚠ Consequence worth keeping: dbt-duckdb and the notebook flow are UNAFFECTED, and `pyarrow` was tested and exonerated |
| ~~1.26~~ | **FIXED 2026-09-15, hours after it was recorded.** `UPDATE … SET <a LIST / MAP / nested column>` was refused on the Delta provider with *"unsupported filter value type List"* — a message naming a FILTER although it was the SET value. It now works, on BOTH update paths | **The refusal was never a property of the format or of the writer — it was a CLR round trip.** Both UPDATE paths boxed every SET value and rebuilt an Arrow array from the boxes, and neither ladder (`ReadScalar` out, `BuildArray` back) had a list case. ⚠ The round trip exists for ONE real job, which the code states: a target-type conversion, so an incoming INT32 or a differently-united timestamp still lands as the column's declared type. So the fix is to do it only when there IS something to convert — when the incoming Arrow type already matches the target STRUCTURALLY, the array is handed through. ⚠⚠ **The two paths needed DIFFERENT fixes and fixing one alone would have been the worse outcome**: autocommit rebuilds a column (a passthrough), while an explicit transaction MERGES new values with untouched rows row by row in `BufferUpdateRows` (a concatenate + take). Same statement, and it would have worked outside a transaction and failed inside one. ⚠ Names are compared loosely on purpose — Arrow labels a list's child `item` and the parquet spec calls it `element`, so two faithful converters describing one `VARCHAR[]` disagree on a LABEL while the layout is identical; `ArrowTypeCompare.SameType` takes a `namesMatter` flag because CDC drift detection wants the opposite answer. ⚠ `BuildArray` still has NO list case, deliberately: a list needing a genuine conversion is REFUSED rather than silently rebuilt through boxes. Gate: `verify_update_set_columns` §7 (both paths, with the untouched rows as the control) and §8 (NOT NULL still enforced — the check used to ride that boxing) |
| ~~1.27~~ | **FIXED 2026-09-21.** Projecting any column other than the first from `fabricator_host_query` / `fabricator_host_exec` / `fabricator_scan` wrote it into the wrong output slot — INTERNAL error and an invalidated database when the types differed, a **segfault** when they did not. Three missing `projection_pushdown` flags. One-line repro, the corrections to the first diagnosis, and why reading could not find it: [§1.27 in full](#127-fixed-2026-09-21--projecting-a-column-that-is-not-the-first-on-three-host-table-functions) |
| ~~1.28~~ | **FIXED 2026-10-24.** On SQL Server, the ROW-ID UPDATE, DELETE and INSERT … RETURNING bound every timestamp with SqlClient's inferred legacy `datetime` (≈3.33 ms). Against a `datetime2` column that ROUNDED a written value (`.123456` stored as `.1233333`, and RETURNING echoed the rounded value) and made a DELETE/UPDATE KEYED on a `datetime2` column match NOTHING — the statement reported 0 rows and left the row in place, with no error. Pinning `datetime2` everywhere is NOT the fix: a legacy `datetime` stores `.127` as `.1266667`, so a `datetime2` key compares unequal (measured 0 rows where a `datetime` parameter matches 1). Each value is now bound as its column's declared type (`datetime` / `smalldatetime` / `date`, otherwise `datetime2`), read once per statement on its own connection. | `verify_dml_pushdown_mssql` §11 (22 assertions), two mutants each killed at its own row: the old inference at the `datetime2` SET read-back, a blanket `datetime2` at the legacy-`datetime` key DELETE. ⚠ The predicate DML shortcut never had it: TIMESTAMP is off its exact-type list, which is exactly why those statements take this path |
| ~~1.32~~ | **FIXED 2026-11-04.** An autocommit `UPDATE` on a Delta table with an IDENTITY column (`id BIGINT AS (0)`) failed on both paths, any column: engineered-wood wants a write to such a table to say its identity values are already there (`identityValuesPreGenerated`), and a post-image keeps its row's value. Now said; an `UPDATE` that SETS the identity column is refused, as Spark does, because the high-water mark would not follow and a later INSERT would issue the value again. Inside `BEGIN … COMMIT` it was refused ("run it in autocommit") until 2026-11-05; it works there now too, and with it every MERGE with a `WHEN MATCHED THEN UPDATE` (gate `verify_delta_catalog_identity` -> 171). Still refused inside a transaction: an UPDATE of rows the same transaction inserted (every table), an identity UPDATE after an ALTER in the same transaction, and UPDATE on IcebergCompat tables or tables with CHECK constraints / invariants / generated columns. | Found while bumping engineered-wood (its #654 fixed the same hole in its own `UpdateAsync`); the refusal was in the previous pin too, so it is not the bump. Gate `verify_delta_catalog_identity` (40 -> 66, deletion vectors on and off); without the fix it dies at the first UPDATE, without the refusal at `SET id`. |

**On 1.5 — what protects you today.** Two mechanisms now, and the second was built on 2026-08-17.

**(a) Structural, and it was always the stronger half.** Every reachable SCHEMA failure fires BEFORE v0, because
the Arrow→Delta conversion is a *precondition* of the create (`OpenOrCreateAsync` cannot be called without a Delta
schema). Two measured, both leaving no table behind: a `TIMESTAMP_NS` column and an `INTERVAL` column.

**(b) The DATA write now precedes the log — the residue (a) could not cover.** An autocommit CTAS on
`native_write` writes its parquet first and creates+commits after (`DeltaWriter.TryCreateFilesFirst`), so a
storage / permission / disk-full / network failure during the write leaves a folder with **no `_delta_log`**,
which is not a table to any reader. **This residue used to be "reasoned, not measured — injecting it was not
attempted"; it is now MEASURED in both directions** by injecting a mid-stream source failure (`error()` at row
1.9M of 2M), 3 runs each: create-first left **1 commit file** (the empty committed table), files-first leaves
**0**, and a fresh ATTACH discovers nothing. Gate `verify_delta_ctas_ordering` §3.

**What is left, and what it is NOT.** The window is now between the two ADJACENT log writes (create, then commit)
with no data movement in between, and it is unchanged for the two paths (b) does not cover: an EXPLICIT
transaction (its create is immediate by design — row 1.8) and the CODEC engine. ⚠ **The codec engine is
nonetheless clean on a SOURCE failure** — measured, and it refutes what the plan for (b) predicted: it
materializes the whole stream before creating, so it leaves no folder at all. See §7.1.

**⚠ Once v0 lands we still do NOT compensate, and that is deliberate.** Only a commit CONFLICT is handled, by
retrying. `RollbackTransaction` reclaims DATA FILES and cannot help — `DiscardBufferedFiles` opens the table to
do its work, so it presupposes the table exists. **A version-checked delete is not the fix**: measured
2026-08-04, deleting v0 under a concurrent v1 makes the table unreadable (*"Delta log is incomplete: version 0 is
missing …"*), and deleting the whole FOLDER destroys the other writer's data irreversibly. ⚠ The objection is
AUTHORITY, not atomicity — `DROP TABLE` is the same unconditional recursive folder delete and we ship it, so "a
recursive delete can partially complete" rules nothing out. What separates them is consent: DROP destroys a table
the USER NAMED, with the user present, and re-running it finishes a partial one; the compensation would infer
destruction from a failure WE caused, with a third-party victim who ran only an `INSERT`. The safe primitive is
deleting the files you WROTE by name (`DiscardDataFilesAsync`, which refuses anything a fresh log references) —
that needs no authority beyond our own write — and (b) is what makes it available, since the folder is no longer
a table when the write fails. **Not built: the orphan parquet is left in place**, which a retry simply ignores
(fresh GUID names, and only its own files are referenced). Detail: [delta-transactions.md](delta-transactions.md) §7.1.

**FIXED 2026-08-04, and it was BROADER than the row that used to sit here — the shared C++ layer never
checked `ERROR_ON_CONFLICT` at all.** A plain create reached the provider as an ordinary create, so
`FabricatorSchemaEntry::CreateTable` handled `REPLACE_ON_CONFLICT` (drop first) and `IGNORE_ON_CONFLICT`
(forward the flag) and passed everything else straight through. On Delta, `OpenOrCreateAsync` then simply
OPENED the existing table, so **both** spellings succeeded while doing nothing:

- `CREATE TABLE t AS SELECT …` — no rows written, exit 0, the OLD data kept. Measured with a positive
  control: over a 10-row table, `… AS SELECT range(2)` left **10 rows**, while the same shape on DuckDB's
  own catalog errored.
- `CREATE TABLE t (a INTEGER, b VARCHAR)` — no error, and the **declared schema silently ignored** (the
  table kept its original columns). This half was NOT in the original write-up; it surfaced only from
  running both shapes rather than reasoning about the CTAS one.

Now refused with DuckDB's own `CatalogException::EntryAlreadyExists`, so the message and its structured
`ENTRY_ALREADY_EXISTS` extra-info match every other DuckDB catalog. `OR REPLACE` and `IF NOT EXISTS` are
untouched. Gates `verify_delta_catalog_write` (+12, engine-doubled) and `verify_ctas_text_type` (+8),
both mutation-tested.

**⚠ THE MECHANISM IS NOT WHAT IT LOOKS LIKE, and the two symptoms have DIFFERENT OWNERS.** `PhysicalPlanGenerator::CreatePlan(LogicalCreateTable &)` (`duckdb/src/execution/physical_plan/plan_create_table.cpp:37`) probes for an existing entry and, when one is found and the conflict action is not REPLACE, routes the statement to a bare `PhysicalCreateTable` — **discarding the child plan, i.e. the SELECT.** Proven directly: `EXPLAIN CREATE TABLE IF NOT EXISTS m AS SELECT * FROM range(1000000)` over an existing table prints a physical plan of `CREATE_TABLE` alone, with no scan in it. So **"no rows written" was DuckDB's plan downgrade, not the provider swallowing a write** — the write was never planned. Only "no error" was ours: `PhysicalCreateTable` calls `schema.CreateTable(...)`, which is the check that was missing.

Two consequences worth keeping. **`mode = Overwrite` was never even reached in the broken shape** — `overwrite = createTable || replace` (`DeltaCatalog.cs:2039`) lives on the `begin_bulk` path under `FabricatorPhysicalCreateTableAs`, and the downgrade bypasses that operator entirely; so it is not merely "correct given DuckDB should have rejected first", it is off the path. And **one check covers BOTH the plain CREATE and the CTAS** not by luck but by DuckDB's design: it delegates the conflict decision to the catalog and funnels both spellings into the operator that asks the catalog.

**The scope question that row left open is now SETTLED, and the answer is not uniform.** SQL Server was
never in the dangerous half — its own `CREATE TABLE` rejects a duplicate, so no write was ever lost there;
the user simply got the raw provider error (`2714: There is already an object named …`), which reads as a
SQL Server problem rather than an ordinary catalog conflict. It now reports the catalog error like Delta.
**DAX is structurally exempt** — its provider refuses CREATE outright. So the silent data-keeping was
Delta-only, while the confusing message was shared; one fix covers both.

The existence oracle is `GetOrCreateEntry`, deliberately, not a bare `table_types_` lookup: a table can
exist without being in the discovered name list, because an ATTACH `table_filter` bounds ENUMERATION only
and that path fetches by name. Pinned by the gate creating its conflict against a table that exists on
storage and has NOT been read through the attach.

**Where concurrent writers DO work, measured** (each number from its own run — do not merge them):

- **OneLake / `abfss://`** — 16 writers × 20 commits ⇒ **320/320**, with **19 OCC retries**, which is what proves
  the commit guard was actually under test rather than the writers having serialized.
- **`s3://` with a NAMED secret** — 48/48, versions interleaved across writers.
- **`abfss://` with a NAMED secret** — 48/48, likewise interleaved.
- **Fabric fuse mount** — three runs of 16 × 20, **960 attempted commits, 249 real collisions, zero lost**; one
  run after the `EEXIST` classification fix gave 90 collisions and 320/320. Correct, but ~2.8× slower per commit
  than abfss, so prefer abfss for concurrent writers on performance grounds, not correctness.

⚠ **A green multi-writer run with ZERO collisions measures nothing** — it is indistinguishable from writers that
happened to serialize. Check the retry/collision count before believing one.

### 1.x Delta time travel across a schema change — FIXED 2026-08-13 (kept: the shape of the failure)

`SELECT * FROM t AT (VERSION => n)` over a table whose schema changed after *n* used to raise
`Binder Error: Referenced column "extra" not found in FROM clause`. **Fixed**; recorded because the fix took
two layers and fixing one alone was measurably WORSE than the bug.

- **Layer 1 — the bind-time schema probe.** `schema_factory` sent a hardcoded `{"schema_only":true}` carrying
  no AT, and was built ~20 lines BEFORE the clause was recorded on the bind data, so the plan was typed at
  LATEST. Now `BuildSchemaOnlySpec(at_unit, at_value)`, with the `at_clause` block moved above it.
- **Layer 2 — the catalog entry.** `SELECT *` expands from the TABLE ENTRY, whose `ColumnList` also came from
  latest. `LookupEntry` now passes `GetAtClause()` to `GetOrCreateEntry`, which builds an entry whose columns
  are the as-of schema, sourced from the SCAN (schema-only + AT) so the entry and that scan's return schema
  come from ONE describe and cannot disagree.

⚠ **Layer 1 alone turned a clean binder error into `INTERNAL Error: Vector::Reference used on vector of
different type` followed by `FATAL Error: database has been invalidated`** — a 3-column expansion meeting a
2-column scan. That half-fix was built, measured and reverted before the second layer existed. A recoverable
error is worth more than a partial fix.

⚠ **AT entries live in their OWN map, never in `entries_`.** The context-taking `Scan()` iterates
`table_types_` (names) and so cannot see them, but the **context-free `Scan(CatalogType, callback)` overload
walks `entries_` DIRECTLY** and would enumerate them — a second row per time-travelled table in
`duckdb_tables()`/`information_schema.tables`. Time travel is a property of a table REFERENCE, not of the
catalog. Gated.

⚠ **`ADD COLUMN` CANNOT TEST LAYER 1** — it appends, so the as-of schema is a PREFIX of latest and the two
agree positionally. A build with the probe's AT removed passed the whole ADD-COLUMN gate. `RENAME COLUMN` is
what separates them (the as-of schema differs by NAME, not length), so the suite pins **ADD → layer 2,
RENAME → layer 1**, each mutation-tested at its own section. `verify_delta_catalog_time_travel` 49 → **98**.

**Write paths cannot reach an AT entry**, and that is DuckDB's grammar rather than a check of ours: `ALTER`,
`INSERT`, `UPDATE` and `DELETE` with an `AT` clause on the target are all **parser errors**, since `AT` is
valid only on a table reference in a `FROM`. That matters here — an AT entry carries a historical
`ColumnList` against a live table handle, so a write through one would be silent corruption. The useful shape
does work: `CREATE TABLE restored AS SELECT * FROM t AT (VERSION => 1)`.

### 1.z The materialized ROW-TRACKING columns carry NO parquet field id — in OSS Delta too (measured)

MEASURED on Fabric Spark 4.1.1.5.5 (delta-spark), row tracking + column mapping `id`, after an `UPDATE`. The
contrast is INSIDE ONE FILE, which is what makes it conclusive:

```
part-00000-8c2f0d75….snappy.parquet          ← the UPDATE's post-image file
  col-7e449cc7-…               field_id: 1
  col-da059730-…               field_id: 2
  _row-id-col-93fe8e5c-…       field_id: null
  _row-commit-version-col-…    field_id: null
```

**Why**: column mapping stamps `delta.columnMapping.id`/`.physicalName` into each **schema field's** metadata,
but the materialized row-tracking columns are not schema fields at all — they are hidden physical columns
named by the table PROPERTIES `delta.rowTracking.materializedRowIdColumnName` /
`…materializedRowCommitVersionColumnName`, generated UUID-suffixed at enablement and resolved BY NAME. In
`id` mode ids are allocated from `delta.columnMapping.maxColumnId` and recorded in the schema, so a non-schema
column has nowhere for one to live. Note the two naming schemes visible above — `col-<guid>` (mapping) beside
`_row-id-col-<guid>` (property).

⚠ **Only 1 of the 3 files carries them.** A rewrite MATERIALISES the ids it must preserve; plain appends do
not. So a probe of an append-only table measures an absence, not an answer — the `UPDATE` is load-bearing.

**Consequence on 1.5**: `read_parquet(schema = map {<field id>: …})` was unusable on ANY row-tracking Delta
table, whoever wrote it, because of the `No default expression in FieldId Map` assertion
([duckdb-upstream-issues.md](duckdb-upstream-issues.md) §1) — which is why the full batched form used
`union_by_name`.

**On DuckDB 2.0 (measured 2026-10-24)** that assertion is gone, and a NAME-keyed map composes with
`file_row_number`, so the full form now declares a name-keyed `schema` map instead (`TryFullForm`). What still
holds: an id-keyed map cannot reach these columns at all, because they carry no id — so an id-mode scan that
needs a materialized row-tracking column (or the rowid) stays off the batched forms. A PLAIN id-mode projection
does batch since 2026-10-24, keyed by field id — structs too, via id-keyed `children`; only a list/map holding a
struct stays per file (`verify_delta_batched_read` §16). **Where they sit was measured too, and it matters for the 2.0 field-id mapper's silent-NULL
defect ([duckdb-upstream-issues.md](duckdb-upstream-issues.md) §11):** Fabric Spark writes them LAST, row id
before commit version, in both mapping modes — and one rewrite file carried only `_row-id-col-…`. delta-spark's
source, engineered-wood's writer and our native writer agree. ⚠ Fabric's Spark (runtime 2.0) does not know
`delta.enableIcebergCompatV3` at all — the one feature under which delta-spark stamps Iceberg's reserved field
ids on these columns.

### 1.y ⚠ Fabric Warehouse time travel CANNOT span a schema change — a provider limit, not ours

MEASURED live 2026-08-13. `OPTION (FOR TIMESTAMP AS OF …)` at an instant before an `ALTER` is refused by the
server:

```
12516: The TIMESTAMP in the query (2026-08-13T17:21:19.110) is before the object was last changed
(with ALTER). Specify a TIMESTAMP at or after the last ALTER time (2026-08-13T17:21:25.143).
```

So Fabric never returns an as-of schema that differs from current — it declines instead. Nothing to fix on
our side, and it is why §1.x is a DELTA-only concern.

⚠ **box / Azure SQL temporal is different again and also needs nothing**: SQL Server keeps the history
table's schema identical to the current one and propagates `ALTER` to it, so `FOR SYSTEM_TIME AS OF` can only
ever return the CURRENT shape (older rows read NULL for a later-added column). Three providers, three
behaviours — which is why the entry takes its columns from the provider's own as-of describe rather than from
any rule in the host.

---


### ~~1.27~~ FIXED 2026-09-21 — projecting a column that is not the first, on three host table functions

Kept because the shape of the diagnosis is worth more than the fix, and because **the version of this
entry written before the root cause was found was wrong in three places** — each wrong in the direction
of making it look smaller and narrower than it was.

**THE ROOT CAUSE, one sentence:** `fabricator_host_query`, `fabricator_host_exec` and `fabricator_scan`
never set `TableFunction::projection_pushdown`, while the `ArrowStreamScan` they share fills the output
chunk by walking `output_column_ids` and writing slot *k* from `output_source_pos[k]` — which is correct
only when DuckDB has **narrowed** the chunk to the projected columns. Without the flag DuckDB returns a
**full-width** chunk while still reporting the needed subset in `column_ids`, so the *k*-th needed column
lands in slot *k*: the wrong slot for any projection that is not a prefix from 0.

**The repro is one line, and it has nothing to do with filters, Fluid or decision tables:**

```sql
SELECT b FROM fabricator_host_query('SELECT 5 AS a, ''x'' AS b');
-- before: INTERNAL Error: Vector::Reference used on vector of different type … database invalidated
```

| shape | before | after |
|---|---|---|
| `SELECT *` | ok | ok |
| `SELECT a` (the FIRST column) | ok | ok |
| `SELECT b` (second, different types) | INTERNAL error, **database invalidated** | ok |
| `SELECT b` (second, SAME types) | **SEGFAULT (exit 139)** | ok |
| `SELECT c, b` (out of order) | broken | ok |
| `SELECT count(*)` (empty projection) | ok | ok |

> **⚠⚠ THE FIRST WRITE-UP SAID "every same-type case passes VACUOUSLY". THAT WAS WRONG, AND IT IS THE
> correction worth carrying:** a same-type subset does not pass, it **segfaults** — `Vector::Reference`
> accepts the wrong column when the types agree, and the slot that was never written is read afterwards.
> So the two failure modes are an invalidated database and a dead process, and the *type mismatch* was
> merely the louder of the two. "Passes vacuously" was inferred from the absence of an error message in a
> pipeline that had already died.
>
> **⚠⚠ IT WAS ALSO NOT A FILTER BUG, AND THE FILTER MODEL WAS INNOCENT.** The original report came through
> `fluid_query` with `WHERE region = 'EU' AND (age IN (18,21) OR age IS NULL)`, and the flip test — the
> message naming whichever pair of types the two columns had — made "a filter value is read at the wrong
> index of the staged constants batch" look certain. It was not: the disjunction is *dropped* from the
> conjuncts while its constants stay staged, so the emitted statement references a **subset** of the
> staged columns, and that is all the OR ever contributed. Dumping the statement showed the indexes were
> **correct** (`region = idx:1` against a `[Int32, String]` batch, rendering `CAST(v1 AS VARCHAR)`).
>
> **⚠⚠ AND ONE OF MY OWN INTERMEDIATE READINGS WAS AN ARTEFACT OF THE PROBE.** A first dump piped through
> `tr ',' '\n'` split the statement mid-item and appeared to show `region` referencing `v0`, the integer —
> which "confirmed" the stale-index theory. Printing the conjuncts properly showed the opposite. *A probe
> whose output you reformat can manufacture the very finding you are looking for.*

**⚠ WHY IT SURVIVED:** `SELECT *` and `SELECT <first column>` both work whatever the bug does, because
position 0 maps to slot 0 — and those are what every existing test and almost all real usage do. Every
other `ArrowStreamScan` registration in the tree already set the flag; `fabricator_query`'s carries the
comment *"arrow_ingest maps requested columns; required"*, so this exact defect had been found and fixed
there once and these three were missed.

**⚠ HOW IT WAS FOUND, since reading did not do it:** four passes of reading the filter model, the mapping
and the ingest all concluded the code was correct. One env-gated `Printer::Print` at the mapping site
settled it in a single run — `out_cols=2[INTEGER,VARCHAR] … output_column_ids=[1] output_source_pos=[1]`,
i.e. a two-wide chunk being filled at slot 0. *To establish what a code path actually does, instrument
it.* This page already said so for a different bug.

**Gate:** `test/verify_host_query.test` (the projection section, +17 → 124), with `SELECT *` and
`SELECT a` kept as the controls. Two mutants, each killed at its own row: removing the `host_query` flag
dies at the mixed-type row, removing the `fabricator_scan` flag dies at the `publish()` row.
⚠ The third flag (`fabricator_host_exec`) is **ungated** — it has one column, so only the empty
projection differs and a mutant removing it survives. It is set for the contract, not for a test.

---
### ~~1.29~~ FIXED 2026-10-26 — a native-written Delta file recorded every BOOLEAN's maximum as `false`

**What went wrong.** The native write path (`PROVIDER 'delta'`'s default, DuckDB's own parquet writer) builds the
Delta `add.stats` from DuckDB's `RETURN_STATS`, which reports a boolean's bounds as `0` / `1`. The conversion
compared the text with `"true"` only, so EVERY file with a boolean column recorded `maxValues: false` (and
`minValues: false`). Any reader that prunes on the log then skipped the file for `col = true`:
`SELECT count(*) FROM t WHERE flag = true` answered **0** where 15 rows matched, with no error. Measured on our own
scan (both engines — the codec reader prunes on the same log); Spark and SQL Server's PolyBase prune on the same
statistics and are presumably misled the same way (not measured). `WHERE flag` (bare) and `flag = false` were
unaffected, and a PARTITION column was never affected (its value lives in `partitionValues`, not in the stats).

**How old.** At least as old as the previous engineered-wood pin — measured there with the same result, so the
shipped builds carry it. The engineered-wood codec WRITER was never affected.

**⚠ EXISTING TABLES DO NOT HEAL.** The wrong bound is in each file's `add` action. A table written before the fix
keeps it until its rows are rewritten. ⚠ `OPTIMIZE` is NOT enough on its own — MEASURED, it leaves a file it does not
compact (a single small file) untouched. `UPDATE t SET flag = flag` is (measured): every row moves to a new file
with the right bounds, and the old file stays in the log only fully masked by a deletion vector (or removed), so
skipping it on its wrong bound loses nothing.
Until then, `WHERE flag` (bare) is answered correctly on such a table while `WHERE flag = true` is not.

**Fix.** `0`/`1` and `false`/`true` are both read; anything else is OMITTED rather than guessed (no bound is a
correct bound). Gate `verify_delta_statistics` §9: the counts, the bound as the log records it, and a control
that pruning still WORKS (an all-`true` file is rightly skipped for `= false`). The reverted fix dies at the first
row with `0 15`, the original symptom.

### ~~1.30~~ FIXED 2026-10-27 — a SQL Server `sql_variant` column read as VARCHAR, through .NET `ToString()` — lossy

`sql_variant` has no case in `SqlArrowMapping.MapType`, so it falls through to the CLR type (`object`) and lands
as `StringType`; the appender then writes `o.ToString()` with the process culture. Measured on SQL Server 2025,
one value per base type:

| base type | stored | what DuckDB reads |
|---|---|---|
| `varbinary` | `0xCAFE` | `System.Byte[]` — **the bytes are gone** |
| `datetime2` | `2026-10-27 13:14:15.1234567` | `10/27/2026 1:14:15 PM` — fractional seconds gone |
| `date` | `2026-10-27` | `10/27/2026 12:00:00 AM` |
| `datetime` | `… 13:14:15.123` | `10/27/2026 1:14:15 PM` |
| `bit` | `1` | `True` |
| `datetimeoffset` | `… +02:00` | `10/27/2026 1:14:15 PM +02:00` |
| `int` / `decimal(10,3)` / `float` / `money` / `uniqueidentifier` / `nvarchar` | | `42` / `1.500` / `2.25` / `12.3456` / the GUID / the text — usable, but typed VARCHAR |

⚠ The date and number formats follow the CULTURE of the process (`o.ToString()` takes no format provider), so the
same row can read differently on another machine. The remote pushdown declines a query that uses such a column
(it runs locally), so both paths agree on this — on the wrong answer.

**FIXED the same day:** `sql_variant` now reads as DuckDB `VARIANT` and writes back exactly or refuses
(`SqlVariantAppender`, `VariantClrValue`; README §Type mapping). Gate `verify_sql_variant_mssql`. Two things
building it found, both SILENT: (1) with the column typed VARIANT, an `INSERT` into it stored the TEXT
`StructArray` — `ArrowDataReader`'s last-resort branch returned the array's type NAME as the value for any type
it did not know; it throws now. (2) SqlBulkCopy writes a `DateTime` into `sql_variant` as legacy `datetime`
(rounding `.1234567` to `.123`, rejecting < 1753) and a string over 4000 characters as `varchar` (a code page) —
both measured, both refused rather than written. The record of the plan, as it was:

**Planned (2026-10-27, user-agreed): map `sql_variant` ⇄ DuckDB `VARIANT`** (Arrow `arrow.parquet.variant`,
which DuckDB 2.0 imports natively; the Delta path already crosses it), after the mapping in mssql-adbc
(`src/Clast.Drivers.SqlServer/Arrow/VariantDecoders.cs` / `VariantEncoders.cs`): each value as the variant <!-- check-docs:ignore (a path in the mssql-adbc repository) -->
primitive of its own base type. Read side first; it is a bug fix for the rows above. ⚠ SqlClient returns
`date` / `datetime` / `smalldatetime` / `datetime2` all as `DateTime`, so the base type must come from
`GetSqlValue` or `SQL_VARIANT_PROPERTY(v, 'BaseType')` — to be measured before building. Write side after: a
VARIANT holding an object, an array or a string above `sql_variant`'s 8000-byte limit is REFUSED, naming the
row and column and pointing at `v::JSON` (which lands as `nvarchar(max)` / native `json`); no silent JSON
conversion inside `sql_variant`. The CTAS must leave no table behind when that refusal fires — verify.
2.0 line only; breaking (the column type changes from VARCHAR to VARIANT).

### 1.33 The Delta file scan (`fabricator_file_scan`, on by default) pushes struct fields only for flat structs

Under the file scan (DuckDB's own parquet reader reading the Delta parts, docs/delta-read-path.md "The file scan")
a struct field `s.a` is a scan column only when `s` has no struct member. For a struct WITH a struct member a filter
on a field is applied above the scan, so a join on `s.n.x` (or on `s.a` of such a struct) gets no join filter and a
`WHERE` on it no row-group pruning. Results are unchanged. The reason is upstream: DuckDB 2.0.0 raises an INTERNAL
error when a path goes through a struct member an older file lacks (docs/duckdb-upstream-issues.md §17). The
provider's scan (`SET fabricator_file_scan = false`) pushes every struct field (`verify_delta_struct_extract`).

Parallelism is per parquet ROW GROUP under the file scan (DuckDB's reader), where the provider's scan hands out
2048-row morsels. A small table of one row group is therefore read by one thread, which matters only when the work
above the scan is expensive per row (a slow scalar function): `verify_plugin`'s parallel-sink timing section pins the
provider's scan for this reason. Everything the file scan cannot express — an explicit transaction, pending writes, VARIANT, nested
timestamps, column mapping `id` with a struct inside a list or map — falls back to the provider's scan by itself.

### ~~1.34~~ FIXED 2026-12-09 (v0.2.18) — a column renamed or dropped through another catalog was read anyway, as NULL or as ANOTHER column's values

Two catalogs on one Delta root (two ATTACHes, or two processes): the second has read the table (so its entry holds
the columns), the first renames or drops a column, and the second reads again. Measured on 0.2.17 (EW `3549b3bc`)
and on EW `5921d7f9`, with and without `iceberg_compat`:

| read route | `column_mapping 'name'` | `column_mapping 'id'` |
|---|---|---|
| file scan (default) | RENAME: the renamed column read as **NULL**, every row, no error; DROP: NULL | *"malformed plan from the provider: some columns have a field id and some do not"*, even for `SELECT id` |
| provider scan (`SET fabricator_file_scan = false`), codec engine | DROP: the dropped column read as **the first column's values** (`SELECT v` and `SELECT *` alike: `7` for `id = 7`); RENAME: the old name read the right values | the same |

**The 'id' error was the harmless case** (it was found first, by the UniForm V3 suite, and recorded here as the
whole story); measuring the other cells for the fix is what found the wrong answers. README already promised "a
dropped, renamed or retyped column makes the next statement fail once with a clear error" — true for SQL Server
(the statement names its columns, so the server answers `207`), false for Delta.

Fixed in three places, each the first to see the mismatch on its route:
- **bind** (`FabricatorTableEntry`, the schema describe): every column of the entry must be in what the provider
  describes now; a missing one throws *"column 's' of 't' no longer exists on the provider — the table was changed
  outside this session. The next statement sees the new schema; to refresh explicitly, run SELECT
  fabricator_refresh_cache('b')."* Not for a time-travel reference (it describes another version on purpose);
- **file scan** (`TryBuildFileScan`): under column mapping the plan names every column of the provider's snapshot,
  so an entry column without a spec is the same message (the file scan is planned before the describe);
- **result mapping** (`arrow_ingest` `BuildProjectionMapping`): a requested name missing from the provider's
  result no longer falls back to column 0 (now: a case-insensitive unique match, else the same message), and a
  positional full result is used positionally only while its width matches the bind.

As with the type-mismatch message, the failed statement's rollback drops the catalog's entries, so the statement
after it binds against the new schema. ADD COLUMN elsewhere still leaves the entry readable without the new column
until a refresh (unchanged, a stale but consistent view). Gate: `verify_delta_stale_columns` (134, hermetic,
engine-doubled; every section with the file scan on and off), FAILS on 0.2.17 with the NULLs above. Mutants: the
bind check off fails the codec leg and the provider-scan half; the file-scan check off fails the file-scan half.
⚠ The result-mapping check SURVIVES every mutant run: the bind check sees the mismatch first on every shipped
provider. It is reachable only where the describe is reused (`bind_schema_cacheable`), which of the shipped
providers only SQL Server declares, and SQL Server's own statement fails first there. It stays as the guard for a
plugin provider that declares the capability; nothing gates it. ⚠ Its first version failed 14 SQL Server suites
(service tier, while the hermetic tier was green): it also resolved the rowid's SOURCE columns (the key), which
every scan resolves but the provider returns only when the rowid is read, and the old fallback to column 0 had hidden
that. It now throws only for a column that is read.

---

### ~~1.35~~ FIXED 2026-12-12 — `AT (TIMESTAMP => …)` read an instant shifted by the client's time zone: a TIMESTAMPTZ on SQL Server, a value without an offset on Delta

The SQL Server provider parsed the AT value with `DateTime.Parse` and no styles. DuckDB hands a TIMESTAMPTZ across
with its offset (`2020-06-01 11:30:00+00`), and that parse turned it into the client machine's LOCAL time, which
went to SQL Server as a `datetime2` while system versioning (box / Azure SQL) and Fabric's `FOR TIMESTAMP AS OF` are
UTC. Measured on a UTC+1 client: a read half an hour before a version boundary returned the version after it
(`verify_time_travel:103`, 20 instead of 10). A string literal with an offset was shifted the same way; a plain
TIMESTAMP (no offset) was always right. Every release with SQL Server time travel is affected, on any client east
or west of UTC; a UTC machine (CI runners, Fabric) never showed it. Found by the IVM analysis
(branch `ivm`, docs/ivm/04 §2.9).

Fix: `AtTimestamp.ToUtc` (Fabricator.Bridge) reads a value with an offset as that instant and one without as UTC,
for both the box and the warehouse path. Gate: `verify_time_travel` (14 -> 30; a temporal table with a version
boundary at a KNOWN instant, built from an existing table and its history) fails on 0.2.18 on a UTC+1 client;
because no CI runner is east or west of UTC, `AtTimestampTests` in Fabricator.Bridge.Tests pins the same
contract on every machine (the old parse fails all 8).

The Delta providers had the mirror defect: `DateTimeOffset.Parse` without styles took a value WITHOUT an offset (a
plain TIMESTAMP or a string) as LOCAL time. `delta.snapshots()` reports commit times exactly that way (naive, UTC),
so feeding one back into `AT (TIMESTAMP => …)` missed by the client's offset — measured on a UTC+1 client: *No commit
found at or before the specified timestamp*. Same helper (`AtTimestamp.ToInstant`) in `DeltaReader` (native and codec
engine) and the opt-in delta-rs provider; ewiceberg already read it as UTC. Gate: `verify_delta_catalog_time_travel`
(98 -> 105; commit times from `delta.snapshots()` back into AT, naive, as a string, and with `+00`), fails on 0.2.18 on
a UTC+1 client at the first naive read. ⚠ A behaviour change for anyone on a non-UTC client who wrote LOCAL wall-clock
times into a Delta AT clause: such a value is now read as UTC; write a TIMESTAMPTZ (or an offset) to mean local time.

### ~~1.36~~ FIXED 2026-12-16 — `CREATE OR REPLACE TABLE t (columns)` on a Delta table started a new log; inside a transaction ROLLBACK left no table

The host answered the column-list form with a drop followed by a create, for every provider. On Delta that started a
NEW log at version 0 (history, time travel and the change data feed gone; the declaration replaced by the ATTACH
defaults), while the AS SELECT form has always continued the log. Inside a transaction it was worse: the create counted
as one the transaction had made, so `BEGIN; CREATE OR REPLACE TABLE t (…); ROLLBACK;` dropped it and left NO table
(the old one was already gone), and a read of `t` before the replace pinned a version the new log did not have, so the
next DML failed with *Delta log is incomplete*. Separately, for BOTH forms, a transaction that had read `t` before
replacing it kept reading the replaced rows: a DELETE of a new row deleted nothing, one of an old row failed at COMMIT
as a conflict with the transaction's own replace. All measured on 0.2.21; found by the IVM dbt materialization
(fx-ivm docs/ivm/09 §11.3), where dbt's implicit transaction met it.

Fix (ABI v104): the host passes `on_conflict = 2` and the bridge decides. The Delta provider replaces an existing table
as the AS SELECT form does with no rows — a new version in the same log, the declaration and partitioning carried
forward (PARTITIONED BY names a new one, dropping the partition column is refused with what to do), the change data
feed recording the replaced rows as deletes — and a transaction that replaced a table reads the version it committed.
A table the transaction itself created is still dropped by ROLLBACK. Every other provider (SQL Server, plugins) still
gets drop + create, now from the bridge, on the same transaction connection (measured identical). Gate:
`verify_delta_create_or_replace` (hermetic, both engines), fails on 0.2.21 at its first section.

### 1.37 The change data feed across a schema-changing replace of a column-mapped table — REFUSED since 2026-12-16 (was: older changes read as NULL)

A `CREATE OR REPLACE` (either form) that changes the schema of a table with column mapping `name` or `id` gives the new
schema fresh field ids and physical names (engineered-wood's schema adoption; sound for the data, since the replace
removes every old file). `delta.changes(...)` over a range that includes the replace then reads the change rows of
EARLIER versions as NULL in every column (`_change_type` and `_commit_version` are right) — no error. Measured
2026-12-16 on the AS SELECT form (every release since it continued the log) and, since 1.36, on the column-list form.
Not affected: column mapping `none`, a replace that keeps the schema, `ALTER TABLE … ADD COLUMN` (which keeps the ids),
and time travel (`AT (VERSION => n)` reads each version with its own schema). Measured: a range that ends BEFORE the
replace's `CHANGE COLUMNS` version reads right; the replace's own delete rows stay NULL in every range (their old values
are what `AT (VERSION => <the version before the CHANGE COLUMNS commit>)` returns).

**2026-12-16: refused instead of read as NULL** (`DeltaReader.RefuseRemappedChangeRangeAsync`): on a column-mapped
table `delta.changes` refuses a range in which a column was stored under another physical name than at the range's end,
and names the range that reads right; a column dropped and added again under the same name is refused too. This is
what delta-spark does for a batch read across an incompatible schema change. It costs one extra read of each commit in
the range (in parallel) and, only when the range holds a schema change, up to two snapshot builds. Gate:
`verify_delta_create_or_replace` §10. **Still open, and the real fix:** delta-spark keeps the field id and physical
name of a same-name column of a compatible type when a schema is overwritten
(`spark.databricks.delta.columnMapping.reuseColumnMetadataDuringReplace` and `…DuringOverwrite`, both default true;
same name ignoring case, same type ignoring compatible nullability), so a replace there keeps the
feed readable; engineered-wood's `SetSchemaAsync` assigns every column a new one. That is an engineered-wood change.

### ~~1.38~~ FIXED 2026-12-16 — a host query that read a fabricator source left the NESTED connection's context behind

A host query (`IHostQuery`, `Host.Query`) whose SQL scans a fabricator catalog table or provider table function used
to leave the per-call ambients pointing at the nested connection's context. In the same managed call a later
host-FS / HTTP call then used a freed `ClientContext`, and a later inheriting query copied the nested session (a
variable set inside the first query became visible to the second). Fixed in the bridge: every native step of a host
query restores what it found. Record and gate: [host-query.md](host-query.md) (the 2026-12-16 section),
`verify_plugin`'s `plug_host_ambient` cases.

### ~~1.39~~ FIXED 2026-12-16 — a transaction isolation level travelled through the SQL Server connection pool

`sp_reset_connection` does not reset a session's transaction isolation level, so a pooled connection came back out
of the pool at whatever level it last had, and every later statement of the process on it — scans, DML, other
users' queries — ran there. Measured: after `fabricator_query(db, 'SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
SELECT …')` every following unrelated query ran at SERIALIZABLE (range locks, blocking), after
`fabricator_exec(db, 'SET TRANSACTION ISOLATION LEVEL REPEATABLE READ')` at REPEATABLE READ, and the same after a
transaction begun at `mssql_read_isolation` and after a lateral TVF session at `mssql_isolation_level`. Our own
SNAPSHOT reads were already reset (`SqlServerSnapshotStream`, 2026-08-25). Found by the IVM analysis
(fx-ivm docs/ivm/09 §9.1).

Fix (Fabricator.SqlServer): a connection is reset to READ COMMITTED before the pool gets it back when its level may
have changed — a pooled connection after a user batch naming `ISOLATION` (fabricator_query / fabricator_exec; a level
set inside a procedure, `sp_executesql` or `EXEC(…)` SQL Server restores itself), a transaction's pinned connection
when the transaction ends if it began at another level or such a batch ran on it (inside the transaction the level
stays: it is the user's statement), and a lateral TVF session run at another level. A connection whose reset fails is
evicted (`ClearPool`). Never on a warehouse engine (SNAPSHOT is the only level there). A batch that merely contains
the word costs one extra round trip. Gate: `verify_isolation_pool_mssql` (service, `Max Pool Size=1` so every pooled
statement reuses one physical connection), fails on 0.2.21 at its first check after a SET; one mutant per half of
the fix, all caught.

### ~~1.40~~ FIXED 2026-12-17 — DROP TABLE of a SQL Server system-versioned table failed

SQL Server refuses `DROP TABLE` on a system-versioned (temporal) table (13552), and the provider issued a plain DROP,
so `DROP TABLE`, `CREATE OR REPLACE TABLE` (either form) and a dbt full refresh of such a table failed with
13552 (measured on 0.2.21; no data changed). Now the table is switched to an ordinary one and dropped together with
its history table, in one transaction of its own unless the caller's is open (a ROLLBACK keeps both). Gate:
`verify_mssql_temporal_create` §6, which came with `CREATE TABLE … WITH (system_versioning = true, …)`
([create-table-with-options.md](create-table-with-options.md), §System-versioned tables).

Found on the way, NOT fixed: a table created in a schema that the ATTACH's `schema_filter` excludes cannot be found
right after its CREATE (`Table with name x does not exist!` on the next statement; the table exists on the server).
Measured on 0.2.21 and on the fixed build alike; an existing table in such a schema is reached by name.

### ~~1.41~~ FIXED 2026-12-17 — a feature property set on an existing Delta table left its protocol behind

`ALTER TABLE t SET ("delta.enableDeletionVectors" = 'true')` (a raw property name, accepted since ABI v92) wrote the
property into the table's configuration and nothing into its protocol: measured on 0.2.21, a table created with
`deletion_vectors = false` stayed at protocol (1, 2), and its next DELETE wrote a deletion vector into it. A reader
that trusts the protocol may then return the deleted rows; ours read them right. The same path took the other
feature keys (change data feed, row tracking, in-commit timestamps, column mapping) without their protocol, and
`set_tblproperties` / ALTER set a `delta.constraints.<name>` without checking the rows the table held or raising the
protocol to the writer version CHECK constraints need. Now both `set_tblproperties` and `ALTER TABLE … SET/RESET`
go through engineered-wood's `AlterTablePropertiesAsync` (Spark's `ALTER TABLE … SET/UNSET TBLPROPERTIES`): a
feature property declares the feature in the same commit, what Spark refuses is refused (column mapping other than
`none` to `name`, row tracking on files without row ids, managed keys), and a constraint key goes through
`AddConstraintAsync` (rows checked first, `checkConstraints` declared) in a call of its own. Behaviour change: the
feature keys used to be refused on an existing table and now enable the feature; a constraint that the rows violate
is refused. Gate: `verify_delta_tblproperties` §10 (both engines); mutants (the old configuration-only commit,
constraints not routed, an unset requiring the key) caught.

### ~~1.42~~ FIXED 2026-12-18 — a Delta replace that kept the column names and changed a type kept the OLD type

`CREATE OR REPLACE TABLE t AS SELECT …` whose columns had the old names but another type (INTEGER -> BIGINT,
VARCHAR -> INTEGER, DECIMAL -> DOUBLE, a struct member or list element widened) left the table's schema at the old
types on a column-mapped table (the ATTACH default) with the native engine, while the data files were written with
the new types. The table then read values cast to the old type (42 came back as the text '42'), or could not be read
at all: measured on 0.2.21 and 0.2.22, `CREATE OR REPLACE TABLE t AS SELECT 1::INTEGER AS v` followed by
`… AS SELECT 3000000000::BIGINT AS v` gave a table whose every read failed with *failed to cast column … from type
BIGINT to INTEGER*. Every release had it for the `AS SELECT` form; 0.2.22 also for the column-list form, which now
replaces in place (1.36) and so took the same path (before 0.2.22 that form started a new log with the new types).
A replace that also added or dropped a column was not affected (names differ, the schema was adopted), nor the
codec engine (measured: §11's retyping cases pass on 0.2.22 there) or column mapping `none` (read in the code: both
always adopt the incoming schema). Found by the IVM dbt materialization,
whose type comparison recreated a target and saw the old type come back.

Cause: the streaming write compared the old and new columns by NAME only before adopting the new schema on a
column-mapped table (`SameLogicalColumns`), to avoid giving an unchanged schema new field ids. Now it compares names
and Delta types, nested members included; nullability still does not count, so a replace that only drops a NOT NULL
keeps the field ids on the native engine (the codec engine adopts every difference, NOT NULL included, and gives
such a replace new ids, as before). A retyping replace gives the columns new physical names, so `delta.changes`
across it is refused as in 1.37. Gate: `verify_delta_create_or_replace` §11 (both engines), fails on 0.2.22 at its
first check; a mutant that ignores nested types fails at the struct/list case.

### ~~1.43~~ FIXED 2026-12-18 — with two DuckDB instances in one process, host queries ran on the wrong one

A host query is a statement the extension's managed side runs through DuckDB: the Delta native write's COPY, a Delta
read with `fabricator_file_scan = false`, a Fluid template's `query()`, a plugin's `Host.Query`, `ivm_delta` (on the `ivm` branch). Every
release ran it on the DuckDB instance that LOADED fabricator LAST in the process, not on the instance of the statement
it served. A process with two instances both loading fabricator (two Python `duckdb.connect()` to different files is
enough) therefore ran the first instance's host queries on the second, against the second's catalogs, secrets and
settings: measured on 0.2.23, a Fluid `query()` of a table that exists only in the first instance failed with *Table
with name … does not exist* while the second was open. Once the second instance closed, every host query of the first
failed with *host database not available*: a Delta INSERT, a Delta read with `fabricator_file_scan = false`, a Fluid
`query()`. A Delta read through the default file scan was not affected (it runs in C++ on the caller's context), nor
the SQL function `fabricator_host_query`. Found by the IVM concurrency probe, whose writers had DuckDB instances of
their own (docs/ivm/09 §11.12 on the `ivm` branch).

Now (ABI v105) the bridge passes the caller's context with every host query and the host runs the statement on that
context's instance; a pinned host connection runs on the instance it was opened on. Not changed: a call outside any
crossing (no context) still takes the last-loaded instance, and so does the forwarding of managed log events to
`duckdb_logs`. Gate: the distribution smoke's check [1b], which fails on 0.2.23 in all five of its checks; mutants
caught: the host ignoring the context, a pinned query taking the context's instance, the bridge passing the context
only for an inherited session.

⚠ The first form of this fix (`4d0f1e3`, never released) made the host READ the context pointer the bridge passed, and
the bridge can pass one whose context is gone: a task started during a call inherits the pointer and can run after the
call ended. A Delta native read's per-file pump did exactly that after its host connection had closed, and the process
died (MEASURED: 0xC0000005 in `HostFs.Query` from `DeltaNativeReader.ProbeFileNodes`, with `delta.diff` under
`fabricator_host_query`, about one call in eight; before the fix such a query carried no context, so it never showed).
So the host never dereferences such a pointer now: it records each context's instance when it hands the context to the
bridge (a weak reference, erased when the context is destroyed) and only looks the pointer up; a pointer it does not
know any more gets the last-loaded instance, as before, and its session is not inherited. MEASURED with `delta.diff`
(the next change on this line): the same call 100 times in a row, where it crashed at the 8th before; no released
function triggers it reliably (120 early-ended Delta reads under `fabricator_host_query` did not). Suite gate:
`verify_delta_diff` §7, 40 such calls; with the host reading the pointer again, 4 of 8 runs crashed (a use-after-free
shows only when the freed memory has been reused), so it is a probabilistic gate, run on three platforms in CI. The recording half is gated by check [1b]: mutant "never record" fails all five checks.

### 1.44 NOT FIXED — the Standard build loads in only one extension directory per process

The single-file distribution extracts its core into the DuckDB extension directory, and the core starts .NET once
per process. With the framework-dependent (Standard) build, a second DuckDB instance in the same process that uses
ANOTHER extension directory loads another copy of the core, whose start of .NET is refused: *Hosting components are
already initialized. Re-initialization for an app is not allowed* (MEASURED on linux_amd64 Standard, 0.2.24: the
distribution smoke test's first run ran its two-instance check in the process where the fresh-install check had
started .NET from another directory). Instances that share one extension directory (the default
`~/.duckdb/extensions`) are not affected, and the self-contained (Standalone) builds passed the same sequence on
Windows, Linux and macOS. The check [1b] now runs in a process of its own.

### ~~1.45~~ FIXED 2026-12-19 — `AT (TIMESTAMP => ...)` on a SQL Server temporal table counted rows twice under concurrent writes

A system-versioned table read as of an instant (`FOR SYSTEM_TIME AS OF`, what `AT (TIMESTAMP => ...)` becomes on SQL
Server, Azure SQL and Managed Instance) is two reads: the current table and the history table. At READ COMMITTED with
locks, the default of a box SQL Server database, they are not one view: a transaction that moves a row into the history
between the two reads makes the row count twice or not at all. MEASURED on the rig (50,000 rows, three writers updating
20 random rows per transaction, the table read as of an instant before every update): every release read 25 of 25
times wrong through `AT` (50,085 to 50,327 rows for 50,000 distinct ids), and a raw `FOR SYSTEM_TIME AS OF` through
`fabricator_query` 25 of 25 times (49,718 to 49,976 rows, once 50,112); with READ_COMMITTED_SNAPSHOT 0 of 25 either way.
Found by the IVM analysis (its temporal source reads at SNAPSHOT already; the truth checks used `AT`). A Fabric
Warehouse (`OPTION (FOR TIMESTAMP AS OF ...)`) reads at snapshot isolation and was never affected.

Fixed: where a statement does not read one view already (a database without READ_COMMITTED_SNAPSHOT) but snapshot
isolation is allowed, such a scan reads at SNAPSHOT on a pooled connection: 0 of 25 wrong, measured on a database with
ALLOW_SNAPSHOT_ISOLATION ON. It stays as it was where the transaction holds a connection of its own (it wrote: the read
sees its rows; consistent there with `mssql_read_isolation = 'snapshot'`) or `mssql_read_isolation` is set. Where the
database allows neither (ALLOW_SNAPSHOT_ISOLATION OFF and READ_COMMITTED_SNAPSHOT OFF) the read stays as it was, right
on a table nobody writes, and a WARNING (`Fabricator.Sql`, once per table) names the ALTER that makes it exact (user
decision: no refusal). A raw `FOR SYSTEM_TIME AS OF` in `fabricator_query` is your own T-SQL and reads at the level you
give it. Gate `verify_temporal_at_snapshot_mssql` (service): a writer holds its locks and the read as of an earlier
instant must neither wait for them nor see its versions (before the fix it waited until `mssql_command_timeout`); the
pinned-transaction route; the warning on a database without snapshot isolation. ⚠ Switching ALLOW_SNAPSHOT_ISOLATION on
in the MIDDLE of the measurement made the unfixed reads exact as well (not understood); the numbers above come from a
database that allowed it from the start.

### ~~1.46~~ FIXED 2026-12-24 — a VARIANT column in a UniForm table: no Iceberg metadata, only a warning per commit

A Delta table with UniForm for Iceberg (`"delta.universalFormat.enabledFormats" = 'iceberg'`, any `iceberg_compat`)
accepted a VARIANT column: at CREATE, CTAS, CREATE OR REPLACE, `ADD COLUMN`, a COPY with `SCHEMA_MODE`, or by turning
UniForm on over one. engineered-wood's converter does not map VARIANT to Iceberg (its `doc/known-issues.md`) and runs
AFTER the commit, so every Delta write succeeded, every commit logged `delta maintenance UniversalFormatConversion
failed ... NotSupportedException: Column 'v' has the Delta type 'variant'` and no `metadata/vN.metadata.json` was
ever written: an Iceberg reader found no table. MEASURED on 0.2.25 (EW `8da32a17`) and on EW v0.5.0, found while
measuring the v0.5.0 bump. Separately, `iceberg_compat = 'v2'` accepted a VARIANT column although the Delta protocol's
IcebergCompatV2 type list has none and delta-spark refuses it (`CheckTypeInV2AllowList`); engineered-wood does not
check it.

Fixed: such a statement is refused before anything is written, naming the column (a path for one inside a STRUCT,
LIST or MAP) and what allows it (`iceberg_compat = 'v3'` without UniForm). Only what a statement turns ON counts, so
a table that already holds both (another writer's) can still be changed, UniForm switched off included. V1 and V3
without UniForm keep VARIANT. Applies on every root, OneLake included (no converter of ours runs there, but OneLake's
own Iceberg view leaves a VARIANT column out, docs/iceberg-provider.md §0j). Gate `verify_delta_iceberg_compat` §5
(hermetic, both engines; fails on 0.2.26 at its first refusal); mutants caught: the property check reading the
resulting configuration (locks a table that holds both), the write path ignoring the existing table, merge evolution
unchecked, no V2 rule, top-level-only detection, the ADD COLUMN in a transaction unchecked. Retire the UniForm half
when engineered-wood's converter maps VARIANT to Iceberg v3's variant.

NARROWED 2026-12-27 with engineered-wood `4004b004`, whose converter maps VARIANT to Iceberg v3's variant (#1269, EW
`980b5002`): UniForm with `iceberg_compat = 'v3'` holds a VARIANT (MEASURED on both engines: DuckDB's iceberg extension
reads the column as the Delta read does after INSERT, UPDATE, DELETE, ADD COLUMN and OPTIMIZE, format version 3).
Under V1 the converter still refuses it ("an Iceberg table below format version 3 cannot hold: variant", measured), so
UniForm below V3 stays refused, and V2 stays refused for its type list (engineered-wood now refuses that too, at every
commit, #1276; ours refuses before anything is written). A property change is now judged on the configuration it
LEAVES: refused when it makes a table that could hold its VARIANT unable to (UniForm on over V1, V1 set under UniForm,
V2), allowed otherwise, so UniForm can be turned on over a V3 table that holds one. Gates `verify_delta_iceberg_compat`
§5 (102 -> 128 per engine) and `verify_delta_uniform` §15 (1040 -> 1093 per engine); mutants caught: V3 refused as
before, UniForm never refused, the change judged on the keys it sets alone, refused although the table already could
not hold it, unset keys ignored.

### 1.47 The codec engine cannot UPDATE a VARIANT column of an IcebergCompat V3 table

`PROVIDER 'engineeredwooddelta'`, a table with `iceberg_compat = 'v3'` (UniForm or not) and a VARIANT column: an
UPDATE that SETS the VARIANT column fails with `Cannot concatenate arrow.parquet.variant<struct<metadata: binary not
null, value: binary>> onto arrow.parquet.variant<struct<metadata: binary not null, value: binary not null>>: their types
differ`. An UPDATE of another column, a DELETE, and the same UPDATE on a table with row tracking alone or without
IcebergCompat work; the native engine (`PROVIDER 'delta'`) is not affected. MEASURED on 0.2.27 (EW v0.5.0) and on EW
`4004b004` alike, found while adding VARIANT to the UniForm suite; not fixed. Nothing is written when it fails.

### ~~1.48~~ FIXED 2026-12-28 — a `CREATE OR REPLACE` that changed only nullability was ignored by the native engine

`PROVIDER 'delta'` (the default engine), a column-mapped table (the default), a replace with the same column names and
types that only adds or drops a `NOT NULL`: the table kept its old nullability, also after a re-attach. A `NOT NULL` the
replace dropped stayed (`INSERT ... NULL` was refused with *NOT NULL constraint failed*), and one it added was never
applied (NULLs went in without an error). MEASURED on 0.2.28 by the inversion pass of 2026-12-28; the codec engine was
right. Since 0.2.22 also for the column-list form `CREATE OR REPLACE TABLE t (a INTEGER NOT NULL, ...)`, which replaces
in place (1.36); the `AS SELECT` form had it before. Cause: the type-change fix of 1.42 compares names and types before
adopting a schema and leaves nullability out on purpose, because engineered-wood's schema adoption gives every column a
new field id (and the change data feed across such a replace is then refused, 1.37).

Fixed: a replace whose names and types match but whose nullability differs rewrites only the `nullable` /
`containsNull` / `valueContainsNull` flags of the committed schema (a `CHANGE COLUMNS` metadata commit) and keeps every
field id and physical name, so the existing files and the change data feed across the replace read as before. A replace
with the same nullability commits no schema change. The `AS SELECT` form relaxes a `NOT NULL`, as a CTAS has no
constraints (both engines). Gate: `verify_delta_create_or_replace` §12 (both engines; fails on 0.2.28 at its first NULL
insert with the native engine), and the last section of `verify_delta_catalog_changes` (the feed across such a replace;
a mutant without the fix fails both).

### ~~1.49~~ FIXED 2026-12-28 — `delta.changes` over a range in which the change data feed was off returned an inferred feed

A Delta table whose change data feed was switched off for some versions and on again (`set_tblproperties` allows that
since 0.2.22): `delta.changes` over a range touching those versions did not refuse, it returned what engineered-wood
INFERS from the add and remove actions. With merge-on-read DML (deletion vectors) that happened to be right; with
copy-on-write (`deletion_vectors false`, or a table written by Spark) every row of a rewritten file came back as deleted
and inserted again: an UPDATE of one row and a DELETE of another in a three-row table gave 11 change rows instead of 3,
with `delete` and `insert` of unchanged rows in the same version, so a consumer that keeps the last change per key can
drop a row. MEASURED on 0.2.28 by the inversion pass of 2026-12-28. The reader refused only when the feed was off at the
LATEST version.

Fixed: a range is refused when the feed was off at its starting version or a `metaData` action in it switches the feed
off (delta-spark's rule, `DELTA_MISSING_CHANGE_DATA`); the message names the first such version and points to a range
after it, or to `delta.diff` for a comparison of two versions. Both engines. A table whose feed is off at the latest
version is refused as before. Gate: `verify_delta_catalog_changes`, the section on a feed switched off (both engines,
fails on 0.2.28 at its first refused range; mutants without the check, with the start check alone and with the in-range
check alone are each caught).

### ~~1.50~~ FIXED 2026-12-28 — DROP TABLE of a temporal table dropped a history table fabricator had not created

Since 0.2.22 `DROP TABLE` of a system-versioned SQL Server table switches versioning off and drops the table and its
history table (before, SQL Server refused the DROP, 13552). It dropped every history table, also one a DBA had set up for
audit: MEASURED on 0.2.28 with a temporal table created with T-SQL and a history table `dbo.inv_tt_audit` holding two
rows, both gone. The drop of every `CREATE OR REPLACE` takes the same path, so a dbt `table` model whose target is such a
table (dbt drops its backup) would lose the history on every run. SQL Server itself keeps the history table.

Fixed: `CREATE TABLE ... WITH (system_versioning = true)` marks the history table it creates with the extended property
`fabricator_created_history` (not a table `history_table` names that already existed), and DROP drops a history table
only when it carries that mark. Any other history table is kept, as SQL Server keeps it: it becomes an ordinary table,
and a WARNING (category `Fabricator.Sql`) names it. ⚠ Tables created with `system_versioning` by 0.2.22 to 0.2.28 carry no
mark, so their history is kept now too; drop it with `fabricator_exec` when it is not needed. Gate:
`verify_mssql_temporal_create` §8b (service; fails on 0.2.28 at the mark; mutants that always drop, never mark or mark an
existing table are each caught).

## 2. Claimed but NOT measured — treat as unproven

| # | claim | why it is unproven, and what would settle it |
|---|---|---|
| 2.1 | **Row-level reconciliation now applies to the autocommit merge-on-read UPDATE** (it previously had none — the retired path compare-and-set on `expectedVersion`, which also disables the OCC retry loop) | MECHANISM-level only: this path now makes the same staging calls the buffered path makes, and those ARE covered (`verify_delta_row_level_concurrency` §3/§5/§8). No observation of two autocommit UPDATEs composing exists. Unreachable in-process (sqllogictest runs connections sequentially, so an autocommit statement has no window) AND unreachable on a Windows local root (limitation 1.1 swamps it). Needs OneLake, S3-with-secret, or POSIX local: `scratchpad/mor_update_race.sh`, which is an A/B against the pre-change build so a single green leg cannot be mistaken for a measurement. ⚠ Since 2026-10-31 (delta-transactions.md §8.5b) it applies only to commits AFTER the statement opened the table: one between its scan and that open is refused by the unchanged-file check ("Retry the statement"). The deletion-vector DELETE reconciles from the scan on (a transaction on the pinned snapshot); the UPDATE was left strict because no overlap could be produced to measure a relaxation |
| 2.2 | **The whole-table read declaration is WITHHELD whenever the transaction stages row-level deletes, while the justification is row-locality** — so `BEGIN; SELECT avg(x) FROM t; DELETE FROM t WHERE x > 42; COMMIT;` is exempted although the row-level validation covers only the REMOVED rows, not a threshold derived from a whole-table read | Reasoned from the source, never executed. ⚠ **The MECHANISM changed on 2026-08-07 and the exposure did not**: this used to be a 66-line engineered-wood patch (`ExemptRowLevelFromWholeTableRead`) setting a flag unconditionally; it is now `DeltaCatalog.cs:4085` deciding host-side whether to call `DeclareWholeTableRead()` at all — upstream's own stated position, and code we own rather than a patch on someone else's library. **⚠ LIVE under our default, and this row said INERT until 2026-08-17** — the exemption is gated on the table not being serializable, and **the catalog default was reversed BACK to `write_serializable` on 2026-08-11** (`DeltaCatalog.cs:393`; §4), so it now applies unless a table property or ATTACH option opts out. It was genuinely inert only for the ten days the 2026-08-01 flip held. Settling it means building that shape as a suite section with a concurrent remove. Fixing it needs PROVENANCE on the flag (a DML's own scan vs an arbitrary SELECT), which the buffer does not carry |
| 2.3 | The narrowing that came with the merge-on-read migration: validation now also runs `RejectRowTrackingWrite`, so a table with row tracking ON but its materialized column names ABSENT is REFUSED where it previously proceeded with fresh ids (silently reassigning row identity) | Reachable only via a foreign writer that produces a spec-invalid table; no suite constructs one. The refusal is the better answer, but it IS a behaviour change |

---

### ~~2.x~~ FIXED 2026-10-24 — a SPARK-named materialized row id was ignored (measured, then fixed)

Suspected from reading, then **MEASURED on a Fabric Spark table** (row tracking + mapping `name`, two
appends, `UPDATE … WHERE id IN (2, 3, 12)`): Spark reports `_metadata.row_id` 2, 3, 12 for the rewritten
rows; our `__delta_row_id` returned **22, 20, 21** — the NEW file's `baseRowId + position` — on BOTH the
batched and the per-file read path, with no error. Cause: every place that looked for the materialized
columns used the LITERAL `__delta_row_id` / `__delta_row_commit_version`, which is what OUR tables declare in
`delta.rowTracking.materializedRowIdColumnName` / `…CommitVersionColumnName`; delta-spark generates
`_row-id-col-<uuid>` / `_row-commit-version-col-<uuid>`.

Three sites, all fixed to read the DECLARED names (`DeltaReader.MaterializedTrackingNames`, legacy literal
when undeclared): the per-file `RowTrackingExpr` and its row-tracking filter verdict, the batched
`TryFullForm`, and the **clustered rewrite**, which only carried materialized ids when the declared names
EQUALLED ours — so a `SORTED BY` OPTIMIZE of a Spark table gave every moved row a NEW id. It now writes them
under the declared names. Re-measured live after the fix on the same Spark table: 2, 3, 12 with commit
version 3, both paths. Gates: `verify_delta_batched_read` §13e and `verify_delta_clustered_optimize` §9,
which declare a Spark-style name before any rewrite (so the post-image stores it, exactly like a Spark file);
reverting the name lookup fails §13e at its first id row, and the pre-fix clustered rewrite fails §9 at the
file-layout check.

## 3. Interop constraints that are permanent, not bugs

- **DuckDB 2.0 needs Python 3.11 or newer, and a Fabric PYTHON notebook runs 3.10** (measured 2026-11-01:
  `pip install duckdb==2.0.0` has no 3.10 wheel — 2.0.0 ships cp311 and cp312-abi3 Linux wheels). So the 2.0
  line does not run in Fabric's default Python notebook kernel at all. The PySpark kernel works: Python 3.13, the
  `cp312-abi3` wheel, the `/lakehouse/default` fuse mount present — measured with the 16-writer fuse race
  (docs/delta-transactions.md, the Local POSIX row). The 1.5 line is unaffected.
- **SQL Server's `DELTA` reader is protocol 1.0 only.** A table it must read has to be written
  `deletion_vectors false, column_mapping 'none'`. Column mapping ⇒ error 19725; a **materialized** deletion
  vector ⇒ 19726. ⚠ **A protocol bump alone is tolerated** — a DV-declared table with no DV written reads
  fine — so a table can read today and start failing at its first DELETE. And it does **not heal**:
  `CREATE OR REPLACE` over a table that has ever materialized a DV leaves it unreadable; recovery is a real
  `DROP` + `CREATE`. Details: the S3/PolyBase entry in `CLAUDE.md`.
- **Delta has no multi-statement transaction.** One commit is exactly one version, including under a
  catalog-managed/Unity-Catalog coordinator — the catalog arbitrates *which* commit wins version `v`, it does
  not buffer uncommitted work. So the host-side transaction buffer is permanent, not a workaround awaiting a
  better catalog.
- **The Fabric SQL analytics endpoint does not read column-mapping `id` tables — and it now skips them
  SILENTLY.** Measured 2026-10-24 on Fabric runtime 2.0 (Spark 4.1.1): three otherwise identical tables
  written by Fabric Spark under `Tables/dbo/` at the same moment, mapping `none`, `name` and `id`. The first
  two appeared in `sys.tables` within ~90 s and read correctly; the `id` table was **still absent after more
  than five minutes**, and querying it answers `Invalid object name`. ⚠ On 2026-07-06 the same endpoint
  REFUSED with *"Unsupported column mapping mode: id"*; it no longer says anything, so a user sees a missing
  table rather than a reason. This is why `column_mapping` defaults to `'name'`, and it is the endpoint's
  limit, not the table's: Spark, the Delta kernel and DuckDB read both modes. ⚠ Not measured: whether
  `fabric.refresh_sql_endpoint()` reports such a table as a `Failure` with a message.
- **The Fabric SQL analytics endpoint DROPS STRUCT columns.** Same measurement: a table declared
  `(id INT, s STRUCT<x INT, y STRING>, v STRING)` is exposed as `id` and `v` only, in every column-mapping
  mode, and `SELECT s` fails with `Invalid column name 's'`. Nothing reports the omission — the table is
  listed and readable, one column short. A Delta table carrying a struct column therefore reaches T-SQL
  consumers (and anything built on the endpoint) without it; flatten the struct into scalar columns if a
  T-SQL reader needs the values. ⚠ Arrays and maps were not part of the probe.
- **The Delta that Fabric publishes for a Warehouse (and a mirrored or SQL database) is a COPY written after
  the fact, and its timestamps say so.** Measured 2026-12-12 on a Fabric Warehouse: one Delta version per
  warehouse transaction (so `AT (VERSION => n)` reproduces every committed state exactly), but each version's
  timestamp is the time it was PUBLISHED, 2.5 to 28 s after the warehouse's commit. `AT (TIMESTAMP => …)` over
  that Delta therefore answers "what had been published by then", which for an instant just after a commit is
  the state before it. No change data feed, no row tracking, deletion vectors inline. Such an item attaches only
  through an `onelake://` root (the `abfss://` form resolves through the Lakehouse API and gets `ItemNotFound`);
  the README's "Fabric Warehouse, mirrored and SQL databases" section has the form. ⚠ Not measured: what
  OneLake does with a write into a Warehouse item's `Tables/` (the suite attaches `READ_ONLY`), and publishing
  under many concurrent writers.

---

## 4. `write_serializable` — the DEFAULT again since 2026-08-11, and what it would take to trust

**⚠ THIS SECTION SAID "INERT BY DEFAULT" UNTIL 2026-08-17 AND THAT WAS STALE BY SIX DAYS — read the correction
before anything else in it.** The 2026-08-01 flip to `serializable` was **REVERSED on 2026-08-11 by user
decision**, so `write_serializable` is the catalog default again (`DeltaCatalog.cs:393`, which carries the
reversal note; §1.14 of this page had already been written against the restored default while this section still
claimed the opposite — the page contradicted itself). Everything below was written as "dead code you can ignore"
and is **live on every Delta catalog that does not opt out**.

**Both reasons for the original flip still stand, and the reversal did not refute either.** It was justified on
PARITY (the old default made us the weaker writer than Fabric Spark on any table declaring no level, so the
effective guarantee depended on which engine wrote last) and, more durably, on **the author's stated doubt that
`WriteSerializable` functions 100%** (2026-08-04), for which §2.2 has since produced concrete evidence. What the
reversal changed is **which side of the trade-off we take**, not whether the doubt was resolved: row-level
concurrency is a `write_serializable`-ONLY relaxation, so under `serializable` concurrent disjoint-row DML on one
file conflicts instead of composing, and that capability was judged worth more than the parity. A table's own
`delta.isolationLevel` still outranks the catalog, and `isolation_level 'serializable'` on the ATTACH restores
the aligned-with-Spark behaviour.

**One fact still collapses most of the confusion in this area:** every isolation-related mechanism below is
**`write_serializable`-only** — which now means *active by default* rather than dead, and it is exactly why the
open items 4.2–4.5 matter rather than being theoretical.

```
ConflictChecker:  examineAdds = (isolation == Serializable) || !concurrentIsBlindAppend
                                 ^^^^^^^^^^^^^^^^^^^^^^^^^ true ⇒ the flag is never consulted
ExemptRowLevelFromWholeTableRead:  gated on isolationLevel != Serializable
```

| mechanism | protects | direction | active under |
|---|---|---|---|
| `ExemptRowLevelFromWholeTableRead` | OUR concurrent row-level DML from aborting on a whole-table read declaration | inward (our decisions) | write_serializable only ⇒ **on by default** |
| `isBlindAppend` **reading** half (shipped) | US from wrongly skipping a check another engine declared we owe | inward | write_serializable only ⇒ **on by default** |
| `isBlindAppend` **writing** half (**BUILT 2026-08-08**) | OTHER engines from aborting against our appends | outward (Spark's decisions) | write_serializable only ⇒ on by default, but **explicit transactions only** — autocommit declares nothing (§4.2) |

**⚠ Two things people get wrong here.** (1) `isBlindAppend` never "allows concurrent appends" — two appends never
conflict at ANY level, because the check asks whether a concurrent add matches *my read predicates* and an appender
has none. It decides whether a **reader** may ignore someone else's append. (2) Delta OSS behaves identically:
under `Serializable` it adds `blindAppendAddedFiles` back into the checked set, so the flag is computed and then
ignored. Its only purpose is the `WriteSerializable` branch — which OSS Delta cannot even reach on its own tables,
because its property validator REFUSES to set that level (measured on Fabric Spark 4.1.1; upstream PR #24 found the
same on delta-spark 4.0.0). It is reachable only on a table stamped by Databricks — or by us.

**Consequence worth stating plainly, and it INVERTED on 2026-08-11: row-level concurrency is SHIPPED AND ON.**
It is a `WriteSerializable`-only relaxation and `write_serializable` is the default again, so concurrent
disjoint-row DML on one file COMPOSES rather than conflicting — for every user, without anyone opting in. That is
the capability the reversal was for; it is also why the unproven parts below are exposure rather than trivia.
`isolation_level 'serializable'` on the ATTACH, or `delta.isolationLevel` on the table, turns it back off.

### What "working correctly" would require — five items, and the first two are what create value

| # | item | why |
|---|---|---|
| 4.1 | ~~build the `isBlindAppend` WRITING half~~ **DONE 2026-08-08** — declared for buffered appends (`true` when the transaction read nothing, `false` for the anti-join shape); **autocommit still declares NOTHING**, which is the remaining half and costs spurious aborts rather than correctness | **without it, stamping `WriteSerializable` changes nothing cross-engine.** Measured A/B on Fabric Spark 4.1.1 / Delta 4.2.0: `Serializable` ⇒ Spark aborts naming our v8; `WriteSerializable` ⇒ Spark aborts TOO, naming our v23 — because Delta reads an ABSENT flag as "not blind". Emitting it would make Spark commit on a stamped table and change nothing on a `Serializable` one |
| 4.2 | autocommit read-tracking, or truthful omission | the writing half is only reliable inside `BEGIN…COMMIT`, where reads are staged. In autocommit nothing is recorded, so `INSERT … SELECT FROM t` (read) is indistinguishable from `INSERT … VALUES` (blind). Asymmetry rule: staged reads may DOWNGRADE a declared `true` to `false`, never the reverse |
| 4.3 | fix the unconditional exemption (§2.2) | we currently relax more than we justify; that cannot ship as a guarantee |
| 4.4 | real-concurrency test of the AUTOCOMMIT row-level path | untestable in-process, and **impossible on a Windows local root** (§1.1). Needs OneLake or S3-with-a-named-secret |
| 4.5 | ~~settle the `metadataChanged` divergence~~ **CLOSED UPSTREAM 2026-08-13** by engineered-wood **#146**, which gave `ExamineConcurrentAdds` Delta's third term — a transaction that itself changes metadata now examines concurrent blind appends instead of exempting them | Delta guards its WriteSerializable branch with `!currentTransactionInfo.metadataChanged` and EW's `examineAdds` had no such condition. Now aligned; it TIGHTENS us, and since the default is `write_serializable` again it is live. ⚠ REASONED, NOT MEASURED — sqllogictest cannot produce a concurrent commit. §1.14 |

4.1–4.2 change what a user can observe; 4.3–4.4 are what let us *claim* it. Do not harden a guarantee nobody can
yet observe — with 4.1 and 4.5 closed, **4.2 is the head of the queue**, and the gate for the observable half is
the existing `sparkprobe conflict <Level>` A/B (whose method note says to PROVE the overlap window, never assume
it: four earlier runs were void and each void looked like a clean pass).

**⚠ Two caveats before investing.** (a) dbt's usual shape is one model → one table, so `--threads N` writes to N
DIFFERENT tables and never contends; the benefit lands on shared-table workloads (several pipelines on one table,
incremental merges, batch DML beside appends) — confirm that shape exists before treating this as a selling point.
(b) It **collides with SQL Server interop**: row-level concurrency needs deletion vectors, and a materialized DV
makes a table permanently unreadable by SQL Server's `DELTA` reader (§3). A table can have this OR T-SQL
readability, not both.

---

## Maintaining this page

Add a row when a limitation is **measured**, or when a claim is made that is **not** measured — the second kind
is what this page exists for, and it is the kind that silently becomes folklore. Move a row from §2 to §1 (or
delete it) only when a measurement or a suite settles it, and say which. Do not let §2 grow without a note on
what would settle each entry; an unprovable claim is a claim to remove, not to keep.
