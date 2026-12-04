// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

//===----------------------------------------------------------------------===//
//                         fabricator — catalog
//===----------------------------------------------------------------------===//

#pragma once

#include "fabricator/abi.h"
#include <atomic>
#include "duckdb/catalog/catalog.hpp"
#include "duckdb/common/case_insensitive_map.hpp"
#include "duckdb/common/mutex.hpp"

namespace duckdb {

class FabricatorSchemaEntry;

//! Read-only catalog backed by a SQL Server connection (via the C# bridge).
//! Owns the bridge catalog handle for its lifetime.
class FabricatorCatalog : public Catalog {
public:
	FabricatorCatalog(AttachedDatabase &db, string internal_name, FabricatorHandle handle, string db_path);
	~FabricatorCatalog() override;

	//! Discovers schemas + tables from SQL Server (called once at attach time).
	//! schema_filter / table_filter (ATTACH options) are applied provider-side now (catalog discovery returns
	//! only matches — docs/provider-extensibility.md §3), so this registers everything it discovers.
	void LoadCatalog(ClientContext &context);

	//! Re-discovers schemas + tables and drops cached entries (so out-of-band DDL
	//! via fabricator_exec becomes visible). Backs fabricator_refresh_cache().
	void RefreshCache(ClientContext &context);

	//! Drops every schema's MATERIALIZED entries (keeping the discovered name lists), so they lazily
	//! re-fetch from the committed server state. Context-free (callable from RollbackTransaction, which has
	//! none). Used on transaction ROLLBACK to discard entries an ALTER's eager re-fetch cached from the
	//! now-undone uncommitted schema. See FabricatorSchemaEntry::Alter / fabricator_transaction.cpp.
	void InvalidateAllEntries();
	//! A DuckDB transaction ended: see FabricatorSchemaEntry::pending_.
	void EndTransaction(int64_t txn_id, bool committed);

	//! Scoped invalidation: drop materialized entries whose name matches the icase regex `pattern`, keeping
	//! the discovered name lists (lazy re-fetch on next access). UNBOUNDED by the ATTACH object filter — a
	//! targeted refresh reaches any object by name (the filter bounds enumeration, not targeted access; see
	//! FabricatorSchemaEntry::GetOrCreateEntry). Backs fabricator_invalidate_cache(catalog, name_regex). Throws on a bad regex.
	void InvalidateMatching(const string &pattern);

	FabricatorHandle GetHandle() const {
		return handle_;
	}

	//! Whether string-keyed ORDER BY+LIMIT can be pushed to SQL Server: true only when the database
	//! collation is binary (_BIN/_BIN2), so the server's byte-order string sort matches DuckDB. Detected
	//! once at LoadCatalog from the server profile; read at scan bind onto the scan's bind_data.
	bool StringOrderPushable() const {
		return string_order_pushable_;
	}

	//! Whether the host may set `filter_pushdown = true` on this catalog's table scan — i.e. whether the
	//! provider applies pushed table filters EXACTLY (not merely as a superset prune). True only for the
	//! Delta `native_read` catalog, where every scan routes through DuckDB's own `read_parquet` and the
	//! pushed WHERE is 1:1 (same engine). Enables receiving DuckDB's runtime dynamic (join) filters, whose
	//! delivery is gated on `filter_pushdown`. Detected once at LoadCatalog from the provider profile;
	//! default false keeps the safe superset-and-DuckDB-re-applies model for SQL Server / DAX / non-native
	//! Delta. See docs/multifile-delta.md §"Batch 2 slice 2".
	//! The provider renders pushed table filters as a superset and the scan re-applies them exactly (SQL Server):
	//! the scan may advertise filter_pushdown=true, which is what brings DuckDB's runtime join filters to it.
	const string &PushdownBoundary() const {
		return pushdown_boundary_;
	}
	bool SupersetFilterPushdown() const {
		return superset_filter_pushdown_;
	}
	//! Whether the provider asks a hash join's runtime filter itself (capability `join_filter_lookup`, ABI v103).
	bool JoinFilterLookup() const {
		return join_filter_lookup_;
	}
	bool ExactFilterPushdown() const {
		return exact_filter_pushdown_;
	}
	//! Whether the provider can answer a file plan (ABI v101), i.e. the host may read the table's files itself.
	bool FileScan() const {
		return file_scan_;
	}

	//! Whether a pushed ORDER BY key may carry ANY resolved NULL placement, because the provider renders it
	//! (`NULLS FIRST` / `NULLS LAST`) rather than owning a fixed convention. False keeps
	//! `fabricator_optimizer.cpp`'s `NullOrderCompatible` gate, which encodes SQL Server's built-in order
	//! (NULLs first for ASC, last for DESC) — T-SQL cannot spell the other one. True for the Delta reader,
	//! whose ORDER BY is executed BY DuckDB. Without it the COMMON shape does not push at all: DuckDB's
	//! default null order is NULLS LAST for ASC, so `ORDER BY x LIMIT n` on a NULLABLE column is declined.
	bool NullOrderExpressible() const {
		return null_order_expressible_;
	}

	bool SupportsDmlReturning() const {
		return dml_returning_;
	}
	//! Capability `concurrent_merge_actions` (see FabricatorCapabilities).
	bool ConcurrentMergeActions() const {
		return concurrent_merge_actions_;
	}
	//! Capability `merge_single_commit` (see FabricatorCapabilities).
	bool MergeSingleCommit() const {
		return merge_single_commit_;
	}
	//! Capability `partition_transforms` (see FabricatorCapabilities).
	bool PartitionTransforms() const {
		return partition_transforms_;
	}
	//! Capability `strict_defaults` (see FabricatorCapabilities).
	bool StrictDefaults() const {
		return strict_defaults_;
	}
	//! Whether a table entry may reuse its first bind-time describe (capability `bind_schema_cacheable`).
	bool BindSchemaCacheable() const {
		return bind_schema_cacheable_;
	}
	//! Whether enumeration may open several tables at once (capability `parallel_table_open`).
	bool ParallelTableOpen() const {
		return parallel_table_open_;
	}
	//! Whether the provider translates DuckDB's own functions by name (capability `substrait_native_functions`):
	//! the Substrait producer then runs non-strict for this catalog.
	bool SubstraitNativeFunctions() const {
		return substrait_native_functions_;
	}
	//! Whether writes cross to the provider in DuckDB's lossless Arrow forms (capability lossless_arrow_boundary).
	bool LosslessArrowBoundary() const {
		return lossless_arrow_boundary_;
	}

	//! DuckDB 2.0 nested schemas: whether a dotted schema string may denote a PATH (`a.b` = schema `b`
	//! inside schema `a`) rather than a literal schema named "a.b". Provider-declared through the
	//! capability doc's `supports_nested_schemas`; DuckDB's own default is false and so is ours.
	//! \warning A provider whose namespace is genuinely two-part must leave this OFF. SQL Server has
	//! schema.table and nothing deeper, and Fabric's Tables/ area is defined as exactly two levels, so
	//! turning it on there would make DuckDB offer a syntax that resolves to nothing.
	//! \warning NOTHING DECLARES IT TRUE YET, and reporting it is only the first of the three things
	//! nesting needs. The other two are structural: the `catalog_*` streams carry a flat UTF-8 schema
	//! NAME (all five are read by the one `ReadStringTable`, which assumes every column is a string) and
	//! `table_open` takes a `const char *schema`. Until those carry a path, a true here would let DuckDB
	//! resolve `a.b` against a catalog that cannot express it.
	bool SupportsNestedSchemas() const override {
		return supports_nested_schemas_;
	}

	//! The schema an unqualified name resolves to: `db.t`, `USE db`, and DuckLake's metadata schema when
	//! METADATA_SCHEMA is not given (DuckLakeTransaction::GetDefaultSchemaName asks exactly this). The
	//! provider names it in the capability doc (`default_schema`; SQL Server: the login's SCHEMA_NAME(), so
	//! `dbo` in practice); otherwise DuckDB's `main` stands, which is right for the Delta layouts.
	//! \warning Read on every unqualified name resolution and `const`, so it never asks the provider: the
	//! value is captured once at LoadCatalog, before the catalog is reachable, and never written again.
	optional<Identifier> GetDefaultSchema() const override {
		if (default_schema_.empty()) {
			return Catalog::GetDefaultSchema();
		}
		return Identifier(default_schema_);
	}

	//! Records that a provider function's EXECUTION performed DDL (ABI v81's `tablefn_execute`
	//! schema_may_change out-flag), so this catalog's metadata cache must be rebuilt before anything binds
	//! against it again.
	//!
	//! ⚠⚠ IT IS DELIBERATELY NOT ACTED ON WHERE IT IS SET. The flag is raised during a SCAN, and
	//! RefreshCache() calls ClearTables() on every schema — which would RETIRE the very entry the running
	//! statement is scanning. The graveyard makes that non-fatal rather than a use-after-free, but it is
	//! needless risk plus a burst of discovery IO in the middle of someone's query. So the refresh happens at
	//! the next FabricatorTransactionManager::StartTransaction, which is provably outside any bind or scan:
	//! DuckDB resolves the CatalogTransaction before LookupSchema takes schema_lock_, so nothing this thread
	//! holds can deadlock against it.
	//!
	//! ⚠ Why a deferred rebuild is needed at all rather than nothing: with no ATTACH object filter, a name
	//! missing from the discovered list is treated as GENUINELY ABSENT (FabricatorSchemaEntry's lookup gate),
	//! so an object a function just created is not merely un-enumerated — it is UNREACHABLE, with no by-name
	//! fallback. MEASURED: `cdc.enable` then reading the change table it created gives "Table with name
	//! dbo_x_CT does not exist!" in the same session.
	void MarkSchemaMayChange() {
		schema_may_change_ = true;
	}

	//! Reads and clears the flag. Atomic exchange because a scan on a DuckDB worker thread may set it while
	//! another thread starts a transaction; at worst the refresh lands one statement later, never twice.
	bool ConsumeSchemaMayChange() {
		return schema_may_change_.exchange(false);
	}

	//! The catalog-type string identifying an attached catalog as ours (the provider
	//! identity — becomes generic in the multi-provider rename). Centralized so the
	//! "is this our catalog?" checks don't repeat the literal.
	static constexpr const char *CATALOG_TYPE = "fabricator";

	//! True if `catalog` is one of our attached catalogs.
	static bool Is(Catalog &catalog) {
		return catalog.GetCatalogType() == CATALOG_TYPE;
	}

	void Initialize(bool load_builtin) override;
	string GetCatalogType() override;

	//! Time travel: SQL Server temporal (system-versioned) tables support FOR SYSTEM_TIME AS OF, which the
	//! table scan maps the DuckDB `AT (...)` clause to. Without this the binder rejects `FROM t AT (...)`
	//! with "Catalog type does not support time travel" before reaching FabricatorTableEntry::GetScanFunction.
	bool SupportsTimeTravel() const override {
		return true;
	}

	//! Allow CREATE TABLE [AS] ... PARTITIONED BY (cols): the base Catalog rejects any partition_keys, so we
	//! override to permit them (a partitioning provider — Delta — lays out the data by partition; SQL Server /
	//! DAX ignore the columns). SORTED BY and the WITH-options clause stay unsupported.
	ErrorData SupportsCreateTable(BoundCreateTableInfo &info) override;

	optional_ptr<CatalogEntry> CreateSchema(CatalogTransaction transaction, CreateSchemaInfo &info) override;
	optional_ptr<SchemaCatalogEntry> LookupSchema(CatalogTransaction transaction,
	                                              const EntryLookupInfo &schema_lookup,
	                                              OnEntryNotFound if_not_found) override;
	void ScanSchemas(ClientContext &context, std::function<void(SchemaCatalogEntry &)> callback) override;

	//! Tell every fabricator scan in `plan` that reads THIS catalog WHICH SINK it shares the plan with,
	//! so the PROVIDER can decide whether that costs anything. Same-catalog only — a scan of a DIFFERENT
	//! catalog cannot collide with this sink's connection and keeps its pipelining.
	//! ⚠ The host states a FACT ("your catalog is also this plan's sink, and the sink is <s>.<t>"), never
	//! a verdict: whether the scan must be drained depends on how the backend will WRITE, which only the
	//! backend knows. See ArrowStreamBindData::sink_table for the measurement that forced the split, and
	//! for why marking at plan time is safe.
	void MarkSinkOnOwnScans(PhysicalOperator &plan, const string &sink_schema, const string &sink_table,
	                        const string &sink_kind);

	PhysicalOperator &PlanCreateTableAs(ClientContext &context, PhysicalPlanGenerator &planner,
	                                    LogicalCreateTable &op, PhysicalOperator &plan) override;
	PhysicalOperator &PlanInsert(ClientContext &context, PhysicalPlanGenerator &planner, LogicalInsert &op,
	                             optional_ptr<PhysicalOperator> plan) override;
	PhysicalOperator &PlanDelete(ClientContext &context, PhysicalPlanGenerator &planner, LogicalDelete &op,
	                             PhysicalOperator &plan) override;
	//! The PLAN-LESS overload DuckDB actually calls (plan_delete.cpp): its default builds the child scan and
	//! forwards to the overload above. Overriding it lets a DELETE whose whole predicate renders EXACTLY run as
	//! one provider statement with NO scan and NO rowid (FabricatorPhysicalDmlWhere); everything else
	//! falls back to that default unchanged. See docs/duckdb-2.0-remote-execution.md §2.
	PhysicalOperator &PlanDelete(ClientContext &context, PhysicalPlanGenerator &planner, LogicalDelete &op) override;
	PhysicalOperator &PlanUpdate(ClientContext &context, PhysicalPlanGenerator &planner, LogicalUpdate &op,
	                             PhysicalOperator &plan) override;
	//! The UPDATE twin (ABI v94): exact predicate AND exact SET values => one provider UPDATE statement.
	PhysicalOperator &PlanUpdate(ClientContext &context, PhysicalPlanGenerator &planner, LogicalUpdate &op) override;
	//! MERGE INTO — and, since the binder rewrites `INSERT ... ON CONFLICT` into a MERGE, that too. The base
	//! Catalog's body is the "does not support MERGE INTO or ON CONFLICT" throw, so overriding it is the
	//! whole gate. See src/catalog/fabricator_merge_into.cpp.
	PhysicalOperator &PlanMergeInto(ClientContext &context, PhysicalPlanGenerator &planner, LogicalMergeInto &op,
	                                PhysicalOperator &plan) override;

	//! DuckDB 2.0's remote pushdown optimizer, SELECT only (src/catalog/fabricator_remote_select.cpp). Declared
	//! only when the provider reports `remote_select` (SQL Server with the `remote_pushdown` ATTACH option),
	//! and latched at ATTACH: DuckDB counts remote catalogs when the database is attached.
	bool Supports(RemoteCapability capability) const override;
	bool SupportsPushdown(const ParsedExpression &expression) override;
	bool SupportsPushdown(const TableRef &ref) override;
	bool SupportsPushdown(const QueryNode &node) override;
	bool SupportsPushdown(const SQLStatement &statement) override;
	unique_ptr<TableRef> RemoteExecute(ClientContext &context, unique_ptr<QueryNode> node) override;

	//! The Substrait plan behind a query this catalog pushed (keyed by the query's SQL), so a CREATE TABLE AS over
	//! it can become one INSERT … SELECT on the server (PlanCreateTableAs). Bounded; a miss only means the CTAS
	//! streams its rows as before.
	void RememberRemotePlan(const string &sql, const string &plan);
	bool FindRemotePlan(const string &sql, string &plan);
	//! CREATE TABLE … AS over a query this catalog pushed: the provider's INSERT … SELECT that fills the new table
	//! (`columns`, in order) with no row leaving the server — empty, with `reason`, when it does not apply.
	string RemoteInsertForCtas(ClientContext &context, LogicalOperator &source, PhysicalOperator &planned,
	                           const string &schema, const string &table, const vector<string> &columns,
	                           string &reason);

	DatabaseSize GetDatabaseSize(ClientContext &context) override;
	bool InMemory() override;
	string GetDBPath() override;
	void DropSchema(ClientContext &context, DropInfo &info) override;

private:
	FabricatorHandle handle_;
	string db_path_;
	//! Whether the database collation is binary (detected at LoadCatalog) => string ORDER BY is pushable.
	//! Set by MarkSchemaMayChange (a provider function did DDL); consumed at the next transaction start.
	std::atomic<bool> schema_may_change_ {false};
	bool string_order_pushable_ = false;
	bool null_order_expressible_ = false;
	bool bind_schema_cacheable_ = false;
	bool parallel_table_open_ = false;
	//! Capability `dml_returning`: DELETE / UPDATE / MERGE … RETURNING. Refused at PLANNING otherwise, before any
	//! action has written anything.
	bool dml_returning_ = false;
	bool concurrent_merge_actions_ = false;
	bool merge_single_commit_ = false;
	bool partition_transforms_ = false;
	bool strict_defaults_ = false;
	//! Capability `schema_by_name`: a schema discovery did not return is asked for by name (ABI v100).
	bool schema_by_name_ = false;
	bool supports_nested_schemas_ = false;
	//! The provider's default schema (capability `default_schema`); empty => DuckDB's `main`.
	string default_schema_;
	//! The ATTACH option `pushdown_boundary` (capability of the same name); a session SET of
	//! fabricator_pushdown_boundary wins over it.
	string pushdown_boundary_;
	//! The provider runs a pushed SELECT (capability `remote_select`); see Supports().
	bool remote_select_ = false;
	//! Capability `substrait_native_functions`; see SubstraitNativeFunctions().
	bool substrait_native_functions_ = false;
	//! Capability `lossless_arrow_boundary`; see LosslessArrowBoundary().
	bool lossless_arrow_boundary_ = false;
	mutex remote_plans_lock_;
	unordered_map<string, string> remote_plans_;
	//! Whether the provider applies pushed filters exactly (detected at LoadCatalog) => filter_pushdown=true
	//! is safe on the scan (currently: Delta native_read only). See ExactFilterPushdown().
	bool exact_filter_pushdown_ = false;
	bool file_scan_ = false;
	bool superset_filter_pushdown_ = false;
	bool join_filter_lookup_ = false;
	mutex schema_lock_;
	case_insensitive_map_t<unique_ptr<FabricatorSchemaEntry>> schemas_;
	//! Schemas a discovery filter left out that a statement named and the provider confirmed (capability
	//! `schema_by_name`). Resolvable, but NOT enumerated — the same rule as a table found by name, which is cached
	//! but kept out of the table list. Cleared by RefreshCache. Guarded by schema_lock_.
	case_insensitive_map_t<unique_ptr<FabricatorSchemaEntry>> by_name_schemas_;
	//! Names the provider said do not exist, so DuckDB's binder — which asks every attached catalog about a
	//! two-part name's first part — costs one round trip per name, not one per bind. Cleared by RefreshCache.
	case_insensitive_set_t absent_schemas_;
	//! The schema roots the last discovery reported (LoadCatalog / RefreshCache): a refresh retires one of these
	//! that is no longer reported. Guarded by schema_lock_.
	case_insensitive_set_t discovered_roots_;

	//! Finds — creating each missing level — the schema entry at `path`, outermost element first, and
	//! returns the LEAF. A one-element path is the flat case and touches only `schemas_`; deeper levels
	//! become child entries (FabricatorSchemaEntry::GetOrCreateChildSchema), which is what makes DuckDB
	//! report `cat.a.b.t` for a table registered under `["a","b"]`.
	//! \warning THE CALLER MUST ALREADY HOLD `schema_lock_` — both call sites (LoadCatalog, RefreshCache)
	//! take it for the whole discovery pass, so taking it here would self-deadlock.
	//! \warning An EMPTY path yields the entry for the empty schema name, which is what the two lambdas
	//! this replaced did with `path.back()` on an empty path. A provider emitting one is already in error;
	//! inventing a different answer here would only move where it surfaces.
	//! \warning It is ONE function rather than the two identical lambdas it replaced BECAUSE they were
	//! identical and had to stay so: LoadCatalog and RefreshCache must register the same tree or a refresh
	//! silently reshapes the catalog.
	FabricatorSchemaEntry &EnsureSchemaPathLocked(const vector<string> &path);
	//! The schema entry at `path`, or null — creates NOTHING (a declaration must not resurrect a schema the
	//! ATTACH schema_filter kept out). Requires schema_lock_.
	FabricatorSchemaEntry *FindSchemaPathLocked(const vector<string> &path);
	//! The top-level schema called `name`: discovered, else found by name before, else — with `schema_by_name` —
	//! asked of the provider (catalog_schema_exists) and kept in by_name_schemas_. Null when absent.
	//! Requires schema_lock_.
	FabricatorSchemaEntry *FindRootSchemaLocked(optional_ptr<ClientContext> context, const string &name);
	//! Registers the discovered functions, macros and views onto their schema paths. Requires schema_lock_.
	void RegisterDeclarationsLocked();

	//! Removes the schema entry at `path` — a top-level one from `schemas_`, a nested one from its parent —
	//! into the retire-don't-destroy graveyard. Creates NOTHING on the way: a drop of an absent schema is a
	//! no-op here, with the provider having already answered for the if-exists semantics.
	//! \warning THE CALLER MUST ALREADY HOLD `schema_lock_`.
	void RetireSchemaPathLocked(const vector<string> &path);
	// GRAVEYARD: evicted schema entries are RETIRED, never destroyed mid-session — binders hold raw
	// pointers across the lock, AND every (possibly retired) table entry's ParentSchema() is a reference
	// into its FabricatorSchemaEntry, so schemas must outlive their entries. Freed at catalog teardown.
	// Guarded by schema_lock_. (Same use-after-free class as the schema-entry graveyard; see
	// fabricator_schema_entry.hpp.)
	vector<unique_ptr<FabricatorSchemaEntry>> retired_schemas_;
};

} // namespace duckdb
