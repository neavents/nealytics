namespace Nealytics.ClickHouse.Types;

using System;
using System.Collections.Generic;
using System.Net;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;

public interface IClickHouseColumnSource
{
    string Name { get; }
    int RowCount { get; }
    internal void WritePrefix(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType);
    internal void WriteData(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount);
}

public interface IClickHouseColumnSource<T> : IClickHouseColumnSource
{
    ReadOnlyMemory<T> Values { get; }
}

internal static class ClickHouseBlockEncoder
{
    public static void WriteEmptyBlockHeader(ClickHouseWireWriter writer)
    {
        WriteBlockInfo(writer);
        writer.WriteVarUInt(0);
        writer.WriteVarUInt(0);
    }

    public static void WriteBlockInfo(ClickHouseWireWriter writer)
    {
        writer.WriteVarUInt(1);
        writer.WriteByte(0);
        writer.WriteVarUInt(2);
        writer.WriteInt32LE(-1);
        writer.WriteVarUInt(0);
    }

    public static void WriteDataBlock(
        ClickHouseWireWriter writer,
        IReadOnlyList<ClickHouseColumnSchema> serverColumns,
        IReadOnlyDictionary<string, IClickHouseColumnSource> sources,
        int rowCount,
        ulong protocolRevision)
    {
        WriteBlockInfo(writer);
        writer.WriteVarUInt((ulong)serverColumns.Count);
        writer.WriteVarUInt((ulong)rowCount);

        for (int i = 0; i < serverColumns.Count; i++)
        {
            ClickHouseColumnSchema schema = serverColumns[i];
            if (!sources.TryGetValue(schema.Name, out IClickHouseColumnSource? source))
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Missing column '{schema.Name}' for ClickHouse insert block.");
            }

            if (source.RowCount < rowCount)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Column '{schema.Name}' has {source.RowCount} rows, expected {rowCount}.");
            }

            writer.WriteString(schema.Name);
            writer.WriteString(schema.RawType);
            if (protocolRevision >= ClickHouseProtocolRevision.WithCustomSerialization)
            {
                writer.WriteByte(0);
            }

            if (rowCount > 0)
            {
                source.WritePrefix(writer, schema.Descriptor);
                source.WriteData(writer, schema.Descriptor, rowCount);
            }
        }
    }

    internal static IClickHouseColumnSource WrapRawValue(string name, object? raw, int rowCount) =>
        raw switch
        {
            IClickHouseColumnSource custom => custom,
            ArraySegment<Guid> seg => ClickHouseColumnSources.Uuid(name, seg),
            Guid[] arr when arr.GetType() == typeof(Guid[]) => ClickHouseColumnSources.Uuid(name, arr),
            ArraySegment<Guid?> seg => ClickHouseColumnSources.NullableGuid(name, seg),
            Guid?[] arr when arr.GetType() == typeof(Guid?[]) => ClickHouseColumnSources.NullableGuid(name, arr),
            ArraySegment<string?> seg => ClickHouseColumnSources.NullableString(name, seg),
            string?[] arr => ClickHouseColumnSources.NullableString(name, arr),
            ArraySegment<bool> seg => ClickHouseColumnSources.Boolean(name, seg),
            bool[] arr when arr.GetType() == typeof(bool[]) => ClickHouseColumnSources.Boolean(name, arr),
            ArraySegment<bool?> seg => ClickHouseColumnSources.NullableBoolean(name, seg),
            bool?[] arr => ClickHouseColumnSources.NullableBoolean(name, arr),
            ArraySegment<byte> seg => ClickHouseColumnSources.UInt8(name, seg),
            byte[] arr when arr.GetType() == typeof(byte[]) => ClickHouseColumnSources.UInt8(name, arr),
            ArraySegment<sbyte> seg => ClickHouseColumnSources.Int8(name, seg),
            sbyte[] arr when arr.GetType() == typeof(sbyte[]) => ClickHouseColumnSources.Int8(name, arr),
            ArraySegment<ushort> seg => ClickHouseColumnSources.UInt16(name, seg),
            ushort[] arr when arr.GetType() == typeof(ushort[]) => ClickHouseColumnSources.UInt16(name, arr),
            ArraySegment<short> seg => ClickHouseColumnSources.Int16(name, seg),
            short[] arr when arr.GetType() == typeof(short[]) => ClickHouseColumnSources.Int16(name, arr),
            ArraySegment<uint> seg => ClickHouseColumnSources.UInt32(name, seg),
            uint[] arr when arr.GetType() == typeof(uint[]) => ClickHouseColumnSources.UInt32(name, arr),
            ArraySegment<int> seg => ClickHouseColumnSources.Int32(name, seg),
            int[] arr when arr.GetType() == typeof(int[]) => ClickHouseColumnSources.Int32(name, arr),
            ArraySegment<long> seg => ClickHouseColumnSources.Int64(name, seg),
            long[] arr when arr.GetType() == typeof(long[]) => ClickHouseColumnSources.Int64(name, arr),
            ArraySegment<ulong> seg => ClickHouseColumnSources.UInt64(name, seg),
            ulong[] arr when arr.GetType() == typeof(ulong[]) => ClickHouseColumnSources.UInt64(name, arr),
            ArraySegment<Int128> seg => ClickHouseColumnSources.Int128(name, seg),
            Int128[] arr when arr.GetType() == typeof(Int128[]) => ClickHouseColumnSources.Int128(name, arr),
            ArraySegment<UInt128> seg => ClickHouseColumnSources.UInt128(name, seg),
            UInt128[] arr when arr.GetType() == typeof(UInt128[]) => ClickHouseColumnSources.UInt128(name, arr),
            ArraySegment<double> seg => ClickHouseColumnSources.Float64(name, seg),
            double[] arr => ClickHouseColumnSources.Float64(name, arr),
            ArraySegment<float> seg => ClickHouseColumnSources.Float32(name, seg),
            float[] arr => ClickHouseColumnSources.Float32(name, arr),
            ArraySegment<decimal> seg => ClickHouseColumnSources.Decimal(name, seg),
            decimal[] arr => ClickHouseColumnSources.Decimal(name, arr),
            ArraySegment<byte?> seg => ClickHouseColumnSources.NullableUInt8(name, seg),
            byte?[] arr => ClickHouseColumnSources.NullableUInt8(name, arr),
            ArraySegment<sbyte?> seg => ClickHouseColumnSources.NullableInt8(name, seg),
            sbyte?[] arr => ClickHouseColumnSources.NullableInt8(name, arr),
            ArraySegment<ushort?> seg => ClickHouseColumnSources.NullableUInt16(name, seg),
            ushort?[] arr => ClickHouseColumnSources.NullableUInt16(name, arr),
            ArraySegment<uint?> seg => ClickHouseColumnSources.NullableUInt32(name, seg),
            uint?[] arr => ClickHouseColumnSources.NullableUInt32(name, arr),
            ArraySegment<ulong?> seg => ClickHouseColumnSources.NullableUInt64(name, seg),
            ulong?[] arr => ClickHouseColumnSources.NullableUInt64(name, arr),
            ArraySegment<short?> seg => ClickHouseColumnSources.NullableInt16(name, seg),
            short?[] arr => ClickHouseColumnSources.NullableInt16(name, arr),
            ArraySegment<int?> seg => ClickHouseColumnSources.NullableInt32(name, seg),
            int?[] arr => ClickHouseColumnSources.NullableInt32(name, arr),
            ArraySegment<long?> seg => ClickHouseColumnSources.NullableInt64(name, seg),
            long?[] arr => ClickHouseColumnSources.NullableInt64(name, arr),
            ArraySegment<Int128?> seg => ClickHouseColumnSources.NullableInt128(name, seg),
            Int128?[] arr => ClickHouseColumnSources.NullableInt128(name, arr),
            ArraySegment<UInt128?> seg => ClickHouseColumnSources.NullableUInt128(name, seg),
            UInt128?[] arr => ClickHouseColumnSources.NullableUInt128(name, arr),
            ArraySegment<float?> seg => ClickHouseColumnSources.NullableFloat32(name, seg),
            float?[] arr => ClickHouseColumnSources.NullableFloat32(name, arr),
            ArraySegment<double?> seg => ClickHouseColumnSources.NullableFloat64(name, seg),
            double?[] arr => ClickHouseColumnSources.NullableFloat64(name, arr),
            ArraySegment<decimal?> seg => ClickHouseColumnSources.NullableDecimal(name, seg),
            decimal?[] arr => ClickHouseColumnSources.NullableDecimal(name, arr),
            ArraySegment<DateOnly> seg => ClickHouseColumnSources.DateOnly(name, seg),
            DateOnly[] arr => ClickHouseColumnSources.DateOnly(name, arr),
            ArraySegment<DateOnly?> seg => ClickHouseColumnSources.NullableDateOnly(name, seg),
            DateOnly?[] arr => ClickHouseColumnSources.NullableDateOnly(name, arr),
            ArraySegment<DateTimeOffset> seg => ClickHouseColumnSources.DateTimeOffset(name, seg),
            DateTimeOffset[] arr => ClickHouseColumnSources.DateTimeOffset(name, arr),
            ArraySegment<DateTimeOffset?> seg => ClickHouseColumnSources.NullableDateTimeOffset(name, seg),
            DateTimeOffset?[] arr => ClickHouseColumnSources.NullableDateTimeOffset(name, arr),
            ArraySegment<DateTime> seg => ClickHouseColumnSources.DateTime(name, seg),
            DateTime[] arr => ClickHouseColumnSources.DateTime(name, arr),
            ArraySegment<DateTime?> seg => ClickHouseColumnSources.NullableDateTime(name, seg),
            DateTime?[] arr => ClickHouseColumnSources.NullableDateTime(name, arr),
            ArraySegment<IPAddress?> seg => ClickHouseColumnSources.IpAddress(name, seg),
            IPAddress?[] arr => ClickHouseColumnSources.IpAddress(name, arr),
            int[]?[] arr => ClickHouseColumnSources.Array(name, arr, ClickHouseColumnSources.Int32),
            long[]?[] arr => ClickHouseColumnSources.Array(name, arr, ClickHouseColumnSources.Int64),
            ulong[]?[] arr => ClickHouseColumnSources.Array(name, arr, ClickHouseColumnSources.UInt64),
            double[]?[] arr => ClickHouseColumnSources.Array(name, arr, ClickHouseColumnSources.Float64),
            float[]?[] arr => ClickHouseColumnSources.Array(name, arr, ClickHouseColumnSources.Float32),
            string[]?[] arr => ClickHouseColumnSources.Array(name, arr, ClickHouseColumnSources.String),
            Guid[]?[] arr => ClickHouseColumnSources.Array(name, arr, ClickHouseColumnSources.Uuid),
            IReadOnlyDictionary<string, string>?[] arr => ClickHouseColumnSources.Map(name, arr, ClickHouseColumnSources.String, ClickHouseColumnSources.String),
            IReadOnlyDictionary<string, long>?[] arr => ClickHouseColumnSources.Map(name, arr, ClickHouseColumnSources.String, ClickHouseColumnSources.Int64),
            IReadOnlyDictionary<string, double>?[] arr => ClickHouseColumnSources.Map(name, arr, ClickHouseColumnSources.String, ClickHouseColumnSources.Float64),
            _ => throw new ClickHouseException(
                ClickHouseErrorCodes.TypeMismatch,
                $"Unsupported column value type '{raw?.GetType().Name ?? "null"}' for column '{name}'."),
        };
}

public static class ClickHouseColumnSources
{
    public static IClickHouseColumnSource<Guid> Uuid(string name, ReadOnlyMemory<Guid> values) =>
        new GuidColumnSource(name, values);

    public static IClickHouseColumnSource<Guid?> NullableGuid(string name, ReadOnlyMemory<Guid?> values) =>
        new NullableGuidColumnSource(name, values);

    public static IClickHouseColumnSource<string> String(string name, ReadOnlyMemory<string> values) =>
        new StringColumnSource(name, values);

    public static IClickHouseColumnSource<string?> NullableString(string name, ReadOnlyMemory<string?> values) =>
        new NullableStringColumnSource(name, values);

    public static IClickHouseColumnSource<bool> Boolean(string name, ReadOnlyMemory<bool> values) =>
        new BooleanColumnSource(name, values);

    public static IClickHouseColumnSource<bool?> NullableBoolean(string name, ReadOnlyMemory<bool?> values) =>
        new NullableBooleanColumnSource(name, values);

    public static IClickHouseColumnSource<byte> UInt8(string name, ReadOnlyMemory<byte> values) =>
        new UInt8ColumnSource(name, values);

    public static IClickHouseColumnSource<sbyte> Int8(string name, ReadOnlyMemory<sbyte> values) =>
        new Int8ColumnSource(name, values);

    public static IClickHouseColumnSource<ushort> UInt16(string name, ReadOnlyMemory<ushort> values) =>
        new UInt16ColumnSource(name, values);

    public static IClickHouseColumnSource<short> Int16(string name, ReadOnlyMemory<short> values) =>
        new Int16ColumnSource(name, values);

    public static IClickHouseColumnSource<uint> UInt32(string name, ReadOnlyMemory<uint> values) =>
        new UInt32ColumnSource(name, values);

    public static IClickHouseColumnSource<int> Int32(string name, ReadOnlyMemory<int> values) =>
        new Int32ColumnSource(name, values);

    public static IClickHouseColumnSource<long> Int64(string name, ReadOnlyMemory<long> values) =>
        new Int64ColumnSource(name, values);

    public static IClickHouseColumnSource<ulong> UInt64(string name, ReadOnlyMemory<ulong> values) =>
        new UInt64ColumnSource(name, values);

    public static IClickHouseColumnSource<Int128> Int128(string name, ReadOnlyMemory<Int128> values) =>
        new Int128ColumnSource(name, values);

    public static IClickHouseColumnSource<UInt128> UInt128(string name, ReadOnlyMemory<UInt128> values) =>
        new UInt128ColumnSource(name, values);

    public static IClickHouseColumnSource<float> Float32(string name, ReadOnlyMemory<float> values) =>
        new Float32ColumnSource(name, values);

    public static IClickHouseColumnSource<double> Float64(string name, ReadOnlyMemory<double> values) =>
        new Float64ColumnSource(name, values);

    public static IClickHouseColumnSource<decimal> Decimal(string name, ReadOnlyMemory<decimal> values) =>
        new DecimalColumnSource(name, values);

    public static IClickHouseColumnSource<DateOnly> DateOnly(string name, ReadOnlyMemory<DateOnly> values) =>
        new DateOnlyColumnSource(name, values);

    public static IClickHouseColumnSource<DateOnly?> NullableDateOnly(string name, ReadOnlyMemory<DateOnly?> values) =>
        new NullableDateOnlyColumnSource(name, values);

    public static IClickHouseColumnSource<DateTimeOffset> DateTimeOffset(string name, ReadOnlyMemory<DateTimeOffset> values) =>
        new DateTimeOffsetColumnSource(name, values);

    public static IClickHouseColumnSource<DateTime> DateTime(string name, ReadOnlyMemory<DateTime> values) =>
        new DateTimeColumnSource(name, values);

    public static IClickHouseColumnSource<DateTime?> NullableDateTime(string name, ReadOnlyMemory<DateTime?> values) =>
        new NullableDateTimeColumnSource(name, values);

    public static IClickHouseColumnSource<IPAddress?> IpAddress(string name, ReadOnlyMemory<IPAddress?> values) =>
        new IpAddressColumnSource(name, values);

    public static IClickHouseColumnSource<byte?> NullableUInt8(string name, ReadOnlyMemory<byte?> values) =>
        new NullableUInt8ColumnSource(name, values);

    public static IClickHouseColumnSource<sbyte?> NullableInt8(string name, ReadOnlyMemory<sbyte?> values) =>
        new NullableInt8ColumnSource(name, values);

    public static IClickHouseColumnSource<ushort?> NullableUInt16(string name, ReadOnlyMemory<ushort?> values) =>
        new NullableUInt16ColumnSource(name, values);

    public static IClickHouseColumnSource<uint?> NullableUInt32(string name, ReadOnlyMemory<uint?> values) =>
        new NullableUInt32ColumnSource(name, values);

    public static IClickHouseColumnSource<ulong?> NullableUInt64(string name, ReadOnlyMemory<ulong?> values) =>
        new NullableUInt64ColumnSource(name, values);

    public static IClickHouseColumnSource<short?> NullableInt16(string name, ReadOnlyMemory<short?> values) =>
        new NullableInt16ColumnSource(name, values);

    public static IClickHouseColumnSource<int?> NullableInt32(string name, ReadOnlyMemory<int?> values) =>
        new NullableInt32ColumnSource(name, values);

    public static IClickHouseColumnSource<long?> NullableInt64(string name, ReadOnlyMemory<long?> values) =>
        new NullableInt64ColumnSource(name, values);

    public static IClickHouseColumnSource<Int128?> NullableInt128(string name, ReadOnlyMemory<Int128?> values) =>
        new NullableInt128ColumnSource(name, values);

    public static IClickHouseColumnSource<UInt128?> NullableUInt128(string name, ReadOnlyMemory<UInt128?> values) =>
        new NullableUInt128ColumnSource(name, values);

    public static IClickHouseColumnSource<float?> NullableFloat32(string name, ReadOnlyMemory<float?> values) =>
        new NullableFloat32ColumnSource(name, values);

    public static IClickHouseColumnSource<double?> NullableFloat64(string name, ReadOnlyMemory<double?> values) =>
        new NullableFloat64ColumnSource(name, values);

    public static IClickHouseColumnSource<decimal?> NullableDecimal(string name, ReadOnlyMemory<decimal?> values) =>
        new NullableDecimalColumnSource(name, values);

    public static IClickHouseColumnSource<DateTimeOffset?> NullableDateTimeOffset(string name, ReadOnlyMemory<DateTimeOffset?> values) =>
        new NullableDateTimeOffsetColumnSource(name, values);

    public static IClickHouseColumnSource ArrayFromOffsets(
        string name,
        ReadOnlyMemory<ulong> cumulativeOffsets,
        IClickHouseColumnSource elements) =>
        new ArrayColumnSource(name, cumulativeOffsets, elements);

    public static IClickHouseColumnSource Array<T>(
        string name,
        IReadOnlyList<T[]?> rows,
        Func<string, ReadOnlyMemory<T>, IClickHouseColumnSource> elementFactory)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(elementFactory);

        ulong[] offsets = new ulong[rows.Count];
        int total = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            T[]? row = rows[i];
            if (row is not null)
            {
                total = checked(total + row.Length);
            }
            offsets[i] = (ulong)total;
        }

        T[] flat = total == 0 ? System.Array.Empty<T>() : new T[total];
        int pos = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            T[]? row = rows[i];
            if (row is { Length: > 0 })
            {
                row.AsSpan().CopyTo(flat.AsSpan(pos));
                pos += row.Length;
            }
        }

        return new ArrayColumnSource(name, offsets, elementFactory(name, flat));
    }

    public static IClickHouseColumnSource MapFromOffsets(
        string name,
        ReadOnlyMemory<ulong> cumulativeOffsets,
        IClickHouseColumnSource keys,
        IClickHouseColumnSource values) =>
        new MapColumnSource(name, cumulativeOffsets, keys, values);

    public static IClickHouseColumnSource Map<TKey, TValue>(
        string name,
        IReadOnlyList<IReadOnlyDictionary<TKey, TValue>?> rows,
        Func<string, ReadOnlyMemory<TKey>, IClickHouseColumnSource> keyFactory,
        Func<string, ReadOnlyMemory<TValue>, IClickHouseColumnSource> valueFactory)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(keyFactory);
        ArgumentNullException.ThrowIfNull(valueFactory);

        ulong[] offsets = new ulong[rows.Count];
        int total = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            IReadOnlyDictionary<TKey, TValue>? row = rows[i];
            if (row is not null)
            {
                total = checked(total + row.Count);
            }
            offsets[i] = (ulong)total;
        }

        TKey[] flatKeys = total == 0 ? System.Array.Empty<TKey>() : new TKey[total];
        TValue[] flatValues = total == 0 ? System.Array.Empty<TValue>() : new TValue[total];
        int pos = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            IReadOnlyDictionary<TKey, TValue>? row = rows[i];
            if (row is null)
            {
                continue;
            }
            foreach (KeyValuePair<TKey, TValue> pair in row)
            {
                flatKeys[pos] = pair.Key;
                flatValues[pos] = pair.Value;
                pos++;
            }
        }

        return new MapColumnSource(name, offsets, keyFactory(name, flatKeys), valueFactory(name, flatValues));
    }

    public static IClickHouseColumnSource Tuple(string name, params IClickHouseColumnSource[] fields) =>
        new TupleColumnSource(name, fields);
}

internal abstract class ColumnSourceBase(string name, int rowCount) : IClickHouseColumnSource
{
    public string Name { get; } = name;
    public int RowCount { get; } = rowCount;

    void IClickHouseColumnSource.WritePrefix(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType)
    {
        if (targetType.Kind == ClickHouseTypeKind.LowCardinality)
        {
            writer.WriteInt64LE(1L);
        }
    }

    void IClickHouseColumnSource.WriteData(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount) =>
        WriteDataCore(writer, targetType, rowCount);

    protected abstract void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount);
}

internal abstract class TypedColumnSourceBase<T>(string name, ReadOnlyMemory<T> values)
    : ColumnSourceBase(name, values.Length), IClickHouseColumnSource<T>
{
    public ReadOnlyMemory<T> Values => values;
}

internal sealed class GuidColumnSource(string name, ReadOnlyMemory<Guid> values)
    : TypedColumnSourceBase<Guid>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ClickHouseTypeDescriptor unwrapped = UnwrapNullable(writer, targetType, rowCount);
        if (unwrapped.Kind != ClickHouseTypeKind.Uuid)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Column '{Name}' expects UUID, got '{targetType.FullTypeName}'.");
        }

        ReadOnlySpan<Guid> span = Values.Span;
        for (int i = 0; i < rowCount; i++)
        {
            writer.WriteUuid(span[i]);
        }
    }

    private static ClickHouseTypeDescriptor UnwrapNullable(ClickHouseWireWriter writer, ClickHouseTypeDescriptor t, int rowCount)
    {
        if (t.Kind != ClickHouseTypeKind.Nullable)
        {
            return t;
        }
        for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
        return t.Children[0];
    }
}

internal sealed class StringColumnSource(string name, ReadOnlyMemory<string> values)
    : TypedColumnSourceBase<string>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<string> span = Values.Span;
        if (targetType.Kind == ClickHouseTypeKind.LowCardinality)
        {
            LowCardinalityStringEncoder.Write(writer, targetType.Children[0], span, rowCount);
            return;
        }

        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }

        if (targetType.Kind == ClickHouseTypeKind.FixedString)
        {
            WriteFixedStrings(writer, Name, targetType.SizeOrPrecision, span, rowCount);
            return;
        }

        if (targetType.Kind is ClickHouseTypeKind.Enum8 or ClickHouseTypeKind.Enum16)
        {
            ClickHouseEnumWriteHelpers.WriteEnumLabels(writer, targetType, span, rowCount, Name);
            return;
        }

        if (targetType.Kind != ClickHouseTypeKind.String)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Column '{Name}' cannot write String into '{targetType.FullTypeName}'.");
        }

        for (int i = 0; i < rowCount; i++)
        {
            writer.WriteString(span[i]);
        }
    }

    internal static void WriteFixedStrings(
        ClickHouseWireWriter writer,
        string columnName,
        int fixedWidth,
        ReadOnlySpan<string> values,
        int rowCount)
    {
        Span<byte> scratch = fixedWidth <= 256 ? stackalloc byte[fixedWidth] : new byte[fixedWidth];
        for (int i = 0; i < rowCount; i++)
        {
            WriteFixedStringValue(writer, columnName, values[i], scratch);
        }
    }

    internal static void WriteNullableFixedStrings(
        ClickHouseWireWriter writer,
        string columnName,
        int fixedWidth,
        ReadOnlySpan<string?> values,
        int rowCount)
    {
        Span<byte> scratch = fixedWidth <= 256 ? stackalloc byte[fixedWidth] : new byte[fixedWidth];
        for (int i = 0; i < rowCount; i++)
        {
            WriteFixedStringValue(writer, columnName, values[i], scratch);
        }
    }

    private static void WriteFixedStringValue(
        ClickHouseWireWriter writer,
        string columnName,
        string? value,
        Span<byte> scratch)
    {
        scratch.Clear();
        if (!string.IsNullOrEmpty(value))
        {
            int byteCount = System.Text.Encoding.UTF8.GetByteCount(value);
            if (byteCount > scratch.Length)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Value for FixedString({scratch.Length}) column '{columnName}' is {byteCount} UTF-8 bytes, exceeding {scratch.Length}.");
            }
            System.Text.Encoding.UTF8.GetBytes(value, scratch);
        }
        writer.WriteBytes(scratch);
    }
}

internal sealed class NullableStringColumnSource(string name, ReadOnlyMemory<string?> values)
    : TypedColumnSourceBase<string?>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<string?> span = Values.Span;
        if (targetType.Kind == ClickHouseTypeKind.LowCardinality)
        {
            LowCardinalityStringEncoder.WriteNullable(writer, targetType.Children[0], span, rowCount);
            return;
        }

        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++)
            {
                writer.WriteByte(span[i] is null ? (byte)1 : (byte)0);
            }
            ClickHouseTypeDescriptor inner = targetType.Children[0];
            if (inner.Kind == ClickHouseTypeKind.String)
            {
                for (int i = 0; i < rowCount; i++)
                {
                    writer.WriteString(span[i] ?? string.Empty);
                }
                return;
            }
            if (inner.Kind == ClickHouseTypeKind.FixedString)
            {
                StringColumnSource.WriteNullableFixedStrings(writer, Name, inner.SizeOrPrecision, span, rowCount);
                return;
            }
            if (inner.Kind is ClickHouseTypeKind.Enum8 or ClickHouseTypeKind.Enum16)
            {
                ClickHouseEnumWriteHelpers.WriteNullableEnumLabels(writer, inner, span, rowCount, Name, targetIsNullable: true);
                return;
            }
        }

        if (targetType.Kind == ClickHouseTypeKind.FixedString)
        {
            StringColumnSource.WriteNullableFixedStrings(writer, Name, targetType.SizeOrPrecision, span, rowCount);
            return;
        }

        if (targetType.Kind is ClickHouseTypeKind.Enum8 or ClickHouseTypeKind.Enum16)
        {
            ClickHouseEnumWriteHelpers.WriteNullableEnumLabels(writer, targetType, span, rowCount, Name, targetIsNullable: false);
            return;
        }

        if (targetType.Kind == ClickHouseTypeKind.String)
        {
            for (int i = 0; i < rowCount; i++)
            {
                writer.WriteString(span[i] ?? string.Empty);
            }
            return;
        }

        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Column '{Name}' cannot write Nullable<string> into '{targetType.FullTypeName}'.");
    }
}

internal static class LowCardinalityStringEncoder
{
    private const long BaseFlags = 512L | 1024L;

    public static void Write(
        ClickHouseWireWriter writer,
        ClickHouseTypeDescriptor innerType,
        ReadOnlySpan<string> values,
        int rowCount)
    {
        if (innerType.Kind == ClickHouseTypeKind.Nullable)
        {
            WriteNullableFromNonNull(writer, values, rowCount);
            return;
        }

        List<string> dict = new(Math.Min(rowCount, 64)) { string.Empty };
        Dictionary<string, int> lookup = new(StringComparer.Ordinal) { [string.Empty] = 0 };
        int[] indices = System.Buffers.ArrayPool<int>.Shared.Rent(rowCount);
        try
        {
            string? lastValue = null;
            int lastIdx = 0;

            for (int i = 0; i < rowCount; i++)
            {
                string val = values[i] ?? string.Empty;
                if (ReferenceEquals(val, lastValue))
                {
                    indices[i] = lastIdx;
                    continue;
                }

                if (!lookup.TryGetValue(val, out int idx))
                {
                    idx = dict.Count;
                    dict.Add(val);
                    lookup[val] = idx;
                }
                indices[i] = idx;
                lastValue = val;
                lastIdx = idx;
            }

            WriteEncodedDictionaryAndIndices(writer, dict, indices, rowCount);
        }
        finally
        {
            System.Buffers.ArrayPool<int>.Shared.Return(indices);
        }
    }

    private static void WriteNullableFromNonNull(ClickHouseWireWriter writer, ReadOnlySpan<string> values, int rowCount)
    {
        List<string> dict = new(Math.Min(rowCount, 64)) { string.Empty };
        Dictionary<string, int> lookup = new(StringComparer.Ordinal);
        int[] indices = System.Buffers.ArrayPool<int>.Shared.Rent(rowCount);
        try
        {
            for (int i = 0; i < rowCount; i++)
            {
                string? val = values[i];
                if (val is null)
                {
                    indices[i] = 0;
                    continue;
                }
                if (!lookup.TryGetValue(val, out int idx))
                {
                    idx = dict.Count;
                    dict.Add(val);
                    lookup[val] = idx;
                }
                indices[i] = idx;
            }
            WriteEncodedDictionaryAndIndices(writer, dict, indices, rowCount);
        }
        finally
        {
            System.Buffers.ArrayPool<int>.Shared.Return(indices);
        }
    }

    public static void WriteNullable(
        ClickHouseWireWriter writer,
        ClickHouseTypeDescriptor innerType,
        ReadOnlySpan<string?> values,
        int rowCount)
    {
        bool innerNullable = innerType.Kind == ClickHouseTypeKind.Nullable;
        List<string> dict = new(Math.Min(rowCount, 64)) { string.Empty };
        Dictionary<string, int> lookup = innerNullable
            ? new(StringComparer.Ordinal)
            : new(StringComparer.Ordinal) { [string.Empty] = 0 };
        int[] indices = System.Buffers.ArrayPool<int>.Shared.Rent(rowCount);
        try
        {
            for (int i = 0; i < rowCount; i++)
            {
                string? val = values[i];
                if (val is null)
                {
                    indices[i] = 0;
                    continue;
                }
                if (!lookup.TryGetValue(val, out int idx))
                {
                    idx = dict.Count;
                    dict.Add(val);
                    lookup[val] = idx;
                }
                indices[i] = idx;
            }
            WriteEncodedDictionaryAndIndices(writer, dict, indices, rowCount);
        }
        finally
        {
            System.Buffers.ArrayPool<int>.Shared.Return(indices);
        }
    }

    private static void WriteEncodedDictionaryAndIndices(
        ClickHouseWireWriter writer,
        List<string> dict,
        int[] indices,
        int rowCount)
    {
        int dictCount = dict.Count;
        long widthCode = dictCount <= 256 ? 0L : dictCount <= 65_536 ? 1L : 2L;
        writer.WriteInt64LE(BaseFlags | widthCode);
        writer.WriteInt64LE(dictCount);
        for (int i = 0; i < dictCount; i++)
        {
            writer.WriteString(dict[i]);
        }
        writer.WriteInt64LE(rowCount);

        if (widthCode == 0L)
        {
            Span<byte> dest = writer.GetSpan(rowCount);
            for (int i = 0; i < rowCount; i++) dest[i] = (byte)indices[i];
            writer.Advance(rowCount);
        }
        else if (widthCode == 1L)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteUInt16LE((ushort)indices[i]);
        }
        else
        {
            for (int i = 0; i < rowCount; i++) writer.WriteUInt32LE((uint)indices[i]);
        }
    }
}

internal sealed class UInt8ColumnSource(string name, ReadOnlyMemory<byte> values) : TypedColumnSourceBase<byte>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<byte> span = Values.Span.Slice(0, rowCount);
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }
        if (targetType.Kind is ClickHouseTypeKind.UInt8 or ClickHouseTypeKind.Bool)
        {
            writer.WriteBytes(span);
            return;
        }
        if (targetType.Kind == ClickHouseTypeKind.UInt16) { for (int i = 0; i < rowCount; i++) writer.WriteUInt16LE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.UInt32) { for (int i = 0; i < rowCount; i++) writer.WriteUInt32LE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.UInt64) { for (int i = 0; i < rowCount; i++) writer.WriteUInt64LE(span[i]); return; }
        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write UInt8 into '{targetType.FullTypeName}'.");
    }
}

internal sealed class UInt32ColumnSource(string name, ReadOnlyMemory<uint> values) : TypedColumnSourceBase<uint>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<uint> span = Values.Span.Slice(0, rowCount);
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }
        if (targetType.Kind == ClickHouseTypeKind.UInt32) { for (int i = 0; i < rowCount; i++) writer.WriteUInt32LE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.UInt64) { for (int i = 0; i < rowCount; i++) writer.WriteUInt64LE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.Int64) { for (int i = 0; i < rowCount; i++) writer.WriteInt64LE(span[i]); return; }
        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write UInt32 into '{targetType.FullTypeName}'.");
    }
}

internal sealed class Int32ColumnSource(string name, ReadOnlyMemory<int> values) : TypedColumnSourceBase<int>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<int> span = Values.Span.Slice(0, rowCount);
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }
        if (targetType.Kind == ClickHouseTypeKind.Int32) { for (int i = 0; i < rowCount; i++) writer.WriteInt32LE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.Int64) { for (int i = 0; i < rowCount; i++) writer.WriteInt64LE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.Date32)
        {
            for (int i = 0; i < rowCount; i++) ClickHouseDateWriteHelpers.WriteDate32(writer, span[i], Name);
            return;
        }
        if (targetType.Kind == ClickHouseTypeKind.Enum8)
        {
            for (int i = 0; i < rowCount; i++)
            {
                ClickHouseEnumWriteHelpers.ValidateEnumKey(targetType, span[i], Name);
                writer.WriteByte(unchecked((byte)checked((sbyte)span[i])));
            }
            return;
        }
        if (targetType.Kind == ClickHouseTypeKind.Enum16)
        {
            for (int i = 0; i < rowCount; i++)
            {
                ClickHouseEnumWriteHelpers.ValidateEnumKey(targetType, span[i], Name);
                ClickHouseEnumWriteHelpers.WriteInt16LE(writer, checked((short)span[i]));
            }
            return;
        }
        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int32 into '{targetType.FullTypeName}'.");
    }
}

internal sealed class Int64ColumnSource(string name, ReadOnlyMemory<long> values) : TypedColumnSourceBase<long>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<long> span = Values.Span.Slice(0, rowCount);
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }
        if (targetType.Kind == ClickHouseTypeKind.Int64) { for (int i = 0; i < rowCount; i++) writer.WriteInt64LE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.Int32) { for (int i = 0; i < rowCount; i++) writer.WriteInt32LE(checked((int)span[i])); return; }
        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Int64 into '{targetType.FullTypeName}'.");
    }
}

internal sealed class UInt64ColumnSource(string name, ReadOnlyMemory<ulong> values) : TypedColumnSourceBase<ulong>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<ulong> span = Values.Span.Slice(0, rowCount);
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }
        if (targetType.Kind == ClickHouseTypeKind.UInt64) { for (int i = 0; i < rowCount; i++) writer.WriteUInt64LE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.UInt32) { for (int i = 0; i < rowCount; i++) writer.WriteUInt32LE(checked((uint)span[i])); return; }
        if (targetType.Kind == ClickHouseTypeKind.UInt16) { for (int i = 0; i < rowCount; i++) writer.WriteUInt16LE(checked((ushort)span[i])); return; }
        if (targetType.Kind == ClickHouseTypeKind.UInt8) { for (int i = 0; i < rowCount; i++) writer.WriteByte(checked((byte)span[i])); return; }
        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write UInt64 into '{targetType.FullTypeName}'.");
    }
}

internal sealed class Float32ColumnSource(string name, ReadOnlyMemory<float> values) : TypedColumnSourceBase<float>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<float> span = Values.Span.Slice(0, rowCount);
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }
        if (targetType.Kind == ClickHouseTypeKind.Float32) { for (int i = 0; i < rowCount; i++) writer.WriteFloatLE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.Float64) { for (int i = 0; i < rowCount; i++) writer.WriteDoubleLE(span[i]); return; }
        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Float32 into '{targetType.FullTypeName}'.");
    }
}

internal sealed class Float64ColumnSource(string name, ReadOnlyMemory<double> values) : TypedColumnSourceBase<double>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<double> span = Values.Span.Slice(0, rowCount);
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }
        if (targetType.Kind == ClickHouseTypeKind.Float64) { for (int i = 0; i < rowCount; i++) writer.WriteDoubleLE(span[i]); return; }
        if (targetType.Kind == ClickHouseTypeKind.Float32) { for (int i = 0; i < rowCount; i++) writer.WriteFloatLE((float)span[i]); return; }
        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write Float64 into '{targetType.FullTypeName}'.");
    }
}

internal sealed class DateTimeOffsetColumnSource(string name, ReadOnlyMemory<DateTimeOffset> values) : TypedColumnSourceBase<DateTimeOffset>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<DateTimeOffset> span = Values.Span.Slice(0, rowCount);
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }

        if (targetType.Kind == ClickHouseTypeKind.DateTime64)
        {
            int precision = targetType.SizeOrPrecision;
            for (int i = 0; i < rowCount; i++)
            {
                writer.WriteInt64LE(ClickHouseTimeMath.UtcToDateTime64(span[i].UtcDateTime, precision));
            }
            return;
        }

        if (targetType.Kind == ClickHouseTypeKind.DateTime)
        {
            for (int i = 0; i < rowCount; i++)
            {
                writer.WriteUInt32LE(checked((uint)span[i].ToUnixTimeSeconds()));
            }
            return;
        }

        if (targetType.Kind == ClickHouseTypeKind.Date)
        {
            for (int i = 0; i < rowCount; i++)
            {
                ClickHouseDateWriteHelpers.WriteDate(writer, ClickHouseTimeMath.DateOnlyToDays(DateOnly.FromDateTime(span[i].UtcDateTime)), Name);
            }
            return;
        }

        if (targetType.Kind == ClickHouseTypeKind.Date32)
        {
            for (int i = 0; i < rowCount; i++)
            {
                ClickHouseDateWriteHelpers.WriteDate32(writer, ClickHouseTimeMath.DateOnlyToDays(DateOnly.FromDateTime(span[i].UtcDateTime)), Name);
            }
            return;
        }

        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write DateTimeOffset into '{targetType.FullTypeName}'.");
    }
}

internal sealed class DateTimeColumnSource(string name, ReadOnlyMemory<DateTime> values) : TypedColumnSourceBase<DateTime>(name, values)
{
    protected override void WriteDataCore(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        ReadOnlySpan<DateTime> span = Values.Span.Slice(0, rowCount);
        if (targetType.Kind == ClickHouseTypeKind.Nullable)
        {
            for (int i = 0; i < rowCount; i++) writer.WriteByte(0);
            targetType = targetType.Children[0];
        }

        if (targetType.Kind == ClickHouseTypeKind.DateTime64)
        {
            int precision = targetType.SizeOrPrecision;
            for (int i = 0; i < rowCount; i++)
            {
                writer.WriteInt64LE(ClickHouseTimeMath.UtcToDateTime64(span[i], precision));
            }
            return;
        }

        if (targetType.Kind == ClickHouseTypeKind.DateTime)
        {
            for (int i = 0; i < rowCount; i++)
            {
                long seconds = (span[i].ToUniversalTime().Ticks - ClickHouseTimeMath.UnixEpochUtc.Ticks) / TimeSpan.TicksPerSecond;
                writer.WriteUInt32LE(checked((uint)seconds));
            }
            return;
        }

        if (targetType.Kind == ClickHouseTypeKind.Date)
        {
            for (int i = 0; i < rowCount; i++)
            {
                ClickHouseDateWriteHelpers.WriteDate(writer, ClickHouseTimeMath.DateOnlyToDays(DateOnly.FromDateTime(span[i].ToUniversalTime())), Name);
            }
            return;
        }

        if (targetType.Kind == ClickHouseTypeKind.Date32)
        {
            for (int i = 0; i < rowCount; i++)
            {
                ClickHouseDateWriteHelpers.WriteDate32(writer, ClickHouseTimeMath.DateOnlyToDays(DateOnly.FromDateTime(span[i].ToUniversalTime())), Name);
            }
            return;
        }

        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write DateTime into '{targetType.FullTypeName}'.");
    }
}
