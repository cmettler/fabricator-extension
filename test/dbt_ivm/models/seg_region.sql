-- the first model: a Delta target with change data feed, so the next model can read its changes
-- IVM_DBT_BARRIER_MS (the driver's two-runs-at-once section only): an in-transaction pre-hook that holds the run
-- after ivm_delta and before its transaction, so two runs started together compute from the same committed run
{{ config(materialized='ivm', database='lake', key='segment,region',
          pre_hook=(["select count(*) from fabricator_wait(1, " ~ env_var('IVM_DBT_BARRIER_MS') ~ ")"]
                    if env_var('IVM_DBT_BARRIER_MS', '') else []),
          state=env_var('IVM_DBT_WORK') ~ '/state/seg_region') }}
SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
FROM {{ fabricator_ivm.ivm_source('lake', 'orders') }} o JOIN {{ fabricator_ivm.ivm_source('lake', 'customers') }} cu ON o.cust = cu.cust
GROUP BY cu.segment, o.region
