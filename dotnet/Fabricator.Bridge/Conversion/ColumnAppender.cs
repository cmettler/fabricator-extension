// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using Apache.Arrow;
using Apache.Arrow.Arrays;
using Apache.Arrow.Types;

namespace Fabricator.Bridge.Conversion;

/// <summary>
/// Wraps a concrete Apache.Arrow array builder behind a uniform
/// append-object / append-null / build interface, with the CLR→Arrow value
/// conversion for each supported type. One appender per result column.
/// </summary>
public sealed class ColumnAppender
{
    private readonly Action<object> _append;
    private readonly Action _appendNull;
    private readonly Func<IArrowArray> _build;

    private ColumnAppender(Action<object> append, Action appendNull, Func<IArrowArray> build)
    {
        _append = append;
        _appendNull = appendNull;
        _build = build;
    }

    public void Append(object value) => _append(value);
    public void AppendNull() => _appendNull();
    public IArrowArray Build() => _build();

    private static readonly DateTime UnixEpoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static ColumnAppender Create(IArrowType type)
    {
        if (type is VariantType)
        {
            var v = new SqlVariantAppender();
            return new ColumnAppender(v.Append, v.AppendNull, v.Build);
        }
        switch (type.TypeId)
        {
            case ArrowTypeId.Boolean:
            {
                var b = new BooleanArray.Builder();
                return new ColumnAppender(o => b.Append(Convert.ToBoolean(o)), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.UInt8:
            {
                var b = new UInt8Array.Builder();
                return new ColumnAppender(o => b.Append(Convert.ToByte(o)), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.Int16:
            {
                var b = new Int16Array.Builder();
                return new ColumnAppender(o => b.Append(Convert.ToInt16(o)), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.Int32:
            {
                var b = new Int32Array.Builder();
                return new ColumnAppender(o => b.Append(Convert.ToInt32(o)), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.Int64:
            {
                var b = new Int64Array.Builder();
                return new ColumnAppender(o => b.Append(Convert.ToInt64(o)), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.Float:
            {
                var b = new FloatArray.Builder();
                return new ColumnAppender(o => b.Append(Convert.ToSingle(o)), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.Double:
            {
                var b = new DoubleArray.Builder();
                return new ColumnAppender(o => b.Append(Convert.ToDouble(o)), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.Decimal128:
            {
                var b = new Decimal128Array.Builder((Decimal128Type)type);
                // a SqlDecimal is how a reader hands over a value beyond System.Decimal (DbDataReaderArrowStream)
                return new ColumnAppender(o =>
                {
                    if (o is System.Data.SqlTypes.SqlDecimal s)
                    {
                        b.Append(s);
                    }
                    else
                    {
                        b.Append(Convert.ToDecimal(o));
                    }
                }, () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.Date32:
            {
                var b = new Date32Array.Builder();
                return new ColumnAppender(o => b.Append(DateOnly.FromDateTime((DateTime)o)), () => b.AppendNull(),
                                          () => b.Build());
            }
            case ArrowTypeId.Time64:
            {
                var t = (Time64Type)type;
                var b = new Time64Array.Builder(t);
                // TimeSpan.Ticks are 100ns units: -> microseconds = Ticks/10; -> nanoseconds = Ticks*100
                // (time(7) maps to TIME_NS, so the 7th fractional digit survives).
                bool ns = t.Unit == TimeUnit.Nanosecond;
                return new ColumnAppender(o => b.Append(ns ? ((TimeSpan)o).Ticks * 100L : ((TimeSpan)o).Ticks / 10L),
                                          () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.Timestamp:
            {
                var b = new TimestampArray.Builder((TimestampType)type);
                return new ColumnAppender(o => b.Append(ToTimestamp(o)), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.String:
            {
                var b = new StringArray.Builder();
                return new ColumnAppender(o => b.Append(ToStringValue(o)), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.Binary:
            {
                var b = new BinaryArray.Builder();
                return new ColumnAppender(o => b.Append(((byte[])o).AsSpan()), () => b.AppendNull(), () => b.Build());
            }
            case ArrowTypeId.FixedSizedBinary:
            {
                // Only produced for uniqueidentifier (arrow.uuid, 16 bytes). A Guid is written in canonical
                // RFC-4122 (big-endian) byte order, which is what DuckDB's arrow.uuid import expects.
                var b = new FixedSizeBinaryArrayBuilder((FixedSizeBinaryType)type);
                return new ColumnAppender(o => b.Append(UuidBytes(o)), () => b.AppendNull(), () => b.Build());
            }
            default:
                throw new NotSupportedException($"Fabricator: no column appender for Arrow type {type.TypeId} ({type.Name})");
        }
    }

    private static DateTimeOffset ToTimestamp(object o) => o switch
    {
        DateTimeOffset dto => dto,
        // Treat naive SQL datetimes as UTC so the wall-clock value is preserved.
        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
        _ => new DateTimeOffset(Convert.ToDateTime(o).ToUniversalTime()),
    };

    private static string ToStringValue(object o) => o switch
    {
        string s => s,
        Guid g => g.ToString("D"),
        _ => o.ToString() ?? string.Empty,
    };

    // 16 canonical (RFC-4122, big-endian) bytes for a uniqueidentifier value -> arrow.uuid -> DuckDB UUID.
    private static byte[] UuidBytes(object o) => o switch
    {
        Guid g => g.ToByteArray(bigEndian: true),
        byte[] b => b,
        string s => Guid.Parse(s).ToByteArray(bigEndian: true),
        _ => throw new NotSupportedException($"Fabricator: cannot convert {o.GetType().Name} to a UUID"),
    };
}

/// <summary>
/// Concrete <see cref="FixedSizeBinaryArray"/> builder (Apache.Arrow only ships the abstract
/// <c>BuilderBase</c>). Used for the 16-byte <c>arrow.uuid</c> column.
/// </summary>
internal sealed class FixedSizeBinaryArrayBuilder
    : FixedSizeBinaryArray.BuilderBase<FixedSizeBinaryArray, FixedSizeBinaryArrayBuilder>
{
    public FixedSizeBinaryArrayBuilder(FixedSizeBinaryType type) : base(type, type.ByteWidth)
    {
    }

    protected override FixedSizeBinaryArray Build(ArrayData data) => new(data);
}
