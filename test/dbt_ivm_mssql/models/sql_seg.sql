-- the first model: a SQL Server target that is itself system-versioned, so the next model can read its changes
{{ config(materialized='ivm', database='sql', schema='dbo', key='segment,region',
          state=env_var('IVM_DBT_WORK') ~ '/state/sql_seg',
          table_options={'system_versioning': true, 'history_table_type': 'clustered columnstore'}) }}
SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
FROM {{ fabricator_ivm.ivm_source('sql', 'orders') }} o JOIN {{ fabricator_ivm.ivm_source('sql', 'customers') }} cu ON o.cust = cu.cust
GROUP BY cu.segment, o.region
