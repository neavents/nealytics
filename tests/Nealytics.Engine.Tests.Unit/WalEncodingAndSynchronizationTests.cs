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

    private sealed class GatedWalFile : IWalFile
    {
        private bool _gateEnabled;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void EnableGate() => _gateEnabled = true;

        public ValueTask AppendAsync(ReadOnlyMemory<byte> record) => ValueTask.CompletedTask;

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

        public int ActiveRents => Volatile.Read(ref _activeRents);

        public override byte[] Rent(int minimumLength)
        {
            Interlocked.Increment(ref _activeRents);
            return Shared.Rent(minimumLength);
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Interlocked.Decrement(ref _activeRents);
            Shared.Return(array, clearArray);
        }
    }
}
