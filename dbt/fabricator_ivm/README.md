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
- `--full-refresh` starts from nothing; a Delta target and a system-versioned SQL Server target keep their table (its
  rows are replaced in one transaction), so a model reading it stays incremental.
