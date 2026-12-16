-- the second model reads the first one's changes; its target is a DuckDB table (marker: main.ivm_state)
{{ config(materialized='ivm', key='segment', state=env_var('IVM_DBT_STATE_TOTALS')) }}
SELECT segment, SUM(n) AS n, SUM(total) AS total
{%- if var('totals_v2', false) %}, COUNT(*) AS regions{% endif %}
FROM {{ fabricator_ivm.ivm_ref('seg_region') }}
GROUP BY segment
