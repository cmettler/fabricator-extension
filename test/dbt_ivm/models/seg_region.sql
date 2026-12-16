-- the first model: a Delta target with change data feed, so the next model can read its changes
{{ config(materialized='ivm', database='lake', key='segment,region',
          state=env_var('IVM_DBT_WORK') ~ '/state/seg_region') }}
SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
FROM {{ fabricator_ivm.ivm_source('lake', 'orders') }} o JOIN {{ fabricator_ivm.ivm_source('lake', 'customers') }} cu ON o.cust = cu.cust
GROUP BY cu.segment, o.region
