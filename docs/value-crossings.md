# Values that do not cross as they are

Two kinds of value broke on their way between DuckDB, our managed side and SQL Server: text with a control
character (a NUL above all), and a DECIMAL that `System.Decimal` cannot hold. Both were found on 2026-12-03 by the
`ewiceberg` corpus run (branch `exp/iceberg-ew`, docs/iceberg-provider.md §0c) and fixed in 0.2.16. This page is the
record and the rules that keep them fixed. Gates: `test/verify_filter_constants.test` (hermetic, the three Delta read
routes) and `test/verify_filter_constants_mssql.test` (service, SQL Server with and without remote pushdown).

## The rules

1. **Never hand-write a JSON string escaper in C++.** Use `src/include/fabricator/json_text.hpp`
   (`AppendJsonQuoted`, `JsonEscaped`). JSON forbids raw control characters, and every document we build crosses the
   ABI as a C string, which ends at a NUL. Six hand-written copies escaped only the quote, the backslash, `\n`, `\r`
   and `\t`; they now all call the shared one.
2. **SQL text is a C string (DuckDB) or a batch (SQL Server); a NUL ends both.** A NUL inside a literal is spelled
   outside the quotes: `('a' || chr(0) || 'b')` for DuckDB (`NulFreeSqlLiterals`, `DeltaSqlFilter`), `(N'a' + NCHAR(0)
   + N'b')` for T-SQL (`TSql.Unicode`). Rewrite the literal, never drop the predicate: on the native Delta engine the
   filter is applied EXACTLY and DuckDB does not re-apply it, so a dropped predicate returns extra rows.
   `HostFileSystem.Query` refuses SQL text holding a NUL rather than running the part before it.
3. **Never read a wide DECIMAL with Arrow's `Decimal128Array.GetValue`.** It throws above about 7.9e28 and, worse,
   silently CUTS a fraction beyond the 96-bit mantissa: DECIMAL(38,18) 12345678901234567890.123456789012345678 reads
   as 12345678901234567890.123456789. Use `ArrowValueReader.TryGetExactDecimal` (filters: no exact value means the
   predicate is not pushed) or `ArrowValueReader.ReadDecimal` (values handed on: a `SqlDecimal` when needed, which
   SqlBulkCopy, SqlParameter and the Arrow builder all take whole). A precision of 28 or less always fits.
4. **Read a SQL Server decimal wider than 28 digits as a `SqlDecimal`.** `SqlDataReader.GetValue` fails with
   "Conversion overflows." for any value beyond `System.Decimal`; `DbDataReaderArrowStream` reads those columns with
   `GetProviderSpecificValue`.
5. **A crossing that imports a stream releases it on failure, while the host's producer is alive.** `table_scan`
   left the filter-constant stream to the finalizer when the scan failed; the producer belongs to the host scan's
   global state, so a later finalizer released freed memory and ended the process (0xC0000005 in
   `ImportedArrowArrayStream.Finalize`). Not gated: it needs a GC at the wrong moment, which a suite cannot force.

## What 0.2.15 did (measured on the released build)

| case | Delta codec | Delta native, file scan | Delta native, host query | SQL Server, remote pushdown | SQL Server, classic |
|---|---|---|---|---|---|
| filter with `chr(1)` or `chr(31)` | error (invalid JSON) | right | error | right | error |
| filter with a NUL | error (spec cut) | right | error | error ("Unclosed quotation mark") | error |
| filter `d = <38 significant digits>` | **0 rows instead of 1** | **0 rows instead of 1** | **0 rows instead of 1** | **0 rows instead of 1** | **0 rows instead of 1** |
| filter `d >= -<38 significant digits>` | **a row missing** | **a row missing** | **a row missing** | not measured | not measured |
| filter with a constant beyond 7.9e28 | error | right | error | right | error (reading the column) |
| `DELETE` / `UPDATE ... WHERE d = <38 digits>` | **0 rows affected** | **0 rows affected** | | right | **the row holding the cut value deleted** |
| read a value of more than 28 significant digits | right | right | right | error ("Conversion overflows.") | error |
| CTAS / INSERT of a 38-digit value | right | right | right | **fraction cut, stored** | **fraction cut, stored** |
| CTAS / INSERT of a value beyond 7.9e28 | right | right | right | error (complete_bulk) | error |

Delta DML runs on the read route its catalog uses, so the native column covers both of its routes.

The wrong answers come from the cut constant: the provider prunes files (Delta) or binds a parameter (SQL Server)
with a value that is not the one in the query, and a file or row that holds the real value is dropped before DuckDB
re-applies anything. Every release before 0.2.16 behaves this way. A DECIMAL(38,s) with at most 28 significant
digits was never affected, nor was any narrower DECIMAL.
