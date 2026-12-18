-- the same view as case_names with a Delta target (driver steps 18-20 only)
{{ config(enabled=var('case_names', false), materialized='ivm', database='lake', key='kunden name',
          state=env_var('IVM_DBT_WORK') ~ '/state/case_names_lake') }}
SELECT k."kunden name", SUM(Umsatz) AS "Total", COUNT(*) AS N, MAX(KUNDENID) AS Last_Id
FROM {{ fabricator_ivm.ivm_source('lake', 'Kunden') }} k WHERE "REGION" <> 'say "EU"'
GROUP BY k."Kunden Name"
