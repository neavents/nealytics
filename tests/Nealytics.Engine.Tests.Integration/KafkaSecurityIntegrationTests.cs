using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.KafkaIngestion;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class KafkaSecurityIntegrationTests : IClassFixture<KafkaSecurityIntegrationTests.Fixture>
{
    private readonly KafkaSecurityBroker _broker;
    private readonly string _topic;

    public KafkaSecurityIntegrationTests(Fixture fixture) { _broker = fixture.Broker; _topic = fixture.Topic; }

    private ConsumerConfig Consumer(string mode, string group, string? fault = null)
    {
        var options = new TelemetryEngineOptions
        {
            IngestionKeys = [new() { Key = "secure-key", Scope = "server", ProjectId = "p" }],
            Kafka = _broker.Options(mode, group, "secure-key", fault)
        };
        options.Kafka.Topic = _topic;
        var projects = new ProjectCatalog(options, ProjectContext.Compile("baseline", options));
        return KafkaConnectorSettings.Create(options.Kafka,
            new ApiKeyValidator(Microsoft.Extensions.Options.Options.Create(options), NullLogger<ApiKeyValidator>.Instance), projects).Consumer;
    }

    [Theory]
    [InlineData("ssl")]
    [InlineData("plain")]
    [InlineData("scram-sha-256")]
    [InlineData("scram-sha-512")]
    public void NativeClientAuthenticatesAllSupportedSecureModes(string mode)
    {
        var errors = new ConcurrentQueue<Error>();
        using var consumer = new ConsumerBuilder<Ignore, byte[]>(Consumer(mode, Guid.NewGuid().ToString("N")))
            .SetErrorHandler((_, error) => errors.Enqueue(error)).SetLogHandler((_, _) => { }).Build();
        consumer.Subscribe(_topic);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var record = consumer.Consume(deadline.Token);
        Assert.Equal("secure-value"u8.ToArray(), record.Message.Value);
        consumer.Commit([new TopicPartitionOffset(record.TopicPartition, record.Offset + 1)]);
        Assert.Equal(record.Offset + 1, consumer.Committed([record.TopicPartition], TimeSpan.FromSeconds(5)).Single().Offset);
        Assert.DoesNotContain(errors, error => error.Code is ErrorCode.Local_Ssl or ErrorCode.Local_Authentication);
        consumer.Close();
    }

    [Theory]
    [InlineData("ssl", "trust", ErrorCode.Local_Ssl)]
    [InlineData("ssl", "hostname", ErrorCode.Local_Ssl)]
    [InlineData("plain", "password", ErrorCode.Local_Authentication)]
    [InlineData("scram-sha-256", "password", ErrorCode.Local_Authentication)]
    [InlineData("scram-sha-512", "password", ErrorCode.Local_Authentication)]
    public void NativeClientRejectsTrustHostnameAndCredentialFailuresBeforeAnyRecord(string mode, string fault, ErrorCode expected)
    {
        var errors = new ConcurrentQueue<Error>();
        string group = Guid.NewGuid().ToString("N");
        using var observer = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig
        { BootstrapServers = _broker.AdminServers, GroupId = group, EnableAutoCommit = false, EnableAutoOffsetStore = false }).Build();
        observer.Assign(new TopicPartition(_topic, 0));
        observer.Commit([new TopicPartitionOffset(_topic, 0, 0)]);
        using var consumer = new ConsumerBuilder<Ignore, byte[]>(Consumer(mode, group, fault))
            .SetErrorHandler((_, error) => errors.Enqueue(error)).SetLogHandler((_, _) => { }).Build();
        consumer.Subscribe(_topic);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!errors.Any(error => error.Code == expected))
        {
            deadline.Token.ThrowIfCancellationRequested();
            Assert.Null(consumer.Consume(TimeSpan.FromMilliseconds(100)));
        }
        Assert.Contains(errors, error => error.Code == expected);
        consumer.Close();
        Assert.Equal(new Offset(0), observer.Committed([new TopicPartition(_topic, 0)], TimeSpan.FromSeconds(5)).Single().Offset);
        observer.Close();
    }

    [Theory]
    [InlineData("ssl", "managed", false)]
    [InlineData("ssl", "custom", false)]
    [InlineData("ssl", "managed", true)]
    [InlineData("ssl", "custom", true)]
    [InlineData("plain", "managed", false)]
    [InlineData("plain", "custom", false)]
    [InlineData("plain", "managed", true)]
    [InlineData("plain", "custom", true)]
    [InlineData("scram-sha-256", "managed", false)]
    [InlineData("scram-sha-256", "custom", false)]
    [InlineData("scram-sha-256", "managed", true)]
    [InlineData("scram-sha-256", "custom", true)]
    [InlineData("scram-sha-512", "managed", false)]
    [InlineData("scram-sha-512", "custom", false)]
    [InlineData("scram-sha-512", "managed", true)]
    [InlineData("scram-sha-512", "custom", true)]
    public async Task EncryptedRecordsPreserveDurableOffsetsAcrossRestartAndStopAtPoison(string mode, string execution, bool mapped)
    {
        string suffix = Guid.NewGuid().ToString("N");
        string topic = "source_" + suffix; string group = "group_" + suffix; string project = "e8_" + suffix;
        string wal = Path.Combine(Path.GetTempPath(), "nealytics-security-wal-" + suffix);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = _broker.AdminServers }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        using var producer = new ProducerBuilder<Null, byte[]>(new ProducerConfig { BootstrapServers = _broker.AdminServers }).Build();
        byte[] Event() => JsonSerializer.SerializeToUtf8Bytes(mapped ? (object)new
        { source = new { id = Guid.NewGuid(), time = DateTime.UtcNow, tenant = "t" } } : new
        { eventId = Guid.NewGuid(), timestamp = DateTime.UtcNow, projectId = project, tenantId = "t", eventType = "action" });
        Offset Committed()
        {
            using var reader = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig
            { BootstrapServers = _broker.AdminServers, GroupId = group, EnableAutoCommit = false }).Build();
            return reader.Committed([new TopicPartition(topic, 0)], TimeSpan.FromSeconds(5)).Single().Offset;
        }
        async Task WaitFor(Offset offset, long count)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                try { if (Committed() == offset && await ClickHouseTestSupport.CountAsync(project) == count) return; }
                catch (KafkaException error) when (error.Error.Code is ErrorCode.NotCoordinatorForGroup or ErrorCode.GroupCoordinatorNotAvailable) { }
                await Task.Delay(50, deadline.Token);
            }
        }
        KafkaConnectorOptions Options()
        {
            var options = _broker.Options(mode, group, "secure-source-key"); options.Topic = topic;
            if (mapped) options.SourceMapping = new SourceMappingOptions
            {
                Fields = new()
                {
                    ["eventId"] = new() { Path = ["source", "id"] },
                    ["timestamp"] = new() { Path = ["source", "time"] },
                    ["tenantId"] = new() { Path = ["source", "tenant"] },
                    ["projectId"] = new() { Default = project }, ["eventType"] = new() { Default = "action" }
                }
            };
            return options;
        }
        try
        {
            var first = await producer.ProduceAsync(topic, new() { Value = Event() });
            await using (var host = new SecurityFactory(Options(), project, execution, wal))
            {
                using var client = host.CreateClient();
                await WaitFor(first.Offset + 1, 1);
                Assert.False(host.Services.GetServices<IHostedService>().OfType<KafkaConnector>().Single().ExecuteTask!.IsCompleted);
            }
            var second = await producer.ProduceAsync(topic, new() { Value = Event() });
            var poison = await producer.ProduceAsync(topic, new() { Value = "{private-secure-payload}"u8.ToArray() });
            await producer.ProduceAsync(topic, new() { Value = Event() });
            await using (var restarted = new SecurityFactory(Options(), project, execution, wal))
            {
                using var client = restarted.CreateClient();
                var connector = restarted.Services.GetServices<IHostedService>().OfType<KafkaConnector>().Single();
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => connector.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.Contains("during validate on topic " + topic + ", partition 0, offset " + poison.Offset.Value, failure.Message);
                Assert.Null(failure.InnerException); Assert.DoesNotContain("private-secure-payload", failure.Message);
                Assert.DoesNotContain(_broker.Password, failure.Message);
                Assert.True(restarted.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
                await WaitFor(second.Offset + 1, 2);
            }
            Assert.Equal(second.Offset + 1, Committed());
            Assert.Equal(2, await ClickHouseTestSupport.CountAsync(project));
        }
        finally
        {
            await ClickHouseTestSupport.DeleteProjectsAsync(project);
            if (Directory.Exists(wal)) Directory.Delete(wal, true);
        }
    }

    private sealed class SecurityFactory : TestWebApplicationFactory
    {
        private readonly string _schema = Path.Combine(Path.GetTempPath(), "nealytics-security-schema-" + Guid.NewGuid().ToString("N") + ".json");
        private readonly string? _previousSchema;
        public SecurityFactory(KafkaConnectorOptions kafka, string project, string execution, string wal)
        {
            _previousSchema = Environment.GetEnvironmentVariable("TelemetryEngine__SchemaFile");
            File.WriteAllText(_schema, JsonSerializer.Serialize(new
            {
                TelemetryEngine = new
                {
                    IngestionExecutionPath = execution,
                    IngestionKeys = new[] { new { Key = "secure-source-key", Scope = "server", ProjectId = project, EventTypes = "action" } },
                    Kafka = kafka
                }
            }));
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _schema);
            Environment.SetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory", wal);
        }
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _previousSchema);
            File.Delete(_schema);
        }
    }

    public sealed class Fixture : IAsyncLifetime
    {
        internal KafkaSecurityBroker Broker { get; } = new();
        public string Topic { get; } = "secure_" + Guid.NewGuid().ToString("N");
        public async Task InitializeAsync()
        {
            await Broker.StartAsync();
            using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Broker.AdminServers }).Build();
            await admin.CreateTopicsAsync([new TopicSpecification { Name = Topic, NumPartitions = 1, ReplicationFactor = 1 }]);
            using var producer = new ProducerBuilder<Null, byte[]>(new ProducerConfig { BootstrapServers = Broker.AdminServers }).Build();
            await producer.ProduceAsync(Topic, new() { Value = "secure-value"u8.ToArray() });
        }
        public Task DisposeAsync() => Broker.DisposeAsync().AsTask();
    }
}
