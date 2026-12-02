namespace Nealytics.ClickHouse.Types;

using System;
using System.Buffers.Binary;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;

internal static class ClickHouseDecimalWriter
{
    public static void WriteDecimal(ClickHouseWireWriter writer, decimal value, ClickHouseTypeDescriptor targetType)
    {
        Int128 scaled = ScaleToInt128(value, targetType.Scale);
        switch (targetType.Kind)
        {
            case ClickHouseTypeKind.Decimal32:
                writer.WriteInt32LE(checked((int)scaled));
                break;
            case ClickHouseTypeKind.Decimal64:
                writer.WriteInt64LE(checked((long)scaled));
                break;
            case ClickHouseTypeKind.Decimal128:
            {
                Span<byte> dest = writer.GetSpan(16);
                BinaryPrimitives.WriteInt128LittleEndian(dest.Slice(0, 16), scaled);
                writer.Advance(16);
                break;
            }
            default:
                throw new ClickHouseException(
                    ClickHouseErrorCodes.TypeMismatch,
                    $"Cannot write Decimal into '{targetType.FullTypeName}'.");
        }
    }

    private static Int128 ScaleToInt128(decimal value, int targetScale)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        uint lo = (uint)bits[0];
        uint mid = (uint)bits[1];
        uint hi = (uint)bits[2];
        int flags = bits[3];
        bool isNegative = (flags & unchecked((int)0x8000_0000)) != 0;
        int currentScale = (flags >> 16) & 0x7F;

        Int128 magnitude = (Int128)(((UInt128)hi << 64) | ((UInt128)mid << 32) | lo);
        int delta = targetScale - currentScale;
        while (delta > 0)
        {
            magnitude *= 10;
            delta--;
        }
        while (delta < 0)
        {
            magnitude /= 10;
            delta++;
        }

        return isNegative ? -magnitude : magnitude;
    }
}

internal static class NullableColumnHelpers
{
    public static ClickHouseTypeDescriptor PrepareNullableOrThrow<T>(
        ClickHouseWireWriter writer,
        ClickHouseTypeDescriptor targetType,
        ReadOnlySpan<T?> values,
        int rowCount,
        string columnName) where T : struct
    {
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++)
            {
                writer.WriteByte(values[i].HasValue ? (byte)0 : (byte)1);
            }
            return targetType.Children[0];
        }

        for (int i = 0; i < rowCount; i++)
        {
            if (!values[i].HasValue)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Null value encountered for non-nullable ClickHouse column '{columnName}' ({targetType.FullTypeName}).");
            }
        }
        return targetType;
    }
}

internal sealed class NullableUInt8ColumnSource(string name, ReadOnlyMemory<byte?> values) : TypedColumnSourceBase<byte?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<byte?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind is not (ClickHouseTypeKind.UInt8 or ClickHouseTypeKind.Bool))
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Byte? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++) writer.WriteByte(span[i] ?? 0);
    }
}

internal sealed class NullableUInt16ColumnSource(string name, ReadOnlyMemory<ushort?> values) : TypedColumnSourceBase<ushort?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<ushort?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.UInt16)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write UInt16? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++) writer.WriteUInt16LE(span[i] ?? 0);
    }
}

internal sealed class NullableUInt32ColumnSource(string name, ReadOnlyMemory<uint?> values) : TypedColumnSourceBase<uint?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<uint?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.UInt32)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write UInt32? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++) writer.WriteUInt32LE(span[i] ?? 0U);
    }
}

internal sealed class NullableUInt64ColumnSource(string name, ReadOnlyMemory<ulong?> values) : TypedColumnSourceBase<ulong?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<ulong?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.UInt64)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write UInt64? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++) writer.WriteUInt64LE(span[i] ?? 0UL);
    }
}

internal sealed class NullableInt16ColumnSource(string name, ReadOnlyMemory<short?> values) : TypedColumnSourceBase<short?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<short?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.Int16)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int16? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++)
        {
            Span<byte> dst = writer.GetSpan(2);
            BinaryPrimitives.WriteInt16LittleEndian(dst, span[i] ?? 0);
            writer.Advance(2);
        }
    }
}

internal sealed class NullableInt32ColumnSource(string name, ReadOnlyMemory<int?> values) : TypedColumnSourceBase<int?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<int?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.Int32)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int32? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++) writer.WriteInt32LE(span[i] ?? 0);
    }
}

internal sealed class NullableInt64ColumnSource(string name, ReadOnlyMemory<long?> values) : TypedColumnSourceBase<long?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<long?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.Int64)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int64? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++) writer.WriteInt64LE(span[i] ?? 0L);
    }
}

internal sealed class NullableFloat32ColumnSource(string name, ReadOnlyMemory<float?> values) : TypedColumnSourceBase<float?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<float?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.Float32)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Single? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++) writer.WriteFloatLE(span[i] ?? 0F);
    }
}

internal sealed class NullableFloat64ColumnSource(string name, ReadOnlyMemory<double?> values) : TypedColumnSourceBase<double?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<double?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.Float64)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Double? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++) writer.WriteDoubleLE(span[i] ?? 0D);
    }
}

internal sealed class NullableDecimalColumnSource(string name, ReadOnlyMemory<decimal?> values) : TypedColumnSourceBase<decimal?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<decimal?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        for (int i = 0; i < rowCount; i++)
        {
            ClickHouseDecimalWriter.WriteDecimal(writer, span[i] ?? 0m, inner);
        }
    }
}

internal sealed class NullableDateTimeOffsetColumnSource(string name, ReadOnlyMemory<DateTimeOffset?> values) : TypedColumnSourceBase<DateTimeOffset?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<DateTimeOffset?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind == ClickHouseTypeKind.DateTime64)
        {
            int precision = inner.SizeOrPrecision;
            for (int i = 0; i < rowCount; i++)
            {
                DateTime utc = span[i]?.UtcDateTime ?? ClickHouseTimeMath.UnixEpochUtc;
                writer.WriteInt64LE(ClickHouseTimeMath.UtcToDateTime64(utc, precision));
            }
            return;
        }
        if (inner.Kind == ClickHouseTypeKind.DateTime)
        {
            for (int i = 0; i < rowCount; i++)
            {
                uint sec = span[i].HasValue ? checked((uint)span[i]!.Value.ToUnixTimeSeconds()) : 0U;
                writer.WriteUInt32LE(sec);
            }
            return;
        }
        if (inner.Kind == ClickHouseTypeKind.Date)
        {
            for (int i = 0; i < rowCount; i++)
            {
                int days = span[i].HasValue ? ClickHouseTimeMath.DateOnlyToDays(DateOnly.FromDateTime(span[i]!.Value.UtcDateTime)) : 0;
                ClickHouseDateWriteHelpers.WriteDate(writer, days, Name);
            }
            return;
        }
        if (inner.Kind == ClickHouseTypeKind.Date32)
        {
            for (int i = 0; i < rowCount; i++)
            {
                int days = span[i].HasValue ? ClickHouseTimeMath.DateOnlyToDays(DateOnly.FromDateTime(span[i]!.Value.UtcDateTime)) : 0;
                ClickHouseDateWriteHelpers.WriteDate32(writer, days, Name);
            }
            return;
        }
        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write DateTimeOffset? into '{targetType.FullTypeName}'.");
    }
}
