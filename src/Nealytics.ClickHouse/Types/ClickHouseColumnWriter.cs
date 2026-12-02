namespace Nealytics.ClickHouse.Types;

using System;
using System.Collections.Generic;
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
            Guid[] arr => ClickHouseColumnSources.Uuid(name, arr),
            ArraySegment<string?> seg => ClickHouseColumnSources.NullableString(name, seg),
            string?[] arr => ClickHouseColumnSources.NullableString(name, arr),
            ArraySegment<uint> seg => ClickHouseColumnSources.UInt32(name, seg),
            uint[] arr when arr.GetType() == typeof(uint[]) => ClickHouseColumnSources.UInt32(name, arr),
            ArraySegment<int> seg => ClickHouseColumnSources.Int32(name, seg),
            int[] arr when arr.GetType() == typeof(int[]) => ClickHouseColumnSources.Int32(name, arr),
            ArraySegment<long> seg => ClickHouseColumnSources.Int64(name, seg),
            long[] arr when arr.GetType() == typeof(long[]) => ClickHouseColumnSources.Int64(name, arr),
            ArraySegment<ulong> seg => ClickHouseColumnSources.UInt64(name, seg),
            ulong[] arr when arr.GetType() == typeof(ulong[]) => ClickHouseColumnSources.UInt64(name, arr),
            ArraySegment<double> seg => ClickHouseColumnSources.Float64(name, seg),
            double[] arr => ClickHouseColumnSources.Float64(name, arr),
            ArraySegment<float> seg => ClickHouseColumnSources.Float32(name, seg),
            float[] arr => ClickHouseColumnSources.Float32(name, arr),
            ArraySegment<byte> seg => ClickHouseColumnSources.UInt8(name, seg),
            byte[] arr when arr.GetType() == typeof(byte[]) => ClickHouseColumnSources.UInt8(name, arr),
            ArraySegment<byte?> seg => ClickHouseColumnSources.NullableUInt8(name, seg),
            byte?[] arr => ClickHouseColumnSources.NullableUInt8(name, arr),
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
            ArraySegment<float?> seg => ClickHouseColumnSources.NullableFloat32(name, seg),
            float?[] arr => ClickHouseColumnSources.NullableFloat32(name, arr),
            ArraySegment<double?> seg => ClickHouseColumnSources.NullableFloat64(name, seg),
            double?[] arr => ClickHouseColumnSources.NullableFloat64(name, arr),
            ArraySegment<decimal?> seg => ClickHouseColumnSources.NullableDecimal(name, seg),
            decimal?[] arr => ClickHouseColumnSources.NullableDecimal(name, arr),
            ArraySegment<DateTimeOffset> seg => ClickHouseColumnSources.DateTimeOffset(name, seg),
            DateTimeOffset[] arr => ClickHouseColumnSources.DateTimeOffset(name, arr),
            ArraySegment<DateTimeOffset?> seg => ClickHouseColumnSources.NullableDateTimeOffset(name, seg),
            DateTimeOffset?[] arr => ClickHouseColumnSources.NullableDateTimeOffset(name, arr),
            ArraySegment<DateTime> seg => ClickHouseColumnSources.DateTime(name, seg),
            DateTime[] arr => ClickHouseColumnSources.DateTime(name, arr),
            _ => throw new ClickHouseException(
                ClickHouseErrorCodes.TypeMismatch,
                $"Unsupported column value type '{raw?.GetType().Name ?? "null"}' for column '{name}'."),
        };
}

public static class ClickHouseColumnSources
{
    public static IClickHouseColumnSource<Guid> Uuid(string name, ReadOnlyMemory<Guid> values) =>
        new GuidColumnSource(name, values);

    public static IClickHouseColumnSource<string> String(string name, ReadOnlyMemory<string> values) =>
        new StringColumnSource(name, values);

    public static IClickHouseColumnSource<string?> NullableString(string name, ReadOnlyMemory<string?> values) =>
        new NullableStringColumnSource(name, values);

    public static IClickHouseColumnSource<byte> UInt8(string name, ReadOnlyMemory<byte> values) =>
        new UInt8ColumnSource(name, values);

    public static IClickHouseColumnSource<uint> UInt32(string name, ReadOnlyMemory<uint> values) =>
        new UInt32ColumnSource(name, values);

    public static IClickHouseColumnSource<int> Int32(string name, ReadOnlyMemory<int> values) =>
        new Int32ColumnSource(name, values);

    public static IClickHouseColumnSource<long> Int64(string name, ReadOnlyMemory<long> values) =>
        new Int64ColumnSource(name, values);

    public static IClickHouseColumnSource<ulong> UInt64(string name, ReadOnlyMemory<ulong> values) =>
        new UInt64ColumnSource(name, values);

    public static IClickHouseColumnSource<float> Float32(string name, ReadOnlyMemory<float> values) =>
        new Float32ColumnSource(name, values);

    public static IClickHouseColumnSource<double> Float64(string name, ReadOnlyMemory<double> values) =>
        new Float64ColumnSource(name, values);

    public static IClickHouseColumnSource<DateTimeOffset> DateTimeOffset(string name, ReadOnlyMemory<DateTimeOffset> values) =>
        new DateTimeOffsetColumnSource(name, values);

    public static IClickHouseColumnSource<DateTime> DateTime(string name, ReadOnlyMemory<DateTime> values) =>
        new DateTimeColumnSource(name, values);

    public static IClickHouseColumnSource<byte?> NullableUInt8(string name, ReadOnlyMemory<byte?> values) =>
        new NullableUInt8ColumnSource(name, values);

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

    public static IClickHouseColumnSource<float?> NullableFloat32(string name, ReadOnlyMemory<float?> values) =>
        new NullableFloat32ColumnSource(name, values);

    public static IClickHouseColumnSource<double?> NullableFloat64(string name, ReadOnlyMemory<double?> values) =>
        new NullableFloat64ColumnSource(name, values);

    public static IClickHouseColumnSource<decimal?> NullableDecimal(string name, ReadOnlyMemory<decimal?> values) =>
        new NullableDecimalColumnSource(name, values);

    public static IClickHouseColumnSource<DateTimeOffset?> NullableDateTimeOffset(string name, ReadOnlyMemory<DateTimeOffset?> values) =>
        new NullableDateTimeOffsetColumnSource(name, values);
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
        }

        if (targetType.Kind == ClickHouseTypeKind.FixedString)
        {
            StringColumnSource.WriteNullableFixedStrings(writer, Name, targetType.SizeOrPrecision, span, rowCount);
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

        throw new ClickHouseException(ClickHouseErrorCodes.TypeMismatch, $"Cannot write DateTime into '{targetType.FullTypeName}'.");
    }
}
