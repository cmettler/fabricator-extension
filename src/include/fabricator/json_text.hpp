// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

//===----------------------------------------------------------------------===//
// JSON string escaping for the documents the host hands the managed side (scan specs, filter trees, ATTACH
// options, secrets, glob results), and the one SQL rewrite a C string forces on the native filter.
//===----------------------------------------------------------------------===//

#pragma once

#include <cstdio>
#include <string>

namespace fabricator {

//! Appends the body of a JSON string for `s` (no surrounding quotes): the quote, the backslash and EVERY control
//! character below 0x20 escaped; bytes from 0x20 up, UTF-8 included, pass unchanged.
//! ⚠ The control characters are the point, and six hand-written copies of this lacked them until 0.2.16: JSON
//! forbids them raw (the managed parser refused a scan whose filter compared with chr(1)), and a raw NUL ends the
//! C string a document crosses the ABI as (a filter constant holding one cut the scan spec in half).
inline void AppendJsonEscaped(const std::string &s, std::string &out) {
	for (char c : s) {
		switch (c) {
		case '"':
			out += "\\\"";
			break;
		case '\\':
			out += "\\\\";
			break;
		case '\n':
			out += "\\n";
			break;
		case '\r':
			out += "\\r";
			break;
		case '\t':
			out += "\\t";
			break;
		default:
			if (static_cast<unsigned char>(c) < 0x20) {
				char buf[8];
				snprintf(buf, sizeof(buf), "\\u%04x", (unsigned)(unsigned char)c);
				out += buf;
			} else {
				out += c;
			}
		}
	}
}

//! The body of a JSON string for `s` (see AppendJsonEscaped).
inline std::string JsonEscaped(const std::string &s) {
	std::string out;
	out.reserve(s.size() + 8);
	AppendJsonEscaped(s, out);
	return out;
}

//! Appends `s` as a quoted JSON string (see AppendJsonEscaped).
inline void AppendJsonQuoted(const std::string &s, std::string &out) {
	out += '"';
	AppendJsonEscaped(s, out);
	out += '"';
}

//! `sql` (DuckDB SQL) with every single-quoted literal that holds a NUL spelled as `('…' || chr(0) || '…')`.
//! ⚠ The native filter is DuckDB SQL that the managed side runs through host_query, which takes a C string: a
//! raw NUL inside a literal would end the statement there. The spelling keeps the value exactly, so it is safe
//! where the provider applies the filter EXACTLY (native_read: DuckDB erased it and does not re-apply it) — which
//! is why the literal is rewritten rather than its predicate dropped. Text outside single quotes is copied as is.
inline std::string NulFreeSqlLiterals(const std::string &sql) {
	if (sql.find('\0') == std::string::npos) {
		return sql;
	}
	std::string out;
	out.reserve(sql.size() + 32);
	const size_t n = sql.size();
	size_t i = 0;
	while (i < n) {
		const char c = sql[i];
		if (c != '\'' && c != '"') {
			out += c;
			i++;
			continue;
		}
		// a quoted token: find its closing quote (a doubled quote stands for one)
		size_t j = i + 1;
		bool nul = false;
		while (j < n) {
			if (sql[j] == c) {
				if (j + 1 < n && sql[j + 1] == c) {
					j += 2;
					continue;
				}
				break;
			}
			nul = nul || sql[j] == '\0';
			j++;
		}
		const size_t end = j < n ? j + 1 : n;
		if (c == '\'' && nul) {
			out += "('";
			for (size_t k = i + 1; k < j; k++) {
				if (sql[k] == '\0') {
					out += "' || chr(0) || '";
				} else {
					out += sql[k];
				}
			}
			out += "')";
		} else {
			out.append(sql, i, end - i);
		}
		i = end;
	}
	return out;
}

} // namespace fabricator
