// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

//===----------------------------------------------------------------------===//
//                         fabricator — CREATE TABLE clause helpers
//===----------------------------------------------------------------------===//
// Extracts the column names from a native CREATE TABLE [AS] ... PARTITIONED BY (cols) clause
// (CreateTableInfo::partition_keys) into a comma-separated list for the create_table / begin_bulk ABI.
// The Delta provider records them as the table's partition columns; SQL Server / DAX ignore the arg.
// Also extracts the WITH (key='value', ...) options clause (CreateTableInfo::options) into a flat JSON
// object for the create_table / begin_bulk `options_json` arg (ABI v67) — the provider parses the keys
// it knows and REJECTS unknown ones (never silently ignored).
//===----------------------------------------------------------------------===//

#pragma once

#include "duckdb/common/case_insensitive_map.hpp"
#include "duckdb/common/exception.hpp"
#include "fabricator/json_text.hpp"
#include "duckdb/common/exception/binder_exception.hpp"
#include "duckdb/parser/expression/cast_expression.hpp"
#include "duckdb/parser/expression/columnref_expression.hpp"
#include "duckdb/parser/expression/constant_expression.hpp"
#include "duckdb/parser/expression/function_expression.hpp"
#include "duckdb/parser/expression/function_expression.hpp"
#include "duckdb/parser/parsed_expression.hpp"

#include <string>

namespace fabricator {

// Joins the PARTITIONED BY column names (comma-separated; empty if none). Only plain column references are
// accepted: the providers partition by column name. A partition TRANSFORM (`bucket(4, id)`, `year(ts)`,
// `truncate(2, x)` — Iceberg's and DuckLake's spelling) is refused. It used to pass through as its text, which
// the provider then split on the comma, so `bucket(4, id)` became the partition columns "bucket(4" and "id)":
// the CREATE succeeded and the first INSERT failed with a binder error naming neither.
inline std::string PartitionColumnsArg(
    const duckdb::vector<duckdb::unique_ptr<duckdb::ParsedExpression>> &keys) {
	std::string out;
	for (auto &k : keys) {
		if (!k) {
			continue;
		}
		if (k->GetExpressionType() != duckdb::ExpressionType::COLUMN_REF) {
			throw duckdb::NotImplementedException(
			    "fabricator: PARTITIONED BY accepts plain column names only, not \"%s\": this catalog partitions by "
			    "a column's value. To partition by a derived value, compute it as a column (e.g. year(ts) AS ts_year "
			    "in the SELECT) and partition by that, or cluster with SORTED BY",
			    k->ToString());
		}
		std::string col = k->Cast<duckdb::ColumnRefExpression>().GetColumnName().GetIdentifierName();
		if (col.empty()) {
			continue;
		}
		if (!out.empty()) {
			out += ",";
		}
		out += col;
	}
	return out;
}

// A column name as a double-quoted identifier ("" for a quote), the spelling of a column in a partition term.
inline std::string QuotedPartitionColumn(const std::string &name) {
	std::string out = "\"";
	for (char c : name) {
		out += c;
		if (c == '"') {
			out += '"';
		}
	}
	return out + "\"";
}

// ONE PARTITIONED BY key as a term, for a provider that partitions by transforms (capability partition_transforms):
// a column as a quoted identifier, a transform as name(args) with each argument an integer constant or a quoted
// column — `bucket(4, "id")`, `day("ts")`, `"s"`. The provider knows the transforms; the host only spells them.
inline std::string PartitionTermText(const duckdb::ParsedExpression &key) {
	if (key.GetExpressionType() == duckdb::ExpressionType::COLUMN_REF) {
		return QuotedPartitionColumn(
		    key.Cast<duckdb::ColumnRefExpression>().GetColumnName().GetIdentifierName());
	}
	if (key.GetExpressionType() == duckdb::ExpressionType::FUNCTION) {
		auto &fn = key.Cast<duckdb::FunctionExpression>();
		std::string out = fn.FunctionName().GetIdentifierName() + "(";
		bool first = true;
		for (auto &arg : fn.GetArguments()) {
			const duckdb::ParsedExpression &e = arg.GetExpression();
			if (!first) {
				out += ", ";
			}
			first = false;
			if (e.GetExpressionType() == duckdb::ExpressionType::COLUMN_REF) {
				out += QuotedPartitionColumn(e.Cast<duckdb::ColumnRefExpression>().GetColumnName().GetIdentifierName());
				continue;
			}
			if (e.GetExpressionType() == duckdb::ExpressionType::VALUE_CONSTANT) {
				auto &text = e.Cast<duckdb::ConstantExpression>().GetLiteral().text;
				bool digits = !text.empty();
				for (char c : text) {
					digits = digits && c >= '0' && c <= '9';
				}
				if (digits) {
					out += text;
					continue;
				}
			}
			throw duckdb::NotImplementedException(
			    "fabricator: a PARTITIONED BY transform takes a column and integer constants, not \"%s\"",
			    key.ToString());
		}
		return out + ")";
	}
	throw duckdb::NotImplementedException(
	    "fabricator: PARTITIONED BY takes a column or a transform of one (bucket(4, id), day(ts), ...), not \"%s\"",
	    key.ToString());
}

// The options JSON of a CREATE TABLE [AS] with the PARTITIONED BY terms added as `partitioned_by` (", "-joined), for
// a provider that partitions by transforms. A user's own `partitioned_by` option is refused: the key is the host's.
inline std::string WithPartitionTerms(
    const std::string &options_json,
    const duckdb::case_insensitive_map_t<duckdb::unique_ptr<duckdb::ParsedExpression>> &options,
    const duckdb::vector<duckdb::unique_ptr<duckdb::ParsedExpression>> &keys) {
	if (options.count("partitioned_by")) {
		throw duckdb::BinderException("table option \"partitioned_by\" is reserved: use PARTITIONED BY (...)");
	}
	std::string terms;
	for (auto &k : keys) {
		if (!k) {
			continue;
		}
		if (!terms.empty()) {
			terms += ", ";
		}
		terms += PartitionTermText(*k);
	}
	if (terms.empty()) {
		return options_json;
	}
	std::string entry = "\"partitioned_by\":\"" + fabricator::JsonEscaped(terms) + "\"";
	if (options_json.empty()) {
		return "{" + entry + "}";
	}
	return options_json.substr(0, options_json.size() - 1) + "," + entry + "}";
}

// Minimal JSON string escape for the WITH-options JSON (keys/values are option names + constant text).
inline std::string EscapeJsonString(const std::string &s) {
	return fabricator::JsonEscaped(s);
}

// The TEXT of ONE table-option value, as both `CREATE TABLE ... WITH (...)` and `ALTER TABLE ... SET (...)`
// render it. Constants only (one CAST level unwrapped — boolean literals parse as CAST(... AS BOOLEAN)); a
// LIST literal is joined with commas, which is exactly the spelling the comma-separated options
// (bloom_filter_columns, …) already take. Anything else throws.
//
// ⚠ ONE function for both statements ON PURPOSE. The option VOCABULARY lives in the provider, so the host's
// only job is to turn an expression into text — and two renderers would be two chances for `SET` and `WITH`
// to disagree about what `['a','b']` or a cast boolean means.
//
// ⚠⚠ `.text`, NEVER `Literal::ToString()`. 2.0 replaced `ConstantExpression::value` (a `Value`) with a
// `Literal`, whose ToString RENDERS SQL THAT PARSES BACK — i.e. a string literal comes out WITH ITS QUOTES.
// The managed side quotes for itself, so ToString double-quotes: measured as *"unknown mode ''id''"* and
// *"unknown codec ''zstd''"*. `text` is the DECODED content (quotes stripped, '' collapsed).
//
// ⚠ A column name containing a comma cannot be expressed in a list either way; that limitation belongs to
// the comma-separated form and is inherited here rather than introduced.
inline std::string TableOptionValueText(const std::string &key, const duckdb::ParsedExpression *expr) {
	if (expr && expr->GetExpressionType() == duckdb::ExpressionType::OPERATOR_CAST) {
		expr = &expr->Cast<duckdb::CastExpression>().Child();
	}
	if (expr && expr->GetExpressionType() == duckdb::ExpressionType::FUNCTION) {
		auto &fn = expr->Cast<duckdb::FunctionExpression>();
		// DuckDB parses `['a','b']` as a `list_value(...)` call, not as a constant, so without this branch
		// the DuckLake-style `SET (skip_stats_columns = ['payload'])` is refused as "not a constant".
		// 2.0 encapsulated both: the name is an Identifier behind FunctionName() and the arguments are
		// FunctionArgument wrappers behind GetArguments(), not bare child expressions.
		if (fn.FunctionName().GetIdentifierName() == "list_value") {
			std::string joined;
			for (auto &arg : fn.GetArguments()) {
				const duckdb::ParsedExpression *item = &arg.GetExpression();
				if (item && item->GetExpressionType() == duckdb::ExpressionType::OPERATOR_CAST) {
					item = &item->Cast<duckdb::CastExpression>().Child();
				}
				if (!item || item->GetExpressionType() != duckdb::ExpressionType::VALUE_CONSTANT) {
					throw duckdb::BinderException("table option \"%s\": every list element must be a constant",
					                              key);
				}
				if (!joined.empty()) {
					joined += ",";
				}
				joined += item->Cast<duckdb::ConstantExpression>().GetLiteral().text;
			}
			return joined;
		}
	}
	if (!expr || expr->GetExpressionType() != duckdb::ExpressionType::VALUE_CONSTANT) {
		throw duckdb::BinderException("table option \"%s\" must be a constant value", key);
	}
	auto &val = expr->Cast<duckdb::ConstantExpression>().GetLiteral();
	if (val.IsNull()) {
		throw duckdb::BinderException("table option \"%s\" must not be NULL", key);
	}
	return val.text;
}

// Serializes a table-options clause as a flat JSON object of TEXT values (the managed parsers take
// strings). Empty options => "".
inline std::string TableOptionsArg(
    const duckdb::case_insensitive_map_t<duckdb::unique_ptr<duckdb::ParsedExpression>> &options) {
	if (options.empty()) {
		return "";
	}
	std::string out = "{";
	bool first = true;
	for (auto &kv : options) {
		if (!first) {
			out += ",";
		}
		first = false;
		out += "\"" + EscapeJsonString(kv.first) + "\":\"" +
		       EscapeJsonString(TableOptionValueText(kv.first, kv.second.get())) + "\"";
	}
	out += "}";
	return out;
}

} // namespace fabricator
