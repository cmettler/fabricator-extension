{#- A model's schema is the one it names (dbt's default would prefix it with the target schema: main_dbo). -#}
{% macro generate_schema_name(custom_schema_name, node) -%}
  {{ custom_schema_name if custom_schema_name else target.schema }}
{%- endmacro %}
