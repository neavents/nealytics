using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.OpenApiAndSdk;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Unit;

public sealed class OpenApiAndSdkParanoidTests
{
    private const string HostileSecretJwt = "jwt-top-secret-must-never-leak-32chars!";
    private const string HostileAdminReload = "admin-reload-secret-key-must-never-leak";
    private const string HostileConnString = "Host=secret-db.internal;Port=9000;Password=super-secret-pg-pw;";

    private static string BuildTwoProjectConfigJson(string walDir, bool hostileIdentifiers = false)
    {
        string repName = hostileIdentifiers ? "class" : "daily_summary";
        string param1 = hostileIdentifiers ? "namespace" : "tier";
        string param2 = hostileIdentifiers ? "return" : "min_clicks";
        string dim1 = hostileIdentifiers ? "default" : "region";
        string meas1 = hostileIdentifiers ? "event" : "clicks";

        Dictionary<string, TelemetryEngineOptions> root = new()
        {
            ["TelemetryEngine"] = new()
            {
                WriteAheadLogDirectory = walDir,
                ClickHouseConnectionString = HostileConnString,
                JwtSymmetricKey = HostileSecretJwt,
                AdminReloadKey = HostileAdminReload,
                MaxInsertRetries = 1,
                RetryBackoffCeilingMs = 50,
                IngestionKeys =
                [
                    new() { Key = "secret-srv-key-alpha", Scope = "server", ProjectId = "proj-a" },
                    new() { Key = "public-pub-key-alpha", Scope = "public", ProjectId = "proj-a" },
                    new() { Key = "secret-srv-key-beta", Scope = "server", ProjectId = "proj-b" },
                ],
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = "proj-a",
                        Dimensions =
                        [
                            new() { Name = dim1, Type = "LowCardinality" },
                            new() { Name = "latency_ms", Type = "UInt64" },
                            new() { Name = "score_delta", Type = "Int64" },
                            new() { Name = "created_date", Type = "DateTime" },
                        ],
                        Measures =
                        [
                            new() { Name = meas1, Type = "UInt32", Aggregations = "sum,p95", Minimum = 0, Maximum = 10000, ServerOnly = false },
                            new() { Name = "cost_cents", Type = "Float64", Aggregations = "sum", Minimum = 0, ServerOnly = true },
                        ],
                        TenantAttributes = [new() { Name = "plan" }],
                        ReferenceTables =
                        [
                            new() { Name = "accounts", JoinColumn = "user_id", Attributes = [new() { Name = "tier" }] },
                        ],
                        NamedMetrics =
                        [
                            new() { Name = "total_clicks", Aggregation = "sum", Measure = meas1 },
                        ],
                        EventSegments =
                        [
                            new() { Name = "engaged", Filters = ["event_type:click"] },
                        ],
                        ActorCohorts =
                        [
                            new()
                            {
                                Name = "active_7d",
                                Include = [new() { EventType = "click", WindowDays = 7, Aggregation = "count", Threshold = 1 }],
                            },
                        ],
                        SavedReports =
                        [
                            new()
                            {
                                Name = repName,
                                Fields = [new() { Name = "clicks", Metric = "total_clicks" }],
                                GroupBy = [dim1, "ref.accounts.tier"],
                                Parameters =
                                [
                                    new() { Name = param1, Column = dim1, Type = "string", Comparison = "eq", Required = true },
                                    new() { Name = param2, Column = meas1, Type = "number", Comparison = "gte", Default = "1" },
                                ],
                            },
                        ],
                    },
                    new()
                    {
                        ProjectId = "proj-b",
                        Dimensions = [new() { Name = "secret_beta_dim", Type = "String" }],
                        Measures = [new() { Name = "beta_rev", Type = "Decimal", Aggregations = "sum" }],
                        NamedMetrics = [new() { Name = "secret_beta_metric", Aggregation = "sum", Measure = "beta_rev" }],
                        SavedReports =
                        [
                            new()
                            {
                                Name = "secret_beta_report",
                                Fields = [new() { Name = "r", Metric = "secret_beta_metric" }],
                            },
                        ],
                    },
                ],
            },
        };
        return JsonSerializer.Serialize(root);
    }

    [Fact]
    public void CliRunnerEnforcesFlagValidationBoundsProjectIsolationSecretExclusionAndAtomicWrite()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-d10-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string cfgPath = Path.Combine(dir, "appsettings.json");
            File.WriteAllText(cfgPath, BuildTwoProjectConfigJson(dir));

            // Normal server startup args bypass CLI runner.
            StringWriter stdout = new();
            StringWriter stderr = new();
            Assert.False(OpenApiAndSdkCliRunner.TryRun(["--urls", "http://127.0.0.1:5000"], dir, null, stdout, stderr, out int normalExit));
            Assert.Equal(0, normalExit);

            // Mutually exclusive, missing, or invalid flags exit 1 with structured JSON error.
            string[][] badFlagSets =
            [
                ["--export-openapi", "--generate-sdk", "--lang", "ts"],
                ["--generate-sdk"],
                ["--generate-sdk", "--lang"],
                ["--generate-sdk", "--lang", "ruby", "--project", "proj-a"],
                ["--export-openapi", "--lang", "ts", "--project", "proj-a"],
                ["--export-openapi", "--project"],
                ["--export-openapi", "--output"],
                ["--export-openapi"],
                ["--export-openapi", "--project", "unknown_proj"],
                ["--export-openapi", "--project", "proj-a", "--output", dir],
                ["--export-openapi", "--project", "proj-a", "TelemetryEngine:RateLimitPermitCount=0"],
            ];
            foreach (string[] badArgs in badFlagSets)
            {
                StringWriter errOut = new();
                StringWriter stdOut = new();
                Assert.True(OpenApiAndSdkCliRunner.TryRun(badArgs, dir, null, stdOut, errOut, out int badCode));
                Assert.Equal(1, badCode);
                DeveloperCliErrorResponse err = JsonSerializer.Deserialize(
                    errOut.ToString().Trim(), TelemetryAotContext.Default.DeveloperCliErrorResponse)!;
                Assert.False(err.Success);
                Assert.False(string.IsNullOrWhiteSpace(err.Error));
            }

            // Export OpenAPI scoped strictly to proj-a into output file.
            string outOpenApi = Path.Combine(dir, "nested", "openapi-a.json");
            StringWriter expOut = new();
            StringWriter expErr = new();
            Assert.True(OpenApiAndSdkCliRunner.TryRun(
                ["--export-openapi", "--project", "proj-a", "--output", outOpenApi], dir, null, expOut, expErr, out int expCode));
            Assert.True(expCode == 0, expErr.ToString());
            Assert.Equal(string.Empty, expErr.ToString());
            string openApiJson = File.ReadAllText(outOpenApi);

            using JsonDocument doc = JsonDocument.Parse(openApiJson);
            Assert.Equal("3.1.0", doc.RootElement.GetProperty("openapi").GetString());
            Assert.Equal("proj-a", doc.RootElement.GetProperty("info").GetProperty("x-nealytics-project").GetString());
            JsonElement measuresProps = doc.RootElement
                .GetProperty("components").GetProperty("schemas").GetProperty("ProjectMeasures").GetProperty("properties");
            Assert.True(measuresProps.GetProperty("cost_cents").GetProperty("x-server-only").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("paths").TryGetProperty("/api/v1/analytics/reports/daily_summary", out _));
            Assert.True(doc.RootElement.GetProperty("paths").TryGetProperty("/api/v1/telemetry/references/accounts", out _));

            // Strict cross-project and secret isolation checks.
            foreach (string forbidden in new[]
            {
                "secret_beta_dim", "secret_beta_metric", "secret_beta_report",
                HostileSecretJwt, HostileAdminReload, "super-secret-pg-pw",
                "secret-srv-key-alpha", "public-pub-key-alpha", "secret-srv-key-beta"
            })
            {
                Assert.DoesNotContain(forbidden, openApiJson, StringComparison.Ordinal);
            }

            // Single-project and default-project implicit selection work without --project.
            string singleDir = Path.Combine(dir, "single");
            Directory.CreateDirectory(singleDir);
            File.WriteAllText(Path.Combine(singleDir, "appsettings.json"), """
                { "TelemetryEngine": { "ProjectSchemas": [ { "ProjectId": "solo" } ] } }
                """);
            StringWriter soloOut = new();
            Assert.True(OpenApiAndSdkCliRunner.TryRun(["--export-openapi"], singleDir, null, soloOut, new StringWriter(), out int soloCode));
            Assert.Equal(0, soloCode);
            Assert.Contains("solo", soloOut.ToString(), StringComparison.Ordinal);

            string defaultDir = Path.Combine(dir, "default");
            Directory.CreateDirectory(defaultDir);
            File.WriteAllText(Path.Combine(defaultDir, "appsettings.json"), """
                { "TelemetryEngine": {} }
                """);
            StringWriter defOut = new();
            Assert.True(OpenApiAndSdkCliRunner.TryRun(["--export-openapi", "--project", "default"], defaultDir, null, defOut, new StringWriter(), out int defCode));
            Assert.Equal(0, defCode);
            Assert.Contains("default", defOut.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task GeneratedCSharpTypeScriptAndBrowserSdksEscapeKeywordsExcludeServerOnlyExecuteEndToEndAndCheckSyntax()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-d10-sdk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "appsettings.json"), BuildTwoProjectConfigJson(dir, hostileIdentifiers: true));

            StringWriter csOut = new();
            StringWriter csErr = new();
            Assert.True(OpenApiAndSdkCliRunner.TryRun(
                ["--generate-sdk", "--lang", "csharp", "--project", "proj-a"], dir, null, csOut, csErr, out int csCode));
            Assert.True(csCode == 0, csErr.ToString());
            string csharpSource = csOut.ToString();
            Assert.DoesNotContain("secret_beta", csharpSource, StringComparison.Ordinal);
            Assert.Contains("DimDefault", csharpSource, StringComparison.Ordinal);
            Assert.Contains("ClassReportParameters", csharpSource, StringComparison.Ordinal);

            // Compile generated C# SDK with Roslyn at WarningLevel 4 with zero warnings or errors!
            byte[] compiledAssemblyBytes = CompileWithRoslynZeroDiagnostics(csharpSource);
            AssemblyLoadContext alc = new("D10GeneratedSdkTestContext", isCollectible: true);
            try
            {
                using MemoryStream asmStream = new(compiledAssemblyBytes);
                Assembly sdkAsm = alc.LoadFromStream(asmStream);
                Type clientType = sdkAsm.GetType("Nealytics.GeneratedSdk.NealyticsSdkClient")!;
                Type recordType = sdkAsm.GetType("Nealytics.GeneratedSdk.TrackEventRecord")!;

                // Exercise generated NealyticsSdkClient end-to-end against loopback NoDatabaseWebFactory!
                await using OpenApiWebFactory factory = new();
                using HttpClient engineClient = factory.CreateClient();
                string readToken = IssueJwt("proj-a", "tenant-1", "schema metrics reports breakdown timeseries funnel");
                object sdkClient = Activator.CreateInstance(clientType, engineClient, "srv-a", readToken)!;

                object trackRecord = Activator.CreateInstance(recordType)!;
                recordType.GetProperty("ProjectId")!.SetValue(trackRecord, "proj-a");
                recordType.GetProperty("TenantId")!.SetValue(trackRecord, "tenant-1");
                recordType.GetProperty("SessionId")!.SetValue(trackRecord, "sess-1");
                recordType.GetProperty("EventType")!.SetValue(trackRecord, "click");
                recordType.GetProperty("DimDefault")!.SetValue(trackRecord, "eu-west");
                recordType.GetProperty("MeasureEvent")!.SetValue(trackRecord, 42.0);
                Task trackTask = (Task)clientType.GetMethod("TrackAsync")!.Invoke(sdkClient, [trackRecord, CancellationToken.None])!;
                await trackTask;
            }
            finally
            {
                alc.Unload();
            }

            // Generate TS and Browser-JS SDKs: check keyword escaping, ServerOnly omission in browser-js, zero var, and Node --check!
            StringWriter tsOut = new();
            Assert.True(OpenApiAndSdkCliRunner.TryRun(
                ["--generate-sdk", "--lang", "ts", "--project", "proj-a"], dir, null, tsOut, new StringWriter(), out int tsCode));
            Assert.Equal(0, tsCode);
            string tsSource = tsOut.ToString();
            Assert.Contains("export class NealyticsClient", tsSource, StringComparison.Ordinal);
            Assert.Contains("ClassReportParams", tsSource, StringComparison.Ordinal);
            Assert.Contains("returnValue", tsSource, StringComparison.Ordinal);
            Assert.DoesNotContain(" var ", tsSource, StringComparison.Ordinal);
            Assert.DoesNotContain("secret_beta", tsSource, StringComparison.Ordinal);

            StringWriter jsOut = new();
            Assert.True(OpenApiAndSdkCliRunner.TryRun(
                ["--generate-sdk", "--lang", "browser-js", "--project", "proj-a"], dir, null, jsOut, new StringWriter(), out int jsCode));
            Assert.Equal(0, jsCode);
            string jsSource = jsOut.ToString();
            Assert.DoesNotContain("cost_cents", jsSource, StringComparison.Ordinal);
            Assert.Contains("NEALYTICS_PUBLIC_MEASURES = [\"event\"]", jsSource, StringComparison.Ordinal);
            Assert.DoesNotContain(" var ", jsSource, StringComparison.Ordinal);

            string mjsPath = Path.Combine(dir, "tracker.mjs");
            File.WriteAllText(mjsPath, jsSource);
            ProcessStartInfo nodePsi = new("node", ["--check", mjsPath])
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            using Process nodeProc = Process.Start(nodePsi)!;
            await nodeProc.WaitForExitAsync();
            Assert.True(nodeProc.ExitCode == 0, await nodeProc.StandardError.ReadToEndAsync());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task OpenApiHttpEndpointEnforcesJwtScopeTenantAndProjectIsolation()
    {
        await using OpenApiWebFactory factory = new();
        using HttpClient client = factory.CreateClient();

        // 1. Unauthenticated / write-key-only refused with 401.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/openapi.json")).StatusCode);
        using (HttpRequestMessage keyOnly = new(HttpMethod.Get, "/api/v1/openapi.json"))
        {
            keyOnly.Headers.Add("X-Project-Key", "srv-a");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(keyOnly)).StatusCode);
        }

        // 2. Missing schema scope, missing tenant, or unknown project -> 403.
        using (HttpRequestMessage wrongScope = new(HttpMethod.Get, "/api/v1/openapi.json"))
        {
            wrongScope.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("proj-a", "t1", "metrics"));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(wrongScope)).StatusCode);
        }
        using (HttpRequestMessage noTenant = new(HttpMethod.Get, "/api/v1/openapi.json"))
        {
            noTenant.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("proj-a", null, "schema"));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(noTenant)).StatusCode);
        }
        using (HttpRequestMessage unknownProj = new(HttpMethod.Get, "/api/v1/openapi.json"))
        {
            unknownProj.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("proj-unknown", "t1", "schema"));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(unknownProj)).StatusCode);
        }

        // 3. Oversized tenant narrowing on tenant_set -> 400.
        using (HttpRequestMessage badTenant = new(HttpMethod.Get, "/api/v1/openapi.json?tenant=" + new string('x', 300)))
        {
            badTenant.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("proj-a", null, "schema", "plan:pro"));
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badTenant)).StatusCode);
        }

        // 4. Valid proj-a token receives proj-a spec with Cache-Control: no-store and zero proj-b leaks.
        using (HttpRequestMessage okA = new(HttpMethod.Get, "/api/v1/openapi.json"))
        {
            okA.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("proj-a", "t1", "schema"));
            using HttpResponseMessage respA = await client.SendAsync(okA);
            Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
            Assert.Equal("no-store", respA.Headers.CacheControl?.ToString());
            string bodyA = await respA.Content.ReadAsStringAsync();
            Assert.Contains("alpha_metric", bodyA, StringComparison.Ordinal);
            Assert.DoesNotContain("beta_metric", bodyA, StringComparison.Ordinal);
        }

        // 5. Valid proj-b token receives proj-b spec with zero proj-a leaks.
        using (HttpRequestMessage okB = new(HttpMethod.Get, "/api/v1/openapi.json"))
        {
            okB.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("proj-b", "t2", "schema"));
            using HttpResponseMessage respB = await client.SendAsync(okB);
            Assert.Equal(HttpStatusCode.OK, respB.StatusCode);
            string bodyB = await respB.Content.ReadAsStringAsync();
            Assert.Contains("beta_metric", bodyB, StringComparison.Ordinal);
            Assert.DoesNotContain("alpha_metric", bodyB, StringComparison.Ordinal);
        }
    }

    private static byte[] CompileWithRoslynZeroDiagnostics(string csharpSource)
    {
        string tpa = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        List<MetadataReference> refs = tpa
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToList();
        SyntaxTree tree = CSharpSyntaxTree.ParseText(csharpSource, new CSharpParseOptions(LanguageVersion.Preview));
        CSharpCompilation compilation = CSharpCompilation.Create(
            "NealyticsGeneratedSdkUnitTest",
            [tree],
            refs,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                warningLevel: 4,
                nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: ReportDiagnostic.Error));
        using MemoryStream pe = new();
        EmitResult result = compilation.Emit(pe);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.ToString())));
        return pe.ToArray();
    }

    private static string IssueJwt(string projectId, string? tenantId, string scope, string? tenantSet = null)
    {
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes(NoDatabaseWebFactory.JwtKey));
        List<Claim> claims =
        [
            new("project_id", projectId),
            new("scope", scope),
        ];
        if (!string.IsNullOrEmpty(tenantId)) claims.Add(new("tenant_id", tenantId));
        if (!string.IsNullOrEmpty(tenantSet)) claims.Add(new("tenant_set", tenantSet));
        JwtSecurityToken token = new(
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class OpenApiWebFactory : NoDatabaseWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:ReadScopeClaim", "scope");
            builder.UseSetting("TelemetryEngine:MaxInsertRetries", "1");
            builder.UseSetting("TelemetryEngine:RetryBackoffCeilingMs", "50");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Key", "srv-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:Dimensions:0:Name", "default");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:Dimensions:0:Type", "LowCardinality");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:Measures:0:Name", "event");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:Measures:0:Type", "UInt32");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:Measures:0:Aggregations", "sum");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:TenantAttributes:0:Name", "plan");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:NamedMetrics:0:Name", "alpha_metric");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:NamedMetrics:0:Aggregation", "count");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:1:ProjectId", "proj-b");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:1:NamedMetrics:0:Name", "beta_metric");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:1:NamedMetrics:0:Aggregation", "count");
        }
    }
}
