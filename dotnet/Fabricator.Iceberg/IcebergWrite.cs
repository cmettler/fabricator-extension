// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using EngineeredWood.Iceberg;
using A = Apache.Arrow.Types;
using ArrowSchema = Apache.Arrow.Schema;
using IceSchema = EngineeredWood.Iceberg.Schema;

namespace Fabricator.Iceberg;

/// <summary>
/// The write side's two translations: a DuckDB table's Arrow schema into an Iceberg schema (field ids assigned here,
/// as a new table gets them), and DuckDB's batches into the Arrow layout engineered-wood's writer takes for each Iceberg
/// type (it casts nothing: <c>IcebergDataFileWriter</c>).
/// </summary>
internal static class IcebergWrite
{
    // ---- Arrow -> Iceberg (CREATE TABLE) ----

    /// <param name="defaults">The CREATE's DEFAULTs by column index (the literal's text; null = DEFAULT NULL, none).
    /// Each becomes the field's write-default, and in format version 3 its initial-default too, as DuckDB's iceberg
    /// extension and Iceberg Java's AddColumn write them (a non-null initial-default needs v3).</param>
    public static IceSchema ToIcebergSchema(ArrowSchema arrow, IReadOnlyList<string>? identifierFields = null,
                                            IReadOnlyDictionary<int, string?>? defaults = null,
                                            int formatVersion = TableMetadata.DefaultFormatVersion)
    {
        int next = 1;
        // Top-level ids first (1..n), as Iceberg Java assigns them; nested ids after.
        var ids = arrow.FieldsList.Select(_ => next++).ToList();
        var keys = new HashSet<string>(identifierFields ?? System.Array.Empty<string>(), StringComparer.Ordinal);
        foreach (var name in keys.Where(k => !arrow.FieldsList.Any(f => f.Name == k)))
        {
            throw new ArgumentException($"ewiceberg: identifier field '{name}' is not a column of the table");
        }
        // An identifier field is required (the spec's rule; a PRIMARY KEY is NOT NULL anyway).
        var fields = arrow.FieldsList.Select((f, i) => new NestedField(ids[i], f.Name, ToIcebergType(f, ref next),
                                                                       !f.IsNullable || keys.Contains(f.Name))).ToList();
        foreach (var (index, text) in defaults ?? new Dictionary<int, string?>())
        {
            if (text is null || index < 0 || index >= fields.Count)
            {
                continue;
            }
            var json = IcebergDefaults.Json(fields[index].Type, text, fields[index].Name);
            fields[index] = fields[index] with { WriteDefault = json, InitialDefault = formatVersion >= 3 ? json : null };
        }
        var identifierIds = new List<int>();
        foreach (var field in fields.Where(f => keys.Contains(f.Name)))
        {
            // The spec: a primitive, not float or double (equality of those is not a row's identity).
            if (field.Type is not PrimitiveType || field.Type is FloatType or DoubleType)
            {
                throw new ArgumentException(
                    $"ewiceberg: column '{field.Name}' ({field.Type}) cannot be an identifier field: Iceberg takes a " +
                    "primitive that is not float or double");
            }
            identifierIds.Add(field.Id);
        }
        return new IceSchema(0, fields, identifierIds.Count == 0 ? null : identifierIds);
    }

    /// <summary>The Iceberg type of one DuckDB column (nested ids are placeholders: a schema update assigns fresh ones).</summary>
    public static IcebergType TypeOf(Field field)
    {
        int next = 1;
        return ToIcebergType(field, ref next);
    }

    private static IcebergType ToIcebergType(Field field, ref int next)
    {
        var type = field.DataType;
        string? extension = field.Metadata is { } md && md.TryGetValue("ARROW:extension:name", out var e) ? e : null;
        switch (type)
        {
            case A.BooleanType: return IcebergType.Boolean;
            case A.Int8Type or A.Int16Type or A.Int32Type or A.UInt8Type or A.UInt16Type: return IcebergType.Int;
            case A.Int64Type or A.UInt32Type: return IcebergType.Long;
            case A.HalfFloatType or A.FloatType: return IcebergType.Float;
            case A.DoubleType: return IcebergType.Double;
            case A.Decimal128Type d: return new DecimalType(d.Precision, d.Scale);
            case A.Decimal256Type d when d.Precision <= 38: return new DecimalType(d.Precision, d.Scale);
            case A.Decimal32Type d: return new DecimalType(d.Precision, d.Scale);
            case A.Decimal64Type d: return new DecimalType(d.Precision, d.Scale);
            case A.Date32Type or A.Date64Type: return IcebergType.Date;
            case A.Time32Type or A.Time64Type: return IcebergType.Time;
            case A.TimestampType t when t.Unit == A.TimeUnit.Nanosecond:
                return string.IsNullOrEmpty(t.Timezone) ? IcebergType.TimestampNs : IcebergType.TimestamptzNs;
            case A.TimestampType t:
                return string.IsNullOrEmpty(t.Timezone) ? IcebergType.Timestamp : IcebergType.Timestamptz;
            case A.StringType or A.LargeStringType or A.StringViewType: return IcebergType.String;
            case A.BinaryType or A.LargeBinaryType or A.BinaryViewType: return IcebergType.Binary;
            case A.FixedSizeBinaryType f when f.ByteWidth == 16 && extension == "arrow.uuid": return IcebergType.Uuid;
            case A.FixedSizeBinaryType f: return new FixedType(f.ByteWidth);
            case A.ListType l:
            {
                int elementId = next++;
                return new EngineeredWood.Iceberg.ListType(elementId, ToIcebergType(l.ValueField, ref next), !l.ValueField.IsNullable);
            }
            case A.LargeListType l:
            {
                int elementId = next++;
                return new EngineeredWood.Iceberg.ListType(elementId, ToIcebergType(l.ValueField, ref next), !l.ValueField.IsNullable);
            }
            case A.MapType m:
            {
                int keyId = next++;
                int valueId = next++;
                var keyType = ToIcebergType(m.KeyField, ref next);
                var valueType = ToIcebergType(m.ValueField, ref next);
                return new EngineeredWood.Iceberg.MapType(keyId, keyType, valueId, valueType, !m.ValueField.IsNullable);
            }
            case A.StructType s:
            {
                var ids = new List<int>();
                for (int i = 0; i < s.Fields.Count; i++)
                {
                    ids.Add(next++);
                }
                var children = new List<NestedField>();
                for (int i = 0; i < s.Fields.Count; i++)
                {
                    children.Add(new NestedField(ids[i], s.Fields[i].Name, ToIcebergType(s.Fields[i], ref next), !s.Fields[i].IsNullable));
                }
                return new EngineeredWood.Iceberg.StructType(children);
            }
            default:
                throw new NotSupportedException(
                    $"ewiceberg: column '{field.Name}' has the Arrow type {type.Name}, which has no Iceberg type here "
                    + "(HUGEINT, UBIGINT, INTERVAL, ENUM, UNION and BIT are not written)");
        }
    }

    // ---- partition specs: PARTITIONED BY (bucket(4, id), day(ts), s), or WITH (partition_spec = '...') ----

    /// <summary>
    /// A partition spec from the terms of a CREATE TABLE: <paramref name="identityColumns"/> (the host's plain column
    /// list), then the terms in <paramref name="specText"/> (the host's PARTITIONED BY for a provider that takes
    /// transforms, or the WITH option). A term is a column, or a transform of one: <c>bucket(n, c)</c>,
    /// <c>truncate(w, c)</c>, <c>year(c)</c>, <c>month(c)</c>, <c>day(c)</c>, <c>hour(c)</c>, <c>identity(c)</c>,
    /// <c>void(c)</c>; a column is a bare name or a double-quoted one. Fields are named as Iceberg Java names them
    /// (<c>c_bucket_4</c>, <c>c_trunc_2</c>, <c>c_day</c>, ...).
    /// </summary>
    public static PartitionSpec ToSpec(IceSchema schema, IReadOnlyList<string>? identityColumns, string? specText)
    {
        var terms = new List<(Transform Transform, string Column)>();
        foreach (var c in identityColumns ?? System.Array.Empty<string>())
        {
            terms.Add((Transform.Identity, c));
        }
        terms.AddRange(ParseTerms(specText));
        int fieldId = 1000;
        var fields = new List<PartitionField>();
        foreach (var (transform, column) in terms)
        {
            var source = schema.Fields.FirstOrDefault(f => string.Equals(f.Name, column, StringComparison.Ordinal))
                         ?? throw new ArgumentException($"ewiceberg: partition column '{column}' is not a column of the table");
            fields.Add(new PartitionField(source.Id, fieldId++, JavaName(column, transform), transform));
        }
        return fields.Count == 0 ? PartitionSpec.Unpartitioned : new PartitionSpec(0, fields);
    }

    /// <summary>The terms of a partition list (see <see cref="ToSpec"/>), in order.</summary>
    public static List<(Transform Transform, string Column)> ParseTerms(string? text)
    {
        var terms = new List<(Transform, string)>();
        foreach (var term in SplitTopLevel(text ?? string.Empty))
        {
            terms.Add(ParseTerm(term));
        }
        return terms;
    }

    /// <summary>One term (see <see cref="ToSpec"/>).</summary>
    public static (Transform Transform, string Column) ParseTerm(string term)
    {
        int i = 0;
        var (first, firstQuoted) = ReadName(term, ref i);
        SkipBlanks(term, ref i);
        if (i == term.Length)
        {
            return (Transform.Identity, first);
        }
        if (firstQuoted || term[i] != '(')
        {
            throw BadTerm(term);
        }
        i++;
        var args = new List<(string Text, bool Quoted)>();
        while (true)
        {
            SkipBlanks(term, ref i);
            args.Add(ReadName(term, ref i));
            SkipBlanks(term, ref i);
            if (i < term.Length && term[i] == ',')
            {
                i++;
                continue;
            }
            if (i < term.Length && term[i] == ')')
            {
                i++;
                break;
            }
            throw BadTerm(term);
        }
        SkipBlanks(term, ref i);
        if (i != term.Length)
        {
            throw BadTerm(term);
        }
        string name = first.ToLowerInvariant();
        string column = args[^1].Text;
        int? n = null;
        if (args.Count == 2)
        {
            if (args[0].Quoted || !int.TryParse(args[0].Text, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
            {
                throw BadTerm(term);
            }
            n = parsed;
        }
        else if (args.Count != 1)
        {
            throw BadTerm(term);
        }
        Transform transform = (name, n) switch
        {
            ("identity", null) => Transform.Identity,
            ("bucket", int buckets) => Transform.Bucket(buckets),
            ("truncate", int width) => Transform.Truncate(width),
            ("year" or "years", null) => Transform.Year,
            ("month" or "months", null) => Transform.Month,
            ("day" or "days", null) => Transform.Day,
            ("hour" or "hours", null) => Transform.Hour,
            ("void", null) => Transform.Void,
            ("bucket" or "truncate", null) => throw new ArgumentException($"ewiceberg: {name}(n, column), not '{term}'"),
            _ => throw new ArgumentException(
                $"ewiceberg: unknown partition transform '{term}' (identity, bucket, truncate, year, month, day, hour, void)"),
        };
        return (transform, column);
    }

    /// <summary>A partition field's name as Iceberg Java's <c>UpdatePartitionSpec</c> and DuckDB's iceberg extension give it.</summary>
    public static string JavaName(string column, Transform transform) => transform switch
    {
        IdentityTransform => column,
        BucketTransform b => $"{column}_bucket_{b.NumBuckets.ToString(CultureInfo.InvariantCulture)}",
        TruncateTransform w => $"{column}_trunc_{w.Width.ToString(CultureInfo.InvariantCulture)}",
        YearTransform => column + "_year",
        MonthTransform => column + "_month",
        DayTransform => column + "_day",
        HourTransform => column + "_hour",
        VoidTransform => column + "_null",
        _ => column + "_" + transform,
    };

    private static ArgumentException BadTerm(string term) =>
        new($"ewiceberg: cannot read the partition term '{term}' (a column, or transform(column) / transform(n, column))");

    private static void SkipBlanks(string s, ref int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }
    }

    // A bare name (up to a blank, a comma or a parenthesis) or a double-quoted one ("" is a quote).
    private static (string Text, bool Quoted) ReadName(string s, ref int i)
    {
        if (i < s.Length && s[i] == '"')
        {
            var name = new System.Text.StringBuilder();
            i++;
            while (i < s.Length)
            {
                if (s[i] == '"')
                {
                    if (i + 1 < s.Length && s[i + 1] == '"')
                    {
                        name.Append('"');
                        i += 2;
                        continue;
                    }
                    i++;
                    return (name.ToString(), true);
                }
                name.Append(s[i++]);
            }
            throw new ArgumentException($"ewiceberg: an unclosed quote in the partition term '{s}'");
        }
        int start = i;
        while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('(' or ')' or ',' or '"'))
        {
            i++;
        }
        if (i == start)
        {
            throw BadTerm(s);
        }
        return (s.Substring(start, i - start), false);
    }

    // Splits at the commas outside parentheses and quotes.
    private static IEnumerable<string> SplitTopLevel(string text)
    {
        int depth = 0, start = 0;
        bool quoted = false;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] == '"')
            {
                quoted = !quoted; // "" inside a quoted name toggles twice
            }
            else if (quoted && i < text.Length)
            {
                continue;
            }
            else if (i == text.Length || (text[i] == ',' && depth == 0))
            {
                var part = text.Substring(start, i - start).Trim();
                if (part.Length > 0)
                {
                    yield return part;
                }
                start = i + 1;
            }
            else if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')')
            {
                depth--;
            }
        }
    }

    // ---- DuckDB's batches -> the layout engineered-wood's writer takes ----

    /// <summary>
    /// DuckDB's batches, each column brought to <paramref name="target"/>'s Arrow type (engineered-wood's reading of
    /// the table's Iceberg type) and matched by name. A column the rows leave out (an INSERT with a column list) gets
    /// its write-default, else NULL (<see cref="IcebergDefaults.Missing"/>). A batch is released when the writer asks
    /// for the next one.
    /// </summary>
    public static async IAsyncEnumerable<RecordBatch> Conform(IArrowArrayStream data, IceSchema schema,
                                                              [EnumeratorCancellation] CancellationToken ct = default)
    {
        var target = EngineeredWood.Iceberg.Data.IcebergArrowSchema.ToArrowSchema(schema);
        using (data)
        {
            while (await data.ReadNextRecordBatchAsync(ct).ConfigureAwait(false) is { } batch)
            {
                using (batch)
                {
                    if (batch.Length == 0)
                    {
                        continue;
                    }
                    var columns = new List<IArrowArray>(target.FieldsList.Count);
                    for (int f = 0; f < target.FieldsList.Count; f++)
                    {
                        var field = target.FieldsList[f];
                        int i = batch.Schema.GetFieldIndex(field.Name);
                        columns.Add(i < 0
                            ? IcebergDefaults.Missing(schema.Fields[f], field.DataType, batch.Length)
                            : ConformArray(batch.Column(i), field.DataType, field.Name));
                    }
                    yield return new RecordBatch(target, columns, batch.Length);
                }
            }
        }
    }

    internal static IArrowArray ConformArray(IArrowArray array, A.IArrowType target, string name)
    {
        var data = array.Data;
        var source = data.DataType;
        switch (target)
        {
            case A.Int32Type when source is A.Int8Type or A.Int16Type or A.UInt8Type or A.UInt16Type:
            {
                var b = new Int32Array.Builder().Reserve(array.Length);
                for (int i = 0; i < array.Length; i++)
                {
                    if (array.IsNull(i))
                    {
                        b.AppendNull();
                    }
                    else
                    {
                        b.Append(array switch
                        {
                            Int8Array a => a.GetValue(i)!.Value,
                            Int16Array a => a.GetValue(i)!.Value,
                            UInt8Array a => a.GetValue(i)!.Value,
                            UInt16Array a => (int)a.GetValue(i)!.Value,
                            _ => throw new InvalidOperationException(),
                        });
                    }
                }
                return b.Build();
            }
            case A.Int64Type when source is A.UInt32Type:
            {
                var u = (UInt32Array)array;
                var b = new Int64Array.Builder().Reserve(array.Length);
                for (int i = 0; i < array.Length; i++)
                {
                    if (u.IsNull(i))
                    {
                        b.AppendNull();
                    }
                    else
                    {
                        b.Append(u.GetValue(i)!.Value);
                    }
                }
                return b.Build();
            }
            case A.TimestampType t when source is A.TimestampType s:
            {
                if (s.Unit == t.Unit)
                {
                    // the same instants, only the zone label differs (DuckDB labels TIMESTAMPTZ with the session's zone)
                    return Relabel(data, target, data.Children);
                }
                long factor = Scale(s.Unit, t.Unit);
                var ts = (TimestampArray)array;
                var b = new TimestampArray.Builder(t).Reserve(array.Length);
                var values = new long[array.Length];
                for (int i = 0; i < array.Length; i++)
                {
                    values[i] = ts.IsNull(i) ? 0 : ts.GetValue(i)!.Value * factor;
                }
                var valid = new ArrowBuffer.BitmapBuilder(array.Length);
                for (int i = 0; i < array.Length; i++)
                {
                    valid.Append(!ts.IsNull(i));
                }
                return new TimestampArray(new ArrayData(t, array.Length, ts.NullCount, 0,
                    new[] { valid.Build(), new ArrowBuffer.Builder<long>().AppendRange(values).Build() }));
            }
            case A.ListType l when source is A.ListType:
                return Relabel(data, target, new[] { ConformArray(((ListArray)array).Values, l.ValueDataType, name).Data });
            case A.MapType m when source is A.MapType:
            {
                // entries struct<key, value>: the names engineered-wood reads are key / value
                var entries = data.Children[0]; // MapArray.Values is the VALUE array, not the entries
                var key = ConformArray(ArrowArrayFactory.BuildArray(entries.Children[0]), m.KeyField.DataType, name);
                var value = ConformArray(ArrowArrayFactory.BuildArray(entries.Children[1]), m.ValueField.DataType, name);
                var entryType = new A.StructType(new[] { m.KeyField, m.ValueField });
                var newEntries = new ArrayData(entryType, entries.Length, entries.NullCount, entries.Offset, entries.Buffers,
                                               new[] { key.Data, value.Data });
                return Relabel(data, target, new[] { newEntries });
            }
            case A.StructType s when source is A.StructType ss:
            {
                var children = s.Fields.Select(f =>
                {
                    int i = ss.GetFieldIndex(f.Name);
                    if (i < 0)
                    {
                        throw new InvalidOperationException($"ewiceberg: struct column '{name}' has no member '{f.Name}'");
                    }
                    return ConformArray(ArrowArrayFactory.BuildArray(data.Children[i]), f.DataType, name + "." + f.Name).Data;
                }).ToArray();
                return Relabel(data, target, children);
            }
            default:
                if (source.TypeId == target.TypeId)
                {
                    return Relabel(data, target, data.Children);
                }
                throw new NotSupportedException(
                    $"ewiceberg: column '{name}' arrives as {source.Name}, the table stores {target.Name}; no conversion here");
        }
    }

    private static IArrowArray Relabel(ArrayData data, A.IArrowType target, ArrayData[]? children) =>
        ArrowArrayFactory.BuildArray(new ArrayData(target, data.Length, data.NullCount, data.Offset, data.Buffers, children,
                                                   data.Dictionary));

    private static long Scale(A.TimeUnit from, A.TimeUnit to)
    {
        static long PerSecond(A.TimeUnit u) => u switch
        {
            A.TimeUnit.Second => 1,
            A.TimeUnit.Millisecond => 1_000,
            A.TimeUnit.Microsecond => 1_000_000,
            _ => 1_000_000_000,
        };
        long f = PerSecond(from), t = PerSecond(to);
        if (t < f)
        {
            throw new NotSupportedException($"ewiceberg: a timestamp in {from} cannot be stored in {to} without losing digits");
        }
        return t / f;
    }
}
