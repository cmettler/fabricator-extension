// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

//===----------------------------------------------------------------------===//
//                         fabricator — schema catalog entry (impl)
//===----------------------------------------------------------------------===//

#include <algorithm>
#include "catalog/fabricator_schema_entry.hpp"

#include "fabricator/arrow_ingest.hpp"
#include "fabricator/arrow_produce.hpp"
#include "fabricator/clr_host.hpp"
#include "catalog/fabricator_catalog.hpp"
#include "catalog/fabricator_lateral.hpp"
#include "catalog/fabricator_metadata.hpp"
#include "catalog/fabricator_txn_util.hpp"
#include "duckdb/parser/expression/subquery_expression.hpp"
#include "duckdb/parser/tableref/basetableref.hpp"
#include "duckdb/parser/parsed_expression_iterator.hpp"
#include "duckdb/execution/operator/schema/physical_create_table.hpp"
#include "duckdb/planner/operator/logical_create_table.hpp"
#include "duckdb/parser/parsed_data/comment_on_column_info.hpp"
#include "duckdb/common/arrow/arrow_appender.hpp"
#include "duckdb/planner/tableref/bound_at_clause.hpp"
#include "duckdb/common/arrow/arrow_converter.hpp"
#include "duckdb/common/enums/operator_result_type.hpp"
#include "duckdb/common/exception.hpp"
#include "duckdb/common/string_util.hpp"
#include "duckdb/common/types/blob.hpp"
#include "duckdb/common/vector_operations/vector_operations.hpp"
#include "duckdb/catalog/catalog_entry/aggregate_function_catalog_entry.hpp"
#include "duckdb/execution/execution_context.hpp"
#include "duckdb/logging/logger.hpp"
#include "duckdb/execution/expression_executor_state.hpp"
#include "duckdb/execution/physical_operator.hpp"
#include "duckdb/execution/physical_plan_generator.hpp"
#include "duckdb/function/aggregate_function.hpp"
#include "duckdb/function/aggregate_state.hpp"
#include "duckdb/function/function_set.hpp"
#include "duckdb/function/table/arrow/arrow_duck_schema.hpp"
#include "duckdb/function/table_function.hpp"
#include "duckdb/main/client_context.hpp"
#include "duckdb/main/config.hpp"
#include "duckdb/main/connection.hpp"
#include "duckdb/main/extension/extension_loader.hpp"
#include "duckdb/optimizer/optimizer_extension.hpp"
#include "duckdb/planner/operator/logical_extension_operator.hpp"
#include "duckdb/planner/operator/logical_get.hpp"
#include "duckdb/parser/constraints/not_null_constraint.hpp"
#include "duckdb/parser/constraints/unique_constraint.hpp"
#include "duckdb/parser/expression/cast_expression.hpp"
#include "catalog/fabricator_partition_util.hpp"
#include "duckdb/parser/expression/columnref_expression.hpp"
#include "duckdb/parser/expression/constant_expression.hpp"
#include "duckdb/parser/parsed_data/alter_table_info.hpp"
#include "duckdb/parser/parser.hpp"
#include "duckdb/parser/statement/create_statement.hpp"
#include "duckdb/parser/statement/select_statement.hpp"
#include "duckdb/parser/tableref/subqueryref.hpp"
#include "duckdb/parser/parsed_data/create_aggregate_function_info.hpp"
#include "duckdb/catalog/catalog_entry/scalar_macro_catalog_entry.hpp"
#include "duckdb/catalog/catalog_entry/table_macro_catalog_entry.hpp"
#include "duckdb/catalog/catalog_entry/view_catalog_entry.hpp"
#include "duckdb/parser/parsed_data/create_macro_info.hpp"
#include "duckdb/parser/parsed_data/create_schema_info.hpp"
#include "duckdb/parser/parsed_data/create_view_info.hpp"
#include "duckdb/parser/parsed_data/create_scalar_function_info.hpp"
#include "duckdb/parser/parsed_data/create_table_function_info.hpp"
#include "duckdb/parser/parsed_data/create_table_info.hpp"
#include "duckdb/parser/parsed_data/drop_info.hpp"
#include "duckdb/planner/parsed_data/bound_create_table_info.hpp"
#include "duckdb/planner/expression/bound_function_expression.hpp"
#include "duckdb/parser/expression/function_expression.hpp"
#include "duckdb/parser/tableref/table_function_ref.hpp"
#include "duckdb/common/case_insensitive_map.hpp"
#include "duckdb/execution/expression_executor.hpp"

#include <atomic>
#include <cstring>
#include <thread>
#include <unordered_map>

namespace duckdb {

FabricatorSchemaEntry::FabricatorSchemaEntry(Catalog &catalog, CreateSchemaInfo &info, FabricatorHandle handle,
                                             optional_ptr<SchemaCatalogEntry> parent_schema)
    : SchemaCatalogEntry(catalog, info, parent_schema), handle_(handle) {
}

// DuckDB 2.0 nested schemas. The child is OWNED here, which is what makes the lifetime safe without a
// second graveyard: a parent cannot be destroyed while holding a live child, and every entry's
// ParentSchema() is a REFERENCE into its schema entry — the exact shape of the use-after-free this file
// already guards against for table entries.
// ⚠ parent_schema is set on the INFO before construction rather than afterwards: SchemaCatalogEntry reads
// it in its own constructor to build the parent chain that GetSchemaPath()/GetQualifiedName() walk, so
// assigning it later would leave an entry that reports itself as top-level.

// This entry's schema PATH as plain strings, outermost first — what table_open takes since v91.
// ⚠ DuckDB's SchemaCatalogEntry::GetSchemaPath() walks the parent_schema chain, which is exactly why the
// parent is a CONSTRUCTOR parameter: an entry given its parent afterwards would already have reported
// itself as top-level here, and the provider would then be asked for the table under the wrong schema.
vector<string> FabricatorSchemaEntry::SchemaPathStrings() const {
	vector<string> path;
	for (auto &segment : GetSchemaPath()) {
		path.push_back(segment.GetIdentifierName());
	}
	return path;
}

FabricatorSchemaEntry &FabricatorSchemaEntry::GetOrCreateChildSchema(const string &name) {
	auto it = child_schemas_.find(name);
	if (it != child_schemas_.end()) {
		return *it->second;
	}
	CreateSchemaInfo info;
	info.SetSchema(Identifier(name));
	auto child = make_uniq<FabricatorSchemaEntry>(catalog, info, handle_, this);
	auto &ref = *child;
	child_schemas_[name] = std::move(child);
	return ref;
}

FabricatorSchemaEntry *FabricatorSchemaEntry::FindChildSchema(const string &name) {
	auto it = child_schemas_.find(name);
	return it == child_schemas_.end() ? nullptr : it->second.get();
}

unique_ptr<FabricatorSchemaEntry> FabricatorSchemaEntry::ReleaseChildSchema(const string &name) {
	auto it = child_schemas_.find(name);
	if (it == child_schemas_.end()) {
		return nullptr;
	}
	auto released = std::move(it->second);
	child_schemas_.erase(it);
	return released;
}

// Entry evictions RETIRE (never destroy): the lookup paths hand out raw pointers DuckDB's binder holds
// across the lock (bind -> plan -> execute), so destroying a cached entry mid-session is a use-after-free
// under concurrency (see the graveyard comment in the header). Plain templates, NOT generic lambdas — the
// extension compiles as C++11 on gcc (the CLAUDE.md pre-C++17 gotcha; MSVC was permissive). Callers hold
// entry_lock_.
template <class MAP>
static void RetireErase(MAP &cache, const string &key, vector<unique_ptr<CatalogEntry>> &graveyard) {
	auto it = cache.find(key);
	if (it != cache.end()) {
		graveyard.push_back(std::move(it->second));
		cache.erase(it);
	}
}

// Evicts every TIME-TRAVEL entry for one table. at_entries_ is keyed name+US+unit+US+value, so a
// name-scoped eviction has to match the name PART — RetireErase on the bare name would never hit.
// Called wherever the LATEST entry is evicted: whatever made that stale (a REPLACE, an ALTER, a DROP,
// a self-heal) can equally have invalidated an as-of view of the same table.
template <class MAP>
static void RetireAtEntriesFor(MAP &cache, const string &table_name,
                               vector<unique_ptr<CatalogEntry>> &graveyard) {
	for (auto it = cache.begin(); it != cache.end();) {
		auto sep = it->first.find('\x1f');
		if (sep != string::npos && StringUtil::CIEquals(it->first.substr(0, sep), table_name)) {
			graveyard.push_back(std::move(it->second));
			it = cache.erase(it);
		} else {
			++it;
		}
	}
}


template <class MAP>
static void RetireAll(MAP &cache, vector<unique_ptr<CatalogEntry>> &graveyard) {
	for (auto &kv : cache) {
		graveyard.push_back(std::move(kv.second));
	}
	cache.clear();
}

template <class MAP>
static void RetireMatching(MAP &cache, const std::function<bool(const string &)> &matches,
                           vector<unique_ptr<CatalogEntry>> &graveyard) {
	for (auto it = cache.begin(); it != cache.end();) {
		if (matches(it->first)) {
			graveyard.push_back(std::move(it->second));
			it = cache.erase(it);
		} else {
			++it;
		}
	}
}

int64_t FabricatorSchemaEntry::ActiveTxnId(ClientContext &context) {
	if (!context.transaction.HasActiveTransaction()) {
		return -1;
	}
	return (int64_t)MetaTransaction::Get(context).global_transaction_id;
}

void FabricatorSchemaEntry::NotePendingLocked(const string &table_name, int64_t owner_txn) {
	if (owner_txn < 0 || pending_.find(table_name) != pending_.end()) {
		return;
	}
	auto it = table_types_.find(table_name);
	pending_[table_name] = PendingTableName {owner_txn, it != table_types_.end(),
	                                         it != table_types_.end() ? it->second : string()};
}

void FabricatorSchemaEntry::RemoveTable(const string &table_name, int64_t owner_txn) {
	lock_guard<mutex> lock(entry_lock_);
	NotePendingLocked(table_name, owner_txn);
	table_types_.erase(table_name);
	RetireErase(entries_, table_name, retired_entries_);
	RetireAtEntriesFor(at_entries_, table_name, retired_entries_);
}

void FabricatorSchemaEntry::EndTransaction(int64_t txn_id, bool committed) {
	{
		lock_guard<mutex> lock(entry_lock_);
		for (auto it = pending_.begin(); it != pending_.end();) {
			if (it->second.owner != txn_id) {
				++it;
				continue;
			}
			if (!committed) {
				if (it->second.existed_before) {
					table_types_[it->first] = it->second.type_before;
				} else {
					table_types_.erase(it->first);
				}
				RetireErase(entries_, it->first, retired_entries_);
				RetireAtEntriesFor(at_entries_, it->first, retired_entries_);
			}
			it = pending_.erase(it);
		}
	}
	for (auto &child : child_schemas_) {
		child.second->EndTransaction(txn_id, committed);
	}
}

void FabricatorSchemaEntry::AddTable(const string &table_name, const string &table_type, int64_t owner_txn) {
	lock_guard<mutex> lock(entry_lock_);
	NotePendingLocked(table_name, owner_txn);
	table_types_[table_name] = table_type;
	// Drop any cached entry so the schema is re-fetched (e.g. after CREATE OR REPLACE).
	RetireErase(entries_, table_name, retired_entries_);
	RetireAtEntriesFor(at_entries_, table_name, retired_entries_);
}

void FabricatorSchemaEntry::AddScalarFunction(const string &func_name) {
	lock_guard<mutex> lock(entry_lock_);
	scalar_functions_.insert(func_name);
	// Drop any cached entry so the signature is re-fetched (e.g. after CREATE OR ALTER).
	RetireErase(function_entries_, func_name, retired_entries_);
}

void FabricatorSchemaEntry::AddTableFunction(const string &func_name, bool is_proc) {
	lock_guard<mutex> lock(entry_lock_);
	table_functions_[func_name] = is_proc;
	RetireErase(table_function_entries_, func_name, retired_entries_);
	// NOTE: the host used to invent a `<name>_each` table-in-out alias here for EVERY table-kind function of
	// EVERY provider. That made a SQL-Server semantic (CROSS APPLY / per-row EXEC) the host's business and
	// produced entries that could only fail wherever there is nothing to apply per row — 30 dead siblings on a
	// Fabric attach alone, all of them advertised in duckdb_functions(). A provider that wants a per-row form
	// now DECLARES it, as an ordinary `inout` function under whatever name it likes (SqlServerBackend's
	// FunctionsSql emits `<routine>_each`), and it arrives through AddInOutFunction like any other.
}

void FabricatorSchemaEntry::AddSqlTableFunction(const string &func_name) {
	lock_guard<mutex> lock(entry_lock_);
	sql_table_functions_.insert(func_name);
	RetireErase(table_function_entries_, func_name, retired_entries_);
}

void FabricatorSchemaEntry::AddInOutFunction(const string &func_name) {
	lock_guard<mutex> lock(entry_lock_);
	custom_inout_functions_.insert(func_name);
	RetireErase(table_function_entries_, func_name, retired_entries_);
}

void FabricatorSchemaEntry::AddLateralFunction(const string &func_name) {
	lock_guard<mutex> lock(entry_lock_);
	custom_lateral_functions_.insert(func_name);
	RetireErase(table_function_entries_, func_name, retired_entries_);
}

void FabricatorSchemaEntry::AddCollectorFunction(const string &func_name) {
	lock_guard<mutex> lock(entry_lock_);
	custom_collector_functions_.insert(func_name);
	RetireErase(table_function_entries_, func_name, retired_entries_);
}

void FabricatorSchemaEntry::AddAggregateFunction(const string &func_name, bool spillable) {
	lock_guard<mutex> lock(entry_lock_);
	aggregate_functions_[func_name] = spillable;
	// Drop any cached entry so the signature is re-fetched (e.g. after a cache refresh).
	RetireErase(aggregate_function_entries_, func_name, retired_entries_);
}

void FabricatorSchemaEntry::AddMacro(const string &macro_name, const string &create_sql) {
	lock_guard<mutex> lock(entry_lock_);
	macros_[macro_name] = create_sql;
	// Drop any cached entry so a re-declared body is re-parsed (e.g. after a cache refresh).
	RetireErase(macro_entries_, macro_name, retired_entries_);
}

void FabricatorSchemaEntry::AddView(const string &view_name, const string &create_sql) {
	lock_guard<mutex> lock(entry_lock_);
	// ⚠ COLLISION IS REFUSED, NOT RESOLVED. A view and a table share ONE lookup (TABLE_ENTRY), so if both
	// carry this name one of them must win — and either winner is a WRONG ANSWER for whoever wanted the
	// other. The declaration is dropped and the name recorded, so the lookup can refuse while naming both
	// sides and the fix. Note the check is only as good as ENUMERATION: an ATTACH table_filter can hide a
	// table that still exists (filters bound enumeration, never targeted access), in which case the view
	// wins silently — an accepted limit, since establishing absence would cost a probe per declared view.
	if (table_types_.find(view_name) != table_types_.end()) {
		view_collisions_.insert(view_name);
		views_.erase(view_name);
		RetireErase(view_entries_, view_name, retired_entries_);
		return;
	}
	views_[view_name] = create_sql;
	// Drop any cached entry so a re-declared body is re-parsed (e.g. after a cache refresh).
	RetireErase(view_entries_, view_name, retired_entries_);
}

void FabricatorSchemaEntry::ClearTables() {
	lock_guard<mutex> lock(entry_lock_);
	table_types_.clear();
	RetireAll(entries_, retired_entries_);
	scalar_functions_.clear();
	RetireAll(function_entries_, retired_entries_);
	table_functions_.clear();
	custom_inout_functions_.clear();
	custom_lateral_functions_.clear();
	custom_collector_functions_.clear();
	aggregate_functions_.clear();
	macros_.clear();
	views_.clear();
	view_collisions_.clear();
	RetireAll(view_entries_, retired_entries_);
	RetireAll(table_function_entries_, retired_entries_);
	RetireAll(aggregate_function_entries_, retired_entries_);
	RetireAll(macro_entries_, retired_entries_);
	ClearChildTables();
}

// ⚠ THE NESTED SCHEMAS GO TOO, and this is the half that is easy to miss: a child entry owns its own
// table map, so a refresh that cleared only the parent would leave a nested table's STALE entry reachable
// through the very walk LookupEntry performs. The three invalidation methods below each recurse for the
// same reason. Children are reached OUTSIDE entry_lock_ (each child takes its own); child_schemas_ itself
// is guarded by the catalog's schema_lock_, which every caller of these methods already holds.
void FabricatorSchemaEntry::ClearChildTables() {
	for (auto &child : child_schemas_) {
		child.second->ClearTables();
	}
}

void FabricatorSchemaEntry::InvalidateEntryCache() {
	// Keep the discovered NAME lists (table_types_, scalar_functions_, …); drop only the materialized
	// entries so the next access re-fetches columns/rowid/return types from the (now committed) server state.
	lock_guard<mutex> lock(entry_lock_);
	RetireAll(entries_, retired_entries_);
	// Time-travel entries go too. A VERSION-keyed one is immutable so dropping it is merely wasteful, but
	// a TIMESTAMP-keyed one is not (a far-future instant resolves to a moving latest) — one rule for both.
	RetireAll(at_entries_, retired_entries_);
	RetireAll(function_entries_, retired_entries_);
	RetireAll(table_function_entries_, retired_entries_);
	RetireAll(aggregate_function_entries_, retired_entries_);
	// Macro bodies are declarations, not fetched server state, so re-parsing gains nothing — but the entries go
	// too, because they are handed out as raw pointers under the same graveyard contract as the rest and it is
	// cheaper to keep one rule than to reason about an exception.
	RetireAll(macro_entries_, retired_entries_);
	// Same reasoning for views — the BODY is a declaration and re-parsing gains nothing, but the entry also
	// caches a BINDING (ViewCatalogEntry::view_columns, what duckdb_columns()/DESCRIBE report), and that IS
	// fetched state: it describes the referenced tables' columns as they were. Dropping the entry is the
	// cheapest way to make a rolled-back or refreshed schema visible there too.
	RetireAll(view_entries_, retired_entries_);
	for (auto &child : child_schemas_) {
		child.second->InvalidateEntryCache();
	}
}

void FabricatorSchemaEntry::InvalidateMatching(const std::function<bool(const string &)> &matches) {
	// Like InvalidateEntryCache but scoped: drop only the materialized entries whose NAME matches. The name
	// lists are kept, so an ALTER'd object re-fetches its fresh schema on next access and a DROPped one
	// self-heals (its column re-fetch fails -> GetOrCreateEntry evicts it). Everything else stays warm.
	// The pattern is tried against the bare name AND the schema-qualified one (`a.b.t`), so it can be scoped to
	// one branch of a nested schema tree, where the bare name matches every same-named object in every branch. A
	// pattern that only names objects behaves exactly as before.
	const string prefix = StringUtil::Join(SchemaPathStrings(), ".") + ".";
	auto hit = [&](const string &name) { return matches(name) || matches(prefix + name); };
	lock_guard<mutex> lock(entry_lock_);
	RetireMatching(entries_, hit, retired_entries_);
	// ⚠ at_entries_ is keyed name+US+unit+US+value, so the caller's NAME predicate must be applied to the
	// name PART. Passing the composite key straight to `matches` would silently match nothing and leave a
	// time-travel entry describing a table that has since been ALTERed.
	RetireMatching(at_entries_,
	               [&](const string &key) { return hit(key.substr(0, key.find('\x1f'))); },
	               retired_entries_);
	RetireMatching(function_entries_, hit, retired_entries_);
	RetireMatching(table_function_entries_, hit, retired_entries_);
	RetireMatching(aggregate_function_entries_, hit, retired_entries_);
	RetireMatching(macro_entries_, hit, retired_entries_);
	RetireMatching(view_entries_, hit, retired_entries_);
	for (auto &child : child_schemas_) {
		child.second->InvalidateMatching(matches);
	}
}

// The cache key for a time-travel entry. US separators (0x1f) cannot occur in a SQL identifier or in the
// AT clause's rendered value, so no (name, unit, value) triple can collide with another.
static string AtEntryKey(const string &table_name, const string &unit, const string &value) {
	return table_name + "\x1f" + unit + "\x1f" + value;
}

// Carries a provider's column DEFAULT onto the catalog entry — LITERALS ONLY, and everything about this
// function is that restriction.
//
// ⚠⚠ A DEFAULT ON A ColumnDefinition IS NOT INERT METADATA: DuckDB's INSERT BINDER CONSUMES IT.
// bind_insert.cpp's ExpandDefaultExpression substitutes `column.DefaultValue().Copy()` for a column the
// statement OMITS, so the moment we report one, an INSERT stops sending nothing (leaving the provider to
// apply its own default) and starts sending DuckDB's copy of the provider's expression. For a literal the
// two are the same value. For `getdate()` it is the CLIENT's clock instead of the server's — a silently
// different row — and for a function DuckDB does not have it is a bind error on a statement that works
// today. There is no "report it but do not let the binder use it": display (duckdb_columns,
// pragma_table_info, the CREATE-SQL renderer) and semantics (bind_insert, bind_create_table, the Appender)
// read the SAME field.
//
// ⇒ accept ONLY a single CONSTANT expression. That is not a rule of ours: it is the line DuckDB itself
// draws — transform_alter_table.cpp splits ADD COLUMN … DEFAULT on ExpressionClass::CONSTANT, materialising
// anything else through an UPDATE rather than trusting it to be re-evaluated.
//
// ⚠ Withholding is SILENT and that is deliberate. An unreported default is a missing row in
// information_schema; a wrongly-substituted one is a wrong row in the table. Failing materialization over a
// default we cannot parse would be worse than either — it would make the TABLE unreadable — so a parse
// error is caught and dropped, exactly as an unmatched column comment is.
static void ApplyColumnDefault(ColumnDefinition &column, const string &text) {
	if (text.empty()) {
		return;
	}
	try {
		// no ClientContext in scope here; the builtin parser is 2.0's context-free entry point.
		auto default_parser = Parser::GetBuiltinParser();
		auto expressions = default_parser.ParseExpressionList(text);
		if (expressions.size() != 1 || expressions[0]->GetExpressionClass() != ExpressionClass::CONSTANT) {
			return; // a function, a cast, an operator — anything DuckDB would re-evaluate on our behalf
		}
		column.SetDefaultValue(std::move(expressions[0]));
	} catch (std::exception &) {
		// Not parseable as DuckDB SQL at all (a T-SQL CONVERT, a bracketed identifier, a sequence
		// reference). Nothing correct to report, and nothing here may throw.
	}
}

optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateEntry(ClientContext &context, const string &table_name,
                                                                 optional_ptr<BoundAtClause> at, bool enumerating) {
	unique_lock<mutex> lock(entry_lock_);
	// A name another transaction changed and has not committed (see pending_): enumeration skips it, and a
	// direct reference sees the state before — absent if it was created, otherwise described afresh,
	// neither taken from nor put into the shared cache, and never erased on a miss.
	bool foreign_pending = false;
	{
		auto pending = pending_.find(table_name);
		if (pending != pending_.end() && pending->second.owner != ActiveTxnId(context)) {
			if (enumerating || !pending->second.existed_before) {
				return nullptr;
			}
			foreign_pending = true;
		}
	}
	// A time-travel reference resolves against its OWN map: the entry it needs describes the table as of
	// that version, and putting it in entries_ would both shadow the latest one and leak into the
	// context-free Scan() overload, which walks entries_ directly.
	string at_unit, at_value, at_key;
	if (at) {
		at_unit = at->Unit().GetIdentifierName();
		at_value = at->GetValue().ToString();
		at_key = AtEntryKey(table_name, at_unit, at_value);
		auto at_cached = at_entries_.find(at_key);
		if (at_cached != at_entries_.end()) {
			return at_cached->second.get();
		}
	} else if (!foreign_pending) {
		auto cached = entries_.find(table_name);
		if (cached != entries_.end()) {
			return cached->second.get();
		}
	}
	// A name missing from the discovered list is NOT proof of absence, so it is fetched by name. Two reasons:
	// an object filter bounds ENUMERATION, never targeted access; and the list is a snapshot taken at ATTACH,
	// so a table another process created since then is real and missing from it. The second one returned
	// WRONG DATA: DuckLake creates its helper tables lazily (ducklake_inlined_delete_<id> on the first delete
	// of a flushed row, ducklake_inlined_data_<t>_<v> per schema version) and asks for them by name, so a
	// session attached before another process created one read deleted rows as live and updated rows twice
	// (docs/ducklake-catalog.md §11.8). A genuine absence throws in FetchTableSchema below and is treated as
	// not-found. The entry is cached in entries_ (fast repeat access) but NOT added to table_types_, so
	// enumeration (SHOW TABLES, duckdb_tables) still shows the discovered list until a refresh.

	// Open the table SESSION first (ABI v72): a cheap handle around the stateless definition (+ the AT
	// clause, which is part of the handle's identity — the AT entry's schema answer is the provider's own
	// as-of describe). Every crossing below rides it; the ENTRY takes ownership at construction, and this
	// guard closes it on every earlier exit (absence, a failed fetch) — TableClose is noexcept.
	struct TableHandleGuard {
		FabricatorHandle handle;
		~TableHandleGuard() {
			fabricator::TableClose(handle);
		}
		FabricatorHandle Release() {
			auto h = handle;
			handle = nullptr;
			return h;
		}
	};
	// ⚠⚠ THE LOCK IS RELEASED FOR THE PROVIDER CALLS BELOW. Holding it across them deadlocked parallel
	// transactions doing DDL (dbt's table swap at --threads > 1, 2026-11-03): enumerating in transaction A
	// described a table transaction B had created or renamed and not committed, so A's describe waited in
	// SQL Server for B — while B waited here, in the client, for this lock. SQL Server saw only an idle
	// session holding locks and the run hung forever. Without the lock B goes on and commits, and A's
	// describe returns. Two threads that both miss the same name each describe it; the first to come back
	// wins and the other's entry is dropped unused.
	lock.unlock();

	// Established absence, from EITHER crossing: forget the name everywhere and answer not-found.
	auto forget_absent = [&]() {
		lock_guard<mutex> relock(entry_lock_);
		auto pending = pending_.find(table_name);
		if (foreign_pending || (pending != pending_.end() && pending->second.owner != ActiveTxnId(context))) {
			return;
		}
		table_types_.erase(table_name);
		RetireErase(entries_, table_name, retired_entries_);
		RetireAtEntriesFor(at_entries_, table_name, retired_entries_);
	};

	// ⚠⚠ table_open MAY answer NOT_FOUND too. The ABI asks for a cheap open with no absence probe, and most
	// providers comply — but a provider whose GetTable resolves against a listing it already holds (Grist:
	// one /tables request per document) KNOWS the name is absent and says so there. That was harmless while
	// only DISCOVERED names were opened; since an undiscovered name is looked up by name (above), every
	// CREATE TABLE and DROP TABLE IF EXISTS on such a provider reaches this call with a name that does not
	// exist yet, and an uncaught absence here turned both into "table_open failed: … does not exist".
	FabricatorHandle opened = nullptr;
	try {
		opened = fabricator::TableOpen(handle_, SchemaPathStrings(), table_name, at_unit, at_value);
	} catch (fabricator::ObjectNotFoundException &) {
		forget_absent();
		return nullptr;
	}
	TableHandleGuard table_guard {opened};

	vector<string> names;
	vector<LogicalType> types;
	try {
		FetchTableSchema(context, handle_, table_guard.handle, names, types);
	} catch (fabricator::ObjectNotFoundException &) {
		// The discovered name is stale — the table no longer exists on the server
		// (e.g. dropped out-of-band via fabricator_exec). Treat it as not-found so
		// CREATE TABLE IF NOT EXISTS / OR REPLACE see "absent" instead of an error.
		//
		// ONLY established absence lands here (the provider returned FABRICATOR_NOT_FOUND). This used to
		// catch std::exception — every failure — so a table that merely could not be READ was erased from
		// the catalog and reported as "does not exist": its data intact, its name gone from enumeration
		// too, and the real cause (an incomplete Delta log naming the exact missing version, an expired
		// credential, a transient outage) discarded one frame after the provider produced it. A user given
		// "table does not exist" checks their spelling and their permissions; nothing about that search
		// leads to a missing commit file.
		forget_absent();
		return nullptr;
	}

	CreateTableInfo info(GetQualifiedName(Identifier(table_name)));
	for (idx_t i = 0; i < names.size(); i++) {
		info.columns.AddColumn(ColumnDefinition(Identifier(names[i]), types[i]));
	}

	// Row identity + provider virtual columns + the COMMENT ON read-back — ONE table_info crossing.
	auto identity = FetchTableInfo(table_guard.handle);

	// COMMENT ON read-back. Set BEFORE the entry is constructed because that is the only chance: DuckDB's
	// TableCatalogEntry constructor copies CreateTableInfo::comment into CatalogEntry::comment, and
	// duckdb_tables() reads the ENTRY. There is no later hook, which is why a comment cannot ride the lazy
	// table_stats entry the way row counts do.
	if (identity.has_comment) {
		info.comment = Value(identity.comment);
	}
	// Matched CASE-INSENSITIVELY, and an unmatched name is IGNORED rather than an error: a provider may
	// legitimately report a comment for a column this entry's schema does not have — a pending ALTER in the
	// open transaction, or a column mapping whose logical name differs. Refusing there would make a stale
	// comment break table materialization, which is far worse than a missing comment.
	for (auto &pair : identity.column_comments) {
		for (idx_t i = 0; i < names.size(); i++) {
			if (StringUtil::CIEquals(names[i], pair.first)) {
				info.columns.GetColumnMutable(LogicalIndex(i)).SetComment(Value(pair.second));
				break;
			}
		}
	}
	// Column DEFAULT read-back — same matching rule, but a MUCH narrower filter, and the filter is the point.
	for (auto &pair : identity.column_defaults) {
		for (idx_t i = 0; i < names.size(); i++) {
			if (StringUtil::CIEquals(names[i], pair.first)) {
				ApplyColumnDefault(info.columns.GetColumnMutable(LogicalIndex(i)), pair.second);
				break;
			}
		}
	}

	// Resolve row-identity columns (PK / smallest unique index) to column indices.
	auto &rowid_names = identity.rowid_columns;
	vector<idx_t> rowid_indices;
	for (auto &rowid_name : rowid_names) {
		for (idx_t i = 0; i < names.size(); i++) {
			if (StringUtil::CIEquals(names[i], rowid_name)) {
				rowid_indices.push_back(i);
				break;
			}
		}
	}

	// A rowid name that resolves to no user column is a VIRTUAL rowid: a provider-supplied row identity that
	// is not part of the visible schema (the Delta catalog's stable `_metadata.row_id`). SQL Server's rowid is
	// always real PK/unique columns, so they all resolve and this branch never triggers there.
	vector<string> virtual_rowid_columns;
	if (!rowid_names.empty() && rowid_indices.empty()) {
		virtual_rowid_columns = rowid_names; // none resolved as a user column => treat all as virtual
	} else if (rowid_indices.size() != rowid_names.size()) {
		rowid_indices.clear(); // a partial/mixed resolution is a bad key — disable rowid rather than risk it
	}

	LogicalType rowid_type = LogicalType::BIGINT;
	if (rowid_indices.size() == 1) {
		rowid_type = types[rowid_indices[0]];
	} else if (rowid_indices.size() > 1) {
		child_list_t<LogicalType> children;
		for (auto idx : rowid_indices) {
			children.push_back(make_pair(Identifier(names[idx]), types[idx]));
		}
		rowid_type = LogicalType::STRUCT(std::move(children));
	} else if (virtual_rowid_columns.size() > 1) {
		// Compound virtual key (not used by the Delta provider, which has a single BIGINT row id) — STRUCT
		// of BIGINTs keyed by the virtual names.
		child_list_t<LogicalType> children;
		for (auto &vn : virtual_rowid_columns) {
			children.push_back(make_pair(Identifier(vn), LogicalType::BIGINT));
		}
		rowid_type = LogicalType::STRUCT(std::move(children));
	}

	// Provider-declared VIRTUAL columns (queryable by name, excluded from SELECT *) — e.g. the Delta
	// catalog's stable __delta_row_id / __delta_row_commit_version on row-tracking tables under
	// native_read. An unknown declared type is skipped rather than guessed.
	vector<std::pair<string, LogicalType>> provider_virtual_columns;
	for (auto &vc : identity.virtual_columns) {
		LogicalType vt;
		if (vc.second == "BIGINT") {
			vt = LogicalType::BIGINT;
		} else if (vc.second == "INTEGER") {
			vt = LogicalType::INTEGER;
		} else if (vc.second == "VARCHAR") {
			vt = LogicalType::VARCHAR;
		} else if (vc.second == "DOUBLE") {
			vt = LogicalType::DOUBLE;
		} else {
			continue;
		}
		provider_virtual_columns.emplace_back(vc.first, std::move(vt));
	}

	auto entry = make_uniq<FabricatorTableEntry>(catalog, *this, info, table_guard.Release(),
	                                           std::move(rowid_indices), std::move(rowid_type),
	                                           std::move(virtual_rowid_columns),
	                                           std::move(provider_virtual_columns));
	lock.lock();
	if (foreign_pending) {
		// handed out as a raw pointer like every entry, so it lives in the graveyard rather than the cache
		auto &ref = *entry;
		retired_entries_.push_back(std::move(entry));
		return &ref;
	}
	if (at) {
		auto raced = at_entries_.find(at_key);
		if (raced != at_entries_.end()) {
			return raced->second.get();
		}
		auto &ref = *entry;
		at_entries_[at_key] = std::move(entry);
		return &ref;
	}
	auto raced = entries_.find(table_name);
	if (raced != entries_.end()) {
		return raced->second.get();
	}
	auto &ref = *entry;
	entries_[table_name] = std::move(entry);
	return &ref;
}

// -----------------------------------------------------------------------------
// Scalar functions (Phase 3 + the ABI v80 bind session). A scalar call is BOUND per call site
// (scalarfn_bind -> a managed binding) and then EXECUTED per chunk over that binding (scalarfn_execute),
// mirroring tablefn_bind / tablefn_execute / tablefn_close. Binding buys two things a stateless execute
// could not express: a result type that depends on the call's constant arguments, and somewhere for the
// provider to park work done once instead of per chunk.
// -----------------------------------------------------------------------------

// Identity carried on the ScalarFunction's function_info — the bind callback is a RAW function pointer and
// cannot capture (the same reason FabricatorAggregateFunctionInfo exists).
struct FabricatorScalarFunctionInfo : public ScalarFunctionInfo {
	FabricatorHandle handle = nullptr;
	//! The function's schema, outermost first (ABI v97); EMPTY for a global (connection-free) function.
	vector<string> schema_path;
	string func;
	vector<string> arg_names;
	//! Position of the declared VARARGS tail, or INVALID_INDEX. Needed at BIND because a variadic call is
	//! wider than the declaration, so both the marshal TYPE and the column NAME of a tail argument have to be
	//! derived rather than looked up.
	idx_t varargs_index = DConstants::INVALID_INDEX;
};

// Refcounted holder for the managed scalar binding; its destructor calls scalarfn_close at plan teardown
// (best-effort, idempotent). Mirrors AggSessionHolder — and it must be REFCOUNTED rather than owned
// outright, because FunctionData::Copy is called for a bound expression and every copy addresses the SAME
// managed binding.
struct ScalarBindingHolder {
	FabricatorHandle binding = nullptr;
	~ScalarBindingHolder() {
		fabricator::ScalarFnClose(binding);
	}
};

struct FabricatorScalarBindData : public FunctionData {
	shared_ptr<ScalarBindingHolder> holder;
	//! The argument column names THIS call site marshals under — resolved at bind, because a tail argument
	//! written `name := expr` is named by its alias and the registration-time declaration cannot know it.
	//! ⚠ Bind and execute MUST agree on these: the managed side reads some columns by name, so a disagreement
	//! is a wrong column rather than an error.
	vector<string> arg_names;

	unique_ptr<FunctionData> Copy() const override {
		auto c = make_uniq<FabricatorScalarBindData>();
		c->holder = holder;
		c->arg_names = arg_names;
		return std::move(c);
	}
	bool Equals(const FunctionData &other_p) const override {
		return holder == other_p.Cast<FabricatorScalarBindData>().holder;
	}
};

// Bind one scalar call site: fold whatever arguments are constant, cross them to the provider, adopt the
// result type it reports, and keep the binding for the exec callback.
//
// ⚠ A SCALAR'S ARGUMENTS NEED NOT BE CONSTANT — unlike a table function's, which DuckDB pre-evaluates
// into TableFunctionBindInput::inputs. Here we are handed argument EXPRESSIONS, so we fold what we can and
// tell the provider WHICH slots are real via the mask; an unfoldable slot carries a NULL placeholder that
// must not be mistaken for an explicit NULL literal.
// =============================================================================
// VARIADIC parameters (`fabricator.param_style = "varargs"` => FabricatorParamStyle::VARARGS)
//
// DuckDB carries variadics as ONE type on `SimpleFunction::varargs`, shared by scalar / table / aggregate:
// `arguments` is the FIXED PREFIX and therefore the MINIMUM arity, and every argument beyond it must
// implicitly cast to `varargs` (function_binder.cpp `BindVarArgsFunctionCost`). There is NO maximum, and
// overload resolution costs a variadic candidate like any other, so a fixed-arity overload still wins.
//
// A declaration's variadic field is therefore NOT one of `tf.arguments` — it names the TAIL'S TYPE. Two
// structural rules are enforced rather than reinterpreted (see FabricatorVarArgsIndex).
//
// ⚠ THE PART THAT IS EASY TO MISS: every args marshal in this file initializes a DataChunk from the
// DECLARED types and then loops the SUPPLIED values. For a variadic call there are MORE values than
// declared types, so each marshal has to be widened to the actual call — FabricatorExpandVarArgs does it.
// =============================================================================

//! The index of the declared VARARGS parameter, or DConstants::INVALID_INDEX when the function is not
//! variadic. Throws on a malformed declaration, naming the function and the offending parameter.
static idx_t FabricatorVarArgsIndex(const string &func_name, const vector<string> &names,
                                    const vector<FabricatorParamStyle> &styles) {
	idx_t found = DConstants::INVALID_INDEX;
	for (idx_t i = 0; i < names.size(); i++) {
		auto style = i < styles.size() ? styles[i] : FabricatorParamStyle::POSITIONAL;
		if (style == FabricatorParamStyle::VARARGS) {
			if (found != DConstants::INVALID_INDEX) {
				throw InvalidInputException("Fabricator: function \"%s\" declares more than one variadic tail "
				                            "(\"%s\"); DuckDB carries exactly one varargs type per function",
				                            func_name, names[i]);
			}
			found = i;
			continue;
		}
		if (found != DConstants::INVALID_INDEX && style != FabricatorParamStyle::NAMED) {
			throw InvalidInputException(
			    "Fabricator: function \"%s\" declares \"%s\" after its variadic tail. The tail must be the LAST "
			    "positional parameter — every argument past the declared ones belongs to it, so a positional "
			    "parameter following it can never be filled",
			    func_name, names[i]);
		}
	}
	return found;
}

//! The DuckDB type of a variadic tail. SQLNULL is this protocol's "accept any value" sentinel and maps to
//! ANY — which is also what makes DuckDB insert NO cast, so each argument arrives as its own runtime type.
//! That is the whole point of a HETEROGENEOUS tail (a homogeneous one is better served by a LIST argument).
static LogicalType FabricatorVarArgsType(const LogicalType &declared) {
	return declared.id() == LogicalTypeId::SQLNULL ? LogicalType::ANY : declared;
}

//! The name of the i-th ACTUAL argument of a (possibly variadic) call: the fixed prefix keeps its declared
//! name, and each tail argument is `<tail>_<k>` with k from 0. Subsumes the historical `arg<i>` fallback for
//! a call wider than its declaration, which is what a variadic call always is.
static string FabricatorArgName(const vector<string> &decl_names, idx_t varargs_index, idx_t i) {
	if (varargs_index != DConstants::INVALID_INDEX && varargs_index < decl_names.size() && i >= varargs_index) {
		return decl_names[varargs_index] + "_" + to_string(i - varargs_index);
	}
	return i < decl_names.size() ? decl_names[i] : "arg" + to_string(i);
}

//! The name of the i-th ACTUAL argument AT THIS CALL SITE: as FabricatorArgName, except that a TAIL argument
//! written `name := expr` is called `name`.
//!
//! ⚠⚠ THE NAME SURVIVES AS THE ARGUMENT'S ALIAS, which is the only reason this is possible.
//! Transformer::TransformNamedArg rewrites `name := expr` into `expr` with SetAlias(name) — so for a SCALAR
//! the argument stays POSITIONAL and the name is carried on the expression. DuckDB's own struct_pack reads
//! it the same way, which is what makes `struct_pack(a := 1)` a STRUCT(a …).
//!
//! ⚠ TAIL SLOTS ONLY, deliberately. A declared parameter must keep its DECLARED name because the managed
//! side reads those BY NAME (FluidValueModel.ArgColumn(args, "template")); letting `foo := '…'` rename the
//! template slot would break that read at a distance. A tail name is positional-fallback anyway, so an alias
//! is strictly better information there.
//!
//! ⚠ It does NOT make a named argument reorder — `f(a := 1, 2)` still binds 1 first, because DuckDB
//! discarded the name for dispatch long before this. That asymmetry is DuckDB's, not ours, and cannot be
//! fixed here: a built-in scalar behaves identically (`upper(zzz := 'a')` returns 'A').
static string FabricatorCallArgName(const vector<string> &decl_names, idx_t varargs_index, idx_t i,
                                    const Expression &arg) {
	if (varargs_index != DConstants::INVALID_INDEX && i >= varargs_index && arg.HasAlias()) {
		return arg.GetAlias().GetIdentifierName();
	}
	return FabricatorArgName(decl_names, varargs_index, i);
}

//! Refuses a variadic tail on a function kind that cannot carry one — AGGREGATES only, now that scalar,
//! table, sqlgen, in-out/collector and lateral all take one. Their state/update/combine marshal was never
//! examined for a per-call-site width, and DuckDB's AggregateFunction carries the same `varargs` field, so
//! this is "unexamined", not "impossible".
//! ⚠ Doing NOTHING is worse than an error rather than merely less helpful: with no case for it, a VARARGS
//! field falls through to the positional branch and silently becomes an ordinary ANY argument — a function
//! whose documented call syntax then does not work, and whose declaration looks honoured.
static void FabricatorRefuseVarArgs(const string &func_name, const char *kind, const vector<string> &names,
                                    const vector<FabricatorParamStyle> &styles) {
	for (idx_t i = 0; i < names.size(); i++) {
		if (i < styles.size() && styles[i] == FabricatorParamStyle::VARARGS) {
			throw InvalidInputException("Fabricator: function \"%s\" declares the variadic tail \"%s\", which "
			                            "a %s function cannot take — its per-call state marshal has no "
			                            "per-call-site width",
			                            func_name, names[i], kind);
		}
	}
}

// DuckDB 2.0 moved a function DEFINITION's declared parameter types onto its FunctionSignature: there is no
// `arguments` vector and no `varargs` field any more (those names now belong to the BOUND form,
// BoundSimpleFunction). This answers the one question every call site here asks — "what type did the
// function DECLARE for slot i" — and reproduces the OLD contract exactly: the leading non-variadic
// parameters are the fixed prefix (the old `arguments`), and everything past it takes the VAR_POSITIONAL
// parameter's type (the old `varargs`). INVALID means "declared nothing for this slot".
static LogicalType FabricatorDeclaredArgType(const FunctionSignature &sig, idx_t i) {
	auto &params = sig.GetParameters();
	idx_t fixed = 0;
	while (fixed < params.size() && params[fixed].GetKind() != FunctionParameterKind::VAR_POSITIONAL) {
		fixed++;
	}
	if (i < fixed) {
		return params[i].GetType();
	}
	auto tail = sig.GetArgs();
	return tail ? tail->GetType() : LogicalType(LogicalTypeId::INVALID);
}


//! Widens a declared (names, types) pair to the ACTUAL positional width of a variadic call, given the
//! supplied values. A NON-VARIADIC function comes back byte-identical to its declaration, so callers need
//! no second branch.
//! ⚠ A variadic one comes back at the CALL's width, which for a call supplying NO tail arguments is the
//! prefix ALONE — one entry SHORTER than the declaration, because the tail slot names a TYPE rather than an
//! argument. That is what the marshal needs (its values are the call's), not what the declaration says.
static void FabricatorExpandVarArgs(idx_t varargs_index, const vector<string> &decl_names,
                                    const vector<LogicalType> &decl_types, const vector<Value> &values,
                                    vector<string> &out_names, vector<LogicalType> &out_types) {
	// ⚠ A SQLNULL-DECLARED slot takes the VALUE'S OWN TYPE, in the prefix exactly as in the tail. The
	// sentinel means "accept any value" and is REGISTERED as ANY, so DuckDB inserts no cast and the runtime
	// type is the only thing the marshal can use. Resolving only the tail is what made fluid_query's
	// positional `params` bag unusable: the slot stayed SQLNULL, so the marshal's DefaultCastAs failed with
	// "Unimplemented type for cast (STRUCT(who VARCHAR) -> NULL)". An UNTYPED NULL leaves it SQLNULL, which
	// is deliberate — FixNullTypedChildren carries that across, and "you passed an untyped NULL" is
	// information a bind may want.
	auto resolve = [](const LogicalType &declared, const Value &v) {
		return declared.id() == LogicalTypeId::SQLNULL ? v.type() : declared;
	};
	out_names.clear();
	out_types.clear();
	if (varargs_index == DConstants::INVALID_INDEX) {
		out_names = decl_names;
		out_types = decl_types;
		for (idx_t i = 0; i < out_types.size() && i < values.size(); i++) {
			out_types[i] = resolve(out_types[i], values[i]);
		}
		return;
	}
	auto tail_type = FabricatorVarArgsType(decl_types[varargs_index]);
	for (idx_t i = 0; i < values.size(); i++) {
		out_names.push_back(FabricatorArgName(decl_names, varargs_index, i));
		if (i < varargs_index) {
			out_types.push_back(resolve(decl_types[i], values[i]));
			continue;
		}
		// An ANY tail keeps the supplied value's OWN type — DuckDB inserted no cast, so the runtime type is
		// what the managed side must be handed. A concrete tail has already been cast to its declared type.
		out_types.push_back(tail_type.id() == LogicalTypeId::ANY ? values[i].type() : tail_type);
	}
}

// 2.0: the bind callback takes ONE input struct instead of (context, function, arguments). The three
// values are pulled out here so the body below is unchanged.
static unique_ptr<FunctionData> FabricatorScalarBind(BindScalarFunctionInput &input) {
	auto &context = input.GetClientContext();
	auto &bound_function = input.GetBoundFunction();
	auto &arguments = input.GetArguments();
	auto &info = bound_function.GetExtraFunctionInfo().Cast<FabricatorScalarFunctionInfo>();

	// ⚠⚠ THE AMBIENTS (txn + host-FS opener) ARE DELIBERATELY *NOT* ESTABLISHED HERE, and this is the one
	// place a scalar bind differs from every other bind in the tree. Do NOT "fix" it by adding
	// FabricatorSetActiveTxn — that was tried, and it SEGFAULTED the process.
	//
	// Every other bind (sqlgen, tablefn, the ALTER paths) is the bind of a statement's OWN source, so pushing
	// the calling context as the ambient opener is exactly right. A SCALAR binds wherever it is CALLED —
	// including inside a nested host query that some OUTER operation is running while IT holds the ambient.
	// The recluster is precisely that shape: OPTIMIZE issues a host query whose ORDER BY calls hilbert_index,
	// and the outer Delta write keeps doing host-FS IO afterwards. Setting the ambient to the INNER
	// connection's ClientContext leaves that outer IO resolving a context that is gone — the dangling-opener
	// use-after-free this codebase has paid for twice before (table_stats, RollbackTransaction).
	//
	// MEASURED, with the call as the only variable: verify_delta_clustered_optimize crashed at
	// `OPTIMIZE main.c1` (exit 127, and 139 — SIGSEGV — on its accumulated leg) with the call present, and
	// passes 147 assertions without it; a shell repro flipped the same way.
	//
	// Nothing needs it today, by construction rather than by luck: a discovered SQL UDF takes the DEFAULT
	// binding, which resolves nothing at bind (that is what the "declared type stands" sentinel is for), and
	// every custom scalar we ship is pure compute. If a provider ever does need its connection at bind, the
	// fix is a MANAGED-side scope that pushes and RESTORES the ambient (the InterruptScope shape) — the host
	// cannot restore it, because the ambient lives in an AsyncLocal the host can only overwrite.

	vector<LogicalType> arg_types;
	vector<string> arg_names;
	vector<Value> arg_values;
	string arg_constant;
	for (idx_t i = 0; i < arguments.size(); i++) {
		auto &arg = *arguments[i];
		// A still-unresolved prepared-statement parameter can neither be folded nor typed, so the whole bind
		// must be DEFERRED: PREPARE p AS SELECT f(?) cannot yet know what f returns. This is the mechanism
		// DuckDB provides for exactly that (getvariable / strptime throw it too); without it the parameter
		// would silently arrive as an UNKNOWN-typed placeholder and be reported as a runtime slot.
		if (arg.HasParameter() || arg.GetReturnType().id() == LogicalTypeId::UNKNOWN) {
			throw ParameterNotResolvedException();
		}
		// Marshal as the DECLARED parameter type wherever that is concrete. DuckDB is about to insert
		// exactly that cast (CastToFunctionArguments runs immediately after this bind returns), so using it
		// makes the bind's view of an argument AGREE with the batch execute will see, instead of differing by
		// a cast. It also keeps an untyped NULL literal off the SQLNULL path below: `f(NULL, …)` against a
		// declared VARCHAR parameter is a VARCHAR null here, exactly as at execute. Where the parameter is
		// ANY there is no cast, so the expression's own type is what execute sees too.
		LogicalType marshal_type = arg.GetReturnType();
		// One lookup now covers both the fixed prefix and the VARIADIC tail: past the prefix there is no
		// per-slot type to read and the cast DuckDB is about to insert targets the tail's type instead.
		// An ANY declaration gets no cast either way, so the expression's own type is what execute sees.
		// a BOUND function points at its DEFINITION; the signature lives there.
		auto declared = FabricatorDeclaredArgType(bound_function.GetDefinition()->GetSignature(), i);
		if (declared.id() != LogicalTypeId::ANY && declared.id() != LogicalTypeId::INVALID) {
			marshal_type = declared;
		}
		bool folded = false;
		Value value(marshal_type); // NULL placeholder for a runtime expression
		if (arg.IsFoldable()) {
			try {
				value = ExpressionExecutor::EvaluateScalar(context, arg).DefaultCastAs(marshal_type);
				folded = true;
			} catch (std::exception &) {
				// Folding a constant expression can itself fail (1/0), and so can casting it to the declared
				// type. Neither is a bind failure — DuckDB's own constant-folding rule swallows such errors
				// and leaves the expression to be evaluated at execution, so we report the slot as runtime
				// and let the failure surface exactly where it does today.
				folded = false;
				value = Value(marshal_type);
			}
		}
		arg_types.push_back(marshal_type);
		arg_names.push_back(FabricatorCallArgName(info.arg_names, info.varargs_index, i, arg));
		arg_constant.push_back(folded ? '1' : '0');
		arg_values.push_back(std::move(value));
	}

	auto properties = fabricator::BoundaryClientProperties(context);
	auto holder = make_shared_ptr<ScalarBindingHolder>();

	// The resolved result type arrives as a BARE ArrowSchema, read with ReadArrowSchema — the same carrier
	// and the same reader the declared-side get_function_return_schema uses, so extension types (VARIANT)
	// import identically.
	//
	// ⚠ NOT tablefn_bind's zero-row STREAM, and the difference is not cosmetic: reading a stream's schema
	// goes through PopulateReturnSchema, which SETS THE AMBIENT HOST-FS OPENER. A scalar binds wherever it is
	// called — including inside a host query that is itself doing host-FS IO, e.g. OPTIMIZE's recluster —
	// where clobbering that ambient killed the process outright (measured: verify_delta_clustered_optimize,
	// exit 127 with no output, at `OPTIMIZE main.c1`). A table function binds as the statement's own source,
	// so it never sits underneath someone else's IO.
	ArrowSchema result_schema {};
	std::memset(&result_schema, 0, sizeof(result_schema));
	if (arg_types.empty()) {
		// Zero-argument scalar: pass NO stream rather than an empty one. A zero-FIELD Arrow schema cannot
		// cross the C interface in EITHER direction (Apache.Arrow throws on 'fields'), which is the same
		// reason the exec callback sends a throwaway column and tablefn_bind passes nullptr here.
		holder->binding = fabricator::ScalarFnBind(info.handle, info.schema_path, info.func, nullptr,
		                                           arg_constant, MakeCallContext(context), result_schema);
	} else {
		DataChunk chunk;
		chunk.Initialize(Allocator::DefaultAllocator(), arg_types);
		for (idx_t c = 0; c < arg_values.size(); c++) {
			chunk.SetValue(c, 0, arg_values[c]);
		}
		chunk.SetCardinality(1);
		auto extension_types = ArrowTypeExtensionData::GetExtensionTypes(context, arg_types);
		ArrowAppender appender(arg_types, 1, properties, extension_types);
		appender.Append(chunk, 0, 1, 1);
		ArrowArray array = appender.Finalize();
		// ⚠ Only an ANY-declared parameter can still be SQLNULL here (a concrete one was cast above), which
		// is why this is reachable at all. Patch it rather than dropping the argument: "you passed an
		// untyped NULL" is exactly the kind of thing a bind resolving a result type needs to know.
		fabricator::FixNullTypedChildren(array, arg_types);
		fabricator::ArrowProducer producer(arg_types, arg_names, properties);
		producer.AddBatch(array);
		producer.Finish();
		holder->binding = fabricator::ScalarFnBind(info.handle, info.schema_path, info.func, producer.Stream(),
		                                           arg_constant, MakeCallContext(context), result_schema);
	}

	vector<LogicalType> result_types;
	vector<string> result_names;
	fabricator::ReadArrowSchema(context, result_schema, result_types, result_names);
	if (result_types.size() != 1) {
		throw BinderException("fabricator scalar function \"%s\" bound %llu result columns; exactly one is required",
		                      info.func, (uint64_t)result_types.size());
	}
	// The UNRESOLVED sentinel means "my result is the function's DECLARED type" — which the registered
	// function already carries, so leaving it alone is the whole handling. That is what lets the default
	// binding cost NOTHING: it does not have to re-derive (or re-fetch from the server) a type the host
	// resolved once when it materialized the catalog entry.
	if (result_types[0].id() != LogicalTypeId::SQLNULL && result_types[0].id() != LogicalTypeId::ANY) {
		bound_function.SetReturnType(result_types[0]);
	}
	if (bound_function.GetReturnType().id() == LogicalTypeId::ANY) {
		// Neither the declaration nor the bind produced a type. Refuse HERE, naming the function: an
		// unresolved ANY flowing onward gets no further validation (CheckTemplateTypesResolved guards only
		// TEMPLATE) and would fail far from its cause.
		throw BinderException(
		    "fabricator scalar function \"%s\" declares no return type and its bind did not resolve one",
		    info.func);
	}

	auto bind_data = make_uniq<FabricatorScalarBindData>();
	bind_data->holder = std::move(holder);
	// Carried so EXECUTE marshals under the same names BIND resolved — a tail argument's alias is a property
	// of the call site, which the registration-time declaration the exec lambda captured cannot know.
	bind_data->arg_names = std::move(arg_names);
	return std::move(bind_data);
}

// Builds a ScalarFunction bound per call site by FabricatorScalarBind and executed per chunk over that
// binding: the callback marshals the arg chunk to Arrow, runs the UDF over the bridge (scalarfn_execute on
// the binding — which the bind resolved against `handle`, 0 for a connection-free GLOBAL scalar where the C#
// side resolves by name against the global registry), and ingests the single-column result. Shared by
// catalog-bound scalar UDFs (GetOrCreateScalarFunction) and load-time global scalars
// (RegisterFabricatorGlobalFunctions).
//
// `return_type` is the function's DECLARED type, used only to register the entry (so catalog listings and
// overload displays are accurate). SQLNULL there is the UNRESOLVED sentinel => registered as ANY and the
// bind MUST supply a type. Either way the bind's answer is what the call site uses.
static ScalarFunction BuildFabricatorScalarFunction(FabricatorHandle handle, const vector<string> &schema_path,
                                                  const string &fn_name, vector<LogicalType> arg_types,
                                                  vector<string> arg_names, LogicalType return_type,
                                                  bool is_volatile,
                                                  idx_t varargs_index = DConstants::INVALID_INDEX) {
	scalar_function_t exec = [arg_names, varargs_index](DataChunk &args, ExpressionState &state, Vector &result) {
		auto &ctx = state.GetContext();
		idx_t row_count = args.size();

		// The binding was resolved once, at bind, and is reused for every chunk. It rides the bound
		// expression's FunctionData, which is the only channel a non-capturing-identity exec has — and it is
		// also where THIS call site's argument names live, so it has to be read before they are used.
		auto &func_expr = state.expr.Cast<BoundFunctionExpression>();
		auto &bind_data = func_expr.BindInfo()->Cast<FabricatorScalarBindData>();

		// Marshal the arg chunk -> a one-batch Arrow stream using the chunk's ACTUAL column types (not the
		// declared signature): for a SQLNULL-sentinel ("accept any value") param declared as ANY, DuckDB passes
		// the value UNCAST, so the runtime type (a STRUCT, a VARCHAR, …) is what must be appended. For a
		// concrete-typed param DuckDB has already cast to the declared type, so this equals the signature.
		auto actual_types = args.GetTypes();
		// Name the ACTUAL columns, not the declared ones: a VARIADIC call is wider than its declaration, and
		// the producer pairs names with types positionally — a short name list would misdescribe the batch.
		//
		// ⚠⚠ FROM THE BIND DATA when it describes this call, not recomputed: a TAIL argument written
		// `name := expr` is named by its ALIAS, which only the bind saw. Recomputing from the captured
		// DECLARATION would name it `<tail>_<k>` here and `name` there, and the managed side reads some
		// columns BY NAME — so the two must not be allowed to disagree. The declaration is the fallback for
		// any shape whose bind data does not describe the chunk.
		vector<string> marshal_names;
		if (bind_data.arg_names.size() == actual_types.size()) {
			marshal_names = bind_data.arg_names;
		} else {
			for (idx_t c = 0; c < actual_types.size(); c++) {
				marshal_names.push_back(FabricatorArgName(arg_names, varargs_index, c));
			}
		}

		// ── ZERO-ARGUMENT SCALAR: send one throwaway column ──────────────────────────────────────────
		// Apache.Arrow (23.0.0) cannot represent a zero-FIELD schema across the C interface in EITHER
		// direction — export AND import both raise ArgumentNullException('fields'); measured with positive
		// controls. `ArrowSchemaExport` hand-builds the empty struct for the EXPORT half, which is all a
		// zero-argument TABLE function needs (the host simply passes no args stream). A SCALAR's arg batch
		// crosses the OTHER way, so a 0-column batch would fail on IMPORT inside the bridge.
		//
		// Nothing about the row COUNT is the problem — a 0-column Arrow array carries its length perfectly
		// well, and exporting one works. (An older note here claimed zero-argument scalars were impossible
		// "because the arg batch is also how row count crosses". That reason was wrong; it is purely the
		// SCHEMA that cannot cross.) So marshal one throwaway column of `row_count` rows. The managed side
		// reads only its DECLARED parameters — none — and takes the count from the batch length, so it needs
		// no knowledge of this column.
		const bool zero_arg = actual_types.empty();
		if (zero_arg) {
			actual_types.push_back(LogicalType::BOOLEAN);
			marshal_names.push_back("__fabricator_rows");
		}

		auto properties = fabricator::BoundaryClientProperties(ctx);
		auto extension_types = ArrowTypeExtensionData::GetExtensionTypes(ctx, actual_types);
		ArrowAppender appender(actual_types, row_count, properties, extension_types);
		if (zero_arg) {
			// `args` has no columns to append from; build the placeholder. DuckDB sets the cardinality of the
			// argument chunk even when it has no columns (execute_function.cpp — SetCardinality is outside the
			// children loop), so `row_count` above is the true row count.
			DataChunk rows;
			rows.Initialize(Allocator::Get(ctx), actual_types, MaxValue<idx_t>(row_count, 1));
			// 2.0: a constant Reference declares how many rows it covers.
			rows.data[0].Reference(Value::BOOLEAN(false), count_t(MaxValue<idx_t>(row_count, 1)));
			rows.data[0].Flatten(row_count);
			rows.SetCardinality(row_count);
			appender.Append(rows, 0, row_count, row_count);
		} else {
			appender.Append(args, 0, row_count, row_count);
		}
		ArrowArray array = appender.Finalize();
		// ⚠ Reachable whenever an ANY-declared parameter is handed an untyped NULL literal —
		// `fabricator_render('tpl', NULL)` failed this way long before the bind session existed, and no suite
		// covered it (the one NULL in the suites sat in a VARCHAR-declared position, which DuckDB casts).
		fabricator::FixNullTypedChildren(array, actual_types);

		fabricator::ArrowProducer producer(actual_types, marshal_names, properties);
		producer.AddBatch(array);
		producer.Finish();

		ArrowArrayStream out;
		std::memset(&out, 0, sizeof(out));
		fabricator::ScalarFnExecute(bind_data.holder->binding, *producer.Stream(), MakeCallContext(ctx), out);

		// Single-column, row_count-row result -> the output vector (matching offsets).
		fabricator::ArrowStreamReader reader(ctx, out);
		DataChunk chunk;
		chunk.Initialize(Allocator::Get(ctx), reader.Types());
		idx_t offset = 0;
		while (offset < row_count) {
			chunk.Reset();
			reader.Read(chunk);
			idx_t got = chunk.size();
			if (got == 0) {
				break; // defensive: backend returned fewer rows than requested
			}
			VectorOperations::Copy(chunk.data[0], result, got, 0, offset);
			offset += got;
		}
	};

	// Signature: a SQLNULL-typed param is the "accept any value" sentinel (no Arrow type for ANY) → register it
	// as LogicalType::ANY so DuckDB passes any literal (a STRUCT, a VARCHAR, …) UNCAST; the exec marshals the
	// runtime type. Same marker the table/proc named-param path uses (e.g. daxeval's params bag).
	vector<LogicalType> sig_types;
	for (idx_t i = 0; i < arg_types.size(); i++) {
		if (i == varargs_index) {
			continue; // the tail names a TYPE, not an argument slot — it becomes fn.varargs below
		}
		sig_types.push_back(arg_types[i].id() == LogicalTypeId::SQLNULL ? LogicalType::ANY : arg_types[i]);
	}
	// An UNRESOLVED declared return (the SQLNULL sentinel) registers as ANY — the same mapping the
	// parameters above use for "accept anything", and the placeholder upstream uses for a bind-resolved
	// return type (getvariable). FabricatorScalarBind then refuses if it is still unresolved after the bind.
	if (return_type.id() == LogicalTypeId::SQLNULL) {
		return_type = LogicalType::ANY;
	}
	// ⚠⚠ 2.0: THE PARAMETERS ARE DECLARED BY NAME, AS `STANDARD` — DO NOT GO BACK TO THE TYPES-ONLY CTOR.
	// That ctor names them `col0`, `col1`, … and marks them POSITIONAL_ONLY, which 2.0 ENFORCES: a caller
	// writing `fluid_render('tpl', params := {...})` is then refused with *"No function matches … Candidate
	// functions: fluid_render(col0 VARCHAR, col1 ANY, /)"*, and that spelling is the documented surface and
	// is what our own generated macros use. `STANDARD` is 2.0's positional-OR-keyword kind (Python's), which
	// is the 1.5 behaviour plus a real name in `duckdb_functions().parameters`.
	// ⚠ An argument the provider did not NAME stays positional-only — a name that was never declared must
	// not become callable, and `AddParameter(type)` is exactly that fallback.
	FunctionSignature sig;
	idx_t sig_pos = 0;
	for (idx_t i = 0; i < arg_types.size(); i++) {
		if (i == varargs_index) {
			continue;
		}
		if (sig_pos < arg_names.size() && !arg_names[sig_pos].empty()) {
			sig.AddParameter(Identifier(arg_names[sig_pos]), sig_types[sig_pos]);
		} else {
			sig.AddParameter(sig_types[sig_pos]);
		}
		sig_pos++;
	}
	if (varargs_index != DConstants::INVALID_INDEX) {
		// The declared parameters BEFORE the tail are the MINIMUM arity; DuckDB accepts any number of
		// further arguments, each implicitly cast to this type (ANY => no cast at all).
		// 2.0: no `varargs` field. A variadic tail is a VAR_POSITIONAL parameter on the signature; the
		// leading declared parameters stay the minimum arity exactly as before.
		sig.AddArgs("args", FabricatorVarArgsType(arg_types[varargs_index]));
		// ⚠⚠ AND A `**kwargs` BESIDE IT, because a tail argument written `name := expr` is how a CALLER
		// NAMES a column of the args batch — our own generated macros rely on it
		// (`fluid_scalar(tpl, NULL, dmn_def := def)`), and `FabricatorScalarBindData::arg_names` carries
		// those aliases to the exec. 1.5 accepted the spelling because a scalar had no named parameters at
		// all and DuckDB simply ignored the label; 2.0 VALIDATES it, so without this the call is refused at
		// bind. `VAR_KEYWORD` collects exactly the unmatched `name := value` arguments and KEEPS their names
		// (FunctionBinder's parameter-kind dispatch), which is the half the alias contract needs.
		// ⚠ Scoped to a VARIADIC declaration on purpose: giving a FIXED-arity scalar `**kwargs` would newly
		// accept argument names it never declared, which is a widening rather than a port.
		sig.AddKwargs("kwargs", FabricatorVarArgsType(arg_types[varargs_index]));
	}
	sig.SetReturnType(return_type);
	// 2.0: the name is a ctor argument (an Identifier), not an assignable field.
	ScalarFunction fn(Identifier(fn_name), std::move(sig), exec);
	// 2.0: a discovered provider UDF executes over the ABI and can surface any provider error.
	fn.SetFallible();
	fn.SetBindCallback(FabricatorScalarBind);
	// Identity for the bind callback, which is a raw function pointer and cannot capture.
	auto fn_info = make_shared_ptr<FabricatorScalarFunctionInfo>();
	fn_info->handle = handle;
	fn_info->schema_path = schema_path;
	fn_info->func = fn_name;
	fn_info->arg_names = arg_names;
	fn_info->varargs_index = varargs_index;
	fn.SetExtraFunctionInfo(std::move(fn_info));
	// A remote UDF may be non-deterministic / side-effecting (VOLATILE => never folded) — the default. A
	// function DECLARED pure (fabricator.volatile = "0" on its return field, e.g. hilbert_index / bucket) is
	// CONSISTENT so constant args fold at plan time (partition pruning on `WHERE b = bucket(8, 'x')` depends
	// on it). Either way it may return non-NULL for NULL inputs, so it must see NULL args (SPECIAL_HANDLING)
	// rather than being short-circuited.
	fn.SetStability(is_volatile ? FunctionStability::VOLATILE : FunctionStability::CONSISTENT);
	fn.SetNullHandling(FunctionNullHandling::SPECIAL_HANDLING);
	return fn;
}

optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateScalarFunction(ClientContext &context,
                                                                          const string &func_name) {
	lock_guard<mutex> lock(entry_lock_);
	auto cached = function_entries_.find(func_name);
	if (cached != function_entries_.end()) {
		return cached->second.get();
	}
	if (scalar_functions_.find(func_name) == scalar_functions_.end()) {
		return nullptr;
	}

	vector<string> arg_names;
	vector<LogicalType> arg_types;
	vector<FabricatorParamStyle> arg_styles;
	LogicalType return_type;
	bool is_volatile = true;
	try {
		FetchFunctionParamSchema(context, handle_, SchemaPathStrings(), func_name, arg_names, arg_types,
		                         &arg_styles);
		return_type = FetchFunctionReturnType(context, handle_, SchemaPathStrings(), func_name, &is_volatile);
	} catch (std::exception &) {
		// The discovered name is stale — the function no longer exists on the server
		// (e.g. dropped out-of-band). Treat it as not-found rather than erroring.
		scalar_functions_.erase(func_name);
		RetireErase(function_entries_, func_name, retired_entries_);
		return nullptr;
	}

	// The per-call execution callback (shared with load-time global scalars). A malformed variadic
	// declaration throws HERE rather than in the fetch above — it is a declaration bug, not a stale name, and
	// the catch above would turn it into a silent "function does not exist".
	ScalarFunction fn = BuildFabricatorScalarFunction(
	    handle_, SchemaPathStrings(), func_name, arg_types, arg_names, return_type, is_volatile,
	    FabricatorVarArgsIndex(func_name, arg_names, arg_styles));

	CreateScalarFunctionInfo info(std::move(fn));
	info.SetQualifiedName(GetQualifiedName(info.GetQualifiedName().Name()));
	auto entry = make_uniq<ScalarFunctionCatalogEntry>(catalog, *this, info);
	auto &ref = *entry;
	function_entries_[func_name] = std::move(entry);
	return &ref;
}

// -----------------------------------------------------------------------------
// Custom aggregate functions (4h). DuckDB owns a contiguous array of fixed-size state blobs and drives the
// reduction through initialize/update/simple_update/combine/finalize/destructor callbacks. We keep each blob
// as just an int64 id; the real per-group accumulator lives in C# behind that id (a Dictionary keyed by id
// on a per-bound-aggregate session). The callbacks below marshal the id(s) + argument columns over the
// agg_* ABI. Window (OVER) needs no custom `window` callback — DuckDB drives windowing through these same
// update/combine/finalize via WindowSegmentTree, which is far cheaper for a marshaled bridge than one
// boundary crossing per output row; the destructor (wired) bounds the C# map for the window paths that
// churn transient states.
namespace {

// Identity + a monotonic id counter, carried on the AggregateFunction's function_info (aggregate callbacks
// are raw fn pointers — they can't capture). Reachable from initialize (function.function_info) and bind.
// Monotonic ids are never reused, so they never collide across threads or prepared-statement re-executions.
struct FabricatorAggregateFunctionInfo : public AggregateFunctionInfo {
	FabricatorHandle handle = nullptr;
	//! The function's schema, outermost first (ABI v97); EMPTY for a global (connection-free) function.
	vector<string> schema_path;
	string func;
	vector<LogicalType> arg_types;
	vector<string> arg_names;
	std::atomic<int64_t> counter {0};
	bool spillable = false; // bytes-in-blob mode (state serialized into DuckDB's blob → external spill)
};

// Spillable-mode state blob: [uint32 len][byte data[FABRICATOR_AGG_SPILL_CAP]] — fixed-size + pointer-free so
// DuckDB's external GROUP BY spills it as raw bytes. A len of this sentinel = fresh/uninitialized (so
// `initialize` needs no C# call).
static constexpr uint32_t AGG_SPILL_SENTINEL = 0xFFFFFFFFu;

// Refcounted holder for the managed aggregate session, carried on the bind data. Its destructor calls
// agg_close (frees the managed id->accumulator map + GCHandle) on plan teardown — best-effort, idempotent.
struct AggSessionHolder {
	FabricatorHandle session = nullptr;
	~AggSessionHolder() {
		fabricator::AggClose(session);
	}
};

// Per-bound-aggregate state (FunctionData). bind runs once per bound plan; update/combine/finalize/destructor
// reach it via AggregateInputData.bind_data. Carries the managed session + the marshaling context (the
// aggregate callbacks are not handed a ClientContext, unlike scalar/table execution — so we capture what we
// need at bind: client properties, the update-batch extension types, and the connection's stable context).
struct FabricatorAggregateBindData : public FunctionData {
	shared_ptr<AggSessionHolder> holder;
	vector<LogicalType> arg_types;
	vector<string> arg_names;
	ClientProperties properties;
	optional_ptr<ClientContext> context; // connection context (stable across the bound plan); Arrow marshaling
	bool spillable = false;              // bytes-in-blob mode (see FabricatorAggregateFunctionInfo)

	unique_ptr<FunctionData> Copy() const override {
		auto c = make_uniq<FabricatorAggregateBindData>();
		c->holder = holder;
		c->arg_types = arg_types;
		c->arg_names = arg_names;
		c->properties = properties;
		c->context = context;
		c->spillable = spillable;
		return std::move(c);
	}
	bool Equals(const FunctionData &other_p) const override {
		return holder == other_p.Cast<FabricatorAggregateBindData>().holder;
	}
};

// Reads `count` state ids out of a state-pointer Vector via UnifiedVectorFormat — handles FLAT *and*
// CONSTANT (the ungrouped path passes a CONSTANT state vector to finalize/simple_update). The callback
// already receives a pointer to our {int64 id} blob, so Load<int64_t> reads the id directly.
void ReadStateIds(Vector &state, idx_t count, int64_t *out) {
	UnifiedVectorFormat sdata;
	state.ToUnifiedFormat(count, sdata);
	auto ptrs = UnifiedVectorFormat::GetData<data_ptr_t>(sdata);
	for (idx_t i = 0; i < count; i++) {
		out[i] = Load<int64_t>(ptrs[sdata.sel->get_index(i)]);
	}
}

// Marshal a single-column int64 Arrow batch from `ids` (no extension types — BIGINT has none).
ArrowArray BuildIdBatch(const ClientProperties &props, const int64_t *ids, idx_t count) {
	Vector id_vec(LogicalType::BIGINT);
	auto data = FlatVector::GetDataMutable<int64_t>(id_vec);
	for (idx_t i = 0; i < count; i++) {
		data[i] = ids[i];
	}
	vector<LogicalType> types {LogicalType::BIGINT};
	DataChunk batch;
	batch.InitializeEmpty(types);
	batch.data[0].Reference(id_vec);
	batch.SetCardinality(count);
	ArrowAppender appender(types, count, props, {});
	appender.Append(batch, 0, count, count);
	return appender.Finalize();
}

// Marshal a `[BIGINT key ++ inputs]` batch (key = state id in fast mode, dense group slot in spill mode).
ArrowArray BuildUpdateBatch(FabricatorAggregateBindData &bind, Vector &key_vec, Vector inputs[], idx_t input_count,
                            idx_t count) {
	vector<LogicalType> types;
	types.reserve(input_count + 1);
	types.push_back(LogicalType::BIGINT);
	for (idx_t i = 0; i < input_count; i++) {
		types.push_back(bind.arg_types[i]);
	}
	DataChunk batch;
	batch.InitializeEmpty(types);
	batch.data[0].Reference(key_vec);
	for (idx_t i = 0; i < input_count; i++) {
		batch.data[1 + i].Reference(inputs[i]);
	}
	batch.SetCardinality(count);
	// Extension types are recomputed here (the aggregate callbacks get no ClientContext, so we use the
	// connection context captured at bind) — mirrors the scalar path's GetExtensionTypes usage.
	auto extension_types = ArrowTypeExtensionData::GetExtensionTypes(*bind.context, types);
	ArrowAppender appender(types, count, bind.properties, extension_types);
	appender.Append(batch, 0, count, count);
	ArrowArray array = appender.Finalize();
	// ⚠ The EIGHTH site of the untyped-NULL class, and the only one that is a DATA marshal rather than an
	// args marshal — which is why the first sweep missed it. An ANY-declared parameter handed a bare NULL
	// resolves to SQLNULL at bind, so its update column is NULL-typed and DuckDB leaves null_count at 0;
	// Apache.Arrow then refuses the whole batch ("Length must equal null count"). Reachable from
	// `fluid_aggregate(tpl, NULL, v)` — a constant the binding already holds, still marshalled per row
	// because the ABI sends every declared argument.
	fabricator::FixNullTypedChildren(array, types);
	return array;
}

// Fast mode: marshal [id ++ inputs] and send to agg_update.
void MarshalAggUpdate(FabricatorAggregateBindData &bind, Vector &id_vec, Vector inputs[], idx_t input_count,
                      idx_t count) {
	ArrowArray array = BuildUpdateBatch(bind, id_vec, inputs, input_count, count);
	fabricator::AggUpdate(bind.holder->session, array);
}

// ---- Spillable mode (bytes-in-blob): state travels as an Arrow BLOB column, one row per group; a NULL row
// = a fresh/empty group. The state blob is `[uint32 len][byte data]`. ----

// Fill a BLOB Vector with the current serialized state of each group blob (sentinel => NULL).
void FillBlobVector(Vector &vec, const data_ptr_t *blobs, idx_t count) {
	auto data = FlatVector::GetDataMutable<string_t>(vec);
	for (idx_t i = 0; i < count; i++) {
		uint32_t len = Load<uint32_t>(blobs[i]);
		if (len == AGG_SPILL_SENTINEL) {
			FlatVector::SetNull(vec, i, true);
		} else {
			data[i] = StringVector::AddStringOrBlob(
			    vec, string_t(reinterpret_cast<const char *>(blobs[i] + sizeof(uint32_t)), len));
		}
	}
}

// Build a single-column BLOB Arrow array holding the current serialized state of each group blob.
ArrowArray BuildSpillStateColumn(const ClientProperties &props, const data_ptr_t *blobs, idx_t count) {
	Vector vec(LogicalType::BLOB);
	FillBlobVector(vec, blobs, count);
	vector<LogicalType> types {LogicalType::BLOB};
	DataChunk chunk;
	chunk.InitializeEmpty(types);
	chunk.data[0].Reference(vec);
	chunk.SetCardinality(count);
	ArrowAppender appender(types, count == 0 ? 1 : count, props, {});
	appender.Append(chunk, 0, count, count);
	return appender.Finalize();
}

// Read a BLOB stream of new per-group state back into the group blobs (len-prefixed, capped).
void WriteBackSpillStates(ClientContext &context, ArrowArrayStream &out, const data_ptr_t *blobs, idx_t count) {
	fabricator::ArrowStreamReader reader(context, out);
	DataChunk chunk;
	chunk.Initialize(Allocator::Get(context), reader.Types());
	idx_t produced = 0;
	while (produced < count) {
		chunk.Reset();
		reader.Read(chunk);
		idx_t got = chunk.size();
		if (got == 0) {
			break;
		}
		UnifiedVectorFormat ovf;
		chunk.data[0].ToUnifiedFormat(got, ovf);
		auto strs = UnifiedVectorFormat::GetData<string_t>(ovf);
		for (idx_t j = 0; j < got; j++) {
			auto sv = strs[ovf.sel->get_index(j)];
			idx_t len = sv.GetSize();
			if (len > FABRICATOR_AGG_SPILL_CAP) {
				throw InvalidInputException(
				    "fabricator: spillable aggregate state is %llu bytes, exceeding the %d-byte cap", (idx_t)len,
				    FABRICATOR_AGG_SPILL_CAP);
			}
			data_ptr_t blob = blobs[produced + j];
			Store<uint32_t>(static_cast<uint32_t>(len), blob);
			std::memcpy(blob + sizeof(uint32_t), sv.GetData(), len);
		}
		produced += got;
	}
}

// Spillable update: group rows by state-blob pointer (dense slots), read each group's current state, run the
// chunk's rows for each group in C#, and write the new serialized state back into the blobs.
void AggUpdateSpillImpl(FabricatorAggregateBindData &bind, Vector inputs[], idx_t input_count, Vector &state,
                        idx_t count) {
	UnifiedVectorFormat sdata;
	state.ToUnifiedFormat(count, sdata);
	auto ptrs = UnifiedVectorFormat::GetData<data_ptr_t>(sdata);
	std::unordered_map<data_ptr_t, idx_t> slot_of;
	vector<data_ptr_t> group_blobs;
	Vector slot_vec(LogicalType::BIGINT);
	auto slot_data = FlatVector::GetDataMutable<int64_t>(slot_vec);
	for (idx_t i = 0; i < count; i++) {
		data_ptr_t blob = ptrs[sdata.sel->get_index(i)];
		auto it = slot_of.find(blob);
		idx_t slot;
		if (it == slot_of.end()) {
			slot = group_blobs.size();
			slot_of.emplace(blob, slot);
			group_blobs.push_back(blob);
		} else {
			slot = it->second;
		}
		slot_data[i] = static_cast<int64_t>(slot);
	}
	idx_t g = group_blobs.size();
	ArrowArray group_states = BuildSpillStateColumn(bind.properties, group_blobs.data(), g);
	ArrowArray batch = BuildUpdateBatch(bind, slot_vec, inputs, input_count, count);
	ArrowArrayStream out;
	std::memset(&out, 0, sizeof(out));
	fabricator::AggUpdateSpill(bind.holder->session, group_states, batch, out);
	WriteBackSpillStates(*bind.context, out, group_blobs.data(), g);
}

// Spillable combine: assign dense slots to the distinct TARGET blobs (a target may repeat in one combine
// batch — the window segment-tree merges several source nodes into one frame target), build a `[slot, source]`
// batch, merge in C#, and write each distinct target's merged state back.
void AggCombineSpillImpl(FabricatorAggregateBindData &bind, Vector &source, Vector &target, idx_t count) {
	UnifiedVectorFormat sf, tf;
	source.ToUnifiedFormat(count, sf);
	target.ToUnifiedFormat(count, tf);
	auto sptr = UnifiedVectorFormat::GetData<data_ptr_t>(sf);
	auto tptr = UnifiedVectorFormat::GetData<data_ptr_t>(tf);

	std::unordered_map<data_ptr_t, idx_t> slot_of;
	vector<data_ptr_t> target_blobs;
	vector<data_ptr_t> source_blobs(count);
	Vector slot_vec(LogicalType::BIGINT);
	auto slot_data = FlatVector::GetDataMutable<int64_t>(slot_vec);
	for (idx_t i = 0; i < count; i++) {
		data_ptr_t tgt = tptr[tf.sel->get_index(i)];
		auto it = slot_of.find(tgt);
		idx_t slot;
		if (it == slot_of.end()) {
			slot = target_blobs.size();
			slot_of.emplace(tgt, slot);
			target_blobs.push_back(tgt);
		} else {
			slot = it->second;
		}
		slot_data[i] = static_cast<int64_t>(slot);
		source_blobs[i] = sptr[sf.sel->get_index(i)];
	}
	idx_t g = target_blobs.size();

	ArrowArray target_states = BuildSpillStateColumn(bind.properties, target_blobs.data(), g);
	// batch = [int64 slot, BLOB source]
	Vector src_vec(LogicalType::BLOB);
	FillBlobVector(src_vec, source_blobs.data(), count);
	vector<LogicalType> types {LogicalType::BIGINT, LogicalType::BLOB};
	DataChunk batch_chunk;
	batch_chunk.InitializeEmpty(types);
	batch_chunk.data[0].Reference(slot_vec);
	batch_chunk.data[1].Reference(src_vec);
	batch_chunk.SetCardinality(count);
	ArrowAppender appender(types, count, bind.properties, {});
	appender.Append(batch_chunk, 0, count, count);
	ArrowArray batch = appender.Finalize();

	ArrowArrayStream out;
	std::memset(&out, 0, sizeof(out));
	fabricator::AggCombineSpill(bind.holder->session, target_states, batch, out);
	WriteBackSpillStates(*bind.context, out, target_blobs.data(), g);
}

// Spillable finalize: read each group's serialized state, finalize in C#, copy the result column out.
void AggFinalizeSpillImpl(FabricatorAggregateBindData &bind, Vector &state, Vector &result, idx_t count,
                          idx_t offset) {
	UnifiedVectorFormat sf;
	state.ToUnifiedFormat(count, sf);
	auto ptr = UnifiedVectorFormat::GetData<data_ptr_t>(sf);
	vector<data_ptr_t> blobs(count);
	for (idx_t i = 0; i < count; i++) {
		blobs[i] = ptr[sf.sel->get_index(i)];
	}
	ArrowArray states = BuildSpillStateColumn(bind.properties, blobs.data(), count);
	ArrowArrayStream out;
	std::memset(&out, 0, sizeof(out));
	fabricator::AggFinalizeSpill(bind.holder->session, states, out);
	fabricator::ArrowStreamReader reader(*bind.context, out);
	DataChunk chunk;
	chunk.Initialize(Allocator::Get(*bind.context), reader.Types());
	idx_t produced = 0;
	while (produced < count) {
		chunk.Reset();
		reader.Read(chunk);
		idx_t got = chunk.size();
		if (got == 0) {
			break;
		}
		VectorOperations::Copy(chunk.data[0], result, got, 0, offset + produced);
		produced += got;
	}
}

// 2.0: takes an AggregateStateInput; the extra info hangs off the bound function's DEFINITION.
idx_t FabricatorAggregateStateSize(AggregateStateInput &input) {
	auto &info = input.function.GetDefinition()->GetExtraFunctionInfo().Cast<FabricatorAggregateFunctionInfo>();
	// Spillable: a fixed, pointer-free serialized-state blob ([uint32 len][data]); else an int64 id.
	return info.spillable ? (sizeof(uint32_t) + FABRICATOR_AGG_SPILL_CAP) : sizeof(int64_t);
}

// ⚠ 2.0 made initialize BATCHED: it is handed `count` states instead of one. The per-state work is
// unchanged — in particular each state still takes its OWN id from the counter, which is what the
// one-call-per-state contract used to give us.
void FabricatorAggregateInit(AggregateStateInput &input, data_ptr_t *states, idx_t count) {
	auto &info = input.function.GetDefinition()->GetExtraFunctionInfo().Cast<FabricatorAggregateFunctionInfo>();
	for (idx_t i = 0; i < count; i++) {
		if (info.spillable) {
			Store<uint32_t>(AGG_SPILL_SENTINEL, states[i]); // fresh/uninitialized; no C# call needed at init
		} else {
			Store<int64_t>(info.counter.fetch_add(1, std::memory_order_relaxed), states[i]);
		}
	}
}

// 2.0: one input struct instead of (context, function, arguments) — same shape as the scalar bind.
unique_ptr<FunctionData> FabricatorAggregateBind(BindAggregateFunctionInput &input) {
	auto &context = input.GetClientContext();
	auto &function = input.GetBoundFunction();
	auto &arguments = input.GetArguments();
	auto &info = function.GetExtraFunctionInfo().Cast<FabricatorAggregateFunctionInfo>();
	auto bind_data = make_uniq<FabricatorAggregateBindData>();
	bind_data->holder = make_shared_ptr<AggSessionHolder>();

	// ⚠⚠ AN AGGREGATE'S SESSION IS OPENED HERE, i.e. ONCE PER CALL SITE — which is what makes a per-call-site
	// RESULT TYPE expressible (ABI v89). DuckDB passes `function` BY VALUE into this bind and moves the
	// mutated copy into the BoundAggregateExpression (FunctionBinder::BindAggregateFunction), so a type set
	// below really becomes the expression's type.
	//
	// ⚠ The ambients are NOT established here, for exactly the reason FabricatorScalarBind records: an
	// aggregate binds wherever it is CALLED, so overwriting an outer operation's context would leave that
	// operation resolving one that is gone.
	auto properties = fabricator::BoundaryClientProperties(context);
	vector<LogicalType> arg_types;
	vector<string> arg_names;
	vector<Value> arg_values;
	string arg_constant;
	for (idx_t i = 0; i < arguments.size(); i++) {
		auto &arg = *arguments[i];
		// A still-unresolved prepared-statement parameter can neither be folded nor typed, so the bind must
		// be DEFERRED — the same mechanism (and the same reason) as the scalar bind.
		if (arg.HasParameter() || arg.GetReturnType().id() == LogicalTypeId::UNKNOWN) {
			throw ParameterNotResolvedException();
		}
		// Marshal as the DECLARED type wherever it is concrete: DuckDB inserts exactly that cast immediately
		// after this bind returns (CastToFunctionArguments), so the bind's view of an argument AGREES with
		// the batch update will see. An ANY parameter gets no cast, so the expression's own type is right.
		LogicalType marshal_type = arg.GetReturnType();
		auto declared = FabricatorDeclaredArgType(function.GetDefinition()->GetSignature(), i);
		if (declared.id() != LogicalTypeId::ANY && declared.id() != LogicalTypeId::INVALID) {
			marshal_type = declared;
		}
		bool folded = false;
		Value value(marshal_type); // NULL placeholder for a runtime expression
		if (arg.IsFoldable()) {
			try {
				value = ExpressionExecutor::EvaluateScalar(context, arg).DefaultCastAs(marshal_type);
				folded = true;
			} catch (std::exception &) {
				// Folding (or casting) a constant expression can fail (1/0). Not a bind failure — report the
				// slot as runtime and let it surface where it does today.
				folded = false;
				value = Value(marshal_type);
			}
		}
		arg_types.push_back(marshal_type);
		arg_names.push_back(FabricatorArgName(info.arg_names, DConstants::INVALID_INDEX, i));
		arg_constant.push_back(folded ? '1' : '0');
		arg_values.push_back(std::move(value));
	}

	ArrowSchema result_schema {};
	std::memset(&result_schema, 0, sizeof(result_schema));
	if (arg_types.empty()) {
		// A zero-argument aggregate: pass NO stream. A zero-FIELD Arrow schema cannot cross in either
		// direction (Apache.Arrow throws on 'fields') — the same rule every other args marshal follows.
		bind_data->holder->session =
		    fabricator::AggOpen(info.handle, info.schema_path, info.func, nullptr, arg_constant,
		                        MakeCallContext(context), result_schema);
	} else {
		DataChunk chunk;
		chunk.Initialize(Allocator::DefaultAllocator(), arg_types);
		for (idx_t c = 0; c < arg_values.size(); c++) {
			chunk.SetValue(c, 0, arg_values[c]);
		}
		chunk.SetCardinality(1);
		auto extension_types = ArrowTypeExtensionData::GetExtensionTypes(context, arg_types);
		ArrowAppender appender(arg_types, 1, properties, extension_types);
		appender.Append(chunk, 0, 1, 1);
		ArrowArray array = appender.Finalize();
		fabricator::FixNullTypedChildren(array, arg_types); // an ANY parameter given a bare NULL
		fabricator::ArrowProducer producer(arg_types, arg_names, properties);
		producer.AddBatch(array);
		producer.Finish();
		bind_data->holder->session = fabricator::AggOpen(info.handle, info.schema_path, info.func, producer.Stream(),
		                                                arg_constant, MakeCallContext(context), result_schema);
	}

	vector<LogicalType> result_types;
	vector<string> result_names;
	fabricator::ReadArrowSchema(context, result_schema, result_types, result_names);
	if (result_types.size() != 1) {
		throw BinderException(
		    "fabricator aggregate function \"%s\" bound %llu result columns; exactly one is required", info.func,
		    (uint64_t)result_types.size());
	}
	// The UNRESOLVED sentinel means "my result is the DECLARED type", which the registered function already
	// carries — so leaving it alone is the whole handling, and a fixed-type aggregate pays nothing.
	if (result_types[0].id() != LogicalTypeId::SQLNULL && result_types[0].id() != LogicalTypeId::ANY) {
		function.SetReturnType(result_types[0]);
	}
	if (function.GetReturnType().id() == LogicalTypeId::ANY) {
		// Neither the declaration nor the bind produced a type. Refuse HERE, naming the function: an
		// unresolved ANY flowing onward gets no further validation and would fail far from its cause.
		throw BinderException(
		    "fabricator aggregate function \"%s\" declares no return type and its bind did not resolve one",
		    info.func);
	}
	// ⚠⚠ THE RESOLVED TYPES, not the declaration: an ANY-declared parameter is SQLNULL in `info.arg_types`,
	// and BuildUpdateBatch types the update columns from this vector. Handing it the declaration would
	// marshal a STRUCT argument as a NULL-typed column — a batch the managed import then reads through the
	// wrong converters. The managed UpdateSchema is built from the SAME resolved types (it reads them off
	// the bind-args batch's own schema), so the two sides cannot disagree.
	bind_data->arg_types = arg_types.empty() ? info.arg_types : arg_types;
	bind_data->arg_names = info.arg_names;
	bind_data->properties = fabricator::BoundaryClientProperties(context);
	bind_data->context = &context;
	bind_data->spillable = info.spillable;
	return std::move(bind_data);
}

// Grouped GROUP BY: a FLAT vector of one state pointer per row (rows belong to different groups).
void FabricatorAggregateUpdate(Vector inputs[], AggregateInputData &aggr_input_data, idx_t input_count, Vector &state,
                             idx_t count) {
	if (count == 0) {
		return;
	}
	auto &bind = aggr_input_data.bind_data->Cast<FabricatorAggregateBindData>();
	if (bind.spillable) {
		AggUpdateSpillImpl(bind, inputs, input_count, state, count);
		return;
	}
	Vector id_vec(LogicalType::BIGINT);
	ReadStateIds(state, count, FlatVector::GetDataMutable<int64_t>(id_vec));
	MarshalAggUpdate(bind, id_vec, inputs, input_count, count);
}

// Ungrouped fast path: all `count` rows fold into one state (no per-row state vector).
void FabricatorAggregateSimpleUpdate(Vector inputs[], AggregateInputData &aggr_input_data, idx_t input_count,
                                   data_ptr_t state, idx_t count) {
	if (count == 0) {
		return;
	}
	auto &bind = aggr_input_data.bind_data->Cast<FabricatorAggregateBindData>();
	Vector key_vec(LogicalType::BIGINT);
	auto data = FlatVector::GetDataMutable<int64_t>(key_vec);
	if (bind.spillable) {
		// All rows fold into the single state `state`: one group (slot 0).
		for (idx_t i = 0; i < count; i++) {
			data[i] = 0;
		}
		ArrowArray group_states = BuildSpillStateColumn(bind.properties, &state, 1);
		ArrowArray batch = BuildUpdateBatch(bind, key_vec, inputs, input_count, count);
		ArrowArrayStream out;
		std::memset(&out, 0, sizeof(out));
		fabricator::AggUpdateSpill(bind.holder->session, group_states, batch, out);
		WriteBackSpillStates(*bind.context, out, &state, 1);
		return;
	}
	int64_t id = Load<int64_t>(state);
	for (idx_t i = 0; i < count; i++) {
		data[i] = id;
	}
	MarshalAggUpdate(bind, key_vec, inputs, input_count, count);
}

// Merge partial states (parallel/windowed aggregation): source[i] merged into target[i].
void FabricatorAggregateCombine(Vector &source, Vector &target, AggregateInputData &aggr_input_data, idx_t count) {
	if (count == 0) {
		return;
	}
	auto &bind = aggr_input_data.bind_data->Cast<FabricatorAggregateBindData>();
	if (bind.spillable) {
		AggCombineSpillImpl(bind, source, target, count);
		return;
	}
	vector<int64_t> tgt(count), src(count);
	ReadStateIds(target, count, tgt.data());
	ReadStateIds(source, count, src.data());
	Vector tgt_vec(LogicalType::BIGINT);
	Vector src_vec(LogicalType::BIGINT);
	auto tgt_data = FlatVector::GetDataMutable<int64_t>(tgt_vec);
	auto src_data = FlatVector::GetDataMutable<int64_t>(src_vec);
	for (idx_t i = 0; i < count; i++) {
		tgt_data[i] = tgt[i];
		src_data[i] = src[i];
	}
	vector<LogicalType> types {LogicalType::BIGINT, LogicalType::BIGINT};
	DataChunk batch;
	batch.InitializeEmpty(types);
	batch.data[0].Reference(tgt_vec); // column 0 = target_id, column 1 = source_id (C# merges source -> target)
	batch.data[1].Reference(src_vec);
	batch.SetCardinality(count);
	ArrowAppender appender(types, count, bind.properties, {});
	appender.Append(batch, 0, count, count);
	ArrowArray array = appender.Finalize();
	fabricator::AggCombine(bind.holder->session, array);
}

// Produce each group's result. `state` may be CONSTANT (ungrouped) or FLAT (grouped). The managed side
// returns one column of `count` results in id order (an absent id => a fresh accumulator => empty value).
// 2.0: finalize takes AggregateFinalizeInputData, which DERIVES from AggregateInputData (it adds the
// finalize-local state), so the body is unchanged.
void FabricatorAggregateFinalize(Vector &state, AggregateFinalizeInputData &aggr_input_data, Vector &result,
                                 idx_t count, idx_t offset) {
	if (count == 0) {
		return;
	}
	auto &bind = aggr_input_data.bind_data->Cast<FabricatorAggregateBindData>();
	if (bind.spillable) {
		AggFinalizeSpillImpl(bind, state, result, count, offset);
		return;
	}
	vector<int64_t> ids(count);
	ReadStateIds(state, count, ids.data());
	ArrowArray array = BuildIdBatch(bind.properties, ids.data(), count);
	ArrowArrayStream out;
	std::memset(&out, 0, sizeof(out));
	fabricator::AggFinalize(bind.holder->session, array, out);
	if (!bind.context) {
		if (out.release) {
			out.release(&out);
		}
		throw InternalException("fabricator: aggregate finalize is missing its client context");
	}
	fabricator::ArrowStreamReader reader(*bind.context, out);
	DataChunk chunk;
	chunk.Initialize(Allocator::Get(*bind.context), reader.Types());
	idx_t produced = 0;
	while (produced < count) {
		chunk.Reset();
		reader.Read(chunk);
		idx_t got = chunk.size();
		if (got == 0) {
			break; // defensive: backend returned fewer rows than requested
		}
		VectorOperations::Copy(chunk.data[0], result, got, 0, offset + produced);
		produced += got;
	}
}

// NO per-state destructor is registered — see BuildFabricatorAggregateFunction. It used to call
// fabricator::AggDestroy(bind.holder->session, ...) to free the managed accumulators eagerly, which is a
// USE-AFTER-FREE of the bind data:
//
//   PhysicalOperator::sink_state is a member of the BASE class, while the bound aggregate expressions that
//   OWN the FunctionData are members of the derived operator (e.g. PhysicalUngroupedAggregate). C++ destroys
//   derived members before base members, so at plan teardown the bind data is already gone by the time
//   sink_state's destructor walks the aggregate states and invokes this callback.
//
// The ordering is deterministic; whether it FAULTS depends on whether the freed memory has been reused, so
// it was invisible on Windows and fatal on POSIX — Linux SIGSEGV, macOS SIGABRT, both at the same
// assertion in verify_global_functions. gdb showed the object fully recycled: shared_ptr use_count
// 1499900208, get() = 0xd269a5bf5a0b0aef, garbage arg_types/arg_names, with only the vptr still plausible
// enough for Cast<> to succeed.
//
// AggSessionHolder's own destructor calls agg_close, which drops the whole id->accumulator map for the
// session, so nothing leaks beyond the query. What is given up is the eager release of the transient states
// the window/segment-tree paths churn: those accumulators now live until the query's session closes.
// Restoring that bound needs a design that does not depend on member destruction order — e.g. widening the
// state blob past its 8-byte id to carry the session handle, so the callback need not touch bind data at
// all. Correctness first; the optimisation can return deliberately.

} // namespace

// Builds an AggregateFunction whose state-vectorized callbacks marshal per-group int64 ids + Arrow batches to
// the C# session over the agg_* ABI (the scalar session's aggregate analog). `handle` = 0 for a connection-free
// GLOBAL aggregate (C# resolves by name); `spillable` selects the bytes-in-blob mode (the callbacks branch on
// the flag). Shared by catalog-bound aggregates (GetOrCreateAggregateFunction) + load-time global aggregates.
static AggregateFunction BuildFabricatorAggregateFunction(FabricatorHandle handle, const vector<string> &schema_path,
                                                        const string &func_name, vector<LogicalType> arg_types,
                                                        vector<string> arg_names, LogicalType return_type,
                                                        bool spillable) {
	// destructor = nullptr, deliberately: our state blob is a bare int64 id with no C++ resource to release,
	// and a callback here cannot safely reach the bind data at plan teardown (see the comment above — it was
	// a use-after-free that faulted on POSIX and hid on Windows). The managed accumulators are freed by
	// AggSessionHolder's agg_close instead.
	// ⚠ SQLNULL is the "resolved per call site" sentinel (IAggregateFunction.Result == null), and it must be
	// registered as ANY: DuckDB's binder would otherwise accept the aggregate only where a NULL-typed result
	// is acceptable. FabricatorAggregateBind then replaces it — and REFUSES by name if it did not, so an
	// unresolved ANY never reaches the plan. Same sentinel and same handling as the scalar path.
	if (return_type.id() == LogicalTypeId::SQLNULL) {
		return_type = LogicalType::ANY;
	}
	// ⚠ And the same sentinel on a PARAMETER means "accept any value" — registered as SQLNULL it would take a
	// NULL literal and nothing else, which is what made `fluid_aggregate(tpl, NULL, struct_pack(...))` fail
	// to bind with the signature printed back as `fluid_aggregate(VARCHAR, "NULL", "NULL")`. The BIND then
	// resolves each such slot against the value that arrived (see bind_data->arg_types there), which is what
	// the update marshal and the managed UpdateSchema both need.
	vector<LogicalType> registered_args = arg_types;
	for (auto &t : registered_args) {
		t = FabricatorVarArgsType(t);
	}
	AggregateFunction fn(Identifier(func_name), registered_args, return_type, FabricatorAggregateStateSize, FabricatorAggregateInit,
	                     FabricatorAggregateUpdate, FabricatorAggregateCombine, FabricatorAggregateFinalize,
	                     // ⚠⚠ 2.0 REMOVED the simple-update slot entirely and put `cluster_update` in its
	                     // place — a DIFFERENT contract: simple-update folded a batch into ONE state, a
	                     // cluster update folds into a CLUSTERED SET (ClusteredAggr). Passing nullptr is
	                     // CORRECT, not a stopgap for correctness: DuckDB then drives the general `update`
	                     // path, which we implement. What is lost is the fast path for a single state.
	                     // ⇒ FabricatorAggregateSimpleUpdate is unwired for now; wiring a real cluster
	                     // update is its own piece of work, not part of this port.
	                     // ⚠ The NAMED ctor has no null_handling parameter (the unnamed one does); we passed
	                     // DEFAULT_NULL_HANDLING, i.e. the default, so dropping it is behaviour-neutral.
	                     nullptr, FabricatorAggregateBind, nullptr);
	auto fn_info = make_shared_ptr<FabricatorAggregateFunctionInfo>();
	fn_info->handle = handle;
	fn_info->schema_path = schema_path;
	fn_info->func = func_name;
	fn_info->arg_types = arg_types;
	fn_info->arg_names = arg_names;
	fn_info->spillable = spillable;
	fn.SetExtraFunctionInfo(std::move(fn_info));
	return fn;
}

optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateAggregateFunction(ClientContext &context,
                                                                             const string &func_name) {
	lock_guard<mutex> lock(entry_lock_);
	auto cached = aggregate_function_entries_.find(func_name);
	if (cached != aggregate_function_entries_.end()) {
		return cached->second.get();
	}
	auto spill_it = aggregate_functions_.find(func_name);
	if (spill_it == aggregate_functions_.end()) {
		return nullptr;
	}
	bool spillable = spill_it->second;

	vector<string> arg_names;
	vector<LogicalType> arg_types;
	vector<FabricatorParamStyle> arg_styles;
	LogicalType return_type;
	try {
		FetchFunctionParamSchema(context, handle_, SchemaPathStrings(), func_name, arg_names, arg_types,
		                         &arg_styles);
		return_type = FetchFunctionReturnType(context, handle_, SchemaPathStrings(), func_name);
	} catch (std::exception &) {
		// Stale discovery (the function no longer exists) — treat as not-found, like the scalar path.
		aggregate_functions_.erase(func_name);
		RetireErase(aggregate_function_entries_, func_name, retired_entries_);
		return nullptr;
	}

	// Outside the catch above: a malformed declaration is a bug to report, not a stale name to drop.
	FabricatorRefuseVarArgs(func_name, "aggregate", arg_names, arg_styles);
	AggregateFunction fn =
	    BuildFabricatorAggregateFunction(handle_, SchemaPathStrings(), func_name, arg_types, arg_names, return_type, spillable);

	AggregateFunctionSet set{Identifier(func_name)}; // braces: parens here are a most-vexing parse
	set.AddFunction(fn);
	CreateAggregateFunctionInfo info(std::move(set));
	info.SetQualifiedName(GetQualifiedName(info.GetQualifiedName().Name()));
	auto entry = make_uniq<AggregateFunctionCatalogEntry>(catalog, *this, info);
	auto &ref = *entry;
	aggregate_function_entries_[func_name] = std::move(entry);
	return &ref;
}

optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateMacro(ClientContext &context, const string &macro_name,
                                                                  bool want_table) {
	// NOTE this is the one GetOrCreate* here that makes NO bridge call: a macro body is a declaration the
	// provider already handed us at discovery, so materializing it is a local parse. `context` is used only for
	// the parser options and the skip warning.
	auto want_type = want_table ? CatalogType::TABLE_MACRO_ENTRY : CatalogType::MACRO_ENTRY;
	lock_guard<mutex> lock(entry_lock_);
	auto cached = macro_entries_.find(macro_name);
	if (cached != macro_entries_.end()) {
		// Filter by KIND, not just by name: a scalar lookup must not surface a table macro (see the header —
		// the binder Cast<>s on the entry's actual type without checking).
		return cached->second->type == want_type ? optional_ptr<CatalogEntry>(cached->second.get()) : nullptr;
	}
	auto decl = macros_.find(macro_name);
	if (decl == macros_.end()) {
		return nullptr;
	}

	unique_ptr<CatalogEntry> entry;
	try {
		// DuckDB's OWN parser owns the macro grammar — so named-parameter defaults, overload sets and
		// `AS TABLE <query>` all work, and the parsed statement is what tells us which KIND this is. Same route
		// as the global registration; only the qualification handling differs (below).
		Parser parser(context);
		parser.ParseQuery(decl->second);
		if (parser.statements.size() != 1 || parser.statements[0]->type != StatementType::CREATE_STATEMENT) {
			throw ParserException("expected a single CREATE MACRO statement");
		}
		auto &create = parser.statements[0]->Cast<CreateStatement>();
		if (create.info->type != CatalogType::MACRO_ENTRY && create.info->type != CatalogType::TABLE_MACRO_ENTRY) {
			throw ParserException("expected CREATE MACRO (scalar) or CREATE MACRO ... AS TABLE");
		}
		auto info = unique_ptr_cast<CreateInfo, CreateMacroInfo>(std::move(create.info));
		// The declared name must agree with the discovered one: we cache under the DISCOVERED name and hand the
		// entry straight to the binder, so a mismatch would leave one of the two names permanently unreachable.
		if (!StringUtil::CIEquals(info->GetQualifiedName().Name().GetIdentifierName(), macro_name)) {
			throw ParserException("declared macro name '%s' does not match the discovered name '%s'", info->GetQualifiedName().Name().GetIdentifierName(),
			                      macro_name);
		}
		// QUALIFICATION IS OVERWRITTEN HERE — the OPPOSITE of the global registration, which rejects a qualified
		// body because those land in the system catalog's main schema. A catalog-bound macro must carry THIS
		// catalog's ATTACH alias (chosen by the user at ATTACH time, so a static declaration cannot state it) and
		// this schema. Do not copy the global branch's validation into this path: it asserts the inverse.
		info->SetQualifiedName(GetQualifiedName(info->GetQualifiedName().Name()));
		// NOT `internal`: that marks a system/built-in entry, which is right for the load-time global macros and
		// wrong for a catalog entry (none of our other catalog entries set it either).
		if (info->type == CatalogType::TABLE_MACRO_ENTRY) {
			entry = make_uniq<TableMacroCatalogEntry>(catalog, *this, *info);
		} else {
			entry = make_uniq<ScalarMacroCatalogEntry>(catalog, *this, *info);
		}
	} catch (std::exception &ex) {
		// SKIP, never block — the same contract the global macro registration ships with. Dropping the
		// declaration also stops us re-parsing a broken body on every lookup; the call then fails with DuckDB's
		// ordinary "function does not exist", and duckdb_functions()/Scan keeps working (a throw here would
		// break enumeration of the whole schema, which is a far worse failure than one absent macro).
		DUCKDB_LOG_WARNING(context, StringUtil::Format("fabricator: catalog macro '%s.%s' skipped: %s", name,
		                                               macro_name, ex.what()));
		macros_.erase(macro_name);
		return nullptr;
	}

	auto &ref = *entry;
	macro_entries_[macro_name] = std::move(entry);
	// Parsed fine but it is the OTHER kind (a table macro reached through a scalar lookup, or vice versa): the
	// entry is cached either way, so the matching lookup finds it without re-parsing, but THIS lookup reports
	// not-found.
	return ref.type == want_type ? optional_ptr<CatalogEntry>(&ref) : nullptr;
}

namespace {

void CollectCteNames(QueryNode &node, case_insensitive_set_t &names) {
	for (auto &kv : node.cte_map.map) {
		names.insert(kv.first.GetIdentifierName());
		if (kv.second->query_node) {
			CollectCteNames(*kv.second->query_node, names);
		}
	}
}

//! Visits every QUERY NODE of a statement once — the root, CTE bodies, FROM subqueries and subqueries nested
//! inside expressions. ParsedExpressionIterator walks the first three itself but treats an expression
//! subquery as a leaf, so that recursion is ours.
void VisitQueryNodes(QueryNode &node, const std::function<void(QueryNode &)> &on_node,
                     const std::function<void(TableRef &)> &on_ref,
                     const std::function<void(FunctionExpression &)> &on_function) {
	on_node(node);
	std::function<void(unique_ptr<ParsedExpression> &)> on_expr;
	on_expr = [&](unique_ptr<ParsedExpression> &expr) {
		if (!expr) {
			return;
		}
		if (expr->GetExpressionClass() == ExpressionClass::SUBQUERY) {
			auto &sub = expr->Cast<SubqueryExpression>();
			if (sub.SubqueryMutable() && sub.SubqueryMutable()->node) {
				VisitQueryNodes(*sub.SubqueryMutable()->node, on_node, on_ref, on_function);
			}
		} else if (expr->GetExpressionClass() == ExpressionClass::FUNCTION) {
			on_function(expr->Cast<FunctionExpression>());
		}
		ParsedExpressionIterator::EnumerateChildren(*expr, on_expr);
	};
	ParsedExpressionIterator::EnumerateQueryNodeChildren(node, on_expr, [&](TableRef &ref) {
		if (ref.type == TableReferenceType::SUBQUERY) {
			auto &sub = ref.Cast<SubqueryRef>();
			if (sub.subquery && sub.subquery->node) {
				on_node(*sub.subquery->node); // its children were walked by the iterator already
			}
		}
		on_ref(ref);
	});
	for (auto &kv : node.cte_map.map) {
		if (kv.second->query_node) {
			on_node(*kv.second->query_node);
		}
	}
}

} // namespace

// ⚠⚠ UPSTREAM BUG, and it is a WRONG ANSWER: DuckDB 2.0 builds a view's search path from
// `ParentSchema().name` (bind_basetableref.cpp) — the LEAF of the schema path. So an unqualified name in the
// body of `cat.sales.eu.v` resolves in `cat.eu`, a DIFFERENT schema when one exists, and reads its rows without
// an error. Measured on native DuckDB too, so it is not ours; see docs/duckdb-upstream-issues.md.
//
// A foreign catalog gets no hook into that search path, so the BODY is qualified instead, at materialization,
// for a nested schema only (at depth 1 the leaf IS the path and nothing changes):
//  * a TABLE name with no qualification becomes catalog.path.name — unless it names a CTE, which a
//    qualification would turn into a missing table;
//  * a FUNCTION or macro name with no qualification is qualified only when THIS schema declares it, so a
//    built-in (`range`, `upper`, …) is left alone and still resolves through the system catalog.
// ⚠ Consequence worth knowing: in a nested view an unqualified table name now ALWAYS means this schema's
// table; it no longer falls through to another catalog the way an unanchored name could.
void FabricatorSchemaEntry::QualifyNestedViewBody(SelectStatement &query) {
	auto path = GetSchemaPath();
	if (path.size() < 2 || !query.node) {
		return;
	}
	case_insensitive_set_t ctes;
	VisitQueryNodes(*query.node, [&](QueryNode &node) { CollectCteNames(node, ctes); }, [](TableRef &) {},
	                [](FunctionExpression &) {});
	const auto declares_function = [&](const string &fn) {
		return scalar_functions_.count(fn) || table_functions_.count(fn) || sql_table_functions_.count(fn) ||
		       custom_inout_functions_.count(fn) || custom_lateral_functions_.count(fn) ||
		       custom_collector_functions_.count(fn) || aggregate_functions_.count(fn) || macros_.count(fn) ||
		       (fn.size() > 5 && StringUtil::EndsWith(fn, "_each") &&
		        table_functions_.count(fn.substr(0, fn.size() - 5)));
	};
	const auto qualify = [&](const Identifier &leaf) {
		return QualifiedName::FromCatalogSchema(catalog.GetName(), path, leaf);
	};
	VisitQueryNodes(
	    *query.node, [](QueryNode &) {},
	    [&](TableRef &ref) {
		    if (ref.type == TableReferenceType::BASE_TABLE) {
			    auto &table = ref.Cast<BaseTableRef>();
			    auto &qn = table.GetQualifiedName();
			    if (qn.Path().size() == 1 && !ctes.count(qn.Name().GetIdentifierName())) {
				    table.SetQualifiedName(qualify(qn.Name()));
			    }
		    }
	    },
	    [&](FunctionExpression &fn) {
		    auto &qn = fn.GetQualifiedName();
		    if (qn.Path().size() == 1 && declares_function(qn.Name().GetIdentifierName())) {
			    fn.SetQualifiedName(qualify(qn.Name()));
		    }
	    });
}

optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateView(ClientContext &context, const string &view_name) {
	// Like GetOrCreateMacro this makes NO bridge call — a view body is a declaration the provider handed us
	// at discovery, so materializing it is a local PARSE.
	//
	// ⚠⚠ PARSE ONLY — deliberately NOT CreateViewInfo::FromCreateView, which is the obvious helper and is
	// wrong here in two ways. It BINDS the body (create_view_info.cpp:93-94), so (a) it would re-enter
	// LookupEntry -> GetOrCreateEntry -> entry_lock_ on this thread and DEADLOCK on a non-recursive mutex,
	// and (b) it would make declaration order matter, turning "references an object declared later" from an
	// ordinary binder error at first use into a materialization failure. Leaving types/names empty is what
	// constructs the entry UNBOUND (view_catalog_entry.cpp:20-34, `if (!info.types.empty())`); DuckDB then
	// binds it lazily and calls UpdateBinding on first use.
	lock_guard<mutex> lock(entry_lock_);
	auto cached = view_entries_.find(view_name);
	if (cached != view_entries_.end()) {
		return cached->second.get();
	}
	auto decl = views_.find(view_name);
	if (decl == views_.end()) {
		return nullptr;
	}

	unique_ptr<CatalogEntry> entry;
	try {
		// DuckDB's OWN parser owns the CREATE VIEW grammar, so column aliases (`CREATE VIEW v(a,b) AS ...`)
		// and every SELECT form work without us knowing anything about them. It also fills info->sql with the
		// statement text (parser.cpp:368), which is what duckdb_views().sql reports.
		Parser parser(context);
		parser.ParseQuery(decl->second);
		if (parser.statements.size() != 1 || parser.statements[0]->type != StatementType::CREATE_STATEMENT) {
			throw ParserException("expected a single CREATE VIEW statement");
		}
		auto &create = parser.statements[0]->Cast<CreateStatement>();
		if (create.info->type != CatalogType::VIEW_ENTRY) {
			throw ParserException("expected CREATE VIEW");
		}
		auto info = unique_ptr_cast<CreateInfo, CreateViewInfo>(std::move(create.info));
		// The declared name must agree with the discovered one — we cache under the DISCOVERED name and hand
		// the entry straight to the binder, so a mismatch leaves one of the two permanently unreachable.
		if (!StringUtil::CIEquals(info->GetViewName().GetIdentifierName(), view_name)) {
			throw ParserException("declared view name '%s' does not match the discovered name '%s'",
			                      info->GetViewName().GetIdentifierName(), view_name);
		}
		// Re-qualified onto THIS catalog + schema, same as a catalog macro.
		//
		// ⚠ THIS IS NOT WHAT ANCHORS THE BODY, and a comment here said it was until a mutant refuted it:
		// removing both lines leaves the whole suite green, §4's decoy included. DuckDB's view binder takes
		// the search path from `view_catalog_entry.ParentCatalog()` / `ParentSchema().name`
		// (bind_basetableref.cpp:309-311), and those come from the ViewCatalogEntry CONSTRUCTOR arguments
		// below — which are this catalog and this schema by construction. The anchoring is free; nothing
		// here has to arrange it.
		//
		// What these two lines DO buy is that the entry describes itself consistently: CreateInfo's
		// catalog/schema feed GetInfo() / ToSQL() / duckdb_views().sql, so a provider that shipped a
		// QUALIFIED body would otherwise leave an entry living here while claiming to live somewhere else.
		info->SetQualifiedName(GetQualifiedName(info->GetQualifiedName().Name()));
		if (info->query) {
			QualifyNestedViewBody(*info->query);
		}
		// Belt and braces: a parsed CREATE VIEW carries no bound types, and empty types is what selects the
		// UNBOUND construction path. Stating it means a future parser change cannot quietly bind us.
		info->types.clear();
		info->names.clear();
		entry = make_uniq<ViewCatalogEntry>(catalog, *this, *info);
	} catch (std::exception &ex) {
		// SKIP, never block — the macro contract. A broken body must not break enumeration of the whole
		// schema, and dropping the declaration stops us re-parsing it on every lookup. Note this catches a
		// PARSE failure only: a body that parses but references something absent fails later, at BIND, with
		// DuckDB's own error naming the missing object — which is the better message anyway.
		DUCKDB_LOG_WARNING(context, StringUtil::Format("fabricator: catalog view '%s.%s' skipped: %s", name,
		                                               view_name, ex.what()));
		views_.erase(view_name);
		return nullptr;
	}

	auto &ref = *entry;
	view_entries_[view_name] = std::move(entry);
	return &ref;
}

namespace {

// Carried on the registered TableFunction so its (static) bind can recover the catalog
// identity + signature of a discovered TVF (table_function_bind_t is a raw fn pointer,
// so it can't capture — unlike the scalar callback's std::function).
struct FabricatorTableFunctionInfo : public TableFunctionInfo {
	FabricatorHandle handle = nullptr;
	//! The function's schema, outermost first (ABI v97); EMPTY for a global (connection-free) function.
	vector<string> schema_path;
	string func;
	vector<LogicalType> arg_types;
	vector<string> arg_names;
	// Each declared parameter's STYLE, parallel to arg_names. Empty (or all POSITIONAL) is what a discovered
	// TVF and every pre-named-parameter provider function look like. The provider tags them via
	// `fabricator.param_style` in the parameter schema's field metadata — ONE schema carries all styles.
	vector<FabricatorParamStyle> arg_styles;
	//! Position of the declared VARARGS tail within arg_names/arg_types, or INVALID_INDEX. STORED rather
	//! than derived from arg_styles: the SQL-GENERATING path stores a FILTERED declaration (named parameters
	//! are re-added by name at bind), so the two lists do not share indices there.
	idx_t varargs_index = DConstants::INVALID_INDEX;
	bool is_proc = false;    // stored procedure (EXEC, no pushdown) vs TVF (FROM, pushdown)
	//! A discovered TVF's CORRELATED form (`FROM t, db.s.tvf(t.a)`): the lateral session's info. Null for every
	//! other function. See FabricatorTvfBind.
	shared_ptr<TableFunctionInfo> lateral;
	// SQL-generating (`table_sql`, v68) functions only: the DuckDB ATTACH ALIAS of the catalog this entry
	// belongs to (empty for a global function). Passed to generate_table_sql so a catalog-bound generator can
	// emit references back into its own catalog — C# never sees the alias otherwise.
	string catalog_name;
	// The function's source orders strings the way DuckDB does (byte/binary), so string ordering comparisons +
	// BETWEEN are superset-safe to push (e.g. a Delta/Parquet reader — byte-ordered stats). Default false:
	// discovered SQL TVFs run on SQL Server under its (possibly case-insensitive) collation, so only string
	// equality is pushed for them. Set true for a byte-ordered global host-FS reader (declared in C#). Copied
	// onto the scan bind data so FabricatorComplexFilterPushdown's FilterSerializer honors it.
	bool string_order_pushable = false;
	// ABI v81: the catalog whose metadata cache a DDL-performing function invalidates. Null for a GLOBAL
	// function, which belongs to no catalog and therefore has nothing to invalidate.
	//
	// ⚠ Lifetime: this info object is owned by the TableFunction on a catalog entry, so it cannot outlive the
	// catalog — the same scoping that makes carrying `handle` here safe. Deliberately NOT a ClientContext,
	// which is the recorded dangling-pointer class (a catalog is DATABASE-scoped and outlives the connection
	// that attached it).
	FabricatorCatalog *catalog = nullptr;
};

// Per-plan binding handle for the session-model table functions (tablefn_bind / tablefn_execute / tablefn_close).
// Held (refcounted) on the bind data's scan factory; its destructor frees the managed binding at plan
// teardown. The per-execution provider connection lives in tablefn_execute's result stream (released by the
// arrow scan at teardown), so the binding itself holds no connection — tablefn_close is metadata cleanup.
struct TableFnBindState {
	FabricatorHandle binding = nullptr;
	bool supports_pushdown = false;
	~TableFnBindState() {
		fabricator::TableFnClose(binding);
	}
};

// Bind a catalog-bound TVF / proc / custom table function (Phase 5 session model): tablefn_bind resolves the
// output schema (return types) + pushdown + an opaque binding, then a scan factory runs tablefn_execute over
// that binding per execution (which streams the result rows). See TableFnBindState + abi.h.
unique_ptr<FunctionData> FabricatorTableFunctionBind(ClientContext &context, TableFunctionBindInput &input,
                                                   vector<LogicalType> &return_types, vector<Identifier> &names) {
	auto &info = input.info->Cast<FabricatorTableFunctionInfo>();
	FabricatorHandle handle = info.handle;
	vector<string> schema_path = info.schema_path;
	string func_name = info.func;
	bool is_proc = info.is_proc;

	// Resolve the values to marshal into the 1-row args batch (the field NAMES become the
	// proc parameter names that C# uses to build `EXEC @name=@p`). TVFs: all params,
	// positional, in order (`input.inputs`). Procs: only the SUPPLIED named parameters
	// (`input.named_parameters`), each cast to its declared type — omitted params are absent.
	vector<LogicalType> arg_types;
	vector<string> arg_names;
	vector<Value> arg_values;
	// ⚠⚠ WHICH NAMES THE CALL ACTUALLY WROTE — AND ON 2.0 `named_parameters` NO LONGER ANSWERS THAT.
	// `FunctionSignature::FillNamedDefaults` inserts every KEYWORD_ONLY parameter that HAS A DEFAULT into
	// the map before any bind sees it, and our proc parameters all carry a `Value()` default because that
	// is the only thing that makes a 2.0 keyword-only parameter optional (there is no separate flag —
	// `HasDefaultValue()` IS the optionality test in FunctionBinder). So an omitted parameter arrives
	// looking exactly like one the caller passed as NULL.
	// ⚠⚠ THE CONSEQUENCE WAS A WRONG ANSWER, NOT AN ERROR: the proc EXEC named every parameter, so SQL
	// Server could not apply its OWN default. MEASURED on the same statement, same proc
	// (`@bonus INT = 50`): 1.5.6 emitted `EXEC [dbo].[usp_opt] @base = @p0` and answered 60; 2.0 emitted
	// `@base = @p0, @bonus = @p1` and answered NULL.
	// ⇒ read the PARSED call instead. 2.0 gives a FunctionExpression a `vector<FunctionArgument>` where
	// each argument carries its own `name`, so `f(base := 10)` is distinguishable from a filled default by
	// construction — no value comparison, so an EXPLICIT `bonus := NULL` still passes NULL.
	// ⚠ When the parsed form is not reachable (a shape that is not a FunctionExpression) the set stays
	// UNKNOWN and every entry is emitted, which is 2.0's current behaviour rather than a guess.
	bool call_names_known = false;
	case_insensitive_set_t call_names;
	if (is_proc && input.ref.function &&
	    input.ref.function->GetExpressionClass() == ExpressionClass::FUNCTION) {
		call_names_known = true;
		for (auto &arg : input.ref.function->Cast<FunctionExpression>().GetArguments()) {
			if (arg.HasName()) {
				call_names.insert(arg.GetName().GetIdentifierName());
			}
		}
	}
	if (is_proc) {
		for (auto &kv : input.named_parameters) {
			if (call_names_known && !call_names.count(kv.first.GetIdentifierName())) {
				continue; // DuckDB filled this default; the caller never wrote it — let the SERVER default win
			}
			LogicalType declared = kv.second.type();
			for (idx_t i = 0; i < info.arg_names.size(); i++) {
				if (StringUtil::CIEquals(info.arg_names[i], kv.first.GetIdentifierName())) {
					// A SQLNULL-declared param is the "accept any value" marker (registered as ANY):
					// keep the supplied value's RUNTIME type so a STRUCT bag (or a VARCHAR, …) marshals
					// across as its real Arrow type, not coerced to the declared type.
					if (info.arg_types[i].id() != LogicalTypeId::SQLNULL) {
						declared = info.arg_types[i];
					}
					break;
				}
			}
			arg_names.push_back(kv.first.GetIdentifierName());
			arg_types.push_back(declared);
			arg_values.push_back(kv.second);
		}
	} else if (std::find(info.arg_styles.begin(), info.arg_styles.end(), FabricatorParamStyle::NAMED) !=
	           info.arg_styles.end()) {
		// MIXED positional + named (a provider-authored function with optional arguments). Marshal EVERY
		// declared parameter in DECLARED ORDER, substituting a typed NULL for a named one the caller
		// omitted. That keeps the managed side reading args BY POSITION exactly as it does for a purely
		// positional function — an omitted optional argument and an explicit NULL are deliberately the same
		// thing, which is the semantic a provider already has to implement for a nullable trailing argument.
		idx_t positional_index = 0;
		for (idx_t i = 0; i < info.arg_names.size(); i++) {
			auto style = i < info.arg_styles.size() ? info.arg_styles[i] : FabricatorParamStyle::POSITIONAL;
			bool named = style == FabricatorParamStyle::NAMED;
			LogicalType declared = info.arg_types[i];
			if (style == FabricatorParamStyle::VARARGS) {
				// The VARIADIC tail takes EVERY remaining positional argument (it is the last positional
				// parameter by construction), each named `<tail>_<k>`. An ANY tail keeps each value's own
				// runtime type — DuckDB inserted no cast for it.
				auto tail_type = FabricatorVarArgsType(declared);
				for (idx_t k = positional_index; k < input.inputs.size(); k++) {
					auto &v = input.inputs[k];
					arg_names.push_back(info.arg_names[i] + "_" + to_string(k - positional_index));
					arg_types.push_back(tail_type.id() == LogicalTypeId::ANY ? v.type() : tail_type);
					arg_values.push_back(v);
				}
				positional_index = input.inputs.size();
				continue;
			}
			if (!named) {
				Value v = positional_index < input.inputs.size() ? input.inputs[positional_index]
				                                                 : Value(declared);
				positional_index++;
				// A SQLNULL-declared (ANY) parameter keeps the supplied value's RUNTIME type, as in the
				// proc branch — coercing it would defeat the point of declaring ANY.
				arg_types.push_back(declared.id() == LogicalTypeId::SQLNULL ? v.type() : declared);
				arg_names.push_back(info.arg_names[i]);
				arg_values.push_back(v);
				continue;
			}
			auto supplied = input.named_parameters.find(Identifier(info.arg_names[i]));
			if (supplied != input.named_parameters.end()) {
				arg_types.push_back(declared.id() == LogicalTypeId::SQLNULL ? supplied->second.type() : declared);
				arg_names.push_back(info.arg_names[i]);
				arg_values.push_back(supplied->second);
			} else {
				// Unsupplied. An ANY-declared parameter has no runtime type to borrow here, so carry the
				// NULL as VARCHAR — the managed side only ever sees "absent" either way.
				auto null_type = declared.id() == LogicalTypeId::SQLNULL ? LogicalType::VARCHAR : declared;
				arg_types.push_back(null_type);
				arg_names.push_back(info.arg_names[i]);
				arg_values.push_back(Value(null_type));
			}
		}
	} else {
		// ⚠ The values are the ACTUAL call's, so for a VARIADIC function there are MORE of them than declared
		// types — and the marshal below initializes its chunk from `arg_types` while looping `arg_values`.
		// Expanding here is what keeps that loop in bounds; a non-variadic function comes back unchanged.
		arg_values = input.inputs;
		FabricatorExpandVarArgs(info.varargs_index, info.arg_names, info.arg_types, arg_values, arg_names,
		                        arg_types);
	}

	auto bind_data = make_uniq<fabricator::ArrowStreamBindData>();
	// A byte-ordered source (e.g. a Delta/Parquet global reader) can safely push string ordering + BETWEEN;
	// discovered SQL TVFs leave this false (collation-dependent). Read by the shared FilterSerializer.
	bind_data->string_order_pushable = info.string_order_pushable;
	// For the pushdown: a function of positional parameters only, called with constants (a TVF; the provider decides
	// at translation whether it runs on its server).
	bool positional_call = !info.is_proc && info.catalog && info.varargs_index == DConstants::INVALID_INDEX &&
	                       input.named_parameters.empty();
	for (auto style : info.arg_styles) {
		positional_call = positional_call && style == FabricatorParamStyle::POSITIONAL;
	}
	if (positional_call) {
		bind_data->table_function_path = info.schema_path;
		bind_data->table_function_path.push_back(info.func);
		bind_data->table_function_args = input.inputs;
		bind_data->table_function_catalog = info.catalog;
	}

	auto properties = fabricator::BoundaryClientProperties(context);
	auto extension_types = ArrowTypeExtensionData::GetExtensionTypes(context, arg_types);

	// Marshal the constant call args into a 1-row Arrow array (shared by the output-schema resolution and the
	// scan): a custom table function's output schema MAY depend on the args, so they cross at bind time too.
	auto marshal_args = [arg_types, arg_values, properties, extension_types]() -> ArrowArray {
		DataChunk chunk;
		chunk.Initialize(Allocator::DefaultAllocator(), arg_types);
		for (idx_t c = 0; c < arg_values.size(); c++) {
			chunk.SetValue(c, 0, arg_values[c].DefaultCastAs(arg_types[c]));
		}
		chunk.SetCardinality(1);
		ArrowAppender appender(arg_types, 1, properties, extension_types);
		appender.Append(chunk, 0, 1, 1);
		ArrowArray array = appender.Finalize();
		// ⚠ An ANY-declared parameter handed a bare NULL — `fluid_query('…', NULL)` — crosses as a NULL-typed
		// child DuckDB leaves at null_count 0, which Apache.Arrow refuses. See FixNullTypedChildren.
		fabricator::FixNullTypedChildren(array, arg_types);
		return array;
	};

	// 1) Bind the call (Phase 5 session model): tablefn_bind resolves the output schema (-> return types),
	//    whether the host should push the projection, and an opaque binding handle reused by every execution.
	//    The managed side classifies the function (TVF / proc / custom), so the host no longer branches on
	//    is_proc here (is_proc above is only the named-vs-positional arg marshaling). The binding is freed at
	//    plan teardown via the refcounted TableFnBindState captured on the scan factory.
	auto bind_state = make_shared_ptr<TableFnBindState>();
	bind_data->factory = [handle, schema_path, func_name, arg_types, arg_names, properties, marshal_args,
	                      bind_state](const fabricator::ArrowScanRequest &, ArrowArrayStream &out) {
		if (arg_types.empty()) {
			// A function taking NO arguments: pass no stream at all rather than an empty one. `args` is
			// nullable by contract, and an ARGUMENT-LESS Arrow batch cannot cross — a zero-field schema is
			// unrepresentable in Apache.Arrow's C-interface importer AND exporter (it throws
			// ArgumentNullException on 'fields'), so marshaling one fails the bind with an error that names
			// nothing recognizable. Keeping this branch is what makes zero-argument table functions work,
			// which is the shape a catalog-bound function that infers everything from its ATTACH wants.
			bind_state->binding = fabricator::TableFnBind(handle, schema_path, func_name, nullptr, out,
			                                          bind_state->supports_pushdown);
			return;
		}
		ArrowArray array = marshal_args();
		fabricator::ArrowProducer producer(arg_types, arg_names, properties);
		producer.AddBatch(array);
		producer.Finish();
		bind_state->binding = fabricator::TableFnBind(handle, schema_path, func_name, producer.Stream(), out,
		                                          bind_state->supports_pushdown);
	};
	fabricator::PopulateReturnSchema(context, *bind_data, return_types, names);

	// 2) Scan factory: tablefn_execute over the bound binding (per execution). spec_json/filter_values push
	//    projection + filter into the SELECT when the binding supports it (a discovered TVF); else ignored.
	// ABI v81: a provider function that performs DDL reports it through tablefn_execute's schema_may_change
	// out-flag, and the catalog RECORDS it for a deferred rebuild. Acting on it here would retire the entry
	// this very statement is scanning (see FabricatorCatalog::MarkSchemaMayChange); the refresh happens at the
	// next transaction start instead.
	//
	// ⚠ Capturing the catalog by pointer is safe for the same reason capturing `handle` above is: both are
	// DATABASE-scoped and outlive every plan that can reference them, unlike a ClientContext (whose capture
	// is the recorded dangling-pointer class). A DETACH invalidates the plans that hold either.
	auto *catalog_ptr = info.catalog;
	bind_data->factory = [bind_state, catalog_ptr](const fabricator::ArrowScanRequest &req,
	                                               ArrowArrayStream &out) {
		bool schema_may_change = false;
		fabricator::TableFnExecute(bind_state->binding, req.spec_json, req.filter_values, out,
		                           &schema_may_change);
		if (schema_may_change && catalog_ptr) {
			catalog_ptr->MarkSchemaMayChange();
		}
	};
	bind_data->push_projection = bind_state->supports_pushdown;
	return std::move(bind_data);
}

// -----------------------------------------------------------------------------
// SQL-GENERATING table functions (ABI v68; docs/macros-and-sqlgen-functions.md §2). A `table_sql` function
// has NO bind and NO scan: only `bind_replace`, DuckDB's "rewrite this call into a plan subtree" hook (what
// query_table() uses). At bind time the constant args cross to C#, which returns a SELECT statement; we parse
// it and hand the binder a SubqueryRef, which it re-binds in the calling context. So the function call
// DISAPPEARS at bind: what executes is a native DuckDB plan (with all of its pushdown/parallelism, including
// into this extension's own catalog scans), and NO data crosses the ABI at execution.
// -----------------------------------------------------------------------------

// Parse a generated statement into a subquery ref — the shape query_table() uses (query_function.cpp's
// ParseSubquery): exactly one SELECT statement. A PIVOT without an explicit IN list parses to a
// MultiStatement and is rejected here, same as upstream.
// 2.0: takes the ClientContext rather than ParserOptions — ClientContext::GetParserOptions() is private
// now, and Parser has a context-taking constructor that is the canonical spelling in DuckDB's own code.
unique_ptr<TableRef> FabricatorParseGeneratedSelect(const string &sql, ClientContext &context,
                                                   const string &fn_name) {
	Parser parser(context);
	parser.ParseQuery(sql);
	if (parser.statements.size() != 1 || parser.statements[0]->type != StatementType::SELECT_STATEMENT) {
		throw BinderException("fabricator function \"%s\" must generate exactly one SELECT statement (a PIVOT "
		                      "needs an explicit IN list); generated: %s",
		                      fn_name, sql);
	}
	auto select_stmt = unique_ptr_cast<SQLStatement, SelectStatement>(std::move(parser.statements[0]));
	return make_uniq<SubqueryRef>(std::move(select_stmt));
}

// Build the DuckDB signature of a SQL-generating table function from its ONE declared parameter schema:
//! Resolves an ANY-declared argument slot against the value that actually arrived.
//!
//! ⚠ Two rules, and the second is the one that bites. A SQLNULL DECLARATION is this protocol's "accept any
//! value" marker, so the slot takes the VALUE's own runtime type. But a value that is itself an UNTYPED NULL
//! leaves it SQLNULL — and an untyped NULL cannot cross the Arrow boundary at all: DuckDB exports a
//! null-typed array with `null_count = 0`, which Apache.Arrow refuses ("Length must equal null count"). So
//! an unresolved slot is carried as a typed NULL VARCHAR, which every reader already treats as "absent".
static void FabricatorResolveAnyArg(LogicalType &type, Value &value) {
	if (type.id() == LogicalTypeId::SQLNULL) {
		type = value.type();
	}
	if (type.id() == LogicalTypeId::SQLNULL) {
		type = LogicalType::VARCHAR;
		value = Value(LogicalType::VARCHAR);
	}
}

// Marshals an in-out / collector call's CONSTANT arguments in DECLARED ORDER, so the managed side reads them
// by position exactly as it does for a table function. Walks the declared parameters:
//   TABLE_INPUT — consumes its slot in `input.inputs` and emits NOTHING. DuckDB reserves a positional slot for
//                 the subquery and pushes a placeholder Value into it (bind_table_function.cpp), so the slot
//                 must be consumed or every following positional would read one argument too early.
//   POSITIONAL  — takes the next value from `input.inputs`.
//   NAMED       — takes the supplied value, or a typed NULL when the caller omitted it (the same
//                 "omitted == explicit NULL" equivalence the table path uses).
//
// ⚠ This replaced a loop over `input.named_parameters` ALONE. That was correct only while an in-out's cost args
// were named BY CONVENTION; once the unified protocol let one be declared positional, the signature accepted
// `f((SELECT …), 3)` while the 3 was silently DROPPED before reaching C# — a half-offered capability, which is
// worse than not offering it at all.
static void FabricatorMarshalInOutArgs(const FabricatorTableFunctionInfo &info, TableFunctionBindInput &input,
                                       vector<string> &arg_names, vector<LogicalType> &arg_types,
                                       vector<Value> &arg_values) {
	idx_t positional_index = 0;
	for (idx_t i = 0; i < info.arg_names.size(); i++) {
		auto style = i < info.arg_styles.size() ? info.arg_styles[i] : FabricatorParamStyle::POSITIONAL;
		if (style == FabricatorParamStyle::TABLE_INPUT) {
			positional_index++; // consume the subquery's reserved slot; the table itself is not an arg value
			continue;
		}
		if (style == FabricatorParamStyle::VARARGS) {
			// The tail takes EVERY remaining positional argument (it is the last positional parameter by
			// construction), each named `<tail>_<k>`. ⚠ Without this branch the loop walks the DECLARATION
			// and indexes into the values, so surplus arguments are SILENTLY DROPPED — no crash and no
			// error, just a function that does not receive what the caller wrote. That is the failure this
			// kind's refusal used to prevent, and it is why the tail has to be marshaled rather than left to
			// fall through.
			auto tail_type = FabricatorVarArgsType(info.arg_types[i]);
			for (idx_t k = positional_index; k < input.inputs.size(); k++) {
				auto &v = input.inputs[k];
				arg_names.push_back(info.arg_names[i] + "_" + to_string(k - positional_index));
				arg_types.push_back(tail_type.id() == LogicalTypeId::ANY ? v.type() : tail_type);
				arg_values.push_back(v);
			}
			positional_index = input.inputs.size();
			continue;
		}
		const LogicalType &declared = info.arg_types[i];
		if (style == FabricatorParamStyle::NAMED) {
			Value v(declared);
			for (auto &kv : input.named_parameters) {
				if (StringUtil::CIEquals(info.arg_names[i], kv.first.GetIdentifierName())) {
					v = kv.second;
					break;
				}
			}
			arg_names.push_back(info.arg_names[i]);
			// ⚠⚠ THE SQLNULL SENTINEL IS THE *ANY* DECLARATION, and this branch used to push `declared`
			// unconditionally while the POSITIONAL branch below already resolved it. An ANY-declared NAMED
			// parameter was therefore unusable in BOTH directions: supplied, the marshal tried to write the
			// caller's value into a SQLNULL vector ("Failed to cast value ... -> NULL"); omitted, it carried
			// an untyped NULL that Apache.Arrow refuses on import. Latent rather than shipped-broken — no
			// in-tree in-out or collector declared one until fluid_query_batch's `params` bag.
			auto named_type = declared;
			FabricatorResolveAnyArg(named_type, v);
			arg_types.push_back(named_type);
			arg_values.push_back(std::move(v));
			continue;
		}
		Value v = positional_index < input.inputs.size() ? input.inputs[positional_index] : Value(declared);
		positional_index++;
		arg_names.push_back(info.arg_names[i]);
		auto positional_type = declared;
		FabricatorResolveAnyArg(positional_type, v);
		arg_types.push_back(positional_type);
		arg_values.push_back(std::move(v));
	}
	// A provider that declared nothing (every discovered `_each`) still gets the historical behavior: any
	// named parameter DuckDB accepted is passed through, so an undeclared-but-bound arg is not lost.
	if (info.arg_names.empty()) {
		for (auto &kv : input.named_parameters) {
			arg_names.push_back(kv.first.GetIdentifierName());
			arg_types.push_back(kv.second.type());
			arg_values.push_back(kv.second);
		}
	}
}

// Builds an in-out / collector signature FROM the declared parameter STYLES: the table input becomes the
// {LogicalType::TABLE} argument at its declared position, named parameters become DuckDB named parameters,
// and any remaining positional parameter keeps its slot. DuckDB gives the subquery its own argument slot
// (bind_table_function.cpp pushes a placeholder value for it), so a table input BETWEEN positionals keeps the
// following positions at their natural index.
//
// ⚠ This exists because the alternative — "every declared parameter is a named cost arg" — silently leaked the
// table-input field into the signature as `input := STRUCT(...)` the moment the input table became a parameter
// like any other. Nothing failed: an extra OPTIONAL named parameter breaks no existing call, so both tiers
// stayed green while the advertised signature was wrong.
// `named_any_for_null` maps a SQLNULL-declared named parameter to ANY — what the COLLECTOR path has always
// done and the in-out path has not. Kept as a flag rather than unified, because changing it would alter how a
// NullType cost arg (the daxeach params bag) binds, which is not this refactor's business.
static void FabricatorBuildInOutSignature(const vector<string> &names, const vector<LogicalType> &types,
                                          const vector<FabricatorParamStyle> &styles, TableFunction &tf,
                                          bool named_any_for_null = false) {
	// ⚠⚠ DuckDB 2.0 keeps POSITIONAL, VARIADIC and NAMED parameters in ONE ORDERED LIST on the signature,
	// where 1.5 kept `arguments`, `varargs` and `named_parameters` in three SEPARATE containers. Order was
	// therefore irrelevant before and is LOAD-BEARING now: everything that reads a declared slot
	// (FabricatorDeclaredArgType) takes the LEADING NON-VARIADIC parameters as the fixed prefix. So the
	// variadic tail must come after every positional, and the keyword-only parameters after the tail — a
	// named parameter emitted early would be counted INTO the prefix and shift every slot. Hence: collect
	// first, emit in order. This compiles either way, which is exactly why it is spelled out here.
	vector<LogicalType> positional;
	vector<std::pair<string, LogicalType>> named;
	LogicalType tail(LogicalTypeId::INVALID);
	for (idx_t i = 0; i < names.size(); i++) {
		auto style = i < styles.size() ? styles[i] : FabricatorParamStyle::POSITIONAL;
		switch (style) {
		case FabricatorParamStyle::VARARGS:
			// A VARIADIC TAIL of BIND-TIME COST ARGUMENTS — the args-batch mechanism, exactly as for a
			// scalar / table / sqlgen function, NOT the lateral one. An in-out's per-row input is its
			// {TABLE} argument alone; its positional and named parameters are constants resolved at bind
			// (FabricatorMarshalInOutArgs marshals them into the 1-row batch the author reads in Bind). So
			// the tail widens the ARGS BATCH and the input stream is untouched — the two cannot mix, since
			// the subquery slot binds to a BoundStatement while the tail arguments are constants in
			// `input.inputs`.
			// ⚠ DuckDB resolves this: GetTableFunctionBindType keys `has_table_parameter` on
			// `function.arguments` containing TABLE (which the {TABLE} slot supplies regardless of varargs),
			// the subquery contributes LogicalTypeId::TABLE + an empty Value to the match, and every further
			// argument is costed against `varargs` by BindVarArgsFunctionCost.
			// ⚠ SQLNULL => ANY UNCONDITIONALLY, and NOT via `named_any_for_null`. That flag exists for
			// NAMED parameters alone (its own comment says so); reusing it here made an ANY tail register as
			// varargs = SQLNULL on the CATALOG path, which only a NULL literal casts to — so every real
			// argument failed to bind while the GLOBAL path, which passes the flag true, worked. Found by
			// the catalog-bound gate; the type sentinel is a property of the DECLARATION, not of the caller.
			tail = FabricatorVarArgsType(types[i]);
			break;
		case FabricatorParamStyle::TABLE_INPUT:
			// The DECLARED type (a struct of the expected input columns) is ours alone: DuckDB only ever
			// accepts LogicalType::TABLE here, so any column-level check would be a bind-time one of our own.
			positional.push_back(LogicalType::TABLE);
			break;
		case FabricatorParamStyle::NAMED:
			named.emplace_back(names[i], (named_any_for_null && types[i].id() == LogicalTypeId::SQLNULL)
			                                 ? LogicalType::ANY
			                                 : types[i]);
			break;
		default:
			positional.push_back(types[i]);
			break;
		}
	}
	auto &sig = tf.GetSignature();
	for (auto &t : positional) {
		sig.AddParameter(t);
	}
	if (tail.id() != LogicalTypeId::INVALID) {
		sig.AddArgs("args", tail);
	}
	// ⚠⚠ THE `Value()` DEFAULT IS WHAT KEEPS THIS PARAMETER OPTIONAL. DuckDB 2.0 treats a keyword-only
	// parameter WITHOUT a default as REQUIRED (1.5's `named_parameters` were always optional), so
	// omitting it fails to bind at all — measured: `fluid_replacement_query('…')` reported *no function
	// matches … (STRING_LITERAL)* while the same call WITH `params :=` bound. A NULL default is exactly
	// equivalent to absence here, because the marshalling already substitutes NULL for an omitted named
	// argument; FillNamedDefaults simply does that substitution one layer earlier.
	for (auto &n : named) {
		sig.AddKeywordOnly(Identifier(n.first), n.second, Value());
	}
}

// positional fields first, then the NAMED ones (tagged fabricator.param_style="named", split by `styles`). A
// SQLNULL-declared parameter is the "accept any value" marker (registered as ANY so DuckDB passes the literal
// UNCAST and its runtime type survives). Shared by the global (load-time) and catalog (attach-time) paths.
void FabricatorBuildSqlGenSignature(const vector<string> &all_names, const vector<LogicalType> &all_types,
                                    const vector<FabricatorParamStyle> &styles, TableFunction &tf,
                                    vector<string> &arg_names,
                                    vector<LogicalType> &arg_types, idx_t *out_varargs_index) {
	vector<LogicalType> positional;
	vector<std::pair<string, LogicalType>> sig_named;
	LogicalType sig_tail(LogicalTypeId::INVALID);
	if (out_varargs_index) {
		*out_varargs_index = DConstants::INVALID_INDEX;
	}
	for (idx_t k = 0; k < all_names.size(); k++) {
		auto style = k < styles.size() ? styles[k] : FabricatorParamStyle::POSITIONAL;
		auto type = all_types[k].id() == LogicalTypeId::SQLNULL ? LogicalType::ANY : all_types[k];
		if (style == FabricatorParamStyle::NAMED) {
			// collected, not emitted here: a keyword-only parameter must follow the variadic tail, or it
			// would be counted into the fixed prefix (see FabricatorBuildInOutSignature).
			sig_named.emplace_back(all_names[k], type);
			continue;
		}
		if (style == FabricatorParamStyle::VARARGS) {
			// NOT an argument slot — it names the TYPE of every argument past the declared ones. It stays in
			// the DECLARATION (arg_names/arg_types) because FabricatorSqlGenBindReplace expands it per call;
			// only `tf.arguments` must omit it, or DuckDB would demand a value for the tail itself.
			sig_tail = FabricatorVarArgsType(all_types[k]);
			if (out_varargs_index) {
				*out_varargs_index = arg_names.size();
			}
		} else {
			positional.push_back(type);
		}
		arg_names.push_back(all_names[k]);
		arg_types.push_back(type);
	}
	// 2.0: one ordered parameter list — positionals first, then the variadic tail (see
	// FabricatorBuildInOutSignature for why the order is load-bearing).
	auto &sig = tf.GetSignature();
	for (auto &t : positional) {
		sig.AddParameter(t);
	}
	if (sig_tail.id() != LogicalTypeId::INVALID) {
		sig.AddArgs("args", sig_tail);
	}
	for (auto &n : sig_named) {
		sig.AddKeywordOnly(Identifier(n.first), n.second, Value()); // optional: see the note above
	}
}

unique_ptr<TableRef> FabricatorSqlGenBindReplace(ClientContext &context, TableFunctionBindInput &input) {
	auto &info = input.info->Cast<FabricatorTableFunctionInfo>();
	// The generator may use its provider connection at bind time (a catalog-bound one listing matching
	// tables) and/or read through the host FS; establish the transaction + opener ambients. Harmless for a
	// global function (handle 0 — set_active_txn ignores the handle, the opener is just made available).
	FabricatorSetActiveTxn(info.handle, context);

	// The 1-row constant-arg batch: POSITIONAL args in declared order, then the SUPPLIED named parameters by
	// name (the binder has already validated the names and cast each value to its declared type — except an
	// ANY-declared one, whose runtime type is preserved on purpose).
	vector<LogicalType> arg_types;
	vector<string> arg_names;
	vector<Value> arg_values = input.inputs;
	// A VARIADIC generator's call is wider than its declaration; expand before the named parameters are
	// appended, so the tail keeps its positional block. Non-variadic => the declaration, unchanged.
	FabricatorExpandVarArgs(info.varargs_index, info.arg_names, info.arg_types, arg_values, arg_names,
	                        arg_types);
	for (auto &kv : input.named_parameters) {
		arg_names.push_back(kv.first.GetIdentifierName());
		arg_types.push_back(kv.second.type());
		arg_values.push_back(kv.second);
	}

	auto properties = fabricator::BoundaryClientProperties(context);
	auto extension_types = ArrowTypeExtensionData::GetExtensionTypes(context, arg_types);

	// The catalog ALIAS (what the user wrote in ATTACH) is only known here — a catalog-bound generator needs
	// it to emit qualified references back into its own catalog. Empty for a global function.
	string sql;
	if (arg_types.empty()) {
		// A generator called with NO arguments AT ALL — which a VARIADIC one legitimately can be, since its
		// minimum arity is the declared prefix and that may be empty. Pass NO stream rather than an empty
		// one: a zero-FIELD Arrow schema cannot cross in either direction (Apache.Arrow raises
		// ArgumentNullException on 'fields'), so merely CONSTRUCTING the producer fails the bind with an
		// error that names nothing recognizable. The managed side already reads a null args stream as an
		// empty batch (SqlGen.Generate), so the generator's own arity rule is what refuses the call.
		// ⚠ Same rule and same reason as the zero-argument branch in FabricatorTableFunctionBind — it was
		// simply unreachable here until a generator could have minimum arity 0.
		sql = fabricator::GenerateTableSql(info.handle, info.schema_path, info.func, info.catalog_name, nullptr);
	} else {
		fabricator::ArrowProducer producer(arg_types, arg_names, properties);
		DataChunk chunk;
		chunk.Initialize(Allocator::DefaultAllocator(), arg_types);
		for (idx_t c = 0; c < arg_values.size(); c++) {
			chunk.SetValue(c, 0, arg_values[c].DefaultCastAs(arg_types[c]));
		}
		chunk.SetCardinality(1);
		ArrowAppender appender(arg_types, 1, properties, extension_types);
		appender.Append(chunk, 0, 1, 1);
		ArrowArray array = appender.Finalize();
		fabricator::FixNullTypedChildren(array, arg_types); // an ANY parameter given a bare NULL
		producer.AddBatch(array);
		producer.Finish();
		sql = fabricator::GenerateTableSql(info.handle, info.schema_path, info.func, info.catalog_name,
		                                   producer.Stream());
	}
	return FabricatorParseGeneratedSelect(sql, context, info.func);
}


// =============================================================================
// Phase 6 streaming table-in-out EXCHANGE operator (read-only). Replaces the push/materialize model
// above for custom C# in-out (and, in 6.2, discovered TVFs): two pull-based Arrow streams coordinated by
// a C++ "gate" mutex, no per-chunk materialization. The host exports the INPUT stream (its get_next hands
// the current gate-holder's one input chunk to C#); C# exports the OUTPUT stream, which the host pulls —
// a non-empty batch = HAVE_MORE_OUTPUT, a length-0 batch = NEED_MORE_INPUT (the per-input sentinel C#
// yields), a released array = FINISHED. One binding (bound once) runs one exchange per execution. EOF is
// the injected OperatorFinalize (sets input_eof + drains), not a producer counter. See abi.h / the plan.
// =============================================================================

struct FabricatorExchangeGlobalState;

// Refcounted, on the bind data (survives prepared re-executions). Owns the bound binding handle (freed
// once via inout_bind_close) and points at the CURRENT execution's global state for the EOF signal.
struct ExchangeHolder {
	mutex lock;
	FabricatorHandle binding = nullptr;
	FabricatorExchangeGlobalState *active = nullptr; // set at init_global; cleared at its dtor
	~ExchangeHolder();
	void Finish(ClientContext &context); // forwards to active->FinishEof (single all-input-done signal)
};

struct FabricatorExchangeGlobalState : public GlobalTableFunctionState {
	mutex gate;                  // serializes one input chunk's full cycle across parallel branch pipelines
	ArrowArray slot {};          // the single input handoff (set by the gate-holder, moved out by input get_next)
	bool slot_full = false;
	bool input_eof = false;
	bool finished = false;
	duckdb::unique_ptr<fabricator::ArrowStreamReader> reader; // the C# output stream (sentinel-aware pull)
	// Captured for the host-side input stream's get_schema/get_next callbacks.
	vector<LogicalType> input_types;
	vector<string> input_names;
	ClientProperties props;
	string input_error;
	ExchangeHolder *holder = nullptr;
	//! This execution's projection hint (EMPTY = none) and, when the callee IGNORED it, the wire column
	//! carrying each output column. Per EXECUTION, not per binding — unlike the collector's, which lives on
	//! its holder because OpenExchange runs in a later phase.
	vector<int32_t> projected;
	vector<idx_t> wire_map;

	//! Drain one slice into `output`, picking the projected columns out when the callee ignored the hint.
	//!
	//! ⚠ The scratch chunk is FRESH per drain and `output` REFERENCES its vectors, which keeps them alive by
	//! refcount after it goes out of scope — the same reason the collector's DrainMapped and the lateral's
	//! DrainOwned allocate rather than reusing a member: a reused chunk's Reset() restores the same buffers,
	//! so the next drain would overwrite rows already handed downstream.
	void DrainMapped(ClientContext &context, DataChunk &output) {
		if (wire_map.empty()) {
			reader->Drain(output); // the exchange already produced exactly these columns
			return;
		}
		DataChunk wire;
		wire.Initialize(Allocator::Get(context), reader->Types());
		reader->Drain(wire);
		for (idx_t c = 0; c < wire_map.size() && c < output.ColumnCount(); c++) {
			output.data[c].Reference(wire.data[wire_map[c]]);
		}
		output.SetCardinality(wire.size());
	}

	idx_t MaxThreads() const override {
		return 1; // intra-pipeline cap; parallel UNION branches are separate pipelines (serialized by the gate)
	}

	// Single "all input consumed" action (idempotent): mark EOF and drain the output to its terminal null so
	// the managed DoExchange exits its loop and disposes (commit / connection close). Read-only => no tail rows.
	void FinishEof(ClientContext &context) {
		lock_guard<mutex> guard(gate);
		if (finished) {
			return;
		}
		finished = true;
		input_eof = true;
		if (!reader) {
			return;
		}
		DataChunk scratch;
		scratch.Initialize(Allocator::Get(context), reader->Types());
		while (true) {
			auto pr = reader->Pull();
			if (pr == fabricator::ArrowStreamReader::PullResult::END) {
				break;
			}
			if (pr == fabricator::ArrowStreamReader::PullResult::DATA) {
				while (reader->HasPending()) {
					reader->Drain(scratch);
				}
			}
		}
	}

	~FabricatorExchangeGlobalState() override {
		// Release the output stream first (the managed dispose tears down the exchange + the imported input
		// stream, so input get_next won't fire again), THEN free the slot.
		reader.reset();
		if (slot_full && slot.release) {
			slot.release(&slot);
		}
		if (holder) {
			lock_guard<mutex> guard(holder->lock);
			if (holder->active == this) {
				holder->active = nullptr;
			}
		}
	}
};

ExchangeHolder::~ExchangeHolder() {
	if (binding) {
		fabricator::InOutBindClose(binding); // best-effort; swallows errors
		binding = nullptr;
	}
}

void ExchangeHolder::Finish(ClientContext &context) {
	lock_guard<mutex> guard(lock);
	if (active) {
		active->FinishEof(context);
	}
}

// Bind data (reused across prepared re-executions; the holder is shared, the binding bound once).
struct FabricatorExchangeBindData : public TableFunctionData {
	FabricatorHandle handle = nullptr;
	//! The function's schema, outermost first (ABI v97); EMPTY for a global (connection-free) function.
	vector<string> schema_path;
	string func;
	vector<LogicalType> input_types;
	vector<string> input_names;
	shared_ptr<ExchangeHolder> holder;
	//! The binding's FULL declared output width — what a narrowed column list indexes INTO. Kept because
	//! `return_types` is the host's and is already narrowed by the time init_global runs.
	idx_t output_width = 0;
};

struct FabricatorExchangeLocalState : public LocalTableFunctionState {
	FabricatorExchangeGlobalState *gstate = nullptr; // set at init_local; outlives every local state
	bool owns_gate = false; // this thread holds the gate for the current input chunk's cycle

	//! ⚠⚠ RELEASES AN ABANDONED TENURE, and without it an early-stopped pipeline DEADLOCKS OR HANGS.
	//!
	//! The operator holds the gate across a HAVE_MORE_OUTPUT return and releases it only on its NEXT
	//! invocation (SENTINEL/END) — so a LIMIT satisfied before it is pulled again leaves the tenure open
	//! forever, and `FinishEof` then blocks on it. MEASURED: `SELECT … FROM my_inout(…) LIMIT 1`.
	//!
	//! ⚠ THREE FACTS MAKE THIS THE RIGHT RELEASE POINT, and all three were MEASURED rather than assumed,
	//! because the obvious alternative (have FinishEof recognise and adopt its own tenure) was built and is
	//! STRICTLY WORSE — it fixes nothing in the common case and converts the error into a HANG:
	//!   1. a local state is destroyed BEFORE the finalize operator's OperatorFinalize runs, so the gate is
	//!      already free when FinishEof arrives;
	//!   2. it is destroyed ON THE THREAD THAT TOOK ITS OWN LOCK — which is what makes unlock() here legal
	//!      at all, since a std::mutex may only be unlocked by its owner;
	//!   3. FinishEof runs on a FOREIGN thread (measured: `verify_plugin_fluid`, 15 calls, never the
	//!      holder), which is exactly why an owner-adoption fix could not work.
	//! See docs/fluid-templating.md §37.5-§37.7.
	~FabricatorExchangeLocalState() override {
		if (owns_gate && gstate) {
			owns_gate = false;
			gstate->gate.unlock();
		}
	}
};

// Host-side INPUT stream callbacks. private_data == the global state. Only the current gate-holder sets the
// slot, and C# pulls exactly once per tenure (after the sentinel), so a "slot empty, not EOF" pull means the
// transform read ahead of the gate (a missing sentinel) — surfaced as a stream error, never silent.
int ExchangeInputGetSchema(ArrowArrayStream *stream, ArrowSchema *out) {
	auto *g = reinterpret_cast<FabricatorExchangeGlobalState *>(stream->private_data);
	ArrowConverter::ToArrowSchema(out, g->input_types, g->input_names, g->props);
	return 0;
}
int ExchangeInputGetNext(ArrowArrayStream *stream, ArrowArray *out) {
	auto *g = reinterpret_cast<FabricatorExchangeGlobalState *>(stream->private_data);
	if (g->slot_full) {
		*out = g->slot; // move the gate-holder's chunk to C#
		g->slot = ArrowArray {};
		g->slot_full = false;
		return 0;
	}
	if (g->input_eof) {
		out->release = nullptr; // EOF
		return 0;
	}
	g->input_error = "Fabricator: in-out transform requested input before yielding a sentinel (single-slot gate)";
	return 1;
}
const char *ExchangeInputGetLastError(ArrowArrayStream *stream) {
	auto *g = reinterpret_cast<FabricatorExchangeGlobalState *>(stream->private_data);
	return g->input_error.empty() ? nullptr : g->input_error.c_str();
}
void ExchangeInputRelease(ArrowArrayStream *stream) {
	stream->release = nullptr; // the global state (private_data) is not owned by the stream
}

// Bind: resolve the binding + its full output schema via inout_bind (no cost args for custom in-out yet).
unique_ptr<FunctionData> FabricatorExchangeBind(ClientContext &context, TableFunctionBindInput &input,
                                              vector<LogicalType> &return_types, vector<Identifier> &names) {
	auto &info = input.info->Cast<FabricatorTableFunctionInfo>();
	// ⚠⚠ THE AMBIENTS, and the BIND needs them as much as the scan does: this crossing runs the author's
	// Bind(), which may reach the host — open a pinned connection, read a file, resolve a setting. Without
	// them the managed side reads whatever the LAST crossing left, and AmbientOpener is a raw
	// ClientContext* whose connection may be gone. MEASURED as `host_connection_open failed: vector too
	// long` — CaptureSession dereferencing a dangling pointer, non-zero so the null guard waved it through,
	// and reproducible only with an earlier statement in the same session to leave one behind. Latent until
	// a binding did host work in Bind (fluid_query_batch's schema probe); FabricatorSetActiveTxn's own
	// comment already named "a global collector/in-out" as the case it is for.
	FabricatorSetActiveTxn(info.handle, context);
	auto bind_data = make_uniq<FabricatorExchangeBindData>();
	bind_data->handle = info.handle;
	bind_data->schema_path = info.schema_path;
	bind_data->func = info.func;
	bind_data->holder = make_shared_ptr<ExchangeHolder>();
	for (idx_t i = 0; i < input.input_table_types.size(); i++) {
		bind_data->input_types.push_back(input.input_table_types[i]);
		bind_data->input_names.push_back(input.input_table_names[i].GetIdentifierName());
	}

	auto props = fabricator::BoundaryClientProperties(context);
	ArrowSchema input_schema;
	std::memset(&input_schema, 0, sizeof(input_schema));
	ArrowConverter::ToArrowSchema(&input_schema, bind_data->input_types, bind_data->input_names, props);

	// Marshal the constant args into a 1-row Arrow stream for inout_bind — e.g.
	// daxevaltable(<input>, expression := 'EVALUATE …'), or a POSITIONAL cost arg. A function with no declared
	// args supplies none => args stays null (unchanged behavior).
	vector<LogicalType> arg_types;
	vector<string> arg_names;
	vector<Value> arg_values;
	FabricatorMarshalInOutArgs(info, input, arg_names, arg_types, arg_values);
	fabricator::ArrowProducer arg_producer(arg_types, arg_names, props);
	ArrowArrayStream *args_ptr = nullptr;
	if (!arg_values.empty()) {
		DataChunk chunk;
		chunk.Initialize(Allocator::DefaultAllocator(), arg_types);
		for (idx_t c = 0; c < arg_values.size(); c++) {
			chunk.SetValue(c, 0, arg_values[c].DefaultCastAs(arg_types[c]));
		}
		chunk.SetCardinality(1);
		auto extension_types = ArrowTypeExtensionData::GetExtensionTypes(context, arg_types);
		ArrowAppender appender(arg_types, 1, props, extension_types);
		appender.Append(chunk, 0, 1, 1);
		ArrowArray array = appender.Finalize();
		fabricator::FixNullTypedChildren(array, arg_types); // an ANY parameter given a bare NULL
		arg_producer.AddBatch(array);
		arg_producer.Finish();
		args_ptr = arg_producer.Stream();
	}

	ArrowArrayStream out_schema;
	std::memset(&out_schema, 0, sizeof(out_schema));
	bind_data->holder->binding =
	    fabricator::InOutBind(info.handle, info.schema_path, info.func, args_ptr, input_schema, out_schema);

	ArrowSchemaWrapper schema_root;
	if (out_schema.get_schema(&out_schema, &schema_root.arrow_schema) != 0) {
		// Copy the error BEFORE release: get_last_error's pointer lives in the stream's
		// private data, which release frees.
		string msg;
		if (out_schema.get_last_error) {
			if (const char *err = out_schema.get_last_error(&out_schema)) {
				msg = err;
			}
		}
		if (out_schema.release) {
			out_schema.release(&out_schema);
		}
		throw IOException(string("fabricator: failed to read in-out exchange output schema") +
		                  (msg.empty() ? string() : ": " + msg));
	}
	if (out_schema.release) {
		out_schema.release(&out_schema);
	}
	ArrowTableSchema arrow_table;
	ArrowTableFunction::PopulateArrowTableSchema(context, arrow_table, schema_root.arrow_schema);
	for (int64_t i = 0; i < schema_root.arrow_schema.n_children; i++) {
		auto &child = *schema_root.arrow_schema.children[i];
		names.push_back(Identifier(child.name ? string(child.name) : "column" + to_string(i)));
		return_types.push_back(arrow_table.GetColumns().at((idx_t)i)->GetDuckType(true));
	}
	bind_data->output_width = return_types.size();
	return std::move(bind_data);
}

//! The narrowed column list as a projection HINT, or EMPTY for "send the full width".
//!
//! ⚠ EMPTY deliberately conflates two situations, because they want the same answer: the caller reads every
//! column in order (so there is nothing to narrow), or the get carries a column we do not declare — a virtual
//! column, or a correlated passthrough — which cannot be indexed into the callee's own schema.
//!
//! Shared by the streaming exchange and the collector rather than written twice: the two differ only in WHERE
//! they stash the result, and a rule written twice is a rule that drifts.
static vector<int32_t> FabricatorProjectionHint(const vector<column_t> &column_ids, idx_t output_width) {
	bool identity = column_ids.size() == output_width;
	for (idx_t i = 0; i < column_ids.size() && identity; i++) {
		identity = column_ids[i] == i;
	}
	if (identity) {
		return vector<int32_t>();
	}
	vector<int32_t> projected;
	for (auto id : column_ids) {
		if (id >= output_width) {
			return vector<int32_t>();
		}
		projected.push_back((int32_t)id);
	}
	return projected;
}

unique_ptr<GlobalTableFunctionState> FabricatorExchangeInitGlobal(ClientContext &context,
                                                               TableFunctionInitInput &input) {
	auto &bind = input.bind_data->Cast<FabricatorExchangeBindData>();
	auto gstate = make_uniq<FabricatorExchangeGlobalState>();
	gstate->holder = bind.holder.get();
	gstate->input_types = bind.input_types;
	gstate->input_names = bind.input_names;
	gstate->props = fabricator::BoundaryClientProperties(context);

	ArrowArrayStream input_stream;
	std::memset(&input_stream, 0, sizeof(input_stream));
	input_stream.private_data = gstate.get();
	input_stream.get_schema = ExchangeInputGetSchema;
	input_stream.get_next = ExchangeInputGetNext;
	input_stream.get_last_error = ExchangeInputGetLastError;
	input_stream.release = ExchangeInputRelease;

	ArrowArrayStream output_stream;
	std::memset(&output_stream, 0, sizeof(output_stream));
	// A proc `_each` runs its per-row EXEC on DuckDB's pinned write connection (BeginWrite), so the binding
	// must see this transaction's id when it opens that connection (read-your-writes + commit/rollback with
	// DuckDB's transaction). The id rides the per-thread ambient; also re-set in the Execute function (the
	// connection is opened lazily on the first output pull there). See docs/transaction-concurrency.md.
	FabricatorSetActiveTxn(nullptr, context);
	// ⚠ THE PROJECTION, read here because TableFunctionInitInput is the only place the narrowed column list
	// is handed to us, and the exchange is opened in this same call — so unlike the collector there is
	// nothing to stash it on: hint, open, and classify the reply all happen together.
	gstate->projected = FabricatorProjectionHint(input.column_ids, bind.output_width);
	fabricator::InOutExchangeOpen(bind.holder->binding, input_stream, gstate->projected, output_stream);
	gstate->reader = make_uniq<fabricator::ArrowStreamReader>(context, output_stream);
	// ⚠⚠ TWO LEGAL SHAPES, told apart by the WIDTH THE STREAM DECLARES rather than by a batch — the same rule
	// the collector uses, and for the same reason: the schema is read before the first batch, so a callee that
	// produces NO rows must still be classifiable. A callee that honoured the hint declares the narrow schema
	// and the drain goes straight through; one that ignored it declares its full schema and the host picks the
	// projected columns out, which is what lets this ship without touching a single existing in-out callee.
	if (!gstate->projected.empty() && gstate->reader->Types().size() != gstate->projected.size()) {
		for (auto idx : gstate->projected) {
			gstate->wire_map.push_back((idx_t)idx);
		}
	}

	lock_guard<mutex> guard(bind.holder->lock);
	bind.holder->active = gstate.get();
	return std::move(gstate);
}

unique_ptr<LocalTableFunctionState> FabricatorExchangeInitLocal(ExecutionContext &, TableFunctionInitInput &,
                                                              GlobalTableFunctionState *global_state) {
	auto state = make_uniq<FabricatorExchangeLocalState>();
	// The destructor needs it to release an abandoned tenure; the global state outlives every local state.
	state->gstate = &global_state->Cast<FabricatorExchangeGlobalState>();
	return std::move(state);
}

// The gate-based operator. The gate is held across the whole chunk cycle (multiple Execute calls during
// HAVE_MORE_OUTPUT) — ownership in the per-thread local state — and released on the sentinel/EOF or on a
// thrown managed error (so the gate never leaks).
OperatorResultType FabricatorExchangeFunction(ExecutionContext &context, TableFunctionInput &data, DataChunk &input,
                                            DataChunk &output) {
	auto &bind = data.bind_data->Cast<FabricatorExchangeBindData>();
	auto &g = data.global_state->Cast<FabricatorExchangeGlobalState>();
	auto &l = data.local_state->Cast<FabricatorExchangeLocalState>();
	// A proc `_each` opens its pinned write connection (BeginWrite) lazily on the first output pull below,
	// which runs on THIS thread — so set the active transaction id here so it joins DuckDB's transaction
	// (read-your-writes + commit/rollback with DuckDB). Harmless for a TVF `_each` (its own read connection).
	FabricatorSetActiveTxn(nullptr, context.client);
	try {
		if (!l.owns_gate) {
			if (input.size() == 0) {
				output.SetCardinality(0);
				return OperatorResultType::NEED_MORE_INPUT;
			}
			g.gate.lock();
			l.owns_gate = true;
			// Export this input chunk into the single slot for the C# input pull.
			auto props = fabricator::BoundaryClientProperties(context.client);
			auto ext = ArrowTypeExtensionData::GetExtensionTypes(context.client, bind.input_types);
			ArrowAppender appender(bind.input_types, input.size(), props, ext);
			appender.Append(input, 0, input.size(), input.size());
			g.slot = appender.Finalize();
			g.slot_full = true;
		}
		// Drain a pending output array (one C# batch may exceed STANDARD_VECTOR_SIZE).
		if (g.reader->HasPending()) {
			g.DrainMapped(context.client, output);
			return OperatorResultType::HAVE_MORE_OUTPUT;
		}
		auto pr = g.reader->Pull();
		if (pr == fabricator::ArrowStreamReader::PullResult::SENTINEL) {
			l.owns_gate = false;
			g.gate.unlock(); // hand the gate to the next branch
			output.SetCardinality(0);
			return OperatorResultType::NEED_MORE_INPUT;
		}
		if (pr == fabricator::ArrowStreamReader::PullResult::END) {
			l.owns_gate = false;
			g.gate.unlock();
			output.SetCardinality(0);
			return OperatorResultType::FINISHED;
		}
		g.DrainMapped(context.client, output);
		return OperatorResultType::HAVE_MORE_OUTPUT;
	} catch (...) {
		if (l.owns_gate) {
			l.owns_gate = false;
			g.gate.unlock(); // never leak the gate on a managed error
		}
		throw;
	}
}

// -----------------------------------------------------------------------------

// The exchange analog: forwards rows 1:1 and drives the exchange EOF (set input_eof + drain the output to
// terminal-null so the managed DoExchange finishes + disposes) once, sink-level, after all branches.
class FabricatorExchangeFinalizePhysical : public PhysicalOperator {
public:
	FabricatorExchangeFinalizePhysical(PhysicalPlan &physical_plan, vector<LogicalType> types,
	                                 idx_t estimated_cardinality, shared_ptr<ExchangeHolder> holder)
	    : PhysicalOperator(physical_plan, PhysicalOperatorType::EXTENSION, std::move(types), estimated_cardinality),
	      holder(std::move(holder)) {
	}

	shared_ptr<ExchangeHolder> holder;

	string GetName() const override {
		return "FABRICATOR_INOUT_EXCHANGE_FINALIZE";
	}

	OperatorResultType Execute(ExecutionContext &, DataChunk &input, DataChunk &chunk, GlobalOperatorState &,
	                           OperatorState &) const override {
		chunk.Reference(input);
		return OperatorResultType::NEED_MORE_INPUT;
	}

	bool ParallelOperator() const override {
		return true;
	}

	bool RequiresOperatorFinalize() const override {
		return true;
	}

	OperatorFinalResultType OperatorFinalize(Pipeline &, Event &, ClientContext &context,
	                                         OperatorFinalizeInput &) const override {
		holder->Finish(context); // single all-input-done signal (idempotent): EOF + drain
		return OperatorFinalResultType::FINISHED;
	}
};

struct FabricatorExchangeFinalizeOperator : public LogicalExtensionOperator {
	explicit FabricatorExchangeFinalizeOperator(unique_ptr<LogicalOperator> child, shared_ptr<ExchangeHolder> holder)
	    : holder(std::move(holder)) {
		children.push_back(std::move(child));
	}

	shared_ptr<ExchangeHolder> holder;

	PhysicalOperator &CreatePlan(ClientContext &, PhysicalPlanGenerator &planner) override {
		auto &child_plan = planner.CreatePlan(*children[0]);
		auto &op = planner.Make<FabricatorExchangeFinalizePhysical>(children[0]->types,
		                                                          children[0]->estimated_cardinality, holder);
		op.children.push_back(child_plan);
		return op;
	}

	vector<ColumnBinding> GetColumnBindings() override {
		return children[0]->GetColumnBindings();
	}

	void ResolveTypes() override {
		types = children[0]->types;
	}

	string GetExtensionName() const override {
		return "fabricator_inout_exchange_finalize";
	}
};

// =============================================================================
// COLLECTOR table-in-out (pipeline breaker). The second in-out execution shape (alongside the streaming
// exchange above): a Sink+Source operator that buffers ALL input, then (once, after all branches) opens the
// exchange and STREAMS the output (the Source pulls the C# output one vector-slice at a time — no output
// materialization). Right for whole-table transforms (output depends on all input). Reuses the inout_bind /
// inout_exchange_open ABI verbatim — only the OPERATOR differs (no gate, no per-chunk sentinel; the C# input
// stream is a plain buffered producer, so the binding reads all input before yielding). Input is fully
// buffered (inherent); output is streamed. See docs/inout-collector-mode.md.
// =============================================================================

// Refcounted, on the bind data. Survives prepared re-executions AND the sink->source boundary, so it owns
// everything the Source needs: the bound binding handle (freed via inout_bind_close), the per-execution input
// buffer (ALL input, as Arrow — the in-out Execute appends to it during the sink phase), and the C# output
// stream reader (opened at Finalize, pulled LAZILY by the Source). The input producer lives HERE (not in the
// in-out global state) because C# reads it only on the first Source pull — by which point the in-out's global
// state may already be gone; the holder outlives both phases.
struct CollectorHolder {
	mutex lock;
	FabricatorHandle binding = nullptr;
	vector<LogicalType> input_types; // input table columns (set at bind; for the producer + Execute appender)
	vector<string> input_names;
	ClientProperties props;          // boundary props for the input producer (set at init_global)
	// per-execution (reset at init_global):
	duckdb::unique_ptr<fabricator::ArrowProducer> input_producer; // ALL input buffered here; drained by C# lazily
	bool opened = false;                                        // exchange opened (Finalize ran)
	duckdb::unique_ptr<fabricator::ArrowStreamReader> reader;     // C# output stream; Source pulls vector-slices
	bool source_done = false;
	//! The output-column indices this PLAN reads (ABI v87). EMPTY = all of them. Set at init_global from the
	//! get's narrowed column list; the projection belongs to the plan, not to a chunk.
	vector<int32_t> projected;
	//! Per OUTPUT column, the WIRE column carrying it — EMPTY when the exchange narrowed itself and the
	//! drain can go straight into the output chunk. Set in OpenExchange, once the stream's width is known.
	vector<idx_t> wire_map;
	~CollectorHolder();
	void OpenExchange(ClientContext &context); // single all-input-done: Finish input + open exchange (keep reader)
};

// Trivial per-execution state. Its init (FabricatorCollectorInitGlobal) resets the holder's per-execution buffer.
struct FabricatorCollectorGlobalState : public GlobalTableFunctionState {
	idx_t MaxThreads() const override {
		return 1;
	}
};

// Bind data (reused across prepared re-executions; the holder is shared, the binding bound once).
struct FabricatorCollectorBindData : public TableFunctionData {
	FabricatorHandle handle = nullptr;
	//! The function's schema, outermost first (ABI v97); EMPTY for a global (connection-free) function.
	vector<string> schema_path;
	string func;
	shared_ptr<CollectorHolder> holder;
	//! The binding's FULL declared output width — what a narrowed column list indexes INTO. Kept because
	//! `return_types` is the host's and is already narrowed by the time init_global runs.
	idx_t output_width = 0;
};

struct FabricatorCollectorLocalState : public LocalTableFunctionState {};

CollectorHolder::~CollectorHolder() {
	// Release the output reader FIRST (its C# dispose releases the imported input stream, which points at the
	// producer), THEN the producer, THEN the binding.
	reader.reset();
	input_producer.reset();
	if (binding) {
		fabricator::InOutBindClose(binding); // best-effort; swallows errors
		binding = nullptr;
	}
}

//! Per OUTPUT column, the WIRE column carrying it — EMPTY when the exchange already narrowed itself, in
//! which case the drain goes straight into the output chunk.
void CollectorHolder::OpenExchange(ClientContext &context) {
	lock_guard<mutex> guard(lock);
	if (opened) {
		return;
	}
	opened = true;
	// Read-only / custom collectors don't touch DuckDB's write transaction; set a null active txn for
	// consistency (a future SQL-backed collector opening a connection in Collect would pick it up).
	FabricatorSetActiveTxn(nullptr, context);
	if (!input_producer) {
		return; // input pipeline never ran (empty plan) — the Source sees no reader => FINISHED (no rows)
	}
	input_producer->Finish(); // no more input batches
	ArrowArrayStream out_stream;
	std::memset(&out_stream, 0, sizeof(out_stream));
	// Open the exchange: C# Collect is wired up but LAZY — it doesn't read the (now fully buffered) input until
	// the Source pulls the first output batch. The Source then drains `reader` one vector-slice at a time, so
	// the output is STREAMED (never materialized). The reader holds `context` by reference (the query context,
	// valid through the source phase).
	fabricator::InOutExchangeOpen(binding, *input_producer->Stream(), projected, out_stream);
	reader = make_uniq<fabricator::ArrowStreamReader>(context, out_stream);
	// ⚠⚠ TWO LEGAL SHAPES, and here they are told apart by the WIDTH THE STREAM DECLARES rather than by a
	// batch: a collector's output crosses as ONE stream whose schema is read before the first batch, so an
	// EMPTY result must be classifiable too. A collector that honoured the hint declares the narrow schema
	// and the drain goes straight through; one that ignored it declares its full schema and the host picks
	// the projected columns out — which is what lets this ship without touching an existing collector.
	if (!projected.empty() && reader->Types().size() != projected.size()) {
		for (auto idx : projected) {
			wire_map.push_back((idx_t)idx);
		}
	}
}

// Bind: resolve the binding + its full output schema via inout_bind (identical to the streaming exchange bind,
// but stores a CollectorHolder + the output types for the Source). Cost args (named parameters) marshaled the
// same way so a collector can take constant args (e.g. a future daxevaltable).
unique_ptr<FunctionData> FabricatorCollectorBind(ClientContext &context, TableFunctionBindInput &input,
                                               vector<LogicalType> &return_types, vector<Identifier> &names) {
	auto &info = input.info->Cast<FabricatorTableFunctionInfo>();
	// ⚠⚠ THE AMBIENTS, and the BIND needs them as much as the scan does: this crossing runs the author's
	// Bind(), which may reach the host — open a pinned connection, read a file, resolve a setting. Without
	// them the managed side reads whatever the LAST crossing left, and AmbientOpener is a raw
	// ClientContext* whose connection may be gone. MEASURED as `host_connection_open failed: vector too
	// long` — CaptureSession dereferencing a dangling pointer, non-zero so the null guard waved it through,
	// and reproducible only with an earlier statement in the same session to leave one behind. Latent until
	// a binding did host work in Bind (fluid_query_batch's schema probe); FabricatorSetActiveTxn's own
	// comment already named "a global collector/in-out" as the case it is for.
	FabricatorSetActiveTxn(info.handle, context);
	auto bind_data = make_uniq<FabricatorCollectorBindData>();
	bind_data->handle = info.handle;
	bind_data->schema_path = info.schema_path;
	bind_data->func = info.func;
	bind_data->holder = make_shared_ptr<CollectorHolder>();
	auto &holder = *bind_data->holder;
	for (idx_t i = 0; i < input.input_table_types.size(); i++) {
		holder.input_types.push_back(input.input_table_types[i]);
		holder.input_names.push_back(input.input_table_names[i].GetIdentifierName());
	}

	auto props = fabricator::BoundaryClientProperties(context);
	ArrowSchema input_schema;
	std::memset(&input_schema, 0, sizeof(input_schema));
	ArrowConverter::ToArrowSchema(&input_schema, holder.input_types, holder.input_names, props);

	// Marshal the constant args (positional and/or named) into a 1-row Arrow stream (else null). Same helper as
	// the streaming exchange bind — see FabricatorMarshalInOutArgs.
	vector<LogicalType> arg_types;
	vector<string> arg_names;
	vector<Value> arg_values;
	FabricatorMarshalInOutArgs(info, input, arg_names, arg_types, arg_values);
	fabricator::ArrowProducer arg_producer(arg_types, arg_names, props);
	ArrowArrayStream *args_ptr = nullptr;
	if (!arg_values.empty()) {
		DataChunk chunk;
		chunk.Initialize(Allocator::DefaultAllocator(), arg_types);
		for (idx_t c = 0; c < arg_values.size(); c++) {
			chunk.SetValue(c, 0, arg_values[c].DefaultCastAs(arg_types[c]));
		}
		chunk.SetCardinality(1);
		auto extension_types = ArrowTypeExtensionData::GetExtensionTypes(context, arg_types);
		ArrowAppender appender(arg_types, 1, props, extension_types);
		appender.Append(chunk, 0, 1, 1);
		ArrowArray array = appender.Finalize();
		fabricator::FixNullTypedChildren(array, arg_types); // an ANY parameter given a bare NULL
		arg_producer.AddBatch(array);
		arg_producer.Finish();
		args_ptr = arg_producer.Stream();
	}

	ArrowArrayStream out_schema;
	std::memset(&out_schema, 0, sizeof(out_schema));
	bind_data->holder->binding =
	    fabricator::InOutBind(info.handle, info.schema_path, info.func, args_ptr, input_schema, out_schema);

	ArrowSchemaWrapper schema_root;
	if (out_schema.get_schema(&out_schema, &schema_root.arrow_schema) != 0) {
		// Copy the error BEFORE release: get_last_error's pointer lives in the stream's
		// private data, which release frees.
		string msg;
		if (out_schema.get_last_error) {
			if (const char *err = out_schema.get_last_error(&out_schema)) {
				msg = err;
			}
		}
		if (out_schema.release) {
			out_schema.release(&out_schema);
		}
		throw IOException(string("fabricator: failed to read collector output schema") +
		                  (msg.empty() ? string() : ": " + msg));
	}
	if (out_schema.release) {
		out_schema.release(&out_schema);
	}
	ArrowTableSchema arrow_table;
	ArrowTableFunction::PopulateArrowTableSchema(context, arrow_table, schema_root.arrow_schema);
	for (int64_t i = 0; i < schema_root.arrow_schema.n_children; i++) {
		auto &child = *schema_root.arrow_schema.children[i];
		names.push_back(Identifier(child.name ? string(child.name) : "column" + to_string(i)));
		return_types.push_back(arrow_table.GetColumns().at((idx_t)i)->GetDuckType(true));
	}
	bind_data->output_width = return_types.size();
	return std::move(bind_data);
}

unique_ptr<GlobalTableFunctionState> FabricatorCollectorInitGlobal(ClientContext &context,
                                                                TableFunctionInitInput &input) {
	auto &bind = input.bind_data->Cast<FabricatorCollectorBindData>();
	auto &holder = *bind.holder;
	// ⚠ THE PROJECTION, read here because TableFunctionInitInput is the only place the narrowed column list
	// is handed to us, and stashed on the holder because OpenExchange (which needs it) runs later, in the
	// Source phase. `output_width` is the binding's FULL declared width — column_ids indexes into it.
	holder.projected = FabricatorProjectionHint(input.column_ids, bind.output_width);
	// Reset per-execution holder state (a prepared statement may re-execute on the shared holder). Release the
	// prior reader FIRST (its C# dispose releases the prior producer's exported stream) before replacing the
	// producer with a fresh one for this execution.
	lock_guard<mutex> guard(holder.lock);
	holder.reader.reset();
	holder.opened = false;
	holder.source_done = false;
	holder.wire_map.clear();
	holder.props = fabricator::BoundaryClientProperties(context);
	holder.input_producer = make_uniq<fabricator::ArrowProducer>(holder.input_types, holder.input_names, holder.props);
	return make_uniq<FabricatorCollectorGlobalState>();
}

unique_ptr<LocalTableFunctionState> FabricatorCollectorInitLocal(ExecutionContext &, TableFunctionInitInput &,
                                                               GlobalTableFunctionState *) {
	return make_uniq<FabricatorCollectorLocalState>();
}

// The in-out operator function: buffer each input chunk (as Arrow), emit NO rows. The actual output is emitted
// by the injected Sink+Source wrapper after ALL input is collected.
OperatorResultType FabricatorCollectorFunction(ExecutionContext &context, TableFunctionInput &data, DataChunk &input,
                                             DataChunk &output) {
	auto &holder = *data.bind_data->Cast<FabricatorCollectorBindData>().holder;
	if (input.size() > 0) {
		// holder.input_producer + holder.props are set at init_global (before any Execute) and are stable for
		// the execution; AddBatch is internally mutex-guarded, so parallel-branch appends are safe lock-free.
		auto ext = ArrowTypeExtensionData::GetExtensionTypes(context.client, holder.input_types);
		ArrowAppender appender(holder.input_types, input.size(), holder.props, ext);
		appender.Append(input, 0, input.size(), input.size());
		holder.input_producer->AddBatch(appender.Finalize());
	}
	output.SetCardinality(0);
	return OperatorResultType::NEED_MORE_INPUT;
}

// Source state — single-threaded (base MaxThreads()==1); the lock guards the lazy reader pull.
class FabricatorCollectorSourceState : public GlobalSourceState {
public:
	mutex lock;
};

// The pipeline-breaker operator: Sink consumes the (empty) in-out output (just to get the single
// all-branches-done Finalize); Finalize opens the exchange; the Source STREAMS the C# output (pulls the reader
// one vector-slice at a time — no materialization).
class FabricatorCollectorPhysical : public PhysicalOperator {
public:
	FabricatorCollectorPhysical(PhysicalPlan &physical_plan, vector<LogicalType> types, idx_t estimated_cardinality,
	                          shared_ptr<CollectorHolder> holder)
	    : PhysicalOperator(physical_plan, PhysicalOperatorType::EXTENSION, std::move(types), estimated_cardinality),
	      holder(std::move(holder)) {
	}

	shared_ptr<CollectorHolder> holder;

	string GetName() const override {
		return "FABRICATOR_COLLECTOR";
	}

	// ---- Sink (collect all input) ----
	bool IsSink() const override {
		return true;
	}
	SinkResultType Sink(ExecutionContext &, DataChunk &, OperatorSinkInput &) const override {
		// The child in-out emits 0 rows; the actual input buffering happens in its Execute. Nothing to do here
		// except participate in the pipeline so Finalize fires once after all branches.
		return SinkResultType::NEED_MORE_INPUT;
	}
	SinkFinalizeType Finalize(Pipeline &, Event &, ClientContext &context, OperatorSinkFinalizeInput &) const override {
		holder->OpenExchange(context); // single, all-branches-done: open the exchange (the Source streams it)
		return SinkFinalizeType::READY;
	}

	// ---- Source (STREAM the C# output — pull the reader one vector-slice at a time) ----
	bool IsSource() const override {
		return true;
	}
	unique_ptr<GlobalSourceState> GetGlobalSourceState(ClientContext &) const override {
		return make_uniq<FabricatorCollectorSourceState>();
	}
	SourceResultType GetDataInternal(ExecutionContext &context, DataChunk &chunk, OperatorSourceInput &input) const override {
		auto &gstate = input.global_state.Cast<FabricatorCollectorSourceState>();
		lock_guard<mutex> guard(gstate.lock); // single-stream reader; MaxThreads()==1 but guard anyway
		if (!holder->reader || holder->source_done) {
			return SourceResultType::FINISHED;
		}
		// C# Collect runs lazily on THIS pull (sync-over-async on this thread), so (re)set the active txn +
		// host-FS opener here — not just in Finalize/OpenExchange, which may run on a different thread (the
		// per-thread ambient would otherwise be unset here → a host-FS collector like fabricator_delta_write
		// would see a null opener).
		FabricatorSetActiveTxn(nullptr, context.client);
		// Drain a pending array first (one C# output batch may exceed STANDARD_VECTOR_SIZE).
		if (holder->reader->HasPending()) {
			DrainMapped(context.client, chunk);
			return SourceResultType::HAVE_MORE_OUTPUT;
		}
		while (true) {
			auto pr = holder->reader->Pull();
			if (pr == fabricator::ArrowStreamReader::PullResult::END) {
				holder->source_done = true;
				return SourceResultType::FINISHED;
			}
			if (pr == fabricator::ArrowStreamReader::PullResult::SENTINEL) {
				continue; // a collector yields no sentinels, but tolerate (skip empty) for robustness
			}
			DrainMapped(context.client, chunk);
			return SourceResultType::HAVE_MORE_OUTPUT;
		}
	}

	//! Drain one slice, picking the projected columns out when the collector ignored the hint.
	//!
	//! ⚠ The scratch chunk is FRESH per drain and the output REFERENCES its vectors, which keeps them alive
	//! by refcount after it goes out of scope — the same reason the lateral's DrainOwned allocates rather
	//! than reusing a member: a reused chunk's Reset() restores the same buffers and the next drain would
	//! overwrite rows already handed downstream.
	void DrainMapped(ClientContext &context, DataChunk &chunk) const {
		if (holder->wire_map.empty()) {
			holder->reader->Drain(chunk); // the exchange already produced exactly these columns
			return;
		}
		DataChunk wire;
		wire.Initialize(Allocator::Get(context), holder->reader->Types());
		holder->reader->Drain(wire);
		for (idx_t c = 0; c < holder->wire_map.size() && c < chunk.ColumnCount(); c++) {
			chunk.data[c].Reference(wire.data[holder->wire_map[c]]);
		}
		chunk.SetCardinality(wire.size());
	}
};

struct FabricatorCollectorFinalizeOperator : public LogicalExtensionOperator {
	explicit FabricatorCollectorFinalizeOperator(unique_ptr<LogicalOperator> child, shared_ptr<CollectorHolder> holder)
	    : holder(std::move(holder)) {
		children.push_back(std::move(child));
	}

	shared_ptr<CollectorHolder> holder;

	PhysicalOperator &CreatePlan(ClientContext &, PhysicalPlanGenerator &planner) override {
		auto &child_plan = planner.CreatePlan(*children[0]);
		auto &op = planner.Make<FabricatorCollectorPhysical>(children[0]->types, children[0]->estimated_cardinality,
		                                                   holder);
		op.children.push_back(child_plan);
		return op;
	}

	vector<ColumnBinding> GetColumnBindings() override {
		return children[0]->GetColumnBindings();
	}

	void ResolveTypes() override {
		types = children[0]->types;
	}

	string GetExtensionName() const override {
		return "fabricator_collector";
	}
};

// -----------------------------------------------------------------------------

// Recursively wrap every Fabricator table-in-out LogicalGet in a finalize operator.
void WrapFabricatorInOutNodes(unique_ptr<LogicalOperator> &op) {
	for (auto &child : op->children) {
		WrapFabricatorInOutNodes(child);
	}
	if (op->type != LogicalOperatorType::LOGICAL_GET) {
		return;
	}
	auto &get = op->Cast<LogicalGet>();
	// A table-in-out is a LogicalGet with input children + the exchange in_out_function; identify by the
	// function pointer (no RTTI), then recover the holder from its bind data to inject the EOF/finalize.
	if (get.children.empty() || !get.bind_data) {
		return;
	}
	if (get.function.in_out_function == FabricatorExchangeFunction) {
		auto holder = get.bind_data->Cast<FabricatorExchangeBindData>().holder;
		if (holder) {
			op = make_uniq<FabricatorExchangeFinalizeOperator>(std::move(op), std::move(holder));
		}
		return;
	}
	// A COLLECTOR (pipeline breaker) in-out is wrapped in its Sink+Source finalize operator instead — it
	// alone emits the output (the in-out itself emits 0 rows; it only buffers input).
	if (get.function.in_out_function == FabricatorCollectorFunction) {
		auto holder = get.bind_data->Cast<FabricatorCollectorBindData>().holder;
		if (holder) {
			op = make_uniq<FabricatorCollectorFinalizeOperator>(std::move(op), std::move(holder));
		}
	}
}

// A CREATE TABLE … AS into a NESTED fabricator schema, planned with an existence check BY PATH.
//
// ⚠⚠ UPSTREAM BUG, and it LOSES THE ROWS SILENTLY. DuckDB 2.0's PhysicalPlanGenerator::CreatePlan(
// LogicalCreateTable) asks `catalog.GetEntry(…, create_info.GetQualifiedName().Schema(), name)` whether the
// table already exists — the LEAF schema only. Under nested schemas that resolves `cat.sales.eu.t` as `cat.eu.t`,
// so when a top-level `eu.t` exists the planner takes the "already exists" branch, plans a bare
// PhysicalCreateTable and DROPS the query: the nested table is created EMPTY and the statement succeeds.
// Measured on native DuckDB too (an in-memory database, no extension), so it is not ours; see
// docs/duckdb-upstream-issues.md.
//
// The planner gives a foreign catalog no hook before that check (PlanCreateTableAs is reached only AFTER it),
// so a nested CTAS is replaced by this operator, whose CreatePlan repeats the planner's decision with the
// existence check asked of the SCHEMA ENTRY — which is the right branch by construction. Depth 1 is left alone:
// there the leaf is the path, and the planner's own check is correct.
// ⚠ It rides the optimizer, so PRAGMA disable_optimizer brings the upstream behaviour back.
struct FabricatorNestedCtasOperator : public LogicalExtensionOperator {
	explicit FabricatorNestedCtasOperator(unique_ptr<LogicalOperator> create_p)
	    : create(unique_ptr_cast<LogicalOperator, LogicalCreateTable>(std::move(create_p))) {
		children = std::move(create->children);
		types = create->types;
	}

	unique_ptr<LogicalCreateTable> create;

	PhysicalOperator &CreatePlan(ClientContext &context, PhysicalPlanGenerator &planner) override {
		auto &create_info = create->info->base->Cast<CreateTableInfo>();
		auto &schema = create->info->schema.Cast<FabricatorSchemaEntry>();
		auto existing = schema.LookupEntry(CatalogTransaction(schema.catalog, context),
		                                    EntryLookupInfo(CatalogType::TABLE_ENTRY, create_info.GetQualifiedName().Name()));
		bool replace = create->info->Base().on_conflict == OnCreateConflict::REPLACE_ON_CONFLICT;
		if ((!existing || replace) && !children.empty()) {
			auto &plan = planner.CreatePlan(*children[0]);
			return schema.catalog.PlanCreateTableAs(context, planner, *create, plan);
		}
		return planner.Make<PhysicalCreateTable>(*create, create->schema, std::move(create->info),
		                                         create->estimated_cardinality);
	}

	vector<ColumnBinding> GetColumnBindings() override {
		return GenerateColumnBindings(TableIndex(0), types.size());
	}

	void ResolveTypes() override {
		types = {LogicalType::BIGINT};
	}

	string GetExtensionName() const override {
		return "fabricator_nested_ctas";
	}
};

void WrapNestedCtas(unique_ptr<LogicalOperator> &plan) {
	if (!plan || plan->type != LogicalOperatorType::LOGICAL_CREATE_TABLE) {
		return;
	}
	auto &create = plan->Cast<LogicalCreateTable>();
	if (create.children.empty() || create.info->schema.catalog.GetCatalogType() != "fabricator") {
		return;
	}
	if (create.info->schema.Cast<FabricatorSchemaEntry>().SchemaPathStrings().size() < 2) {
		return;
	}
	plan = make_uniq<FabricatorNestedCtasOperator>(std::move(plan));
}

void FabricatorInOutOptimize(OptimizerExtensionInput &, unique_ptr<LogicalOperator> &plan) {
	WrapFabricatorInOutNodes(plan);
	WrapNestedCtas(plan);
}

} // namespace

void RegisterFabricatorInOutFinalizer(DBConfig &config) {
	OptimizerExtension extension;
	extension.optimize_function = FabricatorInOutOptimize;
	OptimizerExtension::Register(config, std::move(extension));
}

void RegisterFabricatorGlobalFunctions(ExtensionLoader &loader) {
	// Load-time global (connection-free) functions: enumerate the provider-union via the bridge, then register
	// each as a bare fn(...). Best-effort — if the bridge can't boot (no managed dir) this is skipped, exactly
	// like provider settings/secrets. See docs/global-functions.md.
	try {
		ArrowArrayStream stream;
		std::memset(&stream, 0, sizeof(stream));
		fabricator::ListGlobalFunctions(stream);
		// Columns: name, kind, string_order, body, param_count(int), return_type. We read the FOUR leading
		// string columns; the precise arg/return types come from the per-function fetch below (handle = 0 =
		// global). string_order ("1"/"0") marks a byte-ordered-string table reader; body carries the complete
		// CREATE MACRO statement for kind='macro' (empty for every other kind).
		auto rows = ReadStringTable(stream, 4);
		const auto &names = rows[0];
		const auto &kinds = rows[1];
		const auto &string_order = rows[2];
		const auto &bodies = rows[3];
		if (names.empty()) {
			return; // no global functions declared
		}
		// FetchFunctionParamSchema/ReturnType need a ClientContext to turn the Arrow schema into DuckDB types;
		// a fresh connection on the loading database provides one. (The DB instance exists by Extension::Load.)
		Connection conn(loader.GetDatabaseInstance());
		auto &context = *conn.context;
		for (idx_t i = 0; i < names.size(); i++) {
			const string &fn_name = names[i];
			const string &kind = kinds[i];
			if (kind == "scalar") {
				vector<string> arg_names;
				vector<LogicalType> arg_types;
				vector<FabricatorParamStyle> arg_styles;
				LogicalType return_type;
				bool is_volatile = true;
				try {
					// handle = 0 + empty schema = the global marker; C# resolves the function by name.
					FetchFunctionParamSchema(context, nullptr, vector<string>(), fn_name, arg_names, arg_types, &arg_styles);
					return_type = FetchFunctionReturnType(context, nullptr, vector<string>(), fn_name, &is_volatile);
				} catch (std::exception &) {
					continue; // skip a global whose schema can't be resolved
				}
				ScalarFunction fn = BuildFabricatorScalarFunction(
				    nullptr, vector<string>(), fn_name, arg_types, arg_names, return_type, is_volatile,
				    FabricatorVarArgsIndex(fn_name, arg_names, arg_styles));
				loader.RegisterFunction(fn);
			} else if (kind == "inout" || kind == "collector") {
				// A connection-free in-out / collector: a {TABLE}-param table function on the streaming-exchange
				// (in-out) or Sink+Source (collector) operator, with handle = 0 so the bind resolves the binding
				// against the C# global registry by name (mirrors GetOrCreateCustomInOut/CollectorFunction).
				bool is_collector = kind == "collector";
				TableFunction tf(Identifier(fn_name), {}, nullptr,
				                  is_collector ? FabricatorCollectorBind : FabricatorExchangeBind,
				                  is_collector ? FabricatorCollectorInitGlobal : FabricatorExchangeInitGlobal,
				                  is_collector ? FabricatorCollectorInitLocal : FabricatorExchangeInitLocal);
				tf.in_out_function = is_collector ? FabricatorCollectorFunction : FabricatorExchangeFunction;
				// ⚠ BOTH KINDS. The collector got this at ABI v87 and the streaming exchange followed; the
				// ABI entry always carried the argument, so neither needed a bump. A callee may honour the
				// hint or return its full schema — the host tells them apart by the declared width.
				tf.projection_pushdown = true;
				auto fn_info = make_shared_ptr<FabricatorTableFunctionInfo>();
				fn_info->handle = nullptr; // global marker
				fn_info->schema_path.clear();
				fn_info->func = fn_name;
				fn_info->is_proc = false;
				try {
					// Signature from the declared styles — the table input is a declared parameter, and constant
					// "cost" args are NAMED so they coexist with it (SQLNULL sentinel => ANY).
					vector<string> arg_names;
					vector<LogicalType> arg_types;
					vector<FabricatorParamStyle> arg_styles;
					FetchFunctionParamSchema(context, nullptr, vector<string>(), fn_name, arg_names, arg_types, &arg_styles);
					FabricatorBuildInOutSignature(arg_names, arg_types, arg_styles, tf,
					                              /*named_any_for_null=*/true);
					fn_info->arg_names = std::move(arg_names);
					fn_info->arg_types = std::move(arg_types);
					fn_info->arg_styles = std::move(arg_styles);
				} catch (std::exception &) {
					// no cost args
				}
				if (tf.GetSignature().GetParameterCount() == 0) {
					tf.GetSignature().AddParameter(LogicalType::TABLE);
				}
				tf.function_info = std::move(fn_info);
				loader.RegisterFunction(tf);
			} else if (kind == "lateral") {
				// A connection-free ROW-MAPPED function: its POSITIONAL parameters become real value-typed
				// ARGUMENTS (which is what lets `f(i.a, i.b)` bind against an outer relation), with handle = 0
				// so lateral_bind resolves the binding against the C# global registry by name. Mirrors
				// GetOrCreateLateralFunction — both go through FabricatorMakeLateralFunction.
				vector<string> arg_names;
				vector<LogicalType> arg_types;
				vector<FabricatorParamStyle> arg_styles;
				try {
					FetchFunctionParamSchema(context, nullptr, vector<string>(), fn_name, arg_names, arg_types, &arg_styles);
				} catch (std::exception &) {
					continue; // skip a global whose signature can't be resolved
				}
				if (arg_names.empty()) {
					continue; // a lateral function's arguments ARE its input; a zero-arg one is uncallable
				}
				try {
					loader.RegisterFunction(FabricatorMakeLateralFunction(nullptr, vector<string>(), fn_name, std::move(arg_names),
					                                                     std::move(arg_types),
					                                                     std::move(arg_styles)));
				} catch (std::exception &) {
					continue; // a bad declaration (e.g. a table-input parameter) must not fail extension load
				}
			} else if (kind == "aggregate" || kind == "aggregate_spill") {
				// A connection-free aggregate (UDAF): same state-vectorized callbacks as a catalog aggregate,
				// handle = 0 so agg_open resolves the session against the C# global registry by name. Usable in
				// GROUP BY / OVER / parallel. Mirrors GetOrCreateAggregateFunction.
				vector<string> arg_names;
				vector<LogicalType> arg_types;
				vector<FabricatorParamStyle> arg_styles;
				LogicalType return_type;
				try {
					FetchFunctionParamSchema(context, nullptr, vector<string>(), fn_name, arg_names, arg_types, &arg_styles);
					return_type = FetchFunctionReturnType(context, nullptr, vector<string>(), fn_name);
				} catch (std::exception &) {
					continue;
				}
				FabricatorRefuseVarArgs(fn_name, "aggregate", arg_names, arg_styles);
				AggregateFunction fn = BuildFabricatorAggregateFunction(nullptr, vector<string>(), fn_name, arg_types, arg_names,
				                                                      return_type, kind == "aggregate_spill");
				loader.RegisterFunction(fn);
			} else if (kind == "table") {
				// A connection-free table function: positional args + the v29 table-session bind/scan, with
				// handle = 0 so tablefn_bind resolves the binding against the C# global registry by name. Output
				// schema is arg-dependent (resolved per-call at tablefn_bind). Mirrors GetOrCreateTableFunction's
				// non-proc branch (projection + best-effort filter pushdown; the binding decides honoring).
				vector<string> arg_names;
				vector<LogicalType> arg_types;
				vector<FabricatorParamStyle> arg_styles;
				try {
					FetchFunctionParamSchema(context, nullptr, vector<string>(), fn_name, arg_names, arg_types, &arg_styles);
				} catch (std::exception &) {
					continue;
				}
				// Positional args only in the signature; a parameter tagged `fabricator.param_style=named` becomes a
				// DuckDB named parameter instead, which is how a global function expresses an OPTIONAL
				// argument (positional table arguments have no defaults). Same split as the catalog path.
				auto varargs_index = FabricatorVarArgsIndex(fn_name, arg_names, arg_styles);
				vector<LogicalType> positional;
				for (idx_t k = 0; k < arg_types.size(); k++) {
					auto style = k < arg_styles.size() ? arg_styles[k] : FabricatorParamStyle::POSITIONAL;
					if (style != FabricatorParamStyle::NAMED && style != FabricatorParamStyle::VARARGS) {
						// ⚠ The SQLNULL sentinel means ANY here too. It was honoured for a NAMED parameter
						// (below) and for every scalar, and NOT for a POSITIONAL one — so a slot declared
						// "accept any value" registered as LogicalType::SQLNULL, which accepts a NULL
						// LITERAL and nothing else. Latent until fluid_query declared the first one: its
						// `params` bag took `fluid_query(t, NULL)` and REFUSED `fluid_query(t, {'a': 1})`,
						// with the signature printed back as `fluid_query(VARCHAR, "NULL")`.
						positional.push_back(FabricatorVarArgsType(arg_types[k]));
					}
				}
				TableFunction tf(Identifier(fn_name), positional, fabricator::ArrowStreamScan, FabricatorTableFunctionBind,
				                 fabricator::ArrowStreamInitGlobal, fabricator::ArrowStreamInitLocal);
				// Declares batch-index support, which is what routes an order-preserving plan to the PARALLEL
				// PhysicalBufferedBatchCollector instead of the single-threaded PhysicalBufferedCollector.
				// See ArrowStreamGetPartitionData + docs/scan-concurrency.md.
				tf.get_partition_data = fabricator::ArrowStreamGetPartitionData;
				if (varargs_index != DConstants::INVALID_INDEX) {
					// The declared parameters before the tail become the MINIMUM arity; DuckDB then accepts any
					// number of further arguments, each implicitly cast to this type (ANY => no cast at all).
					tf.GetSignature().AddArgs("args", FabricatorVarArgsType(arg_types[varargs_index]));
				}
				tf.projection_pushdown = true;
				tf.pushdown_complex_filter = FabricatorComplexFilterPushdown;
				for (idx_t k = 0; k < arg_names.size(); k++) {
					if (k < arg_styles.size() && arg_styles[k] == FabricatorParamStyle::NAMED) {
						auto t = arg_types[k].id() == LogicalTypeId::SQLNULL ? LogicalType::ANY : arg_types[k];
						tf.GetSignature().AddKeywordOnly(Identifier(arg_names[k]), t, Value()); // optional (2.0: a default is what makes it so)
					}
				}
				auto fn_info = make_shared_ptr<FabricatorTableFunctionInfo>();
				fn_info->handle = nullptr; // global marker
				fn_info->schema_path.clear();
				fn_info->func = fn_name;
				fn_info->arg_types = arg_types;
				fn_info->arg_names = arg_names;
				fn_info->arg_styles = arg_styles;
				fn_info->varargs_index = varargs_index;
				fn_info->is_proc = false;
				// A byte-ordered-string reader (e.g. Delta/Parquet) can safely push string ordering + BETWEEN.
				fn_info->string_order_pushable = string_order[i] == "1";
				tf.function_info = std::move(fn_info);
				loader.RegisterFunction(tf);
			} else if (kind == "table_sql") {
				// A connection-free SQL-GENERATING table function: no bind, no scan — only bind_replace, so
				// the call is rewritten into the generated SQL at bind time and nothing crosses at execution.
				// handle = 0 so generate_table_sql resolves the generator against the C# global registry.
				vector<string> all_names;
				vector<LogicalType> all_types;
				vector<FabricatorParamStyle> styles;
				try {
					FetchFunctionParamSchema(context, nullptr, vector<string>(), fn_name, all_names, all_types, &styles);
				} catch (std::exception &) {
					continue;
				}
				// One declared schema carries both kinds: POSITIONAL fields, then NAMED ones tagged
				// fabricator.param_style="named" — split them into the DuckDB signature.
				vector<string> arg_names;
				vector<LogicalType> arg_types;
				idx_t sqlgen_varargs_index = DConstants::INVALID_INDEX;
				TableFunction tf(Identifier(fn_name), {}, nullptr, nullptr);
				FabricatorBuildSqlGenSignature(all_names, all_types, styles, tf, arg_names, arg_types,
				                               &sqlgen_varargs_index);
				tf.bind_replace = FabricatorSqlGenBindReplace;
				auto fn_info = make_shared_ptr<FabricatorTableFunctionInfo>();
				fn_info->varargs_index = sqlgen_varargs_index;
				fn_info->handle = nullptr; // global marker
				fn_info->schema_path.clear();
				fn_info->func = fn_name;
				fn_info->arg_types = arg_types;
				fn_info->arg_names = arg_names;
				fn_info->is_proc = false;
				tf.function_info = std::move(fn_info);
				loader.RegisterFunction(tf);
			} else if (kind == "macro") {
				// A provider MACRO: a SQL TEMPLATE, not a marshaled function — the provider ships the complete
				// CREATE MACRO statement and DuckDB's OWN parser owns the grammar (so named-parameter defaults,
				// overload sets and `AS TABLE` all work, and the parsed statement carries the scalar/table kind).
				// Registered into the SYSTEM catalog, like a built-in: bare fn(...) in every database, no ATTACH.
				// Nothing crosses back at runtime — the binder expands it. See docs/macros-and-sqlgen-functions.md.
				try {
					Parser parser(context);
					parser.ParseQuery(bodies[i]);
					if (parser.statements.size() != 1 ||
					    parser.statements[0]->type != StatementType::CREATE_STATEMENT) {
						throw ParserException("expected a single CREATE MACRO statement");
					}
					auto &create = parser.statements[0]->Cast<CreateStatement>();
					if (create.info->type != CatalogType::MACRO_ENTRY &&
					    create.info->type != CatalogType::TABLE_MACRO_ENTRY) {
						throw ParserException("expected CREATE MACRO (scalar) or CREATE MACRO ... AS TABLE");
					}
					auto info = unique_ptr_cast<CreateInfo, CreateMacroInfo>(std::move(create.info));
					// Provider namespacing belongs in the NAME (fabricator_*), not a schema/catalog: these land
					// in the system catalog's main schema. Reject a foreign qualification rather than ignore it.
					// 2.0: catalog/schema live in the CreateInfo's QualifiedName.
					auto info_catalog = info->GetQualifiedName().Catalog().GetIdentifierName();
					auto info_schema = info->GetQualifiedName().Schema().GetIdentifierName();
					if (!info_catalog.empty() ||
					    !(info_schema.empty() || StringUtil::CIEquals(info_schema, DEFAULT_SCHEMA))) {
						throw ParserException(
						    "a provider macro must be unqualified (or main-qualified) — got catalog '%s' schema '%s'",
						    info->GetQualifiedName().Catalog().GetIdentifierName(),
						    info->GetQualifiedName().Schema().GetIdentifierName());
					}
					info->SetQualification(Identifier::InvalidCatalog(), Identifier::DefaultSchema());
					info->internal = true; // a provider-shipped entry, like a built-in (BuiltinFunctions parity)
					info->on_conflict = OnCreateConflict::ERROR_ON_CONFLICT; // a clash must be visible, not silent
					loader.RegisterFunction(*info);
				} catch (std::exception &ex) {
					// Best-effort, like every other load-time registration: a broken provider macro must never
					// block the extension. Surfaces as a DuckDB WARNING (shell + duckdb_logs).
					DUCKDB_LOG_WARNING(context, StringUtil::Format("fabricator: global macro '%s' skipped: %s",
					                                               fn_name, ex.what()));
				}
			}
		}
	} catch (std::exception &) {
		// Bridge unavailable at load — skip global-function registration (graceful degradation).
	}
}

// A discovered TVF carries both forms on one TableFunction: DuckDB binds a call with constant arguments as an
// ordinary table function (our scan, projection and filter pushdown) and a call with a column argument as an
// in-out function (the lateral session, one CROSS APPLY per input chunk). bind and the init / filter callbacks
// are shared by both, so they dispatch: on the call shape at bind, on the bind data afterwards.
static unique_ptr<FunctionData> FabricatorTvfBind(ClientContext &context, TableFunctionBindInput &input,
                                                  vector<LogicalType> &return_types, vector<Identifier> &names) {
	auto &info = input.info->Cast<FabricatorTableFunctionInfo>();
	if (info.lateral && FabricatorIsCorrelatedCall(input)) {
		return FabricatorLateralBind(context, input, *info.lateral, return_types, names,
		                             info.is_proc ? nullptr : info.catalog);
	}
	return FabricatorTableFunctionBind(context, input, return_types, names);
}

static unique_ptr<GlobalTableFunctionState> FabricatorTvfInitGlobal(ClientContext &context,
                                                                    TableFunctionInitInput &input) {
	if (FabricatorIsLateralBindData(input.bind_data)) {
		return make_uniq<GlobalTableFunctionState>(); // the lateral session keeps its state per thread
	}
	return fabricator::ArrowStreamInitGlobal(context, input);
}

static unique_ptr<LocalTableFunctionState> FabricatorTvfInitLocal(ExecutionContext &context,
                                                                  TableFunctionInitInput &input,
                                                                  GlobalTableFunctionState *global) {
	if (FabricatorIsLateralBindData(input.bind_data)) {
		return FabricatorLateralInitLocal(context, input, global);
	}
	return fabricator::ArrowStreamInitLocal(context, input, global);
}

static void FabricatorTvfFilterPushdown(ClientContext &context, LogicalGet &get, FunctionData *bind_data,
                                        vector<unique_ptr<Expression>> &filters) {
	if (FabricatorIsLateralBindData(bind_data)) {
		return; // nothing is pushed into a correlated call; DuckDB filters its output
	}
	FabricatorComplexFilterPushdown(context, get, bind_data, filters);
}

optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateTableFunction(ClientContext &context,
                                                                         const string &func_name) {
	lock_guard<mutex> lock(entry_lock_);
	auto cached = table_function_entries_.find(func_name);
	if (cached != table_function_entries_.end()) {
		return cached->second.get();
	}
	auto kind_it = table_functions_.find(func_name);
	if (kind_it == table_functions_.end()) {
		// A provider-authored SQL-GENERATING function (v68) is registered under the bare name: no bind/scan,
		// only bind_replace (the call becomes the generated SQL).
		if (sql_table_functions_.find(func_name) != sql_table_functions_.end()) {
			return GetOrCreateSqlTableFunction(context, func_name);
		}
		// A provider-authored custom table-in-out (4g) is registered under the bare name.
		if (custom_inout_functions_.find(func_name) != custom_inout_functions_.end()) {
			return GetOrCreateCustomInOutFunction(context, func_name);
		}
		// A provider-authored custom COLLECTOR (pipeline breaker) is also registered under the bare name.
		if (custom_collector_functions_.find(func_name) != custom_collector_functions_.end()) {
			return GetOrCreateCustomCollectorFunction(context, func_name);
		}
		// A provider-authored ROW-MAPPED (correlated LATERAL) function, likewise under the bare name.
		if (custom_lateral_functions_.find(func_name) != custom_lateral_functions_.end()) {
			return GetOrCreateLateralFunction(context, func_name);
		}
		return nullptr;
	}
	bool is_proc = kind_it->second;

	vector<string> arg_names;
	vector<LogicalType> arg_types;
	vector<FabricatorParamStyle> arg_styles;
	try {
		FetchFunctionParamSchema(context, handle_, SchemaPathStrings(), func_name, arg_names, arg_types,
		                         &arg_styles);
	} catch (std::exception &) {
		// Stale discovery (dropped out-of-band) — treat as not-found.
		table_functions_.erase(func_name);
		RetireErase(table_function_entries_, func_name, retired_entries_);
		return nullptr;
	}

	// TVFs take positional arguments (called positionally in a FROM clause); stored procs
	// take DuckDB named parameters (EXEC @name=val), so the caller supplies a subset and
	// omitted optional params fall back to the proc's own DEFAULT.
	//
	// A provider-authored function may ALSO declare named parameters (tagged `fabricator.param_style`) alongside
	// its positional ones — that is how an OPTIONAL argument is expressed, since DuckDB positional table
	// arguments have no defaults. A discovered TVF tags nothing, so it stays fully positional.
	auto varargs_index = is_proc ? DConstants::INVALID_INDEX
	                             : FabricatorVarArgsIndex(func_name, arg_names, arg_styles);
	vector<LogicalType> positional;
	if (!is_proc) {
		for (idx_t i = 0; i < arg_types.size(); i++) {
			auto style = i < arg_styles.size() ? arg_styles[i] : FabricatorParamStyle::POSITIONAL;
			if (style != FabricatorParamStyle::NAMED && style != FabricatorParamStyle::VARARGS) {
				// ⚠ SQLNULL => ANY, same sentinel and same reason as the global registration path.
				positional.push_back(FabricatorVarArgsType(arg_types[i]));
			}
		}
	}
	TableFunction tf(Identifier(func_name), positional, fabricator::ArrowStreamScan, FabricatorTableFunctionBind,
	                 fabricator::ArrowStreamInitGlobal, fabricator::ArrowStreamInitLocal);
	// Declares batch-index support, which is what routes an order-preserving plan to the PARALLEL
	// PhysicalBufferedBatchCollector instead of the single-threaded PhysicalBufferedCollector.
	// See ArrowStreamGetPartitionData + docs/scan-concurrency.md.
	tf.get_partition_data = fabricator::ArrowStreamGetPartitionData;
	if (varargs_index != DConstants::INVALID_INDEX) {
		// The declared parameters before the tail become the MINIMUM arity; DuckDB then accepts any number of
		// further arguments, each implicitly cast to this type (ANY => no cast at all).
		tf.GetSignature().AddArgs("args", FabricatorVarArgsType(arg_types[varargs_index]));
	}
	tf.projection_pushdown = true;
	if (is_proc) {
		for (idx_t i = 0; i < arg_names.size(); i++) {
			// A provider declares an "accept any value" named parameter (e.g. a struct/JSON parameter bag)
			// as a SQLNULL-typed field — there is no Arrow type for ANY, so SQLNULL is the agreed marker.
			// Register it as ANY so DuckDB passes any literal (a STRUCT, a VARCHAR, …) through UNCAST.
			auto t = arg_types[i].id() == LogicalTypeId::SQLNULL ? LogicalType::ANY : arg_types[i];
			tf.GetSignature().AddKeywordOnly(Identifier(arg_names[i]), t, Value()); // optional (2.0: a default is what makes it so)
		}
	} else {
		// A provider-declared NAMED parameter on a non-proc function: register it so `fn(x, flag := true)`
		// binds. Same SQLNULL=>ANY marker rule as the proc branch above.
		for (idx_t i = 0; i < arg_names.size(); i++) {
			if (i < arg_styles.size() && arg_styles[i] == FabricatorParamStyle::NAMED) {
				auto t = arg_types[i].id() == LogicalTypeId::SQLNULL ? LogicalType::ANY : arg_types[i];
				tf.GetSignature().AddKeywordOnly(Identifier(arg_names[i]), t, Value()); // optional (2.0: a default is what makes it so)
			}
		}
		// Best-effort filter pushdown into the TVF (reuses the table scan's serializer; the
		// predicates are left in the plan so DuckDB re-applies them — an over-approximation
		// is safe). `SELECT <cols> FROM tvf(@args) WHERE <filter>` is emitted by C#. Procs
		// are not inline-wrappable, so they get no filter pushdown (DuckDB filters locally).
		tf.pushdown_complex_filter = FabricatorTvfFilterPushdown;
		// …and the correlated form, `FROM t, db.s.tvf(t.a)`, through the lateral session (see FabricatorTvfBind).
		// Only a function of positional parameters: a correlated argument is passed by position.
		bool positional_only = varargs_index == DConstants::INVALID_INDEX;
		for (auto style : arg_styles) {
			positional_only = positional_only && style == FabricatorParamStyle::POSITIONAL;
		}
		if (positional_only && !arg_types.empty()) {
			tf.bind = FabricatorTvfBind;
			tf.init_global = FabricatorTvfInitGlobal;
			tf.init_local = FabricatorTvfInitLocal;
			tf.in_out_function = FabricatorLateralInOut;
		}
	}
	auto fn_info = make_shared_ptr<FabricatorTableFunctionInfo>();
	fn_info->handle = handle_;
	fn_info->schema_path = SchemaPathStrings();
	fn_info->func = func_name;
	fn_info->arg_types = arg_types;
	fn_info->arg_names = arg_names;
	fn_info->arg_styles = arg_styles;
	fn_info->varargs_index = varargs_index;
	fn_info->is_proc = is_proc;
	if (tf.in_out_function) {
		fn_info->lateral = FabricatorMakeLateralInfo(handle_, SchemaPathStrings(), func_name, arg_names, arg_types,
		                                             arg_styles);
	}
	// ABI v81: this is the ONE registration path whose scans go through tablefn_execute, so it is the one
	// that can be told "my execution performed DDL". A GLOBAL function belongs to no catalog and leaves this
	// null; the sqlgen and in-out paths do not use tablefn_execute at all.
	fn_info->catalog = &catalog.Cast<FabricatorCatalog>();
	tf.function_info = std::move(fn_info);

	CreateTableFunctionInfo info(std::move(tf));
	info.SetQualifiedName(GetQualifiedName(info.GetQualifiedName().Name()));
	auto entry = make_uniq<TableFunctionCatalogEntry>(catalog, *this, info);
	auto &ref = *entry;
	table_function_entries_[func_name] = std::move(entry);
	return &ref;
}

// Build the catalog entry for a provider-authored SQL-GENERATING table function (v68): a table function with
// NO bind and NO scan, only `bind_replace`, so `db.schema.fn(args)` is REPLACED at bind time by the SQL the
// provider generates from its constant args. The entry carries this catalog's ATTACH ALIAS (catalog.GetName())
// so the generator can emit qualified references back into it — C# has no other way to learn the alias.
// Caller holds entry_lock_. See docs/macros-and-sqlgen-functions.md §2.
optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateSqlTableFunction(ClientContext &context,
                                                                           const string &func_name) {
	vector<string> all_names;
	vector<LogicalType> all_types;
	vector<FabricatorParamStyle> styles;
	try {
		FetchFunctionParamSchema(context, handle_, SchemaPathStrings(), func_name, all_names, all_types, &styles);
	} catch (std::exception &) {
		// Stale discovery (the provider no longer declares it) — treat as not-found, like the other paths.
		sql_table_functions_.erase(func_name);
		RetireErase(table_function_entries_, func_name, retired_entries_);
		return nullptr;
	}

	vector<string> arg_names;
	vector<LogicalType> arg_types;
	idx_t sqlgen_varargs_index = DConstants::INVALID_INDEX;
	TableFunction tf(Identifier(func_name), {}, nullptr, nullptr);
	FabricatorBuildSqlGenSignature(all_names, all_types, styles, tf, arg_names, arg_types,
	                               &sqlgen_varargs_index);
	tf.bind_replace = FabricatorSqlGenBindReplace;
	auto fn_info = make_shared_ptr<FabricatorTableFunctionInfo>();
	fn_info->varargs_index = sqlgen_varargs_index;
	fn_info->handle = handle_;
	fn_info->schema_path = SchemaPathStrings();
	fn_info->func = func_name;
	fn_info->arg_types = arg_types;
	fn_info->arg_names = arg_names;
	fn_info->is_proc = false;
	fn_info->catalog_name = catalog.GetName().GetIdentifierName(); // the ATTACH alias — only known here
	tf.function_info = std::move(fn_info);

	CreateTableFunctionInfo info(std::move(tf));
	info.SetQualifiedName(GetQualifiedName(info.GetQualifiedName().Name()));
	auto entry = make_uniq<TableFunctionCatalogEntry>(catalog, *this, info);
	auto &ref = *entry;
	table_function_entries_[func_name] = std::move(entry);
	return &ref;
}

optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateCustomInOutFunction(ClientContext &context,
                                                                              const string &func_name) {
	// Phase 6: custom C# in-out runs on the streaming exchange operator (gate + two pull streams, no
	// per-chunk materialization). Discovered-TVF `_each` + procs stay on the push model for now.
	TableFunction inout(Identifier(func_name), {}, nullptr, FabricatorExchangeBind, FabricatorExchangeInitGlobal,
	                    FabricatorExchangeInitLocal);
	inout.in_out_function = FabricatorExchangeFunction;
	// ⚠ Reaches every provider-declared `_each` too (AddInOutFunction resolves here), and none of them
	// override the projected overload — so they declare their full schema and the host picks the columns
	// out. That fallback is what makes enabling it here a pure narrowing of what crosses the boundary.
	inout.projection_pushdown = true;
	auto fn_info = make_shared_ptr<FabricatorTableFunctionInfo>();
	fn_info->handle = handle_;
	fn_info->schema_path = SchemaPathStrings();
	fn_info->func = func_name;
	fn_info->is_proc = false;
	// The signature comes from the DECLARED parameter styles: the table input is one of them now, so it is no
	// longer hardcoded here. Constant "cost" args (e.g. the DAX expression for daxevaltable / daxeach) are
	// declared NAMED so they coexist with the TABLE argument (a positional scalar arg would too, per the
	// binder, but the single-overload rule still applies — bind_table_function.cpp).
	try {
		vector<string> arg_names;
		vector<LogicalType> arg_types;
		vector<FabricatorParamStyle> arg_styles;
		FetchFunctionParamSchema(context, handle_, SchemaPathStrings(), func_name, arg_names, arg_types,
		                         &arg_styles);
		FabricatorBuildInOutSignature(arg_names, arg_types, arg_styles, inout);
		fn_info->arg_names = std::move(arg_names);
		fn_info->arg_types = std::move(arg_types);
		fn_info->arg_styles = std::move(arg_styles);
	} catch (std::exception &) {
		// Unresolvable param schema: fall back to the bare table-input form so the function stays callable.
	}
	if (inout.GetSignature().GetParameterCount() == 0) {
		inout.GetSignature().AddParameter(LogicalType::TABLE);
	}
	inout.function_info = std::move(fn_info);

	CreateTableFunctionInfo info(std::move(inout));
	info.SetQualifiedName(GetQualifiedName(info.GetQualifiedName().Name()));
	auto entry = make_uniq<TableFunctionCatalogEntry>(catalog, *this, info);
	auto &ref = *entry;
	table_function_entries_[func_name] = std::move(entry);
	return &ref;
}

// Build the catalog entry for a provider-authored ROW-MAPPED (correlated LATERAL) function. Everything about
// the TableFunction is built by FabricatorMakeLateralFunction (shared verbatim with the load-time GLOBAL
// registrar, so the two spellings cannot drift); this only resolves the declared signature and caches the
// entry. Caller holds entry_lock_.
optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateLateralFunction(ClientContext &context,
                                                                            const string &func_name) {
	vector<string> arg_names;
	vector<LogicalType> arg_types;
	vector<FabricatorParamStyle> arg_styles;
	try {
		FetchFunctionParamSchema(context, handle_, SchemaPathStrings(), func_name, arg_names, arg_types,
		                         &arg_styles);
	} catch (std::exception &) {
		// Stale declaration (a cache refresh dropped it) — treat as not-found rather than registering a
		// function with no arguments, which for a lateral function is uncallable by construction.
		custom_lateral_functions_.erase(func_name);
		RetireErase(table_function_entries_, func_name, retired_entries_);
		return nullptr;
	}
	if (arg_names.empty()) {
		custom_lateral_functions_.erase(func_name);
		return nullptr;
	}
	auto fn = FabricatorMakeLateralFunction(handle_, SchemaPathStrings(), func_name, std::move(arg_names), std::move(arg_types),
	                                        std::move(arg_styles));
	CreateTableFunctionInfo info(std::move(fn));
	info.SetQualifiedName(GetQualifiedName(info.GetQualifiedName().Name()));
	auto entry = make_uniq<TableFunctionCatalogEntry>(catalog, *this, info);
	auto &ref = *entry;
	table_function_entries_[func_name] = std::move(entry);
	return &ref;
}

// Build the catalog entry for a provider-authored custom COLLECTOR (pipeline breaker) — a
// `{LogicalType::TABLE}`-parameter table function under the bare name, routed to the Sink+Source collector
// operator (FabricatorCollectorFunction): it buffers ALL input, then emits the C# output once. Mirrors
// GetOrCreateCustomInOutFunction (same cost-arg named-parameter handling); only the operator callbacks differ.
// Caller holds entry_lock_.
optional_ptr<CatalogEntry> FabricatorSchemaEntry::GetOrCreateCustomCollectorFunction(ClientContext &context,
                                                                                  const string &func_name) {
	TableFunction collector(Identifier(func_name), {}, nullptr, FabricatorCollectorBind,
	                        FabricatorCollectorInitGlobal, FabricatorCollectorInitLocal);
	collector.in_out_function = FabricatorCollectorFunction;
	// ⚠ ABI v87: DuckDB narrows the get to the columns the caller reads and the callee is told at
	// inout_exchange_open. A HINT — a collector may honour it or return its full schema, and OpenExchange
	// reads the two apart by the WIDTH the exchange's stream declares. See docs/fluid-templating.md §25.
	collector.projection_pushdown = true;
	auto fn_info = make_shared_ptr<FabricatorTableFunctionInfo>();
	fn_info->handle = handle_;
	fn_info->schema_path = SchemaPathStrings();
	fn_info->func = func_name;
	fn_info->is_proc = false;
	// Signature from the declared styles (see FabricatorBuildInOutSignature): the table input is a declared
	// parameter now, and constant "cost" args are NAMED so they coexist with it.
	try {
		vector<string> arg_names;
		vector<LogicalType> arg_types;
		vector<FabricatorParamStyle> arg_styles;
		FetchFunctionParamSchema(context, handle_, SchemaPathStrings(), func_name, arg_names, arg_types,
		                         &arg_styles);
		FabricatorBuildInOutSignature(arg_names, arg_types, arg_styles, collector, /*named_any_for_null=*/true);
		fn_info->arg_names = std::move(arg_names);
		fn_info->arg_types = std::move(arg_types);
		fn_info->arg_styles = std::move(arg_styles);
	} catch (std::exception &) {
		// Unresolvable param schema: fall back to the bare table-input form so the function stays callable.
	}
	if (collector.GetSignature().GetParameterCount() == 0) {
		collector.GetSignature().AddParameter(LogicalType::TABLE);
	}
	collector.function_info = std::move(fn_info);

	CreateTableFunctionInfo info(std::move(collector));
	info.SetQualifiedName(GetQualifiedName(info.GetQualifiedName().Name()));
	auto entry = make_uniq<TableFunctionCatalogEntry>(catalog, *this, info);
	auto &ref = *entry;
	table_function_entries_[func_name] = std::move(entry);
	return &ref;
}

// Refuses a name the provider declared as a VIEW while also discovering it as a TABLE. Both would resolve
// through the same TABLE_ENTRY lookup, so serving either one silently hands somebody the object they did not
// ask for. Erroring is the only outcome that cannot be a wrong ANSWER, and it is recoverable by the party
// that caused it (the provider renames one). Deliberately NOT refused at ATTACH: one bad declaration must not
// destroy an otherwise working catalog — the same "skip the item, keep the rest" rule the macro path and the
// plugin scan both follow.
void FabricatorSchemaEntry::RefuseViewTableCollision(const string &entry_name) {
	lock_guard<mutex> lock(entry_lock_);
	if (view_collisions_.find(entry_name) == view_collisions_.end()) {
		return;
	}
	throw CatalogException(
	    "fabricator: '%s.%s' is declared as a VIEW by the provider and also discovered as a table — refusing to "
	    "resolve it, because either answer would silently be the wrong object. The provider must rename one.",
	    name, entry_name);
}

optional_ptr<CatalogEntry> FabricatorSchemaEntry::LookupEntry(CatalogTransaction transaction,
                                                            const EntryLookupInfo &lookup_info) {
	auto type = lookup_info.GetCatalogType();
	// DuckDB 2.0 nested schemas: `Catalog::LookupSchemaPath` finds the ROOT through the catalog's
	// LookupSchema and then asks each PARENT for the next level with CatalogType::SCHEMA_ENTRY, casting
	// what comes back to SchemaCatalogEntry. This branch is that call.
	// ⚠ A miss returns null rather than throwing: the walk's caller decides, honouring its own
	// OnEntryNotFound, and throwing here would turn an IF NOT EXISTS probe into an error.
	//
	// ⚠⚠ IT SITS ABOVE THE CONTEXT GUARD, AND THAT IS THE WHOLE FIX FOR A DEPTH-3 REFERENCE. Slice 2a put
	// it below, where it was unreachable from the walk — MEASURED: `cat.a.b.t` reported *schema "a.b" does
	// not exist* while `cat.a` and `cat.s.t` both resolved, because `Catalog::GetSchema` reaches here
	// through a CatalogTransaction that carries NO ClientContext. Everything below this point needs a
	// context (it materializes an entry from the provider); a child schema is already in memory, so it
	// needs none. ⚠ A depth-2 layout cannot see this bug: it only ever asks the CATALOG for the root.
	if (type == CatalogType::SCHEMA_ENTRY) {
		auto it = child_schemas_.find(lookup_info.GetEntryName());
		return it == child_schemas_.end() ? nullptr : optional_ptr<CatalogEntry>(it->second.get());
	}
	if (!transaction.context) {
		return nullptr;
	}
	if (type == CatalogType::TABLE_ENTRY || type == CatalogType::VIEW_ENTRY) {
		// A provider-declared VIEW resolves through the TABLE_ENTRY lookup, not a separate one:
		// Binder::Bind(BaseTableRef&) asks for TABLE_ENTRY and then switches on the entry's ACTUAL type
		// (bind_basetableref.cpp — VIEW_ENTRY takes the view branch). VIEW_ENTRY is accepted too for the
		// paths that ask for the concrete type.
		//
		// The AT clause is deliberately NOT consulted for a view: DuckDB PROPAGATES it through the view onto
		// the body's own references (`view_binder->entry_retriever.SetAtClause(entry_at_clause)`), which is
		// the right semantics — `FROM v AT (VERSION => n)` time-travels what the view READS. Consuming it
		// here would instead time-travel the DECLARATION, which has no versions.
		RefuseViewTableCollision(lookup_info.GetEntryName());
		auto view = GetOrCreateView(*transaction.context, lookup_info.GetEntryName());
		if (view) {
			return view;
		}
		if (type == CatalogType::VIEW_ENTRY) {
			return nullptr; // a discovered table is not a view, whatever the provider calls it
		}
		// The AT clause rides the lookup: a time-travel reference needs an entry whose ColumnList is the
		// schema AS OF that version, because `SELECT *` expands from the ENTRY, not from the scan.
		return GetOrCreateEntry(*transaction.context, lookup_info.GetEntryName(), lookup_info.GetAtClause());
	}
	if (type == CatalogType::SCALAR_FUNCTION_ENTRY) {
		// DuckDB stores scalar/aggregate/macro functions in one namespace and resolves a function call by
		// looking up SCALAR_FUNCTION_ENTRY, then dispatching on the returned entry's actual type (see
		// bind_function_expression.cpp: MACRO_ENTRY -> BindMacro, default -> BindAggregate). So a scalar lookup
		// must also surface our custom aggregates AND our catalog-bound scalar macros — that one namespace is
		// the entire reason a macro entry handed out here gets expanded correctly.
		auto scalar = GetOrCreateScalarFunction(*transaction.context, lookup_info.GetEntryName());
		if (scalar) {
			return scalar;
		}
		auto aggregate = GetOrCreateAggregateFunction(*transaction.context, lookup_info.GetEntryName());
		if (aggregate) {
			return aggregate;
		}
		return GetOrCreateMacro(*transaction.context, lookup_info.GetEntryName(), /*want_table=*/false);
	}
	if (type == CatalogType::AGGREGATE_FUNCTION_ENTRY) {
		return GetOrCreateAggregateFunction(*transaction.context, lookup_info.GetEntryName());
	}
	if (type == CatalogType::TABLE_FUNCTION_ENTRY) {
		// Same shape on the table side: Binder::Bind(TableFunctionRef&) looks up TABLE_FUNCTION_ENTRY and then
		// checks for TABLE_MACRO_ENTRY -> BindTableMacro (bind_table_function.cpp), so a `... AS TABLE` macro
		// resolves through this lookup.
		auto table_function = GetOrCreateTableFunction(*transaction.context, lookup_info.GetEntryName());
		if (table_function) {
			return table_function;
		}
		return GetOrCreateMacro(*transaction.context, lookup_info.GetEntryName(), /*want_table=*/true);
	}
	// Direct lookups by macro type (enumeration, and DuckDB paths that ask for the concrete type).
	if (type == CatalogType::MACRO_ENTRY) {
		return GetOrCreateMacro(*transaction.context, lookup_info.GetEntryName(), /*want_table=*/false);
	}
	if (type == CatalogType::TABLE_MACRO_ENTRY) {
		return GetOrCreateMacro(*transaction.context, lookup_info.GetEntryName(), /*want_table=*/true);
	}
	return nullptr;
}

// Materializes and reports every declared view. Snapshots the names first: GetOrCreateView takes
// entry_lock_ and may DROP a broken declaration, which would invalidate an iterator over views_.
//
// ⚠ Materialization is a pure PARSE and does not bind, so listing views costs nothing per referenced table —
// which matters on a Delta/OneLake catalog where resolving one would be a _delta_log read.
// duckdb_columns()/DESCRIBE DO bind (duckdb_columns.cpp:164), but from the CALLBACK, i.e. outside this lock,
// and they swallow a bind failure into a placeholder column rather than failing the listing.
void FabricatorSchemaEntry::ScanDeclaredViews(ClientContext &context,
                                              const std::function<void(CatalogEntry &)> &callback) {
	vector<string> view_names;
	{
		lock_guard<mutex> lock(entry_lock_);
		for (auto &v : views_) {
			view_names.push_back(v.first);
		}
	}
	for (auto &v : view_names) {
		auto catalog_entry = GetOrCreateView(context, v);
		if (catalog_entry) {
			callback(*catalog_entry);
		}
	}
}

// The nested child schemas, for BOTH Scan overloads. DuckDB's own SchemaCatalogEntry::ScanSchemaTree
// walks a tree by asking each schema to Scan(SCHEMA_ENTRY), so answering it is what makes a nested schema
// visible to any DuckDB-side traversal — our FabricatorCatalog::ScanSchemas recurses over child_schemas_
// itself, but that is the catalog's entry point, not the only one.
void FabricatorSchemaEntry::ScanChildSchemas(const std::function<void(CatalogEntry &)> &callback) {
	for (auto &child : child_schemas_) {
		callback(*child.second);
	}
}

void FabricatorSchemaEntry::Scan(ClientContext &context, CatalogType type,
                               const std::function<void(CatalogEntry &)> &callback) {
	if (type == CatalogType::SCHEMA_ENTRY) {
		ScanChildSchemas(callback);
		return;
	}
	if (type == CatalogType::VIEW_ENTRY) {
		// duckdb_views() scans VIEW_ENTRY. Deliberately views ONLY, where the TABLE_ENTRY scan above reports
		// both: DuckDB's shared set makes its own VIEW_ENTRY scan yield tables too, but every consumer of
		// this type filters them out, so answering with the narrower truth loses nothing and cannot mislead
		// a future consumer that does not filter.
		ScanDeclaredViews(context, callback);
		return;
	}
	if (type == CatalogType::TABLE_ENTRY) {
		// ⚠ DECLARED VIEWS ARE REPORTED HERE TOO, and getting this backwards is a silent hole: DuckDB's own
		// DuckSchemaEntry keeps tables and views in ONE CatalogSet (duck_schema_entry.cpp:386-388), so a
		// TABLE_ENTRY scan yields both and every consumer filters by the entry's ACTUAL type —
		// duckdb_tables() skips anything that is not TABLE_ENTRY, duckdb_views() anything that is not
		// VIEW_ENTRY, and duckdb_columns() (which scans TABLE_ENTRY ALONE, duckdb_columns.cpp:91) handles
		// both. So omitting views here does not "keep them out of duckdb_tables()" — that filter is the
		// consumer's job either way — it only makes them INVISIBLE to duckdb_columns(),
		// information_schema.columns and everything built on them. MEASURED: with views omitted here,
		// duckdb_columns() reported the catalog's tables and none of its views.
		//
		// ⚠⚠ SNAPSHOT THE NAMES FIRST — ITERATING table_types_ DIRECTLY HERE WAS A CRASH, and the branch
		// for SCALAR_FUNCTION_ENTRY twenty lines below has guarded the identical hazard all along
		// ("may evict a stale entry, which would invalidate an iterator"). GetOrCreateEntry ERASES from
		// table_types_ when a table is established absent, so the range-for was positioned on the element
		// it deleted and the following ++ read a freed node.
		//
		// ⚠ Undefined rather than reliably fatal, which is why it survived: with one erase on a small map
		// the freed node usually still holds the right next-pointer. MEASURED on a catalog carrying twenty
		// INVALID views (each raising a 208 that was misread as absence): duckdb_tables() SEGFAULTED on
		// THREE RUNS IN FOUR, and the fourth printed the right answer. A production database reported the
		// same symptom with two of them.
		vector<string> table_names;
		{
			lock_guard<mutex> lock(entry_lock_);
			table_names.reserve(table_types_.size());
			for (auto &entry : table_types_) {
				table_names.push_back(entry.first);
			}
		}
		// PARALLEL OPENS (capability `parallel_table_open`). Each uncached table costs a table_open + describe,
		// which on OneLake is a log listing and a few reads (~1.5 s); dbt's information_schema scan opened 29
		// tables one after another in 43 s. The opens go through GetOrCreateEntry exactly as below, on up to 8
		// threads, and land in the entry cache; the loop below then finds them there and keeps the error
		// handling and the order. A failed open is simply tried again by the loop (rare: absence, a broken
		// table). Each thread sets the transaction and opener first, because the managed side keeps both per
		// thread.
		// FABRICATOR_PARALLEL_TABLE_OPEN=0 turns it off, for comparing against the sequential opens.
		const char *parallel_env = getenv("FABRICATOR_PARALLEL_TABLE_OPEN");
		if (catalog.Cast<FabricatorCatalog>().ParallelTableOpen() && !(parallel_env && string(parallel_env) == "0")) {
			vector<string> todo;
			{
				lock_guard<mutex> lock(entry_lock_);
				for (auto &table_name : table_names) {
					if (entries_.find(table_name) == entries_.end() && pending_.find(table_name) == pending_.end()) {
						todo.push_back(table_name);
					}
				}
			}
			if (todo.size() > 1) {
				const idx_t thread_count = MinValue<idx_t>(8, todo.size());
				std::atomic<idx_t> next {0};
				auto worker = [&]() {
					// nothing may escape a std::thread (it would terminate the process): a failed setup leaves the
					// opens to the loop below
					try {
						FabricatorSetActiveTxn(handle_, context);
					} catch (...) {
						return;
					}
					for (idx_t i = next++; i < todo.size(); i = next++) {
						try {
							GetOrCreateEntry(context, todo[i], nullptr, /*enumerating=*/true);
						} catch (...) {
							// the loop below opens it again and reports or rethrows what it finds
						}
					}
				};
				vector<std::thread> threads;
				for (idx_t t = 1; t < thread_count; t++) {
					threads.emplace_back(worker);
				}
				worker(); // this thread takes part too
				for (auto &th : threads) {
					th.join();
				}
				FabricatorSetActiveTxn(handle_, context); // restore this thread's ambient for the loop
			}
		}
		for (auto &table_name : table_names) {
			// ⚠⚠ ENUMERATION IS BEST-EFFORT OVER MANY OBJECTS; A DIRECT REFERENCE IS NOT. A table that
			// cannot be materialized — an INVALID view, one the principal cannot read, one whose types we
			// cannot map — must not take the whole listing down with it, because a listing is what dbt and
			// every BI tool run BEFORE they do anything. `SELECT * FROM db.s.that_view` still fails, loudly
			// and with the provider's own message: this catch is scoped to the scan.
			//
			// ⚠ It is deliberately NOT silent. Each skip logs a WARNING naming the object and the reason,
			// so a catalog that has quietly stopped listing half its tables says so — the alternative is
			// the empty-result-as-success failure this file records elsewhere.
			optional_ptr<CatalogEntry> catalog_entry;
			try {
				catalog_entry = GetOrCreateEntry(context, table_name, nullptr, /*enumerating=*/true);
			} catch (std::exception &ex) {
				ErrorData error(ex);
				// ⚠⚠ THREE KINDS ARE NOT "this one table is broken" AND MUST NOT BE SWALLOWED.
				//   INTERRUPT — the user cancelled. Eating it per table means Ctrl-C does nothing while a
				//               large catalog enumerates, which is exactly the catalog someone cancels.
				//   FATAL / INTERNAL — the database is invalidated; continuing would mask that and report a
				//               partial listing as a successful one.
				// Everything else is a per-object failure, which is what this catch exists for.
				if (error.Type() == ExceptionType::INTERRUPT || error.Type() == ExceptionType::FATAL ||
				    error.Type() == ExceptionType::INTERNAL) {
					throw;
				}
				// ⚠ RawMessage(), not what(): a duckdb exception serializes itself as a JSON envelope, so
				// what() would bury the one useful sentence — the name of the object that is really
				// missing — inside {"exception_type":...,"exception_message":...} in a WARNING.
				DUCKDB_LOG_WARNING(context,
				                   StringUtil::Format("fabricator: table '%s.%s' skipped during enumeration: %s",
				                                      name, table_name, error.RawMessage()));
				continue;
			}
			if (catalog_entry) {
				callback(*catalog_entry);
			}
		}
		ScanDeclaredViews(context, callback);
		return;
	}
	if (type == CatalogType::SCALAR_FUNCTION_ENTRY) {
		// Snapshot the names: GetOrCreateScalarFunction locks entry_lock_ and may evict
		// a stale entry, which would invalidate an iterator over scalar_functions_.
		vector<string> names;
		vector<string> macro_names;
		{
			lock_guard<mutex> lock(entry_lock_);
			for (auto &fn : scalar_functions_) {
				names.push_back(fn);
			}
			// Catalog-bound macros are reported by the SCALAR / TABLE_FUNCTION scans, NOT by MACRO_ENTRY ones:
			// duckdb_functions() only ever scans SCALAR_FUNCTION_ENTRY / TABLE_FUNCTION_ENTRY /
			// PRAGMA_FUNCTION_ENTRY and then switches on each entry's ACTUAL type (duckdb_functions.cpp:101-105
			// and 806-826, which handle MACRO_ENTRY + TABLE_MACRO_ENTRY). Emitting them anywhere else would
			// resolve by name but never appear in duckdb_functions() / SHOW FUNCTIONS.
			for (auto &m : macros_) {
				macro_names.push_back(m.first);
			}
		}
		for (auto &fn : names) {
			auto catalog_entry = GetOrCreateScalarFunction(context, fn);
			if (catalog_entry) {
				callback(*catalog_entry);
			}
		}
		for (auto &m : macro_names) {
			// want_table=false filters to the SCALAR macros; a table macro yields nullptr here and is reported
			// by the TABLE_FUNCTION_ENTRY scan instead.
			auto catalog_entry = GetOrCreateMacro(context, m, /*want_table=*/false);
			if (catalog_entry) {
				callback(*catalog_entry);
			}
		}
		return;
	}
	if (type == CatalogType::AGGREGATE_FUNCTION_ENTRY) {
		vector<string> names;
		{
			lock_guard<mutex> lock(entry_lock_);
			for (auto &fn : aggregate_functions_) {
				names.push_back(fn.first);
			}
		}
		for (auto &fn : names) {
			auto catalog_entry = GetOrCreateAggregateFunction(context, fn);
			if (catalog_entry) {
				callback(*catalog_entry);
			}
		}
		return;
	}
	if (type == CatalogType::TABLE_FUNCTION_ENTRY) {
		vector<string> names;
		vector<string> macro_names;
		{
			lock_guard<mutex> lock(entry_lock_);
			for (auto &m : macros_) {
				macro_names.push_back(m.first); // filtered to TABLE macros below — see the scalar scan's note
			}
			for (auto &fn : table_functions_) {
				names.push_back(fn.first);
			}
			// Provider-declared in-out functions (incl. a provider's per-row `<routine>_each` form) are
			// catalog functions too.
			for (auto &fn : custom_inout_functions_) {
				names.push_back(fn);
			}
			for (auto &fn : custom_collector_functions_) {
				names.push_back(fn);
			}
			for (auto &fn : custom_lateral_functions_) {
				names.push_back(fn);
			}
			// SQL-generating (bind_replace) functions are catalog table functions too — without this they
			// resolve by name but never appear in duckdb_functions() / SHOW FUNCTIONS.
			for (auto &fn : sql_table_functions_) {
				names.push_back(fn);
			}
		}
		for (auto &fn : names) {
			auto catalog_entry = GetOrCreateTableFunction(context, fn);
			if (catalog_entry) {
				callback(*catalog_entry);
			}
		}
		for (auto &m : macro_names) {
			auto catalog_entry = GetOrCreateMacro(context, m, /*want_table=*/true);
			if (catalog_entry) {
				callback(*catalog_entry);
			}
		}
	}
}

void FabricatorSchemaEntry::Scan(CatalogType type, const std::function<void(CatalogEntry &)> &callback) {
	if (type == CatalogType::SCHEMA_ENTRY) {
		// Needs no materialization: a child schema entry exists from the moment discovery created it.
		ScanChildSchemas(callback);
		return;
	}
	// No context available: only report already-materialized entries.
	lock_guard<mutex> lock(entry_lock_);
	// macro_entries_ holds both kinds (the parse decides which), so reporting is filtered by entry type. Note
	// scalar macros are reported under SCALAR_FUNCTION_ENTRY and table macros under TABLE_FUNCTION_ENTRY, since
	// those are the only types duckdb_functions() asks for — see the context-taking overload. ONE if-chain, so
	// no type can be reported twice.
	auto report_macros = [&](CatalogType macro_type) {
		for (auto &entry : macro_entries_) {
			if (entry.second->type == macro_type) {
				callback(*entry.second);
			}
		}
	};
	if (type == CatalogType::TABLE_ENTRY) {
		for (auto &entry : entries_) {
			callback(*entry.second);
		}
		// Views too — same reason as the context-taking overload (duckdb_columns() scans TABLE_ENTRY alone).
		for (auto &entry : view_entries_) {
			callback(*entry.second);
		}
	} else if (type == CatalogType::VIEW_ENTRY) {
		for (auto &entry : view_entries_) {
			callback(*entry.second);
		}
	} else if (type == CatalogType::SCALAR_FUNCTION_ENTRY) {
		for (auto &entry : function_entries_) {
			callback(*entry.second);
		}
		report_macros(CatalogType::MACRO_ENTRY);
	} else if (type == CatalogType::AGGREGATE_FUNCTION_ENTRY) {
		for (auto &entry : aggregate_function_entries_) {
			callback(*entry.second);
		}
	} else if (type == CatalogType::TABLE_FUNCTION_ENTRY) {
		for (auto &entry : table_function_entries_) {
			callback(*entry.second);
		}
		report_macros(CatalogType::TABLE_MACRO_ENTRY);
	} else if (type == CatalogType::MACRO_ENTRY) {
		report_macros(CatalogType::MACRO_ENTRY);
	} else if (type == CatalogType::TABLE_MACRO_ENTRY) {
		report_macros(CatalogType::TABLE_MACRO_ENTRY);
	}
}

[[noreturn]] static void ReadOnly(const char *op) {
	throw NotImplementedException("fabricator: %s is not supported (read-only catalog in Phase 1)", op);
}

optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreateTable(CatalogTransaction transaction, BoundCreateTableInfo &info) {
	if (!transaction.context) {
		throw InternalException("fabricator: CREATE TABLE requires a client context");
	}
	auto &context = *transaction.context;
	auto &base = info.Base();
	FabricatorSetActiveTxn(handle_, context); // CREATE (+ optional DROP for REPLACE) joins this txn's connection

	// Column names + types, and per-column nullability (NOT NULL constraints). A DuckDB GENERATED column
	// (`col type AS (expr)`) is (mis)used as an IDENTITY marker — DuckDB has no IDENTITY concept — so its name
	// is collected for the identity arg; it is otherwise sent as a normal column (the C# SQL Server provider
	// turns it into an IDENTITY column). The generated-ness exists only here at create time.
	vector<string> names;
	vector<LogicalType> types;
	string identity_arg;
	for (auto &col : base.columns.Logical()) {
		names.push_back(col.Name().GetIdentifierName());
		types.push_back(col.Type());
		if (col.Generated()) {
			if (!identity_arg.empty()) {
				identity_arg += ",";
			}
			identity_arg += col.Name();
		}
	}
	vector<bool> nullable(names.size(), true);
	for (auto &constraint : base.constraints) {
		if (constraint->type == ConstraintType::NOT_NULL) {
			auto &nn = constraint->Cast<NotNullConstraint>();
			if (nn.index.index < nullable.size()) {
				nullable[nn.index.index] = false;
			}
		}
	}

	// Key constraints, carried to the backend as 0-based column-index groups:
	// the PRIMARY KEY as a single comma-separated group, each UNIQUE as its own.
	vector<idx_t> pk_indices;
	vector<vector<idx_t>> unique_groups;
	for (auto &constraint : base.constraints) {
		if (constraint->type != ConstraintType::UNIQUE) {
			continue;
		}
		auto &uc = constraint->Cast<UniqueConstraint>();
		vector<idx_t> group;
		for (auto &logical : uc.GetLogicalIndexes(base.columns)) {
			group.push_back(logical.index);
		}
		if (uc.IsPrimaryKey()) {
			pk_indices = group;
		} else {
			unique_groups.push_back(std::move(group));
		}
	}
	// PRIMARY KEY columns must be NOT NULL in SQL Server.
	for (auto idx : pk_indices) {
		if (idx < nullable.size()) {
			nullable[idx] = false;
		}
	}

	auto join_indices = [](const vector<idx_t> &idxs) {
		string out;
		for (idx_t i = 0; i < idxs.size(); i++) {
			if (i > 0) {
				out += ",";
			}
			out += std::to_string(idxs[i]);
		}
		return out;
	};
	string pk_arg = join_indices(pk_indices);
	string unique_arg;
	for (auto &group : unique_groups) {
		if (!unique_arg.empty()) {
			unique_arg += ";";
		}
		unique_arg += join_indices(group);
	}

	// Literal column DEFAULTs: "<index> <payload>" pairs, payload = base64(value
	// text) or "-" for DEFAULT NULL. Non-literal defaults (expressions) are skipped.
	string defaults_arg;
	for (idx_t i = 0; i < names.size(); i++) {
		auto &col = base.columns.GetColumn(LogicalIndex(i));
		if (!col.HasDefaultValue()) {
			continue;
		}
		// Unwrap one CAST level (e.g. boolean literals parse as CAST(... AS BOOLEAN)).
		const ParsedExpression *expr = &col.DefaultValue();
		if (expr->GetExpressionType() == ExpressionType::OPERATOR_CAST) {
			expr = &expr->Cast<CastExpression>().Child();
		}
		if (!expr || expr->GetExpressionType() != ExpressionType::VALUE_CONSTANT) {
			// literals only; a provider that stores every default it is given (strict_defaults) must not see the
			// column without one, so the statement is refused there
			if (ParentCatalog().Cast<FabricatorCatalog>().StrictDefaults()) {
				throw NotImplementedException(
				    "fabricator: the DEFAULT of column \"%s\" is not a constant (%s); this catalog stores a constant "
				    "default only",
				    names[i], col.DefaultValue().ToString());
			}
			continue;
		}
		auto &val = expr->Cast<ConstantExpression>().GetLiteral();
		if (!defaults_arg.empty()) {
			defaults_arg += " ";
		}
		defaults_arg += std::to_string(i) + " ";
		if (val.IsNull()) {
			defaults_arg += "-";
		} else {
			string text = val.text; // raw literal content, see the note in fabricator_partition_util.hpp
			defaults_arg += Blob::ToBase64(string_t(text.c_str(), (uint32_t)text.size()));
		}
	}

	bool replace = base.on_conflict == OnCreateConflict::REPLACE_ON_CONFLICT;
	bool if_not_exists = base.on_conflict == OnCreateConflict::IGNORE_ON_CONFLICT;

	// A plain CREATE TABLE must REFUSE an existing name. DuckDB delegates that decision to the catalog, so
	// with this check absent the create reached the provider as an ordinary create and each provider
	// answered in its own way — SQL Server raised its own 2714 (loud, but a provider error rather than a
	// catalog one), while the Delta provider's OpenOrCreateAsync simply OPENED the existing table, making
	//     CREATE TABLE t AS SELECT …        -- no rows written, exit 0, the OLD data kept
	//     CREATE TABLE t (a INT, b VARCHAR) -- no error, the DECLARED SCHEMA silently ignored
	// succeed while doing nothing.
	//
	// Note WHY a CTAS reaches this function at all, because it is not obvious and it explains the missing
	// rows: PhysicalPlanGenerator::CreatePlan(LogicalCreateTable &) probes for an existing entry and, on a
	// hit with a non-REPLACE conflict action, plans a bare PhysicalCreateTable and DISCARDS THE CHILD PLAN
	// (the SELECT). So "no rows written" was DuckDB's plan downgrade, not the provider swallowing a write —
	// the write was never planned, and the begin_bulk path (where mode = Overwrite lives) is never entered
	// in this shape. Only "no error" was ours. That same downgrade is why ONE check here covers both
	// spellings. REPLACE and IGNORE (both forwarded to the provider, see on_conflict) keep their own handling
	// below, so only ERROR_ON_CONFLICT is decided here.
	//
	// GetOrCreateEntry is the existence oracle rather than a bare table_types_ lookup, because a table can
	// exist without being in the discovered name list: an ATTACH `table_filter` bounds ENUMERATION only, and
	// that path fetches by name. It costs nothing extra either way — the CreatePlan probe above resolves
	// through this same function, so on the conflict path the entry is already cached, and a non-conflicting
	// create pays only a table_types_ miss.
	if (base.on_conflict == OnCreateConflict::ERROR_ON_CONFLICT && GetOrCreateEntry(context, base.GetQualifiedName().Name().GetIdentifierName())) {
		throw CatalogException::EntryAlreadyExists(CatalogType::TABLE_ENTRY, base.GetQualifiedName().Name());
	}

	// REPLACE is no longer a drop here (v104): the bridge decides. A provider that replaces IN PLACE (Delta) writes a
	// new version in the same log, so history, the table's declaration and its change data feed continue, and a
	// ROLLBACK leaves the replaced table rather than none; every other provider still gets drop + create, now from
	// the bridge. Dropping here made a Delta table's CREATE OR REPLACE start a NEW log at v0, and inside a
	// transaction the rollback then dropped that new table as one the transaction had created.
	const int32_t on_conflict = replace ? 2 : (if_not_exists ? 1 : 0);

	// Native CREATE TABLE ... PARTITIONED BY (cols): the column names (comma-separated) go to the provider
	// (the Delta provider records them as partition columns; SQL Server / DAX ignore the arg).
	// A provider that partitions by transforms (capability partition_transforms) gets the terms in the options
	// instead (see below), and no partition columns.
	const bool partition_terms = ParentCatalog().Cast<FabricatorCatalog>().PartitionTransforms();
	string partition_arg = partition_terms ? string() : fabricator::PartitionColumnsArg(base.partition_keys);
	// Native CREATE TABLE ... SORTED BY (cols): the SQL Server provider maps these to a Fabric Warehouse
	// WITH (CLUSTER BY (cols)) layout (Delta / DAX ignore the arg).
	string sort_arg = fabricator::PartitionColumnsArg(base.sort_keys);
	// CREATE TABLE ... WITH (key='value', ...): a flat JSON object of provider options (v67) — the provider
	// parses the keys it knows (Delta: per-table properties/write tuning) and REJECTS unknown ones.
	string options_arg = fabricator::TableOptionsArg(base.options);
	if (partition_terms) {
		options_arg = fabricator::WithPartitionTerms(options_arg, base.options, base.partition_keys);
	}

	// A schema-only Arrow stream carries the column definitions to the backend. The text-column SQL type
	// (mssql_ctas_text_type / mssql_default_varchar_length) is read C#-side from the provider settings store
	// (see docs/settings-architecture.md), not passed here.
	fabricator::ArrowProducer producer(
	    types, names,
	    fabricator::BoundaryClientProperties(context, ParentCatalog().Cast<FabricatorCatalog>().LosslessArrowBoundary()));
	producer.SetNullability(nullable);
	producer.Finish();
	fabricator::CreateTable(handle_, SchemaPathStrings(), base.GetQualifiedName().Name().GetIdentifierName(), *producer.Stream(), on_conflict, pk_arg, unique_arg,
	                      defaults_arg, partition_arg, sort_arg, identity_arg, options_arg);

	// Register the new table (also invalidates any cached entry) and return it.
	AddTable(base.GetQualifiedName().Name().GetIdentifierName(), "BASE TABLE", ActiveTxnId(context));
	return GetOrCreateEntry(context, base.GetQualifiedName().Name().GetIdentifierName());
}
optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreateFunction(CatalogTransaction, CreateFunctionInfo &) {
	ReadOnly("CREATE FUNCTION");
}
optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreateIndex(CatalogTransaction, CreateIndexInfo &,
                                                            TableCatalogEntry &) {
	ReadOnly("CREATE INDEX");
}
optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreateView(CatalogTransaction, CreateViewInfo &) {
	ReadOnly("CREATE VIEW");
}
optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreateSequence(CatalogTransaction, CreateSequenceInfo &) {
	ReadOnly("CREATE SEQUENCE");
}
optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreateTableFunction(CatalogTransaction, CreateTableFunctionInfo &) {
	ReadOnly("CREATE TABLE FUNCTION");
}
optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreateCopyFunction(CatalogTransaction, CreateCopyFunctionInfo &) {
	ReadOnly("CREATE COPY FUNCTION");
}
optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreatePragmaFunction(CatalogTransaction, CreatePragmaFunctionInfo &) {
	ReadOnly("CREATE PRAGMA FUNCTION");
}
optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreateCollation(CatalogTransaction, CreateCollationInfo &) {
	ReadOnly("CREATE COLLATION");
}
optional_ptr<CatalogEntry> FabricatorSchemaEntry::CreateType(CatalogTransaction, CreateTypeInfo &) {
	ReadOnly("CREATE TYPE");
}
void FabricatorSchemaEntry::DropEntry(ClientContext &context, DropInfo &info) {
	if (info.type != CatalogType::TABLE_ENTRY) {
		throw NotImplementedException("fabricator: only DROP TABLE is supported yet (not %s)",
		                              CatalogTypeToString(info.type));
	}
	bool if_exists = info.if_not_found == OnEntryNotFound::RETURN_NULL;
	FabricatorSetActiveTxn(handle_, context);
	fabricator::DropTable(handle_, SchemaPathStrings(), info.GetQualifiedName().Name().GetIdentifierName(), if_exists);

	RemoveTable(info.GetQualifiedName().Name().GetIdentifierName(), ActiveTxnId(context));
}
// (The hand-rolled JsonPathArray helper died with ABI v74: FabricatorRenderAlterJson owns every string in
//  the request now. It escaped only `"` and `\`, so a legal DuckDB identifier carrying a control character
//  — `"a<TAB>b"` — produced invalid JSON and the ALTER failed inside the managed parser, naming a byte
//  position rather than the column. Field paths are still ARRAYS of segments, for the reason it gave: a
//  segment name may contain dots.)

// Carries a column DEFAULT expression onto the alter request. Shared by SET DEFAULT and ADD COLUMN, so the
// two cannot drift on what counts as a literal or on how DEFAULT NULL is spelled.
//
// ⚠ Only LITERAL defaults, with ONE cast unwrapped (a boolean parses as CAST(… AS BOOLEAN)). The "default"
// key carries the literal's TEXT and a JSON null for DEFAULT NULL; a JSON string keeps an EMPTY-string
// literal distinguishable from an absent key, which the old "-"/"b"+base64 arg2 spelling needed base64 for.
//! The ONE column a `vector<Identifier> column_path` names, or a refusal.
//! ⚠ 2.0 gave SET/DROP NOT NULL and SET DEFAULT a nested field PATH; our provider surface takes a single
//! column, so a deeper path is refused BY NAME rather than flattened to its head — applying a nested
//! constraint to the enclosing column would be a wrong DDL committed without complaint.
static string SingleColumnOfPath(const vector<Identifier> &path, const char *what) {
	if (path.size() != 1) {
		string rendered;
		for (idx_t i = 0; i < path.size(); i++) {
			if (i) {
				rendered += ".";
			}
			rendered += path[i].GetIdentifierName();
		}
		throw NotImplementedException(
		    "fabricator: %s on a nested field (%s) is not supported — only a top-level column is", what,
		    path.empty() ? "<empty path>" : rendered.c_str());
	}
	return path[0].GetIdentifierName();
}

static void CarryDefault(FabricatorAlterRequest &request, const ParsedExpression *expr) {
	if (expr->GetExpressionType() == ExpressionType::OPERATOR_CAST) {
		expr = &expr->Cast<CastExpression>().Child();
	}
	if (!expr || expr->GetExpressionType() != ExpressionType::VALUE_CONSTANT) {
		throw NotImplementedException("fabricator: only literal column DEFAULTs are supported");
	}
	auto &val = expr->Cast<ConstantExpression>().GetLiteral();
	request.has_default = true;
	request.default_is_null = val.IsNull();
	if (!request.default_is_null) {
		request.default_literal = val.text; // raw: the provider quotes it (SqlServerBackend.RenderDefaultBySqlType)
	}
}

void FabricatorSchemaEntry::RefreshEntry(ClientContext &context, const string &table) {
	{
		lock_guard<mutex> lock(entry_lock_);
		RetireErase(entries_, table, retired_entries_);
		RetireAtEntriesFor(at_entries_, table, retired_entries_);
	}
	try {
		GetOrCreateEntry(context, table); // eager re-fetch on this txn's connection (no Sch-M self-block)
	} catch (...) {
		// Best-effort: on any failure leave the entry evicted (falls back to lazy re-fetch).
	}
}

void FabricatorSchemaEntry::AlterComment(CatalogTransaction transaction, AlterInfo &info) {
	if (!transaction.context) {
		throw InternalException("fabricator: COMMENT ON requires a client context");
	}
	auto &context = *transaction.context;
	FabricatorSetActiveTxn(handle_, context);
	fabricator::SetActiveOpener(reinterpret_cast<FabricatorHandle>(&context), fabricator::SessionKeyFor(&context));

	FabricatorAlterRequest request;
	Value comment;
	if (info.type == AlterType::SET_COLUMN_COMMENT) {
		auto &column_info = info.Cast<SetColumnCommentInfo>();
		request.kind = "set_column_comment";
		// ⚠ 2.0: SetColumnCommentInfo does NOT override AlterInfo::GetColumnName(), which returns an EMPTY
		// Identifier by default — so the inherited accessor silently yields nothing and the provider refuses
		// the alter for a missing column. The member is the only carrier here.
		request.column = column_info.column_name.GetIdentifierName();
		comment = column_info.comment_value;
	} else {
		auto &entry_info = info.Cast<SetCommentInfo>();
		// ⚠ SET_COMMENT is shared by every commentable catalog type (TABLE / VIEW / INDEX / SEQUENCE /
		// TYPE / MACRO), so the entry type has to be checked rather than assumed. A provider-declared VIEW
		// is a DECLARATION the provider owns (ViewDefinition, ABI v77) and a macro likewise — there is
		// nothing on the far side to store a comment against, so those are refused BY NAME instead of being
		// silently forwarded as if they were tables.
		if (entry_info.entry_catalog_type != CatalogType::TABLE_ENTRY) {
			throw NotImplementedException(
			    "fabricator: COMMENT ON is supported for TABLE and COLUMN only, not %s. A provider-declared "
			    "view or macro is a declaration the provider owns; there is nowhere to store a comment.",
			    CatalogTypeToString(entry_info.entry_catalog_type));
		}
		request.kind = "set_comment";
		comment = entry_info.comment_value;
	}
	// The key is ALWAYS emitted: `COMMENT ON … IS NULL` is the documented way to REMOVE a comment, so an
	// absent key and a null one would mean different things and only one of them is expressible. Same
	// required-key/nullable-value shape as set_default.
	request.has_comment = true;
	request.comment_is_null = comment.IsNull();
	if (!request.comment_is_null) {
		request.comment = comment.ToString();
	}

	// A COLUMN comment carries NO resolved entry type (SetColumnCommentInfo leaves catalog_entry_type
	// INVALID), so the TABLE_ENTRY check above cannot cover it and a declared VIEW's column would reach the
	// table path. MEASURED: it then failed as `table "v" does not exist` — true of no table and MISLEADING
	// about an object that plainly exists, which is the same wrong-search-direction the ADD COLUMN DEFAULT
	// work recorded. Refused with the reason instead.
	{
		lock_guard<mutex> lock(entry_lock_);
		if (views_.find(info.GetQualifiedName().Name().GetIdentifierName()) != views_.end()) {
			throw NotImplementedException(
			    "fabricator: COMMENT ON is not supported for \"%s\": it is a provider-declared view, which is a "
			    "declaration the provider owns — there is nowhere to store a comment.",
			    info.GetQualifiedName().Name().GetIdentifierName());
		}
	}
	auto entry = GetOrCreateEntry(context, info.GetQualifiedName().Name().GetIdentifierName());
	if (!entry) {
		throw CatalogException("fabricator: COMMENT ON: table \"%s\" does not exist", info.GetQualifiedName().Name().GetIdentifierName());
	}
	fabricator::TableAlter(entry->Cast<FabricatorTableEntry>().TableHandle(),
	                       FabricatorRenderAlterJson(request), nullptr);
	// ⚠ THE REFRESH IS REQUIRED, and it was NOT when this method was written: the comment then lived only on
	// the far side, so nothing the host cached could have changed. Now that table_info carries comments BACK,
	// a comment is part of the CatalogEntry — so without this eviction the entry keeps the old one and
	// `COMMENT ON t IS 'x'; SELECT comment FROM duckdb_tables()` reports the PREVIOUS value in the same
	// session. The note this replaces predicted exactly that and said what to do about it.
	RefreshEntry(context, info.GetQualifiedName().Name().GetIdentifierName());
}

void FabricatorSchemaEntry::Alter(CatalogTransaction transaction, AlterInfo &info) {
	// COMMENT ON arrives as its OWN AlterTypes and carries no AlterTableInfo, so it is dispatched before the
	// cast below rather than as a case in the switch.
	if (info.type == AlterType::SET_COMMENT || info.type == AlterType::SET_COLUMN_COMMENT) {
		AlterComment(transaction, info);
		return;
	}
	if (info.type != AlterType::ALTER_TABLE) {
		throw NotImplementedException("fabricator: only ALTER TABLE and COMMENT ON are supported");
	}
	if (!transaction.context) {
		throw InternalException("fabricator: ALTER TABLE requires a client context");
	}
	auto &context = *transaction.context;
	FabricatorSetActiveTxn(handle_, context); // every ALTER below joins this txn's connection
	fabricator::SetActiveOpener(reinterpret_cast<FabricatorHandle>(&context), fabricator::SessionKeyFor(&context)); // host-FS opener for a Delta-catalog ALTER
	auto &table_info = info.Cast<AlterTableInfo>();
	const auto table = table_info.GetQualifiedName().Name().GetIdentifierName();

	// Refresh the cached entry AFTER an ALTER. We don't just evict-and-wait-for-lazy-refetch: the lazy
	// re-fetch would be triggered by whatever binds the table next — and under dbt that is a SEPARATE
	// (introspection) transaction with no pinned connection, so its `SELECT * FROM t WHERE 1=0` runs on a
	// POOLED connection and BLOCKS on this ALTER's still-uncommitted Sch-M lock (held on THIS transaction's
	// connection) until the command timeout → catalog eviction → "table does not exist" (the concurrent
	// schema-evolution deadlock, docs/dbt-incremental.md). Instead we re-fetch EAGERLY here, on THIS
	// transaction's connection (the ambient txn was set at the top of Alter): that connection owns the Sch-M
	// lock, so a read-your-writes probe on the same session sees the new schema with NO lock wait, and the
	// fresh entry is cached — so the next bind (even in a different transaction) finds it and never issues the
	// blocking pooled re-fetch. A transaction that later ROLLS BACK leaves this entry stale (it reflects the
	// uncommitted ALTER) → RollbackTransaction invalidates the cache (fabricator_transaction.cpp).
	auto refresh = [&](const string &t) { RefreshEntry(context, t); };

	// The switch below only DESCRIBES the request (ABI v74) — it issues nothing. That is what the typed doc
	// bought: with alter_kind + arg1 + arg2 + flags each meaning something different per kind, every branch
	// had to spell its own crossing, so the fourteen calls were fourteen chances to mis-order a carrier.
	// Now there is ONE crossing and ONE piece of cache bookkeeping, both stated once, below.
	FabricatorAlterRequest request;
	// The TYPE CHANNEL for the three kinds that carry a new column/field type. Function-scoped because the
	// stream must stay alive until the crossing; nullptr for every other kind.
	unique_ptr<fabricator::ArrowProducer> column_type;
	auto carry_type = [&](const LogicalType &type, const string &column_name) {
		vector<LogicalType> types {type};
		vector<string> names {column_name};
		column_type = make_uniq<fabricator::ArrowProducer>(
		    types, names,
		    fabricator::BoundaryClientProperties(context, ParentCatalog().Cast<FabricatorCatalog>().LosslessArrowBoundary()));
		column_type->Finish();
	};

	switch (table_info.alter_table_type) {
	case AlterTableType::RENAME_TABLE: {
		auto &rt = table_info.Cast<RenameTableInfo>();
		request.kind = "rename_table";
		request.new_name = rt.new_table_name.GetIdentifierName();
		break;
	}
	case AlterTableType::RENAME_COLUMN: {
		auto &rc = table_info.Cast<RenameColumnInfo>();
		request.kind = "rename_column";
		request.column = rc.old_name.GetIdentifierName();
		request.new_name = rc.new_name.GetIdentifierName();
		break;
	}
	case AlterTableType::ADD_COLUMN: {
		auto &ac = table_info.Cast<AddColumnInfo>();
		request.kind = "add_column";
		request.column = ac.new_column.Name().GetIdentifierName();
		request.guard = ac.if_column_not_exists;
		carry_type(ac.new_column.Type(), ac.new_column.Name().GetIdentifierName());
		// ⚠⚠ THE DEFAULT MUST BE CARRIED, and dropping it was SILENT: the column appeared, existing rows
		// were NULL, and every LATER insert omitting it was NULL too, while DuckDB's own table both
		// backfills and applies the default. Measured 2026-09-08 on SQL Server AND Delta.
		//
		// ⚠ A NOT NULL default cannot reach here: DuckDB refuses `ADD COLUMN … NOT NULL DEFAULT` outright
		// ("Adding columns with constraints not yet supported"), so the only shape possible is a NULLABLE
		// column with a default. That is what lets the SQL Server side emit ONE form unconditionally.
		if (ac.new_column.HasDefaultValue()) {
			CarryDefault(request, &ac.new_column.DefaultValue());
			// ⚠⚠ THE NULL-ARRIVING-DEFAULT REFUSAL THAT STOOD HERE IS GONE — DuckDB 2.0 REMOVED ITS REASON.
			// On 1.5 `ADD COLUMN … DEFAULT <expr>` where <expr> was not an ExpressionClass::CONSTANT was
			// DELIBERATELY REWRITTEN by the parser into three statements — (1) ADD COLUMN DEFAULT NULL,
			// (2) UPDATE the existing rows, (3) SET DEFAULT — and only (1) reached a foreign catalog, where an
			// honest `DEFAULT NULL` and the rewrite's placeholder are the SAME NULL constant. Accepting it would
			// have handed the caller a sequence that completes only sometimes, because (2) is an UPDATE and our
			// rowid requirement refuses one on a table with no PK/unique/identity.
			// ⚠ MEASURED ON 2.0, on a table with NO key at all: `ADD COLUMN g BOOLEAN DEFAULT true` lands with
			// the real value — `column_default` reads 1, the pre-existing row reads true (so the backfill
			// happened) and a later INSERT omitting the column reads true. A rewrite whose (2) we would refuse
			// cannot have run, so the value now reaches us directly and a NULL constant means what it says.
			// Gate: verify_alter_default §3, which asserts those three values where it used to assert a refusal.
		}
		break;
	}
	case AlterTableType::REMOVE_COLUMN: {
		auto &rc = table_info.Cast<RemoveColumnInfo>();
		request.kind = "drop_column";
		request.column = rc.removed_column.GetIdentifierName();
		request.guard = rc.if_column_exists;
		break;
	}
	case AlterTableType::ALTER_COLUMN_TYPE: {
		auto &ct = table_info.Cast<ChangeColumnTypeInfo>();
		// Only the TYPE crosses to the provider, so a USING expression would be dropped without a word: the
		// column would be converted with a plain cast, not with what the user wrote. Without USING the binder
		// fills in CAST(<column> AS <type>) (bind_alter.cpp); that, and the bare column, mean the plain cast.
		if (ct.expression) {
			CastExpression plain(ct.target_type, make_uniq<ColumnRefExpression>(ct.column_path));
			bool plain_cast = ct.expression->Equals(plain);
			if (!plain_cast && ct.expression->GetExpressionClass() == ExpressionClass::COLUMN_REF) {
				auto &ref = ct.expression->Cast<ColumnRefExpression>();
				plain_cast = ref.GetColumnName() == ct.GetColumnName();
			}
			if (!plain_cast) {
				throw NotImplementedException(
				    "Fabricator: ALTER COLUMN %s TYPE … USING <expression> is not supported; the column can only "
				    "be converted with a plain cast (omit USING), or rewritten with an UPDATE into a new column",
				    ct.GetColumnName().GetIdentifierName());
			}
		}
		request.kind = "column_type";
		// A struct member (ALTER COLUMN s.f TYPE …) travels as the whole `path` and WITHOUT `column`, so a
		// provider that reads only the column fails instead of changing `s` itself.
		request.path.clear();
		if (ct.column_path.size() > 1) {
			for (auto &p : ct.column_path) {
				request.path.push_back(p.GetIdentifierName());
			}
		} else {
			request.column = ct.GetColumnName().GetIdentifierName();
		}
		carry_type(ct.target_type, ct.GetColumnName().GetIdentifierName());
		break;
	}
	case AlterTableType::ADD_FIELD: {
		// `ALTER TABLE t ADD COLUMN s.f <type>` — add a field INSIDE a nested struct. `path` is the
		// CONTAINING struct's; the new field's name + type ride the type channel, exactly like ADD_COLUMN.
		auto &af = table_info.Cast<AddFieldInfo>();
		request.kind = "add_field";
		request.path.clear();
		for (auto &p : af.column_path) {
			request.path.push_back(p.GetIdentifierName());
		}
		request.guard = af.if_field_not_exists;
		carry_type(af.new_field.Type(), af.new_field.Name().GetIdentifierName());
		break;
	}
	case AlterTableType::REMOVE_FIELD: {
		auto &rf = table_info.Cast<RemoveFieldInfo>();
		request.kind = "drop_field";
		request.path.clear();
		for (auto &p : rf.column_path) {
			request.path.push_back(p.GetIdentifierName());
		}
		request.guard = rf.if_column_exists;
		break;
	}
	case AlterTableType::RENAME_FIELD: {
		auto &rf = table_info.Cast<RenameFieldInfo>();
		request.kind = "rename_field";
		request.path.clear();
		for (auto &p : rf.column_path) {
			request.path.push_back(p.GetIdentifierName());
		}
		request.new_name = rf.new_name.GetIdentifierName();
		break;
	}
	// ⚠⚠ SET/DROP NOT NULL AND SET DEFAULT ADDRESS A FIELD **PATH** ON 2.0, NOT A COLUMN — and that is a
	// MODEL change rather than a rename, which is why these three do NOT override `AlterInfo::
	// GetColumnName()`: it returns ONE Identifier and they now carry `vector<Identifier> column_path`, so
	// a nested `ALTER ... ALTER COLUMN s.a SET NOT NULL` is expressible where it was not.
	// ⚠ The inherited accessor therefore yields the base's EMPTY Identifier silently, which surfaces far
	// away inside the PROVIDER as *"ALTER TABLE (set_not_null) is missing its 'column'"* — reading like our
	// bug rather than an upstream move. Same class as the SetColumnCommentInfo case above.
	// ⚠ A path LONGER than one element is REFUSED rather than flattened: our provider surface takes a
	// single column, and silently applying a nested constraint to the top-level column would be a wrong
	// DDL, not a missing feature.
	case AlterTableType::SET_NOT_NULL: {
		auto &sn = table_info.Cast<SetNotNullInfo>();
		request.kind = "set_not_null";
		request.column = SingleColumnOfPath(sn.column_path, "SET NOT NULL");
		break;
	}
	case AlterTableType::DROP_NOT_NULL: {
		auto &dn = table_info.Cast<DropNotNullInfo>();
		request.kind = "drop_not_null";
		request.column = SingleColumnOfPath(dn.column_path, "DROP NOT NULL");
		break;
	}
	case AlterTableType::SET_DEFAULT: {
		auto &sd = table_info.Cast<SetDefaultInfo>();
		request.column = SingleColumnOfPath(sd.column_path, "SET/DROP DEFAULT");
		if (!sd.expression) {
			request.kind = "drop_default"; // DROP DEFAULT is SET DEFAULT with no expression
			break;
		}
		request.kind = "set_default";
		CarryDefault(request, sd.expression.get());
		break;
	}
	case AlterTableType::SET_SORTED_BY: {
		// ALTER TABLE t SET SORTED BY (a, b) / RESET SORTED BY (empty orders). Clustering has no sort
		// direction — only plain (implicitly ascending) column names are accepted.
		auto &ss = table_info.Cast<SetSortedByInfo>();
		request.kind = "set_sorted_by";
		request.has_columns = true; // an EMPTY list is the RESET spelling, not an absent one
		for (auto &order : ss.orders) {
			if (order.type == OrderType::DESCENDING) {
				throw NotImplementedException(
				    "fabricator: SET SORTED BY has no sort direction — use plain column names");
			}
			if (!order.expression || order.expression->GetExpressionType() != ExpressionType::COLUMN_REF) {
				throw NotImplementedException("fabricator: SET SORTED BY accepts plain column names only");
			}
			request.columns.push_back(
			    order.expression->Cast<ColumnRefExpression>().GetColumnName().GetIdentifierName());
		}
		break;
	}
	case AlterTableType::SET_PARTITIONED_BY: {
		// Crossed so the provider errors meaningfully (Delta: repartitioning needs a full rewrite —
		// COPY ... MODE 'overwrite' + PARTITION_COLUMNS; SQL Server/DAX: unsupported).
		auto &sp = table_info.Cast<SetPartitionedByInfo>();
		request.kind = "set_partitioned_by";
		request.has_columns = true;
		// a provider that partitions by transforms gets each key as a term (capability partition_transforms)
		const bool partition_terms = ParentCatalog().Cast<FabricatorCatalog>().PartitionTransforms();
		for (auto &key : sp.partition_keys) {
			if (partition_terms && key) {
				request.columns.push_back(fabricator::PartitionTermText(*key));
				continue;
			}
			if (!key || key->GetExpressionType() != ExpressionType::COLUMN_REF) {
				throw NotImplementedException("fabricator: SET PARTITIONED BY accepts plain column names only");
			}
			request.columns.push_back(key->Cast<ColumnRefExpression>().GetColumnName().GetIdentifierName());
		}
		break;
	}
	case AlterTableType::SET_TABLE_OPTIONS: {
		// `ALTER TABLE t SET (key = value, …)` — the per-table write settings, the same vocabulary the
		// CREATE TABLE WITH clause takes, which is why the values go through the SAME renderer
		// (TableOptionsArg: constants only, one CAST level unwrapped, a LIST literal joined with commas).
		// The host does not know what any key MEANS — the provider parses the ones it knows and must
		// REJECT the rest, exactly as it does for WITH. Rendering here would be a second vocabulary.
		auto &so = table_info.Cast<SetTableOptionsInfo>();
		request.kind = "set_table_options";
		request.has_options = true;
		for (auto &kv : so.table_options) {
			request.options.emplace_back(kv.first, fabricator::TableOptionValueText(kv.first, kv.second.get()));
		}
		break;
	}
	case AlterTableType::RESET_TABLE_OPTIONS: {
		// `ALTER TABLE t RESET (key, …)` — remove the table's own override so the layer below (the session
		// setting, then the ATTACH default, then the engine default) decides again. Names only; there is
		// no value to render.
		auto &ro = table_info.Cast<ResetTableOptionsInfo>();
		request.kind = "reset_table_options";
		request.has_reset_options = true;
		for (auto &key : ro.table_options) {
			request.reset_options.push_back(key.GetIdentifierName());
		}
		break;
	}
	default:
		throw NotImplementedException("fabricator: this ALTER TABLE variant is not supported yet");
	}

	// The table-session handle replaces the (schema, table) pair the old alter_table carried. Resolving it
	// here costs NO extra crossing: Catalog::Alter looked this very entry up moments ago to decide whether
	// to dispatch at all (catalog.cpp — it returns early when the lookup misses), so this is a cache hit on
	// the entry DuckDB just materialized. Resolved AFTER the switch so a variant that throws never
	// materializes anything.
	auto alter_entry = GetOrCreateEntry(context, table);
	if (!alter_entry) {
		throw CatalogException("fabricator: ALTER TABLE: table \"%s\" does not exist", table);
	}
	fabricator::TableAlter(alter_entry->Cast<FabricatorTableEntry>().TableHandle(),
	                       FabricatorRenderAlterJson(request), column_type ? column_type->Stream() : nullptr);

	if (table_info.alter_table_type == AlterTableType::RENAME_TABLE) {
		// A rename MOVES the entry rather than refreshing it: the name list is re-keyed and both names are
		// evicted (the old one is gone, the new one may shadow a stale entry).
		auto &rt = table_info.Cast<RenameTableInfo>();
		auto txn_id = ActiveTxnId(context);
		lock_guard<mutex> lock(entry_lock_);
		auto it = table_types_.find(table);
		string type = it != table_types_.end() ? it->second : string("BASE TABLE");
		NotePendingLocked(table, txn_id);
		table_types_.erase(table);
		RetireErase(entries_, table, retired_entries_);
		RetireAtEntriesFor(at_entries_, table, retired_entries_);
		NotePendingLocked(rt.new_table_name.GetIdentifierName(), txn_id);
		table_types_[rt.new_table_name.GetIdentifierName()] = type;
		RetireErase(entries_, rt.new_table_name.GetIdentifierName(), retired_entries_);
		RetireAtEntriesFor(at_entries_, rt.new_table_name.GetIdentifierName(), retired_entries_);
	} else {
		refresh(table);
	}
}

} // namespace duckdb
