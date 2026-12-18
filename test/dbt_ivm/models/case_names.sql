-- names as DuckDB reads them (docs/ivm/09-table-function.md §11.11; driver steps 18-20 only): a source with mixed-case
-- columns and one with a space, reached in other spellings, quoted and not; a DuckDB target
{{ config(enabled=var('case_names', false), materialized='ivm', key='Kunden Name',
          state=env_var('IVM_DBT_WORK') ~ '/state/case_names') }}
SELECT k."kunden name", SUM(Umsatz) AS "Total", COUNT(*) AS N, MAX(KUNDENID) AS Last_Id
FROM {{ fabricator_ivm.ivm_source('lake', 'Kunden') }} k WHERE "REGION" <> 'say "EU"'
GROUP BY k."Kunden Name"
