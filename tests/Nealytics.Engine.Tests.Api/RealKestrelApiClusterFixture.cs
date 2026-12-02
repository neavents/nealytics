using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Nealytics.ClickHouse;
using Nealytics.Engine.Features.OpenApiAndSdk;
using Nealytics.Engine.Infrastructure.Configuration;
using Testcontainers.ClickHouse;

namespace Nealytics.Engine.Tests.Api;

[CollectionDefinition("RealKestrelApi")]
public sealed class RealKestrelApiCollection : ICollectionFixture<RealKestrelApiClusterFixture>;

public sealed class RealKestrelApiClusterFixture : IAsyncLifetime
{
    public const string ProjectAlpha = "api_alpha";
    public const string ProjectBeta = "api_beta";
    public const string Tenant1 = "tenant-1";
    public const string Tenant2 = "tenant-2";

    public const string AlphaPublicKey = "k-api-alpha-public";
    public const string AlphaServerKey = "k-api-alpha-server";
    public const string BetaPublicKey = "k-api-beta-public";
    public const string BetaServerKey = "k-api-beta-server";
    public const string AdminReloadKey = "api-admin-reload-key-secret";
    public const string JwtSigningKey = "this-is-the-api-test-jwt-signing-key-64-bytes-long-0123456789ab!";
    public const string JwtIssuer = "nealytics-api-tests";
    public const string JwtAudience = "nealytics-api-clients";

    private readonly ClickHouseContainer _clickHouse = new ClickHouseBuilder(
            "clickhouse/clickhouse-server:25.3")
        .WithDatabase("nealytics_core")
        .WithUsername("apitest")
        .WithPassword("apitest-only-password")
        .WithLabel("nealytics.scope", "api-tests")
        .Build();

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"nealytics_api_{Guid.NewGuid():N}");
    private WebApplication? _mockUpstream;
    private Process? _engineProcess;
    private string _schemaPath = string.Empty;
    private string _exportDir = string.Empty;

    public string BaseUrl { get; private set; } = string.Empty;
    public string MockUpstreamUrl { get; private set; } = string.Empty;
    public string ClickHouseConnectionString { get; private set; } = string.Empty;
    public HttpClient Http { get; private set; } = null!;

    public DateTime WindowStartUtc { get; private set; }
    public DateTime WindowEndUtc { get; private set; }

    public Guid SeededJobId { get; private set; }
    public Guid SeededQuarantineId { get; private set; }
    public Guid SeededExportId { get; private set; }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempRoot);
        string walDir = Path.Combine(_tempRoot, "wal");
        _exportDir = Path.Combine(_tempRoot, "exports");
        _schemaPath = Path.Combine(_tempRoot, "schema.json");
        Directory.CreateDirectory(walDir);
        Directory.CreateDirectory(_exportDir);

        await _clickHouse.StartAsync();
        DirectoryInfo? repoDir = new(AppContext.BaseDirectory);
        while (repoDir is not null && !File.Exists(Path.Combine(repoDir.FullName, "clickhouse-init.sql")))
        {
            repoDir = repoDir.Parent;
        }
        if (repoDir is not null)
        {
            string initSql = await File.ReadAllTextAsync(Path.Combine(repoDir.FullName, "clickhouse-init.sql"));
            var initRes = await _clickHouse.ExecScriptAsync(initSql);
            initRes.ExitCode.Should().Be(0, initRes.Stderr);
        }

        ClickHouseConnectionString = new ClickHouseConnectionStringBuilder
        {
            Host = _clickHouse.Hostname,
            Port = _clickHouse.GetMappedPublicPort(9000),
            Database = "nealytics_core",
            User = "apitest",
            Password = "apitest-only-password",
        }.ToString();

        await StartMockUpstreamAsync();

        int enginePort = GetFreeTcpPort();
        BaseUrl = $"http://127.0.0.1:{enginePort}";

        await WriteSchemaFileAsync(enableKafkaAndCdc: true);

        string engineDll = typeof(OpenApiEndpoint).Assembly.Location;
        ProcessStartInfo psi = new("dotnet", $"exec \"{engineDll}\" --urls \"{BaseUrl}\"")
        {
            WorkingDirectory = Path.GetDirectoryName(engineDll)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["TelemetryEngine__ClickHouseConnectionString"] = ClickHouseConnectionString;
        psi.Environment["TelemetryEngine__SchemaFile"] = _schemaPath;
        psi.Environment["TelemetryEngine__WriteAheadLogDirectory"] = walDir;
        psi.Environment["TelemetryEngine__JwtSymmetricKey"] = JwtSigningKey;
        psi.Environment["TelemetryEngine__JwtIssuer"] = JwtIssuer;
        psi.Environment["TelemetryEngine__JwtAudience"] = JwtAudience;
        psi.Environment["TelemetryEngine__ReadScopeClaim"] = "scope";
        psi.Environment["TelemetryEngine__AdminReloadKey"] = AdminReloadKey;
        psi.Environment["TelemetryEngine__DatabaseBatchCommitSize"] = "1";
        psi.Environment["TelemetryEngine__ForceFlushIntervalSeconds"] = "1";
        psi.Environment["TelemetryEngine__MaxQueryLimit"] = "50";
        psi.Environment["TelemetryEngine__MaxRequestBodyBytes"] = "65536";
        psi.Environment["TelemetryEngine__PublicKeyTimestampToleranceSeconds"] = "300";
        psi.Environment["TelemetryEngine__EnablePrometheusScrape"] = "true";
        psi.Environment["TelemetryEngine__EnableMcpServer"] = "true";
        psi.Environment["TelemetryEngine__McpMaxRequestBytes"] = "8192";
        psi.Environment["TelemetryEngine__EnableCsvImport"] = "true";
        psi.Environment["TelemetryEngine__EnableNdjsonImport"] = "true";
        psi.Environment["TelemetryEngine__EnableParquetImport"] = "true";
        psi.Environment["TelemetryEngine__EnableImportJobs"] = "true";
        psi.Environment["TelemetryEngine__EnableQuarantine"] = "true";
        psi.Environment["TelemetryEngine__EnableOutboundSinks"] = "true";
        psi.Environment["TelemetryEngine__EnablePostgresCdc"] = "true";
        psi.Environment["TelemetryEngine__EnableQueryResultCache"] = "true";
        psi.Environment["TelemetryEngine__QueryResultCacheTtlSeconds"] = "60";
        psi.Environment["TelemetryEngine__EnableRequestDecompression"] = "true";
        psi.Environment["TelemetryEngine__EnableAnalyticsRollupPlanning"] = "true";
        psi.Environment["TelemetryEngine__AnalyticsRollupSourceIsAppendOnly"] = "false";
        psi.Environment["TelemetryEngine__RateLimitPermitCount"] = "10000";
        psi.Environment["TelemetryEngine__RateLimitQueueSize"] = "2000";
        psi.Environment["TelemetryEngine__ResourceBracket"] = "medium";

        _engineProcess = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch Nealytics.Engine process.");
        StringBuilder stderrLog = new();
        _engineProcess.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderrLog) stderrLog.AppendLine(e.Data); };
        _engineProcess.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (stderrLog) stderrLog.AppendLine(e.Data); };
        _engineProcess.BeginErrorReadLine();
        _engineProcess.BeginOutputReadLine();

        Http = new HttpClient
        {
            BaseAddress = new Uri(BaseUrl),
            Timeout = TimeSpan.FromSeconds(20),
        };

        await WaitForReadyAsync(stderrLog);
        await SeedBaselineFixturesAsync();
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
        if (_mockUpstream is not null)
        {
            await _mockUpstream.DisposeAsync();
        }
        await _clickHouse.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }
    }

    public string IssueJwt(
        string? projectId = ProjectAlpha,
        string? tenantId = Tenant1,
        string? tenantSet = null,
        string? scope = "*",
        string? signingKeyOverride = null,
        DateTime? expiresUtc = null,
        string? role = "admin")
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(signingKeyOverride ?? JwtSigningKey);
        SymmetricSecurityKey key = new(keyBytes);
        SigningCredentials creds = new(key, SecurityAlgorithms.HmacSha256);

        List<Claim> claims = [];
        if (projectId is not null) claims.Add(new Claim("project_id", projectId));
        if (tenantId is not null) claims.Add(new Claim("tenant_id", tenantId));
        if (tenantSet is not null) claims.Add(new Claim("tenant_set", tenantSet));
        if (scope is not null) claims.Add(new Claim("scope", scope));
        if (role is not null) claims.Add(new Claim("role", role));

        DateTime exp = expiresUtc ?? DateTime.UtcNow.AddHours(1);
        JwtSecurityToken token = new(
            issuer: JwtIssuer,
            audience: JwtAudience,
            claims: claims,
            notBefore: exp.AddHours(-1),
            expires: exp,
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public async Task<HttpResponseMessage> SendWithJwtAsync(HttpMethod method, string pathAndQuery, string jwt, HttpContent? content = null, string? accept = null)
    {
        using HttpRequestMessage req = new(method, pathAndQuery);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        if (!string.IsNullOrEmpty(accept))
        {
            req.Headers.Accept.ParseAdd(accept);
        }
        if (content is not null)
        {
            req.Content = content;
        }
        return await Http.SendAsync(req);
    }

    public async Task<HttpResponseMessage> SendWithProjectKeyAsync(HttpMethod method, string pathAndQuery, string key, HttpContent? content = null)
    {
        using HttpRequestMessage req = new(method, pathAndQuery);
        req.Headers.Add("X-Project-Key", key);
        if (content is not null)
        {
            req.Content = content;
        }
        return await Http.SendAsync(req);
    }

    private async Task StartMockUpstreamAsync()
    {
        WebApplicationBuilder mockBuilder = WebApplication.CreateSlimBuilder();
        mockBuilder.Logging.ClearProviders();
        mockBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        _mockUpstream = mockBuilder.Build();
        _mockUpstream.MapMethods("/{**catchAll}", ["GET", "HEAD", "POST", "PUT"], async ctx =>
        {
            using MemoryStream ms = new();
            await ctx.Request.Body.CopyToAsync(ms);
            if (ctx.Request.Query.ContainsKey("list-type"))
            {
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync(
                    "<ListBucketResult><IsTruncated>false</IsTruncated></ListBucketResult>");
                return;
            }
            ctx.Response.Headers.ETag = "\"mock-etag-1\"";
            ctx.Response.ContentLength = 0;
            ctx.Response.StatusCode = 200;
        });
        await _mockUpstream.StartAsync();
        MockUpstreamUrl = _mockUpstream.Urls.Single();
    }

    private async Task WriteSchemaFileAsync(bool enableKafkaAndCdc)
    {
        TelemetryEngineOptions cfg = new()
        {
            IngestionKeys =
            [
                new() { Key = AlphaPublicKey, Scope = "public", ProjectId = ProjectAlpha, EventTypes = "page_view,click,purchase,identify" },
                new() { Key = AlphaServerKey, Scope = "server", ProjectId = ProjectAlpha },
                new() { Key = BetaPublicKey, Scope = "public", ProjectId = ProjectBeta, EventTypes = "page_view" },
                new() { Key = BetaServerKey, Scope = "server", ProjectId = ProjectBeta },
            ],
            AliasEventType = "identify",
            S3Sources =
            [
                new()
                {
                    Name = "s3_alpha",
                    ProjectId = ProjectAlpha,
                    Endpoint = MockUpstreamUrl,
                    Bucket = "alpha-bkt",
                    Region = "us-east-1",
                    AccessKey = "ak",
                    SecretKey = "sk",
                    PathStyle = true,
                    AllowInsecureHttp = true,
                },
            ],
            HttpSources =
            [
                new()
                {
                    Name = "http_alpha",
                    ProjectId = ProjectAlpha,
                    Url = MockUpstreamUrl + "/feed.ndjson",
                    IdentityKey = Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef")),
                    AllowInsecureHttp = true,
                },
            ],
            GcsSources =
            [
                new()
                {
                    Name = "gcs_alpha",
                    ProjectId = ProjectAlpha,
                    Endpoint = MockUpstreamUrl,
                    Bucket = "alpha-gcs",
                    AccessKey = "gak",
                    SecretKey = "gsk",
                    IdentityKey = Convert.ToBase64String(Encoding.UTF8.GetBytes("fedcba9876543210fedcba9876543210")),
                    AllowInsecureHttp = true,
                },
            ],
            OutboundSinks =
            [
                new()
                {
                    Name = "fs_alpha",
                    ProjectId = ProjectAlpha,
                    Provider = "filesystem",
                    Format = "ndjson",
                    DirectoryPath = _exportDir,
                },
                new()
                {
                    Name = "wh_alpha",
                    ProjectId = ProjectAlpha,
                    Provider = "webhook",
                    Format = "ndjson",
                    Endpoint = MockUpstreamUrl + "/hook",
                    SigningSecret = "wh-secret-32-bytes-minimum-key!!",
                    AllowInsecureHttp = true,
                },
            ],
            Kafka = enableKafkaAndCdc ? new()
            {
                Enabled = true,
                BootstrapServers = "127.0.0.1:19092",
                Topic = "alpha-default",
                GroupId = "alpha-grp",
                ProjectKey = AlphaServerKey,
                InitialOffset = "latest",
                SecurityProtocol = "plaintext",
            } : null,
            KafkaSources = enableKafkaAndCdc ?
            [
                new()
                {
                    Name = "kf_alpha",
                    Enabled = true,
                    BootstrapServers = "127.0.0.1:19093",
                    Topic = "alpha-named",
                    GroupId = "alpha-named-grp",
                    ProjectKey = AlphaServerKey,
                    InitialOffset = "latest",
                    SecurityProtocol = "plaintext",
                },
            ] : [],
            PostgresCdcSources = enableKafkaAndCdc ?
            [
                new()
                {
                    Name = "pg_alpha",
                    Enabled = true,
                    ProjectId = ProjectAlpha,
                    ProjectKey = AlphaServerKey,
                    Host = "127.0.0.1",
                    Port = 19432,
                    Database = "appdb",
                    Username = "pg",
                    Password = "pw",
                    SslMode = "disable",
                    AllowInsecurePlaintext = true,
                    SlotName = "api_slot",
                    PublicationName = "api_pub",
                    PollIdleMs = 1000,
                    Tables =
                    [
                        new()
                        {
                            Schema = "public",
                            Table = "ev_cdc",
                            KeyColumns = ["id"],
                            TargetKind = "events",
                            IncludeDeletes = false,
                            SourceMapping = new()
                            {
                                Fields = new()
                                {
                                    ["projectId"] = new() { Default = ProjectAlpha },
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
            ] : [],
            CsvSourceMappings = new()
            {
                [ProjectAlpha] = new()
                {
                    Fields = new()
                    {
                        ["projectId"] = new() { Default = ProjectAlpha },
                        ["eventId"] = new() { Path = ["eventId"] },
                        ["tenantId"] = new() { Path = ["tenantId"] },
                        ["eventType"] = new() { Path = ["eventType"] },
                        ["timestamp"] = new() { Path = ["timestamp"] },
                    },
                },
            },
            ParquetSourceMappings = new()
            {
                [ProjectAlpha] = new()
                {
                    Fields = new()
                    {
                        ["projectId"] = new() { Default = ProjectAlpha },
                        ["eventId"] = new() { Path = ["eventId"] },
                        ["tenantId"] = new() { Path = ["tenantId"] },
                        ["eventType"] = new() { Path = ["eventType"] },
                        ["timestamp"] = new() { Path = ["timestamp"] },
                    },
                },
            },
            ProjectSchemas =
            [
                new()
                {
                    ProjectId = ProjectAlpha,
                    Dimensions =
                    [
                        new() { Name = "plan_code", Type = "LowCardinality" },
                        new() { Name = "retired_dim", Type = "String", Retired = true },
                    ],
                    Measures =
                    [
                        new() { Name = "revenue", Type = "Float64", Aggregations = "sum,avg,min,max,count,p50,p95", Minimum = 0, Maximum = 1_000_000 },
                        new() { Name = "internal_cost", Type = "Float64", Aggregations = "sum", ServerOnly = true },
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
                            Name = "avg_order",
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
                        new() { Name = "us_buyers", Filters = ["country:US", "event_type:purchase"] },
                    ],
                    ActorCohorts =
                    [
                        new()
                        {
                            Name = "power_users",
                            ActorKey = "user_id",
                            StitchIdentity = true,
                            Include = [new() { EventType = "purchase", WindowDays = 7, Aggregation = "sum", Measure = "revenue", Operator = ">=", Threshold = 10 }],
                        },
                    ],
                    SavedReports =
                    [
                        new()
                        {
                            Name = "exec_summary",
                            Segment = "us_buyers",
                            Fields = [new() { Name = "rev", Metric = "total_rev" }, new() { Name = "orders", Metric = "buy_count" }],
                            Limit = 20,
                        },
                        new()
                        {
                            Name = "grouped_rev",
                            Fields = [new() { Name = "rev", Metric = "total_rev" }],
                            GroupBy = ["country", "ref.accounts.segment"],
                            Limit = 20,
                            Parameters = [new() { Name = "country_eq", Column = "country", Type = "string", Comparison = "eq", Required = false }],
                        },
                    ],
                    Rollups =
                    [
                        new() { Name = "alpha_hourly", Grain = "hour", EventTypes = "purchase", Dimensions = "country", Measures = "revenue:sum" },
                    ],
                },
                new()
                {
                    ProjectId = ProjectBeta,
                    NamedMetrics = [new() { Name = "beta_events", Aggregation = "count" }],
                },
            ],
        };

        await File.WriteAllTextAsync(_schemaPath, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
        {
            ["TelemetryEngine"] = cfg,
        }));
    }

    private async Task WaitForReadyAsync(StringBuilder stderrLog)
    {
        string lastStatus = "none";
        for (int i = 0; i < 200; i++)
        {
            if (_engineProcess!.HasExited)
            {
                string logs;
                lock (stderrLog) logs = stderrLog.ToString();
                throw new InvalidOperationException($"Nealytics.Engine exited early ({_engineProcess.ExitCode}):\n{logs}");
            }
            try
            {
                using HttpResponseMessage resp = await Http.GetAsync("/ready");
                lastStatus = $"HTTP {(int)resp.StatusCode}";
                if (resp.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                lastStatus = ex.GetType().Name + ": " + ex.Message;
            }
            await Task.Delay(100);
        }
        string dump;
        lock (stderrLog) dump = stderrLog.ToString();
        throw new TimeoutException($"Timed out waiting for Nealytics.Engine /ready (last={lastStatus}):\n{dump}");
    }

    private async Task SeedBaselineFixturesAsync()
    {
        DateTime now = DateTime.UtcNow;
        WindowStartUtc = now.AddMinutes(-30);
        WindowEndUtc = now.AddMinutes(5);

        using (HttpResponseMessage ta = await SendWithProjectKeyAsync(
            HttpMethod.Post,
            "/api/v1/tenants/attributes",
            AlphaServerKey,
            new StringContent($$$"""{"projectId":"{{{ProjectAlpha}}}","tenants":[{"tenantId":"{{{Tenant1}}}","attributes":{"tier":"enterprise"}},{"tenantId":"{{{Tenant2}}}","attributes":{"tier":"starter"}}]}""", Encoding.UTF8, "application/json")))
        {
            ta.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (HttpResponseMessage ra = await SendWithProjectKeyAsync(
            HttpMethod.Put,
            "/api/v1/telemetry/references/accounts",
            AlphaServerKey,
            new StringContent($$$"""{"projectId":"{{{ProjectAlpha}}}","tenantId":"{{{Tenant1}}}","rows":[{"key":"u-alpha-1","attributes":{"segment":"vip"}}]}""", Encoding.UTF8, "application/json")))
        {
            ra.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        DateTime t0 = now.AddMinutes(-15);
        string[] seedPayloads =
        [
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{ProjectAlpha}}}","tenantId":"{{{Tenant1}}}","sessionId":"s-a1","userId":"u-alpha-1","eventType":"page_view","country":"US","timestamp":"{{{t0:O}}}","dimensions":{"plan_code":"ent"},"measures":{"revenue":"0"}}""",
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{ProjectAlpha}}}","tenantId":"{{{Tenant1}}}","sessionId":"s-a1","userId":"u-alpha-1","eventType":"purchase","country":"US","timestamp":"{{{t0.AddSeconds(10):O}}}","dimensions":{"plan_code":"ent"},"measures":{"revenue":"100"}}""",
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{ProjectAlpha}}}","tenantId":"{{{Tenant1}}}","sessionId":"s-a2","userId":"u-alpha-2","eventType":"purchase","country":"DE","timestamp":"{{{t0.AddSeconds(20):O}}}","dimensions":{"plan_code":"ent"},"measures":{"revenue":"50"}}""",
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{ProjectAlpha}}}","tenantId":"{{{Tenant2}}}","sessionId":"s-a9","userId":"u-t2","eventType":"purchase","country":"FR","timestamp":"{{{t0.AddSeconds(30):O}}}","dimensions":{"plan_code":"free"},"measures":{"revenue":"900"}}""",
            $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{ProjectBeta}}}","tenantId":"{{{Tenant1}}}","sessionId":"s-b1","userId":"u-beta-1","eventType":"page_view","country":"JP","timestamp":"{{{t0.AddSeconds(40):O}}}"}""",
        ];

        foreach (string p in seedPayloads)
        {
            string key = p.Contains(ProjectBeta, StringComparison.Ordinal) ? BetaServerKey : AlphaServerKey;
            using HttpResponseMessage resp = await SendWithProjectKeyAsync(
                HttpMethod.Post, "/api/v1/telemetry/track", key,
                new StringContent(p, Encoding.UTF8, "application/json"));
            string body = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Accepted, body);
        }

        SeededJobId = Guid.NewGuid();
        Guid chunkId = Guid.NewGuid();
        string ndjsonChunk = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{ProjectAlpha}}}","tenantId":"{{{Tenant1}}}","sessionId":"s-a3","userId":"u-alpha-1","eventType":"purchase","country":"US","timestamp":"{{{t0.AddSeconds(25):O}}}","dimensions":{"plan_code":"ent"},"measures":{"revenue":"25"}}""" + "\n";
        byte[] ndjsonBytes = Encoding.UTF8.GetBytes(ndjsonChunk);
        string srcHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ndjsonBytes));
        using (HttpRequestMessage jobReq = new(HttpMethod.Post, $"/api/v1/telemetry/import/jobs/{SeededJobId:D}/chunks/{chunkId:D}?offset=0"))
        {
            jobReq.Headers.Add("X-Project-Key", AlphaServerKey);
            jobReq.Headers.Add("X-Import-Source", srcHash);
            jobReq.Headers.Add("X-Import-Source-Bytes", ndjsonBytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            jobReq.Content = new StringContent(ndjsonChunk, Encoding.UTF8, "application/x-ndjson");
            using HttpResponseMessage jobResp = await Http.SendAsync(jobReq);
            string jobBody = await jobResp.Content.ReadAsStringAsync();
            jobResp.StatusCode.Should().Be(HttpStatusCode.Accepted, jobBody);
        }

        string badCsv = "eventId,projectId,tenantId,eventType,timestamp\nbad-id," + ProjectAlpha + ",t1,purchase,not-a-date\n";
        using (HttpResponseMessage csvBad = await SendWithProjectKeyAsync(
            HttpMethod.Post,
            "/api/v1/telemetry/import/csv?onError=quarantine",
            AlphaServerKey,
            new StringContent(badCsv, Encoding.UTF8, "text/csv")))
        {
            _ = csvBad.StatusCode;
        }

        using (HttpResponseMessage qList = await SendWithProjectKeyAsync(HttpMethod.Get, "/api/v1/telemetry/quarantine", AlphaServerKey))
        {
            if (qList.StatusCode == HttpStatusCode.OK)
            {
                using JsonDocument doc = JsonDocument.Parse(await qList.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("records", out JsonElement recs) && recs.GetArrayLength() > 0)
                {
                    SeededQuarantineId = recs[0].GetProperty("quarantineId").GetGuid();
                }
            }
        }
        if (SeededQuarantineId == Guid.Empty)
        {
            SeededQuarantineId = Guid.NewGuid();
        }

        string alphaJwtT1 = IssueJwt(ProjectAlpha, Tenant1);
        for (int i = 0; i < 120; i++)
        {
            using HttpResponseMessage check = await SendWithJwtAsync(HttpMethod.Get, "/api/v1/telemetry/timeline?limit=50", alphaJwtT1);
            if (check.StatusCode == HttpStatusCode.OK)
            {
                using JsonDocument doc = JsonDocument.Parse(await check.Content.ReadAsStringAsync());
                if (doc.RootElement.GetProperty("events").GetArrayLength() >= 4)
                {
                    break;
                }
            }
            await Task.Delay(50);
        }

        SeededExportId = Guid.NewGuid();
        string exportBody = JsonSerializer.Serialize(new
        {
            exportId = SeededExportId,
            tenantId = Tenant1,
            from = WindowStartUtc.ToString("O"),
            to = WindowEndUtc.ToString("O"),
        });
        using (HttpResponseMessage exResp = await SendWithProjectKeyAsync(
            HttpMethod.Post,
            "/api/v1/telemetry/exports/fs_alpha",
            AlphaServerKey,
            new StringContent(exportBody, Encoding.UTF8, "application/json")))
        {
            exResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }
    }

    private static int GetFreeTcpPort()
    {
        using TcpListener l = new(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
