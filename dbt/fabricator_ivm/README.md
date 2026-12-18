# fabricator_ivm (experiment)

A dbt-duckdb materialization, `ivm`, that keeps a model incrementally with fabricator's `ivm_delta`
(design and measurements: [docs/ivm/09-table-function.md](../../docs/ivm/09-table-function.md) §11).
Needs a fabricator payload published with `publish-managed.ps1 -IncludeIvm` and `FABRICATOR_IVM=1`.

```yaml
# packages.yml
packages:
  - local: <path to>/dbt/fabricator_ivm
```

```sql
-- models/seg_region.sql: the view in dbsp-net's SQL, each source through ivm_ref / ivm_source
{{ config(materialized='ivm', database='lake', key='segment,region', state='s3://bucket/ivm/seg_region') }}
SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
FROM {{ fabricator_ivm.ivm_source('lake', 'orders') }} o
JOIN {{ fabricator_ivm.ivm_ref('customers') }} cu ON o.cust = cu.cust
GROUP BY cu.segment, o.region
```

- `key`: the view's columns that identify a row. `state`: a directory or URL for the run snapshots;
  `state_cache`: the local cache of a remote state.
- The committed run is kept with the target: Delta's application transaction for a Delta target of the fabricator
  provider, else a row of `<catalog>.<schema>.ivm_state`.
- `table_options`: a dict that becomes the target's `CREATE TABLE ... WITH (...)`.
- A SQL Server target gets `PRIMARY KEY (key)` (a key column cannot be NULL there).
- A model can read another ivm model when that one's target delivers its own changes: a Delta table with change
  data feed, or a SQL Server system-versioned table:

  ```sql
  {{ config(materialized='ivm', database='sql', schema='dbo', key='segment,region', state='...',
            table_options={'system_versioning': true, 'history_table_type': 'clustered columnstore'}) }}
  ```

  A model reading a SQL Server system-versioned table reads what was committed more than a second before its run
  (its cursor is sealed at min(now, oldest open transaction) - 1 s), so in one `dbt run` it can be one change behind
  the model before it; the next run reads that change.
- A target is created again when its column names or types differ from the view's (a type is compared as the
  target reads it back: a SQL Server target reads TIMESTAMP back as TIMESTAMP_NS, a Delta target HUGEINT as
  DECIMAL(38,0); docs/ivm/09 §11.10). A type change of a Delta target needs fabricator 0.2.23 or later
  (known-limitations 1.42).
- Names in the model's SQL are matched as DuckDB matches them: a source column or source in any spelling, quoted or
  not (`orderid`, `OrderId` and `"ORDERID"` all reach `"OrderId"`). The target's columns are spelled as DuckDB
  spells the view's: a name after AS as written, a column as its table spells it (docs/ivm/09 §11.11).
- `--full-refresh` starts from nothing; a Delta target and a system-versioned SQL Server target keep their table (its
  rows are replaced in one transaction), so a model reading it stays incremental.
- When no source moved since the last run (Delta or Iceberg sources without a new commit), the run writes nothing:
  it logs `computed N`, and the target gets no rows, no marker and, for a Delta target, no new version. A model with a
  SQL Server temporal source always makes a run (its cursor is a time).
- Two runs of one model at the same time (two dbt processes, one target, one state): exactly one commits. The other
  fails, and leaves nothing on the target. Its error depends on the target:
  - a row in `ivm_state`: "the committed run of ... moved while this run was computed"; on a SQL Server target also
    a primary-key violation (2627) when both runs insert the same new key (the loser read the target before the
    winner committed);
  - a Delta target: "delta transaction conflict" when both changed rows, "transaction version conflict" when neither
    did.

  Run it again; it goes on from the winner. Each run logs `ivm <target>: computed <op> run <n> base <m> ...` before
  its transaction, so a failed run still says which committed run it was computed from.
- A source that is a SQL Server system-versioned table starts from nothing when its history table was altered since
  the last run: switching SYSTEM_VERSIONING off and on again leaves what changed in between out of the history. A
  column change or an index REBUILD of the history table counts too; REORGANIZE and statistics do not.
