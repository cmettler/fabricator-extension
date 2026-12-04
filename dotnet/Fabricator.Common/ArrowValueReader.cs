// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Data.SqlTypes;
using Apache.Arrow;
using Apache.Arrow.Types;

namespace Fabricator.Bridge;

/// <summary>
/// Reads a single scalar (row <paramref name="index"/>) out of an Arrow array as a CLR value — used to turn
/// a pushed-down filter value batch into CLR values (SQL parameters, DAX literals, …). Provider-agnostic, so
/// it lives in the Bridge. Unhandled types throw; callers treat that as "don't push this predicate" (DuckDB
/// re-applies it), so coverage gaps cost performance, never correctness.
/// </summary>
public static class ArrowValueReader
{
    public static object? ReadScalar(IArrowArray array, int index)
    {
        if (array.IsNull(index))
        {
            return null;
        }
        return array switch
        {
            BooleanArray a => a.GetValue(index),
            Int8Array a => a.GetValue(index),
            Int16Array a => a.GetValue(index),
            Int32Array a => a.GetValue(index),
            Int64Array a => a.GetValue(index),
            UInt8Array a => a.GetValue(index),
            UInt16Array a => a.GetValue(index),
            UInt32Array a => a.GetValue(index),
            UInt64Array a => a.GetValue(index),
            FloatArray a => a.GetValue(index),
            DoubleArray a => a.GetValue(index),
            // ⚠ NOT a.GetValue: Arrow's decimal conversion CUTS a fraction it cannot hold without a word, so a
            // DECIMAL(38,18) constant came back with its last nine digits gone and a pushed `d = <it>` pruned the
            // file that held the row (found 2026-12-03, fixed in 0.2.16). A value System.Decimal cannot hold
            // EXACTLY is an unsupported value here, which every filter caller already reads as "do not push".
            Decimal128Array a => TryGetExactDecimal(a, index, out decimal m)
                ? m
                : throw new NotSupportedException(
                    $"fabricator: the DECIMAL value {a.GetSqlDecimal(index)} has no exact System.Decimal form"),
            Decimal256Array a => a.TryGetSqlDecimal(index, out SqlDecimal? wide) && wide is { } w
                                 && TryGetExactDecimal(w, out decimal m256)
                ? m256
                : throw new NotSupportedException(
                    $"fabricator: the DECIMAL value {a.GetString(index)} has no exact System.Decimal form"),
            StringArray a => a.GetString(index),
            LargeStringArray a => a.GetString(index),
            BinaryArray a => a.GetBytes(index).ToArray(),
            Date32Array a => a.GetDateTime(index),
            Date64Array a => a.GetDateTime(index),
            TimestampArray a => ReadTimestamp(a, index),
            _ => throw new NotSupportedException($"fabricator: unsupported filter value type {array.Data.DataType.TypeId}"),
        };
    }

    /// <summary>
    /// A timestamp as the CLR type its Arrow type means: a wall-clock <see cref="DateTime"/> without a
    /// timezone, a <see cref="DateTimeOffset"/> with one.
    /// </summary>
    /// <remarks>
    /// <para><b>⚠⚠ THE CASTS ARE LOAD-BEARING AND THEIR ABSENCE WAS A SHIPPED DEFECT.</b> This method used
    /// to read <c>cond ? ts.UtcDateTime : ts</c>, with a comment saying exactly what it intended — and it
    /// returned a <c>DateTimeOffset</c> in BOTH cases for four months. C#'s conditional operator unifies its
    /// two branches, there is an implicit <c>DateTime</c> → <c>DateTimeOffset</c> conversion and none the
    /// other way, so the expression's natural type is <c>DateTimeOffset</c> and the <c>DateTime</c> branch
    /// was converted straight back before boxing. Casting both branches to <c>object</c> is what stops the
    /// unification. (Found from the outside, by a caller whose <c>as DateTime?</c> silently yielded null —
    /// docs/mssql-cdc.md §21.5.)</para>
    /// <para><b>⚠ WHAT IT COST, MEASURED rather than assumed — it was never a wrong ANSWER.</b> A tz-less
    /// value carries offset <c>+00:00</c> and its wall clock unchanged, and SQL Server compares a
    /// <c>datetime2</c> column against a <c>datetimeoffset</c> parameter correctly. What it cost is the PLAN:
    /// against an indexed <c>datetime2</c> column, a <c>datetime2</c> parameter gives a direct
    /// <c>Index Seek(SEEK: dt &gt; @p)</c> that parallelises, while a <c>datetimeoffset</c> one goes through
    /// <c>GetRangeWithMismatchedTypes</c> — a constant scan and a nested loop computing an equivalent range
    /// before the seek — and did not parallelise. Still a seek, so this is a pessimisation rather than the
    /// table scan a non-SARGable predicate would have caused.</para>
    /// <para>⚠ The tz-PRESENT branch is unchanged: a <c>datetimeoffset</c> column exports WITH a timezone
    /// and must keep marshalling as a <see cref="DateTimeOffset"/>, where it is the matching type.</para>
    /// <para><b>⚠ PUBLIC on purpose, and it is the one method here a caller is expected to reach for
    /// individually.</b> A consumer with its own type switch (the Fluid plugin's value model, which needs
    /// Fluid-specific handling for floats, blobs and dates and so cannot call
    /// <see cref="ReadScalar"/> wholesale) still wants THIS decision, because getting it wrong is the
    /// four-month defect above rather than a stylistic difference. One copy, one place to fix.</para>
    /// </remarks>
    public static object ReadTimestamp(TimestampArray a, int index)
    {
        var ts = a.GetTimestamp(index)!.Value; // DateTimeOffset (stored as UTC when no tz)
        var type = (TimestampType)a.Data.DataType;
        // No timezone => a wall-clock value (SQL datetime2): hand back a DateTime.
        // With timezone (SQL datetimeoffset): hand back the DateTimeOffset.
        return string.IsNullOrEmpty(type.Timezone) ? (object)ts.UtcDateTime : (object)ts;
    }

    /// <summary>
    /// A DECIMAL as a <see cref="decimal"/> when it is exactly one, else as a <see cref="SqlDecimal"/>, which
    /// holds all 38 digits. For callers that hand the value ON (a SQL Server parameter, SqlBulkCopy, an Arrow
    /// builder), where refusing would fail a statement that has a lossless route.
    /// </summary>
    public static object ReadDecimal(Decimal128Array a, int index) =>
        TryGetExactDecimal(a, index, out decimal m) ? m : a.GetSqlDecimal(index)!.Value;

    /// <summary>
    /// Whether the DECIMAL at <paramref name="index"/> is EXACTLY a <see cref="decimal"/>, and that value.
    /// </summary>
    /// <remarks>
    /// <para><b>⚠ Arrow's own <c>GetValue</c> does not answer this.</b> It throws for a value beyond about 7.9e28
    /// and, worse, TRUNCATES a fraction that does not fit the 96-bit mantissa: DECIMAL(38,18)
    /// 12345678901234567890.123456789012345678 reads as 12345678901234567890.123456789. A filter constant read that
    /// way pruned the file holding the row; a CTAS into SQL Server stored the cut value.</para>
    /// <para>A type of precision 28 or less always fits (its unscaled value is below 10^28 &lt; 2^96), so only the
    /// wide types take the exact check.</para>
    /// </remarks>
    public static bool TryGetExactDecimal(Decimal128Array a, int index, out decimal value)
    {
        if (((Decimal128Type)a.Data.DataType).Precision <= 28)
        {
            value = a.GetValue(index)!.Value;
            return true;
        }
        return TryGetExactDecimal(a.GetSqlDecimal(index)!.Value, out value);
    }

    /// <summary>Whether <paramref name="v"/> is EXACTLY a <see cref="decimal"/> (a 96-bit mantissa and a scale of
    /// at most 28, after dropping trailing zeros), and that value.</summary>
    public static bool TryGetExactDecimal(SqlDecimal v, out decimal value)
    {
        value = default;
        if (v.IsNull)
        {
            return false;
        }
        if (v.Scale > 28)
        {
            // trailing fractional zeros cost nothing; any other digit beyond the 28th place does not fit
            var cut = SqlDecimal.AdjustScale(v, 28 - v.Scale, fRound: false);
            if (!(cut == v).IsTrue)
            {
                return false;
            }
            v = cut;
        }
        if (v.Data[3] != 0)
        {
            return false; // the unscaled value needs more than 96 bits
        }
        value = v.Value; // exact: SqlDecimal converts when mantissa and scale both fit
        return true;
    }

    /// <summary>
    /// Like <see cref="ReadScalar"/> but with NESTED support: a STRUCT value is returned as a
    /// <c>Dictionary&lt;string, object?&gt;</c> (child name → value, recursive) — DEEP-COPIED, so the source
    /// batch may be disposed afterwards. Kept separate from <see cref="ReadScalar"/> on purpose: the filter
    /// callers rely on unsupported-type THROWS meaning "don't push this predicate", and handing a provider a
    /// dictionary as a SQL parameter would fail later and worse. Used by the Delta UPDATE path (struct SET
    /// values / unchanged struct rows in a rewritten file).
    /// </summary>
    public static object? ReadScalarDeep(IArrowArray array, int index)
    {
        if (array.IsNull(index))
        {
            return null;
        }
        if (array is StructArray s)
        {
            // A struct's children do NOT incorporate the parent's logical offset — index at parentOffset + i.
            var st = (StructType)s.Data.DataType;
            var dict = new System.Collections.Generic.Dictionary<string, object?>(st.Fields.Count);
            int off = s.Data.Offset;
            for (int c = 0; c < st.Fields.Count; c++)
            {
                var child = ArrowArrayFactory.BuildArray(s.Data.Children[c]);
                dict[st.Fields[c].Name] = ReadScalarDeep(child, index + off);
            }
            return dict;
        }
        if (array is ListArray l)
        {
            // ⚠ A LIST is read as object?[] purely so a STRUCT CONTAINING ONE can be walked — the Delta
            // UPDATE's NOT NULL check recurses through struct children, and without this arm a struct with a
            // list field threw before the check could look at anything. It is NOT a route for writing a list
            // back: the write path hands a matching Arrow array through untouched (ArrowTypeCompare), and
            // BuildArray — the inverse of ReadScalar — deliberately still has no list case, so a list that
            // needed a genuine type conversion is refused rather than silently rebuilt through boxes.
            // ⚠ GetSlicedValues does the offset arithmetic: a list's child array holds EVERY row's elements
            // concatenated, so row i occupies [offset(i), offset(i+1)) — indexing the child directly by the
            // row index would read another row's elements.
            var slice = l.GetSlicedValues(index);
            var items = new object?[slice.Length];
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = ReadScalarDeep(slice, i);
            }
            return items;
        }
        if (array is Decimal128Array d)
        {
            return ReadDecimal(d, index); // a value written back: keep every digit (SqlDecimal when needed)
        }
        return ReadScalar(array, index);
    }
}
