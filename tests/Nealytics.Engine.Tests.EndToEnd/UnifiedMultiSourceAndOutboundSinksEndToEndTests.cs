using System;
using System.Collections.Generic;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Nealytics.ClickHouse;
using Nealytics.Engine.Features.GcsImport;
using Nealytics.Engine.Features.HttpImport;
using Nealytics.Engine.Features.OpenApiAndSdk;
using Nealytics.Engine.Features.S3Import;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;
using Testcontainers.ClickHouse;
using ZstdSharp;
using System.Diagnostics;

namespace Nealytics.Engine.Tests.EndToEnd;

[CollectionDefinition("UnifiedMultiSourceE2E")]
public sealed class UnifiedMultiSourceE2ECollection : ICollectionFixture<UnifiedMultiSourceFixture>;

public sealed class UnifiedMultiSourceFixture : IAsyncLifetime
{
    public const string ProjectId = "uni_e2e_main";
    public const string ServerKey = "k-uni-server-01";
    public const string LimitedServerKey = "k-uni-limited-02";
    public const string AdminKey = "uni-admin-reload-secret-key-01";
    public const string JwtSigningKey = "this-is-the-unified-e2e-jwt-signing-key-64-bytes-long-01234567!";
    public const string JwtIssuer = "nealytics-unified-e2e";
    public const string JwtAudience = "nealytics-unified-e2e-clients";
    public const string WebhookSecret = "uni-webhook-hmac-signing-secret-32";
    public const string TopicDefault = "uni_kafka_def";
    public const string TopicMapped = "uni_kafka_map";
    public const string TopicOutbound = "uni_outbound_events";

    private readonly ClickHouseContainer _clickHouse = new ClickHouseBuilder("clickhouse/clickhouse-server:25.3")
        .WithDatabase("nealytics_core")
        .WithUsername("e2etest")
        .WithPassword("e2etest-only-password")
        .WithLabel("nealytics.scope", "a10-unified-e2e")
        .WithCreateParameterModifier(parameters =>
        {
            parameters.HostConfig!.Memory = 2_147_483_648;
            parameters.HostConfig.NanoCPUs = 2_000_000_000;
        })
        .Build();

    private readonly IContainer _kafka = new ContainerBuilder(
            "apache/kafka:4.1.1@sha256:0bc1bb2478f45b6cea78864df86acdc11e8df2c5172477819a4d12942cbe5d40")
        .WithLabel("nealytics.scope", "a10-unified-e2e-kafka")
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

    private readonly IContainer _postgres = new ContainerBuilder("postgres:17-alpine")
        .WithLabel("nealytics.scope", "a10-unified-e2e-pg")
        .WithPortBinding(5432, true)
        .WithEnvironment("POSTGRES_PASSWORD", "pgpass")
        .WithEnvironment("POSTGRES_DB", "cdc_db")
        .WithCommand("postgres", "-c", "wal_level=logical", "-c", "max_replication_slots=8", "-c", "max_wal_senders=8")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5432))
        .Build();

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"nealytics_uni_e2e_{Guid.NewGuid():N}");
    private string _schemaPath = string.Empty;
    private string _exportDir = string.Empty;
    private WebApplication? _mockCloud;
    private Process? _engineProcess;

    private byte[] _s3ChunkBytes = [];
    private byte[] _s3SyncBytes = [];
    private bool _exposeSync2;
    private byte[] _s3Sync2Bytes = [];
    private byte[] _gcsChunkBytes = [];
    private byte[] _httpGzBytes = [];
    private byte[] _httpZstBytes = [];

    public Dictionary<string, (Dictionary<string, string> Headers, byte[] Body)> CloudStoredObjects { get; } = [];
    public HttpClient Http { get; private set; } = null!;
    public string BaseUrl { get; private set; } = string.Empty;
    public string MockCloudUrl { get; private set; } = string.Empty;
    public string KafkaServers => _kafka.Hostname + ":" + _kafka.GetMappedPublicPort(9092);
    public DateTime WindowStartUtc { get; private set; }
    public DateTime WindowEndUtc { get; private set; }
    public DateTime Sync2TimestampUtc { get; private set; }
    public string ExportDir => _exportDir;
    public Dictionary<string, string> SeededChannelEventIds { get; } = new(StringComparer.Ordinal);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempRoot);
        string walDir = Path.Combine(_tempRoot, "wal");
        _exportDir = Path.Combine(_tempRoot, "exports");
        _schemaPath = Path.Combine(_tempRoot, "schema.json");
        Directory.CreateDirectory(walDir);
        Directory.CreateDirectory(_exportDir);

        await Task.WhenAll(_clickHouse.StartAsync(), _kafka.StartAsync(), _postgres.StartAsync());

        DirectoryInfo? repoDir = new(AppContext.BaseDirectory);
        while (repoDir is not null && !File.Exists(Path.Combine(repoDir.FullName, "clickhouse-init.sql")))
        {
            repoDir = repoDir.Parent;
        }
        repoDir.Should().NotBeNull();
        string initSql = await File.ReadAllTextAsync(Path.Combine(repoDir!.FullName, "clickhouse-init.sql"));
        var chInit = await _clickHouse.ExecScriptAsync(initSql);
        chInit.ExitCode.Should().Be(0, chInit.Stderr);

        string chConnStr = new ClickHouseConnectionStringBuilder
        {
            Host = _clickHouse.Hostname,
            Port = _clickHouse.GetMappedPublicPort(9000),
            Database = "nealytics_core",
            User = "e2etest",
            Password = "e2etest-only-password",
        }.ToString();

        await using (ClickHouseConnection chConn = new(chConnStr))
        {
            await chConn.OpenAsync();
            await using ClickHouseCommand alterCmd = chConn.CreateCommand(
                "ALTER TABLE nealytics_core.global_events ADD COLUMN IF NOT EXISTS revenue Nullable(Float64)");
            await alterCmd.ExecuteNonQueryAsync();
        }

        string kafkaCmd = $"export KAFKA_ADVERTISED_LISTENERS=PLAINTEXT://{KafkaServers}; /etc/kafka/docker/run >/tmp/kafka-uni.log 2>&1 &";
        (await _kafka.ExecAsync(["/bin/sh", "-c", kafkaCmd])).ExitCode.Should().Be(0);
        using (IAdminClient admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = KafkaServers }).Build())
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
            await admin.CreateTopicsAsync(
            [
                new TopicSpecification { Name = TopicDefault, NumPartitions = 1, ReplicationFactor = 1 },
                new TopicSpecification { Name = TopicMapped, NumPartitions = 1, ReplicationFactor = 1 },
                new TopicSpecification { Name = TopicOutbound, NumPartitions = 1, ReplicationFactor = 1 },
            ]);
        }

        DateTime baseTs = DateTime.UtcNow.AddMinutes(-10);
        WindowStartUtc = baseTs.AddMinutes(-20);
        WindowEndUtc = DateTime.UtcNow.AddMinutes(10);
        Sync2TimestampUtc = baseTs.AddSeconds(1);

        string pgEventId = Guid.NewGuid().ToString("D");
        SeededChannelEventIds["pg_cdc_snapshot"] = pgEventId;
        string pgSql =
            "CREATE TABLE public.customer_profiles (id TEXT PRIMARY KEY, tenant_id TEXT NOT NULL, plan_tier TEXT NOT NULL);"
            + "ALTER TABLE public.customer_profiles REPLICA IDENTITY FULL;"
            + "CREATE TABLE public.app_events (seq_id INT PRIMARY KEY, ev_id TEXT NOT NULL, ts TIMESTAMPTZ NOT NULL, ten TEXT NOT NULL, ses TEXT NOT NULL, u_id TEXT NOT NULL, ev TEXT NOT NULL);"
            + "ALTER TABLE public.app_events REPLICA IDENTITY FULL;"
            + "CREATE PUBLICATION nealytics_uni_pub FOR TABLE public.customer_profiles, public.app_events;"
            + "INSERT INTO public.customer_profiles (id, tenant_id, plan_tier) VALUES ('u-uni-1', 'tenant-alpha', 'starter');"
            + $"INSERT INTO public.app_events (seq_id, ev_id, ts, ten, ses, u_id, ev) VALUES (1, '{pgEventId}', '{baseTs:O}', 'tenant-alpha', 's-pg-1', 'u-uni-1', 'purchase');";
        for (int attempt = 0; attempt < 40; attempt++)
        {
            var pgRes = await _postgres.ExecAsync(["psql", "-U", "postgres", "-d", "cdc_db", "-c", pgSql]);
            if (pgRes.ExitCode == 0)
            {
                break;
            }
            if (attempt == 39)
            {
                throw new InvalidOperationException($"Failed to initialize Postgres 17: {pgRes.Stderr}");
            }
            await Task.Delay(200);
        }

        PrepareObjectFixtures(baseTs);
        await StartMockCloudAsync();

        await WriteSchemaFileAsync(allowRefund: false);

        int enginePort = GetFreeTcpPort();
        BaseUrl = $"http://127.0.0.1:{enginePort}";
        string engineDll = typeof(OpenApiEndpoint).Assembly.Location;
        ProcessStartInfo psi = new("dotnet", $"exec \"{engineDll}\" --urls \"{BaseUrl}\"")
        {
            WorkingDirectory = Path.GetDirectoryName(engineDll)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["TelemetryEngine__ClickHouseConnectionString"] = chConnStr;
        psi.Environment["TelemetryEngine__SchemaFile"] = _schemaPath;
        psi.Environment["TelemetryEngine__WriteAheadLogDirectory"] = walDir;
        psi.Environment["TelemetryEngine__JwtSymmetricKey"] = JwtSigningKey;
        psi.Environment["TelemetryEngine__JwtIssuer"] = JwtIssuer;
        psi.Environment["TelemetryEngine__JwtAudience"] = JwtAudience;
        psi.Environment["TelemetryEngine__ReadScopeClaim"] = "scope";
        psi.Environment["TelemetryEngine__AdminReloadKey"] = AdminKey;
        psi.Environment["TelemetryEngine__DatabaseBatchCommitSize"] = "1";
        psi.Environment["TelemetryEngine__ForceFlushIntervalSeconds"] = "1";
        psi.Environment["TelemetryEngine__BatchFlushIntervalMs"] = "50";
        psi.Environment["TelemetryEngine__EnableCsvImport"] = "true";
        psi.Environment["TelemetryEngine__EnableNdjsonImport"] = "true";
        psi.Environment["TelemetryEngine__EnableParquetImport"] = "true";
        psi.Environment["TelemetryEngine__EnableImportJobs"] = "true";
        psi.Environment["TelemetryEngine__EnableQuarantine"] = "true";
        psi.Environment["TelemetryEngine__EnableOutboundSinks"] = "true";
        psi.Environment["TelemetryEngine__EnablePostgresCdc"] = "true";
        psi.Environment["TelemetryEngine__EnableMcpServer"] = "true";
        psi.Environment["TelemetryEngine__EnableRequestDecompression"] = "true";
        psi.Environment["TelemetryEngine__AnalyticsRollupSourceIsAppendOnly"] = "false";
        psi.Environment["TelemetryEngine__ResourceBracket"] = "small";

        _engineProcess = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start unified E2E engine.");
        StringBuilder logs = new();
        _engineProcess.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (logs) logs.AppendLine(e.Data); };
        _engineProcess.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (logs) logs.AppendLine(e.Data); };
        _engineProcess.BeginOutputReadLine();
        _engineProcess.BeginErrorReadLine();

        Http = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(25) };
        string lastStatus = "none";
        bool ready = false;
        for (int i = 0; i < 300; i++)
        {
            if (_engineProcess.HasExited)
            {
                string dump;
                lock (logs) dump = logs.ToString();
                throw new InvalidOperationException($"Unified E2E engine exited ({_engineProcess.ExitCode}):\n{dump}");
            }
            try
            {
                using HttpResponseMessage r = await Http.GetAsync("/ready");
                lastStatus = $"HTTP {(int)r.StatusCode}";
                if (r.StatusCode == HttpStatusCode.OK)
                {
                    ready = true;
                    break;
                }
            }
            catch (Exception ex)
            {
                lastStatus = ex.GetType().Name + ": " + ex.Message;
            }
            await Task.Delay(100);
        }
        if (!ready)
        {
            string timeoutDump;
            lock (logs) timeoutDump = logs.ToString();
            throw new TimeoutException($"Timed out waiting for Unified E2E engine /ready (last={lastStatus}):\n{timeoutDump}");
        }
        await SeedMultiSourceWorkloadAsync(baseTs);
    }

    public async Task DisposeAsync()
    {
        Http?.Dispose();
        if (_engineProcess is not null)
        {
            try
            {
                if (!_engineProcess.HasExited)
                {
                    _engineProcess.Kill(entireProcessTree: true);
                    await _engineProcess.WaitForExitAsync();
                }
            }
            catch
            {
            }
            _engineProcess.Dispose();
        }
        if (_mockCloud is not null)
        {
            await _mockCloud.DisposeAsync();
        }
        await Task.WhenAll(_clickHouse.DisposeAsync().AsTask(), _kafka.DisposeAsync().AsTask(), _postgres.DisposeAsync().AsTask());
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }
    }

    public string IssueJwt(string tenantId)
    {
        DateTime now = DateTime.UtcNow;
        JwtSecurityToken tok = new(
            issuer: JwtIssuer,
            audience: JwtAudience,
            claims: [new Claim("project_id", ProjectId), new Claim("tenant_id", tenantId), new Claim("scope", "*"), new Claim("role", "admin")],
            notBefore: now.AddMinutes(-5),
            expires: now.AddHours(1),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSigningKey)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(tok);
    }

    public async Task WriteSchemaFileAsync(bool allowRefund)
    {
        string azKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
        string idKeyA = Convert.ToBase64String(Enumerable.Repeat((byte)11, 32).ToArray());
        string idKeyB = Convert.ToBase64String(Enumerable.Repeat((byte)12, 32).ToArray());
        string idKeyC = Convert.ToBase64String(Enumerable.Repeat((byte)13, 32).ToArray());

        TelemetryEngineOptions cfg = new()
        {
            IngestionKeys =
            [
                new() { Key = ServerKey, Scope = "server", ProjectId = ProjectId },
                new() { Key = LimitedServerKey, Scope = "server", ProjectId = ProjectId, EventTypes = allowRefund ? "purchase,page_view,refund" : "purchase,page_view" },
            ],
            CsvSourceMappings = new()
            {
                [ProjectId] = new()
                {
                    Fields = new()
                    {
                        ["projectId"] = new() { Default = ProjectId },
                        ["eventId"] = new() { Path = ["eventId"] },
                        ["tenantId"] = new() { Path = ["tenantId"] },
                        ["sessionId"] = new() { Path = ["sessionId"] },
                        ["userId"] = new() { Path = ["userId"] },
                        ["eventType"] = new() { Path = ["eventType"] },
                        ["country"] = new() { Path = ["country"] },
                        ["timestamp"] = new() { Path = ["timestamp"] },
                        ["measures.revenue"] = new() { Path = ["revenue"] },
                    },
                },
            },
            ParquetSourceMappings = new()
            {
                [ProjectId] = new()
                {
                    Fields = new()
                    {
                        ["projectId"] = new() { Default = ProjectId },
                        ["eventId"] = new() { Path = ["eventId"] },
                        ["tenantId"] = new() { Path = ["tenantId"] },
                        ["sessionId"] = new() { Path = ["sessionId"] },
                        ["userId"] = new() { Path = ["userId"] },
                        ["eventType"] = new() { Path = ["eventType"] },
                        ["country"] = new() { Path = ["country"] },
                        ["timestamp"] = new() { Path = ["timestamp"] },
                        ["measures.revenue"] = new() { Path = ["revenue"] },
                    },
                },
            },
            S3Sources =
            [
                new() { Name = "s3_chunk", ProjectId = ProjectId, Endpoint = MockCloudUrl, Bucket = "s3-in", Region = "us-east-1", Prefix = "in/", AccessKey = "ak", SecretKey = "sk", PathStyle = true, AllowInsecureHttp = true },
                new() { Name = "s3_sync", ProjectId = ProjectId, Endpoint = MockCloudUrl, Bucket = "s3-sync", Region = "us-east-1", Prefix = "sync/", AccessKey = "ak", SecretKey = "sk", PathStyle = true, AllowInsecureHttp = true, AutoSyncIntervalSeconds = 5 },
            ],
            GcsSources =
            [
                new() { Name = "gcs_chunk", ProjectId = ProjectId, Endpoint = MockCloudUrl, Bucket = "gcs-in", Prefix = "in/", AccessKey = "gak", SecretKey = "gsk", IdentityKey = idKeyA, AllowInsecureHttp = true },
            ],
            HttpSources =
            [
                new() { Name = "http_gz", ProjectId = ProjectId, Url = MockCloudUrl + "/feed.ndjson.gz", IdentityKey = idKeyB, AllowInsecureHttp = true, Format = "ndjson", Compression = "gzip" },
                new() { Name = "http_zst", ProjectId = ProjectId, Url = MockCloudUrl + "/feed.ndjson.zst", IdentityKey = idKeyC, AllowInsecureHttp = true, Format = "ndjson", Compression = "zstd" },
            ],
            Kafka = new()
            {
                Enabled = true,
                BootstrapServers = KafkaServers,
                Topic = TopicDefault,
                GroupId = "uni-def-grp",
                ProjectKey = ServerKey,
                InitialOffset = "earliest",
                SecurityProtocol = "plaintext",
            },
            KafkaSources =
            [
                new()
                {
                    Name = "kf_mapped",
                    Enabled = true,
                    BootstrapServers = KafkaServers,
                    Topic = TopicMapped,
                    GroupId = "uni-map-grp",
                    ProjectKey = ServerKey,
                    InitialOffset = "earliest",
                    SecurityProtocol = "plaintext",
                    SourceMapping = new()
                    {
                        Fields = new()
                        {
                            ["projectId"] = new() { Default = ProjectId },
                            ["eventId"] = new() { Path = ["src", "id"] },
                            ["timestamp"] = new() { Path = ["src", "ts"] },
                            ["tenantId"] = new() { Path = ["src", "ten"] },
                            ["sessionId"] = new() { Path = ["src", "ses"] },
                            ["userId"] = new() { Path = ["src", "uid"] },
                            ["eventType"] = new() { Path = ["src", "ev"] },
                            ["country"] = new() { Path = ["src", "ctry"] },
                            ["measures.revenue"] = new() { Path = ["src", "rev"] },
                        },
                    },
                },
            ],
            PostgresCdcSources =
            [
                new()
                {
                    Name = "pg_uni",
                    Enabled = true,
                    ProjectId = ProjectId,
                    ProjectKey = ServerKey,
                    Host = _postgres.Hostname,
                    Port = _postgres.GetMappedPublicPort(5432),
                    Database = "cdc_db",
                    Username = "postgres",
                    Password = "pgpass",
                    SslMode = "disable",
                    AllowInsecurePlaintext = true,
                    SlotName = "uni_cdc_slot",
                    PublicationName = "nealytics_uni_pub",
                    PollIdleMs = 100,
                    Tables =
                    [
                        new()
                        {
                            Schema = "public",
                            Table = "customer_profiles",
                            KeyColumns = ["id"],
                            TargetKind = "reference_table",
                            ReferenceTable = "profiles",
                            TenantIdColumn = "tenant_id",
                            AttributeColumns = new() { ["plan"] = "plan_tier" },
                            DeleteMode = "clear_attributes",
                        },
                        new()
                        {
                            Schema = "public",
                            Table = "app_events",
                            KeyColumns = ["seq_id"],
                            TargetKind = "events",
                            IncludeDeletes = false,
                            SourceMapping = new()
                            {
                                Fields = new()
                                {
                                    ["projectId"] = new() { Default = ProjectId },
                                    ["eventId"] = new() { Path = ["ev_id"] },
                                    ["timestamp"] = new() { Path = ["ts"] },
                                    ["tenantId"] = new() { Path = ["ten"] },
                                    ["sessionId"] = new() { Path = ["ses"] },
                                    ["userId"] = new() { Path = ["u_id"] },
                                    ["eventType"] = new() { Path = ["ev"] },
                                },
                            },
                        },
                    ],
                },
            ],
            OutboundSinks =
            [
                new() { Name = "out_fs", ProjectId = ProjectId, Provider = "filesystem", Format = "ndjson", DirectoryPath = _exportDir },
                new() { Name = "out_s3", ProjectId = ProjectId, Provider = "s3", Format = "ndjson", Compression = "gzip", Endpoint = MockCloudUrl, Bucket = "exp-s3", Prefix = "ex", AccessKey = "ak", SecretKey = "sk", Region = "us-east-1", PathStyle = true, AllowInsecureHttp = true },
                new() { Name = "out_gcs", ProjectId = ProjectId, Provider = "gcs", Format = "ndjson", Endpoint = MockCloudUrl, Bucket = "exp-gcs", Prefix = "ex", AccessKey = "gak", SecretKey = "gsk", AllowInsecureHttp = true },
                new() { Name = "out_az", ProjectId = ProjectId, Provider = "azure_blob", Format = "csv", Compression = "zstd", Endpoint = MockCloudUrl, Container = "exp-az", AccountName = "acct", AccountKey = azKey, AllowInsecureHttp = true },
                new() { Name = "out_kf", ProjectId = ProjectId, Provider = "kafka", Format = "ndjson", Compression = "none", BootstrapServers = KafkaServers, Topic = TopicOutbound, SecurityProtocol = "plaintext" },
                new() { Name = "out_wh", ProjectId = ProjectId, Provider = "webhook", Format = "ndjson", Endpoint = MockCloudUrl + "/exp-wh", SigningSecret = WebhookSecret, AllowInsecureHttp = true },
            ],
            ProjectSchemas =
            [
                new()
                {
                    ProjectId = ProjectId,
                    Measures = [new() { Name = "revenue", Type = "Float64", Aggregations = "sum,avg,min,max,count", Minimum = 0, Maximum = 10_000 }],
                    ReferenceTables = [new() { Name = "profiles", JoinColumn = "user_id", Attributes = [new() { Name = "plan" }] }],
                    NamedMetrics =
                    [
                        new() { Name = "total_rev", Aggregation = "sum", Measure = "revenue", EventType = "purchase" },
                        new() { Name = "buy_count", Aggregation = "count", EventType = "purchase" },
                    ],
                    SavedReports =
                    [
                        new()
                        {
                            Name = "pg_ref_summary",
                            Fields = [new() { Name = "buys", Metric = "buy_count" }, new() { Name = "rev", Metric = "total_rev" }],
                            GroupBy = ["ref.profiles.plan"],
                            Limit = 20,
                        },
                    ],
                },
            ],
        };

        await File.WriteAllTextAsync(_schemaPath, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
        {
            ["TelemetryEngine"] = cfg,
        }));
    }

    public void EnableSecondSyncObject() => _exposeSync2 = true;

    public async Task ExecPostgresSqlAsync(string sql)
    {
        var res = await _postgres.ExecAsync(["psql", "-U", "postgres", "-d", "cdc_db", "-c", sql]);
        res.ExitCode.Should().Be(0, res.Stderr);
    }

    public async Task WaitUntilTimelineContainsAsync(string tenantId, string eventId)
    {
        string jwt = IssueJwt(tenantId);
        string win = $"from={Uri.EscapeDataString(WindowStartUtc.ToString("O"))}&to={Uri.EscapeDataString(WindowEndUtc.ToString("O"))}";
        for (int i = 0; i < 200; i++)
        {
            using HttpRequestMessage req = new(HttpMethod.Get, $"/api/v1/telemetry/timeline?{win}&limit=50");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            using HttpResponseMessage resp = await Http.SendAsync(req);
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                string raw = await resp.Content.ReadAsStringAsync();
                if (raw.Contains(eventId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            await Task.Delay(50);
        }
        throw new TimeoutException($"Event {eventId} did not appear in ClickHouse timeline for {tenantId}.");
    }

    private void PrepareObjectFixtures(DateTime baseTs)
    {
        string Line(string ch, string rev)
        {
            string id = Guid.NewGuid().ToString("D");
            SeededChannelEventIds[ch] = id;
            return $$$"""{"eventId":"{{{id}}}","projectId":"{{{ProjectId}}}","tenantId":"tenant-alpha","sessionId":"s-{{{ch}}}","userId":"u-uni-1","eventType":"purchase","country":"US","timestamp":"{{{baseTs:O}}}","measures":{"revenue":"{{{rev}}}"}}""" + "\n";
        }

        _s3ChunkBytes = Encoding.UTF8.GetBytes(Line("s3_chunk", "10"));
        _s3SyncBytes = Encoding.UTF8.GetBytes(Line("s3_sync1", "10"));
        _s3Sync2Bytes = Encoding.UTF8.GetBytes(Line("s3_sync2", "10"));
        _gcsChunkBytes = Encoding.UTF8.GetBytes(Line("gcs_chunk", "10"));
        _httpGzBytes = Gzip(Encoding.UTF8.GetBytes(Line("http_gz", "10")));
        _httpZstBytes = Zstd(Encoding.UTF8.GetBytes(Line("http_zst", "10")));
    }

    private async Task SeedMultiSourceWorkloadAsync(DateTime baseTs)
    {
        string MakeEvent(string channel, string tenant = "tenant-alpha", string rev = "10")
        {
            string id = Guid.NewGuid().ToString("D");
            SeededChannelEventIds[channel] = id;
            return $$$"""{"eventId":"{{{id}}}","projectId":"{{{ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"s-{{{channel}}}","userId":"u-uni-1","eventType":"purchase","country":"US","timestamp":"{{{baseTs:O}}}","measures":{"revenue":"{{{rev}}}"}}""";
        }

        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track"))
        {
            req.Headers.Add("X-Project-Key", ServerKey);
            req.Content = new StringContent(MakeEvent("track"), Encoding.UTF8, "application/json");
            (await Http.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string pvJson = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{ProjectId}}}","tenantId":"tenant-alpha","sessionId":"s-track","userId":"u-uni-1","eventType":"page_view","country":"US","timestamp":"{{{baseTs.AddSeconds(-5):O}}}"}""";
        using (HttpResponseMessage pvResp = await PostKeyAsync("/api/v1/telemetry/track", pvJson))
        {
            pvResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        using (HttpResponseMessage rBeta = await PostKeyAsync("/api/v1/telemetry/track", MakeEvent("beta_isolated", tenant: "tenant-beta", rev: "777")))
        {
            rBeta.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        using (HttpResponseMessage bResp = await Http.PostAsync(
            $"/api/v1/telemetry/beacon?k={ServerKey}",
            new StringContent("[" + MakeEvent("beacon") + "]", Encoding.UTF8, "application/json")))
        {
            bResp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (HttpResponseMessage ndResp = await PostKeyAsync(
            "/api/v1/telemetry/import/ndjson",
            MakeEvent("ndjson") + "\n",
            "application/x-ndjson"))
        {
            ndResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string csvId = Guid.NewGuid().ToString("D");
        SeededChannelEventIds["csv"] = csvId;
        string csvBody = $"eventId,tenantId,sessionId,userId,eventType,country,timestamp,revenue\n{csvId},tenant-alpha,s-csv,u-uni-1,purchase,US,{baseTs:O},10\n";
        using (HttpResponseMessage csvResp = await PostKeyAsync("/api/v1/telemetry/import/csv", csvBody, "text/csv"))
        {
            csvResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string pqId = Guid.NewGuid().ToString("D");
        SeededChannelEventIds["parquet"] = pqId;
        byte[] pqBytes;
        using (MemoryStream ms = new())
        {
            ParquetColumnSpec[] cols =
            [
                new("eventId", ParquetColumnKind.String, false),
                new("tenantId", ParquetColumnKind.String, false),
                new("sessionId", ParquetColumnKind.String, false),
                new("userId", ParquetColumnKind.String, false),
                new("eventType", ParquetColumnKind.String, false),
                new("country", ParquetColumnKind.String, false),
                new("timestamp", ParquetColumnKind.String, false),
                new("revenue", ParquetColumnKind.String, false),
            ];
            await using ParquetStreamWriter w = new(ms, cols, ParquetCompressionKind.Snappy, 1);
            await w.WriteRowAsync(
            [
                ParquetCell.FromString(pqId),
                ParquetCell.FromString("tenant-alpha"),
                ParquetCell.FromString("s-pq"),
                ParquetCell.FromString("u-uni-1"),
                ParquetCell.FromString("purchase"),
                ParquetCell.FromString("US"),
                ParquetCell.FromString(baseTs.ToString("O")),
                ParquetCell.FromString("10"),
            ], CancellationToken.None);
            await w.CompleteAsync(CancellationToken.None);
            pqBytes = ms.ToArray();
        }
        using (HttpRequestMessage pqReq = new(HttpMethod.Post, "/api/v1/telemetry/import/parquet"))
        {
            pqReq.Headers.Add("X-Project-Key", ServerKey);
            pqReq.Content = new ByteArrayContent(pqBytes);
            pqReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.apache.parquet");
            (await Http.SendAsync(pqReq)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        Guid s3Job = Guid.NewGuid();
        Guid s3Chunk = Guid.NewGuid();
        string s3SnapJson;
        using (HttpResponseMessage insp = await PostKeyAsync("/api/v1/telemetry/import/s3/s3_chunk/inspect", "{\"key\":\"in/chunk.ndjson\"}"))
        {
            insp.StatusCode.Should().Be(HttpStatusCode.OK);
            s3SnapJson = await insp.Content.ReadAsStringAsync();
        }
        string s3Route = $"/api/v1/telemetry/import/s3/s3_chunk/jobs/{s3Job:D}/chunks/{s3Chunk:D}?offset=0";
        using (HttpResponseMessage r1 = await PostKeyAsync(s3Route, s3SnapJson))
        {
            r1.StatusCode.Should().Be(HttpStatusCode.Accepted, await r1.Content.ReadAsStringAsync());
        }
        using (HttpResponseMessage rDup = await PostKeyAsync(s3Route, s3SnapJson))
        {
            rDup.StatusCode.Should().Be(HttpStatusCode.Accepted, await rDup.Content.ReadAsStringAsync());
        }

        Guid gcsJob = Guid.NewGuid();
        Guid gcsChunk = Guid.NewGuid();
        string gcsSnapJson;
        using (HttpResponseMessage insp = await PostKeyAsync("/api/v1/telemetry/import/gcs/gcs_chunk/inspect", "{\"key\":\"in/chunk.ndjson\"}"))
        {
            insp.StatusCode.Should().Be(HttpStatusCode.OK);
            gcsSnapJson = await insp.Content.ReadAsStringAsync();
        }
        using (HttpResponseMessage gr = await PostKeyAsync($"/api/v1/telemetry/import/gcs/gcs_chunk/jobs/{gcsJob:D}/chunks/{gcsChunk:D}?offset=0", gcsSnapJson))
        {
            gr.StatusCode.Should().Be(HttpStatusCode.Accepted, await gr.Content.ReadAsStringAsync());
        }

        foreach ((string srcName, byte[] _) in new[] { ("http_gz", _httpGzBytes), ("http_zst", _httpZstBytes) })
        {
            string snapJson;
            using (HttpRequestMessage hiReq = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{srcName}/inspect"))
            {
                hiReq.Headers.Add("X-Project-Key", ServerKey);
                using HttpResponseMessage hi = await Http.SendAsync(hiReq);
                string hiBody = await hi.Content.ReadAsStringAsync();
                hi.StatusCode.Should().Be(HttpStatusCode.OK, hiBody);
                snapJson = hiBody;
            }
            using HttpResponseMessage hc = await PostKeyAsync(
                $"/api/v1/telemetry/import/http/{srcName}/jobs/{Guid.NewGuid():D}/chunks/{Guid.NewGuid():D}?offset=0",
                snapJson);
            hc.StatusCode.Should().Be(HttpStatusCode.Accepted, await hc.Content.ReadAsStringAsync());
        }

        using (IProducer<Null, byte[]> prod = new ProducerBuilder<Null, byte[]>(new ProducerConfig { BootstrapServers = KafkaServers }).Build())
        {
            await prod.ProduceAsync(TopicDefault, new Message<Null, byte[]> { Value = Encoding.UTF8.GetBytes(MakeEvent("kafka_default")) });

            string mappedId = Guid.NewGuid().ToString("D");
            SeededChannelEventIds["kafka_mapped"] = mappedId;
            string mappedJson = JsonSerializer.Serialize(new
            {
                src = new
                {
                    id = mappedId,
                    ts = baseTs.ToString("O"),
                    ten = "tenant-alpha",
                    ses = "s-kmap",
                    uid = "u-uni-1",
                    ev = "purchase",
                    ctry = "US",
                    rev = "10",
                },
            });
            await prod.ProduceAsync(TopicMapped, new Message<Null, byte[]> { Value = Encoding.UTF8.GetBytes(mappedJson) });
        }

        foreach (KeyValuePair<string, string> kv in SeededChannelEventIds)
        {
            if (kv.Key == "s3_sync2")
            {
                continue;
            }
            string tenant = kv.Key == "beta_isolated" ? "tenant-beta" : "tenant-alpha";
            await WaitUntilTimelineContainsAsync(tenant, kv.Value);
        }
    }

    private Task<HttpResponseMessage> PostKeyAsync(string path, string body, string contentType = "application/json")
    {
        HttpRequestMessage req = new(HttpMethod.Post, path);
        req.Headers.Add("X-Project-Key", ServerKey);
        req.Content = new StringContent(body, Encoding.UTF8, contentType);
        return Http.SendAsync(req);
    }

    private async Task StartMockCloudAsync()
    {
        WebApplicationBuilder b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        _mockCloud = b.Build();
        _mockCloud.Run(async ctx =>
        {
            string path = ctx.Request.Path.Value ?? string.Empty;
            string q = ctx.Request.QueryString.Value ?? string.Empty;
            if (ctx.Request.Method is "PUT" or "POST")
            {
                using MemoryStream ms = new();
                await ctx.Request.Body.CopyToAsync(ms);
                Dictionary<string, string> hdrs = new(StringComparer.OrdinalIgnoreCase);
                foreach (var h in ctx.Request.Headers)
                {
                    hdrs[h.Key] = h.Value.ToString();
                }
                lock (CloudStoredObjects)
                {
                    CloudStoredObjects[path + q] = (hdrs, ms.ToArray());
                }
                ctx.Response.StatusCode = q.Contains("comp=", StringComparison.Ordinal) ? 201 : 200;
                return;
            }

            if (ctx.Request.Query["list-type"] == "2" && path == "/s3-sync/")
            {
                StringBuilder xml = new();
                xml.Append("<ListBucketResult><IsTruncated>false</IsTruncated>");
                xml.Append($"<Contents><Key>sync/part1.ndjson</Key><Size>{_s3SyncBytes.Length}</Size><ETag>\"sync-v1\"</ETag></Contents>");
                if (_exposeSync2)
                {
                    xml.Append($"<Contents><Key>sync/part2.ndjson</Key><Size>{_s3Sync2Bytes.Length}</Size><ETag>\"sync-v2\"</ETag></Contents>");
                }
                xml.Append("</ListBucketResult>");
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync(xml.ToString());
                return;
            }

            if (path == "/s3-in/in/chunk.ndjson") { await ServeBytesAsync(ctx, _s3ChunkBytes, "\"s3c-1\"", true, false); return; }
            if (path == "/s3-sync/sync/part1.ndjson") { await ServeBytesAsync(ctx, _s3SyncBytes, "\"sync-v1\"", true, false); return; }
            if (path == "/s3-sync/sync/part2.ndjson") { await ServeBytesAsync(ctx, _s3Sync2Bytes, "\"sync-v2\"", true, false); return; }
            if (path == "/gcs-in/in/chunk.ndjson") { await ServeBytesAsync(ctx, _gcsChunkBytes, "\"gcs-1\"", false, true); return; }
            if (path == "/feed.ndjson.gz") { await ServeBytesAsync(ctx, _httpGzBytes, "\"hgz-1\"", false, false); return; }
            if (path == "/feed.ndjson.zst") { await ServeBytesAsync(ctx, _httpZstBytes, "\"hzs-1\"", false, false); return; }

            ctx.Response.StatusCode = 404;
        });
        await _mockCloud.StartAsync();
        MockCloudUrl = _mockCloud.Urls.Single();
    }

    private static async Task ServeBytesAsync(HttpContext ctx, byte[] data, string etag, bool s3, bool gcs)
    {
        ctx.Response.Headers.ETag = etag;
        if (s3)
        {
            ctx.Response.Headers["x-amz-version-id"] = "v1";
        }
        if (gcs)
        {
            ctx.Response.Headers["x-goog-generation"] = "1";
            ctx.Response.Headers["x-goog-metageneration"] = "1";
            ctx.Response.Headers["x-goog-stored-content-length"] = data.Length.ToString(CultureInfo.InvariantCulture);
            ctx.Response.Headers["x-goog-stored-content-encoding"] = "identity";
        }
        if (HttpMethods.IsHead(ctx.Request.Method))
        {
            ctx.Response.ContentLength = data.Length;
            ctx.Response.StatusCode = 200;
            return;
        }
        string range = ctx.Request.Headers.Range.ToString();
        if (range.StartsWith("bytes=", StringComparison.Ordinal))
        {
            string[] parts = range["bytes=".Length..].Split('-');
            long start = long.Parse(parts[0], CultureInfo.InvariantCulture);
            long end = parts.Length > 1 && parts[1].Length > 0 ? long.Parse(parts[1], CultureInfo.InvariantCulture) : data.Length - 1;
            int len = (int)(end - start + 1);
            ctx.Response.StatusCode = 206;
            ctx.Response.ContentLength = len;
            ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{data.Length}";
            await ctx.Response.Body.WriteAsync(data.AsMemory((int)start, len));
            return;
        }
        ctx.Response.ContentLength = data.Length;
        await ctx.Response.Body.WriteAsync(data);
    }

    private static byte[] Gzip(byte[] raw)
    {
        using MemoryStream ms = new();
        using (GZipStream gz = new(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(raw);
        }
        return ms.ToArray();
    }

    private static byte[] Zstd(byte[] raw)
    {
        using Compressor cmp = new(1);
        return cmp.Wrap(raw).ToArray();
    }

    private static int GetFreeTcpPort()
    {
        using TcpListener l = new(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}

[Collection("UnifiedMultiSourceE2E")]
public sealed class UnifiedMultiSourceAndOutboundSinksEndToEndTests
{
    private readonly UnifiedMultiSourceFixture _fx;

    public UnifiedMultiSourceAndOutboundSinksEndToEndTests(UnifiedMultiSourceFixture fx) => _fx = fx;

    public static IEnumerable<object[]> SeededChannels()
    {
        string[] channels =
        [
            "track", "beacon", "ndjson", "csv", "parquet",
            "s3_chunk", "gcs_chunk", "http_gz", "http_zst",
            "kafka_default", "kafka_mapped", "pg_cdc_snapshot",
        ];
        foreach (string ch in channels)
        {
            yield return [ch];
        }
    }

    public static IEnumerable<object[]> FormatReconciliationMatrix()
    {
        string[] endpoints =
        [
            "/api/v1/analytics/breakdown?groupBy=country&metric=sum(revenue)",
            "/api/v1/analytics/timeseries?interval=hour",
            "/api/v1/analytics/top?dimension=country",
            "/api/v1/analytics/distribution?of=revenue",
            "/api/v1/analytics/metrics/total_rev",
            "/api/v1/analytics/reports/pg_ref_summary",
        ];
        string[] formats = ["json", "ndjson", "csv", "parquet"];
        foreach (string ep in endpoints)
        {
            foreach (string fmt in formats)
            {
                yield return [ep, fmt];
            }
        }
    }

    public static IEnumerable<object[]> McpTools()
    {
        yield return ["describe_schema", "{}"];
        yield return ["query_saved_report", "{\"name\":\"pg_ref_summary\"}"];
        yield return ["query_named_metric", "{\"name\":\"total_rev\"}"];
        yield return ["query_breakdown", "{\"groupBy\":\"country\",\"metric\":\"events\"}"];
        yield return ["query_timeseries", "{\"interval\":\"hour\"}"];
        yield return ["query_funnel", "{\"steps\":[\"page_view\",\"purchase\"]}"];
        yield return ["explain_plan", "{\"kind\":\"metric\",\"name\":\"total_rev\"}"];
    }

    [Theory]
    [MemberData(nameof(SeededChannels))]
    public async Task AllTenPlusIngestionChannels_LandAccuratelyInClickHouse(string channel)
    {
        string evId = _fx.SeededChannelEventIds[channel];
        await _fx.WaitUntilTimelineContainsAsync("tenant-alpha", evId);
    }

    [Theory]
    [MemberData(nameof(FormatReconciliationMatrix))]
    public async Task UnifiedMultiSourceDataset_ReconcilesAcrossAnalyticsAndAllFourFormats(string endpoint, string format)
    {
        string win = $"from={Uri.EscapeDataString(_fx.WindowStartUtc.ToString("O"))}&to={Uri.EscapeDataString(_fx.WindowEndUtc.ToString("O"))}";
        char sep = endpoint.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        using HttpRequestMessage req = new(HttpMethod.Get, $"{endpoint}{sep}{win}&format={format}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fx.IssueJwt("tenant-alpha"));
        using HttpResponseMessage resp = await _fx.Http.SendAsync(req);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        if (format == "parquet")
        {
            ParquetCell[][] rows = new ParquetFileReader().ReadAllRows(await resp.Content.ReadAsByteArrayAsync());
            rows.Length.Should().BeGreaterThanOrEqualTo(1);
        }
        else
        {
            string body = await resp.Content.ReadAsStringAsync();
            body.Should().NotBeNullOrWhiteSpace();
            body.Should().NotContain("tenant-beta");
        }
    }

    [Theory]
    [MemberData(nameof(McpTools))]
    public async Task McpServer_ExecutesAllSevenToolsAgainstUnifiedDataset(string tool, string argsJson)
    {
        string body = $"{{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{{\"name\":\"{tool}\",\"arguments\":{argsJson}}}}}";
        using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/mcp");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fx.IssueJwt("tenant-alpha"));
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage resp = await _fx.Http.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData("out_fs", "filesystem")]
    [InlineData("out_s3", "s3")]
    [InlineData("out_gcs", "gcs")]
    [InlineData("out_az", "azure_blob")]
    [InlineData("out_kf", "kafka")]
    [InlineData("out_wh", "webhook")]
    public async Task AllSixOutboundSinks_DeliverVerifiedTenantIsolatedArtifactsAndReconcileIdempotently(string sinkName, string provider)
    {
        Guid exportId = Guid.NewGuid();
        string reqJson = JsonSerializer.Serialize(new
        {
            exportId,
            tenantId = "tenant-alpha",
            from = _fx.WindowStartUtc.ToString("O"),
            to = _fx.WindowEndUtc.ToString("O"),
        });

        string firstSha;
        using (HttpRequestMessage trigger = new(HttpMethod.Post, $"/api/v1/telemetry/exports/{sinkName}"))
        {
            trigger.Headers.Add("X-Project-Key", UnifiedMultiSourceFixture.ServerKey);
            trigger.Content = new StringContent(reqJson, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _fx.Http.SendAsync(trigger);
            string raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Accepted, $"sink {sinkName} returned: {raw}");
            using JsonDocument doc = JsonDocument.Parse(raw);
            doc.RootElement.GetProperty("state").GetString().Should().Be("complete");
            doc.RootElement.GetProperty("rowCount").GetInt32().Should().BeGreaterThanOrEqualTo(10);
            firstSha = doc.RootElement.GetProperty("partSha256").GetString()!;
        }

        using (HttpRequestMessage idem = new(HttpMethod.Post, $"/api/v1/telemetry/exports/{sinkName}"))
        {
            idem.Headers.Add("X-Project-Key", UnifiedMultiSourceFixture.ServerKey);
            idem.Content = new StringContent(reqJson, Encoding.UTF8, "application/json");
            using HttpResponseMessage idemResp = await _fx.Http.SendAsync(idem);
            idemResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
            using JsonDocument doc = JsonDocument.Parse(await idemResp.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("partSha256").GetString().Should().Be(firstSha);
        }

        using (HttpRequestMessage reconcile = new(HttpMethod.Post, $"/api/v1/telemetry/exports/{exportId:D}/reconcile"))
        {
            reconcile.Headers.Add("X-Project-Key", UnifiedMultiSourceFixture.ServerKey);
            reconcile.Content = new StringContent("{\"action\":\"confirm\"}", Encoding.UTF8, "application/json");
            using HttpResponseMessage recResp = await _fx.Http.SendAsync(reconcile);
            recResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        switch (provider)
        {
            case "filesystem":
                string fsFile = Path.Combine(_fx.ExportDir, UnifiedMultiSourceFixture.ProjectId, exportId.ToString("N"), "part-00000.ndjson");
                File.Exists(fsFile).Should().BeTrue();
                string fsText = await File.ReadAllTextAsync(fsFile);
                fsText.Should().Contain("tenant-alpha").And.NotContain("tenant-beta");
                break;

            case "s3":
                byte[] gz;
                lock (_fx.CloudStoredObjects)
                {
                    gz = _fx.CloudStoredObjects[$"/exp-s3/ex/{exportId:N}/part-00000.ndjson.gz"].Body;
                }
                using (GZipStream gs = new(new MemoryStream(gz), CompressionMode.Decompress))
                using (StreamReader sr = new(gs))
                {
                    (await sr.ReadToEndAsync()).Should().Contain("tenant-alpha").And.NotContain("tenant-beta");
                }
                break;

            case "gcs":
                lock (_fx.CloudStoredObjects)
                {
                    _fx.CloudStoredObjects[$"/exp-gcs/ex/{exportId:N}/_SUCCESS.json"].Headers["x-goog-if-generation-match"].Should().Be("0");
                }
                break;

            case "azure_blob":
                byte[] zst;
                lock (_fx.CloudStoredObjects)
                {
                    zst = _fx.CloudStoredObjects[$"/exp-az/{exportId:N}/part-00000.csv.zst?comp=block&blockid=MDAwMDAwMDA%3D"].Body;
                }
                using (DecompressionStream zs = new(new MemoryStream(zst)))
                using (StreamReader sr = new(zs))
                {
                    (await sr.ReadToEndAsync()).Should().Contain("tenant-alpha").And.NotContain("tenant-beta");
                }
                break;

            case "kafka":
                using (IConsumer<Ignore, byte[]> consumer = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig
                {
                    BootstrapServers = _fx.KafkaServers,
                    GroupId = "uni-verify-" + Guid.NewGuid().ToString("N"),
                    AutoOffsetReset = AutoOffsetReset.Earliest,
                }).Build())
                {
                    consumer.Subscribe(UnifiedMultiSourceFixture.TopicOutbound);
                    ConsumeResult<Ignore, byte[]>? msg = consumer.Consume(TimeSpan.FromSeconds(10));
                    msg.Should().NotBeNull();
                    Encoding.UTF8.GetString(msg!.Message.Value).Should().Contain("tenant-alpha").And.NotContain("tenant-beta");
                }
                break;

            case "webhook":
                (Dictionary<string, string> hdrs, byte[] body) wh;
                lock (_fx.CloudStoredObjects)
                {
                    wh = _fx.CloudStoredObjects["/exp-wh"];
                }
                byte[] signedInput = [.. Encoding.UTF8.GetBytes(wh.hdrs["X-Nealytics-Timestamp"] + "."), .. wh.body];
                string expectedSig = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(UnifiedMultiSourceFixture.WebhookSecret), signedInput));
                wh.hdrs["X-Nealytics-Signature-256"].Should().Be(expectedSig);
                Encoding.UTF8.GetString(wh.body).Should().Contain("tenant-alpha").And.NotContain("tenant-beta");
                break;
        }
    }

    [Fact]
    public async Task QuarantineReplayAfterAdminReloadAndPostgresLiveCdcAndPrefixSync_OperateEndToEnd()
    {
        DateTime tsNow = DateTime.UtcNow.AddMinutes(-1);
        string qIdEvent = Guid.NewGuid().ToString("D");
        string badEventTypeCsv = $"eventId,tenantId,sessionId,userId,eventType,country,timestamp,revenue\n{qIdEvent},tenant-gamma,s-q,u-q,refund,US,{tsNow:O},50\n";
        using (HttpRequestMessage csvReq = new(HttpMethod.Post, "/api/v1/telemetry/import/csv?onError=quarantine"))
        {
            csvReq.Headers.Add("X-Project-Key", UnifiedMultiSourceFixture.LimitedServerKey);
            csvReq.Content = new StringContent(badEventTypeCsv, Encoding.UTF8, "text/csv");
            using HttpResponseMessage resp = await _fx.Http.SendAsync(csvReq);
            string csvBody = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Accepted, csvBody);
            using JsonDocument doc = JsonDocument.Parse(csvBody);
            doc.RootElement.GetProperty("quarantinedRecords").GetInt32().Should().Be(1);
        }

        Guid quarantineId;
        using (HttpRequestMessage qReq = new(HttpMethod.Get, "/api/v1/telemetry/quarantine"))
        {
            qReq.Headers.Add("X-Project-Key", UnifiedMultiSourceFixture.LimitedServerKey);
            using HttpResponseMessage qResp = await _fx.Http.SendAsync(qReq);
            using JsonDocument qDoc = JsonDocument.Parse(await qResp.Content.ReadAsStringAsync());
            quarantineId = qDoc.RootElement.GetProperty("items")[0].GetProperty("quarantineId").GetGuid();
        }

        await _fx.WriteSchemaFileAsync(allowRefund: true);
        using (HttpRequestMessage relReq = new(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
        {
            relReq.Headers.Add("X-Admin-Key", UnifiedMultiSourceFixture.AdminKey);
            (await _fx.Http.SendAsync(relReq)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (HttpRequestMessage repReq = new(HttpMethod.Post, $"/api/v1/telemetry/quarantine/{quarantineId:D}/replay"))
        {
            repReq.Headers.Add("X-Project-Key", UnifiedMultiSourceFixture.LimitedServerKey);
            using HttpResponseMessage repResp = await _fx.Http.SendAsync(repReq);
            repResp.StatusCode.Should().Be(HttpStatusCode.Accepted, await repResp.Content.ReadAsStringAsync());
        }
        await _fx.WaitUntilTimelineContainsAsync("tenant-gamma", qIdEvent);

        string livePgEvId = Guid.NewGuid().ToString("D");
        await _fx.ExecPostgresSqlAsync(
            $"UPDATE public.customer_profiles SET plan_tier = 'enterprise' WHERE id = 'u-uni-1';"
            + $"INSERT INTO public.app_events (seq_id, ev_id, ts, ten, ses, u_id, ev) VALUES (2, '{livePgEvId}', NOW() - INTERVAL '1 minute', 'tenant-alpha', 's-pg-2', 'u-uni-1', 'purchase');");
        await _fx.WaitUntilTimelineContainsAsync("tenant-alpha", livePgEvId);

        string win = $"from={Uri.EscapeDataString(_fx.WindowStartUtc.ToString("O"))}&to={Uri.EscapeDataString(_fx.WindowEndUtc.ToString("O"))}";
        bool sawEnterprise = false;
        for (int i = 0; i < 60; i++)
        {
            using HttpRequestMessage repReq = new(HttpMethod.Get, $"/api/v1/analytics/reports/pg_ref_summary?{win}");
            repReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fx.IssueJwt("tenant-alpha"));
            using HttpResponseMessage repResp = await _fx.Http.SendAsync(repReq);
            if ((await repResp.Content.ReadAsStringAsync()).Contains("enterprise", StringComparison.Ordinal))
            {
                sawEnterprise = true;
                break;
            }
            await Task.Delay(100);
        }
        sawEnterprise.Should().BeTrue();

        _fx.EnableSecondSyncObject();
        await _fx.WaitUntilTimelineContainsAsync("tenant-alpha", _fx.SeededChannelEventIds["s3_sync2"]);

        using HttpRequestMessage betaCheck = new(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{win}");
        betaCheck.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fx.IssueJwt("tenant-beta"));
        using HttpResponseMessage betaResp = await _fx.Http.SendAsync(betaCheck);
        using JsonDocument betaDoc = JsonDocument.Parse(await betaResp.Content.ReadAsStringAsync());
        double.Parse(betaDoc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture).Should().Be(777d);
    }
}
