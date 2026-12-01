using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.PostgresCdc;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Networking.PostgresWire;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class PostgresCdcIntegrationTests : IAsyncLifetime
{
    private readonly string _project = "e16_" + Guid.NewGuid().ToString("N")[..8];
    private IContainer _pg = null!;
    private string _pgHost = "127.0.0.1";
    private int _pgPort;
    private string _pgPassword = "cdc_secret_password";

    public async Task InitializeAsync()
    {
        _pg = new ContainerBuilder("postgres:17-alpine")
            .WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_USER", "postgres")
            .WithEnvironment("POSTGRES_PASSWORD", _pgPassword)
            .WithEnvironment("POSTGRES_DB", "cdc_db")
            .WithEnvironment("POSTGRES_HOST_AUTH_METHOD", "scram-sha-256")
            .WithCommand("postgres", "-c", "wal_level=logical", "-c", "max_replication_slots=4", "-c", "max_wal_senders=4")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5432))
            .Build();
        await _pg.StartAsync();
        _pgHost = _pg.Hostname;
        _pgPort = _pg.GetMappedPublicPort(5432);

        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                await using PostgresWireConnection pg = await PostgresWireConnection.ConnectAsync(
                    _pgHost, _pgPort, "cdc_db", "postgres", _pgPassword, "disable", null, false, CancellationToken.None);
                await pg.QueryAsync("""
                    CREATE TABLE public.customer_profiles (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT NOT NULL,
                        plan_tier TEXT NOT NULL
                    );
                    ALTER TABLE public.customer_profiles REPLICA IDENTITY FULL;
                    CREATE TABLE public.app_events (
                        seq_id INT PRIMARY KEY,
                        ev_id TEXT NOT NULL,
                        ts TIMESTAMPTZ NOT NULL,
                        ten TEXT NOT NULL,
                        ses TEXT NOT NULL,
                        u_id TEXT NOT NULL,
                        ev TEXT NOT NULL
                    );
                    ALTER TABLE public.app_events REPLICA IDENTITY FULL;
                    CREATE PUBLICATION nealytics_pub FOR TABLE public.customer_profiles, public.app_events;
                    INSERT INTO public.customer_profiles (id, tenant_id, plan_tier) VALUES ('u1', 't1', 'starter');
                    INSERT INTO public.app_events (seq_id, ev_id, ts, ten, ses, u_id, ev) VALUES
                        (1, '11111111-1111-1111-1111-111111111111', NOW() - INTERVAL '2 minutes', 't1', 's1', 'u1', 'purchase');
                    """, 10, CancellationToken.None);
                break;
            }
            catch
            {
                if (attempt == 39) throw;
                await Task.Delay(250);
            }
        }
    }

    public async Task DisposeAsync()
    {
        await ClickHouseTestSupport.DeleteProjectsAsync(_project);
        await ClickHouseTestSupport.ExecuteAsync(
            $"ALTER TABLE nealytics_core.reference_attributes DELETE WHERE project_id = '{_project}' SETTINGS mutations_sync = 2");
        await _pg.DisposeAsync();
    }

    [Fact]
    public async Task RealPostgres17LogicalReplicationAndSnapshotSyncEventsReferenceTablesAndSurviveEngineRestart()
    {
        DateTime windowStart = DateTime.UtcNow.AddMinutes(-10);
        string sharedWal = Path.Combine(Path.GetTempPath(), $"nealytics_e16_wal_{Guid.NewGuid():N}");
        Directory.CreateDirectory(sharedWal);
        try
        {
            await using (Factory factory1 = new(_project, _pgHost, _pgPort, _pgPassword, sharedWal))
            {
                using HttpClient client1 = factory1.CreateClient();

                // 1. Initial keyset snapshot syncs 'starter' profile and seq_id=1 event.
                for (int i = 0; i < 40; i++)
                {
                    if (await ClickHouseTestSupport.CountAsync(_project) >= 1)
                    {
                        string initialPlan = await QueryProfileBreakdownAsync(client1, windowStart, _project);
                        if (initialPlan.Contains("\"starter\"", StringComparison.Ordinal)) break;
                    }
                    await Task.Delay(250);
                }
                Assert.Contains("\"starter\"", await QueryProfileBreakdownAsync(client1, windowStart, _project), StringComparison.Ordinal);

                // 2. Live UPDATE on customer_profiles + INSERT on app_events via real pgoutput WAL.
                await using (PostgresWireConnection pg = await PostgresWireConnection.ConnectAsync(
                    _pgHost, _pgPort, "cdc_db", "postgres", _pgPassword, "disable", null, false, CancellationToken.None))
                {
                    await pg.QueryAsync("""
                        UPDATE public.customer_profiles SET plan_tier = 'enterprise' WHERE id = 'u1';
                        INSERT INTO public.app_events (seq_id, ev_id, ts, ten, ses, u_id, ev) VALUES
                            (2, '22222222-2222-2222-2222-222222222222', NOW() - INTERVAL '1 minute', 't1', 's2', 'u1', 'purchase');
                        """, 10, CancellationToken.None);
                }

                for (int i = 0; i < 40; i++)
                {
                    if (await ClickHouseTestSupport.CountAsync(_project) >= 2)
                    {
                        string liveBody = await QueryProfileBreakdownAsync(client1, windowStart, _project);
                        if (liveBody.Contains("\"enterprise\"", StringComparison.Ordinal)) break;
                    }
                    await Task.Delay(250);
                }
                Assert.Equal(2, await ClickHouseTestSupport.CountAsync(_project));
                Assert.Contains("\"enterprise\"", await QueryProfileBreakdownAsync(client1, windowStart, _project), StringComparison.Ordinal);

                using HttpRequestMessage healthReq = new(HttpMethod.Get, "/api/v1/telemetry/sources/postgres/pg-main/health");
                healthReq.Headers.Add("X-Project-Key", "e16-key");
                using HttpResponseMessage healthResp = await client1.SendAsync(healthReq);
                Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
                PostgresCdcSourceHealthResponse health = JsonSerializer.Deserialize(
                    await healthResp.Content.ReadAsStringAsync(), TelemetryAotContext.Default.PostgresCdcSourceHealthResponse)!;
                Assert.NotEqual("0/0", health.ConfirmedFlushLsn);
                Assert.True(health.LogicalTransactionsCommitted >= 1);
            }

            // 3. Offline restart resilience: insert seq_id=3 & DELETE customer_profiles while engine is DOWN, then restart on same WAL/checkpoint!
            await using (PostgresWireConnection pgOffline = await PostgresWireConnection.ConnectAsync(
                _pgHost, _pgPort, "cdc_db", "postgres", _pgPassword, "disable", null, false, CancellationToken.None))
            {
                await pgOffline.QueryAsync("""
                    DELETE FROM public.customer_profiles WHERE id = 'u1';
                    INSERT INTO public.app_events (seq_id, ev_id, ts, ten, ses, u_id, ev) VALUES
                        (3, '33333333-3333-3333-3333-333333333333', NOW(), 't1', 's3', 'u1', 'purchase');
                    """, 10, CancellationToken.None);
            }

            await using (Factory factory2 = new(_project, _pgHost, _pgPort, _pgPassword, sharedWal))
            {
                using HttpClient client2 = factory2.CreateClient();
                for (int i = 0; i < 40; i++)
                {
                    if (await ClickHouseTestSupport.CountAsync(_project) == 3)
                    {
                        string clearedBody = await QueryProfileBreakdownAsync(client2, windowStart, _project);
                        if (!clearedBody.Contains("\"enterprise\"", StringComparison.Ordinal)) break;
                    }
                    await Task.Delay(250);
                }
                // Exactly 3 rows (zero duplicate snapshot/WAL replay across restart) and profile attribute cleared on DELETE!
                Assert.Equal(3, await ClickHouseTestSupport.CountAsync(_project));
                string afterDelete = await QueryProfileBreakdownAsync(client2, windowStart, _project);
                Assert.DoesNotContain("\"enterprise\"", afterDelete, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (Directory.Exists(sharedWal)) Directory.Delete(sharedWal, true);
        }
    }

    private static async Task<string> QueryProfileBreakdownAsync(HttpClient client, DateTime from, string project)
    {
        DateTime to = DateTime.UtcNow.AddMinutes(5);
        string url = $"/api/v1/analytics/breakdown?groupBy=ref.profiles.plan&metric=events&from={from:O}&to={to:O}";
        using HttpRequestMessage req = new(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueReadToken(project, "t1", "breakdown"));
        using HttpResponseMessage resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await resp.Content.ReadAsStringAsync();
    }

    private static string IssueReadToken(string projectId, string tenantId, string scope)
    {
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!"));
        JwtSecurityToken token = new(
            claims:
            [
                new Claim("project_id", projectId),
                new Claim("tenant_id", tenantId),
                new Claim("scope", scope),
            ],
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class Factory : TestWebApplicationFactory
    {
        private readonly string _directory;
        private readonly string _schemaFile;
        private readonly string? _prevSchema;
        private readonly string? _prevWal;

        public Factory(string project, string pgHost, int pgPort, string pgPassword, string sharedWal)
        {
            _directory = sharedWal;
            _schemaFile = _directory + ".schema.json";
            File.WriteAllText(_schemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = new()
                {
                    EnablePostgresCdc = true,
                    IngestionKeys = [new() { Key = "e16-key", Scope = "server", ProjectId = project }],
                    ProjectSchemas =
                    [
                        new()
                        {
                            ProjectId = project,
                            ReferenceTables =
                            [
                                new() { Name = "profiles", JoinColumn = "user_id", Attributes = [new() { Name = "plan" }] },
                            ],
                        },
                    ],
                    PostgresCdcSources =
                    [
                        new()
                        {
                            Name = "pg-main",
                            ProjectId = project,
                            ProjectKey = "e16-key",
                            Host = pgHost,
                            Port = pgPort,
                            Database = "cdc_db",
                            Username = "postgres",
                            Password = pgPassword,
                            SslMode = "disable",
                            AllowInsecurePlaintext = true,
                            SlotName = "nealytics_slot",
                            PublicationName = "nealytics_pub",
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
                                    SourceMapping = new()
                                    {
                                        Fields = new()
                                        {
                                            ["projectId"] = new() { Default = project },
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
                },
            }));
            _prevSchema = Environment.GetEnvironmentVariable("TelemetryEngine__SchemaFile");
            _prevWal = Environment.GetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory");
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _schemaFile);
            Environment.SetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory", _directory);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:BatchFlushIntervalMs", "100");
        }

        public override async ValueTask DisposeAsync()
        {
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _prevSchema);
            Environment.SetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory", _prevWal);
            await base.DisposeAsync();
            if (File.Exists(_schemaFile)) File.Delete(_schemaFile);
        }
    }
}
