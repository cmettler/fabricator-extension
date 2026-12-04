// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

//===----------------------------------------------------------------------===//
//                         fabricator — catalog metadata helpers
//===----------------------------------------------------------------------===//

#pragma once

// arrow_ingest pulls DuckDB's Arrow C headers first; keep it ahead of abi.h.
#include "fabricator/arrow_ingest.hpp"

#include "fabricator/abi.h"
#include "duckdb/main/client_context.hpp"

#include <unordered_map>

namespace duckdb {

//! A discovered table (or view) — any provider, via catalog_tables.
struct FabricatorTableInfo {
	//! The FULL schema path, outermost first — `["a","b"]` is schema `b` nested inside `a`. Depth 1 for
	//! every provider that does not declare `supports_nested_schemas`.
	vector<string> schema_path;
	//! The LEAF schema name, i.e. `schema_path.back()` (empty for an empty path) — for messages only. Table
	//! registration walks the path.
	string schema_name;
	string table_name;
	string table_type; // "BASE TABLE" | "VIEW"
};

//! Reads every row of an Arrow stream whose columns are all UTF-8 strings.
//! Consumes and releases the stream. Returns rows[r][c].
vector<vector<string>> ReadStringTable(ArrowArrayStream &stream, idx_t expected_cols);

//! Discovers the attached catalog's schemas (catalog_schemas) as PATHS, outermost element first. A
//! provider that does not nest emits one single-element path per schema, which is what every provider
//! does until it declares `supports_nested_schemas`.
vector<vector<string>> DiscoverSchemaPaths(FabricatorHandle handle);

//! The host-consumed capability flags for an open catalog (ABI v71, `get_capabilities`) — the typed
//! replacement for grepping the diagnostic catalog_server_info (property, value) stream. An
//! absent key in the provider's JSON means false, so every flag defaults to the safe direction.
struct FabricatorCapabilities {
	//! The database collation sorts strings by byte value (_BIN/_BIN2), matching DuckDB, so string-keyed
	//! ORDER BY+LIMIT can be pushed down safely. SQL Server only today.
	bool string_order_pushable = false;
	//! The provider applies pushed filters EXACTLY (never a superset) => the host may set
	//! `filter_pushdown = true` on the scan (so DuckDB delivers runtime dynamic/join filters and stops
	//! re-applying the pushed ones). Currently true only for the Delta catalog in Exact pushdown mode.
	bool exact_filter_pushdown = false;
	//! The provider can answer table_file_plan (ABI v101): the host may read the table's files itself.
	bool file_scan = false;
	//! The provider renders pushed filters as a SUPERSET (never drops a matching row); the host re-applies them.
	bool superset_filter_pushdown = false;
	//! The provider reads `lookup` nodes in a scan's filter tree: it asks a hash join's runtime filter itself, per
	//! batch, through the join_filter_lookup host service (ABI v103). The Delta codec engine.
	bool join_filter_lookup = false;
	//! The provider can RENDER an arbitrary NULL placement for a pushed ORDER BY key, so the host may hand
	//! it the resolved `nulls_first` per key instead of checking the key against a fixed server convention.
	//! False (the default) means the provider has ONE built-in convention — T-SQL has no NULLS FIRST/LAST,
	//! and SQL Server orders NULLs first for ASC / last for DESC — so `NullOrderCompatible` must gate the
	//! push. True for the Delta reader, whose ORDER BY is executed BY DuckDB, which spells both.
	bool null_order_expressible = false;

	//! The provider's schema names are PATHS, so `a.b` may denote a schema nested inside `a` rather than a
	//! literal schema called "a.b" (DuckDB 2.0 nested schemas; `Catalog::SupportsNestedSchemas`).
	//! \warning FALSE IS THE ONLY SAFE DEFAULT and it is what every provider reports today. A provider
	//! whose namespace is genuinely two-part must leave it off: SQL Server has schema.table and nothing
	//! deeper, and Fabric's Tables/ area is defined as exactly two levels. Turning it on there would make
	//! DuckDB offer a syntax that resolves to nothing.
	//! \warning Reads AND writes nest since ABI v92: the catalog_* streams carry a real path (v90),
	//! table_open takes one (v91), and the eight write crossings take one too (v92). ALTER rides the table
	//! session and gets its path on the MANAGED side, through `ITable.SchemaPath`. See
	//! docs/nested-schemas.md.
	bool supports_nested_schemas = false;
	//! The scan's schema-only describe has no side effect, so a table entry may reuse its FIRST describe for
	//! later binds (FabricatorTableEntry). \warning Must stay FALSE for a provider whose describe does work
	//! that a real scan depends on — the Delta catalog's seeds the statement's snapshot pin.
	bool bind_schema_cacheable = false;
	//! The provider's table_open / table_schema / table_info may run on several threads at once for different tables
	//! of one transaction, so a catalog enumeration opens its uncached tables in parallel (FabricatorSchemaEntry::Scan).
	bool parallel_table_open = false;
	//! DELETE / UPDATE / MERGE … RETURNING: the provider returns the rows a rowid DML changed (ABI v98).
	bool dml_returning = false;
	//! The provider's write paths may run concurrently inside one transaction for one table, so the actions of a MERGE
	//! (an INSERT beside an UPDATE or DELETE) run as concurrent pipelines instead of one after the other — which
	//! otherwise buffers every row of all but the first action before any is written.
	bool concurrent_merge_actions = false;
	//! The provider commits a MERGE INTO's actions as ONE change when the host marks the statement's transaction
	//! buffered, so the host marks it for every MERGE INTO with two or more writing actions and no RETURNING (not only
	//! where a virtual rowid needs it). ewiceberg reports it: the actions become one engineered-wood MergeAsync.
	bool merge_single_commit = false;
	//! The provider partitions by transforms (Iceberg: bucket, truncate, year/month/day/hour, identity, void), so the
	//! host hands it a native PARTITIONED BY as TERMS rather than refusing anything but a plain column: CREATE TABLE
	//! [AS] puts them in the options JSON as `partitioned_by` (and no partition_columns), SET PARTITIONED BY as the
	//! `columns` of the alter doc. A term is a column as a double-quoted identifier, or name(args) with each argument
	//! an integer or a quoted column (fabricator_partition_util.hpp, PartitionTermText). ewiceberg reports it.
	bool partition_transforms = false;
	//! The provider stores every column DEFAULT it is given, and stores constants only, so a CREATE TABLE DEFAULT that
	//! is not a constant is REFUSED by the host rather than left out of the defaults arg (the general rule, which
	//! leaves a server to apply its own). ewiceberg reports it (an Iceberg default is a single value).
	bool strict_defaults = false;
	//! The provider reads files through a filesystem DuckDB 2.0's ExternalFileCache does not treat as remote
	//! (it caches only its own fixed prefix list), so the host turns on the GLOBAL `cache_local_files` and raises
	//! the cache's block size for such files to the remote one at ATTACH, each unless the user set it
	//! (EnableLocalFileCache). Delta on OneLake (onelake://) reports it.
	bool cache_local_files = false;
	//! A discovery filter left schemas out, and the provider answers catalog_schema_exists (ABI v100) for a
	//! schema a statement names: a filter bounds enumeration, never access by name.
	bool schema_by_name = false;

	//! The provider runs a whole SELECT pushed by DuckDB's remote optimizer (src/catalog/fabricator_remote_select.cpp).
	//! Opt-in: SQL Server reports it only with the `remote_pushdown` ATTACH option.
	bool remote_select = false;
	//! The provider translates a DuckDB function that has no Substrait declaration by its DuckDB name (the target
	//! speaks DuckDB: the adbc provider's `dialect 'duckdb'`), so the producer runs non-strict and declares such a
	//! function by that name instead of refusing the plan. Never for a provider whose dialect is not DuckDB's.
	bool substrait_native_functions = false;
	//! The provider writes into a DuckDB server and wants the rows and table definitions of INSERT / CTAS / COPY /
	//! CREATE TABLE in DuckDB's LOSSLESS Arrow forms (BoundaryClientProperties(context, true)): the standard forms
	//! turn HUGEINT into decimal(38,0), UUID into a string, TIME_TZ into a time — a different column type there.
	bool lossless_arrow_boundary = false;

	//! The schema an unqualified name resolves to (FabricatorCatalog::GetDefaultSchema). Empty = the provider
	//! names none and DuckDB's `main` stands (Delta, DAX). SQL Server reports the login's SCHEMA_NAME().
	//! The one non-boolean key in the doc.
	string default_schema;
	//! Where the subtree pushdown stops (ATTACH option `pushdown_boundary`): empty or "none", or "cte" — a CTE that
	//! reads the catalog alone goes to the server as its own query, the statement around it runs in DuckDB.
	string pushdown_boundary;
};

//! Reads the catalog's capability doc (one flat JSON object, booleans plus `default_schema`). Called once at ATTACH
//! (LoadCatalog). Throws on a failed crossing — the caller keeps the old best-effort behaviour by
//! catching and leaving every capability off.
FabricatorCapabilities FetchCapabilities(FabricatorHandle handle);
//! What predicate DML a table supports (ABI v94 `table_dml_info`, parsed with yyjson).
struct FabricatorDmlCapabilities {
	bool delete_where = false;
	bool update_where = false;
	//! The shortcut only in an autocommit statement; an explicit transaction keeps the rowid path. A provider
	//! whose predicate statement cannot see the transaction's own pending writes declares it (Delta).
	bool delete_where_autocommit_only = false;
	//! When set, a predicate DELETE may reference ONLY these columns (Delta: its partition columns, whose
	//! files are removed whole without being read); any other column keeps the rowid path. Unset = any.
	bool restrict_delete_columns = false;
	case_insensitive_set_t delete_where_columns;
	//! VARCHAR compares exactly as DuckDB does (byte order, no collation, no trailing-space rule), so a string
	//! comparison may join the exact allow-list. SQL Server leaves this off.
	bool exact_strings = false;
};
//! Absent key / malformed doc / an older bridge all read as false — the rowid path, which is safe.
FabricatorDmlCapabilities FetchDmlCapabilities(FabricatorHandle table);

//! A discovery stream whose FIRST column is a `LIST<VARCHAR>` SCHEMA PATH (outermost element first) and
//! whose remaining columns are UTF-8.
struct PathTable {
	//! One path per row. An EMPTY path means the row carried a NULL schema — distinct from a path of one
	//! empty name, which is a schema whose name is the empty string.
	vector<vector<string>> paths;
	//! Columns 1.. of the stream, each indexed by row (so `columns[0]` is the stream's SECOND column).
	vector<vector<string>> columns;
};

//! Reads a path-leading discovery stream. A SIBLING of `ReadStringTable` rather than a widening of it:
//! that one's contract is "all UTF-8 columns" and eight call sites rely on it.
PathTable ReadPathTable(ArrowArrayStream &stream, idx_t expected_cols);

//! Discovers user tables + views across all schemas.
vector<FabricatorTableInfo> DiscoverTables(FabricatorHandle handle);

//! A discovered routine (function or procedure) — any provider, via catalog_functions.
struct FabricatorFunctionInfo {
	//! The schema to register into, outermost first (v97). Resolved with FindSchemaPathLocked, never by leaf.
	vector<string> schema_path;
	string name;
	string kind; // "scalar" | "table" | "proc" | "other"
};

//! Discovers user functions/procedures across all schemas (kind per FabricatorFunctionInfo).
vector<FabricatorFunctionInfo> DiscoverFunctions(FabricatorHandle handle);

//! A provider-declared CATALOG-BOUND DuckDB macro: one complete CREATE MACRO statement to bind into the
//! schema at `schema_path` of the attached catalog. The host parses `create_sql` with DuckDB's OWN parser (so
//! the full macro grammar works) and OVERWRITES the parsed catalog/schema with this catalog's alias + that
//! schema — the opposite of the global registration, which rejects a qualified body outright.
struct FabricatorMacroInfo {
	vector<string> schema_path;
	string name;
	string create_sql;
};

//! Discovers provider-declared catalog-bound macros (catalog_macros). Never throws: a provider
//! that does not serve the kind simply declares none, so the caller does not need its own guard.
vector<FabricatorMacroInfo> DiscoverCatalogMacros(FabricatorHandle handle);

//! A provider-declared CATALOG-BOUND DuckDB view: one complete CREATE VIEW statement to bind into the
//! schema at `schema_path` of the attached catalog. Parsed with DuckDB's OWN parser and re-qualified onto this
//! catalog's alias + that schema, exactly like a macro — the DIFFERENCE is what happens at BIND time:
//! DuckDB anchors a view body's search path to the VIEW's own catalog and schema, so an unqualified table
//! reference inside `create_sql` resolves against THIS catalog. A macro body does not (it binds in the
//! CALLER's context), which is why a view is the declaration form for a body that names provider tables.
struct FabricatorViewInfo {
	vector<string> schema_path;
	string name;
	string create_sql;
};

//! Discovers provider-declared catalog-bound views (catalog_views). Never throws, for the same reason
//! DiscoverCatalogMacros does not: declaring views is optional and a broken declaration must never block
//! an ATTACH.
vector<FabricatorViewInfo> DiscoverCatalogViews(FabricatorHandle handle);

//! How a declared parameter is passed at the call site. Read from the parameter FIELD's metadata
//! (`fabricator.param_style`); ABSENT => POSITIONAL, so an unflagged schema behaves as it always did.
//! Mirrors the managed `ParamStyle` (dotnet/Fabricator.Abstractions/ParamStyle.cs) — keep the two in step.
enum class FabricatorParamStyle : uint8_t {
	//! An ordinary positional argument.
	POSITIONAL,
	//! A DuckDB named parameter — `f(x := 1)`. Must follow every positional/table parameter (DuckDB's own
	//! rule: "Unnamed parameters cannot come after named parameters").
	NAMED,
	//! A bind-time CONSTANT parameter of a LATERAL function: occupies a positional slot (registered ANY) so
	//! the correlated call shape can spell it, but it is NOT a per-row input column — its value is resolved
	//! at bind (from the folded parameter in the literal shape, or by re-folding the synthesized column's
	//! rendered expression text in the correlated one) and delivered to the managed bind in the args batch
	//! under the parameter's name.
	CONSTANT,
	//! The input TABLE of a table-in-out function. At most one, positional; DuckDB gives the subquery its own
	//! argument slot (bind_table_function.cpp pushes a placeholder value), so following positions keep their
	//! natural index.
	TABLE_INPUT,
	//! A VARIADIC TAIL: DuckDB's `SimpleFunction::varargs`. The parameters declared BEFORE it are the
	//! MINIMUM arity and there is no maximum; every further argument must implicitly cast to this field's
	//! type (SQLNULL => ANY, i.e. anything, and then DuckDB inserts no cast at all). At most one, and it
	//! must be the last POSITIONAL parameter — both refused where the signature is built rather than
	//! reinterpreted, since a tail followed by a positional slot can never be filled.
	//! Scalar / table / sqlgen only; lateral + in-out are deferred (their positional slots are the per-row
	//! input columns, so a tail there is a variable-width wire).
	VARARGS,
};

//! Resolves a scalar function's parameter names + DuckDB types from the Arrow schema of
//! its (zero-row) param-schema stream — reuses the C# type mapping, no duplicate logic.
//! When out_styles is given, it also reports each parameter's style (see FabricatorParamStyle).
void FetchFunctionParamSchema(ClientContext &context, FabricatorHandle handle,
                              const vector<string> &schema_path,
                              const string &func_name, vector<string> &names, vector<LogicalType> &types,
                              vector<FabricatorParamStyle> *out_styles = nullptr);

//! Resolves a scalar function's return type from its (single-field) return-schema stream. When
//! out_volatile is given it also reads the volatility signal riding the result FIELD's metadata
//! (fabricator.volatile = "0" => CONSISTENT/pure, constant-foldable; absent => VOLATILE, the default).
LogicalType FetchFunctionReturnType(ClientContext &context, FabricatorHandle handle,
                                    const vector<string> &schema_path,
                                    const string &func_name, bool *out_volatile = nullptr);

//! Resolves a table-valued function's output column names + DuckDB types from the Arrow
//! schema of its (zero-row) output-schema stream — reuses the C# type mapping.
void FetchFunctionOutputSchema(ClientContext &context, FabricatorHandle handle,
                               const vector<string> &schema_path,
                               const string &func_name, vector<string> &names, vector<LogicalType> &types);

//! Resolves a table's column names + DuckDB types from the table session's `table_schema` stream (a
//! zero-row result whose Arrow schema is the answer; reuses the C# type mapping, no duplicate type logic
//! in C++). `catalog_handle` keys the read to the ACTIVE transaction (read-your-writes: a just-created
//! table's columns must be visible inside its own transaction); `table_handle` is the session from
//! fabricator::TableOpen — when it was opened WITH an AT clause this describes the table AS OF that
//! version (the column set a `FROM t AT (VERSION => n)` reference expands `SELECT *` against; the
//! provider's own as-of describe, per docs/known-limitations.md §1.x).
//! Throws fabricator::ObjectNotFoundException when the provider ESTABLISHES the table as absent.
void FetchTableSchema(ClientContext &context, FabricatorHandle catalog_handle, FabricatorHandle table_handle,
                      vector<string> &names, vector<LogicalType> &types);

//! The parsed `table_info` doc (ONE crossing — the old kinds 3 + 12, plus the COMMENT ON read-back).
//! Renamed from FabricatorTableRowIdentity when the comments arrived: it stopped being only about row
//! identity, and a struct name that describes half its contents is how the next reader gets misled.
//! ⚠ NOT `FabricatorTableInfo` — that name is TAKEN, 140 lines up, by the DISCOVERED-table struct
//! (catalog_tables). Named for the crossing it parses would have collided in the same header.
struct FabricatorTableDetails {
	//! Row-identity column names in key order (PK / smallest unique index / IDENTITY / a provider virtual
	//! rowid). Empty => no rowid, UPDATE/DELETE unavailable.
	vector<string> rowid_columns;
	//! Provider-declared VIRTUAL columns (name, DuckDB-type-text) — queryable by name, not in SELECT *.
	vector<std::pair<string, string>> virtual_columns;
	//! The table's own COMMENT. `has_comment` distinguishes "the provider reports none" from an EMPTY
	//! comment, which a caller may legitimately have set (`COMMENT ON TABLE t IS ''`) — the empty-vs-absent
	//! rule this crossing already follows for `default`.
	bool has_comment = false;
	string comment;
	//! Per-column comments, keyed by the provider's column name. Resolved against the schema
	//! CASE-INSENSITIVELY; a name that matches no column is IGNORED (a provider may report a comment on a
	//! column an object filter or a pending ALTER has removed from this entry's schema).
	vector<std::pair<string, string>> column_comments;
	//! Per-column DEFAULT expressions as the provider's own text, already normalised out of its dialect
	//! (SQL Server strips its wrapping parens and the N'' prefix). Resolved like the comments above.
	//!
	//! ⚠⚠ THIS IS NOT INERT METADATA — DuckDB's INSERT BINDER CONSUMES IT. `bind_insert.cpp`'s
	//! `ExpandDefaultExpression` substitutes `column.DefaultValue().Copy()` for an omitted column, so a
	//! reported default stops the PROVIDER applying its own and starts DuckDB sending a copy of the
	//! expression. Equivalent for a literal; a DIFFERENT VALUE for `getdate()` (the client's clock, not the
	//! server's) and a bind error for a function DuckDB does not have. Hence the host accepts ONLY a single
	//! CONSTANT expression and withholds everything else — see ApplyColumnDefault.
	vector<std::pair<string, string>> column_defaults;
};

//! Reads the table's row identity + virtual columns from the session's `table_info` stream. Errors bubble
//! (the rowid half was always load-bearing for entry materialization); note this means a provider failure
//! in the VIRTUAL half now fails materialization too, where the old kind-12 fetch was silently best-effort —
//! acceptable because the reachable set is empty (the providers resolve the flag from state the schema
//! fetch on the same ambient binding already cached).
FabricatorTableDetails FetchTableInfo(FabricatorHandle table_handle);

//! The optimizer-statistics half of the table session (`table_stats` — the old kinds 4 + 5, ONE crossing,
//! typed int64 values). Lazy by contract: called at first scan, never at entry materialization.
struct FabricatorTableStats {
	//! Approximate row count; -1 = unknown (a view, no stats, or a provider that surfaces none).
	int64_t row_count = -1;
	//! Per-column distinct-value estimates keyed by column name; absent = unknown. Costing only (never
	//! pruning), so approximate/stale values are safe.
	std::unordered_map<string, int64_t> column_ndv;
};

//! Reads both statistics from the session's `table_stats` stream. Errors bubble; the caller treats the
//! whole fetch as best-effort (a stats failure must not break the scan).
FabricatorTableStats FetchTableStats(FabricatorHandle table_handle);

//! One column of one file in the `table_partition_stats` doc (ABI v95). min/max are TEXT the host casts to
//! the column's type; `exact` is the provider's claim that both are values present among the live rows.
struct FabricatorPartitionColumn {
	bool has_min_max = false;
	string min;
	string max;
	int64_t nulls = -1; //! -1 = unknown
	bool exact = false;
};

//! One file. `count` -1 = unknown.
struct FabricatorPartitionFile {
	int64_t count = -1;
	std::unordered_map<string, FabricatorPartitionColumn> columns;
};

//! Parses the `table_partition_stats` doc. An empty result means NO statistics (the doc had no "files"),
//! which is also what an older bridge yields.
vector<FabricatorPartitionFile> FetchPartitionStats(FabricatorHandle table_handle, const string &at_unit,
                                                    const string &at_value);

//! One ALTER TABLE request for the `table_alter` crossing (ABI v74) — the C++ mirror of the managed
//! `AlterTableSpec`. Deliberately one struct with a `kind` rather than a variant hierarchy: each kind fills
//! only its own fields, and the renderer emits only what was filled, so the doc on the wire names its
//! variant and carries nothing else (the whole point of retiring alter_kind + arg1/arg2/flags, where every
//! carrier meant something different per kind). Keep the field set in step with AlterTableSpec.cs.
struct FabricatorAlterRequest {
	//! The doc's "kind" — one of the names listed on table_alter in abi.h.
	string kind;
	//! Target column name (top-level kinds). Empty => the key is omitted.
	string column;
	//! Rename target: the new table / column / field name. Empty => omitted.
	string new_name;
	//! Nested-field path as SEGMENTS — a field name may contain dots, so a joined string is ambiguous.
	//! Empty => omitted (a field path always has at least one segment).
	vector<string> path;
	//! SET SORTED BY / SET PARTITIONED BY column list. Guarded by `has_columns` because an EMPTY list is
	//! meaningful there (it is the RESET spelling) and must be told apart from "this kind has no list".
	vector<string> columns;
	bool has_columns = false;
	//! The statement's if-(not-)exists guard. Rendered under the key its kind defines — "if_not_exists" for
	//! the ADD kinds, "if_exists" for the DROP kinds — and omitted entirely when false.
	bool guard = false;
	//! SET DEFAULT only: emit the (required) "default" key. `default_is_null` distinguishes DEFAULT NULL
	//! from a literal, which is the distinction the old arg2 encoded as "-" vs "b"+base64(text).
	bool has_default = false;
	bool default_is_null = false;
	string default_literal;
	//! SET (…) only: the option name -> constant TEXT pairs, exactly as the CREATE TABLE WITH clause
	//! renders them (one CAST level unwrapped; a LIST literal joined with commas). Guarded by
	//! `has_options` because SET with an empty list is a parser error, never a meaningful request.
	vector<std::pair<string, string>> options;
	bool has_options = false;
	//! RESET (…) only: the option names to clear. Guarded by `has_reset_options` for the same reason.
	vector<string> reset_options;
	bool has_reset_options = false;
	//! COMMENT ON only: emit the (required) "comment" key. `comment_is_null` is the REMOVE spelling
	//! (`COMMENT ON TABLE t IS NULL`), which a missing key could not be told apart from — the same
	//! required-key/nullable-value shape as `default`, for the same reason.
	bool has_comment = false;
	bool comment_is_null = false;
	string comment;
};

//! Renders a `FabricatorAlterRequest` as the `table_alter` JSON doc. Uses yyjson's mutable API rather than
//! string concatenation so identifiers are escaped CORRECTLY: the hand-rolled builder this replaced escaped
//! only `"` and `\`, so a legal DuckDB identifier containing a control character (e.g. a tab, via a quoted
//! name) produced invalid JSON and the ALTER failed with a parser message about byte positions.
string FabricatorRenderAlterJson(const FabricatorAlterRequest &request);

} // namespace duckdb
