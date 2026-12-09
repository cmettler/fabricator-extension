// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

//===----------------------------------------------------------------------===//
//                         fabricator — table catalog entry (impl)
//===----------------------------------------------------------------------===//

#include "catalog/fabricator_table_entry.hpp"

#include "fabricator/arrow_ingest.hpp"
#include "fabricator/json_text.hpp"
#include "fabricator/clr_host.hpp"
#include "fabricator/fabricator_file_scan.hpp"
#include "catalog/fabricator_catalog.hpp"
#include "catalog/fabricator_metadata.hpp"
#include "catalog/fabricator_txn_util.hpp"
#include "duckdb/catalog/entry_lookup_info.hpp"
#include "duckdb/common/column_index.hpp"
#include "duckdb/common/serializer/deserializer.hpp"
#include "duckdb/common/serializer/serializer.hpp"
#include "duckdb/common/string_util.hpp"
#include "duckdb/logging/logger.hpp"
#include "duckdb/common/printer.hpp"
#include "duckdb/common/enums/expression_type.hpp"
#include <cstdlib>
#include "duckdb/planner/binder.hpp"
#include "duckdb/planner/constraints/bound_check_constraint.hpp"
#include "duckdb/planner/operator/logical_get.hpp"
#include "duckdb/planner/operator/logical_projection.hpp"
#include "duckdb/planner/operator/logical_update.hpp"
#include "duckdb/planner/tableref/bound_at_clause.hpp"
#include "duckdb/planner/expression/bound_between_expression.hpp"
#include "duckdb/planner/expression/bound_columnref_expression.hpp"
#include "duckdb/planner/expression/bound_reference_expression.hpp"
#include "duckdb/planner/expression/bound_comparison_expression.hpp"
#include "duckdb/planner/expression/bound_conjunction_expression.hpp"
#include "duckdb/planner/expression/bound_constant_expression.hpp"
#include "duckdb/planner/expression/bound_function_expression.hpp"
#include "duckdb/planner/expression/bound_operator_expression.hpp"
#include "duckdb/function/scalar/struct_utils.hpp"
#include "duckdb/planner/operator/logical_get.hpp"
#include "duckdb/storage/statistics/base_statistics.hpp"
#include "duckdb/storage/statistics/numeric_stats.hpp"
#include "duckdb/storage/statistics/string_stats.hpp"
#include "duckdb/function/partition_stats.hpp"
#include "duckdb/storage/statistics/node_statistics.hpp"
#include "duckdb/storage/table_storage_info.hpp"

namespace duckdb {

namespace {

// Serializes the superset-safe subset of a DuckDB filter expression tree into the
// pushdown predicate JSON (FilterNode), collecting constants into `constants` (the
// JSON references them by index). "Superset-safe" = a row that truly matches always
// passes the emitted SQL; pushdown is best-effort (DuckDB re-applies every filter),
// so over-approximation is correct, under-approximation is not.
class FilterSerializer {
public:
	// `string_order_pushable` = the source orders strings the same way DuckDB does for these scans (a binary
	// `_BIN/_BIN2` SQL collation, or a byte-ordered source like Parquet/Delta statistics). When true, string
	// ordering comparisons (`<` `<=` `>` `>=` `<>` `is_distinct`) and string BETWEEN are superset-safe to push;
	// otherwise only string equality (`=`/`is_not_distinct`, superset-safe under any collation) is pushed.
	//
	// `strict` = the EXACT mode predicate DML needs (ABI v93, FabricatorSerializeExactFilter): a DELETE has no
	// re-application above it, so a predicate rendered WEAKER than the user's deletes rows nobody named.
	// Strict refuses every approximation the scan mode makes on purpose — a dropped AND conjunct, string /
	// blob / uuid / float / temporal comparisons (collation, trailing-space, trailing-zero-byte and precision
	// semantics all differ on SQL Server), struct paths — and requires each column ref to name THIS scan.
	FilterSerializer(LogicalGet &get, vector<Value> &constants, bool string_order_pushable, bool strict = false,
	                 bool exact_strings = false, vector<string> *referenced = nullptr)
	    : get_(get), constants_(constants), string_order_pushable_(string_order_pushable), strict_(strict),
	      exact_strings_(exact_strings), referenced_(referenced) {
	}

	// Returns true and fills `out` (a JSON object) + `sql` (an equivalent DuckDB SQL predicate, literals
	// inlined) iff `e` was fully serialized. `sql` is 1:1 with `out` and only consumed by the native
	// (read_parquet-on-DuckDB) path; both are always produced together so they cannot diverge.
	bool Serialize(const Expression &e, string &out, string &sql) {
		switch (e.GetExpressionClass()) {
		case ExpressionClass::BOUND_FUNCTION: {
			// DuckDB 2.0 lowered BOTH comparisons and BETWEEN onto BoundFunctionExpression, so this class now
			// carries them alongside ordinary functions (struct_extract among them). The two discriminators
			// are disjoint: IsComparison covers exactly the eight binary comparison types (read from
			// comparison.cpp, which deliberately excludes BETWEEN), and a range is COMPARE_BETWEEN.
			// ⚠ COMPARE_NOT_BETWEEN is deliberately NOT handled — refusing is always superset-safe, since
			// DuckDB re-applies every predicate anyway.
			auto &fexpr = e.Cast<BoundFunctionExpression>();
			if (BoundComparisonExpression::IsComparison(e)) {
				return Comparison(fexpr, out, sql);
			}
			if (e.GetExpressionType() == ExpressionType::COMPARE_BETWEEN) {
				return Between(fexpr, out, sql);
			}
			return false;
		}
		case ExpressionClass::BOUND_OPERATOR:
			return Operator(e.Cast<BoundOperatorExpression>(), out, sql);
		case ExpressionClass::BOUND_CONJUNCTION:
			return Conjunction(e.Cast<BoundConjunctionExpression>(), out, sql);
		default:
			return false;
		}
	}

	// One UPDATE … SET value, as a value-node tree (strict mode only, ABI v94):
	//   {"op":"const","val":i} | {"op":"col","col":"x"} | {"op":"+|-|*","children":[a,b]}
	// The same rule as the predicate: render EXACTLY or refuse. What is admitted, and why each is exact:
	//   a CONSTANT of an exact type or VARCHAR — assigning a string is not a comparison, so the collation
	//     question that keeps VARCHAR out of predicates does not arise, and the rowid path sends the very same
	//     value as a parameter;
	//   a COLUMN of an exact type — the server copies its own stored value;
	//   integer + - * — both engines compute exact integer arithmetic, so whenever BOTH succeed they agree.
	//     Where they can differ is only an intermediate OVERFLOW: DuckDB keeps the operand type, SQL Server may
	//     widen, so a nested expression can fail here and succeed there — an error against a correct answer,
	//     never two different answers. Division is out: DuckDB's `/` is float division.
	// Anything else — a CAST (the binder adds one whenever the value's type is not the column's), a function, a
	// DECIMAL or temporal operand — is refused, and the UPDATE keeps the rowid path.
	bool SerializeValue(const Expression &e, string &out) {
		if (!strict_) {
			return false;
		}
		switch (e.GetExpressionClass()) {
		case ExpressionClass::BOUND_CONSTANT: {
			auto &type = e.GetReturnType();
			if (!ExactType(type) && type.id() != LogicalTypeId::VARCHAR) {
				return false;
			}
			out = "{\"op\":\"const\",\"val\":" + to_string(AddConstant(e.Cast<BoundConstantExpression>().GetValue())) +
			      "}";
			return true;
		}
		case ExpressionClass::BOUND_REF:
		case ExpressionClass::BOUND_COLUMN_REF: {
			string name;
			LogicalType type;
			if (!ColumnName(e, name, type) || !ExactType(type)) {
				return false;
			}
			out = "{\"op\":\"col\",\"col\":";
			JsonStr(name, out);
			out += "}";
			return true;
		}
		case ExpressionClass::BOUND_FUNCTION: {
			auto &func = e.Cast<BoundFunctionExpression>();
			auto &children = func.GetChildren();
			string op = func.Function().GetName().GetIdentifierName();
			if ((op != "+" && op != "-" && op != "*") || children.size() != 2 || !IntegerType(e.GetReturnType()) ||
			    !IntegerType(children[0]->GetReturnType()) || !IntegerType(children[1]->GetReturnType())) {
				return false;
			}
			string lhs, rhs;
			if (!SerializeValue(*children[0], lhs) || !SerializeValue(*children[1], rhs)) {
				return false;
			}
			out = "{\"op\":\"" + op + "\",\"children\":[" + lhs + "," + rhs + "]}";
			return true;
		}
		default:
			return false;
		}
	}

private:
	// The integer types SET arithmetic is admitted for (see SerializeValue). UTINYINT is SQL Server's tinyint.
	static bool IntegerType(const LogicalType &type) {
		switch (type.id()) {
		case LogicalTypeId::TINYINT:
		case LogicalTypeId::SMALLINT:
		case LogicalTypeId::INTEGER:
		case LogicalTypeId::BIGINT:
		case LogicalTypeId::UTINYINT:
			return true;
		default:
			return false;
		}
	}

	static void JsonStr(const string &s, string &out) {
		fabricator::AppendJsonQuoted(s, out);
	}

	// A DuckDB double-quoted identifier ("col", with any embedded " doubled) for the native SQL WHERE.
	static void SqlIdent(const string &s, string &out) {
		out += '"';
		for (char c : s) {
			if (c == '"') {
				out += "\"\"";
			} else {
				out += c;
			}
		}
		out += '"';
	}

	// The comparison operator as it appears in the native SQL predicate (between column and literal).
	// nullptr for a token we don't emit as SQL.
	static const char *CmpSqlToken(const char *json_tok) {
		string t(json_tok);
		if (t == "is_distinct") {
			return "IS DISTINCT FROM";
		}
		if (t == "is_not_distinct") {
			return "IS NOT DISTINCT FROM";
		}
		return json_tok; // = <> < > <= >= are identical in DuckDB SQL
	}

	// Resolve a column-ref expression to its provider column name.
	bool ColumnName(const Expression &e, string &name, LogicalType &type) {
		// ⚠ STRICT mode runs at PHYSICAL planning (the plan-less PlanDelete), and by then DuckDB's
		// ColumnBindingResolver has already rewritten every column ref into a BOUND_REF — a POSITION in the
		// child chunk — where the optimizer-time pushdown sees BOUND_COLUMN_REFs. The caller guarantees the
		// child IS this scan (FILTER directly over it), so a position resolves through the scan's OUTPUT:
		// projection_ids index into column_ids, empty = all of them.
		if (strict_ && e.GetExpressionClass() == ExpressionClass::BOUND_REF) {
			auto pos = e.Cast<BoundReferenceExpression>().Index();
			auto &out_cols = get_.GetColumnIds();
			idx_t col_pos = pos;
			if (!get_.projection_ids.empty()) {
				if (pos >= get_.projection_ids.size()) {
					return false;
				}
				col_pos = get_.projection_ids[pos].GetIndex();
			}
			if (col_pos >= out_cols.size()) {
				return false;
			}
			auto &oci = out_cols[col_pos];
			if (!oci.HasPrimaryIndex() || oci.HasChildren() || oci.GetPrimaryIndex() >= get_.names.size()) {
				return false;
			}
			name = get_.names[oci.GetPrimaryIndex()].GetIdentifierName();
			type = e.GetReturnType();
			Reference(name);
			return true;
		}
		if (e.GetExpressionClass() != ExpressionClass::BOUND_COLUMN_REF) {
			return false;
		}
		auto &ref = e.Cast<BoundColumnRefExpression>();
		if (strict_ && ref.Binding().table_index != get_.table_index) {
			return false; // a column of some other relation — not this table's predicate
		}
		auto &cols = get_.GetColumnIds();
		if (ref.Binding().column_index >= cols.size()) {
			return false;
		}
		auto &ci = cols[ref.Binding().column_index];
		if (!ci.HasPrimaryIndex() || ci.HasChildren()) {
			return false; // struct sub-field / non-numeric ref: not pushed
		}
		auto table_col = ci.GetPrimaryIndex();
		if (table_col >= get_.names.size()) {
			return false;
		}
		name = get_.names[table_col].GetIdentifierName();
		type = ref.GetReturnType();
		Reference(name);
		return true;
	}

	void Reference(const string &name) {
		if (referenced_) {
			referenced_->push_back(name);
		}
	}

	// Resolve a column ref OR a struct_extract(...) chain over one to its provider column PATH
	// (path[0] = the top-level column name, then the member names down to the leaf) + the LEAF type.
	// `WHERE (s).a = 5` arrives here as struct_extract(s, 'a') = 5 (bind_columnref/CreateStructExtract);
	// nested access nests the calls. Member names are resolved from the child struct type via the bound
	// extract index (StructExtractBindData) — exact case, matching parquet/stats keys — which also covers
	// struct_extract_at's positional form.
	bool ColumnPath(const Expression &e, vector<string> &path, LogicalType &type) {
		if (e.GetExpressionClass() == ExpressionClass::BOUND_FUNCTION) {
			if (strict_) {
				return false; // struct members: no SQL Server equivalent to render exactly
			}
			auto &func = e.Cast<BoundFunctionExpression>();
			if ((func.Function().GetName() != "struct_extract" && func.Function().GetName() != "struct_extract_at") ||
			    func.GetChildren().size() != 2 || !func.BindInfo()) {
				return false;
			}
			if (!ColumnPath(*func.GetChildren()[0], path, type)) {
				return false;
			}
			auto &parent_type = func.GetChildren()[0]->GetReturnType();
			if (parent_type.id() != LogicalTypeId::STRUCT) {
				return false; // VARIANT member access etc.: not a plain struct path
			}
			auto member = func.BindInfo()->Cast<StructExtractBindData>().index;
			auto &members = StructType::GetChildTypes(parent_type);
			if (member >= members.size()) {
				return false;
			}
			path.push_back(members[member].first.GetIdentifierName());
			type = e.GetReturnType();
			return true;
		}
		string name;
		if (!ColumnName(e, name, type)) {
			return false;
		}
		path.clear();
		path.push_back(std::move(name));
		return true;
	}

	// Emit the column reference into the JSON object body: a plain column as `"col":"name"`, a
	// struct-member path as `"path":["s","a"]` with NO "col" — a renderer without path support then
	// throws/skips (falls back to no pushdown) instead of mis-rendering the top-level column.
	static void JsonColumnRef(const vector<string> &path, string &out) {
		if (path.size() == 1) {
			out += "\"col\":";
			JsonStr(path[0], out);
			return;
		}
		out += "\"path\":[";
		for (idx_t i = 0; i < path.size(); i++) {
			if (i) {
				out += ',';
			}
			JsonStr(path[i], out);
		}
		out += ']';
	}

	// Comparison operator -> JSON token; "" if not a pushable comparison.
	static const char *CmpToken(ExpressionType t) {
		switch (t) {
		case ExpressionType::COMPARE_EQUAL:
			return "=";
		case ExpressionType::COMPARE_NOTEQUAL:
			return "<>";
		case ExpressionType::COMPARE_LESSTHAN:
			return "<";
		case ExpressionType::COMPARE_GREATERTHAN:
			return ">";
		case ExpressionType::COMPARE_LESSTHANOREQUALTO:
			return "<=";
		case ExpressionType::COMPARE_GREATERTHANOREQUALTO:
			return ">=";
		case ExpressionType::COMPARE_DISTINCT_FROM:
			return "is_distinct";
		case ExpressionType::COMPARE_NOT_DISTINCT_FROM:
			return "is_not_distinct";
		default:
			return nullptr;
		}
	}

	static ExpressionType Flip(ExpressionType t) {
		switch (t) {
		case ExpressionType::COMPARE_LESSTHAN:
			return ExpressionType::COMPARE_GREATERTHAN;
		case ExpressionType::COMPARE_GREATERTHAN:
			return ExpressionType::COMPARE_LESSTHAN;
		case ExpressionType::COMPARE_LESSTHANOREQUALTO:
			return ExpressionType::COMPARE_GREATERTHANOREQUALTO;
		case ExpressionType::COMPARE_GREATERTHANOREQUALTO:
			return ExpressionType::COMPARE_LESSTHANOREQUALTO;
		default:
			return t; // equal / not-equal / (not-)distinct are symmetric
		}
	}

	// DuckDB string comparison is exact (case+accent sensitive); SQL Server uses the
	// column collation, which for `=`/IN is typically LOOSER (=> superset, safe) but
	// for ordering / `<>` / IS DISTINCT can be a strict subset (=> drops rows). So for
	// VARCHAR push only the positive-equality shapes.
	bool SafeForType(const char *cmp, const LogicalType &type) const {
		if (strict_) {
			return Exact(type);
		}
		if (type.id() != LogicalTypeId::VARCHAR) {
			return true; // numeric / temporal / bool / blob / uuid: exact
		}
		// Equality is superset-safe under ANY string collation (a case-insensitive source returns a superset;
		// DuckDB re-applies). Ordering / not-equal match DuckDB only when the source is byte/binary-ordered.
		string c(cmp);
		if (c == "=" || c == "is_not_distinct") {
			return true;
		}
		return string_order_pushable_;
	}

	// The strict-mode allow-list: types whose comparison means the same thing in DuckDB and on SQL Server, so
	// a pushed predicate selects exactly the rows DuckDB would. Everything else falls back to the rowid path:
	//   VARCHAR — collation (often case-insensitive) and SQL Server ignores TRAILING SPACES in `=`;
	//   BLOB    — SQL Server ignores trailing zero bytes; UUID — uniqueidentifier orders by a different byte
	//   order; FLOAT/DOUBLE — NaN; TIMESTAMP/TIME — the constant is bound as datetime2 while a legacy
	//   `datetime` column is held truncated to microseconds in DuckDB, so a boundary row can differ.
	static bool ExactType(const LogicalType &type) {
		switch (type.id()) {
		case LogicalTypeId::BOOLEAN:
		case LogicalTypeId::TINYINT:
		case LogicalTypeId::SMALLINT:
		case LogicalTypeId::INTEGER:
		case LogicalTypeId::BIGINT:
		case LogicalTypeId::UTINYINT:
		case LogicalTypeId::USMALLINT:
		case LogicalTypeId::UINTEGER:
		case LogicalTypeId::UBIGINT:
		case LogicalTypeId::DECIMAL:
		case LogicalTypeId::DATE:
			return true;
		default:
			return false;
		}
	}

	// The allow-list as THIS provider sees it: a provider whose string comparison is DuckDB's own (byte order,
	// no collation, no trailing-space rule — Delta) admits VARCHAR too (`exact_strings`, from table_dml_info).
	bool Exact(const LogicalType &type) const {
		return ExactType(type) || (exact_strings_ && type.id() == LogicalTypeId::VARCHAR);
	}

	idx_t AddConstant(const Value &v) {
		idx_t idx = constants_.size();
		constants_.push_back(v);
		return idx;
	}

	bool Comparison(const BoundFunctionExpression &cmp, string &out, string &sql) {
		auto type = cmp.GetExpressionType();
		const Expression *col = nullptr;
		const Expression *constant = nullptr;
		bool flipped = false;
		auto &lhs = BoundComparisonExpression::Left(cmp);
		auto &rhs = BoundComparisonExpression::Right(cmp);
		auto lc = lhs.GetExpressionClass();
		auto rc = rhs.GetExpressionClass();
		// Column side = a plain column ref OR a struct_extract chain (ColumnPath validates the shape).
		auto is_col_side = [](ExpressionClass c) {
			return c == ExpressionClass::BOUND_COLUMN_REF || c == ExpressionClass::BOUND_FUNCTION ||
			       c == ExpressionClass::BOUND_REF; // BOUND_REF: strict mode only (ColumnName refuses it otherwise)
		};
		if (is_col_side(lc) && rc == ExpressionClass::BOUND_CONSTANT) {
			col = &lhs;
			constant = &rhs;
		} else if (is_col_side(rc) && lc == ExpressionClass::BOUND_CONSTANT) {
			col = &rhs;
			constant = &lhs;
			flipped = true;
		} else {
			return false;
		}
		vector<string> path;
		LogicalType coltype;
		if (!ColumnPath(*col, path, coltype)) {
			return false;
		}
		if (flipped) {
			type = Flip(type);
		}
		const char *tok = CmpToken(type);
		if (!tok || !SafeForType(tok, coltype)) {
			return false;
		}
		auto &value = constant->Cast<BoundConstantExpression>().GetValue();
		if (value.IsNull()) {
			return false; // `col <op> NULL` is unknown; leave it to DuckDB
		}
		idx_t idx = AddConstant(value);
		out = "{\"op\":\"compare\",\"cmp\":\"";
		out += tok;
		out += "\",";
		JsonColumnRef(path, out);
		out += ",\"val\":" + to_string(idx) + "}";
		sql.clear();
		// Struct-member predicates get NO native-SQL twin: the native read runs over the provider's storage
		// layout, where a column-mapped table's nested children carry PHYSICAL names — a rendered logical
		// member access would mis-bind the per-file query. The JSON path (stats pruning) is layout-translated
		// by the provider; applying fewer predicates as SQL is always superset-safe.
		if (path.size() == 1) {
			SqlIdent(path[0], sql);
			sql += ' ';
			sql += CmpSqlToken(tok);
			sql += ' ';
			sql += value.ToSQLString();
		}
		return true;
	}

	bool Operator(const BoundOperatorExpression &op, string &out, string &sql) {
		auto type = op.GetExpressionType();
		if (type == ExpressionType::OPERATOR_IS_NULL || type == ExpressionType::OPERATOR_IS_NOT_NULL) {
			if (op.GetChildren().size() != 1) {
				return false;
			}
			vector<string> path;
			LogicalType coltype;
			if (!ColumnPath(*op.GetChildren()[0], path, coltype)) {
				return false;
			}
			out = "{\"op\":\"";
			out += type == ExpressionType::OPERATOR_IS_NULL ? "is_null" : "is_not_null";
			out += "\",";
			JsonColumnRef(path, out);
			out += "}";
			sql.clear();
			if (path.size() == 1) { // struct-member: JSON only (see Comparison)
				SqlIdent(path[0], sql);
				sql += type == ExpressionType::OPERATOR_IS_NULL ? " IS NULL" : " IS NOT NULL";
			}
			return true;
		}
		if (type == ExpressionType::COMPARE_IN) {
			// children[0] = column, children[1..] = constants (IN-rewriting runs after
			// filter pushdown, so IN is still a single operator here). IN is positive
			// equality => superset-safe for all types (incl VARCHAR).
			if (op.GetChildren().size() < 2) {
				return false;
			}
			vector<string> path;
			LogicalType coltype;
			if (!ColumnPath(*op.GetChildren()[0], path, coltype)) {
				return false;
			}
			if (strict_ && !Exact(coltype)) {
				return false;
			}
			vector<Value> values;
			for (idx_t i = 1; i < op.GetChildren().size(); i++) {
				if (op.GetChildren()[i]->GetExpressionClass() != ExpressionClass::BOUND_CONSTANT) {
					return false;
				}
				auto &v = op.GetChildren()[i]->Cast<BoundConstantExpression>().GetValue();
				if (v.IsNull()) {
					return false;
				}
				values.push_back(v);
			}
			bool emit_sql = path.size() == 1; // struct-member: JSON only (see Comparison)
			out = "{\"op\":\"in\",";
			JsonColumnRef(path, out);
			out += ",\"vals\":[";
			sql.clear();
			if (emit_sql) {
				SqlIdent(path[0], sql);
				sql += " IN (";
			}
			for (idx_t i = 0; i < values.size(); i++) {
				if (i) {
					out += ',';
					if (emit_sql) {
						sql += ", ";
					}
				}
				out += to_string(AddConstant(values[i]));
				if (emit_sql) {
					sql += values[i].ToSQLString();
				}
			}
			out += "]}";
			if (emit_sql) {
				sql += ')';
			}
			return true;
		}
		return false; // OPERATOR_NOT etc.: leave to DuckDB
	}

	bool Conjunction(const BoundConjunctionExpression &conj, string &out, string &sql) {
		auto type = conj.GetExpressionType();
		bool is_and = type == ExpressionType::CONJUNCTION_AND;
		bool is_or = type == ExpressionType::CONJUNCTION_OR;
		if (!is_and && !is_or) {
			return false;
		}
		vector<string> parts;
		vector<string> sql_parts;
		for (auto &child : conj.GetChildren()) {
			string js, cs;
			if (Serialize(*child, js, cs)) {
				parts.push_back(std::move(js));
				sql_parts.push_back(std::move(cs));
			} else if (is_or || strict_) {
				return false; // OR is all-or-nothing (dropping a branch would be a subset); strict: AND too
			}
			// AND: dropping a branch only widens the result (superset), so partial is OK.
		}
		if (parts.empty()) {
			return false;
		}
		if (parts.size() == 1) {
			out = parts[0];
			sql = sql_parts[0];
			return true;
		}
		out = "{\"op\":\"";
		out += is_and ? "and" : "or";
		out += "\",\"children\":[";
		for (idx_t i = 0; i < parts.size(); i++) {
			if (i) {
				out += ',';
			}
			out += parts[i];
		}
		out += "]}";
		// The SQL twin per child may be EMPTY (struct-member predicates are JSON-only): AND may skip an
		// empty child (fewer predicates = superset); OR must drop the whole disjunction (a narrowed branch
		// would be a subset). The JSON above is unaffected.
		sql.clear();
		vector<string> sqls;
		for (auto &cs : sql_parts) {
			if (!cs.empty()) {
				sqls.push_back(cs);
			} else if (is_or) {
				return true; // JSON emitted; no SQL twin for the OR
			}
		}
		if (sqls.empty()) {
			return true;
		}
		if (sqls.size() == 1) {
			sql = sqls[0];
			return true;
		}
		const char *joiner = is_and ? " AND " : " OR ";
		sql = "(";
		for (idx_t i = 0; i < sqls.size(); i++) {
			if (i) {
				sql += joiner;
			}
			sql += sqls[i];
		}
		sql += ')';
		return true;
	}

	// DuckDB 2.0 lowered BETWEEN onto BoundFunctionExpression, exactly as it did comparisons; the old class
	// name is now a struct of static helpers over that. Same shape as Comparison() above.
	bool Between(const BoundFunctionExpression &b, string &out, string &sql) {
		vector<string> path;
		LogicalType coltype;
		if (!BoundBetweenExpression::HasValidBindData(b)) {
			return false;
		}
		auto &lower = BoundBetweenExpression::LowerBound(b);
		auto &upper = BoundBetweenExpression::UpperBound(b);
		if (!ColumnPath(BoundBetweenExpression::Input(b), path, coltype)) {
			return false;
		}
		if (coltype.id() == LogicalTypeId::VARCHAR && !string_order_pushable_) {
			return false; // string range: collation-dependent ordering, not superset-safe (unless byte-ordered)
		}
		if (strict_ && !Exact(coltype)) {
			return false;
		}
		if (lower.GetExpressionClass() != ExpressionClass::BOUND_CONSTANT ||
		    upper.GetExpressionClass() != ExpressionClass::BOUND_CONSTANT) {
			return false;
		}
		auto &lo = lower.Cast<BoundConstantExpression>().GetValue();
		auto &hi = upper.Cast<BoundConstantExpression>().GetValue();
		if (lo.IsNull() || hi.IsNull()) {
			return false;
		}
		idx_t lo_idx = AddConstant(lo);
		idx_t hi_idx = AddConstant(hi);
		const char *lo_op = BoundBetweenExpression::LowerInclusive(b) ? ">=" : ">";
		const char *hi_op = BoundBetweenExpression::UpperInclusive(b) ? "<=" : "<";
		out = "{\"op\":\"and\",\"children\":[{\"op\":\"compare\",\"cmp\":\"";
		out += lo_op;
		out += "\",";
		JsonColumnRef(path, out);
		out += ",\"val\":" + to_string(lo_idx) + "},{\"op\":\"compare\",\"cmp\":\"";
		out += hi_op;
		out += "\",";
		JsonColumnRef(path, out);
		out += ",\"val\":" + to_string(hi_idx) + "}]}";
		sql.clear();
		if (path.size() == 1) { // struct-member: JSON only (see Comparison)
			sql = "(";
			SqlIdent(path[0], sql);
			sql += ' ';
			sql += lo_op;
			sql += ' ';
			sql += lo.ToSQLString();
			sql += " AND ";
			SqlIdent(path[0], sql);
			sql += ' ';
			sql += hi_op;
			sql += ' ';
			sql += hi.ToSQLString();
			sql += ')';
		}
		return true;
	}

	LogicalGet &get_;
	vector<Value> &constants_;
	bool string_order_pushable_;
	bool strict_;
	bool exact_strings_;
	vector<string> *referenced_;
};

} // namespace

// pushdown_complex_filter: serialize the superset-safe predicates into bind_data and
// LEAVE every expression in `filters` (best-effort) so DuckDB still applies them all.
// Shared with the table-function scan (fabricator_schema_entry.cpp); declared in
// fabricator_table_entry.hpp.
void FabricatorComplexFilterPushdown(ClientContext &context, LogicalGet &get, FunctionData *bind_data_p,
                                   vector<unique_ptr<Expression>> &filters) {
	auto &bind_data = bind_data_p->Cast<fabricator::ArrowStreamBindData>();

	// Diagnostic (duckdb_logs, type 'Fabricator.Pushdown'): DuckDB may call this callback MORE THAN ONCE per
	// plan (e.g. once with the static predicates, again as dynamic/join filters materialize), and we
	// clear+rebuild each time — so this logs the incoming expression list + what we serialized, to make the
	// call pattern (count, static vs later, replace-vs-merge) observable. Gated by ShouldLog so it's free when
	// logging is off. See docs/multifile-delta.md §"Batch 2".
	auto log_result = [&](idx_t serialized) {
		auto &logger = Logger::Get(context);
		if (!logger.ShouldLog("Fabricator.Pushdown", LogLevel::LOG_INFO)) {
			return;
		}
		string exprs;
		for (auto &f : filters) {
			if (!exprs.empty()) {
				exprs += " ; ";
			}
			exprs += f->ToString();
		}
		logger.WriteLog("Fabricator.Pushdown", LogLevel::LOG_INFO,
		                StringUtil::Format("pushdown_complex_filter: %llu expr in [%s] -> %llu pushed; native_filter=[%s]",
		                                   (unsigned long long)filters.size(), exprs.c_str(),
		                                   (unsigned long long)serialized, bind_data.native_filter_sql.c_str()));
	};

	if (filters.empty()) {
		// A later optimizer round can re-invoke this callback with an EMPTY list — under exact mode
		// (filter_pushdown=true) the first round's predicates were ERASED into the TableFilterSet, so
		// they no longer appear here. KEEP the previous serialization: those predicates are still the
		// query's own (and still applied via the erased set / re-applied by DuckDB), so pruning with
		// them stays superset-correct — clearing would silently forfeit file/row-group pruning on every
		// exact-mode scan.
		log_result(0);
		return;
	}
	bind_data.filter_json.clear();
	bind_data.filter_constants.clear();
	bind_data.native_filter_sql.clear();
	FilterSerializer ser(get, bind_data.filter_constants, bind_data.string_order_pushable);
	vector<string> parts;
	vector<string> sql_parts;
	for (auto &f : filters) { // do NOT erase — DuckDB re-applies them
		string js, cs;
		if (ser.Serialize(*f, js, cs)) {
			parts.push_back(std::move(js));
			sql_parts.push_back(std::move(cs));
		}
	}
	if (parts.empty()) {
		bind_data.filter_constants.clear();
		log_result(0);
		return;
	}
	// The filters vector is an implicit AND (both the JSON tree and the native SQL WHERE). A part's SQL
	// twin may be EMPTY (struct-member predicates are JSON-only) — an AND may simply skip it (fewer
	// predicates applied = superset; DuckDB re-applies everything).
	if (parts.size() == 1) {
		bind_data.filter_json = parts[0];
		bind_data.native_filter_sql = sql_parts[0];
		log_result(1);
		return;
	}
	string json = "{\"op\":\"and\",\"children\":[";
	string sql;
	for (idx_t i = 0; i < parts.size(); i++) {
		if (i) {
			json += ',';
		}
		json += parts[i];
		if (!sql_parts[i].empty()) {
			if (!sql.empty()) {
				sql += " AND ";
			}
			sql += sql_parts[i];
		}
	}
	json += "]}";
	bind_data.filter_json = std::move(json);
	bind_data.native_filter_sql = std::move(sql);
	log_result(parts.size());
}

bool FabricatorSerializeExactFilter(LogicalGet &get, const vector<unique_ptr<Expression>> &filters, string &json,
                                    vector<Value> &constants, bool exact_strings, vector<string> *referenced, string *why) {
	json.clear();
	constants.clear();
	// exact_strings: the provider orders strings by bytes, so a string RANGE (BETWEEN) is exact as well.
	FilterSerializer ser(get, constants, /*string_order_pushable=*/exact_strings, /*strict=*/true, exact_strings,
	                     referenced);
	vector<string> parts;
	for (auto &f : filters) {
		string js, cs;
		if (!ser.Serialize(*f, js, cs)) {
			if (why) {
				*why = f->ToString() + " (" + ExpressionClassToString(f->GetExpressionClass()) + ")";
			}
			constants.clear();
			return false; // one conjunct that does not render exactly sends the whole DELETE to the rowid path
		}
		parts.push_back(std::move(js));
	}
	if (parts.empty()) {
		return true; // no predicate: an unconditional DELETE, rendered as no WHERE at all
	}
	if (parts.size() == 1) {
		json = std::move(parts[0]);
		return true;
	}
	json = "{\"op\":\"and\",\"children\":[";
	for (idx_t i = 0; i < parts.size(); i++) {
		if (i) {
			json += ',';
		}
		json += parts[i];
	}
	json += "]}";
	return true;
}

bool FabricatorSerializeExactValue(LogicalGet &get, const Expression &value, string &json, vector<Value> &constants,
                                   string *why) {
	// A second serializer over the SAME constants vector: its indices continue after the predicate's, so the
	// filter and every SET value share one value batch.
	FilterSerializer ser(get, constants, /*string_order_pushable=*/false, /*strict=*/true);
	json.clear();
	if (ser.SerializeValue(value, json)) {
		return true;
	}
	if (why) {
		*why = value.ToString() + " (" + ExpressionClassToString(value.GetExpressionClass()) + ")";
	}
	return false;
}

const FabricatorDmlCapabilities &FabricatorTableEntry::DmlCapabilities() {
	lock_guard<mutex> guard(dml_info_lock_);
	if (!dml_caps_fetched_) {
		dml_caps_ = FetchDmlCapabilities(table_handle_);
		dml_caps_fetched_ = true;
	}
	return dml_caps_;
}

FabricatorTableEntry::FabricatorTableEntry(Catalog &catalog, SchemaCatalogEntry &schema, CreateTableInfo &info,
                                       FabricatorHandle table_handle, vector<idx_t> rowid_columns,
                                       LogicalType rowid_type, vector<string> virtual_rowid_columns,
                                       vector<std::pair<string, LogicalType>> provider_virtual_columns)
    : TableCatalogEntry(catalog, schema, info), columns_(std::move(info.columns)), table_handle_(table_handle),
      rowid_columns_(std::move(rowid_columns)), virtual_rowid_columns_(std::move(virtual_rowid_columns)),
      provider_virtual_columns_(std::move(provider_virtual_columns)), rowid_type_(std::move(rowid_type)) {
}

const ColumnList &FabricatorTableEntry::GetColumns() const {
	return columns_;
}

FabricatorTableEntry::~FabricatorTableEntry() {
	// Runs at catalog teardown for LIVE and RETIRED entries alike (the retire-don't-destroy graveyard keeps
	// evicted entries alive precisely so in-flight binds — whose factories capture table_handle_ by value —
	// stay valid). TableClose is noexcept + best-effort: it frees a managed GCHandle around a stateless
	// definition, so a bridge that is already gone loses nothing.
	fabricator::TableClose(table_handle_);
}

// NOTE on struct filters under exact mode (filter_pushdown=true): a `WHERE (s).a = 5` becomes an
// erased LegacyStructFilter in the TableFilterSet, which the scan MUST apply — RenderTableFilter
// (arrow_ingest.cpp) renders it as struct_extract SQL. DuckDB's `supports_pushdown_type` veto (pull
// struct filters back out of the scan) was tried and REJECTED: it requires `filter_prune`-maintained
// projection_ids, and DuckDB's veto path (plan_get.cpp) corrupts rowid DML plans whose projection_ids
// are empty (RemoveUnusedColumns early-outs on everything_referenced) and crashes on rowid entries
// (function-level virtual_columns.at) — upstream only pairs the veto with the DML-less arrow scan.

// Cardinality callback: hands the optimizer the table's approximate row count so
// join ordering has a real estimate. Unknown (-1) => no statistics reported.
//
// ⚠ THE ONE-ARG NodeStatistics IS LOAD-BEARING, NOT SHORTHAND. It sets
// has_max_cardinality = FALSE, so what we publish is an ESTIMATE and never a hard upper
// bound. That is the entire reason a stale or plain wrong row count cannot change an
// answer, and every other statistic here is withheld on the strength of it (see below).
// The two-arg form would claim `max_cardinality`, which IS consumed as a bound
// (read_file.cpp sets it from a file count; propagate_join multiplies maxima) — so a
// table whose real count exceeds ours would then be a wrong-answer bug. Never use it:
// our counts are read once and cached for the entry's lifetime, and on Delta they
// describe the COMMITTED snapshot while a scan may return that plus this transaction's
// buffered writes. Measured: a table created inside a transaction reports cardinality 0
// while count(*) correctly returns 5 — the worst estimate reachable, right answer.
static unique_ptr<NodeStatistics> FabricatorScanCardinality(ClientContext &context, const FunctionData *bind_data_p) {
	auto &bind_data = bind_data_p->Cast<fabricator::ArrowStreamBindData>();
	if (bind_data.row_count < 0) {
		return nullptr;
	}
	return make_uniq<NodeStatistics>(static_cast<idx_t>(bind_data.row_count));
}

// Per-column statistics callback: reports ONLY the distinct-value estimate (NDV) for the
// optimizer's selectivity — like the row count it feeds estimation alone (the join-order
// denominators in cardinality_estimator.cpp), never correctness.
//
// ⚠ min/max STAYS UNKNOWN (CreateUnknown), AND THE REASON THIS COMMENT USED TO GIVE WAS
// THE WRONG ONE — a decision settled 2026-08-17 after it was examined properly. It said
// "SQL Server's sampled, possibly-stale stats are not exact bounds on a live table", which
// is provider-specific and invites exactly the wrong inference: that a provider whose
// stats ARE exact bounds may report them. Delta's are — engineered-wood widens a truncated
// string max by incrementing it and OMITS the stat when it cannot, and our own
// DeltaFilePruner already SKIPS FILES on those bounds, which is correctness-bearing. So
// "the source is imprecise" does not hold, and is not why we withhold them. The real
// reasons are ours, and they apply to EVERY provider:
//
//   1. THE BOUNDS AND THE ROWS COME FROM DIFFERENT PLACES. EW's pruner is sound because
//      its stats and its rows are the same snapshot. This callback sits ABOVE our
//      read-your-own-writes overlay, so a bound read from the committed log does not
//      cover a transaction's buffered rows. Measured: committed x in [1,100], then
//      BEGIN; INSERT (1000); SELECT ... WHERE x > 500 correctly returns 1 row — a
//      reported [1,100] would make that FILTER_ALWAYS_FALSE and return 0.
//   2. STATS ARE LATCHED PER ENTRY FOR THE SESSION (stats_fetched_) and no DML evicts
//      them, so bounds outlive the write that invalidated them — needing no transaction
//      at all. Measured: after a COMMITTED autocommit INSERT VALUES (1000), the entry
//      still reports the old count. On SQL Server the writer can be another PROCESS, so
//      the window is unbounded and unobservable.
//   3. THE SHARPEST CONSUMER IS NOT FILTER PRUNING. CanUsePerfectHashAggregate
//      (plan_aggregate.cpp) requires NumericStats::HasMinMax and SIZES A HASH TABLE from
//      Max - Min, so bounds put every integer GROUP BY column on that path, where too
//      narrow is worse than a mis-decided filter. `CreateUnknown` is the `return false`
//      that keeps us out.
//
// Reporting them would therefore require stats invalidation on DML plus bounds that cover
// pending writes — provider-agnostic prerequisites, not a follow-on line. Withholding is
// always safe; the cost is only plan quality. Do not add min/max without revisiting all
// three. Full record: CLAUDE.md, the Delta row-count entry.
static unique_ptr<BaseStatistics> FabricatorScanStatistics(ClientContext &context, const FunctionData *bind_data_p,
                                                         column_t column_index) {
	auto &bind_data = bind_data_p->Cast<fabricator::ArrowStreamBindData>();
	if (column_index >= bind_data.column_ndv.size() || bind_data.column_ndv[column_index] <= 0 ||
	    column_index >= bind_data.return_types.size()) {
		return nullptr;
	}
	auto stats = BaseStatistics::CreateUnknown(bind_data.return_types[column_index]);
	stats.SetDistinctCount(static_cast<idx_t>(bind_data.column_ndv[column_index]));
	return make_uniq<BaseStatistics>(std::move(stats));
}

// The same, given the full column index: nothing for a pushed-down struct field (the NDV is the column's).
static unique_ptr<BaseStatistics> FabricatorScanStatisticsExtended(ClientContext &context,
                                                                 TableFunctionGetStatisticsInput &input) {
	if (!input.bind_data || !input.column_index.HasPrimaryIndex() || input.column_index.IsPushdownExtract()) {
		return nullptr;
	}
	return FabricatorScanStatistics(context, input.bind_data.get(), input.column_index.GetPrimaryIndex());
}

// ONE file's statistics, as DuckDB's aggregate rewrite reads them. Built once from the provider's doc and
// immutable; keyed by PHYSICAL column index, which is what a StorageIndex carries.
struct FabricatorPartitionRowGroup : public PartitionRowGroup {
	struct Column {
		unique_ptr<BaseStatistics> stats;
		bool exact = false;
	};
	std::unordered_map<idx_t, Column> columns;

	unique_ptr<BaseStatistics> GetColumnStatistics(const StorageIndex &storage_index) override {
		// A struct member's index (children) is not something the provider reports.
		if (storage_index.HasChildren()) {
			return nullptr;
		}
		auto it = columns.find(storage_index.GetPrimaryIndex());
		if (it == columns.end()) {
			return nullptr;
		}
		return it->second.stats->ToUnique();
	}
	bool MinMaxIsExact(const StorageIndex &storage_index) override {
		if (storage_index.HasChildren()) {
			return false;
		}
		auto it = columns.find(storage_index.GetPrimaryIndex());
		return it != columns.end() && it->second.exact;
	}
	bool HasPendingWrites() override {
		// The provider answers with NO statistics when the transaction has pending writes on the table, so a
		// row group that exists never has any.
		return false;
	}
};

// One column's statistics, or null when the text does not cast exactly to the column's type. Only the two
// statistics kinds DuckDB's rewrite reads are built: NUMERIC (numbers and temporals) and VARCHAR.
static unique_ptr<BaseStatistics> BuildPartitionColumnStats(const LogicalType &type,
                                                           const FabricatorPartitionColumn &column,
                                                           int64_t live_count) {
	auto stats = BaseStatistics::CreateEmpty(type);
	if (column.has_min_max) {
		if (type.id() == LogicalTypeId::VARCHAR) {
			// String bounds only as a CONSTANT: StringStats truncates a stored min/max, and FromConstant is the
			// one call that records the value whole and marks it exact.
			if (column.min != column.max) {
				return nullptr;
			}
			StringStats::FromConstant(stats, string_t(column.min));
		} else if (stats.GetStatsType() == StatisticsType::NUMERIC_STATS) {
			// STRICT: a value that does not convert exactly (12.345 into DECIMAL(10,2)) is no statistic at all.
			string error;
			auto min = Value(column.min).DefaultTryCastAs(type, &error, true);
			auto max = Value(column.max).DefaultTryCastAs(type, &error, true);
			if (!min.has_value() || !max.has_value()) {
				return nullptr;
			}
			NumericStats::SetMin(stats, *min);
			NumericStats::SetMax(stats, *max);
		} else {
			return nullptr;
		}
	}
	// Validity. A filter check reads it — `x > 5` is ALWAYS_TRUE only over a column with no NULLs — so an
	// unknown count must say "both".
	if (column.nulls < 0 || live_count < 0) {
		stats.SetHasNull();
		stats.SetHasNoNull();
	} else {
		if (column.nulls > 0) {
			stats.SetHasNull();
		}
		if (column.nulls < live_count) {
			stats.SetHasNoNull();
		}
	}
	return make_uniq<BaseStatistics>(std::move(stats));
}

// The kill switch for reusing a table entry's bind-time describe, and the reference oracle (off = describe on
// every bind, the behaviour before the cache).
static bool BindSchemaCacheEnabled(ClientContext &context) {
	Value enabled;
	return !(context.TryGetCurrentSetting("fabricator_bind_schema_cache", enabled) && !enabled.IsNull() &&
	         !enabled.GetValue<bool>());
}

// The kill switch, and the reference oracle the differential gate runs against.
static bool PartitionStatsEnabled(ClientContext &context) {
	Value enabled;
	return !(context.TryGetCurrentSetting("fabricator_partition_stats", enabled) && !enabled.IsNull() &&
	         !enabled.GetValue<bool>());
}

// Per-file COUNT/MIN/MAX from the provider's metadata (ABI v95), so an ungrouped COUNT(*)/MIN/MAX over the
// table is answered without a scan. The answer REPLACES the scan, so everything that could make it differ
// from what the scan would return is the PROVIDER's to refuse (pending writes, a different snapshot); this
// side only refuses what it cannot represent. Any failure means "no statistics", which runs the scan.
//
// ⚠ The three reasons FabricatorScanStatistics withholds min/max do not apply here, and that is why this
// may report them: (1) the provider answers for the snapshot the scan would read and gives nothing while
// the transaction has pending writes on the table; (2) it is asked per statement, never latched on the
// entry; (3) perfect-hash aggregation sizes itself from `statistics`, not from these.
static vector<PartitionStatistics> PartitionStatsFor(ClientContext &context, const FabricatorTableEntry &entry,
                                                     const string &at_unit, const string &at_value);

static vector<PartitionStatistics> FabricatorScanPartitionStats(ClientContext &context, GetPartitionStatsInput &input) {
	if (!input.bind_data || !PartitionStatsEnabled(context)) {
		return {};
	}
	auto &bind_data = input.bind_data->Cast<fabricator::ArrowStreamBindData>();
	if (!bind_data.table) {
		return {};
	}
	return PartitionStatsFor(context, bind_data.table->Cast<FabricatorTableEntry>(), bind_data.at_unit,
	                         bind_data.at_value);
}

// The FILE scan answers COUNT/MIN/MAX from the same provider statistics (parquet's own would count deleted rows).
static vector<PartitionStatistics> FabricatorFileScanPartitionStats(ClientContext &context,
                                                                    GetPartitionStatsInput &input) {
	if (!input.bind_data || !PartitionStatsEnabled(context)) {
		return {};
	}
	string at_unit, at_value;
	auto &table = fabricator::FileScanTable(*input.bind_data, at_unit, at_value);
	return PartitionStatsFor(context, table.Cast<FabricatorTableEntry>(), at_unit, at_value);
}

static vector<PartitionStatistics> PartitionStatsFor(ClientContext &context, const FabricatorTableEntry &entry,
                                                     const string &at_unit, const string &at_value) {
	vector<PartitionStatistics> result;
	vector<FabricatorPartitionFile> files;
	try {
		FabricatorSetActiveTxn(entry.ParentCatalog().Cast<FabricatorCatalog>().GetHandle(), context);
		files = FetchPartitionStats(entry.TableHandle(), at_unit, at_value);
	} catch (...) {
		return result;
	}
	auto &columns = entry.GetColumns();
	for (auto &file : files) {
		PartitionStatistics ps;
		ps.count = file.count < 0 ? 0 : static_cast<idx_t>(file.count);
		ps.count_type = file.count < 0 ? CountType::COUNT_APPROXIMATE : CountType::COUNT_EXACT;
		auto row_group = make_shared_ptr<FabricatorPartitionRowGroup>();
		for (auto &col : columns.Physical()) {
			auto it = file.columns.find(col.Name().GetIdentifierName());
			if (it == file.columns.end()) {
				continue;
			}
			auto stats = BuildPartitionColumnStats(col.Type(), it->second, file.count);
			if (!stats) {
				continue;
			}
			FabricatorPartitionRowGroup::Column column;
			column.stats = std::move(stats);
			column.exact = it->second.exact && it->second.has_min_max;
			row_group->columns[col.StorageOid()] = std::move(column);
		}
		ps.partition_row_group = std::move(row_group);
		result.push_back(std::move(ps));
	}
	return result;
}

// Function-level rowid hook for DuckDB's late-materialization rewrite (distinct from the entry-level
// GetRowIdColumns, which serves DML planning): declares that this scan's row identity is the standard
// rowid virtual column. Only installed (with function.late_materialization) for scans whose rowid the
// provider can filter FAST — see BuildScanFunction.
static vector<column_t> FabricatorScanRowIdColumns(ClientContext &context, optional_ptr<FunctionData> bind_data_p) {
	vector<column_t> result;
	result.emplace_back(COLUMN_IDENTIFIER_ROW_ID);
	return result;
}

// Plan serialization for the catalog scan. REQUIRED FOR CORRECTNESS, not for persistence: DuckDB's
// common-subplan optimizer (1.5.4+) deduplicates subplans by SERIALIZING each operator and hashing the
// bytes, and `FunctionSerializer::Serialize` writes only the function name/arguments unless BOTH
// callbacks are set — it does not throw, so a callback-less scan silently participates in dedup with a
// signature that contains no table identity. `LogicalGet::Serialize` does write returned_types/names/
// filters, and the optimizer canonicalizes table_index to 0 before hashing, so two scans of DIFFERENT
// tables that happen to share a schema hashed IDENTICALLY: one was materialized as a CTE and both
// consumers read the first table's rows. Silently wrong results, no error. `Equals` on the bind data was
// always correct and never consulted — the optimizer compares bytes.
//
// So everything that makes two scans of ours semantically different has to appear here: the table
// identity AND the pushed spec (a superset-safe WHERE, TOP n, ORDER BY, the time-travel AT clause),
// since two scans of the same table with different pushdown must not collapse either. Scans that ARE
// identical still dedup, which for a remote provider is a real win — one round trip, two consumers.
static void FabricatorScanSerialize(Serializer &serializer, const optional_ptr<FunctionData> bind_data_p,
                                    const BoundTableFunction &function) { // 2.0: BoundTableFunction
	auto &bind_data = bind_data_p->Cast<fabricator::ArrowStreamBindData>();
	if (!bind_data.table) {
		// Only the catalog scan installs these callbacks, and it always has a backing entry. A raw
		// table function reaching here would serialize to a table-less signature, which is the very
		// collision this exists to prevent — so refuse instead. The optimizer catches the throw and
		// leaves the operator out of dedup, which is the safe outcome.
		throw SerializationException("fabricator_scan: cannot serialize a scan with no catalog table");
	}
	serializer.WriteProperty(100, "catalog", bind_data.table->schema.catalog.GetName());
	serializer.WriteProperty(101, "schema", bind_data.table->schema.name);
	serializer.WriteProperty(102, "table", bind_data.table->name);
	// The pushed spec. `filter_json` references its constants by index, so both halves are needed for
	// two differently-filtered scans of one table to differ.
	serializer.WriteProperty(103, "filter_json", bind_data.filter_json);
	serializer.WriteProperty(104, "filter_constants", bind_data.filter_constants);
	serializer.WriteProperty(105, "native_filter_sql", bind_data.native_filter_sql);
	serializer.WriteProperty(106, "top_n", bind_data.top_n);
	serializer.WriteProperty(107, "order_by_json", bind_data.order_by_json);
	serializer.WriteProperty(108, "at_unit", bind_data.at_unit);
	serializer.WriteProperty(109, "at_value", bind_data.at_value);
}

// Rebuilds through the LIVE catalog entry rather than from serialized copies, so the schema, rowid
// metadata and the stream factory (which captures the provider handle) all come from the catalog as
// they would on a fresh bind — the same reason DuckDB's own TableScanDeserialize re-looks-up the entry.
// Only the pushed spec is restored from the payload.
//
// REACHED BY EVERY PLAN COPY, which DuckDB makes by serializing and deserializing
// (`LogicalOperator::Copy`) — e.g. when it INLINES a CTE that is referenced twice. `LogicalGet::Deserialize`
// first resolves the function BY NAME against TABLE_FUNCTION_ENTRY, and the catalog scan is not a
// catalog function (GetScanFunction hands it out) — so until the zero-argument `fabricator_scan()` stub
// was registered (CatalogScanStub) that lookup failed with "Failed to find function fabricator_scan()" and
// such a CTE could not be planned at all. The stub carries these callbacks; this one replaces it with the
// real scan of the named table.
//
// The AT clause is restored BEFORE the rebuild, because the rebuild describes the table and must describe
// the requested version, not latest (the serialized returned_types are of that version).
static unique_ptr<FunctionData> FabricatorScanDeserialize(Deserializer &deserializer,
                                                          BoundTableFunction &function) { // 2.0: BoundTableFunction
	auto catalog = deserializer.ReadProperty<string>(100, "catalog");
	auto schema = deserializer.ReadProperty<string>(101, "schema");
	auto table = deserializer.ReadProperty<string>(102, "table");
	// the payload is read in field order, so the spec is read before the rebuild and applied after it
	auto filter_json = deserializer.ReadProperty<string>(103, "filter_json");
	auto filter_constants = deserializer.ReadProperty<vector<Value>>(104, "filter_constants");
	auto native_filter_sql = deserializer.ReadProperty<string>(105, "native_filter_sql");
	auto top_n = deserializer.ReadProperty<decltype(fabricator::ArrowStreamBindData::top_n)>(106, "top_n");
	auto order_by_json = deserializer.ReadProperty<string>(107, "order_by_json");
	auto at_unit = deserializer.ReadProperty<string>(108, "at_unit");
	auto at_value = deserializer.ReadProperty<string>(109, "at_value");

	auto &context = deserializer.Get<ClientContext &>();
	auto &catalog_entry = Catalog::GetEntry<TableCatalogEntry>(context, Identifier(catalog), Identifier(schema),
	                                                           Identifier(table));
	if (catalog_entry.type != CatalogType::TABLE_ENTRY) {
		throw SerializationException("fabricator_scan: cannot find table for %s.%s", schema, table);
	}
	auto *fabricator_entry = dynamic_cast<FabricatorTableEntry *>(&catalog_entry);
	if (!fabricator_entry) {
		// Guard the cast: the name resolved to a table in some OTHER catalog type.
		throw SerializationException("fabricator_scan: %s.%s is not a fabricator table", schema, table);
	}

	unique_ptr<FunctionData> bind_data;
	// 2.0: deserialize is handed a BoundTableFunction (the stub); our scan hands back the DEFINITION.
	function = BoundTableFunction(fabricator_entry->RebuildScanFunction(context, bind_data, at_unit, at_value));
	auto &data = bind_data->Cast<fabricator::ArrowStreamBindData>();
	data.filter_json = std::move(filter_json);
	data.filter_constants = std::move(filter_constants);
	data.native_filter_sql = std::move(native_filter_sql);
	data.top_n = top_n;
	data.order_by_json = std::move(order_by_json);
	return bind_data;
}

static unique_ptr<FunctionData> FabricatorScanStubBind(ClientContext &, TableFunctionBindInput &,
                                                       vector<LogicalType> &, vector<Identifier> &) {
	throw BinderException("fabricator_scan() is internal: it names the scan of an attached fabricator table and "
	                      "cannot be called directly; use fabricator_scan('<source>') for a named source");
}

// The FILE SCAN's copy (fabricator_file_scan.cpp): a plan copy serializes the table and the AT clause and rebuilds
// through the live entry, like FabricatorScanSerialize — with the file scan on, the rebuild is a file scan again.
// Filters and the projection live on the LogicalGet, not in this payload.
static void FabricatorFileScanSerialize(Serializer &serializer, const optional_ptr<FunctionData> bind_data,
                                        const BoundTableFunction &) {
	string at_unit, at_value;
	auto &table = fabricator::FileScanTable(*bind_data, at_unit, at_value);
	serializer.WriteProperty(100, "catalog", table.schema.catalog.GetName());
	serializer.WriteProperty(101, "schema", table.schema.name);
	serializer.WriteProperty(102, "table", table.name);
	serializer.WriteProperty(103, "at_unit", at_unit);
	serializer.WriteProperty(104, "at_value", at_value);
}

static unique_ptr<FunctionData> FabricatorFileScanDeserialize(Deserializer &deserializer,
                                                              BoundTableFunction &function) {
	auto catalog = deserializer.ReadProperty<string>(100, "catalog");
	auto schema = deserializer.ReadProperty<string>(101, "schema");
	auto table = deserializer.ReadProperty<string>(102, "table");
	auto at_unit = deserializer.ReadProperty<string>(103, "at_unit");
	auto at_value = deserializer.ReadProperty<string>(104, "at_value");
	auto &context = deserializer.Get<ClientContext &>();
	auto &entry = Catalog::GetEntry<TableCatalogEntry>(context, Identifier(catalog), Identifier(schema),
	                                                   Identifier(table));
	auto *fabricator_entry = dynamic_cast<FabricatorTableEntry *>(&entry);
	if (!fabricator_entry) {
		throw SerializationException("fabricator_file_scan: %s.%s is not a fabricator table", schema, table);
	}
	unique_ptr<FunctionData> bind_data;
	function = BoundTableFunction(fabricator_entry->RebuildScanFunction(context, bind_data, at_unit, at_value));
	if (function.GetName() != "fabricator_file_scan") {
		// the rebuild declined the file scan (switched off, or the provider declines now): the copy would not
		// produce the columns and filters the copied LogicalGet expects
		throw SerializationException("fabricator_file_scan: the copy of %s.%s is no longer a file scan", schema,
		                             table);
	}
	return bind_data;
}

static unique_ptr<FunctionData> FabricatorFileScanStubBind(ClientContext &, TableFunctionBindInput &,
                                                           vector<LogicalType> &, vector<Identifier> &) {
	throw BinderException("fabricator_file_scan() is internal: it names the file scan of an attached fabricator table");
}

TableFunction FabricatorTableEntry::FileScanStub() {
	// the file scan is a copy of parquet_scan(VARCHAR), and a serialized one is looked up by that signature
	TableFunction stub("fabricator_file_scan", {LogicalType::VARCHAR}, nullptr, FabricatorFileScanStubBind);
	stub.serialize = FabricatorFileScanSerialize;
	stub.deserialize = FabricatorFileScanDeserialize;
	return stub;
}

TableFunction FabricatorTableEntry::CatalogScanStub() {
	// Same name, no arguments, and the catalog scan's callbacks: exactly what a serialized catalog scan
	// is looked up by. Only `deserialize` is ever used from it — it replaces the stub with the real scan.
	TableFunction stub("fabricator_scan", {}, fabricator::ArrowStreamScan, FabricatorScanStubBind,
	                   fabricator::ArrowStreamInitGlobal, fabricator::ArrowStreamInitLocal);
	stub.serialize = FabricatorScanSerialize;
	stub.deserialize = FabricatorScanDeserialize;
	return stub;
}

TableFunction FabricatorTableEntry::GetScanFunction(ClientContext &context, unique_ptr<FunctionData> &bind_data) {
	return BuildScanFunction(context, bind_data, string(), string());
}

// Time-travel overload: DuckDB binds `FROM t AT (...)` and hands us the bound clause via the lookup info.
TableFunction FabricatorTableEntry::GetScanFunction(ClientContext &context, unique_ptr<FunctionData> &bind_data,
                                                  const EntryLookupInfo &lookup_info) {
	auto at_clause = lookup_info.GetAtClause();
	if (!at_clause) {
		return BuildScanFunction(context, bind_data, string(), string());
	}
	return BuildScanFunction(context, bind_data, at_clause->Unit().GetIdentifierName(),
	                         at_clause->GetValue().ToString());
}

TableFunction FabricatorTableEntry::RebuildScanFunction(ClientContext &context, unique_ptr<FunctionData> &bind_data,
                                                        const string &at_unit, const string &at_value) {
	return BuildScanFunction(context, bind_data, at_unit, at_value);
}

TableFunction FabricatorTableEntry::BuildScanFunction(ClientContext &context, unique_ptr<FunctionData> &bind_data,
                                                    const string &at_unit, const string &at_value) {
	// The FILE SCAN (ABI v101): where the provider can list the data files, DuckDB's own parquet reader reads them
	// and no row crosses the bridge (src/fabricator/fabricator_file_scan.cpp). The plan reads the transaction's
	// pinned snapshot, hence the ambients first. A provider that declines gets the ordinary scan below.
	// ⚠ Asked only where a plan can come back: the crossing binds the table in the transaction, which an explicit
	// transaction's later reads depend on (verify_delta_partition_stats:288), and in an explicit transaction the plan
	// would read the whole table where the scan records its pushed predicate (verify_delta_catalog_transactions:517).
	if (fabricator::FileScanEnabled(context) && catalog.Cast<FabricatorCatalog>().FileScan() &&
	    context.transaction.IsAutoCommit()) {
		FabricatorSetActiveTxn(catalog.Cast<FabricatorCatalog>().GetHandle(), context);
		TableFunction file_scan;
		if (fabricator::TryBuildFileScan(context, *this, table_handle_, at_unit, at_value, bind_data, file_scan)) {
			file_scan.serialize = FabricatorFileScanSerialize;
			file_scan.deserialize = FabricatorFileScanDeserialize;
			file_scan.get_partition_stats = FabricatorFileScanPartitionStats;
			return file_scan;
		}
	}
	auto data = make_uniq<fabricator::ArrowStreamBindData>();
	auto table_handle = table_handle_;
	// The managed side builds the provider SELECT for the whole table.
	string schema_name = schema.name.GetIdentifierName();
	string table_name = name.GetIdentifierName();

	// Optimizer statistics — row count + per-column NDV in ONE lazy table_stats crossing (fetched once,
	// cached on the entry). Best-effort: a stats failure (e.g. missing VIEW DATABASE STATE) must not break
	// the scan; it just leaves the estimates unknown.
	//
	// ⚠ THE AMBIENTS ARE ESTABLISHED FIRST, AND THAT IS CORRECTNESS RATHER THAN CONVENTION-FOLLOWING.
	// This crossing was answerable from provider state alone until the Delta row count started summing the
	// LOG: SQL Server reads its stats DMVs over the transaction's CONNECTION, and the Delta provider simply
	// reported nothing. Answering it now OPENS THE TABLE, which reaches the host FileSystem through the
	// OPENER — and with none set the managed side falls back to whatever `ClientContext *` it last saw,
	// which is a DANGLING POINTER once that connection is gone. MEASURED: `verify_delta_catalog_transactions`
	// on the codec engine crashed 5 runs in 6 with `0xC0000005` inside `HostFs.Glob`, and 0 in 6 with the
	// row count reverted to reporting nothing — which is what identifies the IO, not the statistic, as the
	// requirement. It is exactly the hazard `DuckDbTableFileSystem` records against its own cached-opener
	// fallback ("safe because no object outlives its call today; load-bearing the moment something is
	// cached"), and the same one that made RollbackTransaction set an opener once rollback began doing IO.
	//
	// The PAIR (FabricatorSetActiveTxn sets both) rather than the opener alone: the crash only proves the
	// opener is needed, but `table_stats` is a CONNECTION-using call on SQL Server, so leaving the txn
	// ambient at whatever a previous statement left is the same latent class — a stats fetch routed onto
	// another transaction's connection. Both spellings measure clean here (statistics 27, the codec
	// transactions leg 6/6); this one closes both holes rather than the one that happened to crash.
	if (!stats_fetched_) {
		stats_fetched_ = true;
		try {
			FabricatorSetActiveTxn(catalog.Cast<FabricatorCatalog>().GetHandle(), context);
			auto stats = FetchTableStats(table_handle_);
			row_count_ = stats.row_count;
			column_ndv_ = std::move(stats.column_ndv);
		} catch (...) {
			row_count_ = -1;
			column_ndv_.clear();
		}
	}
	data->row_count = row_count_;

	data->factory = [table_handle](const fabricator::ArrowScanRequest &req, ArrowArrayStream &out) {
		fabricator::TableScan(table_handle, req.spec_json, req.filter_values, out);
	};
	// Time travel: record `FROM t AT (...)` (a bind-time constant) so the scan spec carries it to the
	// provider (SQL Server: FOR SYSTEM_TIME AS OF for "timestamp"; "version" is rejected managed-side).
	data->at_unit = at_unit;
	data->at_value = at_value;

	// ⚠ THE BLOCK ABOVE MUST STAY ABOVE the schema_factory below, which bakes the AT clause into the probe
	// spec. It used to sit ~20 lines further down, so the probe was built while at_unit was still empty and
	// a time-travel reference was described at LATEST. See docs/known-limitations.md §1.x.

	// Describe the table WITHOUT reading it: the same scan call, asked for schema only. Without this the
	// bind below ran the scan factory with an empty request — an unfiltered `SELECT *` the server begins
	// executing before we cancel it — purely to learn column types.
	//
	// ⚠ IT MUST STAY ON THE SCAN PATH, and routing it to the COLUMNS metadata stream instead was MEASURED
	// WRONG: on a `native_read` Delta catalog that stream answers from the CODEC route, so the describe
	// seeded a codec snapshot pin while the data seeded a native one — two independent pins that a
	// concurrent commit can separate, i.e. the schema and the rows read at different versions. Caught by
	// verify_delta_autocommit_pin, whose whole subject is that one statement gets ONE cut. Asking the scan
	// keeps provider routing, native-vs-codec selection and pin seeding identical to a real scan; the only
	// thing that changes is that no rows are produced.
	//
	// ⚠ AND IT MUST DESCRIBE THE REQUESTED VERSION, not latest — the AT clause rides the probe spec.
	// The catalog ENTRY this scan belongs to was built from the SAME describe (see
	// FabricatorSchemaEntry::GetOrCreateEntry), so `SELECT *`'s column list and this scan's return
	// schema come from one source and cannot disagree.
	string probe_spec = fabricator::BuildSchemaOnlySpec(data->at_unit, data->at_value);
	data->schema_factory = [table_handle, probe_spec](ArrowArrayStream &out) {
		fabricator::TableScan(table_handle, probe_spec.c_str(), nullptr, out);
	};
	data->push_projection = true; // push the projected column list (and later, filters) to SQL
	// String-keyed ORDER BY may be pushed only under a binary database collation (byte-order sort ==
	// DuckDB); the optimizer's TopN pushdown reads this. Detected once at LoadCatalog. Its sibling says
	// whether this provider can RENDER a key's NULL placement instead of owning a fixed convention — both
	// are read by the same TopN pushdown, so they are set together.
	auto &parent_catalog = ParentCatalog().Cast<FabricatorCatalog>();
	data->string_order_pushable = parent_catalog.StringOrderPushable();
	data->reapply_filters = parent_catalog.SupersetFilterPushdown();
	data->join_filter_lookup = parent_catalog.JoinFilterLookup();
	data->null_order_expressible = parent_catalog.NullOrderExpressible();

	// Build the Arrow column converters + verify the result schema.
	vector<LogicalType> return_types;
	vector<string> names;
	// The describe is one provider round trip per table reference per statement. Where the provider declares
	// it side-effect-free, the entry's FIRST describe serves every later bind (see bind_schema_cached_). It is
	// never skipped elsewhere: on a Delta native_read catalog the describe seeds the statement's snapshot pin.
	// ⚠ Never for a time-travel reference: its describe is AS OF the requested instant, and one entry serves
	// both kinds of reference, so a cached latest schema must not answer an AT bind (or the reverse).
	const bool reuse_describe =
	    parent_catalog.BindSchemaCacheable() && at_unit.empty() && BindSchemaCacheEnabled(context);
	bool reused = false;
	if (reuse_describe) {
		lock_guard<mutex> guard(bind_schema_lock_);
		if (bind_schema_cached_) {
			return_types = bind_schema_types_;
			names = bind_schema_names_;
			data->return_types = bind_schema_types_;
			data->names = bind_schema_names_;
			data->column_nullable = bind_schema_nullable_;
			reused = true;
		}
	}
	if (!reused) {
		// PopulateReturnSchema reports column names as Identifiers (its callers are mostly 2.0 binds); this is
		// an internal path that works in strings, so convert once here.
		vector<Identifier> schema_names;
		fabricator::PopulateReturnSchema(context, *data, return_types, schema_names);
		for (auto &n : schema_names) {
			names.push_back(n.GetIdentifierName());
		}
		if (reuse_describe) {
			lock_guard<mutex> guard(bind_schema_lock_);
			if (!bind_schema_cached_) {
				bind_schema_types_ = data->return_types;
				bind_schema_names_ = data->names;
				bind_schema_nullable_ = data->column_nullable;
				bind_schema_cached_ = true;
			}
		}
		// The binder resolved the query's columns against THIS entry; the scan maps them by name onto what the
		// describe returned. A column of the entry the describe no longer has was renamed or dropped outside this
		// catalog after the entry was built, and mapped anyway it would read another column's values (the scan
		// fell back to the first column) or NULL. The failed statement's rollback drops the catalog's entries, so
		// the next one binds against the new schema. Not for a time-travel reference: it describes another version.
		if (at_unit.empty()) {
			for (auto &column : GetColumns().Logical()) {
				auto &name = column.Name().GetIdentifierName();
				bool found = false;
				for (auto &n : names) {
					if (StringUtil::CIEquals(n, name)) {
						found = true;
						break;
					}
				}
				if (!found) {
					throw IOException("Fabricator: column '%s' of '%s' no longer exists on the provider — the table "
					                  "was changed outside this session. The next statement sees the new schema; to "
					                  "refresh explicitly, run SELECT fabricator_refresh_cache('%s').",
					                  name, this->name.GetIdentifierName(),
					                  ParentCatalog().GetName().GetIdentifierName());
				}
			}
		}
	}

	// Align the cached NDV map to the column order (parallel to names; -1 = unknown).
	data->column_ndv.assign(data->names.size(), -1);
	for (idx_t i = 0; i < data->names.size(); i++) {
		auto it = column_ndv_.find(data->names[i]);
		if (it != column_ndv_.end()) {
			data->column_ndv[i] = it->second;
		}
	}

	// Propagate rowid info so the scan can synthesize the rowid column.
	data->rowid_source_columns = rowid_columns_;
	data->virtual_rowid_columns = virtual_rowid_columns_; // Delta `_metadata.row_id` (not a user column)
	data->provider_virtual_columns = provider_virtual_columns_; // stable __delta_row_id / _commit_version
	data->rowid_type = rowid_type_;
	data->table = this; // lets LogicalGet::GetTable() resolve (UPDATE/DELETE)

	bind_data = std::move(data);

	TableFunction function("fabricator_scan", {}, fabricator::ArrowStreamScan, nullptr, fabricator::ArrowStreamInitGlobal,
	                       fabricator::ArrowStreamInitLocal);
	// Both are required, and both must be set for EITHER to be used (FunctionSerializer keys off
	// HasSerializationCallbacks()). Without them the common-subplan optimizer conflates two scans of
	// different same-shaped tables — see FabricatorScanSerialize for the full mechanism.
	// Declares batch-index support, which is what routes an order-preserving plan to the PARALLEL
	// PhysicalBufferedBatchCollector instead of the single-threaded PhysicalBufferedCollector.
	// See ArrowStreamGetPartitionData + docs/scan-concurrency.md.
	function.get_partition_data = fabricator::ArrowStreamGetPartitionData;
	function.serialize = FabricatorScanSerialize;
	function.deserialize = FabricatorScanDeserialize;
	function.projection_pushdown = true;
	// Best-effort filter pushdown: the callback serializes superset-safe predicates
	// and leaves them in place, so DuckDB still applies every filter (correctness).
	function.pushdown_complex_filter = FabricatorComplexFilterPushdown;
	// filter_pushdown is normally FALSE — DuckDB's TableFilterSet path REMOVES the pushed filters from the
	// plan (trusts the scan to apply them), which is unsafe for our best-effort/superset providers. Enable it
	// ONLY when the provider applies pushed filters EXACTLY (the Delta native_read catalog: every scan reads
	// via read_parquet on the host DuckDB, 1:1). That also makes DuckDB deliver runtime dynamic (join) filters
	// to the scan (arrow_ingest renders the live TableFilterSet into the native WHERE). SQL Server / DAX /
	// non-native Delta keep it false (unchanged). See docs/multifile-delta.md §"Batch 2 slice 2".
	if (ParentCatalog().Cast<FabricatorCatalog>().ExactFilterPushdown()) {
		function.filter_pushdown = true;
		// Late materialization (ORDER BY ... LIMIT n → TopN on a narrow scan + SEMI-join back on rowid):
		// profitable ONLY here — the join's dynamic rowid filter decodes in the native reader to exact
		// (fileOrdinal → file selection, position → file_row_number row-group skip), so the fetch side is
		// O(matched files), not a second full scan. Requires the single virtual BIGINT rowid (Delta
		// `_metadata.row_id`); SQL Server / DAX stay off (their TopN pushdown is superior, and a join-back
		// would re-scan the server). NOTE: the rewrite clones the bind data (ArrowStreamBindData::Copy).
		if (HasVirtualRowId() && rowid_type_.id() == LogicalTypeId::BIGINT) {
			function.late_materialization = true;
			function.get_row_id_columns = FabricatorScanRowIdColumns;
		}
	} else if (ParentCatalog().Cast<FabricatorCatalog>().SupersetFilterPushdown()) {
		// The provider (SQL Server) renders the pushed filters as a SUPERSET — its collation, its padding — so the
		// scan RE-APPLIES every table filter to the rows it returns (ArrowStreamScan), exactly as DuckDB would above
		// it. That is what makes filter_pushdown=true safe here, and filter_pushdown is what brings a hash join's
		// runtime filter (the build side's keys, its min/max) into this scan's WHERE: a small local table joined
		// with a large remote one reads the matching rows instead of all of them
		// (docs/duckdb-2.0-remote-execution.md §5).
		function.filter_pushdown = true;
	}
	function.cardinality = FabricatorScanCardinality;
	// statistics through the EXTENDED callback: DuckDB turns pushdown extract off for a scan with the plain one
	function.statistics_extended = FabricatorScanStatisticsExtended;
	function.supports_pushdown_extract = fabricator::ArrowStreamSupportsPushdownExtract;
	function.get_partition_stats = FabricatorScanPartitionStats;
	function.get_bind_info = fabricator::ArrowStreamGetBindInfo;
	function.get_table_entry = fabricator::ArrowStreamGetTableEntry; // 2.0: or the binder sees no base table
	return function;
}

unique_ptr<BaseStatistics> FabricatorTableEntry::GetStatistics(ClientContext &context, column_t column_id) {
	return nullptr;
}

TableStorageInfo FabricatorTableEntry::GetStorageInfo(ClientContext &context) {
	return TableStorageInfo();
}

//! Decides which EXTRA columns an UPDATE has to project beyond the ones it assigns.
//!
//! This is `TableCatalogEntry::BindUpdateConstraints` MINUS ONE BRANCH. Everything else is reproduced
//! verbatim, deliberately: each remaining rule is either still live for us or costs nothing, and a
//! re-derived version would drift from upstream silently.
//!
//! ⚠⚠ THE BRANCH THAT IS GONE, AND WHY. The base ends with:
//!
//!     // we also convert any updates on LIST columns into delete + insert
//!     for (auto &col_index : update.columns) {
//!         if (!GetColumns().GetColumn(col_index).Type().SupportsRegularUpdate()) {
//!             update.update_is_del_and_insert = true; break;
//!         }
//!     }
//!
//! and `update_is_del_and_insert` then projects EVERY PHYSICAL COLUMN. `SupportsRegularUpdate()` is false
//! for LIST / ARRAY / MAP / UNION / VARIANT / GEOMETRY, and for a STRUCT containing any of those
//! (`duckdb/src/common/types.cpp`). The reason is DuckDB's own row-group storage — a LIST cannot be patched
//! in place, so the row is rewritten — and it says NOTHING about a table we update by COLUMN NAME over a
//! wire protocol.
//!
//! MEASURED before the override, on a 5-column Delta table whose `tags` is `VARCHAR[]`:
//!
//!     UPDATE t SET label = 'X'      ->  PROJECTION: 'X', rowid                     (1 set column)
//!     UPDATE t SET tags  = ['q']    ->  PROJECTION: ['q'], #1, #2, #3, #4, rowid   (the whole row)
//!
//! ⚠ AND NOTHING ON THE WIRE SAYS WHICH HAPPENED. `execute_update` carries a set-column COUNT and their
//! names; it does not carry "DuckDB expanded this". So a provider that diffs the incoming row to decide
//! what actually changed — which is what a provider with a writable wide metadata table must do — cannot
//! tell a user-written 17-column SET from an expanded one-column SET. That is the defect this removes;
//! reported from `fabricator-grist`, where a single non-writable column anywhere in the expanded row turns
//! a supported statement into a refusal.
//!
//! ⚠ THERE IS NO FLAG TO SET INSTEAD. `LogicalType::SupportsRegularUpdate()` is a plain switch on the type
//! id — not virtual, and it never sees a catalog — so the first thing one reaches for (declare "my nested
//! types update fine") does not exist. This virtual is the only hook.
//!
//! WHAT IS KEPT, and why each one rather than "a fabricator table cannot hit it":
//!
//!   · CHECK constraints. A fabricator table carries none today (`GetOrCreateEntry` builds its
//!     `CreateTableInfo` from columns alone, and a CHECK is refused at CREATE), so the loop is a no-op over
//!     an empty vector. Kept because it costs nothing and because the day a table DOES carry one, dropping
//!     this would silently stop projecting the columns the constraint needs to be checked against.
//!   · `return_chunk`. `FabricatorCatalog::PlanUpdate` refuses `UPDATE ... RETURNING` outright — but at
//!     PHYSICAL PLANNING, i.e. after this runs, so the branch is still reachable during bind. ⚠ Kept
//!     deliberately rather than deleted as unreachable: an override that quietly stopped projecting the row
//!     would turn today's clean refusal into a WRONG ANSWER the day RETURNING lands.
//!   · Index columns. `FabricatorTableEntry::GetStorageInfo` returns a default-constructed
//!     `TableStorageInfo`, so `index_info` is empty and this loop cannot fire — there are no LOCAL indexes
//!     on a remote-backed table. Kept for the same reason as the CHECK loop: it is the base's rule, it is
//!     free, and it starts working on its own if we ever report indexes.
//!
//! ⚠ `update_is_del_and_insert` IS STILL SET when the index loop fires, and must be. Nothing in this repo
//! READS it (`grep -rn update_is_del_and_insert src/` is empty), so leaving it false changes no fabricator
//! behaviour on its own — but `LogicalUpdate::RewriteInPlaceUpdates` sets it during plan DESERIALIZATION
//! for a type that no longer supports in-place updates, so an execution path must not assume it is false.
//!
//! ⚠⚠ BEFORE CHANGING THIS, RE-VERIFY RATHER THAN TRUST THE PARAGRAPHS ABOVE — every one of them is a fact
//! about code that lives elsewhere: that `GetStorageInfo` still reports no indexes, that a fabricator table
//! still cannot carry a CHECK, and that `PlanUpdate` still refuses RETURNING. And re-read
//! `FabricatorModifyTarget::set_child_indices`, which is documented NOT positional: changing how many
//! columns get bound is exactly the kind of change that invalidates that.
void FabricatorTableEntry::BindUpdateConstraints(Binder &binder, LogicalGet &get, LogicalProjection &proj,
                                                 LogicalUpdate &update, ClientContext &context) {
	// CHECK constraints: a constraint over several columns needs all of them projected, even the ones the
	// statement does not assign, so the check can be evaluated (`CHECK(i + j < 10)` updating only `i`).
	auto bound_constraints = binder.BindConstraints(GetConstraints(), name, GetColumns());
	for (auto &constraint : bound_constraints) {
		if (constraint->type == ConstraintType::CHECK) {
			auto &check = constraint->Cast<BoundCheckConstraint>();
			LogicalUpdate::BindExtraColumns(*this, get, proj, update, check.bound_columns);
		}
	}
	// RETURNING: the caller may ask for any column of the updated row, so the whole row must be available.
	if (update.return_chunk) {
		physical_index_set_t all_columns;
		for (auto &column : GetColumns().Physical()) {
			all_columns.insert(column.Physical());
		}
		LogicalUpdate::BindExtraColumns(*this, get, proj, update, all_columns);
	}
	// An update touching an indexed column becomes delete+insert, which needs every column.
	update.update_is_del_and_insert = false;
	TableStorageInfo table_storage_info = GetStorageInfo(context);
	for (auto index : table_storage_info.index_info) {
		for (auto &column : update.columns) {
			if (index.column_set.find(column.index) != index.column_set.end()) {
				update.update_is_del_and_insert = true;
				break;
			}
		}
	}

	// ⚠⚠ THE BASE'S LIST/ARRAY/MAP/UNION/VARIANT/GEOMETRY LOOP IS DELIBERATELY ABSENT HERE. See the remark
	// above: it exists for DuckDB's row-group storage and has no meaning for a remote table updated by
	// column name. Re-adding it makes a one-column UPDATE arrive at the provider as the whole row again.

	if (update.update_is_del_and_insert) {
		physical_index_set_t all_columns;
		for (auto &column : GetColumns().Physical()) {
			all_columns.insert(column.Physical());
		}
		LogicalUpdate::BindExtraColumns(*this, get, proj, update, all_columns);
	}
}

virtual_column_map_t FabricatorTableEntry::GetVirtualColumns() const {
	virtual_column_map_t result;
	if (HasRowId()) {
		// Expose a rowid backed by the PK / unique-index columns (SQL Server) or a virtual
		// provider column (Delta `_metadata.row_id`).
		result.insert(make_pair(COLUMN_IDENTIFIER_ROW_ID, TableColumn("rowid", rowid_type_)));
	}
	// Provider-declared virtual columns (queryable by name, excluded from SELECT *) — e.g. the Delta
	// catalog's stable __delta_row_id / __delta_row_commit_version. A REAL column with the same name
	// shadows the virtual one (TableBinding only maps a virtual name that isn't already taken).
	for (idx_t i = 0; i < provider_virtual_columns_.size(); i++) {
		result.insert(make_pair(fabricator::ProviderVirtualBase() + i,
		                        TableColumn(Identifier(provider_virtual_columns_[i].first),
		                                    provider_virtual_columns_[i].second)));
	}
	// Otherwise no virtual columns (no DuckDB rowid) — scans then don't require
	// projection pushdown for the virtual column.
	return result;
}

vector<column_t> FabricatorTableEntry::GetRowIdColumns() const {
	vector<column_t> result;
	if (HasRowId()) {
		result.push_back(COLUMN_IDENTIFIER_ROW_ID);
	}
	return result;
}

} // namespace duckdb
