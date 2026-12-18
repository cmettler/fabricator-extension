{#-
  fabricator_ivm: a dbt-duckdb materialization that keeps a model incrementally with fabricator's ivm_delta
  (docs/ivm/09-table-function.md §11). EXPERIMENT: needs a fabricator payload published with -IncludeIvm.

  The model body is a SELECT in dbsp-net's SQL. Each source is written with fabricator_ivm.ivm_ref / .ivm_source
  (package macros need the package prefix), which register the
  dependency with dbt and give the source a plain alias:

    {{ config(materialized='ivm', key='segment,region', state='s3://bucket/ivm/sales') }}
    SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total
    FROM {{ fabricator_ivm.ivm_source('lake', 'orders') }} o JOIN {{ fabricator_ivm.ivm_ref('customers') }} cu ON o.cust = cu.cust
    GROUP BY cu.segment, o.region

  config: key (required: the view's columns that identify a row), state (required: a directory or URL for the view's
  run snapshots), state_cache (optional, for a remote state), table_options (optional: a dict that becomes the
  target's CREATE TABLE ... WITH (...), e.g. {'system_versioning': true, 'history_table_type': 'clustered columnstore'}
  for a SQL Server target another ivm model reads).

  A SQL Server target gets PRIMARY KEY (key): SQL Server updates and deletes rows by a key, and a key column of a text
  type then gets a bounded length. A key column cannot hold NULL there.

  A run: ivm_delta into a temporary table, outside any transaction (it reads committed state and writes a snapshot);
  then, in ONE transaction, the target's rows (replace on 'R', merge per key) and the committed run id (the marker):
  a Delta target of the fabricator provider keeps it as Delta's own application transaction, any other target as a
  row of <catalog>.<schema>.ivm_state. When no source moved since the committed run ('N': Delta or Iceberg sources
  without a new commit), the run writes nothing: no rows, no marker, so a Delta target gets no empty version. A model whose target is the source of another ivm model must deliver changes
  itself: a Delta target with change data feed (or a temporal / CDC SQL Server table).
-#}

{% macro ivm_ref(model_name, alias=none) -%}
  {{- fabricator_ivm.ivm_mark(ref(model_name), alias) -}}
{%- endmacro %}

{% macro ivm_source(source_name, table_name, alias=none) -%}
  {{- fabricator_ivm.ivm_mark(source(source_name, table_name), alias) -}}
{%- endmacro %}

{#- A source in the compiled SQL: a comment that names the relation, then the alias dbsp-net sees. -#}
{% macro ivm_mark(relation, alias) -%}
  {%- set name = alias if alias else relation.identifier -%}
  {%- if not modules.re.fullmatch('[A-Za-z_][A-Za-z0-9_]*', name) -%}
    {{ exceptions.raise_compiler_error("ivm: the alias '" ~ name ~ "' of " ~ relation ~ " is not a plain identifier; pass alias := '...'") }}
  {%- endif -%}
  /*ivm:{{ name }}={{ relation }}*/{{ name }}
{%- endmacro %}

{% macro ivm_quote(text) -%}
  '{{ text | string | replace("'", "''") }}'
{%- endmacro %}

{% materialization ivm, adapter='duckdb' %}
  {%- set key = config.require('key') -%}
  {%- set state = config.require('state') -%}
  {%- set state_cache = config.get('state_cache') -%}
  {%- set table_options = config.get('table_options', {}) -%}
  {%- set target_relation = this.incorporate(type='table') -%}
  {%- set target_name = this.database ~ '.' ~ this.schema ~ '.' ~ this.identifier -%}
  {%- set temp_name = 'ivm_delta__' ~ this.identifier -%}

  {#- The sources: the marks ivm_ref / ivm_source left in the compiled SQL. -#}
  {%- set mark = '/\\*ivm:([A-Za-z_][A-Za-z0-9_]*)=(.+?)\\*/' -%}
  {%- set sources = {} -%}
  {%- for found in modules.re.findall(mark, sql) -%}
    {%- if found[0] in sources and sources[found[0]] != found[1] -%}
      {{ exceptions.raise_compiler_error("ivm: the alias '" ~ found[0] ~ "' names two relations (" ~ sources[found[0]] ~ ", " ~ found[1] ~ "); pass alias := '...'") }}
    {%- endif -%}
    {%- do sources.update({found[0]: found[1]}) -%}
  {%- endfor -%}
  {%- if sources | length == 0 -%}
    {{ exceptions.raise_compiler_error("ivm: the model names no source; write them as fabricator_ivm.ivm_ref('model') or fabricator_ivm.ivm_source('source', 'table') in double braces") }}
  {%- endif -%}
  {%- set view_sql = modules.re.sub(mark, '', sql) | trim -%}

  {%- set args -%}
    {{ fabricator_ivm.ivm_quote(view_sql) }},
    sources := { {%- for alias, relation in sources.items() -%} '{{ alias }}': {{ fabricator_ivm.ivm_quote(relation) }}{{ ", " if not loop.last }}{%- endfor -%} },
    key := {{ fabricator_ivm.ivm_quote(key) }}, state := {{ fabricator_ivm.ivm_quote(state) }}
    {%- if state_cache %}, state_cache := {{ fabricator_ivm.ivm_quote(state_cache) }}{% endif %}
  {%- endset -%}

  {{ run_hooks(pre_hooks, inside_transaction=False) }}

  {#- Where the committed run is kept. -#}
  {%- set is_delta = (run_query("select count(*) from duckdb_functions() where database_name = " ~ fabricator_ivm.ivm_quote(this.database)
        ~ " and schema_name = 'delta' and function_name = 'get_transaction_version'").columns[0].values()[0]) > 0 -%}
  {%- set marker_table = this.database ~ '.' ~ this.schema ~ '.ivm_state' -%}
  {#- A SQL Server catalog of fabricator: every one has the cdc.* functions. -#}
  {%- set is_sqlserver = (run_query("select count(*) from duckdb_functions() where database_name = " ~ fabricator_ivm.ivm_quote(this.database)
        ~ " and schema_name = 'cdc' and function_name = 'changes'").columns[0].values()[0]) > 0 -%}
  {#- A target that delivers its own changes (a SQL Server system-versioned table) is kept on a full refresh, like a
      Delta target: created again it would be a new table, and a model reading it would have to start from nothing. -#}
  {%- set keeps_changes = is_delta or (is_sqlserver and (table_options.get('system_versioning') | string | lower) in ['true', 'on', '1', 'yes']) -%}

  {#- The view's columns: DESCRIBE binds ivm_delta and does not run it. -#}
  {%- set described = run_query("describe select * from ivm_delta(" ~ args ~ ", committed_run := NULL)") -%}
  {%- set columns = [] -%}
  {%- for row in described.rows -%}
    {%- if not row[0].startswith('_ivm_') -%}{%- do columns.append({'name': row[0], 'type': row[1]}) -%}{%- endif -%}
  {%- endfor -%}
  {%- set key_names = key.split(',') | map('trim') | map('lower') | list -%}

  {#- Start from nothing (committed_run := NULL) for a new target, a target whose columns are not the view's, and a
      full refresh; otherwise ivm_delta reads the committed run from the marker (target :=). The target is created
      (again) only when it is new or its columns changed, and on a full refresh of a non-Delta target: a Delta target
      keeps its table and gets its rows replaced in one commit, because creating it again starts a new log, and a
      model reading its change data feed would then have to start from nothing too. -#}
  {#- ⚠ Nothing before the merge may open a transaction: adapter.get_columns_in_relation issues its query with
      auto_begin, and a CREATE OR REPLACE of a Delta table inside that transaction is immediate, makes a later DML in
      the same transaction fail on the table it read before ("Delta log is incomplete"), and its ROLLBACK then DROPS
      the table (MEASURED, docs/ivm/09 §11.3). So the target's columns are read with run_query (no BEGIN). -#}
  {%- set existing = adapter.get_relation(database=this.database, schema=this.schema, identifier=this.identifier) -%}
  {%- set columns_changed = false -%}
  {%- if existing is not none -%}
    {%- set existing_described = run_query("describe " ~ target_relation) -%}
    {%- set existing_columns = existing_described.columns[0].values() | map('lower') | list -%}
    {%- set columns_changed = existing_columns != (columns | map(attribute='name') | map('lower') | list) -%}
    {#- Same names, other types (a source column widened, a cast in the SQL): created again too, or the rows of the
        reset would be cast into the old types. A target does not always read back the type it was created with, so
        each view type is first turned into the type it reads back as on this kind of target (MEASURED on fabricator
        0.2.22, docs/ivm/09 §11.10). A DuckDB table reads back what it was given. Other catalogs (DuckLake, plugin
        providers, ...) are not compared: their read-back is not measured, and a wrong guess would make every run
        start from nothing. A type missing from these lists that reads back differently has the same effect: the
        log then says 'computed R' on every run; add the type here. -#}
    {%- set db_type = run_query("select type from duckdb_databases() where database_name = " ~ fabricator_ivm.ivm_quote(this.database)).columns[0].values()[0] -%}
    {%- set kind = 'delta' if is_delta else ('sqlserver' if is_sqlserver else ('duckdb' if db_type == 'duckdb' else none)) -%}
    {%- if kind is not none and not columns_changed -%}
      {%- set wanted = [] -%}
      {%- for c in columns -%}
        {%- set ty = c.type | upper -%}
        {%- if kind == 'delta' -%}
          {#- word by word, inside nested types too (Jinja: a set inside an inner loop would not survive it) -#}
          {%- set ty = modules.re.sub('\\bHUGEINT\\b', 'DECIMAL(38,0)', ty) -%}
          {%- set ty = modules.re.sub('\\bUUID\\b', 'VARCHAR', ty) -%}
          {%- set ty = modules.re.sub('\\bJSON\\b', 'VARCHAR', ty) -%}
          {%- set ty = modules.re.sub('\\bTIMESTAMP_MS\\b', 'TIMESTAMP', ty) -%}
          {%- set ty = modules.re.sub('\\bBIT\\b', 'BLOB', ty) -%}
        {%- elif kind == 'sqlserver' -%}
          {%- if '[' in ty or ty.startswith('STRUCT') or ty.startswith('MAP') or ty.startswith('UNION') -%}
            {%- set ty = 'VARCHAR' -%}
          {%- else -%}
            {%- set ty = {'TINYINT': 'SMALLINT', 'HUGEINT': 'DECIMAL(38,0)', 'USMALLINT': 'INTEGER', 'UINTEGER': 'BIGINT',
                          'UBIGINT': 'DECIMAL(20,0)', 'TIME': 'TIME_NS', 'TIMESTAMP': 'TIMESTAMP_NS', 'TIMESTAMP_MS': 'TIMESTAMP_NS',
                          'INTERVAL': 'VARCHAR', 'UUID': 'VARCHAR', 'JSON': 'VARCHAR', 'BIT': 'BLOB'}.get(ty, ty) -%}
          {%- endif -%}
        {%- endif -%}
        {%- do wanted.append(ty) -%}
      {%- endfor -%}
      {%- set existing_types = existing_described.columns[1].values() | map('upper') | list -%}
      {%- if existing_types != wanted -%}
        {{ log("ivm " ~ target_name ~ ": column types changed " ~ existing_types ~ " -> " ~ wanted ~ ", created again", info=True) }}
        {%- set columns_changed = true -%}
      {%- endif -%}
    {%- endif -%}
  {%- endif -%}
  {%- set recreate = existing is none or columns_changed or (should_full_refresh() and not keeps_changes) -%}
  {%- set reset = recreate or should_full_refresh() -%}
  {%- if recreate -%}
    {% call statement('ivm_create', auto_begin=False) -%}
      create or replace table {{ target_relation }} (
        {%- for c in columns %}{{ adapter.quote(c.name) }} {{ c.type }}{{ ", " if not loop.last }}{% endfor -%}
        {%- if is_sqlserver %}, primary key ({% for k in key_names %}{{ adapter.quote(k) }}{{ ", " if not loop.last }}{% endfor %}){% endif -%}
      )
      {%- if table_options %} with (
        {%- for k, v in table_options.items() %}{{ k }} = {{ fabricator_ivm.ivm_quote(v | string | lower) if v is boolean else (v if v is number else fabricator_ivm.ivm_quote(v)) }}{{ ", " if not loop.last }}{% endfor -%}
      ){%- endif %}
    {%- endcall %}
  {%- endif -%}
  {%- if not is_delta -%}
    {% call statement('ivm_marker_table', auto_begin=False) -%}
      create table if not exists {{ marker_table }} (target varchar primary key, run bigint not null)
    {%- endcall %}
  {%- endif -%}
  {%- set recorded = none -%}
  {%- if reset and is_delta -%}
    {#- a full refresh of an existing Delta target keeps its log, and with it the recorded run -#}
    {%- set recorded = run_query("select version from " ~ adapter.quote(this.database) ~ ".delta.get_transaction_version("
          ~ fabricator_ivm.ivm_quote(this.schema ~ '.' ~ this.identifier) ~ ", 'fabricator.ivm')").columns[0].values()[0] -%}
  {%- endif -%}

  {#- The change, materialized first: DuckDB may bind a table function again when it copies a plan, and this one
      writes a snapshot, so it must not sit inside the MERGE. Outside a transaction: the temporary catalog is a
      catalog of its own, and one transaction writes one. -#}
  {% call statement('ivm_delta', auto_begin=False) -%}
    create or replace temp table {{ temp_name }} as select * from ivm_delta({{ args }},
      {%- if reset %} committed_run := NULL{% else %} target := {{ fabricator_ivm.ivm_quote(target_name) }}{% endif %})
  {%- endcall %}
  {%- set info = run_query("select _ivm_op, _ivm_run, _ivm_base, _ivm_cursor, (select count(*) from " ~ temp_name
        ~ " where _ivm_op in ('U', 'D')) from " ~ temp_name ~ " where _ivm_op in ('C', 'R', 'N')").rows[0] -%}
  {%- set op, run, base, cursor, changed = info[0], info[1], info[2], info[3], info[4] -%}
  {%- set expected = recorded if reset else base -%}
  {#- Before the transaction: a run that then loses to another run of the same model (its compare-and-set fails)
      still says which committed run it was computed from. -#}
  {{ log("ivm " ~ target_name ~ ": computed " ~ op ~ " run " ~ run ~ " base " ~ base ~ " changed " ~ changed, info=True) }}

  {{ run_hooks(pre_hooks, inside_transaction=True) }}

  {#- 'N': no source moved, the committed run stands; only the hooks run. -#}
  {%- if op != 'N' -%}
  {%- if op == 'R' -%}
    {% call statement('ivm_replace') -%}
      delete from {{ target_relation }}
    {%- endcall %}
  {%- endif -%}
  {% call statement('main') -%}
    merge into {{ target_relation }} t using (select * from {{ temp_name }} where _ivm_op in ('U', 'D')) s
      on {% for k in key_names %}t.{{ adapter.quote(k) }} is not distinct from s.{{ adapter.quote(k) }}{{ " and " if not loop.last }}{% endfor %}
      when matched and s._ivm_op = 'D' then delete
      {%- set others = columns | rejectattr('name', 'in', key_names) | list -%}
      {%- if others | length > 0 %}
      when matched then update set {% for c in others %}{{ adapter.quote(c.name) }} = s.{{ adapter.quote(c.name) }}{{ ", " if not loop.last }}{% endfor %}
      {%- endif %}
      when not matched and s._ivm_op = 'U' then insert ({% for c in columns %}{{ adapter.quote(c.name) }}{{ ", " if not loop.last }}{% endfor %})
        values ({% for c in columns %}s.{{ adapter.quote(c.name) }}{{ ", " if not loop.last }}{% endfor %})
  {%- endcall %}
  {%- if is_delta -%}
    {#- compared at COMMIT: another run that committed in between makes this transaction fail -#}
    {% call statement('ivm_marker') -%}
      select * from {{ adapter.quote(this.database) }}.delta.set_transaction_version(
        {{ fabricator_ivm.ivm_quote(this.schema ~ '.' ~ this.identifier) }}, 'fabricator.ivm', {{ run }},
        expected := {{ expected if expected is not none else 'NULL' }})
    {%- endcall %}
  {%- else -%}
    {% call statement('ivm_marker') -%}
      {%- if reset %}
      delete from {{ marker_table }} where target = {{ fabricator_ivm.ivm_quote(target_name) }};
      insert into {{ marker_table }} values ({{ fabricator_ivm.ivm_quote(target_name) }}, {{ run }});
      {%- elif base is none %}
      insert into {{ marker_table }} values ({{ fabricator_ivm.ivm_quote(target_name) }}, {{ run }});
      {%- else %}
      update {{ marker_table }} set run = {{ run }} where target = {{ fabricator_ivm.ivm_quote(target_name) }} and run = {{ base }};
      {%- endif %}
      select case when (select run from {{ marker_table }} where target = {{ fabricator_ivm.ivm_quote(target_name) }}) is distinct from {{ run }}
        then error('ivm: the committed run of {{ target_name }} moved while this run was computed') end;
    {%- endcall %}
  {%- endif -%}
  {%- else -%}
    {#- dbt wants a 'main' statement for every model; this one reads nothing and writes nothing -#}
    {% call statement('main') -%}
      select 'no source moved since run {{ run }}' as ivm
    {%- endcall %}
  {%- endif -%}

  {{ run_hooks(post_hooks, inside_transaction=True) }}
  {{ adapter.commit() }}

  {% call statement('ivm_drop', auto_begin=False) -%}
    drop table if exists {{ temp_name }}
  {%- endcall %}

  {{ log("ivm " ~ target_name ~ ": " ~ op ~ " run " ~ run ~ " base " ~ base ~ " changed " ~ changed ~ " cursor " ~ cursor, info=True) }}

  {{ run_hooks(post_hooks, inside_transaction=False) }}

  {{ return({'relations': [target_relation]}) }}
{% endmaterialization %}
