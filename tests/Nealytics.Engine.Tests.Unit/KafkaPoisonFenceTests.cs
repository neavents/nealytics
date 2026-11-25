using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Nealytics.Engine.Features.KafkaIngestion;
using Nealytics.Engine.Infrastructure.Configuration;
using NSubstitute;
using NSubstitute.Extensions;
using static Nealytics.Engine.Tests.Unit.KafkaTestSupport;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class KafkaPoisonFenceTests
{
    [Fact]
    public void CreateValidatesNullsPairsAndBoundariesAndDisabledRemainsInert()
    {
        Assert.Throws<ArgumentNullException>(() => KafkaPoisonFence.Create(null!));

        var disabled = KafkaPoisonFence.Create(new KafkaConnectorOptions());
        Assert.Same(KafkaPoisonFence.Disabled, disabled);
        Assert.False(disabled.Enabled);
        Assert.Equal(-1, disabled.Partition);
        Assert.Equal(-1, disabled.Offset);
        Assert.False(disabled.TryConsume(-1, -1));
        Assert.False(disabled.TryConsume(0, 0));

        foreach (var bad in new[]
        {
            new KafkaConnectorOptions { PoisonSkipPartition = 0 },
            new KafkaConnectorOptions { PoisonSkipOffset = 0 }
        })
        {
            Assert.Equal("Kafka poison skip fence requires both PoisonSkipPartition and PoisonSkipOffset.",
                Assert.Throws<InvalidOperationException>(() => KafkaPoisonFence.Create(bad)).Message);
        }

        foreach (var outOfRange in new[]
        {
            new KafkaConnectorOptions { PoisonSkipPartition = -1, PoisonSkipOffset = 0 },
            new KafkaConnectorOptions { PoisonSkipPartition = 0, PoisonSkipOffset = -1 },
            new KafkaConnectorOptions { PoisonSkipPartition = 0, PoisonSkipOffset = long.MaxValue }
        })
        {
            Assert.Equal("Kafka poison skip fence partition and offset must be non-negative and within commit bounds.",
                Assert.Throws<InvalidOperationException>(() => KafkaPoisonFence.Create(outOfRange)).Message);
        }

        var edge = KafkaPoisonFence.Create(new KafkaConnectorOptions { PoisonSkipPartition = 0, PoisonSkipOffset = 0 });
        Assert.True(edge.Enabled);
        Assert.Equal(0, edge.Partition);
        Assert.Equal(0, edge.Offset);
        Assert.False(edge.TryConsume(1, 0));
        Assert.False(edge.TryConsume(0, 1));
        Assert.True(edge.TryConsume(0, 0));
        Assert.False(edge.TryConsume(0, 0));

        var high = KafkaPoisonFence.Create(new KafkaConnectorOptions { PoisonSkipPartition = 2, PoisonSkipOffset = long.MaxValue - 1 });
        Assert.True(high.TryConsume(2, long.MaxValue - 1));
        Assert.False(high.TryConsume(2, long.MaxValue - 1));
    }

    [Fact]
    public async Task RegistrationValidatesAndWiresPoisonFenceSingletonIntoRealHost()
    {
        var invalidOptions = Options();
        invalidOptions.Kafka!.PoisonSkipPartition = 1;
        var invalidServices = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => invalidServices.AddKafkaConnector(
            invalidOptions, new ProjectCatalog(invalidOptions, ProjectContext.Compile("baseline", invalidOptions))));

        var consumer = Substitute.For<IConsumer<Ignore, byte[]>>();
        int calls = 0;
        consumer.Consume(Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (Interlocked.Increment(ref calls) == 1) return Record("not-json", partition: 1, offset: 7);
            var token = call.Arg<CancellationToken>();
            token.WaitHandle.WaitOne();
            throw new OperationCanceledException(token);
        });
        await using var host = new ProjectContextHttpTests.Factory(customize: opts =>
        {
            opts.Kafka = Options().Kafka;
            opts.Kafka!.ProjectKey = "alpha-key";
            opts.Kafka.PoisonSkipPartition = 1;
            opts.Kafka.PoisonSkipOffset = 7;
        }, configure: services =>
        {
            services.RemoveAll<Func<IConsumer<Ignore, byte[]>>>();
            services.AddSingleton<Func<IConsumer<Ignore, byte[]>>>(() => consumer);
        });
        var registered = host.Services.GetRequiredService<KafkaPoisonFence>();
        Assert.Equal(1, registered.Partition);
        Assert.Equal(7, registered.Offset);
        await WaitFor(() => calls >= 2);
        consumer.Received(1).Commit(Arg.Is<IEnumerable<TopicPartitionOffset>>(
            offsets => offsets.Single().Partition.Value == 1 && offsets.Single().Offset.Value == 8));
        Assert.False(host.Services.GetServices<IHostedService>().OfType<KafkaConnector>().Single().ExecuteTask!.IsCompleted);
    }

    [Fact]
    public async Task ConnectorSkipsMatchedPoisonOnceCommitsNextOffsetAndPreservesValidRecords()
    {
        var fence = KafkaPoisonFence.Create(new KafkaConnectorOptions { PoisonSkipPartition = 2, PoisonSkipOffset = 41 });
        await using var harness = new Harness(poisonFence: fence);
        int step = 0;
        harness.Consumer.Configure().Consume(Arg.Any<CancellationToken>()).Returns(call =>
        {
            int next = Interlocked.Increment(ref step);
            if (next == 1) return Record("{poison}", partition: 2, offset: 41);
            if (next == 2) return Record(partition: 2, offset: 42);
            var token = call.Arg<CancellationToken>();
            token.WaitHandle.WaitOne();
            throw new OperationCanceledException(token);
        });
        List<long> committed = [];
        harness.Consumer.When(c => c.Commit(Arg.Any<IEnumerable<TopicPartitionOffset>>()))
            .Do(call => committed.Add(call.Arg<IEnumerable<TopicPartitionOffset>>().Single().Offset.Value));

        await harness.Start();
        await WaitFor(() => committed.Count == 2);
        Assert.Equal(new long[] { 42, 43 }, committed);
        Assert.Equal(1, harness.Wal.UncommittedRecordCount);
        Assert.Single(File.ReadAllLines(harness.WalPath));
        Assert.Equal("assigned", harness.Health.Snapshot().State);
        Assert.Null(harness.Health.Snapshot().Issue);
    }

    [Fact]
    public async Task ValidRecordAtMatchedOffsetIsNotSkippedAndReplayPoisonFailsClosed()
    {
        var fenceValid = KafkaPoisonFence.Create(new KafkaConnectorOptions { PoisonSkipPartition = 2, PoisonSkipOffset = 41 });
        await using (var validHarness = new Harness(poisonFence: fenceValid))
        {
            int calls = 0;
            validHarness.Consumer.Configure().Consume(Arg.Any<CancellationToken>()).Returns(call =>
            {
                if (Interlocked.Increment(ref calls) == 1) return Record(partition: 2, offset: 41);
                var token = call.Arg<CancellationToken>();
                token.WaitHandle.WaitOne();
                throw new OperationCanceledException(token);
            });
            await validHarness.Start();
            await WaitFor(() => calls >= 2);
            Assert.Equal(1, validHarness.Wal.UncommittedRecordCount);
            Assert.True(validHarness.Broker.Reader.TryRead(out _));
        }

        // Second poison message at same (partition, offset) within the same lifetime cannot skip again.
        var fenceReplay = KafkaPoisonFence.Create(new KafkaConnectorOptions { PoisonSkipPartition = 2, PoisonSkipOffset = 41 });
        await using var replayHarness = new Harness(poisonFence: fenceReplay);
        int replayCalls = 0;
        replayHarness.Consumer.Configure().Consume(Arg.Any<CancellationToken>()).Returns(_ =>
            Interlocked.Increment(ref replayCalls) <= 2 ? Record("{poison}", partition: 2, offset: 41) : throw new InvalidOperationException("unexpected"));
        await replayHarness.Start();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => replayHarness.Connector.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("during validate", error.Message);
        Assert.Contains("partition 2, offset 41", error.Message);
        replayHarness.Consumer.Received(1).Commit(Arg.Any<IEnumerable<TopicPartitionOffset>>());
    }

    [Fact]
    public async Task WrongOffsetOrPartitionAndWalFailureAlwaysFailClosedWithoutCommitting()
    {
        var wrongOffset = KafkaPoisonFence.Create(new KafkaConnectorOptions { PoisonSkipPartition = 2, PoisonSkipOffset = 41 });
        await using (var harness = new Harness(poisonFence: wrongOffset))
        {
            harness.Consumer.Configure().Consume(Arg.Any<CancellationToken>()).Returns(Record("{poison}", partition: 2, offset: 40));
            await harness.Start();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Connector.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Contains("during validate", error.Message);
            harness.Consumer.DidNotReceive().Commit(Arg.Any<IEnumerable<TopicPartitionOffset>>());
        }

        var walFailureFence = KafkaPoisonFence.Create(new KafkaConnectorOptions { PoisonSkipPartition = 2, PoisonSkipOffset = 41 });
        await using (var walHarness = new Harness(file: new FaultFile(writeFailure: true), poisonFence: walFailureFence))
        {
            walHarness.Consumer.Configure().Consume(Arg.Any<CancellationToken>()).Returns(Record(partition: 2, offset: 41));
            await walHarness.Start();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => walHarness.Connector.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Contains("during persist-and-dispatch", error.Message);
            Assert.Equal("failed", walHarness.Health.Snapshot().State);
            walHarness.Consumer.DidNotReceive().Commit(Arg.Any<IEnumerable<TopicPartitionOffset>>());
        }
    }
}
