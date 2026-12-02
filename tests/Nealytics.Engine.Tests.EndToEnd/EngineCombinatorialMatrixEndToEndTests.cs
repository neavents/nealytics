using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.IdentityModel.Tokens;
using Nealytics.ClickHouse;
using Nealytics.Engine.Features.OpenApiAndSdk;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;
using Testcontainers.ClickHouse;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Nealytics.Engine.Tests.EndToEnd;

public sealed record EngineMatrixProfile(
    int Index,
    string IngestionPath,
    string WalBackend,
    string CompressionOption)
{
    public string ProjectId => $"e2e_m_{Index}";
    public string RollupName => $"e2e_r_{Index}";
    public string ServerKey => $"k-e2e-srv-{Index}";
    public string PublicKey => $"k-e2e-pub-{Index}";
    public string AdminKey => $"k-e2e-admin-secret-{Index:D2}";
}

[CollectionDefinition("CombinatorialE2E")]
public sealed class CombinatorialE2ECollection : ICollectionFixture<CombinatorialMatrixClusterFixture>;

public sealed class CombinatorialMatrixClusterFixture : IAsyncLifetime
{
    public const string JwtSigningKey = "this-is-the-combinatorial-e2e-jwt-key-64-bytes-long-0123456789!";
    public const string JwtIssuer = "nealytics-e2e";
    public const string JwtAudience = "nealytics-e2e-clients";

    public static readonly IReadOnlyList<EngineMatrixProfile> AllProfiles = BuildProfiles();

    private readonly ClickHouseContainer _clickHouse = new ClickHouseBuilder("clickhouse/clickhouse-server:25.3")
        .WithDatabase("nealytics_core")
        .WithUsername("e2etest")
        .WithPassword("e2etest-only-password")
        .WithLabel("nealytics.scope", "a10-combinatorial-e2e")
        .WithCreateParameterModifier(parameters =>
        {
            parameters.HostConfig!.Memory = 2_147_483_648;
            parameters.HostConfig.NanoCPUs = 2_000_000_000;
        })
        .Build();

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"nealytics_comb_e2e_{Guid.NewGuid():N}");
    private readonly NodeRuntime[] _nodes = new NodeRuntime[12];
    private string _baseConnectionString = string.Empty;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempRoot);
        await _clickHouse.StartAsync();

        DirectoryInfo? repoDir = new(AppContext.BaseDirectory);
        while (repoDir is not null && !File.Exists(Path.Combine(repoDir.FullName, "clickhouse-init.sql")))
        {
            repoDir = repoDir.Parent;
        }
        repoDir.Should().NotBeNull();

        string initSql = await File.ReadAllTextAsync(Path.Combine(repoDir!.FullName, "clickhouse-init.sql"));
        var initRes = await _clickHouse.ExecScriptAsync(initSql);
        initRes.ExitCode.Should().Be(0, initRes.Stderr);

        _baseConnectionString = new ClickHouseConnectionStringBuilder
        {
            Host = _clickHouse.Hostname,
            Port = _clickHouse.GetMappedPublicPort(9000),
            Database = "nealytics_core",
            User = "e2etest",
            Password = "e2etest-only-password",
        }.ToString();

        await using (ClickHouseConnection setupConn = new(_baseConnectionString))
        {
            await setupConn.OpenAsync();
            await using ClickHouseCommand alterCmd = setupConn.CreateCommand(
                "ALTER TABLE nealytics_core.global_events "
                + "ADD COLUMN IF NOT EXISTS plan_code LowCardinality(String) DEFAULT '', "
                + "ADD COLUMN IF NOT EXISTS revenue Nullable(Float64), "
                + "ADD COLUMN IF NOT EXISTS margin Nullable(Float64)");
            await alterCmd.ExecuteNonQueryAsync();
        }

        using SemaphoreSlim gate = new(4, 4);
        Task[] startTasks = Enumerable.Range(0, AllProfiles.Count).Select(async i =>
        {
            await gate.WaitAsync();
            try
            {
                _nodes[i] = await StartNodeAsync(AllProfiles[i]);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();
        await Task.WhenAll(startTasks);
    }

    public async Task DisposeAsync()
    {
        foreach (NodeRuntime? node in _nodes)
        {
            if (node is not null)
            {
                await node.DisposeAsync();
            }
        }
        await _clickHouse.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }
    }

    public NodeRuntime NodeFor(int profileIndex) => _nodes[profileIndex];

    public string IssueJwt(int profileIndex, string? tenantId = null, string? tenantSet = null)
    {
        EngineMatrixProfile profile = AllProfiles[profileIndex];
        List<Claim> claims =
        [
            new("project_id", profile.ProjectId),
            new("scope", "*"),
            new("role", "admin"),
        ];
        if (tenantId is not null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }
        if (tenantSet is not null)
        {
            claims.Add(new Claim("tenant_set", tenantSet));
        }

        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes(JwtSigningKey));
        SigningCredentials creds = new(key, SecurityAlgorithms.HmacSha256);
        DateTime now = DateTime.UtcNow;
        JwtSecurityToken token = new(
            issuer: JwtIssuer,
            audience: JwtAudience,
            claims: claims,
            notBefore: now.AddMinutes(-5),
            expires: now.AddHours(1),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private async Task<NodeRuntime> StartNodeAsync(EngineMatrixProfile profile)
    {
        string nodeDir = Path.Combine(_tempRoot, $"node_{profile.Index}");
        string walDir = Path.Combine(nodeDir, "wal");
        string exportDir = Path.Combine(nodeDir, "exports");
        string schemaPath = Path.Combine(nodeDir, "schema.json");
        Directory.CreateDirectory(walDir);
        Directory.CreateDirectory(exportDir);

        string connStr = _baseConnectionString.TrimEnd(';') + ";" + profile.CompressionOption;
        TelemetryEngineOptions cfg = new()
        {
            IngestionKeys =
            [
                new() { Key = profile.PublicKey, Scope = "public", ProjectId = profile.ProjectId, EventTypes = "page_view,purchase,identify" },
                new() { Key = profile.ServerKey, Scope = "server", ProjectId = profile.ProjectId },
            ],
            AliasEventType = "identify",
            EnableCsvImport = true,
            EnableNdjsonImport = true,
            EnableParquetImport = true,
            EnableQuarantine = true,
            EnableOutboundSinks = true,
            EnableRequestDecompression = true,
            EnableAnalyticsRollupPlanning = true,
            AnalyticsRollupSourceIsAppendOnly = true,
            BackfillRollups = true,
            CsvSourceMappings = new()
            {
                [profile.ProjectId] = new()
                {
                    Fields = new()
                    {
                        ["projectId"] = new() { Default = profile.ProjectId },
                        ["eventId"] = new() { Path = ["eventId"] },
                        ["tenantId"] = new() { Path = ["tenantId"] },
                        ["sessionId"] = new() { Path = ["sessionId"] },
                        ["eventType"] = new() { Path = ["eventType"] },
                        ["country"] = new() { Path = ["country"] },
                        ["pagePath"] = new() { Path = ["pagePath"] },
                        ["timestamp"] = new() { Path = ["timestamp"] },
                        ["measures.revenue"] = new() { Path = ["revenue"] },
                    },
                },
            },
            ParquetSourceMappings = new()
            {
                [profile.ProjectId] = new()
                {
                    Fields = new()
                    {
                        ["projectId"] = new() { Default = profile.ProjectId },
                        ["eventId"] = new() { Path = ["eventId"] },
                        ["tenantId"] = new() { Path = ["tenantId"] },
                        ["sessionId"] = new() { Path = ["sessionId"] },
                        ["eventType"] = new() { Path = ["eventType"] },
                        ["country"] = new() { Path = ["country"] },
                        ["timestamp"] = new() { Path = ["timestamp"] },
                        ["measures.revenue"] = new() { Path = ["revenue"] },
                    },
                },
            },
            OutboundSinks =
            [
                new()
                {
                    Name = "fs_e2e",
                    ProjectId = profile.ProjectId,
                    Provider = "filesystem",
                    Format = "ndjson",
                    DirectoryPath = exportDir,
                },
            ],
            ProjectSchemas =
            [
                new()
                {
                    ProjectId = profile.ProjectId,
                    Dimensions = [new() { Name = "plan_code", Type = "LowCardinality" }],
                    Measures =
                    [
                        new() { Name = "revenue", Type = "Float64", Aggregations = "sum,avg,min,max,count,p50,p95", Minimum = 0, Maximum = 1_000_000 },
                        new() { Name = "margin", Type = "Float64", Aggregations = "sum", ServerOnly = true },
                    ],
                    TenantAttributes = [new() { Name = "tier" }],
                    ComputedDimensions =
                    [
                        new()
                        {
                            Name = "geo_region",
                            Version = 1,
                            Operation = "map",
                            Source = "country",
                            Mapping = [new() { From = "US", To = "na" }, new() { From = "DE", To = "eu" }],
                            Default = "other",
                        },
                    ],
                    ReferenceTables =
                    [
                        new() { Name = "accounts", JoinColumn = "user_id", Attributes = [new() { Name = "segment" }] },
                    ],
                    NamedMetrics =
                    [
                        new() { Name = "total_rev", Aggregation = "sum", Measure = "revenue", EventType = "purchase" },
                        new() { Name = "buy_count", Aggregation = "count", EventType = "purchase" },
                        new()
                        {
                            Name = "rev_per_order",
                            Aggregation = "formula",
                            Expression = new()
                            {
                                Operator = "divide",
                                Arguments =
                                [
                                    new() { Operator = "metric", Metric = "total_rev" },
                                    new() { Operator = "metric", Metric = "buy_count" },
                                ],
                            },
                        },
                    ],
                    EventSegments =
                    [
                        new() { Name = "us_only", Filters = ["country:US"] },
                    ],
                    ActorCohorts =
                    [
                        new()
                        {
                            Name = "big_spenders",
                            ActorKey = "user_id",
                            StitchIdentity = true,
                            Include = [new() { EventType = "purchase", WindowDays = 30, Aggregation = "sum", Measure = "revenue", Operator = ">=", Threshold = 150 }],
                        },
                    ],
                    SavedReports =
                    [
                        new()
                        {
                            Name = "segment_rev",
                            Fields = [new() { Name = "rev", Metric = "total_rev" }, new() { Name = "orders", Metric = "buy_count" }],
                            GroupBy = ["ref.accounts.segment"],
                            Limit = 20,
                        },
                        new()
                        {
                            Name = "region_rev",
                            Fields = [new() { Name = "rev", Metric = "total_rev" }, new() { Name = "orders", Metric = "buy_count" }],
                            GroupBy = ["geo_region"],
                            Limit = 20,
                        },
                    ],
                    Rollups =
                    [
                        new()
                        {
                            Name = profile.RollupName,
                            Grain = "hour",
                            Dimensions = "country",
                            Measures = "revenue:sum",
                        },
                    ],
                },
            ],
        };

        await File.WriteAllTextAsync(schemaPath, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
        {
            ["TelemetryEngine"] = cfg,
        }));

        int port = GetFreeTcpPort();
        string baseUrl = $"http://127.0.0.1:{port}";
        string engineDll = typeof(OpenApiEndpoint).Assembly.Location;
        string nativeLibSrc = "/tmp/nealytics-native/libnealytics_wal.so";
        if (File.Exists(nativeLibSrc))
        {
            File.Copy(nativeLibSrc, Path.Combine(nodeDir, "libnealytics_wal.so"), overwrite: true);
        }

        ProcessStartInfo psi = new("dotnet", $"exec \"{engineDll}\" --urls \"{baseUrl}\"")
        {
            WorkingDirectory = nodeDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (Directory.Exists("/tmp/nealytics-native"))
        {
            string? existingLd = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
            psi.Environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(existingLd)
                ? "/tmp/nealytics-native"
                : "/tmp/nealytics-native:" + existingLd;
        }
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["TelemetryEngine__ClickHouseConnectionString"] = connStr;
        psi.Environment["TelemetryEngine__SchemaFile"] = schemaPath;
        psi.Environment["TelemetryEngine__WriteAheadLogDirectory"] = walDir;
        psi.Environment["TelemetryEngine__IngestionExecutionPath"] = profile.IngestionPath;
        psi.Environment["TelemetryEngine__WalIoBackend"] = profile.WalBackend;
        psi.Environment["TelemetryEngine__JwtSymmetricKey"] = JwtSigningKey;
        psi.Environment["TelemetryEngine__JwtIssuer"] = JwtIssuer;
        psi.Environment["TelemetryEngine__JwtAudience"] = JwtAudience;
        psi.Environment["TelemetryEngine__ReadScopeClaim"] = "scope";
        psi.Environment["TelemetryEngine__AdminReloadKey"] = profile.AdminKey;
        psi.Environment["TelemetryEngine__DatabaseBatchCommitSize"] = "1";
        psi.Environment["TelemetryEngine__ForceFlushIntervalSeconds"] = "1";
        psi.Environment["TelemetryEngine__BatchFlushIntervalMs"] = "50";
        psi.Environment["TelemetryEngine__ResourceBracket"] = "small";
        psi.Environment["TelemetryEngine__RetentionDays"] = "3650";

        Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start node {profile.Index}.");
        StringBuilder logs = new();
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (logs) logs.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (logs) logs.AppendLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        HttpClient http = new() { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(20) };

        for (int i = 0; i < 300; i++)
        {
            if (proc.HasExited)
            {
                string dump;
                lock (logs) dump = logs.ToString();
                throw new InvalidOperationException($"Node {profile.Index} exited early ({proc.ExitCode}):\n{dump}");
            }
            try
            {
                using HttpResponseMessage r = await http.GetAsync("/ready");
                if (r.StatusCode == HttpStatusCode.OK)
                {
                    string startupLogs;
                    lock (logs) startupLogs = logs.ToString();
                    if (profile.WalBackend == "io_uring")
                    {
                        startupLogs.Should().Contain("\"Backend\":\"io_uring\"", $"profile {profile.Index} must boot real io_uring WAL");
                    }
                    return new NodeRuntime(profile, proc, http, exportDir);
                }
            }
            catch
            {
            }
            await Task.Delay(50);
        }

        string timeoutDump;
        lock (logs) timeoutDump = logs.ToString();
        throw new TimeoutException($"Timed out waiting for node {profile.Index} /ready:\n{timeoutDump}");
    }

    private static IReadOnlyList<EngineMatrixProfile> BuildProfiles()
    {
        string[] paths = ["managed", "custom"];
        string[] walBackends = ["managed", "io_uring"];
        string[] compressions =
        [
            "Compress=false;",
            "CompressionMethod=Lz4;",
            "CompressionMethod=Zstd;ZstdCompressionLevel=1;",
        ];
        List<EngineMatrixProfile> list = new(12);
        int index = 0;
        foreach (string p in paths)
        {
            foreach (string w in walBackends)
            {
                foreach (string c in compressions)
                {
                    list.Add(new EngineMatrixProfile(index++, p, w, c));
                }
            }
        }
        return list;
    }

    private static int GetFreeTcpPort()
    {
        using TcpListener l = new(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public sealed class NodeRuntime : IAsyncDisposable
    {
        public EngineMatrixProfile Profile { get; }
        public HttpClient Http { get; }
        public string ExportDir { get; }
        private readonly Process _process;

        public NodeRuntime(EngineMatrixProfile profile, Process process, HttpClient http, string exportDir)
        {
            Profile = profile;
            _process = process;
            Http = http;
            ExportDir = exportDir;
        }

        public async Task<HttpResponseMessage> PostKeyAsync(string path, string key, HttpContent content)
        {
            using HttpRequestMessage req = new(HttpMethod.Post, path);
            req.Headers.Add("X-Project-Key", key);
            req.Content = content;
            return await Http.SendAsync(req);
        }

        public async Task<HttpResponseMessage> PutKeyAsync(string path, string key, HttpContent content)
        {
            using HttpRequestMessage req = new(HttpMethod.Put, path);
            req.Headers.Add("X-Project-Key", key);
            req.Content = content;
            return await Http.SendAsync(req);
        }

        public async Task<HttpResponseMessage> SendKeyAsync(HttpMethod method, string path, string key)
        {
            using HttpRequestMessage req = new(method, path);
            req.Headers.Add("X-Project-Key", key);
            return await Http.SendAsync(req);
        }

        public async Task<HttpResponseMessage> GetJwtAsync(string path, string jwt)
        {
            using HttpRequestMessage req = new(HttpMethod.Get, path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            return await Http.SendAsync(req);
        }

        public async Task WaitUntilTimelineCountAsync(string jwt, DateTime from, DateTime to, int expectedCount)
        {
            string win = $"from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";
            for (int i = 0; i < 160; i++)
            {
                using HttpResponseMessage resp = await GetJwtAsync($"/api/v1/telemetry/timeline?{win}&limit=50", jwt);
                if (resp.StatusCode == HttpStatusCode.OK)
                {
                    using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    if (doc.RootElement.GetProperty("events").GetArrayLength() >= expectedCount)
                    {
                        return;
                    }
                }
                await Task.Delay(50);
            }
            throw new TimeoutException($"Profile {Profile.Index} did not reach {expectedCount} timeline events within timeout.");
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync();
                }
            }
            catch
            {
            }
            _process.Dispose();
        }
    }
}

[Collection("CombinatorialE2E")]
public sealed class EngineCombinatorialMatrixEndToEndTests
{
    private readonly CombinatorialMatrixClusterFixture _fx;

    public EngineCombinatorialMatrixEndToEndTests(CombinatorialMatrixClusterFixture fx) => _fx = fx;

    public static IEnumerable<object[]> ProfileIndices()
    {
        for (int i = 0; i < CombinatorialMatrixClusterFixture.AllProfiles.Count; i++)
        {
            yield return [i];
        }
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice01_TrackIngestionAndMultiEndpointAnalyticsWithFormulaMetric(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tenant = $"s01-t-{profileIndex}";
        DateTime ts0 = DateTime.UtcNow.AddMinutes(-10);
        string win = Win(ts0.AddMinutes(-5), ts0.AddMinutes(5));

        string ev1 = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"s1","userId":"u1","eventType":"page_view","country":"US","timestamp":"{{{ts0:O}}}","dimensions":{"plan_code":"pro"},"measures":{"revenue":"0"}}""";
        string ev2 = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"s1","userId":"u1","eventType":"purchase","country":"US","timestamp":"{{{ts0.AddSeconds(10):O}}}","dimensions":{"plan_code":"pro"},"measures":{"revenue":"120","margin":"40"}}""";
        string ev3 = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"s2","userId":"u2","eventType":"purchase","country":"DE","timestamp":"{{{ts0.AddSeconds(20):O}}}","dimensions":{"plan_code":"ent"},"measures":{"revenue":"80","margin":"30"}}""";

        using (HttpResponseMessage r1 = await node.PostKeyAsync("/api/v1/telemetry/track", p.PublicKey, Json(ev1)))
        {
            r1.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }
        using (HttpResponseMessage r2 = await node.PostKeyAsync("/api/v1/telemetry/track", p.ServerKey, Json(ev2)))
        {
            r2.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }
        using (HttpResponseMessage r3 = await node.PostKeyAsync("/api/v1/telemetry/track", p.ServerKey, Json(ev3)))
        {
            r3.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string jwt = _fx.IssueJwt(profileIndex, tenant);
        await node.WaitUntilTimelineCountAsync(jwt, ts0.AddMinutes(-5), ts0.AddMinutes(5), 3);

        using (HttpResponseMessage bdResp = await node.GetJwtAsync($"/api/v1/analytics/breakdown?groupBy=country&metric=sum(revenue)&{win}", jwt))
        {
            bdResp.StatusCode.Should().Be(HttpStatusCode.OK);
            string bd = await bdResp.Content.ReadAsStringAsync();
            bd.Should().Contain("\"US\"");
            bd.Should().Contain("\"DE\"");
        }
        using (HttpResponseMessage repResp = await node.GetJwtAsync($"/api/v1/analytics/reports/region_rev?{win}", jwt))
        {
            repResp.StatusCode.Should().Be(HttpStatusCode.OK);
            string rep = await repResp.Content.ReadAsStringAsync();
            rep.Should().Contain("\"na\"");
            rep.Should().Contain("\"eu\"");
        }

        using (HttpResponseMessage distResp = await node.GetJwtAsync($"/api/v1/analytics/distribution?of=revenue&{win}", jwt))
        {
            distResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using (HttpResponseMessage pivResp = await node.GetJwtAsync($"/api/v1/analytics/pivot?groupBy=country&metric=events&{win}", jwt))
        {
            pivResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using (HttpResponseMessage tsResp = await node.GetJwtAsync($"/api/v1/analytics/timeseries?interval=hour&{win}", jwt))
        {
            tsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using (HttpResponseMessage topResp = await node.GetJwtAsync($"/api/v1/analytics/top?dimension=plan_code&{win}", jwt))
        {
            topResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using (HttpResponseMessage formulaResp = await node.GetJwtAsync($"/api/v1/analytics/metrics/rev_per_order?{win}", jwt))
        {
            formulaResp.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument fDoc = JsonDocument.Parse(await formulaResp.Content.ReadAsStringAsync());
            double.Parse(fDoc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture).Should().Be(100d);
        }
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice02_BeaconMicrobatchPartialAcceptanceAndPersistence(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tenant = $"s02-t-{profileIndex}";
        DateTime ts0 = DateTime.UtcNow.AddMinutes(-8);

        string batch = "["
            + $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"b1","eventType":"page_view","timestamp":"{{{ts0:O}}}"},"""
            + $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"b1","eventType":"forbidden_admin_event","timestamp":"{{{ts0.AddSeconds(1):O}}}"},"""
            + $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"b2","eventType":"purchase","timestamp":"{{{ts0.AddSeconds(2):O}}}","measures":{"revenue":"42"}}"""
            + "]";

        using (HttpResponseMessage resp = await node.Http.PostAsync($"/api/v1/telemetry/beacon?k={p.PublicKey}", Json(batch)))
        {
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        string jwt = _fx.IssueJwt(profileIndex, tenant);
        await node.WaitUntilTimelineCountAsync(jwt, ts0.AddMinutes(-5), ts0.AddMinutes(5), 2);
        using HttpResponseMessage tl = await node.GetJwtAsync($"/api/v1/telemetry/timeline?{Win(ts0.AddMinutes(-5), ts0.AddMinutes(5))}&limit=20", jwt);
        using JsonDocument doc = JsonDocument.Parse(await tl.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("events").GetArrayLength().Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice03_GzipNdjsonImportAndActiveSessionsAnalytics(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tenant = $"s03-t-{profileIndex}";
        DateTime ts0 = DateTime.UtcNow.AddMinutes(-12);
        string ndjson =
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"nd1","userId":"u-nd1","eventType":"page_view","timestamp":"{{{ts0:O}}}"}"""
            + "\n"
            + $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"nd2","userId":"u-nd2","eventType":"purchase","timestamp":"{{{ts0.AddSeconds(5):O}}}","measures":{"revenue":"55"}}"""
            + "\n";

        byte[] gzBytes;
        using (MemoryStream ms = new())
        {
            await using (GZipStream gz = new(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                await gz.WriteAsync(Encoding.UTF8.GetBytes(ndjson));
            }
            gzBytes = ms.ToArray();
        }

        using (ByteArrayContent content = new(gzBytes))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
            content.Headers.ContentEncoding.Add("gzip");
            using HttpResponseMessage resp = await node.PostKeyAsync("/api/v1/telemetry/import/ndjson", p.ServerKey, content);
            resp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string jwt = _fx.IssueJwt(profileIndex, tenant);
        await node.WaitUntilTimelineCountAsync(jwt, ts0.AddMinutes(-5), ts0.AddMinutes(5), 2);
        string win = Win(ts0.AddMinutes(-5), ts0.AddMinutes(5));
        using (HttpResponseMessage act = await node.GetJwtAsync($"/api/v1/analytics/active?interval=day&by=user&{win}", jwt))
        {
            act.StatusCode.Should().Be(HttpStatusCode.OK);
            (await act.Content.ReadAsStringAsync()).Should().Contain("\"activeCount\":2");
        }
        using (HttpResponseMessage ses = await node.GetJwtAsync($"/api/v1/analytics/sessions?{win}", jwt))
        {
            ses.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await ses.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("sessions").GetArrayLength().Should().Be(2);
        }
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice04_MultilineQuotedCsvWithQuarantineAndLifecycleManagement(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tenant = $"s04-t-{profileIndex}";
        DateTime ts0 = DateTime.UtcNow.AddMinutes(-14);

        string csv =
            "eventId,tenantId,sessionId,eventType,country,pagePath,timestamp,revenue\n"
            + $"{Guid.NewGuid():D},{tenant},cs1,purchase,US,\"/items\n\"\"quoted\"\",line2\",{ts0:O},35\n"
            + $"bad-id,{tenant},cs2,purchase,US,/bad,not-a-timestamp,10\n"
            + $"{Guid.NewGuid():D},{tenant},cs3,purchase,DE,/ok,{ts0.AddSeconds(10):O},65\n";

        using (HttpResponseMessage csvResp = await node.PostKeyAsync(
            "/api/v1/telemetry/import/csv?onError=quarantine",
            p.ServerKey,
            new StringContent(csv, Encoding.UTF8, "text/csv")))
        {
            csvResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
            using JsonDocument doc = JsonDocument.Parse(await csvResp.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("acceptedRecords").GetInt32().Should().Be(2);
            doc.RootElement.GetProperty("quarantinedRecords").GetInt32().Should().Be(1);
        }

        Guid quarantinedId;
        using (HttpResponseMessage qList = await node.SendKeyAsync(HttpMethod.Get, "/api/v1/telemetry/quarantine", p.ServerKey))
        {
            qList.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await qList.Content.ReadAsStringAsync());
            JsonElement items = doc.RootElement.GetProperty("items");
            items.GetArrayLength().Should().BeGreaterThanOrEqualTo(1);
            quarantinedId = items[items.GetArrayLength() - 1].GetProperty("quarantineId").GetGuid();
        }

        using (HttpResponseMessage qDetail = await node.SendKeyAsync(HttpMethod.Get, $"/api/v1/telemetry/quarantine/{quarantinedId:D}", p.ServerKey))
        {
            qDetail.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using (HttpResponseMessage qDel = await node.SendKeyAsync(HttpMethod.Delete, $"/api/v1/telemetry/quarantine/{quarantinedId:D}", p.ServerKey))
        {
            qDel.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        string jwt = _fx.IssueJwt(profileIndex, tenant);
        await node.WaitUntilTimelineCountAsync(jwt, ts0.AddMinutes(-5), ts0.AddMinutes(5), 2);
        using HttpResponseMessage m = await node.GetJwtAsync($"/api/v1/analytics/metrics/total_rev?{Win(ts0.AddMinutes(-5), ts0.AddMinutes(5))}", jwt);
        using JsonDocument mDoc = JsonDocument.Parse(await m.Content.ReadAsStringAsync());
        double.Parse(mDoc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture).Should().Be(100d);
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice05_ParquetBinaryImportToParquetOutputRoundtrip(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tenant = $"s05-t-{profileIndex}";
        DateTime ts0 = DateTime.UtcNow.AddMinutes(-9);

        byte[] pqBytes;
        using (MemoryStream ms = new())
        {
            ParquetColumnSpec[] cols =
            [
                new("eventId", ParquetColumnKind.String, false),
                new("tenantId", ParquetColumnKind.String, false),
                new("sessionId", ParquetColumnKind.String, false),
                new("eventType", ParquetColumnKind.String, false),
                new("country", ParquetColumnKind.String, false),
                new("timestamp", ParquetColumnKind.String, false),
                new("revenue", ParquetColumnKind.String, false),
            ];
            await using ParquetStreamWriter writer = new(ms, cols, ParquetCompressionKind.Snappy, 2);
            string[] countries = ["US", "US", "JP"];
            for (int i = 0; i < 3; i++)
            {
                await writer.WriteRowAsync(
                [
                    ParquetCell.FromString(Guid.NewGuid().ToString("D")),
                    ParquetCell.FromString(tenant),
                    ParquetCell.FromString($"pqs-{i}"),
                    ParquetCell.FromString("purchase"),
                    ParquetCell.FromString(countries[i]),
                    ParquetCell.FromString(ts0.AddSeconds(i).ToString("O")),
                    ParquetCell.FromString("25"),
                ], CancellationToken.None);
            }
            await writer.CompleteAsync(CancellationToken.None);
            pqBytes = ms.ToArray();
        }

        using (ByteArrayContent content = new(pqBytes))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.apache.parquet");
            using HttpResponseMessage resp = await node.PostKeyAsync("/api/v1/telemetry/import/parquet", p.ServerKey, content);
            resp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string jwt = _fx.IssueJwt(profileIndex, tenant);
        await node.WaitUntilTimelineCountAsync(jwt, ts0.AddMinutes(-5), ts0.AddMinutes(5), 3);

        using HttpResponseMessage bd = await node.GetJwtAsync(
            $"/api/v1/analytics/breakdown?groupBy=country&metric=events&{Win(ts0.AddMinutes(-5), ts0.AddMinutes(5))}&format=parquet",
            jwt);
        bd.StatusCode.Should().Be(HttpStatusCode.OK);
        bd.Content.Headers.ContentType?.MediaType.Should().Be("application/vnd.apache.parquet");
        ParquetCell[][] rows = new ParquetFileReader().ReadAllRows(await bd.Content.ReadAsByteArrayAsync());
        rows.Length.Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice06_IdentityStitchingAcrossAnonymousSessionIdentifyAndFunnelRetention(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tenant = $"s06-t-{profileIndex}";
        DateTime ts0 = DateTime.UtcNow.AddMinutes(-20);

        string[] events =
        [
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"anon-s1","eventType":"page_view","country":"US","timestamp":"{{{ts0:O}}}"}""",
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"anon-s1","userId":"u-stitch-1","eventType":"identify","country":"US","timestamp":"{{{ts0.AddSeconds(5):O}}}"}""",
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"auth-s2","userId":"u-stitch-1","eventType":"purchase","country":"US","timestamp":"{{{ts0.AddSeconds(15):O}}}","measures":{"revenue":"75"}}""",
        ];

        foreach (string ev in events)
        {
            using HttpResponseMessage r = await node.PostKeyAsync("/api/v1/telemetry/track", p.ServerKey, Json(ev));
            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string jwt = _fx.IssueJwt(profileIndex, tenant);
        await node.WaitUntilTimelineCountAsync(jwt, ts0.AddMinutes(-5), ts0.AddMinutes(5), 3);
        string win = Win(ts0.AddMinutes(-5), ts0.AddMinutes(5));

        using (HttpResponseMessage funnel = await node.GetJwtAsync($"/api/v1/analytics/funnel?step=page_view&step=purchase&grain=identities&{win}", jwt))
        {
            funnel.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await funnel.Content.ReadAsStringAsync());
            JsonElement steps = doc.RootElement.GetProperty("steps");
            steps[0].GetProperty("count").GetInt64().Should().Be(1);
            steps[1].GetProperty("count").GetInt64().Should().Be(1);
        }

        using (HttpResponseMessage ret = await node.GetJwtAsync($"/api/v1/analytics/retention?period=day&by=identities&{win}", jwt))
        {
            ret.StatusCode.Should().Be(HttpStatusCode.OK);
            (await ret.Content.ReadAsStringAsync()).Should().Contain("\"size\":1");
        }
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice07_TenantAttributesAndTenantSetAggregationIsolation(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tA = $"s07-a-{profileIndex}";
        string tB = $"s07-b-{profileIndex}";
        string tC = $"s07-c-{profileIndex}";
        string tierValue = $"ent_{profileIndex}";
        string otherTier = $"free_{profileIndex}";

        string taBody = $$$"""{"projectId":"{{{p.ProjectId}}}","tenants":[{"tenantId":"{{{tA}}}","attributes":{"tier":"{{{tierValue}}}"}},{"tenantId":"{{{tB}}}","attributes":{"tier":"{{{tierValue}}}"}},{"tenantId":"{{{tC}}}","attributes":{"tier":"{{{otherTier}}}"}}]}""";
        using (HttpResponseMessage taResp = await node.PostKeyAsync("/api/v1/tenants/attributes", p.ServerKey, Json(taBody)))
        {
            taResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        DateTime ts0 = DateTime.UtcNow.AddMinutes(-7);
        foreach ((string tenant, string amt) in new[] { (tA, "110"), (tB, "220"), (tC, "999") })
        {
            string ev = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"s-ts","eventType":"purchase","country":"US","timestamp":"{{{ts0:O}}}","measures":{"revenue":"{{{amt}}}"}}""";
            using HttpResponseMessage r = await node.PostKeyAsync("/api/v1/telemetry/track", p.ServerKey, Json(ev));
            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        await node.WaitUntilTimelineCountAsync(_fx.IssueJwt(profileIndex, tC), ts0.AddMinutes(-5), ts0.AddMinutes(5), 1);
        await node.WaitUntilTimelineCountAsync(_fx.IssueJwt(profileIndex, tA), ts0.AddMinutes(-5), ts0.AddMinutes(5), 1);
        await node.WaitUntilTimelineCountAsync(_fx.IssueJwt(profileIndex, tB), ts0.AddMinutes(-5), ts0.AddMinutes(5), 1);

        string jwtSet = _fx.IssueJwt(profileIndex, tenantId: null, tenantSet: $"tier:{tierValue}");
        using HttpResponseMessage mResp = await node.GetJwtAsync($"/api/v1/analytics/metrics/total_rev?{Win(ts0.AddMinutes(-5), ts0.AddMinutes(5))}", jwtSet);
        mResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument doc = JsonDocument.Parse(await mResp.Content.ReadAsStringAsync());
        double.Parse(doc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture).Should().Be(330d);
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice08_ReferenceTableUpsertAndSavedReportJoinGroupBy(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tenant = $"s08-t-{profileIndex}";

        string refBody = $$$"""{"projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","rows":[{"key":"u-plat","attributes":{"segment":"platinum"}},{"key":"u-silv","attributes":{"segment":"silver"}}]}""";
        using (HttpResponseMessage raResp = await node.PutKeyAsync("/api/v1/telemetry/references/accounts", p.ServerKey, Json(refBody)))
        {
            raResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        DateTime ts0 = DateTime.UtcNow.AddMinutes(-6);
        string[] events =
        [
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"sr1","userId":"u-plat","eventType":"purchase","country":"US","timestamp":"{{{ts0:O}}}","measures":{"revenue":"400"}}""",
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"sr2","userId":"u-silv","eventType":"purchase","country":"US","timestamp":"{{{ts0.AddSeconds(2):O}}}","measures":{"revenue":"60"}}""",
        ];
        foreach (string ev in events)
        {
            using HttpResponseMessage r = await node.PostKeyAsync("/api/v1/telemetry/track", p.ServerKey, Json(ev));
            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string jwt = _fx.IssueJwt(profileIndex, tenant);
        await node.WaitUntilTimelineCountAsync(jwt, ts0.AddMinutes(-5), ts0.AddMinutes(5), 2);

        using HttpResponseMessage rep = await node.GetJwtAsync($"/api/v1/analytics/reports/segment_rev?{Win(ts0.AddMinutes(-5), ts0.AddMinutes(5))}", jwt);
        rep.StatusCode.Should().Be(HttpStatusCode.OK);
        string repJson = await rep.Content.ReadAsStringAsync();
        repJson.Should().Contain("platinum");
        repJson.Should().Contain("400");
        repJson.Should().Contain("silver");
        repJson.Should().Contain("60");
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice09_ActorCohortEventSegmentAndRollupExplainParity(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tenant = $"s09-t-{profileIndex}";

        DateTime hourFloor = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, DateTimeKind.Utc);
        DateTime tsInFullHour = hourFloor.AddHours(-2).AddMinutes(10);

        string[] events =
        [
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"sc1","userId":"u-whale","eventType":"purchase","country":"US","timestamp":"{{{tsInFullHour:O}}}","measures":{"revenue":"180"}}""",
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"sc2","userId":"u-small","eventType":"purchase","country":"DE","timestamp":"{{{tsInFullHour.AddSeconds(5):O}}}","measures":{"revenue":"20"}}""",
        ];
        foreach (string ev in events)
        {
            using HttpResponseMessage r = await node.PostKeyAsync("/api/v1/telemetry/track", p.ServerKey, Json(ev));
            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string jwt = _fx.IssueJwt(profileIndex, tenant);
        await node.WaitUntilTimelineCountAsync(jwt, hourFloor.AddHours(-2), hourFloor.AddHours(-1), 2);

        string fullHourWin = Win(hourFloor.AddHours(-2), hourFloor.AddHours(-1));
        string hybridWin = Win(hourFloor.AddHours(-2).AddMinutes(-15), hourFloor.AddHours(-1).AddMinutes(15));

        using (HttpResponseMessage expRollup = await node.GetJwtAsync($"/api/v1/analytics/metrics/total_rev/explain?{fullHourWin}", jwt))
        {
            expRollup.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await expRollup.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("source").GetString().Should().Be("rollup");
        }
        using (HttpResponseMessage expHybrid = await node.GetJwtAsync($"/api/v1/analytics/metrics/total_rev/explain?{hybridWin}", jwt))
        {
            expHybrid.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await expHybrid.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("source").GetString().Should().Be("hybrid");
        }
        using (HttpResponseMessage expCohort = await node.GetJwtAsync($"/api/v1/analytics/metrics/total_rev/explain?{fullHourWin}&cohort=big_spenders", jwt))
        {
            expCohort.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await expCohort.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("source").GetString().Should().Be("raw");
        }

        double rollupVal = 0;
        for (int attempt = 0; attempt < 40; attempt++)
        {
            using HttpResponseMessage valRollup = await node.GetJwtAsync($"/api/v1/analytics/metrics/total_rev?{fullHourWin}", jwt);
            using JsonDocument rDoc = JsonDocument.Parse(await valRollup.Content.ReadAsStringAsync());
            rDoc.RootElement.GetProperty("source").GetString().Should().Be("rollup");
            rollupVal = double.Parse(rDoc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture);
            if (Math.Abs(rollupVal - 200d) < 0.01d)
            {
                break;
            }
            await Task.Delay(50);
        }
        rollupVal.Should().Be(200d);

        using (HttpResponseMessage valRaw = await node.GetJwtAsync($"/api/v1/analytics/metrics/total_rev?{fullHourWin}&execution=raw", jwt))
        {
            using JsonDocument rawDoc = JsonDocument.Parse(await valRaw.Content.ReadAsStringAsync());
            rawDoc.RootElement.GetProperty("source").GetString().Should().Be("raw");
            double.Parse(rawDoc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture).Should().Be(200d);
        }

        using (HttpResponseMessage cohortMetric = await node.GetJwtAsync($"/api/v1/analytics/metrics/total_rev?{fullHourWin}&cohort=big_spenders&segment=us_only", jwt))
        {
            cohortMetric.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument cDoc = JsonDocument.Parse(await cohortMetric.Content.ReadAsStringAsync());
            double.Parse(cDoc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture).Should().Be(180d);
        }
    }

    [Theory]
    [MemberData(nameof(ProfileIndices))]
    public async Task Slice10_OutboundFilesystemExportAndSuccessManifestVerification(int profileIndex)
    {
        CombinatorialMatrixClusterFixture.NodeRuntime node = _fx.NodeFor(profileIndex);
        EngineMatrixProfile p = node.Profile;
        string tenant = $"s10-t-{profileIndex}";
        DateTime ts0 = DateTime.UtcNow.AddMinutes(-5);

        string ev = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{p.ProjectId}}}","tenantId":"{{{tenant}}}","sessionId":"se1","eventType":"purchase","country":"US","timestamp":"{{{ts0:O}}}","measures":{"revenue":"77"}}""";
        using (HttpResponseMessage r = await node.PostKeyAsync("/api/v1/telemetry/track", p.ServerKey, Json(ev)))
        {
            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string jwt = _fx.IssueJwt(profileIndex, tenant);
        await node.WaitUntilTimelineCountAsync(jwt, ts0.AddMinutes(-5), ts0.AddMinutes(5), 1);

        Guid exportId = Guid.NewGuid();
        string reqJson = JsonSerializer.Serialize(new
        {
            exportId,
            tenantId = tenant,
            from = ts0.AddMinutes(-5).ToString("O"),
            to = ts0.AddMinutes(5).ToString("O"),
        });
        using (HttpResponseMessage expResp = await node.PostKeyAsync("/api/v1/telemetry/exports/fs_e2e", p.ServerKey, Json(reqJson)))
        {
            expResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
            using JsonDocument doc = JsonDocument.Parse(await expResp.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("state").GetString().Should().Be("complete");
        }

        string folder = Path.Combine(node.ExportDir, p.ProjectId, exportId.ToString("N"));
        string manifestPath = Path.Combine(folder, "_SUCCESS.json");
        string partPath = Path.Combine(folder, "part-00000.ndjson");
        File.Exists(manifestPath).Should().BeTrue();
        File.Exists(partPath).Should().BeTrue();

        byte[] partBytes = await File.ReadAllBytesAsync(partPath);
        string actualSha = Convert.ToHexStringLower(SHA256.HashData(partBytes));
        using JsonDocument manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(manifestPath));
        manifest.RootElement.GetProperty("rowCount").GetInt64().Should().Be(1);
        manifest.RootElement.GetProperty("partSha256").GetString().Should().Be(actualSha);
    }

    private static StringContent Json(string raw) => new(raw, Encoding.UTF8, "application/json");

    private static string Win(DateTime from, DateTime to) =>
        $"from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";
}
