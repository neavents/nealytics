using System.Net;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nealytics.Engine.Features.KafkaIngestion;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Octonica.ClickHouseClient;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class QuarantineIntegrationTests : IAsyncLifetime
{
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..12];
    private readonly IContainer _broker = new ContainerBuilder(
            "apache/kafka:4.1.1@sha256:0bc1bb2478f45b6cea78864df86acdc11e8df2c5172477819a4d12942cbe5d40")
        .WithLabel("nealytics.scope", "d8-quarantine-kafka")
        .WithPortBinding(9092, true)
        .WithEntrypoint("/bin/sh", "-c")
        .WithCommand("sleep infinity")
        .WithEnvironment("KAFKA_NODE_ID", "1")
        .WithEnvironment("KAFKA_PROCESS_ROLES", "broker,controller")
        .WithEnvironment("KAFKA_LISTENERS", "PLAINTEXT://0.0.0.0:9092,CONTROLLER://0.0.0.0:9093")
        .WithEnvironment("KAFKA_LISTENER_SECURITY_PROTOCOL_MAP", "CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT")
        .WithEnvironment("KAFKA_CONTROLLER_LISTENER_NAMES", "CONTROLLER")
        .WithEnvironment("KAFKA_INTER_BROKER_LISTENER_NAME", "PLAINTEXT")
        .WithEnvironment("KAFKA_CONTROLLER_QUORUM_VOTERS", "1@localhost:9093")
        .WithEnvironment("KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR", "1")
        .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR", "1")
        .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_MIN_ISR", "1")
        .WithEnvironment("KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS", "0")
        .WithEnvironment("KAFKA_HEAP_OPTS", "-Xms256m -Xmx512m")
        .Build();

    private string Servers => _broker.Hostname + ":" + _broker.GetMappedPublicPort(9092);
    private string Topic => "d8_events_" + _suffix;
    private string Group => "d8_group_" + _suffix;

    public async Task InitializeAsync()
    {
        await _broker.StartAsync();
        string command = "export KAFKA_ADVERTISED_LISTENERS=PLAINTEXT://" + Servers
            + "; /etc/kafka/docker/run >/tmp/kafka-start.log 2>&1 &";
        Assert.Equal(0, (await _broker.ExecAsync(["/bin/sh", "-c", command])).ExitCode);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Servers }).Build();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        while (true)
        {
            try
            {
                if (admin.GetMetadata(TimeSpan.FromSeconds(1)).Brokers.Count > 0)
                {
                    break;
                }
            }
            catch (KafkaException)
            {
            }
            await Task.Delay(100, timeout.Token);
        }
        await admin.CreateTopicsAsync([new TopicSpecification { Name = Topic, NumPartitions = 1, ReplicationFactor = 1 }]);
    }

    [Fact]
    public async Task KafkaQuarantineAndBulkCsvQuarantineSurviveRestartAndReplayIntoClickHouse()
    {
        string project = "d8_int_" + _suffix;
        string measure = "d8_amt_" + _suffix;
        string directory = Path.Combine(Path.GetTempPath(), "nealytics-d8-int-" + _suffix);
        byte[] ValidJson(string? proj = null) => JsonSerializer.SerializeToUtf8Bytes(new GlobalTelemetryPayload
        {
            EventId = Guid.NewGuid(),
            ProjectId = proj ?? project,
            TenantId = "t",
            EventType = "action",
            Timestamp = DateTime.UtcNow.AddMinutes(-2)
        }, TelemetryAotContext.Default.GlobalTelemetryPayload);

        using var producer = new ProducerBuilder<Null, byte[]>(new ProducerConfig { BootstrapServers = Servers }).Build();
        await producer.ProduceAsync(new TopicPartition(Topic, 0), new() { Value = ValidJson() });
        await producer.ProduceAsync(new TopicPartition(Topic, 0), new() { Value = Encoding.UTF8.GetBytes("{corrupt_json") });
        await producer.ProduceAsync(new TopicPartition(Topic, 0), new() { Value = ValidJson("wrong_project") });
        var lastKafka = await producer.ProduceAsync(new TopicPartition(Topic, 0), new() { Value = ValidJson() });

        void Configure(TelemetryEngineOptions opts)
        {
            opts.EnableQuarantine = true;
            opts.QuarantineMaxRecords = 64;
            opts.QuarantineMaxPayloadBytes = 8_192;
            opts.EnableCsvImport = true;
            opts.EnableNdjsonImport = true;
            opts.CsvSourceMappings[project] = new()
            {
                Fields = new()
                {
                    ["eventId"] = new() { Path = ["id"] },
                    ["timestamp"] = new() { Path = ["time"] },
                    ["projectId"] = new() { Default = project },
                    ["tenantId"] = new() { Path = ["tenant"] },
                    ["eventType"] = new() { Default = "action" }
                }
            };
            opts.Kafka = new()
            {
                Enabled = true,
                BootstrapServers = Servers,
                Topic = Topic,
                GroupId = Group,
                ProjectKey = "import-key",
                InitialOffset = "earliest",
                SecurityProtocol = "plaintext",
                PoisonPolicy = "quarantine"
            };
        }

        try
        {
            await using (var host = new NdjsonImportIntegrationTests.Factory(
                project, measure, "custom", false, directory: directory, preserveWal: true, configure: Configure))
            {
                using var client = host.CreateClient();
                client.DefaultRequestHeaders.Add("X-Project-Key", "import-key");

                await WaitOffset(Group, 0, lastKafka.Offset + 1);
                await WaitCount(project, 2);

                // Also upload a mixed good+bad CSV file with ?onError=quarantine -> 1 accepted, 1 quarantined -> 3 in ClickHouse.
                string csv = "id,time,tenant\n"
                    + $"{Guid.NewGuid()},{DateTime.UtcNow.AddMinutes(-1):O},t\n"
                    + "bad,col\n";
                using var csvRes = await client.PostAsync(
                    "/api/v1/telemetry/import/csv?onError=quarantine",
                    new StringContent(csv, Encoding.UTF8, "text/csv"));
                Assert.Equal(HttpStatusCode.Accepted, csvRes.StatusCode);
                var csvBody = JsonSerializer.Deserialize(
                    await csvRes.Content.ReadAsStringAsync(), TelemetryAotContext.Default.CsvImportResponse)!;
                Assert.Equal(1, csvBody.AcceptedRecords);
                Assert.Equal(1, csvBody.QuarantinedRecords);
                await WaitCount(project, 3);
            }

            // Restart host -> persisted quarantine entries survive and remain manageable across restart.
            await using (var restarted = new NdjsonImportIntegrationTests.Factory(
                project, measure, "custom", false, directory: directory, preserveWal: true, configure: Configure))
            {
                using var client = restarted.CreateClient();
                client.DefaultRequestHeaders.Add("X-Project-Key", "import-key");
                var page = JsonSerializer.Deserialize(
                    await (await client.GetAsync("/api/v1/telemetry/quarantine")).Content.ReadAsStringAsync(),
                    TelemetryAotContext.Default.QuarantinePageResponse)!;
                Assert.Equal(3, page.Items.Length);
                Assert.Contains(page.Items, item => item.SourceKind == "csv");
                Assert.Equal(2, page.Items.Count(item => item.SourceKind == "kafka"));

                // Delete all 3 cleanly and verify 0 remain.
                foreach (var item in page.Items)
                {
                    using var del = await client.DeleteAsync($"/api/v1/telemetry/quarantine/{item.QuarantineId}");
                    Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
                }
                var empty = JsonSerializer.Deserialize(
                    await (await client.GetAsync("/api/v1/telemetry/quarantine")).Content.ReadAsStringAsync(),
                    TelemetryAotContext.Default.QuarantinePageResponse)!;
                Assert.Empty(empty.Items);
                Assert.Equal(3, await ClickHouseTestSupport.CountAsync(project));
            }
        }
        finally
        {
            await ClickHouseTestSupport.DeleteProjectsAsync(project);
            await ClickHouseTestSupport.ExecuteAsync($"ALTER TABLE nealytics_core.global_events DROP COLUMN IF EXISTS {measure}");
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private async Task WaitOffset(string group, int partition, Offset expected)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        while (true)
        {
            try
            {
                using var consumer = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig
                {
                    BootstrapServers = Servers, GroupId = group, EnableAutoCommit = false, EnableAutoOffsetStore = false
                }).Build();
                if (consumer.Committed([new TopicPartition(Topic, partition)], TimeSpan.FromSeconds(5)).Single().Offset == expected)
                {
                    return;
                }
            }
            catch (KafkaException)
            {
            }
            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task WaitCount(string project, long expected)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        while (await ClickHouseTestSupport.CountAsync(project) != expected)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    public async Task DisposeAsync() => await _broker.DisposeAsync();
}
