using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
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
using Microsoft.IdentityModel.Tokens;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Protocol;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;
using Testcontainers.ClickHouse;

namespace Nealytics.Engine.Tests.EndToEnd;

[CollectionDefinition("NativeAotE2E")]
public sealed class NativeAotE2ECollection : ICollectionFixture<NativeAotPublishFixture>;

public sealed class NativeAotPublishFixture : IAsyncLifetime
{
    public const string JwtSigningKey = "this-is-the-native-aot-e2e-jwt-signing-key-64-bytes-long-01234!";
    public const string JwtIssuer = "nealytics-native-e2e";
    public const string JwtAudience = "nealytics-native-e2e-clients";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nealytics_native_pub_{Guid.NewGuid():N}");
    public string PublishDir { get; private set; } = string.Empty;
    public string BinaryPath { get; private set; } = string.Empty;
    public string RepoRoot { get; private set; } = string.Empty;
    public string ClickHouseInitSqlPath { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        PublishDir = Path.Combine(_root, "publish");
        Directory.CreateDirectory(PublishDir);

        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Nealytics.slnx")))
        {
            dir = dir.Parent;
        }
        dir.Should().NotBeNull();
        RepoRoot = dir!.FullName;
        ClickHouseInitSqlPath = Path.Combine(RepoRoot, "clickhouse-init.sql");

        string engineCsproj = Path.Combine(RepoRoot, "src", "Nealytics.Engine", "Nealytics.Engine.csproj");
        string nativeLib = "/tmp/nealytics-native/libnealytics_wal.so";
        string nativeArg = File.Exists(nativeLib) ? $"-p:NealyticsNativeLibrary=\"{nativeLib}\"" : string.Empty;

        ProcessStartInfo psi = new(
            "dotnet",
            $"publish \"{engineCsproj}\" -c Release -r linux-x64 --self-contained true -p:TreatWarningsAsErrors=true {nativeArg} -o \"{PublishDir}\"")
        {
            WorkingDirectory = RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch dotnet publish.");
        Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderr = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        string outText = await stdout;
        string errText = await stderr;
        proc.ExitCode.Should().Be(0, $"NativeAOT publish failed:\n{outText}\n{errText}");

        BinaryPath = Path.Combine(PublishDir, "Nealytics.Engine");
        File.Exists(BinaryPath).Should().BeTrue();
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, true); } catch { }
        }
        return Task.CompletedTask;
    }

    public static int GetFreeTcpPort()
    {
        using TcpListener l = new(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public static string IssueJwt(string projectId, string tenantId)
    {
        DateTime now = DateTime.UtcNow;
        JwtSecurityToken tok = new(
            issuer: JwtIssuer,
            audience: JwtAudience,
            claims: [new Claim("project_id", projectId), new Claim("tenant_id", tenantId), new Claim("scope", "*"), new Claim("role", "admin")],
            notBefore: now.AddMinutes(-5),
            expires: now.AddHours(1),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSigningKey)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(tok);
    }

    public Process StartEngine(string baseUrl, Dictionary<string, string> env, StringBuilder logs)
    {
        ProcessStartInfo psi = new(BinaryPath, $"--urls \"{baseUrl}\"")
        {
            WorkingDirectory = PublishDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (KeyValuePair<string, string> kv in env)
        {
            psi.Environment[kv.Key] = kv.Value;
        }
        Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start NativeAOT binary.");
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (logs) logs.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (logs) logs.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    public async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(string[] args, Dictionary<string, string>? env = null)
    {
        ProcessStartInfo psi = new(BinaryPath)
        {
            WorkingDirectory = PublishDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }
        if (env is not null)
        {
            foreach (KeyValuePair<string, string> kv in env)
            {
                psi.Environment[kv.Key] = kv.Value;
            }
        }
        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start NativeAOT CLI.");
        Task<string> o = p.StandardOutput.ReadToEndAsync();
        Task<string> e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await o, await e);
    }

    public static async Task WaitReadyAsync(HttpClient http, Process proc, StringBuilder logs)
    {
        for (int i = 0; i < 300; i++)
        {
            if (proc.HasExited)
            {
                string dump;
                lock (logs) dump = logs.ToString();
                throw new InvalidOperationException($"NativeAOT binary exited early ({proc.ExitCode}):\n{dump}");
            }
            try
            {
                using HttpResponseMessage r = await http.GetAsync("/ready");
                if (r.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch
            {
            }
            await Task.Delay(50);
        }
        string timeoutDump;
        lock (logs) timeoutDump = logs.ToString();
        throw new TimeoutException($"Timed out waiting for NativeAOT /ready:\n{timeoutDump}");
    }
}

[Collection("NativeAotE2E")]
public sealed class NativeAotBinaryCrashRecoveryReloadAndMultiVersionEndToEndTests
{
    private readonly NativeAotPublishFixture _fx;

    public NativeAotBinaryCrashRecoveryReloadAndMultiVersionEndToEndTests(NativeAotPublishFixture fx) => _fx = fx;

    [Fact]
    public async Task PublishedNativeAotArtifact_IsSingleSelfContainedElfWithZeroManagedOrLooseNativeLibraries()
    {
        FileInfo info = new(_fx.BinaryPath);
        info.Exists.Should().BeTrue();
        info.Length.Should().BeGreaterThan(10_000_000);

        byte[] magic = new byte[4];
        await using (FileStream fs = File.OpenRead(_fx.BinaryPath))
        {
            (await fs.ReadAsync(magic)).Should().Be(4);
        }
        magic.Should().Equal([0x7F, (byte)'E', (byte)'L', (byte)'F']);

        Directory.GetFiles(_fx.PublishDir, "*.dll", SearchOption.AllDirectories).Should().BeEmpty();
        Directory.GetFiles(_fx.PublishDir, "*.so", SearchOption.AllDirectories).Should().BeEmpty();
        Directory.GetFiles(_fx.PublishDir, "*.dbg", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Theory]
    [InlineData("csharp")]
    [InlineData("ts")]
    [InlineData("browser-js")]
    public async Task NativeAotCli_ExecutesValidateOpenApiDiffAndAllThreeSdkLanguages(string sdkLang)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"nealytics_aot_cli_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string schemaV1 = Path.Combine(tmp, "v1.json");
            string schemaV2 = Path.Combine(tmp, "v2.json");
            string badSchema = Path.Combine(tmp, "bad.json");
            TelemetryEngineOptions opt1 = new()
            {
                JwtSymmetricKey = NativeAotPublishFixture.JwtSigningKey,
                AdminReloadKey = "cli-diff-admin-reload-key-123",
                IngestionKeys = [new() { Key = "cli-k-1", Scope = "server", ProjectId = "p_cli" }],
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = "p_cli",
                        Dimensions = [new() { Name = "env", Type = "LowCardinality" }],
                        Measures = [new() { Name = "rev", Type = "Float64", Aggregations = "sum" }],
                        NamedMetrics = [new() { Name = "rev_total", Aggregation = "sum", Measure = "rev" }],
                        SavedReports = [new() { Name = "exec", Fields = [new() { Name = "r", Metric = "rev_total" }] }],
                    },
                ],
            };
            TelemetryEngineOptions opt2 = new()
            {
                JwtSymmetricKey = NativeAotPublishFixture.JwtSigningKey,
                AdminReloadKey = "cli-diff-admin-reload-key-123",
                WalIoBackend = "io_uring",
                IngestionKeys = opt1.IngestionKeys,
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = "p_cli",
                        Dimensions = [new() { Name = "env", Type = "LowCardinality" }, new() { Name = "tier", Type = "String" }],
                        Measures = opt1.ProjectSchemas[0].Measures,
                        NamedMetrics = opt1.ProjectSchemas[0].NamedMetrics,
                        SavedReports = opt1.ProjectSchemas[0].SavedReports,
                    },
                ],
            };
            string schemaV3 = Path.Combine(tmp, "v3.json");
            TelemetryEngineOptions opt3 = new()
            {
                JwtSymmetricKey = NativeAotPublishFixture.JwtSigningKey,
                AdminReloadKey = "cli-diff-admin-reload-key-123",
                IngestionKeys = opt1.IngestionKeys,
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = "p_cli",
                        Dimensions = opt1.ProjectSchemas[0].Dimensions,
                        Measures = opt1.ProjectSchemas[0].Measures,
                        NamedMetrics = [.. opt1.ProjectSchemas[0].NamedMetrics, new() { Name = "rev_count", Aggregation = "count" }],
                        SavedReports = opt1.ProjectSchemas[0].SavedReports,
                    },
                ],
            };
            await File.WriteAllTextAsync(schemaV1, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions> { ["TelemetryEngine"] = opt1 }));
            await File.WriteAllTextAsync(schemaV2, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions> { ["TelemetryEngine"] = opt2 }));
            await File.WriteAllTextAsync(schemaV3, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions> { ["TelemetryEngine"] = opt3 }));
            await File.WriteAllTextAsync(badSchema, "{\"TelemetryEngine\":{\"IngestionKeys\":[{\"Key\":\"short\",\"Scope\":\"invalid_scope\"}]}}");

            Dictionary<string, string> env = new()
            {
                ["TelemetryEngine__SchemaFile"] = schemaV1,
                ["TelemetryEngine__WriteAheadLogDirectory"] = Path.Combine(tmp, "wal"),
                ["TelemetryEngine__JwtSymmetricKey"] = NativeAotPublishFixture.JwtSigningKey,
            };

            (int okVal, string valOut, string valErr) = await _fx.RunCliAsync(["--validate-config"], env);
            okVal.Should().Be(0, valErr);
            valOut.Should().Contain("\"valid\":true");

            (int badVal, _, _) = await _fx.RunCliAsync(["--validate-config"], new()
            {
                ["TelemetryEngine__SchemaFile"] = badSchema,
                ["TelemetryEngine__WriteAheadLogDirectory"] = Path.Combine(tmp, "wal2"),
                ["TelemetryEngine__JwtSymmetricKey"] = NativeAotPublishFixture.JwtSigningKey,
            });
            badVal.Should().NotBe(0);

            string oaOut = Path.Combine(tmp, "openapi.json");
            (int oaCode, _, string oaErr) = await _fx.RunCliAsync(["--export-openapi", "--project", "p_cli", "--output", oaOut], env);
            oaCode.Should().Be(0, oaErr);
            (await File.ReadAllTextAsync(oaOut)).Should().Contain("rev_total");

            string sdkOut = Path.Combine(tmp, $"sdk_{sdkLang}.txt");
            (int sdkCode, _, string sdkErr) = await _fx.RunCliAsync(["--generate-sdk", "--lang", sdkLang, "--project", "p_cli", "--output", sdkOut], env);
            sdkCode.Should().Be(0, sdkErr);
            (await File.ReadAllTextAsync(sdkOut)).Length.Should().BeGreaterThan(100);

            (int diffCodeRestart, string diffOutRestart, _) = await _fx.RunCliAsync(["--diff-config", "--baseline", schemaV1, "--candidate", schemaV2]);
            diffCodeRestart.Should().Be(1);
            diffOutRestart.Should().Contain("tier").And.Contain("\"requiresRestart\":true");

            (int diffCodeLive, string diffOutLive, string diffErrLive) = await _fx.RunCliAsync(["--diff-config", "--baseline", schemaV1, "--candidate", schemaV3]);
            diffCodeLive.Should().Be(0, diffErrLive);
            diffOutLive.Should().Contain("rev_count").And.Contain("\"requiresRestart\":false");
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public async Task NativeAotIoUringWal_SurvivesHardSigkillWithClickHouseOfflineAndRecoversZeroLossZeroDuplicates()
    {
        await using ClickHouseContainer ch = await StartClickHouseAsync("clickhouse/clickhouse-server:25.3", "a10-aot-crash");
        await using PauseableTcpProxy proxy = new(ch.Hostname, ch.GetMappedPublicPort(9000));
        proxy.Start();

        string tmp = Path.Combine(Path.GetTempPath(), $"nealytics_aot_crash_{Guid.NewGuid():N}");
        string walDir = Path.Combine(tmp, "wal");
        string schemaFile = Path.Combine(tmp, "schema.json");
        Directory.CreateDirectory(walDir);
        const string proj = "p_aot_crash";
        const string key = "k-aot-crash-srv";

        try
        {
            await WriteSchemaAsync(schemaFile, proj, key, extraDim: false);
            string chConnStr = new ClickHouseConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = proxy.ListenPort,
                Database = "nealytics_core",
                User = "e2etest",
                Password = "e2etest-only-password",
            }.ToString();

            Dictionary<string, string> env = BuildEngineEnv(chConnStr, schemaFile, walDir, ioUring: true, adminKey: "aot-crash-admin-key-123");

            int port1 = NativeAotPublishFixture.GetFreeTcpPort();
            string url1 = $"http://127.0.0.1:{port1}";
            StringBuilder logs1 = new();
            using Process proc1 = _fx.StartEngine(url1, env, logs1);
            using HttpClient http1 = new() { BaseAddress = new Uri(url1), Timeout = TimeSpan.FromSeconds(10) };
            DateTime ts0 = DateTime.UtcNow.AddMinutes(-2);

            try
            {
                await NativeAotPublishFixture.WaitReadyAsync(http1, proc1, logs1);
                string startupLogs1;
                lock (logs1) startupLogs1 = logs1.ToString();
                startupLogs1.Should().Contain("\"Backend\":\"io_uring\"");

                (int hcUp, string hcOut, _) = await _fx.RunCliAsync(["--healthcheck", "--url", url1 + "/health"]);
                hcUp.Should().Be(0);
                hcOut.Should().Contain("healthy");

                proxy.PauseNewAndSeverActive();
                await Task.Delay(100);

                List<string> expectedIds = [];
                for (int i = 0; i < 30; i++)
                {
                    string id = Guid.NewGuid().ToString("D");
                    expectedIds.Add(id);
                    string body = $$$"""{"eventId":"{{{id}}}","projectId":"{{{proj}}}","tenantId":"t-crash","sessionId":"sc-{{{i}}}","eventType":"purchase","country":"US","timestamp":"{{{ts0.AddMilliseconds(i):O}}}","measures":{"revenue":"10"}}""";
                    using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track");
                    req.Headers.Add("X-Project-Key", key);
                    req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    using HttpResponseMessage r = await http1.SendAsync(req);
                    r.StatusCode.Should().Be(HttpStatusCode.Accepted);
                }

                List<string> beaconBatch = [];
                for (int i = 0; i < 20; i++)
                {
                    string id = Guid.NewGuid().ToString("D");
                    expectedIds.Add(id);
                    beaconBatch.Add($$$"""{"eventId":"{{{id}}}","projectId":"{{{proj}}}","tenantId":"t-crash","sessionId":"sb-{{{i}}}","eventType":"purchase","country":"US","timestamp":"{{{ts0.AddSeconds(5).AddMilliseconds(i):O}}}","measures":{"revenue":"5"}}""");
                }
                using (HttpResponseMessage br = await http1.PostAsync(
                    $"/api/v1/telemetry/beacon?k={key}",
                    new StringContent("[" + string.Join(',', beaconBatch) + "]", Encoding.UTF8, "application/json")))
                {
                    br.StatusCode.Should().Be(HttpStatusCode.NoContent);
                }

                proc1.Kill(entireProcessTree: true);
                await proc1.WaitForExitAsync();
            }
            finally
            {
                if (!proc1.HasExited) proc1.Kill(entireProcessTree: true);
            }

            (int hcDown, _, _) = await _fx.RunCliAsync(["--healthcheck", "--url", url1 + "/health"]);
            hcDown.Should().NotBe(0);

            proxy.ResumeTraffic();

            int port2 = NativeAotPublishFixture.GetFreeTcpPort();
            string url2 = $"http://127.0.0.1:{port2}";
            StringBuilder logs2 = new();
            using Process proc2 = _fx.StartEngine(url2, env, logs2);
            using HttpClient http2 = new() { BaseAddress = new Uri(url2), Timeout = TimeSpan.FromSeconds(15) };

            try
            {
                await NativeAotPublishFixture.WaitReadyAsync(http2, proc2, logs2);
                string jwt = NativeAotPublishFixture.IssueJwt(proj, "t-crash");
                string win = $"from={Uri.EscapeDataString(ts0.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(DateTime.UtcNow.AddMinutes(5).ToString("O"))}";

                double? finalRev = null;
                for (int i = 0; i < 200; i++)
                {
                    using HttpRequestMessage mReq = new(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{win}");
                    mReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                    using HttpResponseMessage mResp = await http2.SendAsync(mReq);
                    if (mResp.StatusCode == HttpStatusCode.OK)
                    {
                        using JsonDocument doc = JsonDocument.Parse(await mResp.Content.ReadAsStringAsync());
                        double val = double.Parse(doc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture);
                        if (Math.Abs(val - 400d) < 0.01d)
                        {
                            finalRev = val;
                            break;
                        }
                    }
                    await Task.Delay(50);
                }
                finalRev.Should().Be(400d, "30*10 + 20*5 = 400 exact zero-loss / zero-duplicate WAL replay");

                using HttpRequestMessage cntReq = new(HttpMethod.Get, $"/api/v1/analytics/metrics/buy_count?{win}");
                cntReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                using HttpResponseMessage cntResp = await http2.SendAsync(cntReq);
                using JsonDocument cntDoc = JsonDocument.Parse(await cntResp.Content.ReadAsStringAsync());
                double.Parse(cntDoc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture).Should().Be(50d);
            }
            finally
            {
                if (!proc2.HasExited)
                {
                    proc2.Kill(entireProcessTree: true);
                    await proc2.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Theory]
    [InlineData("sighup")]
    [InlineData("http_admin_reload")]
    public async Task NativeAotLiveZeroDowntimeSchemaReload_HandlesConcurrentWritesAndExposesNewSchema(string triggerKind)
    {
        await using ClickHouseContainer ch = await StartClickHouseAsync("clickhouse/clickhouse-server:25.3", $"a10-aot-rel-{triggerKind}");
        string tmp = Path.Combine(Path.GetTempPath(), $"nealytics_aot_rel_{Guid.NewGuid():N}");
        string walDir = Path.Combine(tmp, "wal");
        string schemaFile = Path.Combine(tmp, "schema.json");
        Directory.CreateDirectory(walDir);
        const string proj = "p_aot_rel";
        const string key = "k-aot-rel-srv";
        const string adminKey = "aot-reload-admin-secret-01";

        try
        {
            await WriteSchemaAsync(schemaFile, proj, key, extraDim: false);
            string chConnStr = BuildConnStr(ch);
            Dictionary<string, string> env = BuildEngineEnv(chConnStr, schemaFile, walDir, ioUring: true, adminKey: adminKey);

            int port = NativeAotPublishFixture.GetFreeTcpPort();
            string url = $"http://127.0.0.1:{port}";
            StringBuilder logs = new();
            using Process proc = _fx.StartEngine(url, env, logs);
            using HttpClient http = new() { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };

            try
            {
                await NativeAotPublishFixture.WaitReadyAsync(http, proc, logs);
                DateTime ts0 = DateTime.UtcNow.AddMinutes(-2);

                using CancellationTokenSource stopTraffic = new();
                ConcurrentBag<HttpStatusCode> errors = [];
                int sentCount = 0;
                Task trafficTask = Task.Run(async () =>
                {
                    while (!stopTraffic.IsCancellationRequested)
                    {
                        int n = Interlocked.Increment(ref sentCount);
                        string body = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{proj}}}","tenantId":"t-rel","sessionId":"sr-{{{n}}}","eventType":"purchase","country":"US","timestamp":"{{{DateTime.UtcNow:O}}}","measures":{"revenue":"1"}}""";
                        using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track");
                        req.Headers.Add("X-Project-Key", key);
                        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                        using HttpResponseMessage r = await http.SendAsync(req);
                        if (r.StatusCode != HttpStatusCode.Accepted)
                        {
                            errors.Add(r.StatusCode);
                        }
                        await Task.Delay(15);
                    }
                });

                await Task.Delay(150);
                await WriteSchemaAsync(schemaFile, proj, key, extraDim: true);

                if (triggerKind == "sighup")
                {
                    using Process kill = Process.Start(new ProcessStartInfo("kill", $"-HUP {proc.Id}") { UseShellExecute = false })!;
                    await kill.WaitForExitAsync();
                    kill.ExitCode.Should().Be(0);
                }
                else
                {
                    using HttpRequestMessage relReq = new(HttpMethod.Post, "/api/v1/telemetry/admin/reload");
                    relReq.Headers.Add("X-Admin-Key", adminKey);
                    (await http.SendAsync(relReq)).StatusCode.Should().Be(HttpStatusCode.OK);
                }

                await Task.Delay(200);
                stopTraffic.Cancel();
                await trafficTask;
                errors.Should().BeEmpty();

                string jwt = NativeAotPublishFixture.IssueJwt(proj, "t-rel");
                bool sawNewMetric = false;
                for (int i = 0; i < 60; i++)
                {
                    using HttpRequestMessage scReq = new(HttpMethod.Get, "/api/v1/schema");
                    scReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                    using HttpResponseMessage scResp = await http.SendAsync(scReq);
                    if (scResp.StatusCode == HttpStatusCode.OK && (await scResp.Content.ReadAsStringAsync()).Contains("checkout_flow", StringComparison.Ordinal))
                    {
                        sawNewMetric = true;
                        break;
                    }
                    await Task.Delay(50);
                }
                sawNewMetric.Should().BeTrue();

                string newEv = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{proj}}}","tenantId":"t-rel","sessionId":"s-new","eventType":"purchase","country":"US","timestamp":"{{{DateTime.UtcNow:O}}}","dimensions":{"checkout_flow":"one_click"},"measures":{"revenue":"50","discount":"15"}}""";
                using (HttpRequestMessage nReq = new(HttpMethod.Post, "/api/v1/telemetry/track"))
                {
                    nReq.Headers.Add("X-Project-Key", key);
                    nReq.Content = new StringContent(newEv, Encoding.UTF8, "application/json");
                    (await http.SendAsync(nReq)).StatusCode.Should().Be(HttpStatusCode.Accepted);
                }

                string win = $"from={Uri.EscapeDataString(ts0.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(DateTime.UtcNow.AddMinutes(5).ToString("O"))}";
                double? discount = null;
                for (int i = 0; i < 120; i++)
                {
                    using HttpRequestMessage dmReq = new(HttpMethod.Get, $"/api/v1/analytics/metrics/total_discount?{win}");
                    dmReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                    using HttpResponseMessage dmResp = await http.SendAsync(dmReq);
                    if (dmResp.StatusCode == HttpStatusCode.OK)
                    {
                        using JsonDocument doc = JsonDocument.Parse(await dmResp.Content.ReadAsStringAsync());
                        double v = double.Parse(doc.RootElement.GetProperty("value").GetString()!, CultureInfo.InvariantCulture);
                        if (Math.Abs(v - 15d) < 0.01d)
                        {
                            discount = v;
                            break;
                        }
                    }
                    await Task.Delay(50);
                }
                discount.Should().Be(15d);
            }
            finally
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Theory]
    [InlineData("clickhouse/clickhouse-server:23.8-alpine", 23)]
    [InlineData("clickhouse/clickhouse-server:25.3", 25)]
    [InlineData("clickhouse/clickhouse-server:26.11-alpine", 26)]
    public async Task NativeAotEngineBinary_ExecutesFullEndToEndWorkflowAcrossClickHouseVersions(string image, int expectedMajor)
    {
        await using ClickHouseContainer ch = await StartClickHouseAsync(image, $"a10-aot-mv-{expectedMajor}");
        string tmp = Path.Combine(Path.GetTempPath(), $"nealytics_aot_mv_{expectedMajor}_{Guid.NewGuid():N}");
        string walDir = Path.Combine(tmp, "wal");
        string schemaFile = Path.Combine(tmp, "schema.json");
        Directory.CreateDirectory(walDir);
        string proj = $"p_mv_{expectedMajor}";
        string key = $"k-mv-{expectedMajor}-srv";

        try
        {
            await WriteSchemaAsync(schemaFile, proj, key, extraDim: true);
            string chConnStr = BuildConnStr(ch);

            await using (ClickHouseConnection chConn = new(chConnStr))
            {
                await chConn.OpenAsync();
                await using ClickHouseCommand verCmd = chConn.CreateCommand("SELECT version()");
                string ver = (string)(await verCmd.ExecuteScalarAsync())!;
                ver.Should().StartWith($"{expectedMajor}.");
            }

            Dictionary<string, string> env = BuildEngineEnv(chConnStr, schemaFile, walDir, ioUring: true, adminKey: $"mv-admin-key-{expectedMajor}-01");
            int port = NativeAotPublishFixture.GetFreeTcpPort();
            string url = $"http://127.0.0.1:{port}";
            StringBuilder logs = new();
            using Process proc = _fx.StartEngine(url, env, logs);
            using HttpClient http = new() { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };

            try
            {
                await NativeAotPublishFixture.WaitReadyAsync(http, proc, logs);
                DateTime ts0 = DateTime.UtcNow.AddMinutes(-3);

                using (HttpRequestMessage raReq = new(HttpMethod.Put, "/api/v1/telemetry/references/accounts"))
                {
                    raReq.Headers.Add("X-Project-Key", key);
                    raReq.Content = new StringContent($$$"""{"projectId":"{{{proj}}}","tenantId":"t-mv","rows":[{"key":"u-mv-1","attributes":{"tier_tag":"gold"}}]}""", Encoding.UTF8, "application/json");
                    (await http.SendAsync(raReq)).StatusCode.Should().Be(HttpStatusCode.OK);
                }

                string ev = $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{proj}}}","tenantId":"t-mv","sessionId":"smv","userId":"u-mv-1","eventType":"purchase","country":"US","timestamp":"{{{ts0:O}}}","dimensions":{"checkout_flow":"express"},"measures":{"revenue":"123","discount":"7"}}""";
                using (HttpRequestMessage trReq = new(HttpMethod.Post, "/api/v1/telemetry/track"))
                {
                    trReq.Headers.Add("X-Project-Key", key);
                    trReq.Content = new StringContent(ev, Encoding.UTF8, "application/json");
                    (await http.SendAsync(trReq)).StatusCode.Should().Be(HttpStatusCode.Accepted);
                }

                string jwt = NativeAotPublishFixture.IssueJwt(proj, "t-mv");
                string win = $"from={Uri.EscapeDataString(ts0.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(DateTime.UtcNow.AddMinutes(5).ToString("O"))}";

                bool readyData = false;
                for (int i = 0; i < 120; i++)
                {
                    using HttpRequestMessage pqReq = new(HttpMethod.Get, $"/api/v1/analytics/reports/ref_report?{win}&format=parquet");
                    pqReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                    using HttpResponseMessage pqResp = await http.SendAsync(pqReq);
                    if (pqResp.StatusCode == HttpStatusCode.OK)
                    {
                        ParquetCell[][] rows = new ParquetFileReader().ReadAllRows(await pqResp.Content.ReadAsByteArrayAsync());
                        if (rows.Length >= 1)
                        {
                            readyData = true;
                            break;
                        }
                    }
                    await Task.Delay(50);
                }
                readyData.Should().BeTrue();
            }
            finally
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    private async Task<ClickHouseContainer> StartClickHouseAsync(string image, string scopeLabel)
    {
        ClickHouseContainer container = new ClickHouseBuilder(image)
            .WithDatabase("nealytics_core")
            .WithUsername("e2etest")
            .WithPassword("e2etest-only-password")
            .WithLabel("nealytics.scope", scopeLabel)
            .WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig!.Memory = 2_147_483_648;
                parameters.HostConfig.NanoCPUs = 2_000_000_000;
            })
            .Build();
        await container.StartAsync();
        string initSql = await File.ReadAllTextAsync(_fx.ClickHouseInitSqlPath);
        var res = await container.ExecScriptAsync(initSql);
        res.ExitCode.Should().Be(0, res.Stderr);
        return container;
    }

    private static string BuildConnStr(ClickHouseContainer ch) =>
        new ClickHouseConnectionStringBuilder
        {
            Host = ch.Hostname,
            Port = ch.GetMappedPublicPort(9000),
            Database = "nealytics_core",
            User = "e2etest",
            Password = "e2etest-only-password",
            CompressionMethod = ClickHouseCompressionMethod.Zstd,
            ZstdCompressionLevel = 1,
        }.ToString();

    private static Dictionary<string, string> BuildEngineEnv(string chConnStr, string schemaFile, string walDir, bool ioUring, string adminKey) =>
        new()
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["TelemetryEngine__ClickHouseConnectionString"] = chConnStr,
            ["TelemetryEngine__SchemaFile"] = schemaFile,
            ["TelemetryEngine__WriteAheadLogDirectory"] = walDir,
            ["TelemetryEngine__IngestionExecutionPath"] = "custom",
            ["TelemetryEngine__WalIoBackend"] = ioUring ? "io_uring" : "managed",
            ["TelemetryEngine__JwtSymmetricKey"] = NativeAotPublishFixture.JwtSigningKey,
            ["TelemetryEngine__JwtIssuer"] = NativeAotPublishFixture.JwtIssuer,
            ["TelemetryEngine__JwtAudience"] = NativeAotPublishFixture.JwtAudience,
            ["TelemetryEngine__ReadScopeClaim"] = "scope",
            ["TelemetryEngine__AdminReloadKey"] = adminKey,
            ["TelemetryEngine__DatabaseBatchCommitSize"] = "1",
            ["TelemetryEngine__ForceFlushIntervalSeconds"] = "1",
            ["TelemetryEngine__BatchFlushIntervalMs"] = "50",
            ["TelemetryEngine__EnableAnalyticsRollupPlanning"] = "true",
            ["TelemetryEngine__AnalyticsRollupSourceIsAppendOnly"] = "true",
            ["TelemetryEngine__ResourceBracket"] = "small",
        };

    private static async Task WriteSchemaAsync(string path, string projectId, string key, bool extraDim)
    {
        TelemetryEngineOptions cfg = new()
        {
            IngestionKeys = [new() { Key = key, Scope = "server", ProjectId = projectId }],
            ProjectSchemas =
            [
                new()
                {
                    ProjectId = projectId,
                    Dimensions = extraDim ? [new() { Name = "checkout_flow", Type = "LowCardinality" }] : [],
                    Measures = extraDim
                        ? [new() { Name = "revenue", Type = "Float64", Aggregations = "sum" }, new() { Name = "discount", Type = "Float64", Aggregations = "sum" }]
                        : [new() { Name = "revenue", Type = "Float64", Aggregations = "sum" }],
                    ReferenceTables = [new() { Name = "accounts", JoinColumn = "user_id", Attributes = [new() { Name = "tier_tag" }] }],
                    NamedMetrics = extraDim
                        ? [
                            new() { Name = "total_rev", Aggregation = "sum", Measure = "revenue", EventType = "purchase" },
                            new() { Name = "buy_count", Aggregation = "count", EventType = "purchase" },
                            new() { Name = "total_discount", Aggregation = "sum", Measure = "discount", EventType = "purchase" },
                        ]
                        : [
                            new() { Name = "total_rev", Aggregation = "sum", Measure = "revenue", EventType = "purchase" },
                            new() { Name = "buy_count", Aggregation = "count", EventType = "purchase" },
                        ],
                    SavedReports =
                    [
                        new()
                        {
                            Name = "ref_report",
                            Fields = [new() { Name = "rev", Metric = "total_rev" }],
                            GroupBy = ["ref.accounts.tier_tag"],
                            Limit = 20,
                        },
                    ],
                },
            ],
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions> { ["TelemetryEngine"] = cfg }));
    }

    private sealed class PauseableTcpProxy : IAsyncDisposable
    {
        private readonly string _targetHost;
        private readonly ushort _targetPort;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _activeClients = [];
        private readonly object _gate = new();
        private CancellationTokenSource _cts = new();
        private volatile bool _paused;

        public ushort ListenPort { get; private set; }

        public PauseableTcpProxy(string targetHost, ushort targetPort)
        {
            _targetHost = targetHost;
            _targetPort = targetPort;
        }

        public void Start()
        {
            _listener.Start();
            ListenPort = (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public void PauseNewAndSeverActive()
        {
            _paused = true;
            lock (_gate)
            {
                foreach (TcpClient c in _activeClients)
                {
                    try { c.Close(); } catch { }
                }
                _activeClients.Clear();
            }
        }

        public void ResumeTraffic() => _paused = false;

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    if (_paused)
                    {
                        client.Close();
                        continue;
                    }
                    _ = Task.Run(() => RelayAsync(client));
                }
                catch
                {
                    if (_cts.IsCancellationRequested) break;
                }
            }
        }

        private async Task RelayAsync(TcpClient downstream)
        {
            TcpClient upstream = new();
            try
            {
                await upstream.ConnectAsync(_targetHost, _targetPort, _cts.Token);
                lock (_gate)
                {
                    _activeClients.Add(downstream);
                    _activeClients.Add(upstream);
                }
                await Task.WhenAny(
                    downstream.GetStream().CopyToAsync(upstream.GetStream(), _cts.Token),
                    upstream.GetStream().CopyToAsync(downstream.GetStream(), _cts.Token));
            }
            catch
            {
            }
            finally
            {
                try { downstream.Close(); } catch { }
                try { upstream.Close(); } catch { }
            }
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            PauseNewAndSeverActive();
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
