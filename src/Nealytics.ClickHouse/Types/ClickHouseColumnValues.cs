namespace Nealytics.ClickHouse.Types;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using Nealytics.ClickHouse.Exceptions;

internal interface IClickHouseColumn : IDisposable
{
    int RowCount { get; }
    bool IsNull(int row);
    object GetValue(int row);
    string GetString(int row);
    ReadOnlySpan<byte> GetUtf8Span(int row);
    long GetInt64(int row);
    ulong GetUInt64(int row);
    Int128 GetInt128(int row);
    UInt128 GetUInt128(int row);
    double GetDouble(int row);
    Guid GetGuid(int row);
    DateTime GetDateTime(int row);
    DateTimeOffset GetDateTimeOffset(int row);
    DateOnly GetDateOnly(int row);
    IPAddress GetIpAddress(int row);
    decimal GetDecimal(int row);
    bool GetBoolean(int row);
}

internal static class ClickHouseTimeMath
{
    public const int EpochDayNumber = 719_162;
    public const int MinDate32Days = -25_567;
    public const int MaxDate32Days = 120_529;
    public const int MaxDateDays = 65_535;
    public static readonly DateTime UnixEpochUtc = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly long[] ScaleDivisors =
    [
        10_000_000L,
        1_000_000L,
        100_000L,
        10_000L,
        1_000L,
        100L,
        10L,
        1L,
    ];

    public static DateOnly DaysToDateOnly(int daysSinceEpoch) =>
        DateOnly.FromDayNumber(checked(EpochDayNumber + daysSinceEpoch));

    public static int DateOnlyToDays(DateOnly date) =>
        date.DayNumber - EpochDayNumber;

    public static long ScaleTicksPerUnit(int precision)
    {
        if (precision < 0 || precision >= ScaleDivisors.Length)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.ProtocolError,
                $"DateTime64 precision {precision} is outside supported range [0..7].");
        }
        return ScaleDivisors[precision];
    }

    public static DateTime DateTime64ToUtc(long units, int precision)
    {
        long ticks;
        if (precision is >= 0 and <= 7)
        {
            ticks = checked(units * ScaleDivisors[precision]);
        }
        else if (precision == 8)
        {
            ticks = units / 10L;
        }
        else if (precision == 9)
        {
            ticks = units / 100L;
        }
        else
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.ProtocolError,
                $"DateTime64 precision {precision} is outside supported range [0..9].");
        }
        return new DateTime(checked(UnixEpochUtc.Ticks + ticks), DateTimeKind.Utc);
    }

    public static long UtcToDateTime64(DateTime utc, int precision)
    {
        long ticksSinceEpoch = utc.ToUniversalTime().Ticks - UnixEpochUtc.Ticks;
        if (precision is >= 0 and <= 7)
        {
            return ticksSinceEpoch / ScaleDivisors[precision];
        }
        if (precision == 8)
        {
            return checked(ticksSinceEpoch * 10L);
        }
        if (precision == 9)
        {
            return checked(ticksSinceEpoch * 100L);
        }
        throw new ClickHouseException(
            ClickHouseErrorCodes.ProtocolError,
            $"DateTime64 precision {precision} is outside supported range [0..9].");
    }
}

internal sealed class ClickHouseFixedColumn : IClickHouseColumn
{
    private byte[] _data;
    private readonly ClickHouseTypeDescriptor _type;
    private readonly int _elementSize;
    private readonly int _rowCount;

    public ClickHouseFixedColumn(ClickHouseTypeDescriptor type, byte[] rentedBuffer, int elementSize, int rowCount)
    {
        _type = type;
        _data = rentedBuffer;
        _elementSize = elementSize;
        _rowCount = rowCount;
    }

    public int RowCount => _rowCount;

    public bool IsNull(int row) => false;

    private ReadOnlySpan<byte> Slice(int row) => _data.AsSpan(row * _elementSize, _elementSize);

    public bool GetBoolean(int row) => _data[row] != 0;

    public long GetInt64(int row) => _type.Kind switch
    {
        ClickHouseTypeKind.Bool or ClickHouseTypeKind.UInt8 => _data[row],
        ClickHouseTypeKind.Int8 => (sbyte)_data[row],
        ClickHouseTypeKind.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int32 => BinaryPrimitives.ReadInt32LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt64 => checked((long)BinaryPrimitives.ReadUInt64LittleEndian(Slice(row))),
        ClickHouseTypeKind.Int64 => BinaryPrimitives.ReadInt64LittleEndian(Slice(row)),
        ClickHouseTypeKind.Enum8 => (sbyte)_data[row],
        ClickHouseTypeKind.Enum16 => BinaryPrimitives.ReadInt16LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int128 => checked((long)BinaryPrimitives.ReadInt128LittleEndian(Slice(row))),
        ClickHouseTypeKind.UInt128 => checked((long)BinaryPrimitives.ReadUInt128LittleEndian(Slice(row))),
        ClickHouseTypeKind.Float32 => (long)BinaryPrimitives.ReadSingleLittleEndian(Slice(row)),
        ClickHouseTypeKind.Float64 => (long)BinaryPrimitives.ReadDoubleLittleEndian(Slice(row)),
        _ => throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as Int64."),
    };

    public ulong GetUInt64(int row) => _type.Kind switch
    {
        ClickHouseTypeKind.Bool or ClickHouseTypeKind.UInt8 => _data[row],
        ClickHouseTypeKind.Int8 => checked((ulong)(sbyte)_data[row]),
        ClickHouseTypeKind.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int16 => checked((ulong)BinaryPrimitives.ReadInt16LittleEndian(Slice(row))),
        ClickHouseTypeKind.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int32 => checked((ulong)BinaryPrimitives.ReadInt32LittleEndian(Slice(row))),
        ClickHouseTypeKind.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int64 => checked((ulong)BinaryPrimitives.ReadInt64LittleEndian(Slice(row))),
        ClickHouseTypeKind.Int128 => checked((ulong)BinaryPrimitives.ReadInt128LittleEndian(Slice(row))),
        ClickHouseTypeKind.UInt128 => checked((ulong)BinaryPrimitives.ReadUInt128LittleEndian(Slice(row))),
        _ => throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as UInt64."),
    };

    public Int128 GetInt128(int row) => _type.Kind switch
    {
        ClickHouseTypeKind.Int128 => BinaryPrimitives.ReadInt128LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt128 => checked((Int128)BinaryPrimitives.ReadUInt128LittleEndian(Slice(row))),
        ClickHouseTypeKind.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(Slice(row)),
        ClickHouseTypeKind.Bool or ClickHouseTypeKind.UInt8
            or ClickHouseTypeKind.Int8 or ClickHouseTypeKind.UInt16
            or ClickHouseTypeKind.Int16 or ClickHouseTypeKind.UInt32
            or ClickHouseTypeKind.Int32 or ClickHouseTypeKind.Int64
            or ClickHouseTypeKind.Enum8 or ClickHouseTypeKind.Enum16 => GetInt64(row),
        _ => throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as Int128."),
    };

    public UInt128 GetUInt128(int row) => _type.Kind switch
    {
        ClickHouseTypeKind.UInt128 => BinaryPrimitives.ReadUInt128LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int128 => checked((UInt128)BinaryPrimitives.ReadInt128LittleEndian(Slice(row))),
        ClickHouseTypeKind.Bool or ClickHouseTypeKind.UInt8
            or ClickHouseTypeKind.Int8 or ClickHouseTypeKind.UInt16
            or ClickHouseTypeKind.Int16 or ClickHouseTypeKind.UInt32
            or ClickHouseTypeKind.Int32 or ClickHouseTypeKind.UInt64
            or ClickHouseTypeKind.Int64 => GetUInt64(row),
        _ => throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as UInt128."),
    };

    public double GetDouble(int row) => _type.Kind switch
    {
        ClickHouseTypeKind.Float32 => BinaryPrimitives.ReadSingleLittleEndian(Slice(row)),
        ClickHouseTypeKind.Float64 => BinaryPrimitives.ReadDoubleLittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int64 => BinaryPrimitives.ReadInt64LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int32 => BinaryPrimitives.ReadInt32LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt8 => _data[row],
        ClickHouseTypeKind.Int8 => (sbyte)_data[row],
        ClickHouseTypeKind.Int128 => (double)BinaryPrimitives.ReadInt128LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt128 => (double)BinaryPrimitives.ReadUInt128LittleEndian(Slice(row)),
        _ => (double)GetDecimal(row),
    };

    public decimal GetDecimal(int row)
    {
        int scale = _type.Scale;
        return _type.Kind switch
        {
            ClickHouseTypeKind.Decimal32 => BinaryPrimitives.ReadInt32LittleEndian(Slice(row)) / Pow10Decimal(scale),
            ClickHouseTypeKind.Decimal64 => BinaryPrimitives.ReadInt64LittleEndian(Slice(row)) / Pow10Decimal(scale),
            ClickHouseTypeKind.Decimal128 => Int128ToDecimal(BinaryPrimitives.ReadInt128LittleEndian(Slice(row)), (byte)scale),
            ClickHouseTypeKind.Int128 => (decimal)BinaryPrimitives.ReadInt128LittleEndian(Slice(row)),
            ClickHouseTypeKind.UInt128 => (decimal)BinaryPrimitives.ReadUInt128LittleEndian(Slice(row)),
            ClickHouseTypeKind.Float64 => (decimal)BinaryPrimitives.ReadDoubleLittleEndian(Slice(row)),
            ClickHouseTypeKind.Float32 => (decimal)BinaryPrimitives.ReadSingleLittleEndian(Slice(row)),
            _ => GetInt64(row),
        };
    }

    public Guid GetGuid(int row)
    {
        if (_type.Kind != ClickHouseTypeKind.Uuid)
        {
            throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as Guid.");
        }

        ReadOnlySpan<byte> wire = Slice(row);
        ulong first = BinaryPrimitives.ReadUInt64LittleEndian(wire.Slice(0, 8));
        ulong second = BinaryPrimitives.ReadUInt64LittleEndian(wire.Slice(8, 8));
        Span<byte> rfc = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(rfc.Slice(0, 8), first);
        BinaryPrimitives.WriteUInt64BigEndian(rfc.Slice(8, 8), second);
        return new Guid(rfc, bigEndian: true);
    }

    public DateTime GetDateTime(int row) => _type.Kind switch
    {
        ClickHouseTypeKind.Date => ClickHouseTimeMath.UnixEpochUtc.AddDays(BinaryPrimitives.ReadUInt16LittleEndian(Slice(row))),
        ClickHouseTypeKind.Date32 => ClickHouseTimeMath.UnixEpochUtc.AddDays(BinaryPrimitives.ReadInt32LittleEndian(Slice(row))),
        ClickHouseTypeKind.DateTime => ClickHouseTimeMath.UnixEpochUtc.AddSeconds(BinaryPrimitives.ReadUInt32LittleEndian(Slice(row))),
        ClickHouseTypeKind.DateTime64 => ClickHouseTimeMath.DateTime64ToUtc(BinaryPrimitives.ReadInt64LittleEndian(Slice(row)), _type.SizeOrPrecision),
        _ => throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as DateTime."),
    };

    public DateTimeOffset GetDateTimeOffset(int row) => new(GetDateTime(row), TimeSpan.Zero);

    public DateOnly GetDateOnly(int row) => _type.Kind switch
    {
        ClickHouseTypeKind.Date => ClickHouseTimeMath.DaysToDateOnly(BinaryPrimitives.ReadUInt16LittleEndian(Slice(row))),
        ClickHouseTypeKind.Date32 => ClickHouseTimeMath.DaysToDateOnly(BinaryPrimitives.ReadInt32LittleEndian(Slice(row))),
        ClickHouseTypeKind.DateTime or ClickHouseTypeKind.DateTime64 => DateOnly.FromDateTime(GetDateTime(row)),
        _ => throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as DateOnly."),
    };

    public IPAddress GetIpAddress(int row)
    {
        if (_type.Kind == ClickHouseTypeKind.IPv4)
        {
            uint hostOrder = BinaryPrimitives.ReadUInt32LittleEndian(Slice(row));
            Span<byte> ipv4Bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(ipv4Bytes, hostOrder);
            return new IPAddress(ipv4Bytes);
        }

        if (_type.Kind == ClickHouseTypeKind.IPv6)
        {
            return new IPAddress(Slice(row));
        }

        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as IPAddress.");
    }

    public string GetString(int row)
    {
        if (_type.Kind == ClickHouseTypeKind.FixedString)
        {
            ReadOnlySpan<byte> raw = Slice(row);
            int trimmedEnd = raw.Length;
            while (trimmedEnd > 0 && raw[trimmedEnd - 1] == 0)
            {
                trimmedEnd--;
            }
            return Encoding.UTF8.GetString(raw.Slice(0, trimmedEnd));
        }

        if (_type.Kind is ClickHouseTypeKind.Enum8 or ClickHouseTypeKind.Enum16 && _type.EnumValues is not null)
        {
            long key = GetInt64(row);
            if (_type.EnumValues.TryGetValue(key, out string? name))
            {
                return name;
            }
        }

        return GetValue(row).ToString() ?? string.Empty;
    }

    public ReadOnlySpan<byte> GetUtf8Span(int row)
    {
        if (_type.Kind == ClickHouseTypeKind.FixedString)
        {
            ReadOnlySpan<byte> raw = Slice(row);
            int trimmedEnd = raw.Length;
            while (trimmedEnd > 0 && raw[trimmedEnd - 1] == 0)
            {
                trimmedEnd--;
            }
            return raw.Slice(0, trimmedEnd);
        }

        throw new InvalidCastException($"Cannot read raw UTF-8 span from '{_type.FullTypeName}'.");
    }

    public object GetValue(int row) => _type.Kind switch
    {
        ClickHouseTypeKind.Bool => GetBoolean(row),
        ClickHouseTypeKind.UInt8 => _data[row],
        ClickHouseTypeKind.Int8 => (sbyte)_data[row],
        ClickHouseTypeKind.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int32 => BinaryPrimitives.ReadInt32LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int64 => BinaryPrimitives.ReadInt64LittleEndian(Slice(row)),
        ClickHouseTypeKind.Int128 => BinaryPrimitives.ReadInt128LittleEndian(Slice(row)),
        ClickHouseTypeKind.UInt128 => BinaryPrimitives.ReadUInt128LittleEndian(Slice(row)),
        ClickHouseTypeKind.Float32 => BinaryPrimitives.ReadSingleLittleEndian(Slice(row)),
        ClickHouseTypeKind.Float64 => BinaryPrimitives.ReadDoubleLittleEndian(Slice(row)),
        ClickHouseTypeKind.Uuid => GetGuid(row),
        ClickHouseTypeKind.IPv4 or ClickHouseTypeKind.IPv6 => GetIpAddress(row),
        ClickHouseTypeKind.Date or ClickHouseTypeKind.Date32 or ClickHouseTypeKind.DateTime or ClickHouseTypeKind.DateTime64 => GetDateTime(row),
        ClickHouseTypeKind.Decimal32 or ClickHouseTypeKind.Decimal64 or ClickHouseTypeKind.Decimal128 => GetDecimal(row),
        _ => GetString(row),
    };

    private static decimal Pow10Decimal(int scale)
    {
        decimal factor = 1m;
        for (int i = 0; i < scale; i++)
        {
            factor *= 10m;
        }
        return factor;
    }

    private static decimal Int128ToDecimal(Int128 raw, byte scale)
    {
        bool negative = raw < 0;
        UInt128 abs = negative ? (UInt128)(-raw) : (UInt128)raw;
        uint lo = (uint)(abs & 0xFFFFFFFFUL);
        uint mid = (uint)((abs >> 32) & 0xFFFFFFFFUL);
        uint hi = (uint)((abs >> 64) & 0xFFFFFFFFUL);
        return new decimal((int)lo, (int)mid, (int)hi, negative, scale);
    }

    public void Dispose()
    {
        byte[]? data = _data;
        if (data is not null && data.Length > 0)
        {
            _data = Array.Empty<byte>();
            ArrayPool<byte>.Shared.Return(data);
        }
    }
}

internal sealed class ClickHouseStringColumn : IClickHouseColumn
{
    private byte[] _payload;
    private int[] _offsets;
    private readonly int _rowCount;

    public ClickHouseStringColumn(byte[] rentedPayload, int[] rentedOffsets, int rowCount)
    {
        _payload = rentedPayload;
        _offsets = rentedOffsets;
        _rowCount = rowCount;
    }

    public int RowCount => _rowCount;
    public bool IsNull(int row) => false;

    public ReadOnlySpan<byte> GetUtf8Span(int row)
    {
        int start = _offsets[row];
        int len = _offsets[row + 1] - start;
        return _payload.AsSpan(start, len);
    }

    public string GetString(int row)
    {
        int start = _offsets[row];
        int len = _offsets[row + 1] - start;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(_payload.AsSpan(start, len));
    }

    public object GetValue(int row) => GetString(row);
    public long GetInt64(int row) => long.Parse(GetString(row));
    public ulong GetUInt64(int row) => ulong.Parse(GetString(row));
    public Int128 GetInt128(int row) => Int128.Parse(GetString(row), CultureInfo.InvariantCulture);
    public UInt128 GetUInt128(int row) => UInt128.Parse(GetString(row), CultureInfo.InvariantCulture);
    public double GetDouble(int row) => double.Parse(GetString(row));
    public Guid GetGuid(int row) => Guid.Parse(GetString(row));
    public DateTime GetDateTime(int row) => DateTime.Parse(GetString(row));
    public DateTimeOffset GetDateTimeOffset(int row) => DateTimeOffset.Parse(GetString(row));
    public DateOnly GetDateOnly(int row) => DateOnly.Parse(GetString(row), CultureInfo.InvariantCulture);
    public IPAddress GetIpAddress(int row) => IPAddress.Parse(GetString(row));
    public decimal GetDecimal(int row) => decimal.Parse(GetString(row));
    public bool GetBoolean(int row) => bool.Parse(GetString(row));

    public void Dispose()
    {
        byte[]? payload = _payload;
        if (payload is not null && payload.Length > 0)
        {
            _payload = Array.Empty<byte>();
            ArrayPool<byte>.Shared.Return(payload);
        }
        int[]? offsets = _offsets;
        if (offsets is not null && offsets.Length > 0)
        {
            _offsets = Array.Empty<int>();
            ArrayPool<int>.Shared.Return(offsets);
        }
    }
}

internal sealed class ClickHouseNullableColumn : IClickHouseColumn
{
    private byte[] _nullMap;
    private readonly IClickHouseColumn _inner;
    private readonly int _rowCount;

    public ClickHouseNullableColumn(byte[] rentedNullMap, IClickHouseColumn inner, int rowCount)
    {
        _nullMap = rentedNullMap;
        _inner = inner;
        _rowCount = rowCount;
    }

    public int RowCount => _rowCount;
    public bool IsNull(int row) => _nullMap[row] != 0;
    public object GetValue(int row) => IsNull(row) ? DBNull.Value : _inner.GetValue(row);
    public string GetString(int row) => _inner.GetString(row);
    public ReadOnlySpan<byte> GetUtf8Span(int row) => _inner.GetUtf8Span(row);
    public long GetInt64(int row) => _inner.GetInt64(row);
    public ulong GetUInt64(int row) => _inner.GetUInt64(row);
    public Int128 GetInt128(int row) => _inner.GetInt128(row);
    public UInt128 GetUInt128(int row) => _inner.GetUInt128(row);
    public double GetDouble(int row) => _inner.GetDouble(row);
    public Guid GetGuid(int row) => _inner.GetGuid(row);
    public DateTime GetDateTime(int row) => _inner.GetDateTime(row);
    public DateTimeOffset GetDateTimeOffset(int row) => _inner.GetDateTimeOffset(row);
    public DateOnly GetDateOnly(int row) => _inner.GetDateOnly(row);
    public IPAddress GetIpAddress(int row) => _inner.GetIpAddress(row);
    public decimal GetDecimal(int row) => _inner.GetDecimal(row);
    public bool GetBoolean(int row) => _inner.GetBoolean(row);

    public void Dispose()
    {
        _inner.Dispose();
        byte[]? nullMap = _nullMap;
        if (nullMap is not null && nullMap.Length > 0)
        {
            _nullMap = Array.Empty<byte>();
            ArrayPool<byte>.Shared.Return(nullMap);
        }
    }
}

internal sealed class ClickHouseLowCardinalityColumn : IClickHouseColumn
{
    private readonly IClickHouseColumn _dictionary;
    private readonly string?[]? _stringCache;
    private readonly bool _innerNullable;
    private int[] _indices;
    private readonly int _rowCount;

    public ClickHouseLowCardinalityColumn(IClickHouseColumn dictionary, bool innerNullable, int[] rentedIndices, int rowCount)
    {
        _dictionary = dictionary;
        _innerNullable = innerNullable;
        _indices = rentedIndices;
        _rowCount = rowCount;

        if (dictionary is ClickHouseStringColumn or ClickHouseFixedColumn or ClickHouseNullableColumn)
        {
            _stringCache = new string?[dictionary.RowCount];
            for (int i = 0; i < dictionary.RowCount; i++)
            {
                _stringCache[i] = innerNullable && i == 0 ? null : dictionary.GetString(i);
            }
        }
    }

    public int RowCount => _rowCount;
    public bool IsNull(int row) => _innerNullable && _indices[row] == 0;

    public string GetString(int row)
    {
        int idx = _indices[row];
        if (_stringCache is not null)
        {
            return _stringCache[idx] ?? string.Empty;
        }
        return _dictionary.GetString(idx);
    }

    public ReadOnlySpan<byte> GetUtf8Span(int row) => _dictionary.GetUtf8Span(_indices[row]);
    public object GetValue(int row) => IsNull(row) ? DBNull.Value : _stringCache is not null ? _stringCache[_indices[row]]! : _dictionary.GetValue(_indices[row]);
    public long GetInt64(int row) => _dictionary.GetInt64(_indices[row]);
    public ulong GetUInt64(int row) => _dictionary.GetUInt64(_indices[row]);
    public Int128 GetInt128(int row) => _dictionary.GetInt128(_indices[row]);
    public UInt128 GetUInt128(int row) => _dictionary.GetUInt128(_indices[row]);
    public double GetDouble(int row) => _dictionary.GetDouble(_indices[row]);
    public Guid GetGuid(int row) => _dictionary.GetGuid(_indices[row]);
    public DateTime GetDateTime(int row) => _dictionary.GetDateTime(_indices[row]);
    public DateTimeOffset GetDateTimeOffset(int row) => _dictionary.GetDateTimeOffset(_indices[row]);
    public DateOnly GetDateOnly(int row) => _dictionary.GetDateOnly(_indices[row]);
    public IPAddress GetIpAddress(int row) => _dictionary.GetIpAddress(_indices[row]);
    public decimal GetDecimal(int row) => _dictionary.GetDecimal(_indices[row]);
    public bool GetBoolean(int row) => _dictionary.GetBoolean(_indices[row]);

    public void Dispose()
    {
        _dictionary.Dispose();
        int[]? indices = _indices;
        if (indices is not null && indices.Length > 0)
        {
            _indices = Array.Empty<int>();
            ArrayPool<int>.Shared.Return(indices);
        }
    }
}

internal sealed class ClickHouseArrayColumn : IClickHouseColumn
{
    private ulong[] _offsets;
    private readonly IClickHouseColumn _elements;
    private readonly ClickHouseTypeKind _elementKind;
    private readonly int _rowCount;

    public ClickHouseArrayColumn(ulong[] rentedOffsets, IClickHouseColumn elements, ClickHouseTypeKind elementKind, int rowCount)
    {
        _offsets = rentedOffsets;
        _elements = elements;
        _elementKind = elementKind;
        _rowCount = rowCount;
    }

    public int RowCount => _rowCount;
    public bool IsNull(int row) => false;

    public object GetValue(int row)
    {
        int start = row == 0 ? 0 : checked((int)_offsets[row - 1]);
        int end = checked((int)_offsets[row]);
        int len = end - start;

        switch (_elementKind)
        {
            case ClickHouseTypeKind.Float64:
            {
                double[] arr = new double[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetDouble(start + i);
                return arr;
            }
            case ClickHouseTypeKind.Float32:
            {
                float[] arr = new float[len];
                for (int i = 0; i < len; i++) arr[i] = (float)_elements.GetDouble(start + i);
                return arr;
            }
            case ClickHouseTypeKind.Int64:
            {
                long[] arr = new long[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetInt64(start + i);
                return arr;
            }
            case ClickHouseTypeKind.UInt64:
            {
                ulong[] arr = new ulong[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetUInt64(start + i);
                return arr;
            }
            case ClickHouseTypeKind.Int32:
            {
                int[] arr = new int[len];
                for (int i = 0; i < len; i++) arr[i] = checked((int)_elements.GetInt64(start + i));
                return arr;
            }
            case ClickHouseTypeKind.UInt32:
            {
                uint[] arr = new uint[len];
                for (int i = 0; i < len; i++) arr[i] = checked((uint)_elements.GetUInt64(start + i));
                return arr;
            }
            case ClickHouseTypeKind.String:
            {
                string[] arr = new string[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetString(start + i);
                return arr;
            }
            case ClickHouseTypeKind.Bool:
            {
                bool[] arr = new bool[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetBoolean(start + i);
                return arr;
            }
            case ClickHouseTypeKind.UInt8:
            {
                byte[] arr = new byte[len];
                for (int i = 0; i < len; i++) arr[i] = checked((byte)_elements.GetUInt64(start + i));
                return arr;
            }
            case ClickHouseTypeKind.Int8:
            {
                sbyte[] arr = new sbyte[len];
                for (int i = 0; i < len; i++) arr[i] = checked((sbyte)_elements.GetInt64(start + i));
                return arr;
            }
            case ClickHouseTypeKind.UInt16:
            {
                ushort[] arr = new ushort[len];
                for (int i = 0; i < len; i++) arr[i] = checked((ushort)_elements.GetUInt64(start + i));
                return arr;
            }
            case ClickHouseTypeKind.Int16:
            {
                short[] arr = new short[len];
                for (int i = 0; i < len; i++) arr[i] = checked((short)_elements.GetInt64(start + i));
                return arr;
            }
            case ClickHouseTypeKind.Uuid:
            {
                Guid[] arr = new Guid[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetGuid(start + i);
                return arr;
            }
            case ClickHouseTypeKind.IPv4:
            case ClickHouseTypeKind.IPv6:
            {
                IPAddress[] arr = new IPAddress[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetIpAddress(start + i);
                return arr;
            }
            case ClickHouseTypeKind.Int128:
            {
                Int128[] arr = new Int128[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetInt128(start + i);
                return arr;
            }
            case ClickHouseTypeKind.UInt128:
            {
                UInt128[] arr = new UInt128[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetUInt128(start + i);
                return arr;
            }
            default:
            {
                object[] arr = new object[len];
                for (int i = 0; i < len; i++) arr[i] = _elements.GetValue(start + i);
                return arr;
            }
        }
    }

    public string GetString(int row) => GetValue(row).ToString() ?? string.Empty;
    public ReadOnlySpan<byte> GetUtf8Span(int row) => throw new InvalidCastException();
    public long GetInt64(int row) => throw new InvalidCastException();
    public ulong GetUInt64(int row) => throw new InvalidCastException();
    public Int128 GetInt128(int row) => throw new InvalidCastException();
    public UInt128 GetUInt128(int row) => throw new InvalidCastException();
    public double GetDouble(int row) => throw new InvalidCastException();
    public Guid GetGuid(int row) => throw new InvalidCastException();
    public DateTime GetDateTime(int row) => throw new InvalidCastException();
    public DateTimeOffset GetDateTimeOffset(int row) => throw new InvalidCastException();
    public DateOnly GetDateOnly(int row) => throw new InvalidCastException();
    public IPAddress GetIpAddress(int row) => throw new InvalidCastException();
    public decimal GetDecimal(int row) => throw new InvalidCastException();
    public bool GetBoolean(int row) => throw new InvalidCastException();

    public void Dispose()
    {
        _elements.Dispose();
        ulong[]? offsets = _offsets;
        if (offsets is not null && offsets.Length > 0)
        {
            _offsets = Array.Empty<ulong>();
            ArrayPool<ulong>.Shared.Return(offsets);
        }
    }
}

internal sealed class ClickHouseTupleColumn : IClickHouseColumn
{
    private readonly IReadOnlyList<IClickHouseColumn> _fields;
    private readonly int _rowCount;

    public ClickHouseTupleColumn(IReadOnlyList<IClickHouseColumn> fields, int rowCount)
    {
        _fields = fields;
        _rowCount = rowCount;
    }

    public int RowCount => _rowCount;
    public bool IsNull(int row) => false;

    public object GetValue(int row)
    {
        object[] values = new object[_fields.Count];
        for (int i = 0; i < _fields.Count; i++)
        {
            values[i] = _fields[i].GetValue(row);
        }
        return values;
    }

    public string GetString(int row) => $"({string.Join(", ", (object[])GetValue(row))})";
    public ReadOnlySpan<byte> GetUtf8Span(int row) => throw new InvalidCastException();
    public long GetInt64(int row) => throw new InvalidCastException();
    public ulong GetUInt64(int row) => throw new InvalidCastException();
    public Int128 GetInt128(int row) => throw new InvalidCastException();
    public UInt128 GetUInt128(int row) => throw new InvalidCastException();
    public double GetDouble(int row) => throw new InvalidCastException();
    public Guid GetGuid(int row) => throw new InvalidCastException();
    public DateTime GetDateTime(int row) => throw new InvalidCastException();
    public DateTimeOffset GetDateTimeOffset(int row) => throw new InvalidCastException();
    public DateOnly GetDateOnly(int row) => throw new InvalidCastException();
    public IPAddress GetIpAddress(int row) => throw new InvalidCastException();
    public decimal GetDecimal(int row) => throw new InvalidCastException();
    public bool GetBoolean(int row) => throw new InvalidCastException();

    public void Dispose()
    {
        for (int i = 0; i < _fields.Count; i++)
        {
            _fields[i].Dispose();
        }
    }
}

internal sealed class ClickHouseSparseColumn : IClickHouseColumn
{
    private readonly ClickHouseTypeDescriptor _type;
    private int[] _nonDefaultRows;
    private readonly int _nonDefaultCount;
    private readonly IClickHouseColumn? _values;
    private readonly int _rowCount;
    private int _cursor;

    public ClickHouseSparseColumn(
        ClickHouseTypeDescriptor type,
        int[] rentedNonDefaultRows,
        int nonDefaultCount,
        IClickHouseColumn? values,
        int rowCount)
    {
        _type = type;
        _nonDefaultRows = rentedNonDefaultRows;
        _nonDefaultCount = nonDefaultCount;
        _values = values;
        _rowCount = rowCount;
        _cursor = 0;
    }

    public int RowCount => _rowCount;

    private int FindValueIndex(int row)
    {
        if ((uint)row >= (uint)_rowCount)
        {
            throw new ArgumentOutOfRangeException(nameof(row));
        }

        if (_nonDefaultCount == 0)
        {
            return -1;
        }

        int cursor = _cursor;
        if ((uint)cursor < (uint)_nonDefaultCount)
        {
            int current = _nonDefaultRows[cursor];
            if (row == current)
            {
                return cursor;
            }
            if (row < current && (cursor == 0 || row > _nonDefaultRows[cursor - 1]))
            {
                return -1;
            }
            if (row > current)
            {
                int nextIndex = cursor + 1;
                if (nextIndex >= _nonDefaultCount)
                {
                    return -1;
                }
                int nextRow = _nonDefaultRows[nextIndex];
                if (row == nextRow)
                {
                    _cursor = nextIndex;
                    return nextIndex;
                }
                if (row < nextRow)
                {
                    return -1;
                }
            }
        }

        int idx = Array.BinarySearch(_nonDefaultRows, 0, _nonDefaultCount, row);
        if (idx >= 0)
        {
            _cursor = idx;
            return idx;
        }

        int insertion = ~idx;
        _cursor = Math.Min(_nonDefaultCount - 1, insertion);
        return -1;
    }

    private ClickHouseTypeDescriptor EffectiveType()
    {
        ClickHouseTypeDescriptor current = _type;
        if (current.Kind == ClickHouseTypeKind.LowCardinality)
        {
            current = current.Children[0];
        }
        if (current.Kind == ClickHouseTypeKind.Nullable)
        {
            current = current.Children[0];
        }
        return current;
    }

    public bool IsNull(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.IsNull(idx);
        }

        return _type.Kind == ClickHouseTypeKind.Nullable
            || (_type.Kind == ClickHouseTypeKind.LowCardinality && _type.Children[0].Kind == ClickHouseTypeKind.Nullable);
    }

    public object GetValue(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetValue(idx);
        }

        return IsNull(row) ? DBNull.Value : DefaultBoxedValue(_type);
    }

    public string GetString(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetString(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind is ClickHouseTypeKind.String or ClickHouseTypeKind.FixedString)
        {
            return string.Empty;
        }
        if (effective.Kind is ClickHouseTypeKind.Enum8 or ClickHouseTypeKind.Enum16)
        {
            long key = DefaultEnumKey(effective);
            if (effective.EnumValues is not null && effective.EnumValues.TryGetValue(key, out string? label))
            {
                return label;
            }
            return key.ToString();
        }
        if (effective.Kind == ClickHouseTypeKind.Tuple)
        {
            object[] items = (object[])DefaultBoxedValue(effective);
            return $"({string.Join(", ", items)})";
        }
        return DefaultBoxedValue(effective).ToString() ?? string.Empty;
    }

    public ReadOnlySpan<byte> GetUtf8Span(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetUtf8Span(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind is ClickHouseTypeKind.String or ClickHouseTypeKind.FixedString)
        {
            return ReadOnlySpan<byte>.Empty;
        }
        throw new InvalidCastException($"Cannot read raw UTF-8 span from '{_type.FullTypeName}'.");
    }

    public long GetInt64(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetInt64(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind is ClickHouseTypeKind.Enum8 or ClickHouseTypeKind.Enum16)
        {
            return DefaultEnumKey(effective);
        }
        if (effective.Kind is ClickHouseTypeKind.String or ClickHouseTypeKind.FixedString)
        {
            return long.Parse(string.Empty);
        }
        if (IsNumericOrBool(effective.Kind))
        {
            return 0L;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as Int64.");
    }

    public ulong GetUInt64(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetUInt64(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind is ClickHouseTypeKind.Bool
            or ClickHouseTypeKind.UInt8 or ClickHouseTypeKind.Int8
            or ClickHouseTypeKind.UInt16 or ClickHouseTypeKind.Int16
            or ClickHouseTypeKind.UInt32 or ClickHouseTypeKind.Int32
            or ClickHouseTypeKind.UInt64 or ClickHouseTypeKind.Int64
            or ClickHouseTypeKind.Int128 or ClickHouseTypeKind.UInt128)
        {
            return 0UL;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as UInt64.");
    }

    public Int128 GetInt128(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetInt128(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind is ClickHouseTypeKind.Enum8 or ClickHouseTypeKind.Enum16)
        {
            return DefaultEnumKey(effective);
        }
        if (effective.Kind is ClickHouseTypeKind.Int128 or ClickHouseTypeKind.UInt128
            || effective.Kind is ClickHouseTypeKind.Bool
            or ClickHouseTypeKind.UInt8 or ClickHouseTypeKind.Int8
            or ClickHouseTypeKind.UInt16 or ClickHouseTypeKind.Int16
            or ClickHouseTypeKind.UInt32 or ClickHouseTypeKind.Int32
            or ClickHouseTypeKind.UInt64 or ClickHouseTypeKind.Int64)
        {
            return 0;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as Int128.");
    }

    public UInt128 GetUInt128(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetUInt128(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind is ClickHouseTypeKind.Bool
            or ClickHouseTypeKind.UInt8 or ClickHouseTypeKind.Int8
            or ClickHouseTypeKind.UInt16 or ClickHouseTypeKind.Int16
            or ClickHouseTypeKind.UInt32 or ClickHouseTypeKind.Int32
            or ClickHouseTypeKind.UInt64 or ClickHouseTypeKind.Int64
            or ClickHouseTypeKind.Int128 or ClickHouseTypeKind.UInt128)
        {
            return UInt128.Zero;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as UInt128.");
    }

    public double GetDouble(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetDouble(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (IsNumericOnly(effective.Kind) || IsDecimal(effective.Kind))
        {
            return 0d;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as Double.");
    }

    public decimal GetDecimal(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetDecimal(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (IsDecimal(effective.Kind) || IsNumericOrBool(effective.Kind) || effective.Kind is ClickHouseTypeKind.Enum8 or ClickHouseTypeKind.Enum16)
        {
            return 0m;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as Decimal.");
    }

    public Guid GetGuid(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetGuid(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind == ClickHouseTypeKind.Uuid)
        {
            return Guid.Empty;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as Guid.");
    }

    public DateTime GetDateTime(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetDateTime(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind is ClickHouseTypeKind.Date
            or ClickHouseTypeKind.Date32
            or ClickHouseTypeKind.DateTime
            or ClickHouseTypeKind.DateTime64)
        {
            return ClickHouseTimeMath.UnixEpochUtc;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as DateTime.");
    }

    public DateTimeOffset GetDateTimeOffset(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetDateTimeOffset(idx);
        }

        return new DateTimeOffset(GetDateTime(row), TimeSpan.Zero);
    }

    public DateOnly GetDateOnly(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetDateOnly(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind is ClickHouseTypeKind.Date
            or ClickHouseTypeKind.Date32
            or ClickHouseTypeKind.DateTime
            or ClickHouseTypeKind.DateTime64)
        {
            return new DateOnly(1970, 1, 1);
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as DateOnly.");
    }

    public IPAddress GetIpAddress(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetIpAddress(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind == ClickHouseTypeKind.IPv4)
        {
            return IPAddress.Any;
        }
        if (effective.Kind == ClickHouseTypeKind.IPv6)
        {
            return IPAddress.IPv6Any;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as IPAddress.");
    }

    public bool GetBoolean(int row)
    {
        int idx = FindValueIndex(row);
        if (idx >= 0)
        {
            return _values!.GetBoolean(idx);
        }

        ClickHouseTypeDescriptor effective = EffectiveType();
        if (effective.Kind is ClickHouseTypeKind.Bool
            or ClickHouseTypeKind.UInt8 or ClickHouseTypeKind.Int8
            or ClickHouseTypeKind.UInt16 or ClickHouseTypeKind.Int16
            or ClickHouseTypeKind.UInt32 or ClickHouseTypeKind.Int32
            or ClickHouseTypeKind.UInt64 or ClickHouseTypeKind.Int64)
        {
            return false;
        }
        throw new InvalidCastException($"Cannot read ClickHouse column '{_type.FullTypeName}' as Boolean.");
    }

    private static bool IsNumericOrBool(ClickHouseTypeKind kind) =>
        kind == ClickHouseTypeKind.Bool || IsNumericOnly(kind);

    private static bool IsNumericOnly(ClickHouseTypeKind kind) => kind is
        ClickHouseTypeKind.UInt8 or ClickHouseTypeKind.Int8
        or ClickHouseTypeKind.UInt16 or ClickHouseTypeKind.Int16
        or ClickHouseTypeKind.UInt32 or ClickHouseTypeKind.Int32
        or ClickHouseTypeKind.UInt64 or ClickHouseTypeKind.Int64
        or ClickHouseTypeKind.Int128 or ClickHouseTypeKind.UInt128
        or ClickHouseTypeKind.Float32 or ClickHouseTypeKind.Float64;

    private static bool IsDecimal(ClickHouseTypeKind kind) => kind is
        ClickHouseTypeKind.Decimal32 or ClickHouseTypeKind.Decimal64 or ClickHouseTypeKind.Decimal128;

    private static long DefaultEnumKey(ClickHouseTypeDescriptor descriptor)
    {
        if (descriptor.EnumValues is null || descriptor.EnumValues.Count == 0 || descriptor.EnumValues.ContainsKey(0L))
        {
            return 0L;
        }

        foreach (KeyValuePair<long, string> entry in descriptor.EnumValues)
        {
            return entry.Key;
        }

        return 0L;
    }

    private static object DefaultBoxedValue(ClickHouseTypeDescriptor descriptor)
    {
        switch (descriptor.Kind)
        {
            case ClickHouseTypeKind.Bool:
                return false;
            case ClickHouseTypeKind.UInt8:
                return (byte)0;
            case ClickHouseTypeKind.Int8:
                return (sbyte)0;
            case ClickHouseTypeKind.UInt16:
                return (ushort)0;
            case ClickHouseTypeKind.Int16:
                return (short)0;
            case ClickHouseTypeKind.UInt32:
                return 0u;
            case ClickHouseTypeKind.Int32:
                return 0;
            case ClickHouseTypeKind.UInt64:
                return 0UL;
            case ClickHouseTypeKind.Int64:
                return 0L;
            case ClickHouseTypeKind.Int128:
                return (Int128)0;
            case ClickHouseTypeKind.UInt128:
                return UInt128.Zero;
            case ClickHouseTypeKind.Float32:
                return 0f;
            case ClickHouseTypeKind.Float64:
                return 0d;
            case ClickHouseTypeKind.Decimal32:
            case ClickHouseTypeKind.Decimal64:
            case ClickHouseTypeKind.Decimal128:
                return 0m;
            case ClickHouseTypeKind.Uuid:
                return Guid.Empty;
            case ClickHouseTypeKind.IPv4:
                return IPAddress.Any;
            case ClickHouseTypeKind.IPv6:
                return IPAddress.IPv6Any;
            case ClickHouseTypeKind.Date:
            case ClickHouseTypeKind.Date32:
            case ClickHouseTypeKind.DateTime:
            case ClickHouseTypeKind.DateTime64:
                return ClickHouseTimeMath.UnixEpochUtc;
            case ClickHouseTypeKind.String:
            case ClickHouseTypeKind.FixedString:
                return string.Empty;
            case ClickHouseTypeKind.Enum8:
            case ClickHouseTypeKind.Enum16:
            {
                long key = DefaultEnumKey(descriptor);
                if (descriptor.EnumValues is not null && descriptor.EnumValues.TryGetValue(key, out string? label))
                {
                    return label;
                }
                return key.ToString();
            }
            case ClickHouseTypeKind.Nullable:
                return DBNull.Value;
            case ClickHouseTypeKind.LowCardinality:
                return DefaultBoxedValue(descriptor.Children[0]);
            case ClickHouseTypeKind.Array:
                return descriptor.Children[0].Kind switch
                {
                    ClickHouseTypeKind.Float64 => Array.Empty<double>(),
                    ClickHouseTypeKind.Float32 => Array.Empty<float>(),
                    ClickHouseTypeKind.Int64 => Array.Empty<long>(),
                    ClickHouseTypeKind.UInt64 => Array.Empty<ulong>(),
                    ClickHouseTypeKind.Int32 => Array.Empty<int>(),
                    ClickHouseTypeKind.UInt32 => Array.Empty<uint>(),
                    ClickHouseTypeKind.Bool => Array.Empty<bool>(),
                    ClickHouseTypeKind.UInt8 => Array.Empty<byte>(),
                    ClickHouseTypeKind.Int8 => Array.Empty<sbyte>(),
                    ClickHouseTypeKind.UInt16 => Array.Empty<ushort>(),
                    ClickHouseTypeKind.Int16 => Array.Empty<short>(),
                    ClickHouseTypeKind.Uuid => Array.Empty<Guid>(),
                    ClickHouseTypeKind.IPv4 => Array.Empty<IPAddress>(),
                    ClickHouseTypeKind.IPv6 => Array.Empty<IPAddress>(),
                    ClickHouseTypeKind.Int128 => Array.Empty<Int128>(),
                    ClickHouseTypeKind.UInt128 => Array.Empty<UInt128>(),
                    ClickHouseTypeKind.String => Array.Empty<string>(),
                    _ => Array.Empty<object>(),
                };
            case ClickHouseTypeKind.Map:
                return Array.Empty<object>();
            case ClickHouseTypeKind.Tuple:
            {
                object[] values = new object[descriptor.Children.Count];
                for (int i = 0; i < descriptor.Children.Count; i++)
                {
                    values[i] = DefaultBoxedValue(descriptor.Children[i]);
                }
                return values;
            }
            default:
                return string.Empty;
        }
    }

    public void Dispose()
    {
        _values?.Dispose();
        int[]? rows = _nonDefaultRows;
        if (rows is not null && rows.Length > 0)
        {
            _nonDefaultRows = Array.Empty<int>();
            ArrayPool<int>.Shared.Return(rows);
        }
    }
}
