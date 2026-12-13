using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;
using Nealytics.Engine.Infrastructure.Storage.Wal;

namespace Nealytics.Engine.Tests.Unit;

public sealed class WalEncodingAndSynchronizationTests
{
    [Fact]
    public void GeneratedRecordEncodingUsesTheDeclaredFastWriterSettings()
    {
        Assert.True(WalRecordEncoding.WriterOptions.SkipValidation);
        Assert.False(WalRecordEncoding.WriterOptions.Indented);
        using WalRecordBuffer buffer = new(16_384);
        GlobalTelemetryPayload payload = new()
        {
            ProjectId = "p",
            TenantId = "t",
            SessionId = "s",
            EventType = "e",
            MetadataJson = "{\"value\":\"λ\"}"
        };
        WalRecordEncoding.Serialize(payload, buffer);
        ReadOnlyMemory<byte> bytes = buffer.WrittenMemory;
        Assert.Equal((byte)'\n', bytes.Span[^1]);
        GlobalTelemetryPayload decoded = JsonSerializer.Deserialize(
            bytes.Span, TelemetryAotContext.Default.GlobalTelemetryPayload)!;
        Assert.Equal(payload.EventId, decoded.EventId);
        Assert.Equal(payload.MetadataJson, decoded.MetadataJson);
    }

    [Fact]
    public async Task FileGateIsExclusive()
    {
        using WalSynchronization synchronization = new();
        Assert.True(await synchronization.File.WaitAsync(0));
        Assert.False(await synchronization.File.WaitAsync(0));
        synchronization.File.Release();
        Assert.Throws<SemaphoreFullException>(() => synchronization.File.Release());
    }

    [Fact]
    public async Task LoggerDisposalClosesItsTransferredSynchronizationResources()
    {
        string directory = Path.Combine(Path.GetTempPath(), "nealytics-owned-sync-" + Guid.NewGuid().ToString("N"));
        WalSynchronization synchronization = new();
        try
        {
            WriteAheadLogger wal = new(Options.Create(new TelemetryEngineOptions
            {
                WriteAheadLogDirectory = directory
            }), null, synchronization: synchronization);
            await wal.AppendAsync(new GlobalTelemetryPayload
            {
                ProjectId = "p", TenantId = "t", SessionId = "s", EventType = "e"
            }, CancellationToken.None);
            await wal.DisposeAsync();
            Assert.Throws<ObjectDisposedException>(() => synchronization.File.Wait(0));
            await wal.DisposeAsync();
        }
        finally
        {
            synchronization.Dispose();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task EncoderPoolReusesBoundedBuffersAndDiscardsOversizedOrExcessBuffers()
    {
        string directory = Path.Combine(Path.GetTempPath(), "nealytics-encoder-pool-" + Guid.NewGuid().ToString("N"));
        GatedWalFile gated = new();
        CountingArrayPool serializationPool = new();
        int expectedMaxRetained = Math.Min(Environment.ProcessorCount * 2, 32);
        try
        {
            await using WriteAheadLogger wal = new(Options.Create(new TelemetryEngineOptions
            {
                WriteAheadLogDirectory = directory,
                WalMaxFlushRecords = 1,
                WalMaxPendingRecords = 1,
                WalMaxRecordBytes = 262_144,
                WalMaxFlushBytes = 16_777_216
            }), gated, serializationPool: serializationPool);

            // Exactly 64 KiB backing array (ArrayPool 65,536 bucket) must be retained, not discarded.
            await wal.AppendAsync(new GlobalTelemetryPayload
            {
                ProjectId = "p",
                TenantId = "t",
                SessionId = "s",
                EventType = "e",
                MetadataJson = "{\"v\":\"" + new string('x', 12_000) + "\"}"
            }, CancellationToken.None);
            Assert.Equal(65_536, serializationPool.LastRentedArrayLength);
            Assert.Equal(1, serializationPool.ActiveRents);

            // Exceed 64 KiB retained threshold so Return disposes the oversized buffer directly.
            await wal.AppendAsync(new GlobalTelemetryPayload
            {
                ProjectId = "p",
                TenantId = "t",
                SessionId = "s",
                EventType = "e",
                MetadataJson = "{\"v\":\"" + new string('a', 70_000) + "\"}"
            }, CancellationToken.None);
            Assert.Equal(0, serializationPool.ActiveRents);

            GlobalTelemetryPayload smallPayload = new()
            {
                ProjectId = "p",
                TenantId = "t",
                SessionId = "s",
                EventType = "e"
            };

            // Verify sequential reuse resets the pooled buffer and keeps _count balanced without leaking or evicting.
            await wal.AppendAsync(smallPayload, CancellationToken.None);
            Assert.Equal(1, serializationPool.ActiveRents);
            int rentsAfterFirstSmall = serializationPool.TotalRents;
            int expectedSmallLength = gated.LastRecordLength;
            for (int i = 0; i < expectedMaxRetained + 3; i++)
            {
                await wal.AppendAsync(smallPayload, CancellationToken.None);
                Assert.Equal(expectedSmallLength, gated.LastRecordLength);
            }
            Assert.Equal(1, serializationPool.ActiveRents);
            Assert.Equal(rentsAfterFirstSmall, serializationPool.TotalRents);

            gated.EnableGate();
            Task inflight = wal.AppendAsync(smallPayload, CancellationToken.None);
            await gated.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Block 36 concurrent producers after encoding so cancelling unwinds all Return calls together.
            using CancellationTokenSource cts = new();
            Task[] waiters = Enumerable.Range(0, 36)
                .Select(_ => wal.AppendAsync(smallPayload, cts.Token))
                .ToArray();

            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (serializationPool.ActiveRents < 36 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5);
            }
            Assert.Equal(36, serializationPool.ActiveRents);

            cts.Cancel();
            foreach (Task waiter in waiters)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
            }

            gated.Release.TrySetResult();
            await inflight.WaitAsync(TimeSpan.FromSeconds(5));
            gated.DisableGate();

            // Exactly expectedMaxRetained buffers survive; excess buffers are disposed and _count stays exact.
            Assert.Equal(expectedMaxRetained, serializationPool.ActiveRents);

            // An oversized append consumes one retained buffer and disposes it without enqueueing an empty wrapper.
            await wal.AppendAsync(new GlobalTelemetryPayload
            {
                ProjectId = "p",
                TenantId = "t",
                SessionId = "s",
                EventType = "e",
                MetadataJson = "{\"v\":\"" + new string('a', 70_000) + "\"}"
            }, CancellationToken.None);
            Assert.Equal(expectedMaxRetained - 1, serializationPool.ActiveRents);

            int rentsBeforeReuseSweep = serializationPool.TotalRents;
            for (int i = 0; i < expectedMaxRetained; i++)
            {
                await wal.AppendAsync(smallPayload, CancellationToken.None);
            }
            Assert.Equal(rentsBeforeReuseSweep, serializationPool.TotalRents);
            Assert.Equal(expectedMaxRetained - 1, serializationPool.ActiveRents);

            // Drain all remaining retained buffers via oversized appends, then verify _count returned to 0 so a new small buffer is retained.
            for (int i = 0; i < expectedMaxRetained - 1; i++)
            {
                await wal.AppendAsync(new GlobalTelemetryPayload
                {
                    ProjectId = "p",
                    TenantId = "t",
                    SessionId = "s",
                    EventType = "e",
                    MetadataJson = "{\"v\":\"" + new string('a', 70_000) + "\"}"
                }, CancellationToken.None);
            }
            Assert.Equal(0, serializationPool.ActiveRents);

            await wal.AppendAsync(smallPayload, CancellationToken.None);
            Assert.Equal(1, serializationPool.ActiveRents);
        }
        finally
        {
            gated.Release.TrySetResult();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task BatchEncoderPoolDoesNotOverReservePastFlushByteLimit()
    {
        string directory = Path.Combine(Path.GetTempPath(), "nealytics-batch-encoder-" + Guid.NewGuid().ToString("N"));
        GatedWalFile gated = new();
        CountingArrayPool serializationPool = new();
        try
        {
            await using WriteAheadLogger wal = new(Options.Create(new TelemetryEngineOptions
            {
                WriteAheadLogDirectory = directory,
                WalMaxFlushRecords = 4,
                WalMaxPendingRecords = 4,
                WalMaxRecordBytes = 1_024,
                WalMaxFlushBytes = 1_500,
                WalMaxPendingBytes = 65_536
            }), gated, serializationPool: serializationPool);

            GlobalTelemetryPayload item = new()
            {
                ProjectId = "p",
                TenantId = "t",
                SessionId = "s",
                EventType = "e",
                MetadataJson = "{\"v\":\"" + new string('b', 350) + "\"}"
            };

            // Warm the record encoder pool so AppendBatchAsync only rents for the batch encoder buffer.
            await wal.AppendAsync(item, CancellationToken.None);
            serializationPool.ResetMaxRequestedLength();

            WalBatchAppendResult result = await wal.AppendBatchAsync([item, item], CancellationToken.None);
            Assert.Equal(2, result.Count);
            Assert.Equal(1_500, serializationPool.MaxRequestedLength);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    private sealed class GatedWalFile : IWalFile
    {
        private bool _gateEnabled;
        private int _lastRecordLength;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int LastRecordLength => Volatile.Read(ref _lastRecordLength);

        public void EnableGate() => _gateEnabled = true;
        public void DisableGate() => _gateEnabled = false;

        public ValueTask AppendAsync(ReadOnlyMemory<byte> record)
        {
            Volatile.Write(ref _lastRecordLength, record.Length);
            return ValueTask.CompletedTask;
        }

        public async ValueTask FlushAsync()
        {
            if (_gateEnabled)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
        }

        public ValueTask TruncateAsync() => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingArrayPool : ArrayPool<byte>
    {
        private int _activeRents;
        private int _totalRents;
        private int _maxRequestedLength;
        private int _lastRentedArrayLength;

        public int ActiveRents => Volatile.Read(ref _activeRents);
        public int TotalRents => Volatile.Read(ref _totalRents);
        public int MaxRequestedLength => Volatile.Read(ref _maxRequestedLength);
        public int LastRentedArrayLength => Volatile.Read(ref _lastRentedArrayLength);

        public void ResetMaxRequestedLength() => Volatile.Write(ref _maxRequestedLength, 0);

        public override byte[] Rent(int minimumLength)
        {
            Interlocked.Increment(ref _activeRents);
            Interlocked.Increment(ref _totalRents);
            int current;
            while (minimumLength > (current = Volatile.Read(ref _maxRequestedLength)))
            {
                if (Interlocked.CompareExchange(ref _maxRequestedLength, minimumLength, current) == current)
                {
                    break;
                }
            }
            byte[] rented = Shared.Rent(minimumLength);
            Volatile.Write(ref _lastRentedArrayLength, rented.Length);
            return rented;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Interlocked.Decrement(ref _activeRents);
            Shared.Return(array, clearArray);
        }
    }
}
