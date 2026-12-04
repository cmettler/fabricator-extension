// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Apache.Arrow;
using EngineeredWood.Expressions;
using EngineeredWood.Iceberg;
using EngineeredWood.Iceberg.Values;
using A = Apache.Arrow.Types;

namespace Fabricator.Iceberg;

/// <summary>
/// Column defaults between DuckDB and Iceberg. Iceberg keeps two per field: the <c>initial-default</c>, the value of
/// the rows of files written before the column existed (format version 3, fixed once set), and the
/// <c>write-default</c>, the value a writer gives a row that leaves the column out (every version, changeable).
/// </summary>
/// <remarks>
/// <para>Three directions. A DuckDB DEFAULT (the literal's text, as the host hands it over) becomes a value of the
/// column's Iceberg type for engineered-wood (<see cref="Literal"/>, <see cref="Json"/>). A write-default is reported
/// back to DuckDB as a constant (<see cref="DuckDbText"/>), because DuckDB's INSERT binder puts a column's default in
/// for <c>VALUES (..., DEFAULT)</c>: without it a table another engine wrote with defaults got NULL there. And a column
/// an INSERT leaves out gets its write-default here (<see cref="Missing"/>), not NULL.</para>
/// <para>Every value passes through one form per type: bool, int, long, float, double, a decimal's unscaled
/// <see cref="BigInteger"/>, string, <see cref="Guid"/>, a date's days since 1970-01-01 (int), a time's microseconds since
/// midnight (long), a timestamp's micro- or nanoseconds (the type's unit) since 1970-01-01 UTC (long), bytes.</para>
/// </remarks>
internal static class IcebergDefaults
{
    private static readonly int EpochDay = new DateOnly(1970, 1, 1).DayNumber;

    // ---- DuckDB's literal -> Iceberg ----

    /// <summary>The DEFAULTs of a CREATE TABLE as the host sends them: "index payload" pairs, payload base64 of the
    /// literal's text or "-" for DEFAULT NULL (no default).</summary>
    public static IReadOnlyDictionary<int, string?> ParseCreateDefaults(string? defaults)
    {
        var result = new Dictionary<int, string?>();
        if (string.IsNullOrWhiteSpace(defaults))
        {
            return result;
        }
        var tokens = defaults.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < tokens.Length; i += 2)
        {
            int index = int.Parse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture);
            result[index] = tokens[i + 1] == "-" ? null : Encoding.UTF8.GetString(Convert.FromBase64String(tokens[i + 1]));
        }
        return result;
    }

    /// <summary>A DuckDB DEFAULT's text as a value of <paramref name="type"/>, for engineered-wood's schema updates.</summary>
    /// <exception cref="ArgumentException">The text is not a value of the type.</exception>
    /// <exception cref="NotSupportedException">The type takes no default (a struct, list or map takes only NULL).</exception>
    public static LiteralValue Literal(IcebergType type, string text, string column)
    {
        if (type is NestedType)
        {
            throw new NotSupportedException(
                $"ewiceberg: column '{column}' is a {Name(type)}, and Iceberg gives a struct, list or map no default but NULL");
        }
        try
        {
            return ToLiteral(type, ParseText(type, text));
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException or InvalidCastException)
        {
            throw new ArgumentException(
                $"ewiceberg: the DEFAULT of column '{column}' ('{text}') is not a value of its type {Name(type)}: {e.Message}", e);
        }
    }

    /// <summary>A DuckDB DEFAULT's text as Iceberg's JSON single value of <paramref name="type"/>.</summary>
    public static JsonElement Json(IcebergType type, string text, string column)
    {
        var literal = Literal(type, text, column);
        try
        {
            return SingleValueJson.ToJsonElement(type, IcebergLiterals.Coerce(type, literal));
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException or NotSupportedException)
        {
            throw new ArgumentException(
                $"ewiceberg: the DEFAULT of column '{column}' ('{text}') has no Iceberg value of type {Name(type)}: {e.Message}", e);
        }
    }

    // ---- Iceberg -> DuckDB ----

    /// <summary>
    /// A field's write-default as a DuckDB constant, or null when it has none. Numbers that are not negative are
    /// written bare; everything else as a string literal that DuckDB casts to the column's type (the host takes only a
    /// single constant, and a cast or a negation is not one).
    /// </summary>
    public static string? DuckDbText(NestedField field)
    {
        if (field.WriteDefault is not { ValueKind: not JsonValueKind.Null } json || field.Type is NestedType)
        {
            return null;
        }
        try
        {
            switch (field.Type)
            {
                case IntegerType or LongType:
                {
                    string raw = json.GetRawText();
                    return raw.StartsWith('-') ? Quote(raw) : raw;
                }
                case DecimalType:
                {
                    string raw = json.GetString()!;
                    return raw.StartsWith('-') ? Quote(raw) : raw;
                }
                case BooleanType:
                    return Quote(json.GetBoolean() ? "true" : "false");
                case FloatType or DoubleType:
                    return Quote(json.GetRawText());
                case BinaryType or FixedType:
                {
                    // Iceberg writes bytes as hex; DuckDB reads a BLOB literal with \xHH escapes.
                    var hex = json.GetString()!;
                    var text = new StringBuilder(hex.Length * 2);
                    for (int i = 0; i + 1 < hex.Length; i += 2)
                    {
                        text.Append((char)92).Append('x').Append(hex, i, 2);
                    }
                    return Quote(text.ToString());
                }
                default:
                    return Quote(json.GetString()!); // string, uuid, date, time and the timestamps: DuckDB casts the text
            }
        }
        catch (InvalidOperationException)
        {
            return null; // a JSON value of another kind: engineered-wood's loader validates defaults, so not expected
        }
    }

    private static string Quote(string text) => "'" + text.Replace("'", "''") + "'";

    // ---- a column an INSERT leaves out ----

    /// <summary>
    /// <paramref name="length"/> rows of a column the rows do not have: its write-default, else NULL. A required
    /// column with neither is refused, as Iceberg Java refuses it.
    /// </summary>
    public static IArrowArray Missing(NestedField field, A.IArrowType arrow, int length)
    {
        if (field.WriteDefault is { ValueKind: not JsonValueKind.Null } json)
        {
            if (field.Type is NestedType)
            {
                throw new NotSupportedException(
                    $"ewiceberg: column '{field.Name}' has the write-default {json.GetRawText()}, which ewiceberg does " +
                    "not fill in: give the column a value");
            }
            return Repeat(arrow, field.Type, FromJson(field.Type, json), length);
        }
        if (field.IsRequired)
        {
            throw new InvalidOperationException(
                $"ewiceberg: column '{field.Name}' is required and has no default: the INSERT must give it a value");
        }
        return EngineeredWood.Arrow.ArrowCompute.MakeNullArray(arrow, length);
    }

    // ---- the one form ----

    private static object ParseText(IcebergType type, string text)
    {
        string t = type is StringType ? text : text.Trim();
        switch (type)
        {
            case BooleanType:
                return t.ToLowerInvariant() switch
                {
                    "true" or "t" or "1" or "y" or "yes" or "on" => true,
                    "false" or "f" or "0" or "n" or "no" or "off" => false,
                    _ => throw new FormatException($"'{t}' is not a boolean"),
                };
            case IntegerType:
                return int.Parse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            case LongType:
                return long.Parse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            case FloatType:
                return float.Parse(Special(t), NumberStyles.Float, CultureInfo.InvariantCulture);
            case DoubleType:
                return double.Parse(Special(t), NumberStyles.Float, CultureInfo.InvariantCulture);
            case DecimalType d:
                return Unscaled(t, d);
            case StringType:
                return t;
            case UuidType:
                return Guid.Parse(t);
            case DateType:
                return DateOnly.ParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber - EpochDay;
            case TimeType:
            {
                var time = TimeOnly.Parse(t, CultureInfo.InvariantCulture);
                if (time.Ticks % 10 != 0)
                {
                    throw new FormatException($"'{t}' is more precise than a microsecond");
                }
                return time.Ticks / 10;
            }
            case TimestampType or TimestampNsType:
                return SinceEpoch(t, zone: false, nanos: type is TimestampNsType);
            case TimestamptzType or TimestamptzNsType:
                return SinceEpoch(t, zone: true, nanos: type is TimestamptzNsType);
            case BinaryType:
                return BlobBytes(t);
            case FixedType f:
            {
                var bytes = BlobBytes(t);
                if (bytes.Length != f.Length)
                {
                    throw new FormatException($"{bytes.Length} bytes, and a fixed[{f.Length}] holds {f.Length}");
                }
                return bytes;
            }
            default:
                throw new NotSupportedException($"a column of type {Name(type)} takes no default here");
        }
    }

    // An Iceberg JSON single value in the one form: numbers and booleans as they are, bytes from hex, the rest from
    // their text, which is the text DuckDB writes too (ISO dates and times, 'T' between date and time, +HH:MM).
    private static object FromJson(IcebergType type, JsonElement json) => type switch
    {
        BooleanType => json.GetBoolean(),
        IntegerType => json.GetInt32(),
        LongType => json.GetInt64(),
        FloatType => json.GetSingle(),
        DoubleType => json.GetDouble(),
        BinaryType or FixedType => Convert.FromHexString(json.GetString()!),
        _ => ParseText(type, json.GetString()!),
    };

    private static LiteralValue ToLiteral(IcebergType type, object value) => type switch
    {
        BooleanType => LiteralValue.Of((bool)value),
        IntegerType => LiteralValue.Of((int)value),
        LongType => LiteralValue.Of((long)value),
        FloatType => LiteralValue.Of((float)value),
        DoubleType => LiteralValue.Of((double)value),
        DecimalType d => LiteralValue.HighPrecisionDecimalOf((BigInteger)value, d.Scale),
        StringType => LiteralValue.Of((string)value),
        UuidType => LiteralValue.Of((Guid)value),
        DateType => LiteralValue.Of(DateOnly.FromDayNumber(EpochDay + (int)value)),
        TimeType => LiteralValue.Of(new TimeOnly((long)value * 10)),
        TimestampType or TimestamptzType => LiteralValue.Of(DateTimeOffset.UnixEpoch.AddTicks(checked((long)value * 10))),
        TimestampNsType or TimestamptzNsType => LiteralValue.TimestampNanosOf((long)value),
        BinaryType or FixedType => LiteralValue.Of((byte[])value),
        _ => throw new NotSupportedException($"a column of type {Name(type)} takes no default here"),
    };

    // DuckDB's spellings of the special floating-point values, in .NET's.
    private static string Special(string t) => t.ToLowerInvariant() switch
    {
        "inf" or "+inf" or "infinity" or "+infinity" => "Infinity",
        "-inf" or "-infinity" => "-Infinity",
        "nan" or "+nan" or "-nan" => "NaN",
        _ => t,
    };

    private static BigInteger Unscaled(string t, DecimalType d)
    {
        bool negative = t.StartsWith('-');
        string body = t.StartsWith('-') || t.StartsWith('+') ? t.Substring(1) : t;
        int dot = body.IndexOf('.');
        string whole = dot < 0 ? body : body.Substring(0, dot);
        string fraction = dot < 0 ? string.Empty : body.Substring(dot + 1);
        if ((whole.Length == 0 && fraction.Length == 0) || !(whole + fraction).All(char.IsAsciiDigit))
        {
            throw new FormatException($"'{t}' is not a decimal number");
        }
        if (fraction.Length > d.Scale)
        {
            if (fraction.Substring(d.Scale).Any(c => c != '0'))
            {
                throw new FormatException($"'{t}' has more decimal places than the column's scale {d.Scale}");
            }
            fraction = fraction.Substring(0, d.Scale);
        }
        var unscaled = BigInteger.Parse((whole.Length == 0 ? "0" : whole) + fraction.PadRight(d.Scale, '0'),
                                        NumberStyles.None, CultureInfo.InvariantCulture);
        if (unscaled >= BigInteger.Pow(10, d.Precision))
        {
            throw new FormatException($"'{t}' has more digits than decimal({d.Precision},{d.Scale}) holds");
        }
        return negative ? -unscaled : unscaled;
    }

    // 'YYYY-MM-DD[( |T)HH:MM[:SS[.fffffffff]]][Z|+HH|+HH:MM|+HHMM]' as micro- or nanoseconds since the epoch, UTC. A
    // TIMESTAMPTZ must name its offset: DuckDB reads one without in the session's time zone, which is not known here.
    private static long SinceEpoch(string t, bool zone, bool nanos)
    {
        string s = t.Replace('T', ' ');
        int offsetSeconds = 0;
        bool hasZone = false;
        if (s.EndsWith('Z') || s.EndsWith('z'))
        {
            s = s.Substring(0, s.Length - 1).TrimEnd();
            hasZone = true;
        }
        else
        {
            int timeStart = s.IndexOf(' ');
            int sign = timeStart < 0 ? -1 : s.IndexOfAny(new[] { '+', '-' }, timeStart);
            if (sign > 0)
            {
                string offset = s.Substring(sign + 1).Replace(":", string.Empty).Trim();
                if (offset.Length is not (2 or 4) || !offset.All(char.IsAsciiDigit))
                {
                    throw new FormatException($"'{t}' has an offset that is not +HH, +HH:MM or +HHMM");
                }
                int seconds = int.Parse(offset.Substring(0, 2), CultureInfo.InvariantCulture) * 3600
                              + (offset.Length == 4 ? int.Parse(offset.Substring(2), CultureInfo.InvariantCulture) * 60 : 0);
                offsetSeconds = s[sign] == '-' ? -seconds : seconds;
                s = s.Substring(0, sign).TrimEnd();
                hasZone = true;
            }
        }
        if (zone && !hasZone)
        {
            throw new FormatException(
                $"'{t}' names no offset (+00 for UTC): DuckDB reads it in the session's time zone, which ewiceberg does not know");
        }
        if (!zone && hasZone)
        {
            throw new FormatException($"'{t}' has a time zone offset, and a TIMESTAMP has none");
        }
        string datePart = s;
        string timePart = string.Empty;
        int space = s.IndexOf(' ');
        if (space >= 0)
        {
            datePart = s.Substring(0, space);
            timePart = s.Substring(space + 1).Trim();
        }
        long days = DateOnly.ParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber - EpochDay;
        long secondOfDay = 0;
        long fractionNanos = 0;
        if (timePart.Length > 0)
        {
            var parts = timePart.Split(':');
            if (parts.Length is < 2 or > 3)
            {
                throw new FormatException($"'{t}' is not a timestamp");
            }
            int hour = int.Parse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture);
            int minute = int.Parse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture);
            string sec = parts.Length == 3 ? parts[2] : "0";
            int dot = sec.IndexOf('.');
            int second = int.Parse(dot < 0 ? sec : sec.Substring(0, dot), NumberStyles.None, CultureInfo.InvariantCulture);
            string fraction = dot < 0 ? string.Empty : sec.Substring(dot + 1);
            if (fraction.Length > 9 || !fraction.All(char.IsAsciiDigit) || hour > 23 || minute > 59 || second > 59)
            {
                throw new FormatException($"'{t}' is not a timestamp");
            }
            secondOfDay = hour * 3600L + minute * 60L + second;
            fractionNanos = fraction.Length == 0 ? 0 : long.Parse(fraction.PadRight(9, '0'), CultureInfo.InvariantCulture);
        }
        long epochSeconds = days * 86400 + secondOfDay - offsetSeconds;
        if (nanos)
        {
            return checked(epochSeconds * 1_000_000_000L + fractionNanos);
        }
        if (fractionNanos % 1000 != 0)
        {
            throw new FormatException($"'{t}' is more precise than a microsecond");
        }
        return checked(epochSeconds * 1_000_000L + fractionNanos / 1000);
    }

    // DuckDB's BLOB text: printable ASCII as it is, any byte as \xHH.
    private static byte[] BlobBytes(string t)
    {
        var bytes = new List<byte>(t.Length);
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            if (c == (char)92)
            {
                if (i + 3 >= t.Length || (t[i + 1] != 'x' && t[i + 1] != 'X'))
                {
                    throw new FormatException($"'{t}': a backslash in a BLOB literal starts an escape \\xHH");
                }
                bytes.Add(byte.Parse(t.AsSpan(i + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                i += 3;
            }
            else if (c > 127)
            {
                throw new FormatException($"'{t}': a byte above 127 in a BLOB literal is written \\xHH");
            }
            else
            {
                bytes.Add((byte)c);
            }
        }
        return bytes.ToArray();
    }

    // ---- a column of one value ----

    private delegate void FillOne(Span<byte> destination);

    private static IArrowArray Repeat(A.IArrowType arrow, IcebergType type, object value, int length)
    {
        switch (arrow)
        {
            case A.BooleanType:
            {
                var bits = new byte[(length + 7) / 8];
                if ((bool)value)
                {
                    for (int i = 0; i < length; i++)
                    {
                        bits[i >> 3] |= (byte)(1 << (i & 7));
                    }
                }
                return Build(arrow, length, new ArrowBuffer(bits));
            }
            case A.Int32Type:
                return Fixed(arrow, length, 4, d => BinaryPrimitives.WriteInt32LittleEndian(d, (int)value));
            case A.Date32Type:
                return Fixed(arrow, length, 4, d => BinaryPrimitives.WriteInt32LittleEndian(d, (int)value));
            case A.Int64Type or A.Time64Type or A.TimestampType:
                return Fixed(arrow, length, 8, d => BinaryPrimitives.WriteInt64LittleEndian(d, (long)value));
            case A.FloatType:
                return Fixed(arrow, length, 4, d => BinaryPrimitives.WriteSingleLittleEndian(d, (float)value));
            case A.DoubleType:
                return Fixed(arrow, length, 8, d => BinaryPrimitives.WriteDoubleLittleEndian(d, (double)value));
            case A.Decimal128Type:
            {
                var unscaled = (BigInteger)value;
                var bytes = unscaled.ToByteArray(isUnsigned: false, isBigEndian: false);
                return Fixed(arrow, length, 16, d =>
                {
                    d.Fill(unscaled.Sign < 0 ? (byte)0xFF : (byte)0);
                    bytes.CopyTo(d);
                });
            }
            case A.FixedSizeBinaryType f:
            {
                var bytes = type is UuidType ? ((Guid)value).ToByteArray(bigEndian: true) : (byte[])value;
                if (bytes.Length != f.ByteWidth)
                {
                    throw new InvalidOperationException($"ewiceberg: a default of {bytes.Length} bytes for a fixed[{f.ByteWidth}]");
                }
                return Fixed(arrow, length, f.ByteWidth, d => bytes.CopyTo(d));
            }
            case A.StringType or A.BinaryType:
            {
                var one = type is StringType ? Encoding.UTF8.GetBytes((string)value) : (byte[])value;
                var offsets = new byte[(length + 1) * 4];
                var data = new byte[checked(one.Length * length)];
                for (int i = 0; i < length; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(offsets.AsSpan(i * 4), i * one.Length);
                    one.CopyTo(data, i * one.Length);
                }
                BinaryPrimitives.WriteInt32LittleEndian(offsets.AsSpan(length * 4), length * one.Length);
                return Build(arrow, length, new ArrowBuffer(offsets), new ArrowBuffer(data));
            }
            default:
                throw new NotSupportedException($"ewiceberg: no default for a column of Arrow type {arrow.Name}");
        }
    }

    private static IArrowArray Fixed(A.IArrowType arrow, int length, int width, FillOne fill)
    {
        var values = new byte[checked(width * length)];
        if (length > 0)
        {
            fill(values.AsSpan(0, width));
            for (int i = 1; i < length; i++)
            {
                values.AsSpan(0, width).CopyTo(values.AsSpan(i * width, width));
            }
        }
        return Build(arrow, length, new ArrowBuffer(values));
    }

    private static IArrowArray Build(A.IArrowType arrow, int length, params ArrowBuffer[] buffers) =>
        ArrowArrayFactory.BuildArray(new ArrayData(arrow, length, 0, 0, new[] { ArrowBuffer.Empty }.Concat(buffers)));

    /// <summary>A type as Iceberg names it, for messages.</summary>
    public static string Name(IcebergType type) => type switch
    {
        IntegerType => "int",
        DecimalType d => $"decimal({d.Precision},{d.Scale})",
        FixedType f => $"fixed[{f.Length}]",
        StructType => "struct",
        EngineeredWood.Iceberg.ListType => "list",
        EngineeredWood.Iceberg.MapType => "map",
        _ => type.GetType().Name.EndsWith("Type", StringComparison.Ordinal)
            ? type.GetType().Name.Substring(0, type.GetType().Name.Length - 4).ToLowerInvariant()
            : type.GetType().Name,
    };
}
