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
- A model can read another ivm model when that one's target is a Delta table with change data feed.
- `--full-refresh` starts from nothing; a Delta target keeps its table (its rows are replaced in one commit).
