using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.Engine.Infrastructure.Configuration;
using Testcontainers.ClickHouse;

namespace Nealytics.Engine.Tests.EndToEnd;

[Collection("NativeAotE2E")]
public sealed class StreamingConnectorAndOsFaultChaosEndToEndTests(NativeAotPublishFixture fx)
{
    private sealed class ToggleableTcpProxy : IAsyncDisposable
    {
        private readonly string _upstreamHost;
        private readonly int _upstreamPort;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentBag<Socket> _sockets = [];
        private readonly Task _acceptLoop;

        public int ListenPort { get; }
        public volatile bool Blackhole;

        public ToggleableTcpProxy(string upstreamHost, int upstreamPort)
        {
            _upstreamHost = upstreamHost;
            _upstreamPort = upstreamPort;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptAsync);
        }

        public void DropActiveConnections()
        {
            while (_sockets.TryTake(out Socket? socket))
            {
                try { socket.Close(); } catch { }
            }
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => ForwardAsync(client));
            }
        }

        private async Task ForwardAsync(TcpClient downstream)
        {
            using (downstream)
            {
                if (Blackhole)
                {
                    try { downstream.Client.LingerState = new LingerOption(true, 0); } catch { }
                    return;
                }
                using TcpClient upstream = new();
                try
                {
                    await upstream.ConnectAsync(_upstreamHost, _upstreamPort, _cts.Token);
                }
                catch
                {
                    return;
                }
                _sockets.Add(downstream.Client);
                _sockets.Add(upstream.Client);
                await using NetworkStream downStream = downstream.GetStream();
                await using NetworkStream upStream = upstream.GetStream();
                Task a = downStream.CopyToAsync(upStream, _cts.Token);
                Task b = upStream.CopyToAsync(downStream, _cts.Token);
                try { await Task.WhenAny(a, b); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            DropActiveConnections();
            try { await _acceptLoop; } catch { }
            _cts.Dispose();
        }
    }

    private async Task<(ClickHouseContainer Container, string ConnStr)> StartClickHouseAsync()
    {
        ClickHouseContainer ch = new ClickHouseBuilder("clickhouse/clickhouse-server:25.3")
            .WithDatabase("nealytics_core")
            .WithUsername("chaos")
            .WithPassword("chaos-only-password")
            .WithLabel("nealytics.scope", "e2e-stream-chaos")
            .Build();
        await ch.StartAsync();

        string initSql = await File.ReadAllTextAsync(fx.ClickHouseInitSqlPath);
        var res = await ch.ExecScriptAsync(initSql);
        res.ExitCode.Should().Be(0, res.Stderr);

        string conn = new ClickHouseConnectionStringBuilder
        {
            Host = ch.Hostname,
            Port = ch.GetMappedPublicPort(9000),
            Database = "nealytics_core",
            User = "chaos",
            Password = "chaos-only-password",
        }.ToString();
        return (ch, conn);
    }

    private static Task WriteSchemaAsync(string path, TelemetryEngineOptions cfg) =>
        File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { TelemetryEngine = cfg }));

    private static Dictionary<string, string> CreateEngineEnv(string connStr, string schemaPath, string walDir) => new()
    {
        ["ASPNETCORE_ENVIRONMENT"] = "Production",
        ["TelemetryEngine__ClickHouseConnectionString"] = connStr,
        ["TelemetryEngine__SchemaFile"] = schemaPath,
        ["TelemetryEngine__WriteAheadLogDirectory"] = walDir,
        ["TelemetryEngine__JwtSymmetricKey"] = NativeAotPublishFixture.JwtSigningKey,
        ["TelemetryEngine__JwtIssuer"] = NativeAotPublishFixture.JwtIssuer,
        ["TelemetryEngine__JwtAudience"] = NativeAotPublishFixture.JwtAudience,
        ["TelemetryEngine__ReadScopeClaim"] = "scope",
        ["TelemetryEngine__DatabaseBatchCommitSize"] = "1",
        ["TelemetryEngine__ForceFlushIntervalSeconds"] = "1",
        ["TelemetryEngine__EnableQuarantine"] = "true",
        ["TelemetryEngine__EnablePostgresCdc"] = "true",
        ["TelemetryEngine__WalIoBackend"] = "managed",
        ["TelemetryEngine__RateLimitPermitCount"] = "10000",
        ["TelemetryEngine__RateLimitQueueSize"] = "2000",
        ["TelemetryEngine__ResourceBracket"] = "medium",
    };

    private static async Task<ulong> WaitForClickHouseCountAsync(string connStr, string projectId, string tenantId, ulong expected, int timeoutSeconds = 25)
    {
        await using ClickHouseConnection conn = new(connStr);
        await conn.OpenAsync();
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        ulong count = 0;
        while (DateTime.UtcNow < deadline)
        {
            await using ClickHouseCommand cmd = conn.CreateCommand(
                $"SELECT count() FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");
            count = Convert.ToUInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            if (count >= expected)
            {
                return count;
            }
            await Task.Delay(250);
        }
        return count;
    }

    private static async Task<int> CountQuarantineItemsAsync(HttpClient http, string serverKey, string sourceKind)
    {
        using HttpRequestMessage req = new(HttpMethod.Get, $"/api/v1/telemetry/quarantine?limit=100&sourceKind={sourceKind}");
        req.Headers.Add("X-Project-Key", serverKey);
        using HttpResponseMessage res = await http.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        using JsonDocument doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("items").GetArrayLength();
    }

    private static async Task StopEngineAsync(Process proc)
    {
        if (!proc.HasExited)
        {
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync();
        }
    }

    [Fact]
    public async Task Kafka_Poison_Pill_Storm_Quarantine_And_Engine_Restart_Delivers_All_Valid_Records_Exactly_Once()
    {
        (ClickHouseContainer ch, string connStr) = await StartClickHouseAsync();
        await using ClickHouseContainer _ch = ch;

        IContainer kafka = new ContainerBuilder(
                "apache/kafka:4.1.1@sha256:0bc1bb2478f45b6cea78864df86acdc11e8df2c5172477819a4d12942cbe5d40")
            .WithLabel("nealytics.scope", "e2e-kafka-chaos")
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
        await kafka.StartAsync();
        await using IContainer _kf = kafka;

        string bootstrap = kafka.Hostname + ":" + kafka.GetMappedPublicPort(9092);
        (await kafka.ExecAsync(["/bin/sh", "-c", $"export KAFKA_ADVERTISED_LISTENERS=PLAINTEXT://{bootstrap}; /etc/kafka/docker/run >/tmp/kafka-chaos.log 2>&1 &"])).ExitCode.Should().Be(0);

        const string topic = "chaos-kafka-events";
        using (IAdminClient admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
        {
            for (int i = 0; i < 120; i++)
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
                await Task.Delay(100);
            }
            await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        }

        string workDir = Path.Combine(Path.GetTempPath(), $"nealytics_kafka_chaos_{Guid.NewGuid():N}");
        string walDir = Path.Combine(workDir, "wal");
        string schemaPath = Path.Combine(workDir, "schema.json");
        Directory.CreateDirectory(walDir);

        try
        {
            const string projectId = "chaos_kafka";
            const string tenantId = "t-kafka-1";
            const string serverKey = "k-chaos-kafka-server";

            TelemetryEngineOptions cfg = new()
            {
                IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                Kafka = new()
                {
                    Enabled = true,
                    BootstrapServers = bootstrap,
                    Topic = topic,
                    GroupId = "chaos-kafka-grp",
                    ProjectKey = serverKey,
                    InitialOffset = "earliest",
                    SecurityProtocol = "plaintext",
                    PoisonPolicy = "quarantine",
                },
                ProjectSchemas = [new() { ProjectId = projectId }],
            };
            await WriteSchemaAsync(schemaPath, cfg);

            using IProducer<Null, byte[]?> producer = new ProducerBuilder<Null, byte[]?>(
                new ProducerConfig { BootstrapServers = bootstrap }).Build();

            static byte[] ValidEvent(string p, string t, string s) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                eventId = Guid.NewGuid().ToString("D"),
                timestamp = DateTime.UtcNow.ToString("O"),
                projectId = p,
                tenantId = t,
                sessionId = s,
                eventType = "page_view",
            }));

            for (int i = 0; i < 3; i++)
            {
                await producer.ProduceAsync(topic, new Message<Null, byte[]?> { Value = ValidEvent(projectId, tenantId, $"pre-{i}") });
            }

            await producer.ProduceAsync(topic, new Message<Null, byte[]?> { Value = null });
            await producer.ProduceAsync(topic, new Message<Null, byte[]?> { Value = Encoding.UTF8.GetBytes("{not-valid-json") });
            await producer.ProduceAsync(topic, new Message<Null, byte[]?>
            {
                Value = Encoding.UTF8.GetBytes(
                    $"{{\"eventId\":\"{Guid.NewGuid():D}\",\"timestamp\":\"{DateTime.UtcNow:O}\",\"projectId\":\"{projectId}\",\"tenantId\":\"{tenantId}\",\"tenantId\":\"evil\",\"sessionId\":\"dup\",\"eventType\":\"page_view\"}}"),
            });
            await producer.ProduceAsync(topic, new Message<Null, byte[]?>
            {
                Value = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    eventId = Guid.NewGuid().ToString("D"),
                    timestamp = DateTime.UtcNow.AddDays(30).ToString("O"),
                    projectId,
                    tenantId,
                    sessionId = "future-skew",
                    eventType = "page_view",
                })),
            });

            for (int i = 0; i < 3; i++)
            {
                await producer.ProduceAsync(topic, new Message<Null, byte[]?> { Value = ValidEvent(projectId, tenantId, $"post-{i}") });
            }
            producer.Flush(TimeSpan.FromSeconds(10));

            int port1 = NativeAotPublishFixture.GetFreeTcpPort();
            string url1 = $"http://127.0.0.1:{port1}";
            StringBuilder logs1 = new();
            Dictionary<string, string> env = CreateEngineEnv(connStr, schemaPath, walDir);

            using (Process p1 = fx.StartEngine(url1, env, logs1))
            {
                try
                {
                    using HttpClient http1 = new() { BaseAddress = new Uri(url1), Timeout = TimeSpan.FromSeconds(15) };
                    await NativeAotPublishFixture.WaitReadyAsync(http1, p1, logs1);

                    ulong count1 = await WaitForClickHouseCountAsync(connStr, projectId, tenantId, 6UL);
                    count1.Should().Be(6UL, $"Logs:\n{logs1}");

                    int quarantined = await CountQuarantineItemsAsync(http1, serverKey, "kafka");
                    quarantined.Should().Be(4);
                }
                finally
                {
                    await StopEngineAsync(p1);
                }
            }

            for (int i = 0; i < 4; i++)
            {
                await producer.ProduceAsync(topic, new Message<Null, byte[]?> { Value = ValidEvent(projectId, tenantId, $"after-restart-{i}") });
            }
            producer.Flush(TimeSpan.FromSeconds(10));

            int port2 = NativeAotPublishFixture.GetFreeTcpPort();
            string url2 = $"http://127.0.0.1:{port2}";
            StringBuilder logs2 = new();

            using Process p2 = fx.StartEngine(url2, env, logs2);
            try
            {
                using HttpClient http2 = new() { BaseAddress = new Uri(url2), Timeout = TimeSpan.FromSeconds(15) };
                await NativeAotPublishFixture.WaitReadyAsync(http2, p2, logs2);

                ulong count2 = await WaitForClickHouseCountAsync(connStr, projectId, tenantId, 10UL);
                await Task.Delay(1500);
                ulong finalCount = await WaitForClickHouseCountAsync(connStr, projectId, tenantId, 10UL, 5);
                count2.Should().Be(10UL, $"Logs:\n{logs2}");
                finalCount.Should().Be(10UL);
                (await CountQuarantineItemsAsync(http2, serverKey, "kafka")).Should().Be(4);
            }
            finally
            {
                await StopEngineAsync(p2);
            }
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Postgres17_Cdc_Schema_Drift_Update_Delete_Truncate_Poison_And_Restart_Resumes_Lsn_Cleanly()
    {
        (ClickHouseContainer ch, string connStr) = await StartClickHouseAsync();
        await using ClickHouseContainer _ch = ch;

        IContainer pg = new ContainerBuilder("postgres:17-alpine")
            .WithLabel("nealytics.scope", "e2e-pg-chaos")
            .WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_PASSWORD", "pgpass")
            .WithEnvironment("POSTGRES_DB", "cdc_chaos")
            .WithCommand("postgres", "-c", "wal_level=logical", "-c", "max_replication_slots=8", "-c", "max_wal_senders=8")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5432))
            .Build();
        await pg.StartAsync();
        await using IContainer _pg = pg;

        async Task ExecPgAsync(string sql)
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                var res = await pg.ExecAsync(["psql", "-U", "postgres", "-d", "cdc_chaos", "-v", "ON_ERROR_STOP=1", "-c", sql]);
                if (res.ExitCode == 0)
                {
                    return;
                }
                if (attempt == 29)
                {
                    throw new InvalidOperationException($"psql failed: {res.Stderr}");
                }
                await Task.Delay(200);
            }
        }

        const string projectId = "chaos_pg";
        const string tenantId = "t-pg-1";
        const string serverKey = "k-chaos-pg-server";
        DateTime baseTs = DateTime.UtcNow.AddMinutes(-5);

        await ExecPgAsync(
            "CREATE TABLE public.chaos_events (seq_id INT PRIMARY KEY, ev_id TEXT NOT NULL, ts TIMESTAMPTZ NOT NULL, ten TEXT NOT NULL, ses TEXT NOT NULL, ev TEXT NOT NULL);"
            + "ALTER TABLE public.chaos_events REPLICA IDENTITY FULL;"
            + "CREATE PUBLICATION chaos_pub FOR TABLE public.chaos_events;"
            + $"INSERT INTO public.chaos_events VALUES (1, '{Guid.NewGuid():D}', '{baseTs:O}', '{tenantId}', 'pg-snap-1', 'page_view');"
            + $"INSERT INTO public.chaos_events VALUES (2, '{Guid.NewGuid():D}', '{baseTs.AddSeconds(1):O}', '{tenantId}', 'pg-snap-2', 'page_view');");

        string workDir = Path.Combine(Path.GetTempPath(), $"nealytics_pg_chaos_{Guid.NewGuid():N}");
        string walDir = Path.Combine(workDir, "wal");
        string schemaPath = Path.Combine(workDir, "schema.json");
        Directory.CreateDirectory(walDir);

        try
        {
            TelemetryEngineOptions cfg = new()
            {
                IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                PostgresCdcSources =
                [
                    new()
                    {
                        Name = "pg_chaos_src",
                        Enabled = true,
                        ProjectId = projectId,
                        ProjectKey = serverKey,
                        Host = pg.Hostname,
                        Port = pg.GetMappedPublicPort(5432),
                        Database = "cdc_chaos",
                        Username = "postgres",
                        Password = "pgpass",
                        SslMode = "disable",
                        AllowInsecurePlaintext = true,
                        SlotName = "chaos_slot",
                        PublicationName = "chaos_pub",
                        AutoCreateSlot = true,
                        SnapshotMode = "initial",
                        PollIdleMs = 200,
                        PoisonPolicy = "quarantine",
                        Tables =
                        [
                            new()
                            {
                                Schema = "public",
                                Table = "chaos_events",
                                KeyColumns = ["seq_id"],
                                TargetKind = "events",
                                IncludeDeletes = false,
                                SourceMapping = new()
                                {
                                    Fields = new()
                                    {
                                        ["projectId"] = new() { Default = projectId },
                                        ["eventId"] = new() { Path = ["ev_id"] },
                                        ["timestamp"] = new() { Path = ["ts"] },
                                        ["tenantId"] = new() { Path = ["ten"] },
                                        ["sessionId"] = new() { Path = ["ses"] },
                                        ["eventType"] = new() { Path = ["ev"] },
                                    },
                                },
                            },
                        ],
                    },
                ],
                ProjectSchemas = [new() { ProjectId = projectId }],
            };
            await WriteSchemaAsync(schemaPath, cfg);

            int port1 = NativeAotPublishFixture.GetFreeTcpPort();
            string url1 = $"http://127.0.0.1:{port1}";
            StringBuilder logs1 = new();
            Dictionary<string, string> env = CreateEngineEnv(connStr, schemaPath, walDir);

            using (Process p1 = fx.StartEngine(url1, env, logs1))
            {
                try
                {
                    using HttpClient http1 = new() { BaseAddress = new Uri(url1), Timeout = TimeSpan.FromSeconds(15) };
                    await NativeAotPublishFixture.WaitReadyAsync(http1, p1, logs1);

                    (await WaitForClickHouseCountAsync(connStr, projectId, tenantId, 2UL)).Should().Be(2UL, $"Logs:\n{logs1}");

                    await ExecPgAsync(
                        $"INSERT INTO public.chaos_events VALUES (3, '{Guid.NewGuid():D}', '{baseTs.AddSeconds(2):O}', '{tenantId}', 'pg-ins-3', 'page_view');"
                        + $"UPDATE public.chaos_events SET ev_id = '{Guid.NewGuid():D}', ses = 'pg-upd-3' WHERE seq_id = 3;"
                        + "DELETE FROM public.chaos_events WHERE seq_id = 1;"
                        + "TRUNCATE public.chaos_events;"
                        + "ALTER TABLE public.chaos_events ADD COLUMN extra_meta TEXT DEFAULT 'v2';"
                        + $"INSERT INTO public.chaos_events (seq_id, ev_id, ts, ten, ses, ev, extra_meta) VALUES (4, '{Guid.NewGuid():D}', '{baseTs.AddSeconds(3):O}', '{tenantId}', 'pg-drift-4', 'page_view', 'drifted');"
                        + $"INSERT INTO public.chaos_events (seq_id, ev_id, ts, ten, ses, ev, extra_meta) VALUES (5, 'not-a-valid-guid', '{baseTs.AddSeconds(4):O}', '{tenantId}', 'pg-poison-5', 'page_view', 'bad');"
                        + $"INSERT INTO public.chaos_events (seq_id, ev_id, ts, ten, ses, ev, extra_meta) VALUES (6, '{Guid.NewGuid():D}', '{baseTs.AddSeconds(5):O}', '{tenantId}', 'pg-after-poison-6', 'page_view', 'good');");

                    (await WaitForClickHouseCountAsync(connStr, projectId, tenantId, 6UL)).Should().Be(6UL, $"Logs:\n{logs1}");
                    (await CountQuarantineItemsAsync(http1, serverKey, "postgres_cdc")).Should().Be(1);
                }
                finally
                {
                    await StopEngineAsync(p1);
                }
            }

            await ExecPgAsync(
                $"INSERT INTO public.chaos_events (seq_id, ev_id, ts, ten, ses, ev, extra_meta) VALUES (7, '{Guid.NewGuid():D}', '{baseTs.AddSeconds(6):O}', '{tenantId}', 'pg-resume-7', 'page_view', 'resumed');");

            int port2 = NativeAotPublishFixture.GetFreeTcpPort();
            string url2 = $"http://127.0.0.1:{port2}";
            StringBuilder logs2 = new();

            using Process p2 = fx.StartEngine(url2, env, logs2);
            try
            {
                using HttpClient http2 = new() { BaseAddress = new Uri(url2), Timeout = TimeSpan.FromSeconds(15) };
                await NativeAotPublishFixture.WaitReadyAsync(http2, p2, logs2);

                (await WaitForClickHouseCountAsync(connStr, projectId, tenantId, 7UL)).Should().Be(7UL, $"Logs:\n{logs2}");
                await Task.Delay(1500);
                (await WaitForClickHouseCountAsync(connStr, projectId, tenantId, 7UL, 5)).Should().Be(7UL);
            }
            finally
            {
                await StopEngineAsync(p2);
            }
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task NativeAot_Wal_Backlog_Cap_Exhaustion_Refuses_With_503_And_Drains_Cleanly_On_Recovery()
    {
        (ClickHouseContainer ch, string directConn) = await StartClickHouseAsync();
        await using ClickHouseContainer _ch = ch;

        string workDir = Path.Combine(Path.GetTempPath(), $"nealytics_wal_cap_{Guid.NewGuid():N}");
        string walDir = Path.Combine(workDir, "wal");
        string schemaPath = Path.Combine(workDir, "schema.json");
        Directory.CreateDirectory(walDir);

        try
        {
            const string projectId = "chaos_walcap";
            const string tenantId = "t-walcap-1";
            const string serverKey = "k-chaos-walcap-server";

            TelemetryEngineOptions cfg = new()
            {
                IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                ProjectSchemas = [new() { ProjectId = projectId }],
            };
            await WriteSchemaAsync(schemaPath, cfg);

            await using ToggleableTcpProxy proxy = new(ch.Hostname, ch.GetMappedPublicPort(9000));
            string proxyConn = new ClickHouseConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = proxy.ListenPort,
                Database = "nealytics_core",
                User = "chaos",
                Password = "chaos-only-password",
            }.ToString();

            int port = NativeAotPublishFixture.GetFreeTcpPort();
            string url = $"http://127.0.0.1:{port}";
            StringBuilder logs = new();
            Dictionary<string, string> env = CreateEngineEnv(proxyConn, schemaPath, walDir);
            env["TelemetryEngine__WalMaxBacklogBytes"] = "4096";
            env["TelemetryEngine__DatabaseBatchCommitSize"] = "200";
            env["TelemetryEngine__ForceFlushIntervalSeconds"] = "2";

            using Process proc = fx.StartEngine(url, env, logs);
            try
            {
                using HttpClient http = new() { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };
                await NativeAotPublishFixture.WaitReadyAsync(http, proc, logs);

                proxy.Blackhole = true;
                proxy.DropActiveConnections();

                int accepted = 0;
                int refused503 = 0;
                string padding = new('x', 512);
                for (int i = 0; i < 40; i++)
                {
                    string payload = JsonSerializer.Serialize(new
                    {
                        eventId = Guid.NewGuid().ToString("D"),
                        timestamp = DateTime.UtcNow.ToString("O"),
                        projectId,
                        tenantId,
                        sessionId = $"cap-{i}",
                        eventType = "page_view",
                        pagePath = "/" + padding,
                    });
                    using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track")
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                    };
                    req.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage res = await http.SendAsync(req);
                    if (res.StatusCode == HttpStatusCode.Accepted)
                    {
                        accepted++;
                    }
                    else if (res.StatusCode == HttpStatusCode.ServiceUnavailable)
                    {
                        refused503++;
                    }
                    else
                    {
                        res.StatusCode.Should().BeOneOf(HttpStatusCode.Accepted, HttpStatusCode.ServiceUnavailable);
                    }
                }

                accepted.Should().BeGreaterThan(0);
                refused503.Should().BeGreaterThan(0);

                using (HttpResponseMessage health = await http.GetAsync("/health"))
                {
                    health.StatusCode.Should().Be(HttpStatusCode.OK);
                }

                proxy.Blackhole = false;

                ulong drained = await WaitForClickHouseCountAsync(directConn, projectId, tenantId, (ulong)accepted, 25);
                drained.Should().Be((ulong)accepted);

                DateTime retryDeadline = DateTime.UtcNow.AddSeconds(15);
                bool recoveredAdmission = false;
                while (DateTime.UtcNow < retryDeadline)
                {
                    string payload = JsonSerializer.Serialize(new
                    {
                        eventId = Guid.NewGuid().ToString("D"),
                        timestamp = DateTime.UtcNow.ToString("O"),
                        projectId,
                        tenantId,
                        sessionId = "cap-recovered",
                        eventType = "page_view",
                    });
                    using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track")
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                    };
                    req.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage res = await http.SendAsync(req);
                    if (res.StatusCode == HttpStatusCode.Accepted)
                    {
                        recoveredAdmission = true;
                        break;
                    }
                    await Task.Delay(250);
                }

                recoveredAdmission.Should().BeTrue();
                (await WaitForClickHouseCountAsync(directConn, projectId, tenantId, (ulong)(accepted + 1), 15))
                    .Should().Be((ulong)(accepted + 1));
            }
            finally
            {
                await StopEngineAsync(proc);
            }
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task NativeAot_Seccomp_Deny_IoUring_Falls_Back_In_Auto_And_Fails_Fast_In_Strict_Mode()
    {
        string seccompProfile = Path.Combine(fx.RepoRoot, "native", "deny-io-uring.json");
        File.Exists(seccompProfile).Should().BeTrue();

        string? hostLiburing = new[]
            {
                "/usr/lib/x86_64-linux-gnu/liburing.so.2",
                "/usr/lib/liburing.so.2",
                "/usr/lib64/liburing.so.2",
            }
            .FirstOrDefault(File.Exists);

        string workDir = Path.Combine(Path.GetTempPath(), $"nealytics_seccomp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            async Task<(int ExitCode, string Output)> RunSeccompContainerAsync(string walMode, int timeoutSeconds)
            {
                string walSub = Path.Combine(workDir, "wal-" + walMode);
                Directory.CreateDirectory(walSub);
                string schemaPath = Path.Combine(workDir, "schema-" + walMode + ".json");
                await WriteSchemaAsync(schemaPath, new TelemetryEngineOptions
                {
                    IngestionKeys = [new() { Key = "k-seccomp", Scope = "server", ProjectId = "sec_p" }],
                    ProjectSchemas = [new() { ProjectId = "sec_p" }],
                });

                string cmd = walMode == "auto"
                    ? "(/app/Nealytics.Engine --urls http://127.0.0.1:8080 >/tmp/out.log 2>&1 & PID=$!; "
                      + "for i in $(seq 1 40); do if /app/Nealytics.Engine --healthcheck --url http://127.0.0.1:8080/health >/dev/null 2>&1; then "
                      + "kill $PID 2>/dev/null || true; wait $PID 2>/dev/null || true; cat /tmp/out.log; exit 0; fi; sleep 0.25; done; "
                      + "kill $PID 2>/dev/null || true; cat /tmp/out.log; exit 99)"
                    : "/app/Nealytics.Engine --urls http://127.0.0.1:8080";

                ProcessStartInfo psi = new("docker")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                List<string> dockerArgs =
                [
                    "run", "--rm",
                    "--label", "nealytics.scope=e2e-seccomp",
                    "--security-opt", $"seccomp={seccompProfile}",
                    "-v", $"{fx.PublishDir}:/app:ro",
                ];
                if (hostLiburing is not null)
                {
                    dockerArgs.Add("-v");
                    dockerArgs.Add($"{hostLiburing}:/usr/lib/x86_64-linux-gnu/liburing.so.2:ro");
                }
                dockerArgs.AddRange(
                [
                    "-v", $"{walSub}:/wal",
                    "-v", $"{schemaPath}:/cfg/schema.json:ro",
                    "-e", "ASPNETCORE_ENVIRONMENT=Production",
                    "-e", "TelemetryEngine__ClickHouseConnectionString=Host=127.0.0.1;Port=9;Database=nealytics_core;User=u;Password=p",
                    "-e", "TelemetryEngine__SchemaFile=/cfg/schema.json",
                    "-e", "TelemetryEngine__WriteAheadLogDirectory=/wal",
                    "-e", $"TelemetryEngine__WalIoBackend={walMode}",
                    "-e", "TelemetryEngine__JwtSymmetricKey=seccomp-test-jwt-signing-key-64-bytes-long-0123456789abcdefghijk!",
                    "-e", "TelemetryEngine__JwtIssuer=seccomp-issuer",
                    "-e", "TelemetryEngine__JwtAudience=seccomp-audience",
                    "mcr.microsoft.com/dotnet/runtime-deps:10.0",
                    "/bin/sh", "-c", cmd,
                ]);
                foreach (string arg in dockerArgs)
                {
                    psi.ArgumentList.Add(arg);
                }

                using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch docker.");
                Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
                Task<string> stderr = proc.StandardError.ReadToEndAsync();
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(timeoutSeconds));
                await proc.WaitForExitAsync(cts.Token);
                return (proc.ExitCode, (await stdout) + "\n" + (await stderr));
            }

            (int autoExit, string autoOut) = await RunSeccompContainerAsync("auto", 30);
            autoExit.Should().Be(0, autoOut);
            autoOut.Should().Contain("managed");

            (int strictExit, string strictOut) = await RunSeccompContainerAsync("io_uring", 20);
            strictExit.Should().NotBe(0);
            strictExit.Should().NotBe(139);
            strictOut.Should().ContainAny("Operation not permitted", "EPERM", "NativeWalException", "io_uring");
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }
}
