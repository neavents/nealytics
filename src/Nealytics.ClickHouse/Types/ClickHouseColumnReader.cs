namespace Nealytics.ClickHouse.Types;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;

internal static class ClickHouseColumnReader
{
    public static async ValueTask<ClickHouseBlock> ReadBlockAsync(
        ClickHouseWireReader reader,
        ulong protocolRevision,
        bool compressed,
        CancellationToken cancellationToken)
    {
        if (compressed)
        {
            reader.EnterCompressedBlock();
        }

        List<IClickHouseColumn>? columns = null;
        try
        {
            await SkipBlockInfoAsync(reader, cancellationToken).ConfigureAwait(false);

            ulong rawColCount = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
            ulong rawRowCount = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
            int columnCount = checked((int)rawColCount);
            int rowCount = checked((int)rawRowCount);

            if (columnCount == 0 && rowCount == 0)
            {
                return ClickHouseBlock.Empty;
            }

            List<ClickHouseColumnSchema> schemas = new(columnCount);
            columns = rowCount > 0 ? new List<IClickHouseColumn>(columnCount) : null;

            for (int col = 0; col < columnCount; col++)
            {
                string colName = await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
                string colType = await reader.ReadStringAsync(cancellationToken).ConfigureAwait(false);
                if (protocolRevision >= ClickHouseProtocolRevision.WithCustomSerialization)
                {
                    byte hasCustom = await reader.ReadByteAsync(cancellationToken).ConfigureAwait(false);
                    if (hasCustom != 0)
                    {
                        throw new ClickHouseException(
                            ClickHouseErrorCodes.ProtocolError,
                            $"Custom serialization for column '{colName}' ({colType}) is not supported.");
                    }
                }

                ClickHouseTypeDescriptor descriptor = ClickHouseTypeDescriptor.Parse(colType);
                schemas.Add(new ClickHouseColumnSchema(colName, colType, descriptor));

                if (rowCount > 0)
                {
                    await ReadPrefixAsync(reader, descriptor, cancellationToken).ConfigureAwait(false);
                    IClickHouseColumn column = await ReadColumnDataAsync(reader, descriptor, rowCount, cancellationToken).ConfigureAwait(false);
                    columns!.Add(column);
                }
            }

            ClickHouseBlock result = new(
                rowCount,
                schemas,
                columns ?? (IReadOnlyList<IClickHouseColumn>)Array.Empty<IClickHouseColumn>());
            columns = null;
            return result;
        }
        finally
        {
            if (columns is not null)
            {
                foreach (IClickHouseColumn c in columns)
                {
                    c.Dispose();
                }
            }
            if (compressed)
            {
                reader.ExitCompressedBlock();
            }
        }
    }

    private static async ValueTask SkipBlockInfoAsync(ClickHouseWireReader reader, CancellationToken cancellationToken)
    {
        while (true)
        {
            ulong field = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
            if (field == 0)
            {
                return;
            }
            if (field == 1)
            {
                _ = await reader.ReadByteAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (field == 2)
            {
                _ = await reader.ReadInt32LEAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"Unknown ClickHouse BlockInfo field {field}.");
            }
        }
    }

    private static async ValueTask ReadPrefixAsync(
        ClickHouseWireReader reader,
        ClickHouseTypeDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        switch (descriptor.Kind)
        {
            case ClickHouseTypeKind.Nullable:
                await ReadPrefixAsync(reader, descriptor.Children[0], cancellationToken).ConfigureAwait(false);
                break;
            case ClickHouseTypeKind.LowCardinality:
                _ = await reader.ReadInt64LEAsync(cancellationToken).ConfigureAwait(false);
                break;
            case ClickHouseTypeKind.Tuple:
                foreach (ClickHouseTypeDescriptor child in descriptor.Children)
                {
                    await ReadPrefixAsync(reader, child, cancellationToken).ConfigureAwait(false);
                }
                break;
            case ClickHouseTypeKind.Array:
                await ReadPrefixAsync(reader, descriptor.Children[0], cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private static async ValueTask<IClickHouseColumn> ReadColumnDataAsync(
        ClickHouseWireReader reader,
        ClickHouseTypeDescriptor descriptor,
        int rowCount,
        CancellationToken cancellationToken)
    {
        switch (descriptor.Kind)
        {
            case ClickHouseTypeKind.Bool:
            case ClickHouseTypeKind.UInt8:
            case ClickHouseTypeKind.Int8:
            case ClickHouseTypeKind.Enum8:
                return await ReadFixedAsync(reader, descriptor, 1, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.UInt16:
            case ClickHouseTypeKind.Int16:
            case ClickHouseTypeKind.Enum16:
            case ClickHouseTypeKind.Date:
                return await ReadFixedAsync(reader, descriptor, 2, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.UInt32:
            case ClickHouseTypeKind.Int32:
            case ClickHouseTypeKind.Float32:
            case ClickHouseTypeKind.Date32:
            case ClickHouseTypeKind.DateTime:
            case ClickHouseTypeKind.Decimal32:
                return await ReadFixedAsync(reader, descriptor, 4, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.UInt64:
            case ClickHouseTypeKind.Int64:
            case ClickHouseTypeKind.Float64:
            case ClickHouseTypeKind.DateTime64:
            case ClickHouseTypeKind.Decimal64:
                return await ReadFixedAsync(reader, descriptor, 8, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.Uuid:
            case ClickHouseTypeKind.Decimal128:
                return await ReadFixedAsync(reader, descriptor, 16, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.FixedString:
                return await ReadFixedAsync(reader, descriptor, descriptor.SizeOrPrecision, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.String:
                return await ReadStringColumnAsync(reader, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.Nullable:
                return await ReadNullableColumnAsync(reader, descriptor.Children[0], rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.LowCardinality:
                return await ReadLowCardinalityColumnAsync(reader, descriptor.Children[0], rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.Array:
                return await ReadArrayColumnAsync(reader, descriptor.Children[0], rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.Tuple:
                return await ReadTupleColumnAsync(reader, descriptor.Children, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.Map:
            {
                ClickHouseTypeDescriptor pairTuple = new(
                    ClickHouseTypeKind.Tuple,
                    descriptor.FullTypeName,
                    children: descriptor.Children);
                return await ReadArrayColumnAsync(reader, pairTuple, rowCount, cancellationToken).ConfigureAwait(false);
            }
            default:
                throw new ClickHouseException(
                    ClickHouseErrorCodes.ProtocolError,
                    $"Reading ClickHouse column type '{descriptor.FullTypeName}' is not supported.");
        }
    }

    private static async ValueTask<ClickHouseFixedColumn> ReadFixedAsync(
        ClickHouseWireReader reader,
        ClickHouseTypeDescriptor descriptor,
        int elementSize,
        int rowCount,
        CancellationToken cancellationToken)
    {
        int totalBytes = checked(elementSize * rowCount);
        byte[] buffer = totalBytes == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            if (totalBytes > 0)
            {
                await reader.ReadBytesAsync(buffer.AsMemory(0, totalBytes), cancellationToken).ConfigureAwait(false);
            }
            ClickHouseFixedColumn column = new(descriptor, buffer, elementSize, rowCount);
            buffer = Array.Empty<byte>();
            return column;
        }
        finally
        {
            if (buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static async ValueTask<ClickHouseStringColumn> ReadStringColumnAsync(
        ClickHouseWireReader reader,
        int rowCount,
        CancellationToken cancellationToken)
    {
        int[] offsets = ArrayPool<int>.Shared.Rent(rowCount + 1);
        byte[] payload = ArrayPool<byte>.Shared.Rent(Math.Max(256, rowCount * 16));
        int pos = 0;

        try
        {
            offsets[0] = 0;
            for (int row = 0; row < rowCount; row++)
            {
                int strLen = await reader.ReadStringLengthAsync(cancellationToken).ConfigureAwait(false);
                if (strLen > 0)
                {
                    if (pos + strLen > payload.Length)
                    {
                        int nextSize = Math.Max(payload.Length * 2, pos + strLen);
                        byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                        payload.AsSpan(0, pos).CopyTo(grown);
                        ArrayPool<byte>.Shared.Return(payload);
                        payload = grown;
                    }

                    await reader.ReadBytesAsync(payload.AsMemory(pos, strLen), cancellationToken).ConfigureAwait(false);
                    pos += strLen;
                }
                offsets[row + 1] = pos;
            }

            ClickHouseStringColumn col = new(payload, offsets, rowCount);
            payload = Array.Empty<byte>();
            offsets = Array.Empty<int>();
            return col;
        }
        finally
        {
            if (payload.Length > 0) ArrayPool<byte>.Shared.Return(payload);
            if (offsets.Length > 0) ArrayPool<int>.Shared.Return(offsets);
        }
    }

    private static async ValueTask<ClickHouseNullableColumn> ReadNullableColumnAsync(
        ClickHouseWireReader reader,
        ClickHouseTypeDescriptor innerType,
        int rowCount,
        CancellationToken cancellationToken)
    {
        byte[] nullMap = ArrayPool<byte>.Shared.Rent(rowCount);
        try
        {
            await reader.ReadBytesAsync(nullMap.AsMemory(0, rowCount), cancellationToken).ConfigureAwait(false);
            IClickHouseColumn inner = await ReadColumnDataAsync(reader, innerType, rowCount, cancellationToken).ConfigureAwait(false);
            ClickHouseNullableColumn result = new(nullMap, inner, rowCount);
            nullMap = Array.Empty<byte>();
            return result;
        }
        finally
        {
            if (nullMap.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(nullMap);
            }
        }
    }

    private static async ValueTask<ClickHouseLowCardinalityColumn> ReadLowCardinalityColumnAsync(
        ClickHouseWireReader reader,
        ClickHouseTypeDescriptor innerType,
        int rowCount,
        CancellationToken cancellationToken)
    {
        long flagsAndWidth = await reader.ReadInt64LEAsync(cancellationToken).ConfigureAwait(false);
        int widthCode = (int)(flagsAndWidth & 0xFF);
        long rawDictSize = await reader.ReadInt64LEAsync(cancellationToken).ConfigureAwait(false);
        int dictSize = checked((int)rawDictSize);

        bool innerNullable = innerType.Kind == ClickHouseTypeKind.Nullable;
        ClickHouseTypeDescriptor valueType = innerNullable ? innerType.Children[0] : innerType;
        IClickHouseColumn dictionary = await ReadColumnDataAsync(reader, valueType, dictSize, cancellationToken).ConfigureAwait(false);

        int[] indices = ArrayPool<int>.Shared.Rent(rowCount);
        byte[]? rawIndexBuf = null;
        try
        {
            long rawIndexCount = await reader.ReadInt64LEAsync(cancellationToken).ConfigureAwait(false);
            int indexCount = checked((int)rawIndexCount);
            if (indexCount != rowCount)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.ProtocolError,
                    $"LowCardinality index count {indexCount} != row count {rowCount}.");
            }

            int byteWidth = 1 << widthCode;
            if (byteWidth is not (1 or 2 or 4 or 8))
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.ProtocolError,
                    $"Unsupported LowCardinality index width code {widthCode}.");
            }

            int totalIndexBytes = checked(rowCount * byteWidth);
            rawIndexBuf = ArrayPool<byte>.Shared.Rent(totalIndexBytes);
            await reader.ReadBytesAsync(rawIndexBuf.AsMemory(0, totalIndexBytes), cancellationToken).ConfigureAwait(false);
            ReadOnlySpan<byte> span = rawIndexBuf.AsSpan(0, totalIndexBytes);

            for (int r = 0; r < rowCount; r++)
            {
                indices[r] = widthCode switch
                {
                    0 => span[r],
                    1 => BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(r * 2, 2)),
                    2 => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(r * 4, 4))),
                    3 => checked((int)BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(r * 8, 8))),
                    _ => 0,
                };
            }

            ClickHouseLowCardinalityColumn result = new(dictionary, innerNullable, indices, rowCount);
            dictionary = null!;
            indices = Array.Empty<int>();
            return result;
        }
        finally
        {
            dictionary?.Dispose();
            if (rawIndexBuf is not null) ArrayPool<byte>.Shared.Return(rawIndexBuf);
            if (indices.Length > 0) ArrayPool<int>.Shared.Return(indices);
        }
    }

    private static async ValueTask<ClickHouseArrayColumn> ReadArrayColumnAsync(
        ClickHouseWireReader reader,
        ClickHouseTypeDescriptor elementType,
        int rowCount,
        CancellationToken cancellationToken)
    {
        ulong[] offsets = ArrayPool<ulong>.Shared.Rent(rowCount);
        byte[] rawOffsets = ArrayPool<byte>.Shared.Rent(rowCount * 8);
        try
        {
            await reader.ReadBytesAsync(rawOffsets.AsMemory(0, rowCount * 8), cancellationToken).ConfigureAwait(false);
            for (int r = 0; r < rowCount; r++)
            {
                offsets[r] = BinaryPrimitives.ReadUInt64LittleEndian(rawOffsets.AsSpan(r * 8, 8));
            }

            int totalElements = rowCount == 0 ? 0 : checked((int)offsets[rowCount - 1]);
            IClickHouseColumn elements = totalElements == 0
                ? new ClickHouseFixedColumn(elementType, Array.Empty<byte>(), 0, 0)
                : await ReadColumnDataAsync(reader, elementType, totalElements, cancellationToken).ConfigureAwait(false);

            ClickHouseArrayColumn result = new(offsets, elements, elementType.Kind, rowCount);
            offsets = Array.Empty<ulong>();
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawOffsets);
            if (offsets.Length > 0)
            {
                ArrayPool<ulong>.Shared.Return(offsets);
            }
        }
    }

    private static async ValueTask<ClickHouseTupleColumn> ReadTupleColumnAsync(
        ClickHouseWireReader reader,
        IReadOnlyList<ClickHouseTypeDescriptor> childTypes,
        int rowCount,
        CancellationToken cancellationToken)
    {
        List<IClickHouseColumn> fields = new(childTypes.Count);
        try
        {
            foreach (ClickHouseTypeDescriptor child in childTypes)
            {
                fields.Add(await ReadColumnDataAsync(reader, child, rowCount, cancellationToken).ConfigureAwait(false));
            }
            return new ClickHouseTupleColumn(fields, rowCount);
        }
        catch
        {
            foreach (IClickHouseColumn f in fields)
            {
                f.Dispose();
            }
            throw;
        }
    }
}
