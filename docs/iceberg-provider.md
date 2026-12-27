# An Iceberg provider on engineered-wood: the `ewiceberg` experiment

Status: **an EXPERIMENT (2026-12-03, user-decided); slices 1 and 2 built on branch `exp/iceberg-ew`, measured in §0a and §0b, and engineered-wood's corpora of tables
Spark, iceberg-rust and iceberg-go wrote read in §0c, and row-level DELETE / UPDATE through engineered-wood (#1107) in §0d, by identifier fields for any predicate in §0e, explicit transactions as a branch per changed table in §0h, the file-system catalog's commits on s3 in §0i, Microsoft Fabric's OneLake Iceberg catalog in §0j (read and write; a OneLake defect found), IcebergCompat on the Delta provider in §0k (the first engineered-wood finding: the materialized partition column has no field id).** First notes 2026-11-27 (EW
`32dabeff`); updated 2026-12-03 against EW `63a3ea26`, the pin since that day's bump.

## 0. The decision (2026-12-03)

- **Users get Iceberg from DuckDB's own `iceberg` extension.** It is well maintained and, with a REST catalog, does
  DDL, INSERT, UPDATE, DELETE, MERGE (merge-on-read), ALTER and every partition transform on v2 and v3. We do not
  replace it.
- **`ewiceberg` is an experiment to VALIDATE engineered-wood**: a provider that does everything through EW, reads
  included (like the Delta codec engine), with DuckDB's extension as the independent reference on the same tables.
  Its product is a list of checked EW findings, not a second Iceberg provider.
- Conditions: its own assembly `Fabricator.Iceberg`, in the payload only on request (like `-IncludeDeltaRs`);
  `ATTACH ... (TYPE fabricator, PROVIDER 'ewiceberg')`; suites behind an environment variable, outside the required
  tiers; nothing in the README while it is an experiment; row-level UPDATE/DELETE refused with a precise message
  until EW #956 (only deletes that cover whole files go through; #956 landed as #1107, wired in §0d); an exit decision once the comparison suites are
  green and the findings reported: keep as opt-in or remove.
- If a better catalog than RustFS's is needed (v3), it goes into `docker/docker-compose.yml`.

### What to check, by how much damage a defect would do

1. The column bounds EW writes into manifests: DuckDB prunes files on them, so a wrong bound is silently missing rows
   (the inverted decimal statistics of 2026-10 were this class). Filtered DuckDB queries over EW-written tables, all
   types, strings cut inside a character, NaN.
2. Partition transforms both ways (bucket, truncate, year/month/day/hour), also after partition evolution.
3. Delete files: DuckDB writes v2 position deletes, EW must apply them.
4. Schema evolution: DuckDB `ALTER`s, EW reads by field id.
5. Time travel; two writers (EW and DuckDB) on one REST catalog.
6. Types: decimal, uuid, `timestamp_ns`, `timestamptz`, binary, nested.

### The test rig: RustFS's Iceberg REST catalog (measured 2026-12-03)

Our pinned RustFS **1.0.4** already serves the Iceberg REST catalog (`/iceberg/v1/config`); no new image is needed.
1.0.5 brought many table-catalog fixes (1.0.7 is current); taking a newer image means re-measuring put-if-absent and
the service tier, as for the MinIO switch. Enabling it per bucket (a SigV4-signed empty `PUT /iceberg/v1/buckets/<b>`)
changes how that bucket's lifecycle rules apply, so it is NOT enabled on `fabricator`; a separate bucket `icewh` was
made for the probe.

DuckDB 2.0.1 with `iceberg` `f979b5b28a` ran CREATE SCHEMA, CREATE TABLE, INSERT 1000, DELETE 100, UPDATE 4 against it
with correct results and three snapshots. It needs `INSTALL avro FROM core` first (our builds look for autoinstalls in
the local repository) and `SIGV4_REGION` / `SIGV4_SERVICE` in the ATTACH; without them DuckDB derives the AWS service
from the host name and fails with "Could not parse AWS service from host: localhost:9000/iceberg" (the options are
from the DuckDB smoke test in RustFS's repository, `duckdb_smoke.py`):

```sql
INSTALL avro FROM core; INSTALL iceberg FROM core;
CREATE SECRET rfs (TYPE s3, KEY_ID '...', SECRET '...', REGION 'us-east-1',
                   ENDPOINT 'localhost:9000', URL_STYLE 'path', USE_SSL true);
ATTACH 'icewh' AS ice (TYPE iceberg, ENDPOINT 'https://localhost:9000/iceberg',
       AUTHORIZATION_TYPE 'sigv4', SECRET rfs, SIGV4_REGION 'us-east-1', SIGV4_SERVICE 's3');
```

Limits of RustFS's catalog (its documentation): format v1 and v2 only (so no v3 deletion vectors; DuckDB writes v2
position-delete files there), no staged create, no multi-table transaction, a DROP keeps the objects.

EW's REST client refuses `sigv4` (`NotSupportedException`; it does none, basic and oauth2), but
`RestCatalogOptions.HttpMessageHandler` takes a handler, so we sign ourselves. v3 needs either EW's file-system catalog
(DuckDB reads it with `iceberg_scan`) or a REST catalog that supports v3 (Lakekeeper or Polaris in docker-compose).

## 0a. Slice 1, the read path: built and measured (2026-12-03, branch `exp/iceberg-ew`)

`dotnet/Fabricator.Iceberg` (published with `publish-managed.ps1 -IncludeIceberg`): `PROVIDER 'ewiceberg'`, read-only.
REST catalogs (`endpoint`, `authorization_type 'sigv4'` signed by our own handler with the keys of the s3 secret the
ATTACH names, `sigv4_region`, `sigv4_service`, `tls_verify`) and file-system catalogs (no `endpoint`; the ATTACH path is
the warehouse). Planning (`TableScan`: pruning, delete index, the snapshot's schema), deletes and reading by field id
(`IcebergTableReader`) are engineered-wood's; files go through DuckDB's file system (the Delta provider's
`TableFileSystems`), so DuckDB's secrets apply. The host's filters reach `TableScan.Filter` through `DeltaFilterBuilder`;
`AT (VERSION => <snapshot id>)` and `AT (TIMESTAMP => ...)` map to `UseSnapshot` / `AsOfTime`.

```sql
ATTACH 'icewh' AS ew (TYPE fabricator, PROVIDER 'ewiceberg', endpoint 'https://localhost:9000/iceberg',
       authorization_type 'sigv4', SECRET rfs, tls_verify false);
```

Measured against DuckDB's `iceberg` extension on tables DuckDB wrote through RustFS's REST catalog (format v2):
eight tables (17 types incl. decimal(28,4), time, timestamptz, uuid, blob, list/struct/map and a NULL row; bucket,
truncate, day, year, identity and bucket+month partitioning, the last with position deletes; ADD, RENAME, INT->BIGINT
and DROP COLUMN with an UPDATE), `EXCEPT ALL` both ways empty for every table; 32 filtered counts equal (comparisons,
IN, LIKE, IS NULL, a struct member, filters on partition columns of every transform); every snapshot of two tables
(`AT (VERSION => ...)`, 8 snapshots, each with its own schema) equal. Probe scripts: the session scratchpad
(`ewp_setup.sql`, `ewp_compare.sql`), not yet a suite.

What it found:

- **No engineered-wood defect on this read path so far.**
- Interop (a suggestion for EW, not a defect): `IcebergArrowSchema` maps `uuid` to plain `fixed_size_binary(16)`, as
  Iceberg Java does, and DuckDB types that BLOB (`u = '...'` then compares bytes with text: 0 rows where DuckDB's
  extension finds 1). We add the canonical `arrow.uuid` extension at our boundary (top-level columns only so far).
- Ours: `TableScan`'s builder methods change the scan they are called on, so the fallback "plan without the filter"
  after an unbound filter planned with the filter again; a struct-member filter (`st.a < 100`) is not pushed, because
  `DeltaFilterBuilder` names it `st.a` and Iceberg binds by path.

Not covered yet: format v3 (RustFS's catalog is v1/v2 only), tables written by other engines (EW's Spark corpus), the
write path (the bounds EW writes, item 1 of the checklist), nested uuids.

## 0b. Slice 2 (the write path), v3 and the suite: built and measured (2026-12-03)

**Write path.** `CREATE SCHEMA` / `DROP SCHEMA`, `CREATE TABLE`, `DROP TABLE`, `INSERT` and `CREATE TABLE AS` go through
engineered-wood's `IcebergTable.AppendAsync` (its `IcebergDataFileWriter` writes the Parquet files and their metrics,
its snapshot producer commits). Ours (`IcebergWrite.cs`): a DuckDB Arrow schema becomes an Iceberg schema with new field
ids (TINYINT/SMALLINT/UTINYINT/USMALLINT -> int, UINTEGER -> long, TIMESTAMP_NS -> timestamp_ns, a FixedSizeBinary(16)
with `arrow.uuid` -> uuid; HUGEINT, UBIGINT, INTERVAL, ENUM, UNION, BIT are refused), and DuckDB's batches are brought to
the Arrow layout engineered-wood's writer takes (it casts nothing): small ints widened, the TIMESTAMPTZ zone label set
to UTC, the list element and map key/value names. Partitioning: `PARTITIONED BY (col)` (identity) or
`WITH (partition_spec = 'bucket(4, id), day(ts), truncate(3, name)')`; `WITH (format_version = '3')`; options with a dot
in the name pass through as table properties. Each statement commits by itself (a DuckDB ROLLBACK does not undo it;
since §0h an explicit transaction writes to a branch and COMMIT publishes it).
UPDATE / DELETE: an Iceberg table offers no row identity, so the host refuses them before the provider is asked; row-
level changes wait for EW #956. DuckDB's UUID reaches us as text (the boundary's standard encoding), so a UUID column
is written as an Iceberg string.

Measured (DuckDB's extension reading what engineered-wood wrote, against a local truth table): 3,000 rows of 18 types
(multi-byte and emoji strings around the 16-character bound truncation, NaN, negative decimals, dates and timestamps
before 1970, NULL) over three files, bucket+day (669 files) and truncate partitioning: `EXCEPT ALL` both ways empty,
32 filtered counts equal while DuckDB pruned files on the bounds engineered-wood wrote. **No engineered-wood defect.**
Ours: `MapArray.Values` is the value array, not the entries struct (a NullReferenceException on the first map column).

**v3.** RustFS's catalog is v1/v2 only, so docker-compose has an `iceberg` profile (user-approved): Apache's REST catalog
`apache/iceberg-rest-fixture:1.10.1` (what DuckDB's iceberg extension tests against) on :8181 over a second RustFS
without TLS on :9100 (Java's S3FileIO would need our self-signed certificate in a truststore, and the `fabricator`
bucket of the suites stays out of it). `docker compose -f docker/docker-compose.yml --profile iceberg up -d`. Measured:
engineered-wood reads DuckDB's v3 tables with deletion vectors (DELETE and UPDATE), timestamp_ns and VARIANT exactly as
DuckDB does; DuckDB reads engineered-wood's v3 table (timestamp_ns, timestamptz, bucket) identically to the truth, and
`_row_id` runs 0..1999 over 2,000 rows (row lineage: `first-row-id` 0 and 1000 per snapshot, `next-row-id` 2000 in the
catalog's metadata). **No engineered-wood defect.**

**The suite.** `test/verify_ewiceberg.test` (231 assertions) holds both directions on the iceberg rig: DuckDB writes
(v2 and v3) and engineered-wood reads, engineered-wood writes and DuckDB reads and prunes, time travel through
`AT (VERSION => getvariable(...))`, and the refusals. Gated by `FABRICATOR_EWICEBERG=1`, so it is in neither tier; it
installs DuckDB's iceberg and avro extensions from core (the runner gives each run an empty home). Run:

```
FABRICATOR_EWICEBERG=1 FABRICATOR_MANAGED_DIR=<payload published with -IncludeIceberg> \
  build/release-v2/test/unittest.exe --test-dir . "test/verify_ewiceberg.test"
```

Control: without the `arrow.uuid` annotation it fails (`BLOB <> UUID`); the `EXCEPT ALL` comparison alone would not
have caught that, the column-type assertion does. Re-runnable (it drops every table first); passed twice in a row.

Still not covered: tables written by other engines (now §0c), the SigV4 path in a suite
(RustFS's catalog needs the bucket switched to table mode first, by hand), nested uuids, equality deletes (DuckDB does
not write them), row-level DML (EW #956).


## 0c. Tables other engines wrote: engineered-wood's own corpora (2026-12-03)

Engineered-wood keeps corpora of tables written by other engines, with what each writer read back from them
(`engineered-wood/test/EngineeredWood.Iceberg.Tests/TestData/corpus`, see its README): 23 tables from Spark 4.1.2 +
Iceberg 1.12 (every partition transform, deletion vectors, position and equality deletes, v1, v1 → v2 and v2 → v3
upgrades, schema and partition evolution, type promotion, nested types, name mapping, hive-layout `add_files`, defaults,
variant shredded and not, branches, a compaction), 8 from iceberg-rust 0.11 and 5 from iceberg-go 0.8. 36 tables, 145
table × snapshot states.

**How it is read.** The tables were written under a neutral location (`file:/tmp/ew-iceberg-corpus/spark/wh`, ...) and
every location in their metadata is absolute under it. `ATTACH '<copy>' (TYPE fabricator, PROVIDER 'ewiceberg',
moved_from '<recorded location>')` reads such a copy (like DuckDB's `allow_moved_paths`): one resolver registration
relocates every location, and a small read-only catalog of ours (`CorpusCatalog`) finds the tables, because
**engineered-wood's `FileSystemCatalog` cannot**: it knows a namespace only by a `.namespace-properties.json` file, which
Iceberg Java's Hadoop catalog does not write (Spark's corpus has none), and only `v<N>.metadata.json` names
(iceberg-go and iceberg-rust write `<NNNNN>-<uuid>.metadata.json`). Everything past finding the metadata file is
engineered-wood's: snapshot selection, planning, deletes, schema evolution, reading. DuckDB's extension reads the same
copy with `iceberg_scan('<table dir>', allow_moved_paths := true, version := ...)`.

**Measured. No engineered-wood defect.**

| check | result |
|---|---|
| every state, every row, against DuckDB's extension (`EXCEPT ALL` both ways over the rows as text) | 133 of 133 that DuckDB reads; the column types equal except `fixed[N]`, which DuckDB types `ICEBERG_FIXED(N)` and we BLOB (same values) |
| the 12 states DuckDB cannot read (below), against Spark's own rows | 12 of 12 |
| row counts against the writer's, every state it recorded | all equal |
| Spark's 178 filtered results (`rows_by_filter`: its filters at every snapshot, computed by Spark over the materialized rows) | 178 of 178; DuckDB 162 of 162 it reads |
| `_file`, `_pos`, `_spec_id` of every Spark table, and `_row_id` / `_last_updated_sequence_number` of every v3 state the three writers recorded | 48 of 48 (DuckDB's `_row_id`: 11 of the 12 Spark v3 tables; `t_javatypes` it cannot read) |
| generated: for every state, every primitive top-level column, five of its own values (min, max, quartiles) under `= <> < <= > >=`, `IN`, `IS [NOT] NULL`, pushed to engineered-wood, against the same filter over a local copy (`scripts/ewiceberg_corpus_pushdown.py`) | 14,801 checks, 0 wrong counts (23 errors, all ours: the two below), 2.5 min |

Of note: the UUID filter on `t_javatypes` that Iceberg Java's planner answers wrongly (it plans no task and loses a row,
apache/iceberg#14216, the corpus README's "UUID pruning") engineered-wood answers right (3 of 4 files kept, the row
found). Pruning is real, not vacuous: of Spark's 178 filters 170 reach engineered-wood (the other 8 are `STARTS WITH`,
which reaches us as a LIKE the host does not push), and 141 of those plan fewer files than the unfiltered plan (whose
file counts equal Iceberg Java's); the `tstz` equality keeps 1 of 24.

What DuckDB's extension (2.0.1) does not read: `v1_v2` ("Snapshot ... must have a non-negative 'sequence-number'": a
v1 snapshot in a table upgraded to v2 has none, and Spark reads it), `t_javatypes` ("Invalid union discriminant value:
(-2)": Iceberg Java writes a `fixed` partition value as bytes, apache/iceberg#17501; fastavro refuses it too), and
`hivepart` / `namemap` with `allow_moved_paths` ("cannot join incompatible paths" for files that `add_files` put under
`<table>/src/`). Not checked further, nothing filed.

**Ours, built for this:** `moved_from` + `CorpusCatalog`; the metadata columns `_file`, `_pos`, `_spec_id`, `_row_id`,
`_last_updated_sequence_number` as virtual columns (engineered-wood fills them; `_partition` left out, its type is the
table's partition type); and filters on DATE, TIMESTAMP, TIMESTAMPTZ, fixed and binary columns now reach
engineered-wood. The shared `DeltaFilterBuilder` keeps those constants out on purpose (its Delta stats pairing is not
settled), so it takes a column-aware hook that only `ewiceberg` passes: a date as `DateOnly`, a timestamp as a
`DateTimeOffset` at offset zero, bytes as bytes, as engineered-wood's Iceberg binder takes them for the column's type.
Nanosecond timestamps stay out (the host's constant is a `DateTimeOffset`, whose 100 ns tick would round the bound, and
a rounded bound can prune a file that holds a match). Delta is unchanged.

**Found in fabricator, not in engineered-wood (in the released 0.2.15; FIXED in 0.2.16, docs/value-crossings.md, which also records the silent DECIMAL truncation they led to):**
1. A string constant holding a NUL byte breaks the scan: the host renders it raw into `native_filter`, the spec crosses
   the ABI as a C string and ends at the NUL, so the JSON is cut (`Expected end of string ... $.native_filter`).
   Delta's codec engine (`native_read false`), `ewiceberg` and SQL Server with `remote_pushdown 'false'` fail that way;
   SQL Server's remote pushdown puts the NUL raw into the T-SQL and SQL Server stops reading there (`Unclosed quotation
   mark`). Delta's native engine is not affected.
2. A DECIMAL(38) constant beyond `System.Decimal` (29 digits) fails the scan instead of staying unpushed: the filter
   constant reader throws `OverflowException` (Delta's codec engine, `ewiceberg`; SQL Server reads it). A CTAS into
   SQL Server with such a value fails the same way in `complete_bulk`.

**The suite.** `test/verify_ewiceberg_corpus.test` (638 assertions, 13 s) is GENERATED from the corpus files by
`scripts/gen_ewiceberg_corpus_test.py` (regenerate after an engineered-wood bump): the table list, every state against
DuckDB's extension and the writer's count, the four DuckDB-unreadable tables against Spark's rows, Spark's 178 filtered
counts, and the metadata/lineage columns as an md5 over the writer's values. Gated by `FABRICATOR_EWICEBERG=1`, in no
tier; no container needed (local files), but network for DuckDB's extension; run from the repository root. Control:
with DATE literals shifted ten years back it fails at `t_bucket`'s `dt = '1990-04-04'` (0 instead of 1).

## 0d. Row-level DELETE and UPDATE through engineered-wood (2026-12-04, EW `294110d4`)

Engineered-wood's main gained row-level DELETE and UPDATE for Iceberg (#1107: copy-on-write and merge-on-read, as Spark
4.1 with Iceberg 1.12 runs them), RowDelta conflict validation (#1105), and writers for deletion vectors (v3) and
file-scoped position deletes (v2). MERGE is on its branch `feat/iceberg-merge-1108`, not in main yet. The experiment
takes EW `294110d4` (on `exp/iceberg-ew` only; the release line stays on `63a3ea26`). For Delta that range brings docs,
a deletion-vector sizing change and `RowDeleteMode`'s move to `EngineeredWood.TableFormat` (two `using`s); the option
records we construct are unchanged.

**How it is wired.** `ewiceberg` answers the host's predicate DML (ABI v93/v94, `ITableBinding.DeleteWhere` /
`UpdateWhere`). The host hands a DELETE or UPDATE over when every predicate node and every SET value renders exactly
(a SET value: a constant, a column, integer `+ - *`). The binding builds engineered-wood's predicate with the same
column-typed literals the scan uses (`DeltaFilterBuilder.BuildExact` with the typed hook) and calls
`IcebergTable.DeleteAsync` / `UpdateAsync`. The mode and the isolation level are the table's
(`WITH ("write.delete.mode" = 'merge-on-read', "write.update.mode" = 'merge-on-read')`, default copy-on-write,
serializable), as Spark reads them; each statement commits a snapshot of its own, like an INSERT, and a DuckDB
ROLLBACK does not undo it (until §0h: in an explicit transaction the snapshot goes to the transaction's branch). Two things of ours came with it:

1. **The host's UPDATE gate passed a fixed `exact_strings = false`** to the exact serializer, where the DELETE gate
   reads the provider's flag. So every UPDATE with a string predicate went to the rowid path. It reads the flag now.
   SQL Server is unchanged: its ordinary tables report `false` (collation), and its external tables offer no
   predicate UPDATE; Delta offers none at all.
2. **A DELETE engineered-wood answers without a count** (Spark's metadata-only delete: the filter covers whole files,
   which are removed unread, `RowsAffected` null) is counted by us: the live rows the removed files held in the
   snapshot the DELETE replaced (a file's record count, less its deletes where it has some). Exact also when the commit
   was retried over a concurrent one.

**Measured.** `test/verify_ewiceberg_dml.test` (210 assertions, GENERATED by `scripts/gen_ewiceberg_dml_test.py`; gated
like the other ewiceberg suites): format v2 and v3, each copy-on-write and merge-on-read, ten statements over a table
of three files (a DELETE of a whole file, DELETEs of some rows, one with OR, one on a date range, one matching
nothing; UPDATEs with integer arithmetic, of a string and a decimal, of a date, to NULL, and one that moves rows to
another group). After every statement the table equals a local DuckDB table that ran the same statement, read through
`ewiceberg` AND through DuckDB's iceberg extension, which so reads the deletion vectors and position-delete files
engineered-wood wrote; every reported count is DuckDB's; in v3 every surviving row keeps its `_row_id`.
**No engineered-wood defect.** Control: our whole-file count replaced by 0 fails at the first DELETE (0 instead of 100).

**Not handed over, so refused** (the rowid path; since §0e only on a table WITHOUT identifier fields, which has no row identity): a predicate or SET value
the host does not render exactly, such as a function (`id % 2`, `upper(s)`) and, measured, a TIMESTAMP or TIMESTAMPTZ
constant (the strict serializer keeps them out; DATE goes through). The refusal is the host's generic
"requires a table with a primary key or unique index", which names the wrong cause for this table. Not built: MERGE
(engineered-wood's branch), RETURNING, row identity from `_file` / `_pos` for the rest.

## 0e. Identifier fields as the row identity: the rowid route (2026-12-04)

Iceberg has no identity (auto-increment) column. Its primary key is the schema's **identifier fields**
(`identifier-field-ids`): one or more columns that together identify a row, each required, primitive, not `float` or
`double`, not inside a list or map, and **not enforced**. `ewiceberg` now reports them as the table's row identity
(top-level ones; a table with one inside a struct keeps none). So what the host cannot hand over exactly (a function in
the WHERE or a SET value, a TIMESTAMP constant, §0d) takes the host's rowid route: DuckDB evaluates the statement
itself and hands over the key of every row to change and, for an UPDATE, its new values. Since engineered-wood's MERGE
landed (#1108, `37e05187`, taken by the experiment the same day) those rows are the SOURCE of a MERGE by key
(`IcebergTable.MergeAsync`): a DELETE is `WHEN MATCHED THEN DELETE`, an UPDATE `WHEN MATCHED THEN UPDATE SET c =
source.c, ...`. One snapshot, in the table's `write.merge.mode` at its isolation level, and only the files the source
keys' range can reach are read. (The first cut built a key filter and one CASE per assigned column; it could not take
more than 1000 different values per column, and could not store into a TIMESTAMP column without a zone, both because
the values travelled as literals. The MERGE's source carries them in the column's own Arrow type, so both limits are
gone.) A key handed over twice is dropped when its values agree and refused when they do not.

**Setting them.** `CREATE TABLE ... PRIMARY KEY (a, b)` writes them; a CREATE TABLE AS takes
`WITH (identifier_fields = 'id')`; a table Spark gave `SET IDENTIFIER FIELDS` has them already.

**⚠ Not enforced, so checked.** Two rows can share a key, and both would be changed although DuckDB selected one.
Before any change the rows the keys name are counted in the current snapshot; more rows than keys and the statement is
refused with nothing changed. What is left is the window between that count and the commit, in which another writer
could add a row with a selected key.

**Measured.** `test/verify_ewiceberg_dml.test` is 278 now (GENERATED as before). The four variants get
`identifier_fields = 'id'` and three more statements by the rowid route (a DELETE with a function, an UPDATE with
`upper()`, an UPDATE with a value per row in two columns), each compared with the local table through `ewiceberg` and
DuckDB's extension. A table with a compound PRIMARY KEY (v3, merge-on-read updates): a function over both key columns,
a DELETE on a timestamp range, an UPDATE of a TIMESTAMPTZ column. A duplicate key refused for a DELETE and an UPDATE,
nothing changed. A table without identifier fields still refuses and is still served by the predicate route. Mutants:
the duplicate check off fails at the duplicate DELETE; every CASE branch given the first group's value fails at the
first per-row UPDATE.

**Measured on the MERGE route** (287): as above, plus an UPDATE of a TIMESTAMP column without a zone by the rowid route
(refused by the literal route: engineered-wood's evaluator has no cast to `timestamp_ntz`, so the predicate route still
cannot do it), and a value per row for 3000 rows, all different. Mutants: the duplicate check off fails at the
duplicate DELETE; the MERGE setting only the first assigned column fails at the first two-column UPDATE.

**DuckDB's MERGE INTO** works on such a table (measured: update, delete and insert in one statement, right result), but
the host lowers it to its rowid operations, so it commits THREE snapshots (update, delete, insert), not one: not
atomic, and a reader can see the steps. One snapshot needs a MERGE shortcut from the host to `MergeAsync`: built, §0f.
Not built: identifier fields inside a struct.

**RETURNING (built 2026-12-04).** `ewiceberg` declares `dml_returning`, so DELETE / UPDATE / INSERT / MERGE INTO ...
RETURNING are planned. The host sends a RETURNING statement down the rowid route always, so DELETE and UPDATE need
identifier fields; engineered-wood returns counts, not rows, so the rows are read back: a DELETE's from the snapshot
the MERGE replaced (what it read; a concurrent change to those rows would have failed its conflict check), an UPDATE's
from the MERGE's own snapshot (the values as stored, after the store assignment), an INSERT's are the appended rows
themselves (Iceberg adds no values of its own). Two things the probe found: (1) the INSERT's rows must go back as
COPIES: a conformed batch can hold the host's own buffers, which the host frees once the call returns (handing the
originals back ended the process with an AccessViolationException); (2) DuckDB sets EVERY column for an
UPDATE ... RETURNING, the key included, so a SET column that is a key column must carry the key's own value and leaves
the MERGE's source (a MERGE by key cannot change the key: an UPDATE that would is refused). Also seen: a DuckDB UUID
column created through `ewiceberg` is an Iceberg `string` (DuckDB hands UUIDs over as text, §0b), so RETURNING gives
VARCHAR there, rightly. Measured: verify_ewiceberg_dml 698 (each returned value counts): in all four variants a DELETE,
an UPDATE and an INSERT with RETURNING, and a MERGE INTO ... RETURNING `merge_action` by the compound key, each equal
to what DuckDB returns for the local table. Mutants: the DELETE's rows read from the new snapshot, the UPDATE's from
the old one, both caught.

## 0f. MERGE INTO as one snapshot (2026-12-04)

DuckDB runs a MERGE INTO as one operator per action, and on a fabricator catalog each action is the host's own DML
(the rowid DELETE / UPDATE, the bulk INSERT), so on `ewiceberg` every action committed by itself: an UPDATE + DELETE +
INSERT made THREE snapshots, a reader could see the steps, and an action that failed left the earlier ones committed.
Now it is ONE engineered-wood `MergeAsync`.

**How.** A new capability, `merge_single_commit`: the provider commits a buffered MERGE as one change. The host already
had the mechanism for Delta (a MERGE with two row-addressing actions marks its transaction buffered, mid-statement, by
a second `BeginTransaction(explicit)`, because a Delta rowid is a position another action can shift); with the
capability it marks every MERGE INTO with two or more writing actions and no RETURNING. `ewiceberg` reads the second,
explicit begin of an autocommit statement's transaction as that mark, and its rowid DELETE / UPDATE and its bulk INSERT
then STAGE their rows instead of committing (as copies in the table's Arrow types: the host frees its buffers when each
action's call returns). The transaction's commit runs them as one `MergeAsync` by the identifier fields: the source is
every staged row with a column naming its action, a DELETE is `WHEN MATCHED AND action = n THEN DELETE`, an UPDATE
`WHEN MATCHED AND action = n THEN UPDATE SET c = source.c` (its own columns: two UPDATE actions may set different
ones), the INSERTs `WHEN NOT MATCHED AND action = n THEN INSERT`; columns an action does not carry are NULL in its rows.
INSERT actions alone are one append. A refusal at the commit fails the statement with nothing written.

**⚠ What one MERGE by key cannot do, and is therefore refused.** DuckDB matched by the statement's ON condition, which
need not be the identifier fields. An INSERT of a row whose key a target row already holds would, in one MERGE by
that key, MATCH that row: no clause would apply and the row would be dropped without a word. It is refused (Iceberg
does not enforce identifier fields, so the three-snapshot path wrote a second row with that key). Also refused, as for
a single statement: keys that name more rows than DuckDB selected, and one row changed by two actions. The checks read
the snapshot current at the commit; what is left is the window between them and the commit.

**⚠ Not in a user's transaction.** Inside BEGIN ... COMMIT the statements after the MERGE must read its rows, so there
the mark is ignored and the actions commit one by one (since §0h to the transaction's branch, which COMMIT publishes
with the rest of the transaction). Not with RETURNING either (the host does not mark it: the returned rows are read back from each action's own
commit).

**Measured.** The probe first: on a 20-row v3 table an UPDATE + DELETE + INSERT added one snapshot where it had added
three, and DuckDB's extension read the same rows. `test/verify_ewiceberg_dml.test` is 777 now (GENERATED as before).
In all four variants (the merge-on-read ones now also with `write.merge.mode` = merge-on-read, so there the rowid route
and MERGE INTO write deletion vectors or position deletes too) two MERGE INTO statements, an UPDATE + DELETE + INSERT
whose source reads the target, and a DELETE + two UPDATEs on different columns, one of them WHEN NOT MATCHED BY
SOURCE; after each the table equals the local DuckDB table through `ewiceberg` and through DuckDB's extension, and
exactly ONE snapshot was added. A table of its own: the existing-key INSERT is refused at the commit, the DELETE of the
same statement is not applied, no snapshot; two UPDATE actions on different columns plus an INSERT, one snapshot; two
INSERT actions, one append; in a user's transaction two snapshots and the same result. Mutants, each caught: the
capability off (the first snapshot count reads 3), the existing-key check off (the MERGE that must be refused
succeeds), every MATCHED clause given the first action's tag (the first comparison with the local table). verify_ewiceberg
231 and the corpus 638 unchanged; the host change is a capability no shipped provider declares, and the hermetic tier on
that build is unchanged (103/103, 13617). STILL NO EW DEFECT.

## 0g. Column defaults, ALTER TABLE, partition transforms (2026-12-04)

**Measured first** (the user asked how they stand). Engineered-wood reads both of Iceberg's defaults the way DuckDB's
extension writes them: `CREATE TABLE ... DEFAULT` (initial- and write-default), `ADD COLUMN ... DEFAULT` (the rows
already there read the initial-default), `SET DEFAULT` / `DROP DEFAULT` (write-default only). It also reads a table
DuckDB repartitioned with writes from both engines before and after. The gaps were `ewiceberg`'s own:
- An INSERT whose column list leaves a column out failed on every table ("the rows have no column"). The suites only
  ever inserted whole rows.
- `VALUES (..., DEFAULT)` stored NULL instead of the write-default. `ewiceberg` reported no defaults, so DuckDB's
  binder put NULL in: **wrong values** on every table another engine wrote with defaults.
- `CREATE TABLE ... DEFAULT` dropped the default without a word.
- ALTER TABLE was refused entirely.
- Transforms worked only through `WITH (partition_spec)`. The host refused them in PARTITIONED BY, with a message
  about Delta.
- Partition fields were named `id_bucket` and `s_trunc`, where Iceberg Java and DuckDB use `id_bucket_4` and
  `s_trunc_2`.

**Built** (user: "bau 1 bis 4").

1. **Defaults** (`IcebergDefaults.cs`).
   - `CREATE TABLE ... DEFAULT` becomes the write-default; in v3 it is the initial-default too, as DuckDB's extension
     and Iceberg Java's `AddColumn` write them.
   - A v2 table gets the write-default only. DuckDB's extension reads and applies that, although it refuses to create
     one (spec, Java and engineered-wood all allow it).
   - The literal is read per type: decimal scale and precision checked; timestamps to the nanosecond; BLOB in DuckDB's
     `\xHH` form. A TIMESTAMPTZ must name its offset, because DuckDB would read it in the session's time zone, which
     the provider does not know.
   - The write-defaults are reported to DuckDB as constants (`ColumnDefaults`), so `VALUES (..., DEFAULT)` uses them.
   - A column an INSERT leaves out gets its write-default from `ewiceberg` (`IcebergWrite.Conform`), else NULL; a
     required column with neither is refused. INSERT ... RETURNING and a MERGE INTO's INSERT conform the same way.
2. **ALTER TABLE** (`IcebergAlter.cs`), through engineered-wood's `SchemaUpdate`, `PartitionSpecUpdate` and
   `PropertiesUpdate`. Each statement is one metadata commit with retries; no data file is rewritten.
   - ADD COLUMN, with or without DEFAULT. A DEFAULT is the initial- and the write-default and needs v3: refused on v2,
     with what to do instead.
   - SET / DROP DEFAULT change the write-default only; the initial-default stays.
   - DROP COLUMN and RENAME COLUMN, with IF [NOT] EXISTS.
   - Type promotion. A change that is not one is refused with Iceberg Java's message.
   - DROP NOT NULL; RENAME TO.
   - `SET (format_version = '3')` is an upgrade.
   - `SET (identifier_fields = 'id')` gives the table its row identity, so the rowid route (§0e) works on a table
     created without one.
   - SET / RESET of Iceberg properties (with a dot); unknown option names are refused.
   - Refused: SET NOT NULL (Iceberg Java refuses it), a change of a field inside a struct (`SchemaUpdate` names
     top-level columns), SORTED BY, comments.
   - SET PARTITIONED BY replaces the default spec. Fields not listed are removed; new ones are added with Java's
     names; fields that stay keep their place, so `(b, a)` over `(a, b)` changes nothing. The same list again commits
     nothing; RESET PARTITIONED BY makes an unpartitioned spec. Data files keep the spec they were written with.
3. **Host** (capabilities, which no shipped provider declares; `ewiceberg` declares both):
   - `partition_transforms`: a native PARTITIONED BY reaches the provider as terms, a column as a quoted identifier
     and a transform as `bucket(4, "id")`. For CREATE TABLE [AS] they go in the options JSON as `partitioned_by`, with
     no partition columns; for SET PARTITIONED BY, in the alter doc's `columns`. For the other providers nothing
     changes, except that their refusal no longer names Delta.
   - `strict_defaults`: a CREATE TABLE DEFAULT that is not a constant is refused rather than left out. Leaving it out
     stays the general rule, for SQL Server, where the server applies its own.
   - `ewiceberg`'s CREATE TABLE also refuses an unknown option now; a typo such as `fromat_version` used to be
     ignored.
4. **Suite** `test/verify_ewiceberg_ddl.test` (377 assertions, gated like the others; run twice in a row, green both
   times).
   - What is stored comes from the REST catalog's metadata: initial- and write-default per field, the partition
     specs, the format version, the identifier field ids.
   - What the rows hold is read through `ewiceberg` and through DuckDB's extension, with tables and ALTERs made from
     both sides.
   - ⚠ The metadata must come from the catalog, not the bucket. A DROP leaves the earlier table's metadata.json files
     behind, and their versions can be higher: the first draft read the newest file and failed on its second run.
   - ⚠ DuckDB's extension listed a column renamed through `ewiceberg` under its old name in `duckdb_columns()` for the
     rest of the session, while its reads bound the new name.
   - Mutants, each caught: the write-defaults not reported (`VALUES (..., DEFAULT)` NULL again), a left-out column given NULL instead of its write-default, no initial-default on CREATE (the metadata check), `partition_transforms` off (a CREATE ... PARTITIONED BY a transform refused), `strict_defaults` off (`DEFAULT now()` dropped without a word, as before), ADD COLUMN without its default, SET PARTITIONED BY keeping the old fields. `verify_ewiceberg` 231, `verify_ewiceberg_dml` 777 and the corpus 638 are
     unchanged; the tiers on this build with its own payload (EW `37e05187`): service 94/94 - 138165, hermetic 103/103 - 13617, both identical to the floors.

**Not reachable from DuckDB:** engineered-wood #1121 (MERGE with schema evolution). DuckDB has no
`MERGE WITH SCHEMA EVOLUTION` (measured: a parser error), so no statement asks for `MergeOptions.MergeSchema`.

STILL NO EW DEFECT.

## 0h. Explicit transactions: a branch per changed table (2026-12-05)

**Before.** The user asked which DML in explicit transactions `ewiceberg` could support, as the Delta provider does.
Until now, inside `BEGIN ... COMMIT` every `ewiceberg` statement committed by itself, read the newest snapshot, and a
ROLLBACK undid nothing. That is the `deltars` provider's behaviour, and it broke the Delta provider's rule never to fall
back silently to non-atomic behaviour.

**Measured first**, with a C# probe straight against engineered-wood and DuckDB on the rig:
- Every operation of engineered-wood's `IcebergTable` takes a `branch`. Apache's REST catalog fixture accepted an
  append, a DELETE and an UPDATE to a branch (copy-on-write on v2, deletion vectors on v3). An operation on the branch
  reads the branch head: an UPDATE and a DELETE of rows appended on the branch each matched one row.
- While the branch existed, DuckDB's iceberg extension and `ewiceberg` both read `main` unchanged, and both read the
  branch head through `AT (VERSION => <head>)` identically.
- One catalog commit with `SnapshotRefs.PublishBranch` and `RemoveRef` moved `main` to the head; both read the result
  identically.
- After DuckDB's extension committed to `main`, our check (is `main` still where the branch started?) refused the
  publish, and `main` kept the other writer's row only. An append-only branch's files, appended again onto the moved
  `main` (`AppendFiles`), gave both writers' rows.

**Built** (`IcebergTxn.cs`; the provider, the table binding and the rowid route pass the branch on):
- **Reads.** A table's first real read pins `main`'s snapshot then; a schema-only bind does not pin. After the
  transaction's first write to the table, its reads see the branch head. Each table is pinned on its own: there is no
  one instant for all tables, as the Delta provider has. `AT (...)` reads what it names, not the transaction's changes.
- **Writes.** The first write creates the branch at the pinned snapshot (`SnapshotRefs.SetBranch`, a catalog commit
  without a snapshot), or at `main`'s current snapshot for a table the transaction has not read. Every write goes to the
  branch: INSERT and CREATE TABLE AS (`AppendAsync`), the predicate DELETE / UPDATE (`DeleteAsync` / `UpdateAsync`), the
  rowid route and RETURNING (`MergeAsync`), and MERGE INTO (its single-commit mark, §0f, is ignored in a transaction;
  its actions go to the branch one by one and COMMIT publishes them together). The duplicate-key check of the rowid
  route counts in the branch head.
- **COMMIT**, one catalog commit per table:
  - `main` still where the branch started: `main` becomes the branch head and the branch goes. Every snapshot of the
    transaction becomes visible at once; the COMMIT adds none.
  - `main` moved, and the transaction only appended to the table and never read it: its files are appended again onto
    the new `main` (one more snapshot), as a plain INSERT would be.
  - Otherwise a conflict: nothing of that table is committed, the remaining branches are removed, and the COMMIT fails
    with `transaction conflict on <table>: ...; retry the transaction`. Tables are committed one after the other, so a
    conflict on one leaves the ones before it committed, as with the Delta provider.
- **ROLLBACK** removes the branches and drops the tables the transaction created.
- **DDL.** CREATE TABLE is immediate (other sessions see the empty table until a ROLLBACK drops it), as the Delta
  provider does it. ALTER TABLE is refused in an explicit transaction: an Iceberg schema belongs to the whole table, not
  to a branch, so a ROLLBACK could not undo it. DROP TABLE and CREATE OR REPLACE are immediate, and refused on a table
  the transaction has changed.
- A table that was empty when the transaction read it, and that another writer has written to since: the
  transaction's first write to it is a conflict at once (its reads saw no rows, its write would see some).

**Compared with the Delta provider** ([delta-transactions.md](delta-transactions.md) §4):

| | Delta provider | `ewiceberg` |
|---|---|---|
| DELETE / UPDATE in a transaction | need deletion vectors | any mode: copy-on-write, position deletes, deletion vectors |
| UPDATE of rows the transaction inserted | refused ("COMMIT the inserts first") | works (the branch holds them) |
| ALTER TABLE | buffered, before the data changes | refused |
| what COMMIT writes | one fused commit per table | the transaction's snapshots, published at once (time travel sees the ones in between) |
| a concurrent writer | Spark's ConflictChecker, rows rebased across deletion vectors | the first committer wins, except a blind append |
| snapshot of the reads | one instant for all tables | per table, at its first read |
| across tables | not atomic | not atomic (the REST catalog's `/transactions/commit` would be; engineered-wood has no client for it) |

**What it costs.**
- The branch is in the table's metadata while the transaction runs; other engines see it among the refs. A process that
  dies mid-transaction leaves `fabricator_txn_<id>` behind, to be removed by hand (`ALTER TABLE ... DROP BRANCH` in
  Spark).
- The snapshots of a transaction that rolled back or lost a conflict stay in the metadata, referenced by nothing, until
  `expire_snapshots` removes them; their files are orphans until then.
- Every statement is still one catalog commit, on the branch, plus one for the first write and one at COMMIT.
- In v3, the row ids a rolled-back transaction took are not reused (the spec allows gaps).

**Suite** `test/verify_ewiceberg_txn.test` (419 assertions then, 452 with §0i; gated like the others; green twice in a row): the same flows on v2
copy-on-write, v2 merge-on-read and v3 merge-on-read (each checked through `ewiceberg`, DuckDB's extension and the
REST catalog's refs), the conflicts with another connection and with DuckDB's extension as the other writer, the DDL
rules, two tables in one transaction, AT inside a transaction, and the duplicate-key check on the branch head. Ten mutants, each caught: no transaction state (another connection sees
the changes), reads not pinned, reads not on the branch head, a re-append whatever the transaction did, a publish
without the check (a lost update of the other writer's row), ROLLBACK keeping the branch, ROLLBACK keeping a created
table, ALTER allowed, the rowid route writing to `main`, and the duplicate-key count read from `main`. `verify_ewiceberg` 231,
`verify_ewiceberg_dml` 777, `verify_ewiceberg_ddl` 377 and the corpus 638 are unchanged. Only `Fabricator.Iceberg`
changed, which the default payload leaves out, so the tiers are not affected.

STILL NO EW DEFECT.

## 0i. The file-system catalog on s3: commits guarded by the named secret (2026-12-05)

engineered-wood's `FileSystemCatalog` (Hadoop layout: `v<N>.metadata.json` plus `version-hint.text`, no server; what
`ewiceberg` uses when the ATTACH has no `endpoint`) commits version N+1 by creating `v<N+1>.metadata.json` if it is
absent (`ITableFileSystem.TryWriteAllBytesAsync`), the same primitive the Delta provider's commit uses. On s3 that is
atomic only through our `S3CommitFileSystem` (one PUT with `If-None-Match: *`), which the file-system factory picks
when the s3 secret the ATTACH NAMES is in the ambient. `ewiceberg` took the secret only for SigV4 and never set it, so
its file-system catalog on s3 went through DuckDB's httpfs, whose exclusive create is not guarded.

**Measured** with `test/repro/ewiceberg_fs_race.py` (6 writer processes x 8 single-row INSERTs, one table, the rig's
RustFS):

| run | committed | lost without an error | conditional PUTs that lost (collisions caught) |
|---|---|---|---|
| before, secret named | 26 of 48 (+1 loud: "ETag ... `v21.metadata.json` changed") | 21 | 0 |
| after, secret named, three runs | 48 of 48 each | 0 | 85, 71, 98 |
| after, secret not named | 32 of 48 | 16 | 0 |
| after, the credential not set (mutant) | 30 of 48 | 18 | 0 |

**Built:** the catalog keeps the named secret's credential and sets it, and puts the previous value back, around every
file system it creates (`FileSystemFor`). A writable file-system catalog on s3 without a named secret logs a warning
at ATTACH, as the Delta provider's does (READ_ONLY stays silent; an ATTACH without READ_ONLY is writable on DuckDB
2.0, so it warns). The REST catalog commits on the server and does not depend on any of this.

**Suite** `verify_ewiceberg_txn` 419 -> 452: §6 a file-system catalog on s3 with the secret named, a transaction's
branch on it, DuckDB's `iceberg_scan` reading the result by its path, no branch left in the newest metadata version;
§7 the warning (two of four ATTACHes). The race itself cannot run in a sequential suite: the guard-off mutant passes
the suite and loses 18 commits in the race; the warning-off mutant fails §7.

## 0j. Microsoft Fabric's OneLake Iceberg catalog (2026-12-05)

The user asked to test Fabric's Iceberg REST catalog with the stored service principal, as the Delta provider was
tested on Fabric ([Microsoft's guide](https://learn.microsoft.com/en-us/fabric/onelake/table-apis/iceberg-table-apis-get-started)).
The endpoint is `https://onelake.table.fabric.microsoft.com/iceberg`, the warehouse `<workspace>/<item>` (IDs, or
`Test/LH.Lakehouse`), the bearer token Entra's for `https://storage.azure.com/.default`. A Delta table appears as
VIRTUAL Iceberg metadata (format v2, written by XTable, `XTABLE_METADATA.sourceIdentifier` = the Delta version it was
synced from) and takes no commits; a native Iceberg table created through the catalog does.

**Built** (needed to reach it at all):
- `ATTACH 'Test/LH.Lakehouse' AS fab (TYPE fabricator, PROVIDER 'ewiceberg', endpoint
  'https://onelake.table.fabric.microsoft.com/iceberg', SECRET fabric_sp)`: the named azure secret rides the connection
  string (the Delta provider's marker), and every catalog request carries an Entra token from it
  (`AzureBearerHandler`; `authorization_type 'azure'` is the default when an azure secret is named, `oauth2_scope`
  overrides the scope). Any provider of the azure secret works (service principal, managed identity, CLI chain).
- Files go through the direct ADLS Gen2 file system with that secret, as the Delta provider's do (`FileSystemFor` sets
  the ambient ADLS credential beside the s3 one).
- OneLake names a table's location by workspace and item NAME over `abfss://`, but its manifests and data by GUID over
  `abfs://`. Two fixes: every root a table's metadata names is registered (location, `write.*.path`, each snapshot's
  manifest list: `RegisterTable` / `ResolverFor`, also when a REST table has a resolver of its own), and an `abfs://`
  root is served by the file system for the same container over `abfss://` (the resolver hands paths relative to the
  prefix; Azure storage is HTTPS either way). The vended SAS credentials are not used: engineered-wood keeps them but
  builds no storage client from them.

**Read, measured** on `Test/LH` (30 tables: 8 TPC-H, 19 in `dbo`, 3 dbt models), `ewiceberg` against the Delta provider
on the same tables AT the synced Delta version, `EXCEPT ALL` both ways (people-10m by count and a hash over all 10M
rows): every count equal, and every row equal except where OneLake's metadata itself is wrong:
- **⚠ A partitioned Delta table WITH COLUMN MAPPING gets NULL partition values in OneLake's virtual Iceberg
  manifests.** `arrownet_rtpart`, `arrownet_rtcdfp`, `fabricator_partclust` and `frag` read their partition column as
  NULL through `ewiceberg`, which is what the manifests say (`data_file.partition = {region: NULL}` for files under
  `...=US/` and `.../APAC/`), and what the Iceberg spec tells a reader to use. Control, on Fabric, same day: two tables
  written alike by the Delta provider, partitioned by `p`, synced to Iceberg after 8 and 16 s: with
  `column_mapping 'none'` the manifests hold `a`, `b`, `c` and `ewiceberg` reads them; with `column_mapping 'name'` they
  hold NULL. Delta keys partition values by the PHYSICAL name (`col-<uuid>`), and the conversion evidently looks them up
  by the logical one. An Iceberg reader of such a table reads the column as NULL, so a filter on it is a wrong answer
  (measured: `WHERE region = 'US'` 0 rows through `ewiceberg`, 3 through the Delta provider). Not engineered-wood's and not ours; reporting it to Microsoft is the user's call. (`test/repro/ewiceberg_fabric_partition_control.py`
  creates and drops the two tables.)
- `fabricator_migvar`: the virtual Iceberg schema leaves the VARIANT column out (Iceberg v2 has no variant).
- DuckDB's own iceberg extension cannot read these virtual tables: "Iceberg schema 0 contains no fields" (OneLake writes
  an empty schema 0 beside the current schema 1).

**Write, measured** (`test/repro/ewiceberg_fabric_write.py`, native tables `ewice_w_cow` / `ewice_w_mor` in `dbo`,
dropped at the end): CREATE (format v2), INSERT, DELETE and UPDATE by predicate and by the rowid route, MERGE INTO,
copy-on-write and merge-on-read (position deletes), an explicit transaction with its branch (Fabric's commit endpoint
accepts the `set-snapshot-ref` / `remove-snapshot-ref` updates; the branch was visible during the transaction and gone
after COMMIT), a ROLLBACK, DROP. After every step `ewiceberg` and DuckDB's iceberg extension (Microsoft's setup, vended
credentials) read the same rows.

`verify_ewiceberg_txn` 452, `verify_ewiceberg` 231, `verify_ewiceberg_dml` 777, `verify_ewiceberg_ddl` 377 and the
corpus 638 on the local rig are unchanged with these changes. Fabric itself is reached by the three scripts in
`test/repro/` only (a live tenant, not a suite).

**Follow-up the same day** (the user's questions):
- **Column mapping mode.** The affected tables use `delta.columnMapping.mode = name`; the control was repeated with
  `id`: NULL partition values too. Every column-mapped partitioned table is affected.
- **IcebergCompat.** Microsoft recommends `IcebergCompatV2` (no deletion vectors) or `IcebergCompatV3` (with them) "for
  the most complete conversion". engineered-wood writes all three versions (`delta.enableIcebergCompatV1/V2/V3`), and
  each MATERIALIZES the partition columns in the Parquet files, so an Iceberg reader would find the values in the file
  even if OneLake's manifests stayed NULL; whether OneLake then fills the manifests (which pruning needs) is NOT
  measured. Our Delta provider refuses `delta.enable*` in `WITH` today, so testing it needs a small change first (a
  `WITH (iceberg_compat = 'v2'|'v3')` key); V3 needs row tracking, which is on by default.
- **Iceberg to Delta.** A native Iceberg table written through the catalog gets OneLake's virtual Delta log in 4 to 7 s
  (`_delta_log/latest_conversion_log.txt`: "Succeeded"), and the Delta provider reads it. `test/repro/ewiceberg_fabric_types.py`
  creates `dbo.ewice_types` (no partitions) and `dbo.ewice_types_part` (`PARTITIONED BY (cat, day(c_timestamptz))`),
  23 columns of every type `ewiceberg` writes, 6 rows (extremes, NULLs, unicode, pre-1970), and LEAVES them for the
  Fabric UI (SQL analytics endpoint, Spark). Through the Delta provider: every row equal to `ewiceberg`'s on the common
  columns; the TIME column is dropped (as documented); the day transform adds a column `partition_col_DAY_c_timestamptz`
  (DATE, the UTC day, right on every row incl. 1969-12-31). Not covered: Iceberg `uuid` (DuckDB's UUID reaches
  `ewiceberg` as text and is written as a string) and `fixed`.
- **⚠ A second session could not read a table the first had written** ("No file system is registered for
  `abfss://Test@onelake...`"): the next load response named the table's location and manifest list by GUID while the
  manifests inside named the files by workspace and item NAME, a root no metadata field names. Fixed: per OneLake host,
  every workspace spelling the catalog has seen (the ATTACH path's, and any in a location, write path or manifest list)
  is registered, and OneLake's DFS endpoint serves both forms. (engineered-wood's `StorageLocation` makes `abfs://` and
  `abfss://` one Azure location, so one registration per workspace covers both schemes; registering both was refused as
  a duplicate.) Local suites unchanged.

STILL NO EW DEFECT.

## 0k. IcebergCompat on the Delta provider, measured on Fabric (2026-12-05)

The user asked whether IcebergCompat on the Delta table would fix OneLake's NULL partition values (§0j), and whether
IcebergCompat expects the partition values in the Parquet files.

**Yes, it does.** The Delta protocol's writer requirements: IcebergCompatV1 "Require that partition column values
are materialized into any Parquet data file that is present in the table", placed after the data columns; V2
"Require that partition column values be materialized when writing Parquet data files". engineered-wood does this
for V1, V2 and V3 (`DeltaTable` / `PartitionUtils.AppendPartitionColumns`).

**Built:** `WITH (iceberg_compat = 'v1' | 'v2' | 'v3' | 'none')` on the Delta provider's CREATE (`DeltaWithOptions`).
It sets `delta.enableIcebergCompatV<n>`, and engineered-wood does the rest: the writer feature, column mapping
`name` when the table leaves the mode out, row tracking for V3, validation, and the materialized partition columns.
Ours: `column_mapping = 'none'` beside it is refused, because our `'none'` reaches engineered-wood as "not given"
and it would turn mapping on against the statement (found by the probe: the table got `name`). The property spelling
`"delta.enableIcebergCompatV2"` is refused with a pointer to the key. Writes to such a table go through
engineered-wood's writer on both engines: under `PROVIDER 'delta'` (native writes) the files hold the partition
column, which DuckDB's writer leaves out. Gate `test/verify_delta_iceberg_compat.test` (54, hermetic, engine-doubled):
the control (column mapping without IcebergCompat: two columns per file), V2 and V3 (features, configuration, three
columns per file, DELETE, UPDATE, CTAS), the refusals. Mutants caught: the key mapped to `false`; the `'none'` check
removed. Hermetic tier on this build (its own payload): 105/105 - 13725 = the floor 103 / 13617 plus the new suite
on both engines.

**Measured on Fabric** (`Test/LH`, tables written by the Delta provider, partitioned by `p`, dropped afterwards):

| table | OneLake manifest partition values | `ewiceberg` reads `p` | `WHERE p = 'a'` via Iceberg / via Delta |
|---|---|---|---|
| `column_mapping 'none'` (§0j) | a, b, c | a, b, c | right |
| `column_mapping 'name'` / `'id'` (§0j) | NULL | NULL | 0 / 2 |
| `iceberg_compat 'v2'` (+ `deletion_vectors false`) | NULL | NULL | 0 / 2 |
| `iceberg_compat 'v3'` | NULL | NULL | 0 / 2 |

IcebergCompat does not change what OneLake writes: every column-mapped partitioned table gets NULL partition values
in its virtual Iceberg manifests (the conversion log says "Succeeded" each time).

**⚠ An engineered-wood finding (the first of the experiment), with no effect here.** The materialized partition
column is written WITHOUT a Parquet `field_id`, while every other column carries one (`parquet_schema` of the files:
`col-…:1`, `col-…:3`, the partition column `col-…:-`). `AppendPartitionColumns` builds the Arrow field with no
metadata, where the data columns get `PARQUET:field_id` from `ColumnMapping.SetParquetFieldIds`. The Delta protocol's
column mapping writer requirement is general: "Write the 32 bit integer column identifier as part of the `field_id`
field of the `SchemaElement` struct". An Iceberg reader matches columns by field id, so the column is invisible to
it. Measured with engineered-wood patched locally to add the id (a separate payload, the source restored, nothing
committed): the files then carry `col-…:2`, and `ewiceberg` STILL reads NULL, because engineered-wood's reader (as
Iceberg Java's) takes an identity partition's value from the manifest, "a null value included, whether or not the
file also holds the column" (`FileProjection`). So on Fabric the outcome is decided by OneLake's manifests alone; the
missing id would matter to a reader that reads the column from the file. Reporting it to engineered-wood is the
user's call; we run upstream engineered-wood unpatched.

**Known and fixed in Apache XTable, which OneLake uses as its converter (checked 2026-12-05):**
- **#972** "identity partition values become NULL in Iceberg when column mapping is enabled" is exactly OneLake's
  defect (the partition value looked up by the logical name in `add.partitionValues`, which Delta keys by the
  physical name), reproduced there on XTable 0.3.0 and 0.4.0. Fixed by **#973** (merged 2026-11-01), which is IN
  `0.5.0-incubating` (released 2026-11-23; `compare` of the merge commit against the tag: the tag is ahead).
- **#1013**: column statistics are looked up by the logical name too, so a table CREATED with column mapping gets no
  min/max/null counts at all (no file pruning by statistics, results right), and one that enabled mapping later and
  renamed a column gets another column's statistics (wrong results under a filter). Fixed by **#1014** (merged
  2026-11-22), NOT in 0.5.0 (`compare`: diverged), only on main (0.6.0-SNAPSHOT).
- OneLake's manifests for our column-mapped tables carry NULL partition values and NO bounds or null counts
  (measured on `arrownet_rtpart`, `frag`, `fabricator_sorted`, `tpch_sf0_01.nation`): both symptoms, so OneLake's
  converter predates #973, whatever its exact version or fork. Still open there: #983 (generated partition columns
  NULL under column mapping, PR #1036), #977, #911.

## 0l. UniForm for Iceberg on the Delta provider: engineered-wood's converter (2026-12-08, EW `3549b3bc`)

EW `3549b3bc` (pinned on this branch as `64b1903`) brings a UniForm converter seam (#1127: `DeltaTableOptions.
UniversalFormatConverters`, run after each commit on every commit route, failures to `OnPostCommitMaintenanceFailure`)
and an Iceberg converter (#1128 / #1134, package `EngineeredWood.DeltaLake.UniForm.Iceberg`): for an IcebergCompat V1
or V2 table it writes Iceberg metadata in the Hadoop layout under `<table>/metadata/`, partition values read from
`add.partitionValues` by PHYSICAL name (so not XTable's #972 defect), and a name mapping by physical AND logical names
(so a file without Parquet field ids still resolves). Without a registered converter EW refuses every write to a table
with `delta.universalFormat.enabledFormats` set. Its differences from delta-spark are in EW's `doc/known-issues.md`.

**Built** (`Fabricator.Delta/DeltaUniForm.cs`): `DeltaWriter.Options` now takes the table's file system, and every
table this provider opens (44 call sites, mechanical) gets one lazy `iceberg` converter when that file system knows
its root (`ITableRootLocation`: `DuckDbTableFileSystem`, `S3CommitFileSystem`) and the root is local or `s3://`. The EW
converter is built on the first conversion and writes through the TABLE's file system, so its `vN.metadata.json` commit
is guarded exactly as the Delta commit is. OneLake and ADLS get no converter; on OneLake writes are allowed instead,
since OneLake converts itself (measured below), and on plain ADLS EW's refusal stands. No new WITH key: the property is a plain
one and passes through quoted, like `"delta.logRetentionDuration"` (the user's call, 2026-12-08); a CREATE with it and
without `iceberg_compat` V1/V2 is refused (the converter would fail after the commit and only log it).

**Measured** (DuckDB's `iceberg` extension as the reference, `iceberg_scan` on the table folder):
- Suite `test/verify_delta_uniform.test` (313, GENERATED by `scripts/gen_delta_uniform_test.py`, gated
  `FABRICATOR_EWICEBERG`, both engines): column mapping `name` / `id` x partitioned / not, ten statements each (INSERT,
  INSERT ... SELECT, DELETE, UPDATE, a partition move, RENAME COLUMN, INSERT, ADD COLUMN, INSERT, OPTIMIZE), after
  each: EXCEPT ALL both ways empty, and the row count, `region = 'US'`, `region IS NULL`, `amount > 50` through Iceberg
  equal to a local DuckDB table that ran the same statements; the renamed and added columns under their names; a type
  set (17 columns incl. NaN, -inf, -0.0, emoji, 1900/1960, list / struct / map, DECIMAL(38,10)); CTAS; CREATE OR
  REPLACE (Iceberg keeps its history: 2 snapshots); the two refusals; a control without the property has no
  `metadata/`. Mutants: converter no-op (fails at the first comparison), the refusal off (fails at §1).
- The third mutant (my re-casing of the key in `DeltaWithOptions.CanonicalKeys`) SURVIVED, and rightly: DuckDB 2.0.1
  keeps a quoted WITH key as written (`"delta.fooBarBaz"` arrives in the log as is), so the entry was dropped. The
  comment there that says DuckDB lowercases every WITH key is 1.5-era.
- S3 (RustFS), the same 40 steps with the secret named and without: equal (without, the ATTACH warns as for Delta).
- Concurrent writers on S3 (secret named): 6 processes x 8 INSERTs into one partitioned table, three runs: Delta 48
  rows, Iceberg 48, EXCEPT ALL both ways empty, no errors; 28-31 Iceberg metadata versions for 49 Delta commits, so
  conversions collided and the next commit caught up, as EW documents. 4 x 6 once more: 24 = 24.
- Tiers on this build (payload without Iceberg): hermetic 105/105 - 13725, service 94/94 - 138165 (the floors;
  `verify_plugin_install` first failed only because the worktree lacked `build/test-plugins/collide`, built and
  re-run: 45). The converter is registered on every local / s3 table, so this is the no-UniForm neutrality check.

**OneLake, measured 2026-12-08 (`test/repro/delta_uniform_fabric.py`, `..._allow.py`; tables `dbo.ewuni_p`
(partitioned) and `dbo.ewuni_np` left in Test/LH).** With EW's converter switched on for abfss:// (an experiment
switch, removed again): OneLake had already written `v1.metadata.json` (Hadoop layout, the same folder, its location
`abfs://<guid>@onelake.../<guid>/Tables/dbo/<t>`) before EW's first conversion, and EW refused every conversion
("a table in the Hadoop layout lives where its metadata is", the table being reached by name over abfss://), 5 of 5
commits per table, a log warning each; EW wrote no file, OneLake's conversions all "Succeeded" up to the latest
version. OneLake's catalog then read `ewuni_np` equal to Delta and `ewuni_p` with NULL partition values (`p = 'a'`
0 instead of 5: XTable #972, §0k); DuckDB's `iceberg_scan` fails on OneLake's metadata ("Iceberg schema 0 contains no
fields", §0j). So no converter on OneLake. Instead `AllowWritesWithoutUniversalFormatConversion` (EW's opt-out, never
set by us before) is now true for OneLake roots only (`DeltaUniForm.OneLakeConvertsItself`): control without it, an
INSERT into either table is refused by EW (DELTA_UNIVERSAL_FORMAT_NOT_MAINTAINED); with it, both succeed, OneLake
names the new Delta version in its Iceberg metadata 4-5 s later, and its catalog reads 12 rows / 1 marker row, equal
to Delta. Plain ADLS keeps the refusal (nothing converts there).
- Not measured: plain ADLS, IcebergCompat V3 (#1130), a conversion that keeps failing (only a log warning), the
  latency a conversion adds to each commit.

## 0m. UniForm with IcebergCompat V3, and the commit replay (2026-12-09, EW `5921d7f9`)

EW upstream main `5921d7f9` (26 commits over `3549b3bc`) converts IcebergCompatV3 tables (#1130 / #1142): an Iceberg
v3 table, Delta's row tracking as Iceberg's row lineage (`_row_id`), deletion vectors copied into Puffin files under
`metadata/`. And a conversion now REPLAYS each Delta commit since the last one as its own Iceberg snapshot (#1129),
classified as delta-spark classifies it; it converts in ONE snapshot instead (diffing the files) when more than
`IcebergConversionOptions.MaxPendingCommits` (100) are pending, the table was never converted, a commit file is gone,
UniForm/IcebergCompat was off in between, or another Iceberg writer changed the table. New: `IcebergConversionOptions`
(`MaxPendingCommits`, `OnConverted`). Also: an IcebergCompat table's data files are written with PLAIN booleans
(Iceberg Java's vectorized reader refuses RLE) — MEASURED to change nothing for us: 0.2.17 (EW `3549b3bc`) already
wrote PLAIN booleans, both for an IcebergCompat table and for a plain one (control); EW's RLE default does not reach
the pages our writes produce. The option records we construct are unchanged; the converter's two-argument constructor
is unchanged; our code compiled unchanged.

**Built** (branch `ew-uniform-v3` in `fx-v2-pick`, local): EW pinned at `5921d7f9`; the CREATE refusal of V3 with
UniForm is gone (`DeltaWithOptions`: UniForm needs `iceberg_compat` 'v1', 'v2' or 'v3'; a missing or 'none' one is
still refused); `OnConverted` is logged (`Fabricator.Delta.UniForm`, Information: versions, mode, reason, snapshots).

**Measured:**
- Probe first (V3, partitioned, DVs on): after INSERT, DV DELETE and two merge-on-read UPDATEs `iceberg_scan` equals
  Delta (85 rows), format version 3, a Puffin file, `_row_id` = `__delta_row_id` for all 85, every Delta commit its own
  snapshot (`Incremental`; the CREATE `Full (NotYetConverted)`, 0 snapshots).
- The suite's ten steps on V2 and V3 x mapping name/id x partitioned/not, locally AND on S3 (RustFS, secret named):
  80 of 80 steps equal; after each, Iceberg's snapshot count = the steps so far that change data (RENAME and ADD
  COLUMN add none, OPTIMIZE compacted and added one); V3 lineage equal throughout; CTAS + CREATE OR REPLACE 2 snapshots.
- `test/verify_delta_uniform.test` 313 -> 802 (generator `scripts/gen_delta_uniform_test.py`): V3 variants, the
  snapshot count after every step (derived from the steps, not copied), on V3 the rows whose `__delta_row_id` EQUALS
  Iceberg's `_row_id` = every row (positive form: a mismatch count would pass on an empty join or NULLs; control: the
  same join with `_row_id + 1` gives 0 of 85), format version 2/3 in every metadata.json, deletion vectors in the log
  and Puffin files only on V3, the type set and CTAS/REPLACE on both. Green on both engines. Mutants: the V3 refusal
  back (fails at line 505), the refusal gone (line 41), no converter (line 53).
- `__delta_row_id` exists only on the native read path, so the V3 lineage is read through a second catalog with
  `native_read true`, refreshed before each check. Without the refresh that found an older defect, now
  known-limitations 1.34: after a RENAME COLUMN through one catalog, a second catalog that cached a `column_mapping
  'id'` table fails its next read ("malformed plan ... some columns have a field id and some do not"); the same on
  0.2.17 and without UniForm or IcebergCompat. FIXED the same day for v0.2.18, and measuring it for the fix showed
  `name` mapping was NOT unaffected: there the renamed column read as NULL, and on the provider scan a dropped column
  read as the first column's values (known-limitations 1.34, gate `verify_delta_stale_columns`).
- S3 race (`test/repro/delta_uniform_s3_race.py`, 6 processes x 8 commits, secret named): V3 INSERTs x2 and V3
  INSERTs mixed with DELETEs x3: no error, Delta = Iceberg, row ids all equal, 48 snapshots for 48 data commits with
  only 28-34 Iceberg metadata versions, i.e. conversions collided and the next one replayed what was missed. V2 mixed
  x3: 3-5 DELETEs refused loudly ("concurrent modification ... Retry the statement", copy-on-write), nothing lost
  silently, Delta = Iceberg, one snapshot per commit. Control without UniForm (copy-on-write): 10-11 refused, so the
  refusals are Delta's, not the converter's.
- Tiers on the bump (payload from the bump alone): hermetic 105/105 - 13725, service 94/94 - 138165 (the floors);
  hermetic again on the payload with the code change: 105/105 - 13725. ewiceberg suites on the bump (`-IncludeIceberg`
  payload): 231 / 777 / 377 / 452 / 638, unchanged. (The first ewiceberg run failed on the rig: the REST fixture's
  SQLite catalog in the container's /tmp had survived an unclean stop as `SQLITE_BUSY`; container recreated.)
- Not measured: OneLake with V3 (no converter runs there; OneLake's own conversion of V3 tables not checked), a replay
  beyond 100 pending commits (the one-snapshot fallback), the latency a conversion adds.

## 0n. A change feed through row lineage: `iceberg.changes` (2026-12-17, EW `90b849fc`)

For incremental view maintenance over Iceberg (doc 10 on the `ivm` branch, the user's idea:
require v3 and use `_row_id` / `_last_updated_sequence_number`). Iceberg has no change files; engineered-wood has no
changelog scan, but everything one needs is public: `TableScan.UseSnapshot(..).PlanFilesAsync()` gives a snapshot's
`FileScanTask`s (data file, data sequence number, `first_row_id`, the delete files that apply), and
`IcebergTableReader.ReadAsync(task, schema)` reads one task with the row lineage columns, each snapshot's deletes
applied.

**Built** (branch `feat/ewiceberg-changes` in `fx-v2-pick`, local; `Fabricator.Iceberg/IcebergFunctions.cs`): a
synthetic `iceberg` FUNCTION schema on every ewiceberg catalog (as the Delta provider's `delta` one), with
- `cat.iceberg.changes('ns.table', start_snapshot_id := s1 [, end_snapshot_id := s2])`: the table's columns (at `s2`'s
  schema), `_change_type` ('insert' / 'delete'), `_row_id`, `_last_updated_sequence_number`. `s1` exclusive, `s2`
  inclusive (default: the current snapshot), as Spark's changelog options. `s2` must descend from `s1`.
- `cat.iceberg.snapshots('ns.table')`: snapshot_id, parent_id, sequence_number, committed_at, operation,
  is_current_ancestor.
- `cat.iceberg.metadata('ns.table')`: table_uuid, format_version, location, current_snapshot_id,
  last_sequence_number, current_schema_id.
- `cat.iceberg.rewrite_data_files('ns.table' [, rewrite_all := true])`: engineered-wood's `RewriteDataFiles` (Java's
  bin-pack defaults), committed when it executes, refused inside an explicit transaction. Built because the gate needs
  a compaction (below).

**How `changes` reads** (plan `s1` and `s2`, key the tasks by data file path):
- **insert**: rows of the files live at `s2` and not at `s1` whose `_last_updated_sequence_number` > `s1`'s sequence
  number. The other rows of those files were carried over unchanged (copy-on-write, compaction): only their `_row_id`
  is kept.
- **delete**: rows live at `s1` in the files removed since, and in the files live at both whose deletes changed, less
  the carried-over ids and (second kind) the ids still live at `s2` in the same file. The reader applies each snapshot's
  deletes, so deletion vectors, position and equality deletes are all covered by the same diff.
- ⚠ **The new files are told by PATH, not by sequence number, which corrects doc 10 §3.** engineered-wood's rewrite
  (like Java's with `use-starting-sequence-number`) commits its files with the PLANNED snapshot's data sequence number;
  a filter "data sequence number > S(s1)" skips them, their carried-over ids never cancel the old copies, and a
  compaction reads as every row deleted. Measured with the mutant below.
- Refused: a table below format version 3; a row without lineage (a file written before an upgrade to v3); a
  carried-over `_row_id` that was not live at `s1` (inconsistent lineage); an unknown `s1`/`s2`; `s2` not descending
  from `s1`; a lineage that cannot be followed (an expired ancestor).
- Not built: the `replace`-snapshot shortcut of doc 10 §3 (a window of compactions only could be skipped without
  reading a file). Today a compaction is read in full and nets to nothing.

**Measured** (iceberg rig, payload `build/scratch/icechg`): gate `test/verify_ewiceberg_changes.test` (347, gated
`FABRICATOR_EWICEBERG`, in neither tier like the other ewiceberg suites). The same statements on a v3 copy-on-write and
a v3 merge-on-read table (the latter writes deletion vectors: checked by the snapshot operation): INSERT, UPDATE of one
row (exactly its old and new version, same `_row_id`), DELETE of two rows, a second DELETE in the same file (only its
row), a DELETE in another file, an UPDATE to the same value (a delete and an insert of equal values: lineage records a
change, the Z-set nets to nothing), a MERGE (one snapshot), INSERT / DELETE / UPDATE by DuckDB's own iceberg extension
(it keeps `_row_id` through its UPDATE), a row born and deleted inside the window (absent from the whole-window feed),
a compaction (empty feed), ADD COLUMN (no snapshot) and an UPDATE after it (the old version reads the new column as its
initial default). After every snapshot: the exact feed, and the Z-set check against DuckDB's iceberg extension reading
`AT (VERSION => ...)` (start, less deletes, plus inserts = end, both ways; every delete a row of the start), with a
control that leaving the deletes out breaks it. Mutants, all caught: every row of a new file an insert (line 124), the
still-live ids not subtracted (329), deletes never compared (329), new files by sequence number (422, the compaction).
The `replace` shortcut and the inconsistent-lineage refusal are not gated (no writer here produces the second).

Not measured: equality deletes (no writer in the rig produces them), a table upgraded from v2, an expired `s1`, the
memory of a large compaction window (every carried-over id is held in a set), Fabric's OneLake catalog.

## 0o. IcebergCompat and UniForm switched on for an existing Delta table (2026-12-17, EW `90b849fc`)

`ALTER TABLE … SET (iceberg_compat = 'v1' | 'v2' | 'v3' | 'none')` and `RESET (iceberg_compat)` on the Delta provider
(`DeltaCatalog.IcebergCompatUpdates`), on top of the table-properties fix that routes ALTER SET through
engineered-wood's `AlterTablePropertiesAsync` (EW #1147, known-limitations 1.41). A version sets its key and removes
the other two (V1 → V2 in one statement; EW refuses two at once); `'none'` and RESET remove all three, and EW then
drops `iceberg` from `delta.universalFormat.enabledFormats` as Spark does. `'v3'` also sets `delta.enableRowTracking =
true` unless the statement names row tracking. UniForm is the plain property beside it, as at CREATE.

Measured first with the raw keys (2026-12-17), every rule engineered-wood's, as delta-spark 4.4 enforces it:

- V1/V2 refuse deletion vectors that are enabled OR were enabled before the commit, so switching them off in the
  same statement is refused; a table whose files carry a deletion vector is refused until they are rewritten
  (`OPTIMIZE` does it). Our catalog default has deletion vectors on, so V2 on a default table is two statements.
- Column mapping must be on or turned on in the same statement; Spark does not turn it on for an existing table
  (`RequireColumnMapping`, `autoEnableOnExistingTable = false`, read in delta `f7baebd16`), so neither do we.
- V3 is refused on a table whose row tracking is ENABLED ("disable row tracking first", Spark's
  CheckNoRowTrackingBeforeUpgradeV3) and also when the commit leaves it `false` ("V3 requires row tracking"); Spark
  sets the property only when it is absent. The way through: `row_tracking = false` in one statement, then V3
  with row tracking `true` (what `'v3'` adds). V3 cannot be switched off. V2 → V3 on a table whose files carry no
  row ids is refused (no backfill).
- The converter runs at the ALTER: ONE Iceberg snapshot for the table as it stands, then one per commit. DuckDB's
  `iceberg_scan` reads the files written before the switch exactly as the Delta provider does: files without Iceberg
  field ids (a table that had no column mapping), partition values from the manifests (no materialized partition
  columns in those files, filter on the partition column included), the pre-switch deletion vector on V3; under V3
  the pre-switch rows' `_row_id` is their Delta row id (89 of 89).

Gates: `verify_delta_tblproperties` §11 (hermetic: config, protocol, refusals, the converter's metadata.json and
format version; 195 → 250), four mutants caught (other versions kept, RESET removing nothing, no row tracking for V3,
the raw-key check gone); `verify_delta_uniform` gained a section per variant (V2 on a partitioned table without
column mapping, V2 with deletion-vector files after OPTIMIZE, V3) with `iceberg_scan` against the Delta read after
every statement (802 → 1040, both engines). Not measured: OneLake (no converter there; OneLake converts itself),
S3 (the converter is the same as at CREATE), a table Spark wrote.

## 0p. VARIANT refused on UniForm tables and under IcebergCompatV2 (2026-12-24, EW `13827e89` = v0.5.0)

Found while measuring the v0.5.0 bump (and the same on 0.2.25): a Delta table with `iceberg_compat 'v3'` + UniForm
took a VARIANT column; every commit then logged `UniversalFormatConversion failed ... NotSupportedException: Column 'v'
has the Delta type 'variant'` and no Iceberg metadata was written. engineered-wood's converter
(`IcebergSchemaConversion.ConvertPrimitive`) maps string, long, integer/short/byte, float, double, boolean, binary,
date, timestamp, timestamp_ntz and decimal; VARIANT stops the conversion (EW `doc/known-issues.md`, "A `variant`
column stops the conversion ... though IcebergCompatV3 allows the type"). EW has no hook before the commit
(`IUniversalFormatConverter` has only `ConvertAsync`), so the refusal sits at our seams: `DeltaUniForm.VariantRefusal`
(UniForm for Iceberg in the configuration, any version; or IcebergCompatV2, whose type allow-list in the Delta
protocol has no variant, which delta-spark enforces and EW, by its own known-issues, does not), called from CREATE
TABLE, the write path for CTAS / CREATE OR REPLACE / `SCHEMA_MODE 'overwrite'` (the statement's WITH and the existing
table's configuration), merge evolution, both ADD COLUMN paths, and the property setter behind `ALTER TABLE ... SET`
and `delta.set_tblproperties` (only the keys the statement sets, so a table another writer gave both can still switch
UniForm off). Gate `verify_delta_iceberg_compat` §5 (54 -> 102 per engine). An upstream fix would be the converter
mapping VARIANT to Iceberg v3's variant; nothing offered.

## 0q. VARIANT under UniForm with V3 (2026-12-27, EW `4004b004`)

engineered-wood #1269 (EW `980b5002`, merged 2026-12-24, after v0.5.0) maps a Delta VARIANT to Iceberg v3's variant,
with the per-path bounds Delta's statistics hold. MEASURED on EW `4004b004`: a UniForm table with `iceberg_compat 'v3'`
and a VARIANT column gets an Iceberg v3 table that DuckDB's iceberg extension reads as the Delta read does (both ways,
as text) after INSERT, UPDATE, DELETE, ADD COLUMN and OPTIMIZE, on both engines; under V1 the converter still refuses
the column ("an Iceberg table below format version 3 cannot hold: variant"). So `DeltaUniForm.VariantRefusal` now
refuses UniForm only below V3, and IcebergCompatV2 as before (engineered-wood #1276 makes delta-spark's V2 type check
itself now, at every commit; ours stays because it refuses before anything is written, a CTAS's data files included).
The property setter judges a change on the configuration it leaves (current + set - unset) and refuses only when the
table could hold its VARIANT before and cannot after; that lets UniForm be turned on over a V3 table that holds one,
and refuses V1 set under UniForm. Gates `verify_delta_iceberg_compat` §5 (102 -> 128 per engine) and
`verify_delta_uniform` §15 (new, generated; 1040 -> 1093 per engine). Found alongside, not related to UniForm:
known-limitations 1.47 (the codec engine cannot UPDATE a VARIANT column of an IcebergCompat V3 table).

## 1. What engineered-wood has

There are two unrelated things called Iceberg in engineered-wood (EW). Keep them apart:

| | where | what it does |
|---|---|---|
| **`EngineeredWood.Iceberg`** + **`.Iceberg.Table`** + **`.Iceberg.Rest`** | own projects (`.Table` and `.Rest` new since 2026-11-27) | Metadata, scan planning and commits (`EngineeredWood.Iceberg`); reading and writing data files (`.Table`); a REST catalog client (`.Rest`). No dependency on Delta. |
| **`IcebergCompat` (V1-V3)** | `EngineeredWood.DeltaLake.Table` | The Delta table feature. It only ENFORCES the constraints (column mapping, row tracking, partition values materialized in the data files). It writes **no** Iceberg metadata (the code says "UniForm, whose metadata this library does not maintain"). Unchanged between our pin and `32dabeff`. |

**State at `63a3ea26` (2026-12-03): phases 0, 1 (#954, reader) and 2 (#955, writer, append, REST) are CLOSED.**
Reading: scan planning with pruning by partition summaries, partition tuples and column metrics, a delete index by
sequence number, the snapshot's own schema; rows by field id with renames, promotion, `initial-default`s and name
mapping; v3 deletion vectors and v2 position and equality deletes applied. Writing: `IcebergDataFileWriter` (field ids,
metrics as Iceberg Java computes them, every transform, partition fan-out), fast append, overwrite and delete of whole
files by a filter, conflict validation, partition evolution, typed defaults, `UpgradeFormatVersion`. Catalogs:
file system (Hadoop layout), in-memory, REST (OAuth2, basic, none; not SigV4). Not there (as of 2026-11-27; row-level DELETE / UPDATE landed since, §0d): row-level DML (#956 open;
`RowDelta` takes delete files it does not produce), variant/geo writes, Puffin statistics, encryption. EW's README
still calls Iceberg experimental and "not a conformant writer", and parts of its `known-issues.md` contradict the code
(they still say delete files are not applied): trust the code, the closed issues and the interop tests (#1066).

What phase 0 delivered (merged 2026-11-25/26):

- Table metadata JSON for v1-v3 round-trips without loss, including fields it does not model. Format version 4
  and encrypted tables are refused (`UnsupportedTableFeatureException`).
- The manifest codec reads manifests of ANY writer (Spark, Iceberg Java, pyiceberg, iceberg-go), v1-v3, by
  field id, and writes the spec's manifest schema per format version (#586). Before it refused every manifest it
  had not written itself.
- Column bounds are decoded for scan pruning (UUID bounds deliberately not, because engines disagree on their
  order); commits write manifest-list partition summaries.
- `FileSystemCatalog` commits are optimistic and atomic (create-if-absent), where they used to overwrite
  `vN.metadata.json` unconditionally. Catalogs: in-memory and Hadoop-layout file system; no REST client yet.
- Snapshot expiry, refs, time travel.
- Checked in both directions against iceberg-go, plus a committed Spark 4.1 / Iceberg 1.12 corpus.

(As of 2026-11-27 transforms, delete matching, data files and REST were still missing; all four have since landed.)

## 2. EW's plan (`doc/iceberg-v3-plan.md`, status "proposal, 2026-11-25")

| phase | issue | content |
|---|---|---|
| 0 | #953 (#586) | safe and lossless metadata, oracles (**closed**) |
| 1 | #954 | a correct v1-v3 READER: transforms, delete matching by sequence number, DVs, defaults, schema per snapshot (**closed**) |
| 2 | #955 | v2 + v3 WRITER and append, REST catalog (**closed** 2026-12-02/03) |
| 3 | #956 | row-level DML: deletion vectors (v3), position deletes (v2), copy-on-write (DELETE / UPDATE landed as #1107, §0d; MERGE on a branch) |
| 4 | #957 | maintenance and breadth |
| 5 | #958 | niche v3 features |
| UniForm | #490 | after phase 2: an Iceberg snapshot generated from each Delta commit |

Decided there: data reading and writing go into a NEW package `EngineeredWood.Iceberg.Table`, beside the
metadata-only one; the writer produces v2 and v3 (per table); REST catalog is in scope.

Two facts in the plan matter for us:

- **A file-backed Delta deletion vector is byte-identical to an Iceberg v3 `deletion-vector-v1` blob** (same
  magic, same Roaring64 portable layout, same length + CRC framing); only the container differs. So UniForm
  needs no DV rewrite: an Iceberg entry can point at the Delta `.bin` (offset = the descriptor's offset,
  size = `sizeInBytes + 8`). Inline (Z85) DVs have no file and would need a Puffin file or an inline threshold
  of 0 on IcebergCompatV3 tables.
- Delta row tracking maps onto Iceberg row lineage; `IcebergCompat` already uses the reserved field ids.

## 3. What this would mean for fabricator (the options as seen on 2026-11-27; §0 decides)

Three different products, not one. Decide which one is wanted before building anything:

1. **An Iceberg catalog provider** (`ATTACH … (TYPE fabricator, PROVIDER 'iceberg')`), the analogue of the Delta
   provider on EW's table layer. Needs EW phase 1 for reads and phase 2 for writes; DML needs phase 3. On our
   side it would reuse the `ITableDefinition`/`ITable`/`ITransaction` model
   ([catalog-table-abstraction.md](catalog-table-abstraction.md)) and the host file system
   ([filesystem-bridge.md](filesystem-bridge.md)) as the Delta provider does.
2. **Delta tables readable as Iceberg (UniForm)**, as an option of the existing Delta provider. Needs EW #490,
   which comes after phase 2. No new provider, but every Delta commit of ours would also have to produce the
   Iceberg metadata, so it is a write-path change with a cost per commit.
3. **Nothing of ours: DuckDB's own `iceberg` extension.** It reads Iceberg and attaches REST catalogs; what it
   writes on DuckDB 2.0.1 is **not checked here**. A fabricator provider is only worth building for what that
   extension cannot do, and that list does not exist yet: measure the extension on 2.0.1 first (read, write,
   DML, catalogs, OneLake/`abfss://`, S3) before proposing option 1.

Points to establish before any of it (none measured):

- Which Iceberg tables users actually have: Fabric/OneLake (shortcuts, table format virtualization), Snowflake,
  S3 + REST catalogs (Polaris, Glue, Unity). This decides catalog support more than anything in EW.
- Whether the read path should go through EW (Arrow boundary, as the codec Delta read) or hand DuckDB a file
  list (duckdb-iceberg's shape, "form (b)" in [multifile-delta.md](multifile-delta.md)). The 2026-08-18
  measurement there found the native Parquet read about 3x faster than our Arrow boundary for the same scan.
- EW's projection by NESTED field id is a listed gap in Parquet (only top-level today); a reader needs it for
  schema evolution of nested columns.
- Deletes on the read path. Our file scan (`src/fabricator/fabricator_file_scan.cpp`, the duckdb-iceberg shape) takes
  deleted positions per file from the provider; it "knows nothing about Delta", so an EW Iceberg plan can feed it.
  v3 deletion vectors are byte-identical to Delta's and fit that path. v2 POSITION-DELETE files are parquet
  `(file_path, pos)`: instead of EW decoding them into a position list, duckdb/duckdb#29441 (`filter_query` in a
  file's open options, OPEN on `main` as of 2026-11-27) would let DuckDB read them itself, in parallel — its own
  example is exactly that query. Watch it; see [delta-read-path.md](delta-read-path.md) §The file scan / Limits.

## 4. When to look again

- EW #954 merged (phase 1 reader): a read-only spike becomes possible, ideally compared with DuckDB's
  `iceberg` extension on the same tables.
- EW #955 merged (writer, append, REST): writes and catalogs.
- EW #490 (UniForm): option 2 above.
- duckdb/duckdb#29441 merged (and the line on 2.1): the position-delete route above.
- Each EW bump: read `doc/known-issues.md` (its Iceberg section is where EW lists what is still wrong) and
  re-check the README's "Do not use it to write tables other engines will read" line.

## 5. The same EW range, for the next bump (taken 2026-12-03; the bump record in [ew-master-migration.md](ew-master-migration.md) supersedes this)

- No change in `EngineeredWood.DeltaLake*`.
- `DecimalNarrowing.CopyNarrowed` gained a fast path (Decimal128 to INT32/INT64, little-endian) that is ALSO on
  the normal writer path (`ColumnChunkWriter` → `ToInteger`), i.e. our codec writes of decimals with precision
  up to 18. Read and looks right (sign check, zero under NULL); it is a parquet-writer change, so it is a
  data-integrity question for the tiers at the bump.
- `BufferedParquetWriter` was reworked heavily; neither we nor EW's Delta code use it.
- `LocalTableFileSystem.ReadAllBytesAsync` retries Windows sharing/lock violations (errors 32/33) for about
  0.5 s (EW #960 measured about 1 read in 300 failing while eight writers race).
- Expressions: a `TimestampNanos` literal kind (additive).
