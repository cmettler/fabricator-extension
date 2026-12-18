// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Text;
using DbspNet.Sql.Parser;

namespace Fabricator.Ivm;

/// <summary>
/// Names in a view, matched the way DuckDB matches them. DuckDB compares every name case-insensitively, quoted or
/// not; dbsp-net folds an unquoted name to lower case and compares a quoted one exactly, so a source column
/// <c>"OrderId"</c> was reachable only as <c>"OrderId"</c> (MEASURED: <c>OrderId</c>, <c>orderid</c> and
/// <c>"orderid"</c> were all "unknown column"). Now the sources are registered with dbsp-net under their lower-case
/// names (<see cref="IvmSource.DbspName"/>, <see cref="IvmSource.DbspDdl"/>), every quoted name in the view is folded
/// the same way (<see cref="FoldQuoted"/>), and the view's output columns get back the spelling DuckDB gives them
/// (<see cref="AliasSpellings"/>): a name written after AS as written, a source column as its table spells it.
/// </summary>
internal static class IvmNames
{
    /// <summary>dbsp-net's own folding of an unquoted name (<c>Lexer.LexIdentifierOrKeyword</c>).</summary>
    public static string Fold(string name) => name.ToLowerInvariant();

    /// <summary>The view's SQL with every quoted name folded to lower case. Tokenized by dbsp-net's own lexer, so a
    /// double quote inside a string literal is left alone. A text the lexer refuses is returned unchanged: the
    /// compile then reports the error.</summary>
    public static string FoldQuoted(string sql)
    {
        IReadOnlyList<Token> tokens;
        try
        {
            tokens = Lexer.Tokenize(sql);
        }
        catch (LexException)
        {
            return sql;
        }

        var sb = new StringBuilder(sql.Length);
        var at = 0;
        foreach (var t in tokens)
        {
            if (!t.QuotedIdentifier)
            {
                continue;
            }

            var start = t.Position.Offset;
            sb.Append(sql, at, start - at).Append(IvmSource.DbspIdent(Fold(t.Text)));
            at = QuotedEnd(sql, start);
        }

        return sb.Append(sql, at, sql.Length - at).ToString();
    }

    /// <summary>Where the quoted name that starts at <paramref name="start"/> ends: the lexer's own rule, a doubled
    /// quote is part of the name.</summary>
    private static int QuotedEnd(string sql, int start)
    {
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == '"')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '"')
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return sql.Length;
    }

    /// <summary>Every name written after AS in the view, keyed by its folded form, as written. The first one wins.</summary>
    public static Dictionary<string, string> AliasSpellings(string sql)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<Token> tokens;
        try
        {
            tokens = Lexer.Tokenize(sql);
        }
        catch (LexException)
        {
            return result;
        }

        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            var t = tokens[i + 1];
            if (tokens[i].Kind != TokenKind.As || t.Kind != TokenKind.Identifier)
            {
                continue;
            }

            var written = t.QuotedIdentifier ? t.Text : Unquoted(sql, t.Position.Offset);
            if (t.QuotedIdentifier || Fold(written) == t.Text)
            {
                result.TryAdd(Fold(written), written);
            }
        }

        return result;
    }

    /// <summary>An unquoted name as written: the lexer's identifier characters from <paramref name="start"/>.</summary>
    private static string Unquoted(string sql, int start)
    {
        var i = start;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
        {
            i++;
        }

        return sql[start..i];
    }

    /// <summary>The output column names DuckDB would give the view: <paramref name="names"/> are dbsp-net's (folded).</summary>
    public static IReadOnlyList<string> Spelled(IEnumerable<string> names, string sql, IReadOnlyList<IvmSource> sources)
    {
        var aliases = AliasSpellings(sql);
        var columns = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in sources.SelectMany(s => s.Columns.FieldsList))
        {
            columns.TryAdd(Fold(f.Name), f.Name);
        }

        return names.Select(n => aliases.TryGetValue(n, out var a) ? a : columns.TryGetValue(n, out var c) ? c : n).ToList();
    }

    /// <summary>Whether folding changes anything the compiled program sees. Such a view resets once: its program
    /// changed, so a snapshot taken before is not restored into it.</summary>
    public static bool Changes(string sql, IReadOnlyList<IvmSource> sources) =>
        FoldQuoted(sql) != sql
        || sources.Any(s => s.DbspName != s.Alias || s.Columns.FieldsList.Any(f => Fold(f.Name) != f.Name));
}
