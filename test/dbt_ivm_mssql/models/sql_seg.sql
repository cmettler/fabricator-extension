-- the first model: a SQL Server target that is itself system-versioned, so the next model can read its changes
-- IVM_DBT_BARRIER_MS (the driver's two-runs-at-once section only): an in-transaction pre-hook that holds the run
-- after ivm_delta and before its transaction, so two runs started together compute from the same committed run
{{ config(materialized='ivm', database='sql', schema='dbo', key='segment,region',
          state=env_var('IVM_DBT_WORK') ~ '/state/sql_seg',
          pre_hook=(["select count(*) from fabricator_wait(1, " ~ env_var('IVM_DBT_BARRIER_MS') ~ ")"]
                    if env_var('IVM_DBT_BARRIER_MS', '') else []),
          table_options={'system_versioning': true, 'history_table_type': 'clustered columnstore'}) }}
SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
FROM {{ fabricator_ivm.ivm_source('sql', 'orders') }} o JOIN {{ fabricator_ivm.ivm_source('sql', 'customers') }} cu ON o.cust = cu.cust
GROUP BY cu.segment, o.region
