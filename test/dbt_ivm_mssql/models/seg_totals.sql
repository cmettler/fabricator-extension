-- the second model reads the first one's changes through its history; its target is a DuckDB table
{{ config(materialized='ivm', key='segment', state=env_var('IVM_DBT_WORK') ~ '/state/seg_totals') }}
SELECT segment, SUM(n) AS n, SUM(total) AS total
FROM {{ fabricator_ivm.ivm_ref('sql_seg') }}
GROUP BY segment
