-- names as DuckDB reads them (docs/ivm/09-table-function.md §11.11; driver steps 10-12 only): a temporal source with
-- mixed-case columns and one with a space, reached in other spellings, quoted and not; a SQL Server target, whose
-- primary key is the key as the config spells it
{{ config(enabled=var('case_names', false), materialized='ivm', database='sql', schema='dbo', key='kunden name',
          state=env_var('IVM_DBT_WORK') ~ '/state/case_names') }}
SELECT k."kunden name", SUM(Umsatz) AS "Total", COUNT(*) AS N, MAX(KUNDENID) AS Last_Id
FROM {{ fabricator_ivm.ivm_source('sql', 'Kunden') }} k WHERE "REGION" <> 'say "EU"'
GROUP BY k."Kunden Name"
