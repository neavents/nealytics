namespace Nealytics.ClickHouse.Types;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;

internal sealed class ClickHouseSerializationNode
{
    public static ClickHouseSerializationNode Default { get; } = new(false, null);

    public ClickHouseSerializationNode(bool isSparse, IReadOnlyList<ClickHouseSerializationNode>? children)
    {
        IsSparse = isSparse;
        Children = children;
    }

    public bool IsSparse { get; }

    public IReadOnlyList<ClickHouseSerializationNode>? Children { get; }
}

internal static class ClickHouseColumnReader
{
    private const byte SerializationKindDefault = 0;
    private const byte SerializationKindSparse = 1;
    private const ulong EndOfGranuleFlag = 1UL << 62;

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
                ClickHouseTypeDescriptor descriptor = ClickHouseTypeDescriptor.Parse(colType);
                ClickHouseSerializationNode serialization = ClickHouseSerializationNode.Default;
                if (protocolRevision >= ClickHouseProtocolRevision.WithCustomSerialization)
                {
                    byte hasCustom = await reader.ReadByteAsync(cancellationToken).ConfigureAwait(false);
                    if (hasCustom != 0)
                    {
                        serialization = await ReadSerializationNodeAsync(reader, descriptor, cancellationToken).ConfigureAwait(false);
                    }
                }

                schemas.Add(new ClickHouseColumnSchema(colName, colType, descriptor));

                if (rowCount > 0)
                {
                    await ReadPrefixAsync(reader, descriptor, cancellationToken).ConfigureAwait(false);
                    IClickHouseColumn column = await ReadColumnDataWithNodeAsync(
                        reader, descriptor, serialization, rowCount, cancellationToken).ConfigureAwait(false);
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

    private static async ValueTask<ClickHouseSerializationNode> ReadSerializationNodeAsync(
        ClickHouseWireReader reader,
        ClickHouseTypeDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        byte kind = await reader.ReadByteAsync(cancellationToken).ConfigureAwait(false);
        if (kind is not SerializationKindDefault and not SerializationKindSparse)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.ProtocolError,
                $"Unsupported custom serialization kind 0x{kind:X2} for column '{descriptor.FullTypeName}'.");
        }

        IReadOnlyList<ClickHouseSerializationNode>? children = null;
        if (descriptor.Kind == ClickHouseTypeKind.Tuple)
        {
            List<ClickHouseSerializationNode> childNodes = new(descriptor.Children.Count);
            for (int i = 0; i < descriptor.Children.Count; i++)
            {
                childNodes.Add(await ReadSerializationNodeAsync(reader, descriptor.Children[i], cancellationToken).ConfigureAwait(false));
            }
            children = childNodes;
        }

        return new ClickHouseSerializationNode(kind == SerializationKindSparse, children);
    }

    private static ValueTask<IClickHouseColumn> ReadColumnDataWithNodeAsync(
        ClickHouseWireReader reader,
        ClickHouseTypeDescriptor descriptor,
        ClickHouseSerializationNode serialization,
        int rowCount,
        CancellationToken cancellationToken)
    {
        if (serialization.IsSparse)
        {
            return ReadSparseColumnAsync(reader, descriptor, serialization.Children, rowCount, cancellationToken);
        }

        if (descriptor.Kind == ClickHouseTypeKind.Tuple && serialization.Children is not null)
        {
            return ReadTupleColumnWithNodesAsync(reader, descriptor.Children, serialization.Children, rowCount, cancellationToken);
        }

        return ReadColumnDataAsync(reader, descriptor, rowCount, cancellationToken);
    }

    private static async ValueTask<IClickHouseColumn> ReadSparseColumnAsync(
        ClickHouseWireReader reader,
        ClickHouseTypeDescriptor descriptor,
        IReadOnlyList<ClickHouseSerializationNode>? children,
        int rowCount,
        CancellationToken cancellationToken)
    {
        int logicalRow = 0;
        int nonDefaultCount = 0;
        int[] nonDefaultRows = Array.Empty<int>();
        try
        {
            while (true)
            {
                ulong group = await reader.ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
                bool isEnd = (group & EndOfGranuleFlag) != 0UL;
                ulong defaultRun = group & ~EndOfGranuleFlag;

                if (defaultRun > (ulong)(rowCount - logicalRow))
                {
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.ProtocolError,
                        $"Sparse column '{descriptor.FullTypeName}' offset run {defaultRun} exceeds remaining rows {rowCount - logicalRow}.");
                }

                logicalRow += (int)defaultRun;
                if (isEnd)
                {
                    if (logicalRow != rowCount)
                    {
                        throw new ClickHouseException(
                            ClickHouseErrorCodes.ProtocolError,
                            $"Sparse column '{descriptor.FullTypeName}' ended at row {logicalRow}, expected {rowCount}.");
                    }
                    break;
                }

                if (logicalRow >= rowCount)
                {
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.ProtocolError,
                        $"Sparse column '{descriptor.FullTypeName}' reached row {logicalRow} without end-of-granule marker.");
                }

                if (nonDefaultRows.Length == 0)
                {
                    nonDefaultRows = ArrayPool<int>.Shared.Rent(Math.Min(rowCount, 64));
                }
                else if (nonDefaultCount >= nonDefaultRows.Length)
                {
                    int nextCapacity = Math.Min(rowCount, Math.Max(nonDefaultRows.Length * 2, 64));
                    int[] grown = ArrayPool<int>.Shared.Rent(nextCapacity);
                    nonDefaultRows.AsSpan(0, nonDefaultCount).CopyTo(grown);
                    ArrayPool<int>.Shared.Return(nonDefaultRows);
                    nonDefaultRows = grown;
                }

                nonDefaultRows[nonDefaultCount++] = logicalRow;
                logicalRow++;
            }

            if (nonDefaultCount == 0)
            {
                int[] emptyRows = Array.Empty<int>();
                if (nonDefaultRows.Length > 0)
                {
                    ArrayPool<int>.Shared.Return(nonDefaultRows);
                    nonDefaultRows = emptyRows;
                }
                return new ClickHouseSparseColumn(descriptor, emptyRows, 0, null, rowCount);
            }

            ClickHouseSerializationNode innerNode = children is not null
                ? new ClickHouseSerializationNode(false, children)
                : ClickHouseSerializationNode.Default;

            IClickHouseColumn values = await ReadColumnDataWithNodeAsync(
                reader, descriptor, innerNode, nonDefaultCount, cancellationToken).ConfigureAwait(false);

            try
            {
                ClickHouseSparseColumn sparse = new(descriptor, nonDefaultRows, nonDefaultCount, values, rowCount);
                nonDefaultRows = Array.Empty<int>();
                return sparse;
            }
            catch
            {
                values.Dispose();
                throw;
            }
        }
        finally
        {
            if (nonDefaultRows.Length > 0)
            {
                ArrayPool<int>.Shared.Return(nonDefaultRows);
            }
        }
    }

    private static async ValueTask<IClickHouseColumn> ReadTupleColumnWithNodesAsync(
        ClickHouseWireReader reader,
        IReadOnlyList<ClickHouseTypeDescriptor> childTypes,
        IReadOnlyList<ClickHouseSerializationNode> childNodes,
        int rowCount,
        CancellationToken cancellationToken)
    {
        if (childTypes.Count != childNodes.Count)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.ProtocolError,
                $"Tuple serialization metadata count {childNodes.Count} does not match field count {childTypes.Count}.");
        }

        List<IClickHouseColumn> fields = new(childTypes.Count);
        try
        {
            for (int i = 0; i < childTypes.Count; i++)
            {
                fields.Add(await ReadColumnDataWithNodeAsync(
                    reader, childTypes[i], childNodes[i], rowCount, cancellationToken).ConfigureAwait(false));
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
            case ClickHouseTypeKind.Map:
                foreach (ClickHouseTypeDescriptor child in descriptor.Children)
                {
                    await ReadPrefixAsync(reader, child, cancellationToken).ConfigureAwait(false);
                }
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
            case ClickHouseTypeKind.IPv4:
                return await ReadFixedAsync(reader, descriptor, 4, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.UInt64:
            case ClickHouseTypeKind.Int64:
            case ClickHouseTypeKind.Float64:
            case ClickHouseTypeKind.DateTime64:
            case ClickHouseTypeKind.Decimal64:
                return await ReadFixedAsync(reader, descriptor, 8, rowCount, cancellationToken).ConfigureAwait(false);
            case ClickHouseTypeKind.Uuid:
            case ClickHouseTypeKind.Decimal128:
            case ClickHouseTypeKind.IPv6:
            case ClickHouseTypeKind.Int128:
            case ClickHouseTypeKind.UInt128:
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
        if (rawDictSize < 0 || rawDictSize > int.MaxValue)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.ProtocolError,
                $"LowCardinality dictionary size {rawDictSize} is outside supported Int32 range.");
        }
        int dictSize = (int)rawDictSize;

        bool innerNullable = innerType.Kind == ClickHouseTypeKind.Nullable;
        ClickHouseTypeDescriptor valueType = innerNullable ? innerType.Children[0] : innerType;
        IClickHouseColumn dictionary = await ReadColumnDataAsync(reader, valueType, dictSize, cancellationToken).ConfigureAwait(false);

        int[] indices = ArrayPool<int>.Shared.Rent(rowCount);
        byte[]? rawIndexBuf = null;
        try
        {
            long rawIndexCount = await reader.ReadInt64LEAsync(cancellationToken).ConfigureAwait(false);
            if (rawIndexCount < 0 || rawIndexCount > int.MaxValue || (int)rawIndexCount != rowCount)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.ProtocolError,
                    $"LowCardinality index count {rawIndexCount} != row count {rowCount}.");
            }

            int byteWidth = widthCode switch
            {
                0 => 1,
                1 => 2,
                2 => 4,
                3 => 8,
                _ => throw new ClickHouseException(
                    ClickHouseErrorCodes.ProtocolError,
                    $"Unsupported LowCardinality index width code {widthCode}."),
            };

            int totalIndexBytes = checked(rowCount * byteWidth);
            rawIndexBuf = ArrayPool<byte>.Shared.Rent(totalIndexBytes);
            await reader.ReadBytesAsync(rawIndexBuf.AsMemory(0, totalIndexBytes), cancellationToken).ConfigureAwait(false);
            ReadOnlySpan<byte> span = rawIndexBuf.AsSpan(0, totalIndexBytes);

            for (int r = 0; r < rowCount; r++)
            {
                ulong rawIdx = widthCode switch
                {
                    0 => span[r],
                    1 => BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(r * 2, 2)),
                    2 => BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(r * 4, 4)),
                    _ => BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(r * 8, 8)),
                };
                if (rawIdx >= (ulong)dictSize)
                {
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.ProtocolError,
                        $"LowCardinality index {rawIdx} is outside dictionary size {dictSize}.");
                }
                indices[r] = (int)rawIdx;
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
            ulong previousOffset = 0;
            for (int r = 0; r < rowCount; r++)
            {
                ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(rawOffsets.AsSpan(r * 8, 8));
                if (offset < previousOffset || offset > int.MaxValue)
                {
                    throw new ClickHouseException(
                        ClickHouseErrorCodes.ProtocolError,
                        $"Invalid Array cumulative offset {offset} after {previousOffset} at row {r}.");
                }
                offsets[r] = offset;
                previousOffset = offset;
            }

            int totalElements = rowCount == 0 ? 0 : (int)offsets[rowCount - 1];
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
