namespace Nealytics.ClickHouse.Types;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;

internal static class ClickHouseEnumWriteHelpers
{
    public static Dictionary<string, long> BuildLabelMap(ClickHouseTypeDescriptor enumDescriptor, string columnName)
    {
        if (enumDescriptor.EnumValues is null || enumDescriptor.EnumValues.Count == 0)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.ProtocolError,
                $"Enum descriptor for '{columnName}' ({enumDescriptor.FullTypeName}) has no defined enum values.");
        }

        Dictionary<string, long> reverse = new(enumDescriptor.EnumValues.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<long, string> entry in enumDescriptor.EnumValues)
        {
            reverse[entry.Value] = entry.Key;
        }
        return reverse;
    }

    public static void WriteEnumLabels(
        ClickHouseWireWriter writer,
        ClickHouseTypeDescriptor targetType,
        ReadOnlySpan<string> labels,
        int rowCount,
        string columnName)
    {
        Dictionary<string, long> reverse = BuildLabelMap(targetType, columnName);
        if (targetType.Kind == ClickHouseTypeKind.Enum8)
        {
            for (int i = 0; i < rowCount; i++)
            {
                string label = labels[i] ?? throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Null Enum8 label for column '{columnName}'.");
                if (!reverse.TryGetValue(label, out long key))
                {
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.InvalidValue,
                        $"Unknown Enum8 label '{label}' for column '{columnName}' ({targetType.FullTypeName}).");
                }
                writer.WriteByte(unchecked((byte)(sbyte)key));
            }
            return;
        }

        for (int i = 0; i < rowCount; i++)
        {
            string label = labels[i] ?? throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidValue,
                $"Null Enum16 label for column '{columnName}'.");
            if (!reverse.TryGetValue(label, out long key))
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Unknown Enum16 label '{label}' for column '{columnName}' ({targetType.FullTypeName}).");
            }
            WriteInt16LE(writer, checked((short)key));
        }
    }

    public static void WriteNullableEnumLabels(
        ClickHouseWireWriter writer,
        ClickHouseTypeDescriptor targetType,
        ReadOnlySpan<string?> labels,
        int rowCount,
        string columnName,
        bool targetIsNullable)
    {
        Dictionary<string, long> reverse = BuildLabelMap(targetType, columnName);
        if (targetType.Kind == ClickHouseTypeKind.Enum8)
        {
            for (int i = 0; i < rowCount; i++)
            {
                string? label = labels[i];
                if (label is null)
                {
                    if (!targetIsNullable)
                    {
                        throw new ClickHouseException(
                            ClickHouseErrorCodes.InvalidValue,
                            $"Null Enum8 label for non-nullable column '{columnName}'.");
                    }
                    writer.WriteByte(unchecked((byte)(sbyte)DefaultEnumKey(targetType)));
                    continue;
                }
                if (!reverse.TryGetValue(label, out long key))
                {
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.InvalidValue,
                        $"Unknown Enum8 label '{label}' for column '{columnName}' ({targetType.FullTypeName}).");
                }
                writer.WriteByte(unchecked((byte)(sbyte)key));
            }
            return;
        }

        for (int i = 0; i < rowCount; i++)
        {
            string? label = labels[i];
            if (label is null)
            {
                if (!targetIsNullable)
                {
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.InvalidValue,
                        $"Null Enum16 label for non-nullable column '{columnName}'.");
                }
                WriteInt16LE(writer, checked((short)DefaultEnumKey(targetType)));
                continue;
            }
            if (!reverse.TryGetValue(label, out long key))
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Unknown Enum16 label '{label}' for column '{columnName}' ({targetType.FullTypeName}).");
            }
            WriteInt16LE(writer, checked((short)key));
        }
    }

    public static void ValidateEnumKey(ClickHouseTypeDescriptor targetType, long key, string columnName)
    {
        if (targetType.EnumValues is null || !targetType.EnumValues.ContainsKey(key))
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidValue,
                $"Enum key {key} is not defined for column '{columnName}' ({targetType.FullTypeName}).");
        }
    }

    public static void WriteInt16LE(ClickHouseWireWriter writer, short value)
    {
        Span<byte> dst = writer.GetSpan(2);
        BinaryPrimitives.WriteInt16LittleEndian(dst, value);
        writer.Advance(2);
    }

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
}

internal static class ClickHouseDateWriteHelpers
{
    public static void WriteDate(ClickHouseWireWriter writer, int daysSinceEpoch, string columnName)
    {
        if (daysSinceEpoch < 0 || daysSinceEpoch > ClickHouseTimeMath.MaxDateDays)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidValue,
                $"Date day offset {daysSinceEpoch} for column '{columnName}' is outside ClickHouse Date range [0..{ClickHouseTimeMath.MaxDateDays}].");
        }
        writer.WriteUInt16LE((ushort)daysSinceEpoch);
    }

    public static void WriteDate32(ClickHouseWireWriter writer, int daysSinceEpoch, string columnName)
    {
        if (daysSinceEpoch < ClickHouseTimeMath.MinDate32Days || daysSinceEpoch > ClickHouseTimeMath.MaxDate32Days)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidValue,
                $"Date32 day offset {daysSinceEpoch} for column '{columnName}' is outside ClickHouse Date32 range [{ClickHouseTimeMath.MinDate32Days}..{ClickHouseTimeMath.MaxDate32Days}].");
        }
        writer.WriteInt32LE(daysSinceEpoch);
    }

    public static ClickHouseTypeDescriptor UnwrapNonNullNullable(
        ClickHouseWireWriter writer,
        ClickHouseTypeDescriptor targetType,
        int rowCount)
    {
        if (targetType.Kind != ClickHouseTypeKind.Nullable)
        {
            return targetType;
        }
        for (int i = 0; i < rowCount; i++)
        {
            writer.WriteByte(0);
        }
        return targetType.Children[0];
    }
}

internal static class ClickHouseIpWriteHelpers
{
    public static void WriteIPv4(ClickHouseWireWriter writer, IPAddress address, string columnName)
    {
        IPAddress v4 = address;
        if (v4.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (!v4.IsIPv4MappedToIPv6)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"IPv6 address '{address}' for column '{columnName}' cannot be stored in ClickHouse IPv4.");
            }
            v4 = v4.MapToIPv4();
        }
        else if (v4.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidValue,
                $"Unsupported address family '{v4.AddressFamily}' for IPv4 column '{columnName}'.");
        }

        Span<byte> bytes = stackalloc byte[4];
        v4.TryWriteBytes(bytes, out _);
        writer.WriteUInt32LE(BinaryPrimitives.ReadUInt32BigEndian(bytes));
    }

    public static void WriteIPv6(ClickHouseWireWriter writer, IPAddress address, string columnName)
    {
        IPAddress v6 = address;
        if (v6.AddressFamily == AddressFamily.InterNetwork)
        {
            v6 = v6.MapToIPv6();
        }
        else if (v6.AddressFamily != AddressFamily.InterNetworkV6)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidValue,
                $"Unsupported address family '{v6.AddressFamily}' for IPv6 column '{columnName}'.");
        }

        Span<byte> dest = writer.GetSpan(16);
        v6.TryWriteBytes(dest.Slice(0, 16), out _);
        writer.Advance(16);
    }
}

internal sealed class BooleanColumnSource(string name, ReadOnlyMemory<bool> values) : TypedColumnSourceBase<bool>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<bool> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = ClickHouseDateWriteHelpers.UnwrapNonNullNullable(writer, targetType, rowCount);
        if (inner.Kind is not (ClickHouseTypeKind.Bool or ClickHouseTypeKind.UInt8))
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Bool into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++)
        {
            writer.WriteByte(span[i] ? (byte)1 : (byte)0);
        }
    }
}

internal sealed class NullableBooleanColumnSource(string name, ReadOnlyMemory<bool?> values) : TypedColumnSourceBase<bool?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<bool?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind is not (ClickHouseTypeKind.Bool or ClickHouseTypeKind.UInt8))
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Nullable<bool> into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++)
        {
            writer.WriteByte(span[i] == true ? (byte)1 : (byte)0);
        }
    }
}

internal sealed class Int8ColumnSource(string name, ReadOnlyMemory<sbyte> values) : TypedColumnSourceBase<sbyte>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<sbyte> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = ClickHouseDateWriteHelpers.UnwrapNonNullNullable(writer, targetType, rowCount);
        switch (inner.Kind)
        {
            case ClickHouseTypeKind.Int8:
                for (int i = 0; i < rowCount; i++) writer.WriteByte(unchecked((byte)span[i]));
                return;
            case ClickHouseTypeKind.Int16:
                for (int i = 0; i < rowCount; i++) ClickHouseEnumWriteHelpers.WriteInt16LE(writer, span[i]);
                return;
            case ClickHouseTypeKind.Int32:
                for (int i = 0; i < rowCount; i++) writer.WriteInt32LE(span[i]);
                return;
            case ClickHouseTypeKind.Int64:
                for (int i = 0; i < rowCount; i++) writer.WriteInt64LE(span[i]);
                return;
            case ClickHouseTypeKind.Enum8:
                for (int i = 0; i < rowCount; i++)
                {
                    ClickHouseEnumWriteHelpers.ValidateEnumKey(inner, span[i], Name);
                    writer.WriteByte(unchecked((byte)span[i]));
                }
                return;
            default:
                throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int8 into '{targetType.FullTypeName}'.");
        }
    }
}

internal sealed class NullableInt8ColumnSource(string name, ReadOnlyMemory<sbyte?> values) : TypedColumnSourceBase<sbyte?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<sbyte?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind == ClickHouseTypeKind.Int8)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(unchecked((byte)(span[i] ?? 0)));
            return;
        }
        if (inner.Kind == ClickHouseTypeKind.Enum8)
        {
            for (int i = 0; i < rowCount; i++)
            {
                if (span[i].HasValue)
                {
                    ClickHouseEnumWriteHelpers.ValidateEnumKey(inner, span[i]!.Value, Name);
                }
                writer.WriteByte(unchecked((byte)(span[i] ?? 0)));
            }
            return;
        }
        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int8? into '{targetType.FullTypeName}'.");
    }
}

internal sealed class UInt16ColumnSource(string name, ReadOnlyMemory<ushort> values) : TypedColumnSourceBase<ushort>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<ushort> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = ClickHouseDateWriteHelpers.UnwrapNonNullNullable(writer, targetType, rowCount);
        switch (inner.Kind)
        {
            case ClickHouseTypeKind.UInt16:
            case ClickHouseTypeKind.Date:
                for (int i = 0; i < rowCount; i++) writer.WriteUInt16LE(span[i]);
                return;
            case ClickHouseTypeKind.UInt32:
                for (int i = 0; i < rowCount; i++) writer.WriteUInt32LE(span[i]);
                return;
            case ClickHouseTypeKind.UInt64:
                for (int i = 0; i < rowCount; i++) writer.WriteUInt64LE(span[i]);
                return;
            case ClickHouseTypeKind.Int32:
                for (int i = 0; i < rowCount; i++) writer.WriteInt32LE(span[i]);
                return;
            case ClickHouseTypeKind.Int64:
                for (int i = 0; i < rowCount; i++) writer.WriteInt64LE(span[i]);
                return;
            default:
                throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write UInt16 into '{targetType.FullTypeName}'.");
        }
    }
}

internal sealed class Int16ColumnSource(string name, ReadOnlyMemory<short> values) : TypedColumnSourceBase<short>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<short> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = ClickHouseDateWriteHelpers.UnwrapNonNullNullable(writer, targetType, rowCount);
        switch (inner.Kind)
        {
            case ClickHouseTypeKind.Int16:
                for (int i = 0; i < rowCount; i++) ClickHouseEnumWriteHelpers.WriteInt16LE(writer, span[i]);
                return;
            case ClickHouseTypeKind.Int32:
                for (int i = 0; i < rowCount; i++) writer.WriteInt32LE(span[i]);
                return;
            case ClickHouseTypeKind.Int64:
                for (int i = 0; i < rowCount; i++) writer.WriteInt64LE(span[i]);
                return;
            case ClickHouseTypeKind.Enum16:
                for (int i = 0; i < rowCount; i++)
                {
                    ClickHouseEnumWriteHelpers.ValidateEnumKey(inner, span[i], Name);
                    ClickHouseEnumWriteHelpers.WriteInt16LE(writer, span[i]);
                }
                return;
            default:
                throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int16 into '{targetType.FullTypeName}'.");
        }
    }
}

internal sealed class DecimalColumnSource(string name, ReadOnlyMemory<decimal> values) : TypedColumnSourceBase<decimal>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<decimal> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = ClickHouseDateWriteHelpers.UnwrapNonNullNullable(writer, targetType, rowCount);
        for (int i = 0; i < rowCount; i++)
        {
            ClickHouseDecimalWriter.WriteDecimal(writer, span[i], inner);
        }
    }
}

internal sealed class NullableGuidColumnSource(string name, ReadOnlyMemory<Guid?> values) : TypedColumnSourceBase<Guid?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<Guid?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.Uuid)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Guid? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++)
        {
            writer.WriteUuid(span[i] ?? Guid.Empty);
        }
    }
}

internal sealed class DateOnlyColumnSource(string name, ReadOnlyMemory<DateOnly> values) : TypedColumnSourceBase<DateOnly>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<DateOnly> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = ClickHouseDateWriteHelpers.UnwrapNonNullNullable(writer, targetType, rowCount);
        switch (inner.Kind)
        {
            case ClickHouseTypeKind.Date:
                for (int i = 0; i < rowCount; i++)
                {
                    ClickHouseDateWriteHelpers.WriteDate(writer, ClickHouseTimeMath.DateOnlyToDays(span[i]), Name);
                }
                return;
            case ClickHouseTypeKind.Date32:
                for (int i = 0; i < rowCount; i++)
                {
                    ClickHouseDateWriteHelpers.WriteDate32(writer, ClickHouseTimeMath.DateOnlyToDays(span[i]), Name);
                }
                return;
            case ClickHouseTypeKind.DateTime:
                for (int i = 0; i < rowCount; i++)
                {
                    long seconds = (long)ClickHouseTimeMath.DateOnlyToDays(span[i]) * 86_400L;
                    writer.WriteUInt32LE(checked((uint)seconds));
                }
                return;
            case ClickHouseTypeKind.DateTime64:
            {
                int precision = inner.SizeOrPrecision;
                for (int i = 0; i < rowCount; i++)
                {
                    DateTime utc = span[i].ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                    writer.WriteInt64LE(ClickHouseTimeMath.UtcToDateTime64(utc, precision));
                }
                return;
            }
            default:
                throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write DateOnly into '{targetType.FullTypeName}'.");
        }
    }
}

internal sealed class NullableDateOnlyColumnSource(string name, ReadOnlyMemory<DateOnly?> values) : TypedColumnSourceBase<DateOnly?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<DateOnly?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        switch (inner.Kind)
        {
            case ClickHouseTypeKind.Date:
                for (int i = 0; i < rowCount; i++)
                {
                    int days = span[i].HasValue ? ClickHouseTimeMath.DateOnlyToDays(span[i]!.Value) : 0;
                    ClickHouseDateWriteHelpers.WriteDate(writer, days, Name);
                }
                return;
            case ClickHouseTypeKind.Date32:
                for (int i = 0; i < rowCount; i++)
                {
                    int days = span[i].HasValue ? ClickHouseTimeMath.DateOnlyToDays(span[i]!.Value) : 0;
                    ClickHouseDateWriteHelpers.WriteDate32(writer, days, Name);
                }
                return;
            case ClickHouseTypeKind.DateTime:
                for (int i = 0; i < rowCount; i++)
                {
                    long seconds = span[i].HasValue ? (long)ClickHouseTimeMath.DateOnlyToDays(span[i]!.Value) * 86_400L : 0L;
                    writer.WriteUInt32LE(checked((uint)seconds));
                }
                return;
            case ClickHouseTypeKind.DateTime64:
            {
                int precision = inner.SizeOrPrecision;
                for (int i = 0; i < rowCount; i++)
                {
                    DateTime utc = span[i].HasValue ? span[i]!.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) : ClickHouseTimeMath.UnixEpochUtc;
                    writer.WriteInt64LE(ClickHouseTimeMath.UtcToDateTime64(utc, precision));
                }
                return;
            }
            default:
                throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write DateOnly? into '{targetType.FullTypeName}'.");
        }
    }
}

internal sealed class NullableDateTimeColumnSource(string name, ReadOnlyMemory<DateTime?> values) : TypedColumnSourceBase<DateTime?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<DateTime?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        switch (inner.Kind)
        {
            case ClickHouseTypeKind.DateTime64:
            {
                int precision = inner.SizeOrPrecision;
                for (int i = 0; i < rowCount; i++)
                {
                    DateTime utc = span[i] ?? ClickHouseTimeMath.UnixEpochUtc;
                    writer.WriteInt64LE(ClickHouseTimeMath.UtcToDateTime64(utc, precision));
                }
                return;
            }
            case ClickHouseTypeKind.DateTime:
                for (int i = 0; i < rowCount; i++)
                {
                    long seconds = span[i].HasValue
                        ? (span[i]!.Value.ToUniversalTime().Ticks - ClickHouseTimeMath.UnixEpochUtc.Ticks) / TimeSpan.TicksPerSecond
                        : 0L;
                    writer.WriteUInt32LE(checked((uint)seconds));
                }
                return;
            case ClickHouseTypeKind.Date:
                for (int i = 0; i < rowCount; i++)
                {
                    int days = span[i].HasValue
                        ? ClickHouseTimeMath.DateOnlyToDays(DateOnly.FromDateTime(span[i]!.Value.ToUniversalTime()))
                        : 0;
                    ClickHouseDateWriteHelpers.WriteDate(writer, days, Name);
                }
                return;
            case ClickHouseTypeKind.Date32:
                for (int i = 0; i < rowCount; i++)
                {
                    int days = span[i].HasValue
                        ? ClickHouseTimeMath.DateOnlyToDays(DateOnly.FromDateTime(span[i]!.Value.ToUniversalTime()))
                        : 0;
                    ClickHouseDateWriteHelpers.WriteDate32(writer, days, Name);
                }
                return;
            default:
                throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write DateTime? into '{targetType.FullTypeName}'.");
        }
    }
}

internal sealed class IpAddressColumnSource(string name, ReadOnlyMemory<IPAddress?> values) : TypedColumnSourceBase<IPAddress?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<IPAddress?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner;
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++)
            {
                writer.WriteByte(span[i] is null ? (byte)1 : (byte)0);
            }
            inner = targetType.Children[0];
        }
        else
        {
            for (int i = 0; i < rowCount; i++)
            {
                if (span[i] is null)
                {
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.InvalidValue,
                        $"Null IPAddress encountered for non-nullable column '{Name}' ({targetType.FullTypeName}).");
                }
            }
            inner = targetType;
        }

        if (inner.Kind == ClickHouseTypeKind.IPv4)
        {
            for (int i = 0; i < rowCount; i++)
            {
                ClickHouseIpWriteHelpers.WriteIPv4(writer, span[i] ?? IPAddress.Any, Name);
            }
            return;
        }

        if (inner.Kind == ClickHouseTypeKind.IPv6)
        {
            for (int i = 0; i < rowCount; i++)
            {
                ClickHouseIpWriteHelpers.WriteIPv6(writer, span[i] ?? IPAddress.IPv6Any, Name);
            }
            return;
        }

        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write IPAddress into '{targetType.FullTypeName}'.");
    }
}

internal sealed class Int128ColumnSource(string name, ReadOnlyMemory<Int128> values) : TypedColumnSourceBase<Int128>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<Int128> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = ClickHouseDateWriteHelpers.UnwrapNonNullNullable(writer, targetType, rowCount);
        if (inner.Kind != ClickHouseTypeKind.Int128)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int128 into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++)
        {
            Span<byte> dest = writer.GetSpan(16);
            BinaryPrimitives.WriteInt128LittleEndian(dest.Slice(0, 16), span[i]);
            writer.Advance(16);
        }
    }
}

internal sealed class NullableInt128ColumnSource(string name, ReadOnlyMemory<Int128?> values) : TypedColumnSourceBase<Int128?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<Int128?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.Int128)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int128? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++)
        {
            Span<byte> dest = writer.GetSpan(16);
            BinaryPrimitives.WriteInt128LittleEndian(dest.Slice(0, 16), span[i] ?? 0);
            writer.Advance(16);
        }
    }
}

internal sealed class UInt128ColumnSource(string name, ReadOnlyMemory<UInt128> values) : TypedColumnSourceBase<UInt128>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<UInt128> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = ClickHouseDateWriteHelpers.UnwrapNonNullNullable(writer, targetType, rowCount);
        if (inner.Kind != ClickHouseTypeKind.UInt128)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write UInt128 into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++)
        {
            Span<byte> dest = writer.GetSpan(16);
            BinaryPrimitives.WriteUInt128LittleEndian(dest.Slice(0, 16), span[i]);
            writer.Advance(16);
        }
    }
}

internal sealed class NullableUInt128ColumnSource(string name, ReadOnlyMemory<UInt128?> values) : TypedColumnSourceBase<UInt128?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<UInt128?> span = Values.Span.Slice(0, rowCount);
        ClickHouseTypeDescriptor inner = NullableColumnHelpers.PrepareNullableOrThrow(writer, targetType, span, rowCount, Name);
        if (inner.Kind != ClickHouseTypeKind.UInt128)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write UInt128? into '{targetType.FullTypeName}'.");
        }
        for (int i = 0; i < rowCount; i++)
        {
            Span<byte> dest = writer.GetSpan(16);
            BinaryPrimitives.WriteUInt128LittleEndian(dest.Slice(0, 16), span[i] ?? UInt128.Zero);
            writer.Advance(16);
        }
    }
}
