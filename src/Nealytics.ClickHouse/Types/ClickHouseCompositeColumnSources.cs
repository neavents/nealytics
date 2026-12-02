namespace Nealytics.ClickHouse.Types;

using System;
using System.Collections.Generic;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;

internal sealed class ArrayColumnSource : IClickHouseColumnSource
{
    private readonly ReadOnlyMemory<ulong> _offsets;
    private readonly IClickHouseColumnSource _elements;

    public ArrayColumnSource(string name, ReadOnlyMemory<ulong> cumulativeOffsets, IClickHouseColumnSource elements)
    {
        Name = name;
        _offsets = cumulativeOffsets;
        _elements = elements;
    }

    public string Name { get; }

    public int RowCount => _offsets.Length;

    void IClickHouseColumnSource.WritePrefix(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType)
    {
        if (targetType.Kind != ClickHouseTypeKind.Array)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.TypeMismatch,
                $"Column '{Name}' cannot write Array into '{targetType.FullTypeName}'.");
        }
        _elements.WritePrefix(writer, targetType.Children[0]);
    }

    void IClickHouseColumnSource.WriteData(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        if (targetType.Kind != ClickHouseTypeKind.Array)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.TypeMismatch,
                $"Column '{Name}' cannot write Array into '{targetType.FullTypeName}'.");
        }

        ReadOnlySpan<ulong> offsets = _offsets.Span.Slice(0, rowCount);
        ulong prev = 0UL;
        for (int i = 0; i < rowCount; i++)
        {
            ulong offset = offsets[i];
            if (offset < prev)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Array column '{Name}' cumulative offset {offset} decreased after {prev} at row {i}.");
            }
            writer.WriteUInt64LE(offset);
            prev = offset;
        }

        int totalElements = rowCount == 0 ? 0 : checked((int)offsets[rowCount - 1]);
        if (_elements.RowCount < totalElements)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidValue,
                $"Array column '{Name}' has {_elements.RowCount} element rows, expected {totalElements}.");
        }

        if (totalElements > 0)
        {
            _elements.WriteData(writer, targetType.Children[0], totalElements);
        }
    }
}

internal sealed class MapColumnSource : IClickHouseColumnSource
{
    private readonly ReadOnlyMemory<ulong> _offsets;
    private readonly IClickHouseColumnSource _keys;
    private readonly IClickHouseColumnSource _values;

    public MapColumnSource(
        string name,
        ReadOnlyMemory<ulong> cumulativeOffsets,
        IClickHouseColumnSource keys,
        IClickHouseColumnSource values)
    {
        Name = name;
        _offsets = cumulativeOffsets;
        _keys = keys;
        _values = values;
    }

    public string Name { get; }

    public int RowCount => _offsets.Length;

    void IClickHouseColumnSource.WritePrefix(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType)
    {
        if (targetType.Kind != ClickHouseTypeKind.Map)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.TypeMismatch,
                $"Column '{Name}' cannot write Map into '{targetType.FullTypeName}'.");
        }
        _keys.WritePrefix(writer, targetType.Children[0]);
        _values.WritePrefix(writer, targetType.Children[1]);
    }

    void IClickHouseColumnSource.WriteData(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        if (targetType.Kind != ClickHouseTypeKind.Map)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.TypeMismatch,
                $"Column '{Name}' cannot write Map into '{targetType.FullTypeName}'.");
        }

        ReadOnlySpan<ulong> offsets = _offsets.Span.Slice(0, rowCount);
        ulong prev = 0UL;
        for (int i = 0; i < rowCount; i++)
        {
            ulong offset = offsets[i];
            if (offset < prev)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Map column '{Name}' cumulative offset {offset} decreased after {prev} at row {i}.");
            }
            writer.WriteUInt64LE(offset);
            prev = offset;
        }

        int totalPairs = rowCount == 0 ? 0 : checked((int)offsets[rowCount - 1]);
        if (_keys.RowCount < totalPairs || _values.RowCount < totalPairs)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.InvalidValue,
                $"Map column '{Name}' has {_keys.RowCount} keys and {_values.RowCount} values, expected {totalPairs}.");
        }

        if (totalPairs > 0)
        {
            _keys.WriteData(writer, targetType.Children[0], totalPairs);
            _values.WriteData(writer, targetType.Children[1], totalPairs);
        }
    }
}

internal sealed class TupleColumnSource : IClickHouseColumnSource
{
    private readonly IReadOnlyList<IClickHouseColumnSource> _fields;

    public TupleColumnSource(string name, IReadOnlyList<IClickHouseColumnSource> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count == 0)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.InvalidValue, $"Tuple column '{name}' must contain at least one field.");
        }

        int rows = fields[0].RowCount;
        for (int i = 1; i < fields.Count; i++)
        {
            if (fields[i].RowCount != rows)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.InvalidValue,
                    $"Tuple column '{name}' field {i} has {fields[i].RowCount} rows, expected {rows}.");
            }
        }

        Name = name;
        _fields = fields;
        RowCount = rows;
    }

    public string Name { get; }

    public int RowCount { get; }

    void IClickHouseColumnSource.WritePrefix(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType)
    {
        if (targetType.Kind != ClickHouseTypeKind.Tuple || targetType.Children.Count != _fields.Count)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.TypeMismatch,
                $"Column '{Name}' Tuple arity {_fields.Count} does not match '{targetType.FullTypeName}'.");
        }

        for (int i = 0; i < _fields.Count; i++)
        {
            _fields[i].WritePrefix(writer, targetType.Children[i]);
        }
    }

    void IClickHouseColumnSource.WriteData(ClickHouseWireWriter writer, ClickHouseTypeDescriptor targetType, int rowCount)
    {
        if (targetType.Kind != ClickHouseTypeKind.Tuple || targetType.Children.Count != _fields.Count)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.TypeMismatch,
                $"Column '{Name}' Tuple arity {_fields.Count} does not match '{targetType.FullTypeName}'.");
        }

        for (int i = 0; i < _fields.Count; i++)
        {
            _fields[i].WriteData(writer, targetType.Children[i], rowCount);
        }
    }
}
