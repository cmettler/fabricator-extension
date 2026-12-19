# Incremental view maintenance for fabricator — overview of the analysis (2026-12-12)

> Branch `ivm`, analysis only: nothing in fabricator, openivm, lpts or dbsp-net was changed or built
> (one net8 compile probe of dbsp-net ran on a copy in a scratchpad). The five reports beside this file hold
> the evidence with `file:line` references, each claim tagged READ / DOCUMENTED / MEASURED / INFERRED:
>
> | report | subject |
> |---|---|
> | [01-openivm.md](01-openivm.md) | openivm: entry points, metadata, delta capture, rewrite pipeline, what breaks on fabricator catalogs |
> | [02-lpts.md](02-lpts.md) | lpts: the plan-to-CTE-SQL transpiler openivm uses; whether SQL Server needs a lpts dialect |
> | [03-dbspnet.md](03-dbspnet.md) | dbsp-net: embedding API, SQL frontend vs DuckDB SQL, state, dependency conflicts, T-PIT as an operator template |
> | [04-sqlserver-delta-capture.md](04-sqlserver-delta-capture.md) | SQL Server delta capture: temporal tables (MEASURED race), CDC, Change Tracking, rowversion, ledger, Fabric Warehouse |
> | [05-fabricator-integration.md](05-fabricator-integration.md) | fabricator's side: syntax hooks in DuckDB 2.0.1, DDL on our catalogs, MERGE, delta sources, hosting a C# engine, atomicity, pushdown |
> | [06-dbspnet-submodule.md](06-dbspnet-submodule.md) | MEASURED follow-up (user: "include dbsp-net like engineered-wood, use .NET 10/11"): build + run of EW and dbsp-net in one process |
> | [07-fabric-warehouse-delta-time-travel.md](07-fabric-warehouse-delta-time-travel.md) | MEASURED live on Fabric (user challenged my claim that warehouse changes can be time-travelled through the Delta provider): it was wrong in two of three parts |
> | [08-dbspnet-spike.md](08-dbspnet-spike.md) | **BUILT + MEASURED (step 3, 2026-12-13):** dbsp-net (now a submodule of this branch) keeps a join + GROUP BY view over SQL Server, fed from CDC or from temporal tables (incl. a columnstore table, where CDC is refused), applied by MERGE with the cursor in the target; exact under concurrency, a 15 s open transaction and a crash between apply and snapshot |
> | [10-iceberg-row-lineage-source.md](10-iceberg-row-lineage-source.md) | **BUILT 2026-12-17 (§8):** an Iceberg source for `ivm_delta` through v3 row lineage (the snapshot as the cursor, `_last_updated_sequence_number` for the new versions, `_row_id` to drop unchanged moves) |

## 1. The question

The user's ideas, in their words, mapped to the options this analysis compares:

| idea | option |
|---|---|
| adjust openivm to allow fabricator as catalog, the materialized views would be DuckLake only | **A** |
| adjust openivm to use fabricator as catalog/metadata but allow materialized views on SQL Server only (DuckDB syntax, pushed down) | **B** |
| use SQL Server system-versioned temporal tables like DuckLake snapshots | delta source for A/B (and C) — §4 |
| replicate openivm with dbsp-net; results merged into a SQL Server table | **C** |
| the same, with a Delta catalog: dbsp-net output incrementally merged into a Delta table | **D** |

## 2. What the three projects are (one paragraph each)

**openivm** (CWI, MIT, ~57k lines C++, 1,799 commits, ~92% one author, very active; DuckDB v2.0.1 like us) is a
SQL-REWRITE IVM: at refresh it plans `ComputeDelta(...)`, rewrites the plan per operator (inclusion–exclusion
over base tables at "now" and their deltas), lets **lpts** turn the plan into SQL text, and runs that text plus
its own MERGE/DELETE templates. Deltas are rows with `openivm_multiplicity` (+1/−1) and a timestamp watermark.
It knows exactly **two source kinds, both hard-coded**: native DuckDB tables (DML intercepted by an optimizer
rule that appends to `openivm_delta_<t>` through DuckDB's storage internals) and DuckLake (snapshot change scans
built from DuckLake's C++ headers). DuckLake appears in 39 of 108 source files, ~30 `catalog_type` string
comparisons, 48 sites use native storage internals; there is **no source/target abstraction**. [01 §3, §5]

**lpts** (CWI, MIT) renders a bound, optimized DuckDB plan as one CTE-based SQL statement in DuckDB, Postgres,
Spark, Trino, Snowflake, BigQuery, … — **no T-SQL**, refuses DELETE/UPDATE/MERGE, verifies only the DuckDB
dialect by round trip. openivm cannot work without it. [02]

**dbsp-net** (Curt Hagenlocher, MIT, ~210k lines C#, very active; "research project") is a DBSP engine: SQL
`CREATE TABLE`/`CREATE VIEW` (own parser + planner, PostgreSQL/Feldera dialect) → circuit; feed
`PushArrow(batch, weights)`, `Step()`, read the output view's delta (Z-set) as Arrow; operator state (traces)
lives in the circuit and is persisted with `Snapshot.WriteAsync` together with source cursors. Its `ProgramRunner`
has an **Upsert** output mode (keyed MERGE per batch, idempotent) — exactly the apply shape fabricator wants.
The local checkout is on the unpushed `feature/pit-operator` branch (T-PIT / ASOF JOIN), 129 commits behind
`origin/main`. [03]

## 3. Findings that decide the options

1. **openivm over fabricator tables fails SILENTLY.** `CREATE MATERIALIZED VIEW ... FROM fab.*` very likely
   succeeds and creates `openivm_delta_<t>` inside SQL Server/Delta by CTAS, but capture skips every non-native
   catalog and writes made outside DuckDB (the normal case for SQL Server and lakehouse tables) are never seen;
   refresh then skips the incremental view without an error. Only full-recompute mode is maintained. [01 §5.3]
   (INFERRED from source; the first spike should confirm it.)
2. **openivm storing an MV in a fabricator catalog is large on both sides**: openivm always creates a DuckDB
   `CREATE VIEW` in the MV's catalog (fabricator refuses `CREATE VIEW`), uses `INSERT OR REPLACE`/`ON CONFLICT`
   (16 sites; fabricator advertises no unique constraint), `CREATE INDEX`, and DuckDB's positional `rowid` (98
   uses; ours is a key value). [01 §5.4, 05 §8(B)]
3. **SQL-rewrite IVM needs base tables "as of" the window end; SQL Server cannot give that except through
   temporal tables.** CDC has no AS-OF-LSN read, so `ΔR ⋈ S` with S read "now" is misaligned. A stateful DBSP
   circuit integrates every input itself and never reads base tables — the question disappears. [05 §4, 04 §9.1]
4. **The temporal-table idea works, but only with a "sealed" upper bound — MEASURED.** The period start is the
   transaction's BEGIN time, so a long transaction that commits after the reader's `t2` is stamped before `t2`
   (even before `t1`) and both windows miss it (measured: id 5 read 50 live, 5000 later). Also: stamps tick in
   ~4 ms steps (97 of 200 sequential pairs stamped at/below an earlier `SYSUTCDATETIME()`), and `AS OF` can show
   states that never existed (an order line without its header). Fix, measured over 8 windows with zero drift:
   `bound = min(SYSUTCDATETIME(), oldest active user transaction begin) − ≥1 s`, read in SNAPSHOT isolation;
   needs `VIEW SERVER PERFORMANCE STATE`. Write cost of a full 200k-row UPDATE: temporal 3.5×, CDC 1.2× (+ log
   2.5×), Change Tracking 2.6×, ledger 6×. A temporal delta read by period columns costs 10 logical reads vs
   ~7,300 for two `AS OF` reads. [04 §2]
5. **CDC is the exact, cheap source for a DBSP engine** (commit-LSN order, fabricator's `db.cdc.changes` with
   21-byte resumable positions and an initial snapshot handoff). Two gaps for Z-sets: the LOB before-image is
   NULL when the column was not updated, and the snapshot handoff is at-least-once under a running capture job
   (a heartbeat design is sketched, not built). Box / Azure SQL / MI only — not Fabric Warehouse. [04 §3]
6. **Applying deltas is fabricator's strong side.** SQL Server: stage the delta in a SQL Server table, then one
   pushed T-SQL MERGE plus the watermark update commit in ONE pinned SqlTransaction (a statement that writes a
   fabricator catalog gets no subtree pushdown, so staging is the pattern). Delta: MERGE with deletion vectors and
   `delta.set_transaction_version` puts an exactly-once watermark into the MV's own commit (BIGINT only). DuckDB
   allows only ONE written attached database per transaction, so MV and watermark must live in the same catalog;
   several Delta tables commit one after another, not atomically. [05 §3, §6]
7. **dbsp-net cannot take a DuckDB view definition directly**: no three-part names, no `::`, QUALIFY, ROWS
   frames, LIST/STRUCT, UDFs; no TIMESTAMPTZ/HUGEINT/BLOB/UUID/LIST/MAP/ENUM; and SILENT differences (INT/INT
   stays integer, DECIMAL AVG/division follow Feldera). The robust route is **Substrait → dbsp-net's public
   `LogicalPlan`**, a sibling of our `TSqlEmitter` reusing `SubstraitPlanDecoder`. [03 §2]
8. **dbsp-net does not load into fabricator as it is**: net10.0 only (a net8 copy compiled after four one-line
   shims — MEASURED), `Clast.DatabaseDecimal` 0.4.0 vs our 0.3.0 in one load context, its engineered-wood
   connector binds EW 0.4.0 NuGet types that moved in our pin 5921d7f9 (would fail at load — don't load it; use
   our CDF reader and MERGE), `K4os.Compression.LZ4.Streams` missing from our payload; custom operators need
   internal APIs (fork or `InternalsVisibleTo`). Snapshot fingerprints include assembly versions (an upgrade =
   rebuild state). Cold start: restore ~150 ms, but the first batch runs 2.5–5× slower (JIT) — every REFRESH in a
   short-lived Airflow process pays it. [03 §5, §8]
   **⇒ RESOLVED by the user's route, MEASURED [06]: dbsp-net as an in-tree submodule beside engineered-wood, the IVM
   part built for net10.0/net11.0 only.** Restore and build with SDK 11 raise no NuGet warning; `Clast.DatabaseDecimal`
   resolves to 0.4.0, which removes only two `init` setters EW never uses (0.3.0 is not an option: dbsp-net needs
   `DecimalBinary`); a dbsp-net GROUP BY over DECIMAL and an EW DECIMAL(38,10) Delta write/read ran correctly in ONE
   process on .NET 10.0.16 and 11.0.1, for both the PIT branch and origin/main. Remaining: pin DatabaseDecimal 0.4.0
   directly in the composition root (the one-folder publish keeps whichever DLL is newest on disk — measured: the 0.3.0
   file winning breaks the IVM part with a TypeLoadException); never reference `DbspNet.Connectors.EngineeredWood`
   (NuGet then swaps in released EW 0.4.0 and a Delta write fails); push the local PIT branch before pinning it; add
   the `dbsp-net` gitlink to the CI path filters and a net10 publish to a tier. Cost: 4 projects, ~3 s build, ~2.4 MB.
   Consequence of net10/11 only: no IVM in the net8 payloads (Linux Standard SKU, Fabric notebooks).
9. **Syntax.** DuckDB 2.0.1 (PEG parser) does not know `CREATE MATERIALIZED VIEW`; parser extensions get tokens,
   the first loaded extension that claims them wins, and openivm already claims `CREATE`/`ALTER MATERIALIZED
   VIEW` (and sets the parser override to `fallback`). `DROP MATERIALIZED VIEW` parses natively and throws
   NotImplemented, so no extension can claim it. Fabricator registers four optimizer extensions and the 2.0
   remote-pushdown hooks, but no parser/planner/operator extension, and plugins cannot register one. [05 §1]

10. **Fabric Warehouse as a delta source — MEASURED live [07], and it corrects an earlier claim of mine.** The
    warehouse publishes each transaction as exactly ONE Delta version (also multi-statement ones), but (a)
    fabricator's Delta provider cannot ATTACH a Warehouse item's `Tables` area today (`FabricLakehouse.Resolve`
    only knows Lakehouse items; `onelake://` finds no tables), (b) Delta `AT (TIMESTAMP)` gives PUBLISH time, 2.5-28 s
    after the commit (no commitInfo / in-commit timestamps; 15 of 26 instants disagreed with the warehouse), (c)
    no change data feed, no row tracking, deletion vectors inline. The warehouse's OWN time travel
    (`OPTION (FOR TIMESTAMP AS OF)`) is exact and commit-stamped (25/25, a 33 s transaction stamped at commit).
    ⇒ today: diff two warehouse `AT (TIMESTAMP)` reads (two scans per refresh); later: accept Warehouse items as a
    Delta root + a version-diff change function, cursors = Delta versions, never timestamps.
    **Built 2026-12-18** ([09](09-table-function.md) §11.13): the `onelake://` attach of a Warehouse item (fabricator
    0.2.20) + `<cat>.delta.diff` (the version-diff change function); the IVM Delta source uses it for any Delta table
    without a change data feed. Measured live on the warehouse: R, C, N, C, each equal to the warehouse's own result.

## 4. The options compared

| | A: openivm, sources in fabricator, MV in DuckLake/DuckDB | B: openivm, MV in SQL Server | C: dbsp-net in fabricator → SQL Server | D: dbsp-net in fabricator → Delta |
|---|---|---|---|---|
| works today | only full recompute (incremental silently skipped) | no | no | no |
| delta source | needs an openivm backend for `cdc.changes` / `delta.changes` / temporal | same as A | `cdc.changes` (exists), Delta CDF (exists), DuckLake changes (exists) | same |
| old-state reads | needed (SQL rewrite) → temporal + sealed bound on SQL Server, `AT (VERSION)` on Delta | same | **not needed** (state in circuit) | not needed |
| apply | openivm's own MERGE templates in DuckDB | openivm templates through fabricator (CREATE VIEW, ON CONFLICT, INDEX, rowid missing) | stage + pushed MERGE + watermark in one SQL Server txn (exists) | MERGE + `set_transaction_version` in one Delta commit (exists) |
| where the work is | openivm (C++, upstream or fork) | openivm AND fabricator | fabricator (C#) + dbsp-net (net8, deps, possibly a fork) | same as C |
| custom operators (T-PIT) | C++ rule per operator in openivm | same | dbsp-net operators (internals) | same |
| main risk | a fork of a fast-moving single-maintainer codebase; upstream acceptance of a provider interface | two codebases, many missing features | SQL frontend gap (translation + semantics), state persistence + cold start, consistency across sources | same, plus no atomicity across several Delta tables |
| effort | small for full-recompute use; several weeks for a real backend (+ review) | large on both sides | medium–large | medium (most complete exactly-once apply) |

Variants worth keeping in mind:
- **A-feeder (days, no openivm change):** before each refresh, fill openivm's `openivm_delta_<t>` from CDC/CDF.
  Sources must be quiet between feed and refresh, otherwise inclusion–exclusion drifts and never self-corrects.
  Useful as a measurement, not as a product. [01 §9 Option 1]
- **A-publish (days):** keep the MV native in DuckDB/DuckLake and MERGE openivm's published changes into a
  `fab.*` table in an `after` refresh hook. [01 §9 Option 3b]
- **lpts T-SQL dialect:** pays only for a refresh program that runs inside SQL Server without DuckDB; even then
  our own Substrait → T-SQL emitter (with its exactness and collation gates, checked by the TPC suites) is the
  better generator. [02]

## 5. Recommendation

1. **For MVs that land in SQL Server or Delta (the user's main interest): build C/D, fabricator-native with
   dbsp-net.** It fits where fabricator is already strong (exact delta capture, atomic apply with a watermark in
   the target, C# host), it avoids the old-state reads SQL Server cannot give, and custom operators (T-PIT) live
   in one C# engine. The hard parts are on the engine boundary, not in fabricator: the DuckDB → dbsp-net
   translation (Substrait → `LogicalPlan`), net8/dependency alignment (decide fork vs upstream with dbsp-net's
   author), and state persistence/cold start.
2. **openivm: use it where its model fits — MVs in DuckDB/DuckLake over DuckDB/DuckLake sources — and do not
   adapt it for fabricator now.** Over fabricator sources it is full-recompute only. A real fabricator backend
   is the right shape only as a small provider interface agreed with upstream (`ListSources`, `CurrentVersion`,
   `ChangeScan(from, to)`, `PinScan(version)`, `Verify`), which fabricator could implement with its existing
   change functions. Worth one conversation with the maintainer, not a fork.
3. **Temporal tables:** valid as a delta source and the right one for SQL-rewrite IVM on SQL Server (delta and
   AS-OF reads in one time domain) — but only with the sealed bound; for a DBSP engine CDC is cheaper on writes
   and exact by commit order. Expose both as fabricator change functions (§7).
4. **Surface:** start with functions (`fabricator_mv_create(name, sql, target, keys)`, `fabricator_mv_refresh(name)`
   or a PRAGMA), add syntax later in a form openivm does not claim. Keep the MV's metadata and watermark in the
   TARGET catalog (one-writer rule): a small `ivm` schema in the SQL Server database, or the Delta table's own
   commit (`set_transaction_version`) plus a state directory next to it on the host file system.

### Sketch of C/D (INFERRED, nothing built)

```
fabricator_mv_create('sales_by_day', $$SELECT ... FROM mssql.dbo.orders o JOIN mssql.dbo.lines l ...$$,
                     target := 'mssql.mv.sales_by_day', keys := 'day, region')
  1. bind the view in DuckDB → to_substrait → Substrait → dbsp-net LogicalPlan (refuse what does not map)
  2. compile circuit; initial load: base tables at one pinned position (CDC snapshot handoff / Delta version)
     pushed as +1 rows; MERGE output into the target; store program, cursors, state snapshot

fabricator_mv_refresh('sales_by_day')
  1. restore circuit state (or keep it warm in-process)
  2. per source: cdc.changes(p_prev, max_position, images 'both') / delta.changes(v_prev+1, v_new)
     → Arrow + weights (+1 insert/postimage, −1 delete/preimage) → PushArrow; Step until drained
  3. output Z-set → consolidate per key (−old/+new → upsert/delete)
  4. SQL Server: bulk-stage + pushed MERGE + watermark UPDATE, one SqlTransaction
     Delta:      MERGE + delta.set_transaction_version(..., expected := prev), one Delta commit
  5. snapshot circuit state with the new cursors; on crash the target watermark is the authority
```

## 6. Side findings (outside IVM, found on the way)

1. **FIXED in v0.2.19 (`37f22d2`, SQL Server and Delta).** Defect (released, every version with time travel): `AT (TIMESTAMP => <TIMESTAMPTZ>)` on SQL Server reads the
   wrong instant — `DateTime.Parse(at.Value, InvariantCulture)` (`SqlServerBackend.cs:4541`) converts a value
   carrying an offset to LOCAL time, then sends it as `datetime2`, while system versioning is UTC; measured one
   hour off on a UTC+1 client. Plain `TIMESTAMP` is unaffected. The Fabric Warehouse path shares the parse. Fix:
   parse with `DateTimeStyles.AdjustToUniversal | AssumeUniversal` (and keep 100 ns precision). Not fixed here.
2. **Stale project docs** (code is right): `docs/delta-transactions.md:129` says MERGE `RETURNING` is rejected
   (it works since ABI v98, `verify_delta_returning.test:131-151`). The same two stale lines in the local
   CLAUDE.md (MERGE RETURNING; Delta CDF timestamp bounds "not built" — built at ABI v70) were corrected there.
3. Fabricator's `AT` reads are never pushed: each reference is a full `FOR SYSTEM_TIME AS OF` scan and
   `EXCEPT ALL` runs in DuckDB (filters and join filters do reach the AS OF scan). HIDDEN period columns are not
   visible through the catalog.
4. openivm's LICENSE (MIT) carries the DuckDB template's copyright line ("Stichting DuckDB Foundation").
5. ivm-bench's "add Fabric" means two engines on Microsoft Fabric Spark (dbt-fabricspark over Livy, one with the
   openivm-spark JAR) — it tests the Spark port, not the DuckDB extension.

## 7. Proposed next steps (each needs the user's go)

| # | step | size | answers |
|---|---|---|---|
| 1 | **DONE (v0.2.19).** Fix the TIMESTAMPTZ shift in `AT (TIMESTAMP => …)` (SQL Server + Fabric path) with a gate, and the stale line in `docs/delta-transactions.md` | small | a released wrong-instant read |
| 2 | Spike openivm (built for v2.0.1, loaded into `build/release-v2`): CREATE over `fab.*` → confirm the silent skip; full mode; the A-feeder from CDC/CDF with `EXCEPT ALL` checks; cost of openivm's global hooks on fabricator workloads | days | 01 §10 Q1–Q4 |
| 3 | **DONE 2026-12-13, [08](08-dbspnet-spike.md).** Spike dbsp-net (submodule, net10, standalone process): one view over SQL Server tables fed from CDC **and** from temporal tables, output MERGEd into SQL Server with the cursor; compile + restore + first step measured in fresh processes. Open from it: CDC handoff next to a running capture job, the data-dependent first step after restore, in-process under the bridge | days | in-process vs sidecar; 03 open questions |
| 4 | Substrait → dbsp-net `LogicalPlan` translator prototype for a small SQL subset (filter, project, join, group by), with a refusal list for the silent-semantics cases | 1–2 weeks | the SQL-frontend gap |
| 5 | Fabricator change functions: `db.temporal.changes` + `db.temporal.sealed_position()`, a Z-set mode for `cdc.changes` (`_weight`, LOB fill, exact handoff) | 1–2 weeks | delta sources for both engines |
| 6 | Talk to the dbsp-net author (public operator API; DatabaseDecimal 0.4.0 in EW would be tidy but is not blocking — net8 is no longer needed, [06]) and to the openivm maintainer (provider interface) | — | fork vs upstream |

**2026-12-15:** the table-function design (`ivm_delta`: the caller owns the commit, sources of every kind, dbt)
and its step 1 are in [09](09-table-function.md). It takes dbsp-net's SQL, so step 4 above is not needed for it.

Open, not measured: Fabric Warehouse time-travel semantics and cost, Fabric SQL database support for
temporal/CT/CDC, whether a key-path MERGE's target scan gets the source keys as a join filter, snapshot restore
across net8/net10 payloads, ~~consistency of one REFRESH across several CDC tables (one LSN cut vs per-table
cursors)~~ (one cut per catalog since step 2, a reset brought to one position since 2026-12-19, 09 §11.14), and which semantics an MV promises (DuckDB's or dbsp-net's).
