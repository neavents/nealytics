using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.OpenApiAndSdk;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class OpenApiAndSdkIntegrationTests : IAsyncLifetime
{
    private readonly string _projectA = "d10a_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _projectB = "d10b_" + Guid.NewGuid().ToString("N")[..8];

    public Task InitializeAsync() => ClickHouseTestSupport.DeleteProjectsAsync(_projectA, _projectB);
    public Task DisposeAsync() => ClickHouseTestSupport.DeleteProjectsAsync(_projectA, _projectB);

    [Fact]
    public async Task ProjectScopedOpenApiAndCliProcessRoundTripLiveClickHouseIngestionAndQueries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nealytics-d10-int-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string walDir = Path.Combine(tempDir, "wal");
        string schemaFile = Path.Combine(tempDir, "schema.json");
        Directory.CreateDirectory(walDir);

        Dictionary<string, TelemetryEngineOptions> cfg = new()
        {
            ["TelemetryEngine"] = new()
            {
                IngestionKeys =
                [
                    new() { Key = "d10-key-a", Scope = "server", ProjectId = _projectA },
                    new() { Key = "d10-key-b", Scope = "server", ProjectId = _projectB },
                ],
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = _projectA,
                        Dimensions = [new() { Name = "region", Type = "LowCardinality" }],
                        Measures = [new() { Name = "amount", Type = "Float64", Aggregations = "sum", ServerOnly = false }],
                        NamedMetrics = [new() { Name = "total_amount", Aggregation = "sum", Measure = "amount" }],
                        SavedReports =
                        [
                            new()
                            {
                                Name = "region_summary",
                                Fields = [new() { Name = "sum_amount", Metric = "total_amount" }],
                                GroupBy = ["region"],
                                Parameters = [new() { Name = "region_filter", Column = "region", Type = "string", Comparison = "eq", Required = true }],
                            },
                        ],
                    },
                    new()
                    {
                        ProjectId = _projectB,
                        NamedMetrics = [new() { Name = "beta_only_metric", Aggregation = "count" }],
                    },
                ],
            },
        };
        await File.WriteAllTextAsync(schemaFile, JsonSerializer.Serialize(cfg));

        string engineDll = typeof(OpenApiEndpoint).Assembly.Location;
        try
        {
            // 1. Out-of-process CLI invocation of --export-openapi and --generate-sdk across cs/ts/browser-js.
            string outOpenApi = Path.Combine(tempDir, "openapi-a.json");
            string outCSharp = Path.Combine(tempDir, "SdkClient.cs");
            string outTs = Path.Combine(tempDir, "client.ts");
            string outBrowserJs = Path.Combine(tempDir, "tracker.mjs");

            Assert.Equal(0, await RunCliProcessAsync(
                engineDll, walDir, schemaFile, ["--export-openapi", "--project", _projectA, "--output", outOpenApi]));
            Assert.Equal(0, await RunCliProcessAsync(
                engineDll, walDir, schemaFile, ["--generate-sdk", "--lang", "csharp", "--project", _projectA, "--output", outCSharp]));
            Assert.Equal(0, await RunCliProcessAsync(
                engineDll, walDir, schemaFile, ["--generate-sdk", "--lang", "ts", "--project", _projectA, "--output", outTs]));
            Assert.Equal(0, await RunCliProcessAsync(
                engineDll, walDir, schemaFile, ["--generate-sdk", "--lang", "browser-js", "--project", _projectA, "--output", outBrowserJs]));

            Assert.Contains("region_summary", await File.ReadAllTextAsync(outOpenApi), StringComparison.Ordinal);
            Assert.DoesNotContain("beta_only_metric", await File.ReadAllTextAsync(outOpenApi), StringComparison.Ordinal);
            Assert.Contains("GetReportRegionSummaryAsync", await File.ReadAllTextAsync(outCSharp), StringComparison.Ordinal);

            // 2. Live server with real ClickHouse 25.3 verifies GET /api/v1/openapi.json + live ingestion & queries matching OpenAPI paths!
            await using Factory factory = new(schemaFile, walDir);
            using HttpClient client = factory.CreateClient();

            using (HttpRequestMessage specReq = new(HttpMethod.Get, "/api/v1/openapi.json"))
            {
                specReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt(_projectA, "t1", "schema"));
                using HttpResponseMessage specResp = await client.SendAsync(specReq);
                Assert.Equal(HttpStatusCode.OK, specResp.StatusCode);
                Assert.Equal("no-store", specResp.Headers.CacheControl?.ToString());
                string specJson = await specResp.Content.ReadAsStringAsync();
                Assert.Contains("total_amount", specJson, StringComparison.Ordinal);
                Assert.DoesNotContain("beta_only_metric", specJson, StringComparison.Ordinal);
            }

            // Ingest two events using documented Track payload structure into ClickHouse 25.3.
            DateTime now = DateTime.UtcNow.AddMinutes(-1);
            foreach ((string region, string amount) in new[] { ("eu", "25.5"), ("us", "10.0") })
            {
                using HttpRequestMessage trackReq = new(HttpMethod.Post, "/api/v1/telemetry/track");
                trackReq.Headers.Add("X-Project-Key", "d10-key-a");
                trackReq.Content = new StringContent($$$"""
                    {"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{_projectA}}}","tenantId":"t1","sessionId":"s1","eventType":"purchase","timestamp":"{{{now:O}}}","dimensions":{"region":"{{{region}}}"},"measures":{"amount":"{{{amount}}}"}}
                    """, Encoding.UTF8, "application/json");
                using HttpResponseMessage trackResp = await client.SendAsync(trackReq);
                Assert.Equal(HttpStatusCode.Accepted, trackResp.StatusCode);
            }

            for (int w = 0; w < 40; w++)
            {
                if (await ClickHouseTestSupport.CountAsync(_projectA) >= 2) break;
                await Task.Delay(150);
            }
            Assert.Equal(2, await ClickHouseTestSupport.CountAsync(_projectA));

            DateTime from = DateTime.UtcNow.AddMinutes(-10);
            DateTime to = DateTime.UtcNow.AddMinutes(5);
            using (HttpRequestMessage metricReq = new(HttpMethod.Get, $"/api/v1/analytics/metrics/total_amount?from={from:O}&to={to:O}"))
            {
                metricReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt(_projectA, "t1", "metrics reports breakdown"));
                using HttpResponseMessage metricResp = await client.SendAsync(metricReq);
                Assert.Equal(HttpStatusCode.OK, metricResp.StatusCode);
                string body = await metricResp.Content.ReadAsStringAsync();
                Assert.Contains("35.5", body, StringComparison.Ordinal);
            }

            using (HttpRequestMessage repReq = new(HttpMethod.Get, $"/api/v1/analytics/reports/region_summary?param.region_filter=eu&from={from:O}&to={to:O}"))
            {
                repReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt(_projectA, "t1", "metrics reports breakdown"));
                using HttpResponseMessage repResp = await client.SendAsync(repReq);
                Assert.Equal(HttpStatusCode.OK, repResp.StatusCode);
                string body = await repResp.Content.ReadAsStringAsync();
                Assert.Contains("25.5", body, StringComparison.Ordinal);
                Assert.DoesNotContain("\"us\"", body, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static async Task<int> RunCliProcessAsync(string engineDll, string walDir, string schemaFile, string[] cliArgs)
    {
        string testAsmDir = Path.GetDirectoryName(typeof(OpenApiAndSdkIntegrationTests).Assembly.Location)!;
        string runtimeCfg = Path.Combine(testAsmDir, "Nealytics.Engine.Tests.Integration.runtimeconfig.json");
        string depsFile = Path.Combine(testAsmDir, "Nealytics.Engine.Tests.Integration.deps.json");
        ProcessStartInfo psi = new("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add("--runtimeconfig");
        psi.ArgumentList.Add(runtimeCfg);
        psi.ArgumentList.Add("--depsfile");
        psi.ArgumentList.Add(depsFile);
        psi.ArgumentList.Add(engineDll);
        foreach (string a in cliArgs) psi.ArgumentList.Add(a);
        psi.Environment["TelemetryEngine__WriteAheadLogDirectory"] = walDir;
        psi.Environment["TelemetryEngine__SchemaFile"] = schemaFile;
        psi.Environment["TelemetryEngine__JwtSymmetricKey"] = "this-is-a-test-jwt-key-at-least-32-bytes-long!!";
        using Process proc = Process.Start(psi)!;
        string errText = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, $"CLI exited {proc.ExitCode}: {errText}");
        return proc.ExitCode;
    }

    private static string IssueJwt(string projectId, string tenantId, string scope)
    {
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!"));
        JwtSecurityToken token = new(
            claims: [new Claim("project_id", projectId), new Claim("tenant_id", tenantId), new Claim("scope", scope)],
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class Factory : TestWebApplicationFactory
    {
        private readonly string _schemaFile;
        private readonly string _walDir;
        private readonly string? _prevSchema;
        private readonly string? _prevWal;

        public Factory(string schemaFile, string walDir)
        {
            _schemaFile = schemaFile;
            _walDir = walDir;
            _prevSchema = Environment.GetEnvironmentVariable("TelemetryEngine__SchemaFile");
            _prevWal = Environment.GetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory");
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _schemaFile);
            Environment.SetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory", _walDir);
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
        }
    }
}
