namespace Nealytics.Engine.Features.KafkaIngestion;

using System;
using System.Threading;
using Nealytics.Engine.Infrastructure.Configuration;

internal sealed class KafkaPoisonFence
{
    private int _consumed;

    private KafkaPoisonFence(bool enabled, int partition, long offset)
    {
        Enabled = enabled;
        Partition = partition;
        Offset = offset;
    }

    public static KafkaPoisonFence Disabled { get; } = new KafkaPoisonFence(false, -1, -1);
    public bool Enabled { get; }
    public int Partition { get; }
    public long Offset { get; }

    public static KafkaPoisonFence Create(KafkaConnectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PoisonSkipPartition is null && options.PoisonSkipOffset is null)
        {
            return Disabled;
        }
        if (options.PoisonSkipPartition is null || options.PoisonSkipOffset is null)
        {
            throw new InvalidOperationException(
                "Kafka poison skip fence requires both PoisonSkipPartition and PoisonSkipOffset.");
        }
        int partition = options.PoisonSkipPartition.Value;
        long offset = options.PoisonSkipOffset.Value;
        if (partition < 0 || offset < 0 || offset == long.MaxValue)
        {
            throw new InvalidOperationException(
                "Kafka poison skip fence partition and offset must be non-negative and within commit bounds.");
        }
        return new KafkaPoisonFence(true, partition, offset);
    }

    public bool TryConsume(int partition, long offset) =>
        Enabled
        && partition == Partition
        && offset == Offset
        && Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
}
