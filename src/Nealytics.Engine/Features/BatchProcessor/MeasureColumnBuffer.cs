namespace Nealytics.Engine.Features.BatchProcessor;

using System;
using System.Buffers;
using System.Numerics;
using Nealytics.ClickHouse.Types;
using Nealytics.Engine.Infrastructure.Configuration;

internal abstract class MeasureColumnBuffer : IDisposable
{
    protected MeasureColumnBuffer(Measure measure)
    {
        Measure = measure;
    }

    internal Measure Measure { get; }

    internal int RejectedValueCount { get; private set; }

    internal void Set(int index, string? raw)
    {
        if (!TrySet(index, raw))
        {
            RejectedValueCount++;
            SetAbsent(index);
        }
    }

    internal abstract IClickHouseColumnSource BuildColumnSource(int count);

    public abstract void Dispose();

    protected abstract bool TrySet(int index, string? raw);

    protected abstract void SetAbsent(int index);

    internal static MeasureColumnBuffer Create(Measure measure, int capacity) => measure.Kind switch
    {
        MeasureValueKind.UInt8 => new NumericBuffer<byte>(measure, capacity, ClickHouseColumnSources.NullableUInt8),
        MeasureValueKind.UInt16 => new NumericBuffer<ushort>(measure, capacity, ClickHouseColumnSources.NullableUInt16),
        MeasureValueKind.UInt32 => new NumericBuffer<uint>(measure, capacity, ClickHouseColumnSources.NullableUInt32),
        MeasureValueKind.UInt64 => new NumericBuffer<ulong>(measure, capacity, ClickHouseColumnSources.NullableUInt64),
        MeasureValueKind.Int16 => new NumericBuffer<short>(measure, capacity, ClickHouseColumnSources.NullableInt16),
        MeasureValueKind.Int32 => new NumericBuffer<int>(measure, capacity, ClickHouseColumnSources.NullableInt32),
        MeasureValueKind.Int64 => new NumericBuffer<long>(measure, capacity, ClickHouseColumnSources.NullableInt64),
        MeasureValueKind.Float32 => new NumericBuffer<float>(measure, capacity, ClickHouseColumnSources.NullableFloat32),
        MeasureValueKind.Float64 => new NumericBuffer<double>(measure, capacity, ClickHouseColumnSources.NullableFloat64),
        MeasureValueKind.Decimal => new NumericBuffer<decimal>(measure, capacity, ClickHouseColumnSources.NullableDecimal),
        _ => throw new ArgumentOutOfRangeException(
            nameof(measure), measure.Kind, "Unhandled measure value kind."),
    };

    private sealed class NumericBuffer<T> : MeasureColumnBuffer
        where T : struct, INumber<T>
    {
        private readonly T?[] _values;
        private readonly Func<string, ReadOnlyMemory<T?>, IClickHouseColumnSource> _sourceFactory;

        internal NumericBuffer(
            Measure measure,
            int capacity,
            Func<string, ReadOnlyMemory<T?>, IClickHouseColumnSource> sourceFactory) : base(measure)
        {
            _values = ArrayPool<T?>.Shared.Rent(capacity);
            _sourceFactory = sourceFactory;
        }

        protected override bool TrySet(int index, string? raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                _values[index] = null;
                return true;
            }

            if (!MeasureValueRules.TryParse(Measure, raw, out T parsed))
            {
                return false;
            }

            _values[index] = parsed;
            return true;
        }

        protected override void SetAbsent(int index) => _values[index] = null;

        internal override IClickHouseColumnSource BuildColumnSource(int count) =>
            _sourceFactory(Measure.Name, _values.AsMemory(0, count));

        public override void Dispose() => ArrayPool<T?>.Shared.Return(_values);
    }
}
