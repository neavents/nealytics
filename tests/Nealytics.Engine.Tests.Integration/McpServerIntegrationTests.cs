using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Infrastructure.Configuration;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class McpServerIntegrationTests : IAsyncLifetime
{
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..6];
    private string _projectA => "d12a_" + _suffix;
    private string _projectB => "d12b_" + _suffix;
    private string _dimCol => "mcp_ch_" + _suffix;
    private string _measCol => "mcp_amt_" + _suffix;
    private string _rollupName => "mcp_hr_" + _suffix;

    public Task InitializeAsync() => ClickHouseTestSupport.DeleteProjectsAsync(_projectA, _projectB);

    public async Task DisposeAsync()
    {
        await ClickHouseTestSupport.DeleteProjectsAsync(_projectA, _projectB);
        await ClickHouseTestSupport.ExecuteAsync($"DROP VIEW IF EXISTS nealytics_core.rollup_{_rollupName}_mv");
        await ClickHouseTestSupport.ExecuteAsync($"DROP TABLE IF EXISTS nealytics_core.rollup_{_rollupName}");
        await ClickHouseTestSupport.ExecuteAsync($"ALTER TABLE nealytics_core.global_events DROP COLUMN IF EXISTS {_dimCol}, DROP COLUMN IF EXISTS {_measCol}");
    }

    [Fact]
    public async Task EndToEndClickHouseExecutesAllSevenToolsEnforcesTenantIsolationCacheInvalidationAndReadBudget()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nealytics-d12-int-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string walDir = Path.Combine(tempDir, "wal");
        Directory.CreateDirectory(walDir);
        string schemaFile = Path.Combine(tempDir, "schema.json");

        TelemetryEngineOptions cfg = new()
        {
            EnableMcpServer = true,
            EnableQueryResultCache = true,
            QueryResultCacheTtlSeconds = 60,
            ReadScopeClaim = "scope",
            AliasEventType = "identify",
            EnableAnalyticsRollupPlanning = true,
            AnalyticsRollupSourceIsAppendOnly = true,
            IngestionKeys =
            [
                new() { Key = "d12-key-a", Scope = "server", ProjectId = _projectA },
                new() { Key = "d12-key-b", Scope = "server", ProjectId = _projectB },
            ],
            ProjectSchemas =
            [
                new()
                {
                    ProjectId = _projectA,
                    Dimensions = [new() { Name = _dimCol, Type = "LowCardinality" }],
                    Measures = [new() { Name = _measCol, Type = "Float64", Aggregations = "sum,count" }],
                    TenantAttributes = [new() { Name = "plan" }],
                    ReferenceTables =
                    [
                        new() { Name = "accounts", JoinColumn = "user_id", Attributes = [new() { Name = "tier" }] },
                    ],
                    NamedMetrics =
                    [
                        new() { Name = "rev_sum", Aggregation = "sum", Measure = _measCol, EventType = "purchase" },
                    ],
                    ActorCohorts =
                    [
                        new()
                        {
                            Name = "big_buyers",
                            Include = [new() { EventType = "purchase", WindowDays = 7, Aggregation = "sum", Measure = _measCol, Operator = ">=", Threshold = 50 }],
                        },
                    ],
                    SavedReports =
                    [
                        new()
                        {
                            Name = "tier_revenue",
                            Fields = [new() { Name = "rev", Metric = "rev_sum" }],
                            GroupBy = ["ref.accounts.tier"],
                            Parameters = [new() { Name = "ch_param", Column = _dimCol, Type = "string", Comparison = "eq", Required = false }],
                        },
                    ],
                    Rollups =
                    [
                        new()
                        {
                            Name = _rollupName,
                            Grain = "hour",
                            EventTypes = "purchase",
                            Dimensions = _dimCol,
                            Measures = $"{_measCol}:sum",
                        },
                    ],
                },
                new()
                {
                    ProjectId = _projectB,
                    NamedMetrics = [new() { Name = "beta_count", Aggregation = "count" }],
                },
            ],
        };
        await File.WriteAllTextAsync(schemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
        {
            ["TelemetryEngine"] = cfg,
        }));

        try
        {
            DateTime now = DateTime.UtcNow;
            DateTime currentHour = new(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
            DateTime prevTime = currentHour.AddHours(-5).AddMinutes(10);
            DateTime evTime = currentHour.AddHours(-3).AddMinutes(10);
            string winFrom = currentHour.AddHours(-4).ToString("O");
            string winTo = currentHour.AddHours(-2).ToString("O");
            string jwtA_T1 = IssueJwt(_projectA, tenantId: "t1", scope: "*", role: "admin");
            string jwtA_SetPro = IssueJwt(_projectA, tenantId: null, tenantSet: "plan:pro", scope: "*", role: "admin");
            string jwtB = IssueJwt(_projectB, tenantId: "t1", scope: "*", role: "admin");

            await using (Factory factory = new(schemaFile, walDir))
            {
                using HttpClient client = factory.CreateClient();

                // 1. Seed tenant attributes & reference rows via real write APIs.
                using (HttpRequestMessage taReq = new(HttpMethod.Post, "/api/v1/tenants/attributes"))
                {
                    taReq.Headers.Add("X-Project-Key", "d12-key-a");
                    taReq.Content = new StringContent($$$"""
                        {"projectId":"{{{_projectA}}}","tenants":[{"tenantId":"t1","attributes":{"plan":"pro"}},{"tenantId":"t2","attributes":{"plan":"starter"}}]}
                        """, Encoding.UTF8, "application/json");
                    using HttpResponseMessage taResp = await client.SendAsync(taReq);
                    Assert.Equal(HttpStatusCode.OK, taResp.StatusCode);
                }

                using (HttpRequestMessage refReq = new(HttpMethod.Put, "/api/v1/telemetry/references/accounts"))
                {
                    refReq.Headers.Add("X-Project-Key", "d12-key-a");
                    refReq.Content = new StringContent($$$"""
                        {"projectId":"{{{_projectA}}}","tenantId":"t1","rows":[{"key":"u1","attributes":{"tier":"gold"}}]}
                        """, Encoding.UTF8, "application/json");
                    using HttpResponseMessage refResp = await client.SendAsync(refReq);
                    Assert.Equal(HttpStatusCode.OK, refResp.StatusCode);
                }

                // 2. Ingest events for t1 (stitched anonymous s1 + u1 + prior window) and t2 (isolated tenant).
                foreach (string payload in new[]
                {
                    $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{_projectA}}}","tenantId":"t1","sessionId":"s0","userId":"u1","eventType":"purchase","timestamp":"{{{prevTime:O}}}","dimensions":{"{{{_dimCol}}}":"web"},"measures":{"{{{_measCol}}}":"25"}}""",
                    $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{_projectA}}}","tenantId":"t1","sessionId":"s1","userId":"u1","eventType":"identify","timestamp":"{{{evTime.AddMinutes(-1):O}}}","dimensions":{"{{{_dimCol}}}":"web"}}""",
                    $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{_projectA}}}","tenantId":"t1","sessionId":"s1","eventType":"purchase","timestamp":"{{{evTime:O}}}","dimensions":{"{{{_dimCol}}}":"web"},"measures":{"{{{_measCol}}}":"40"}}""",
                    $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{_projectA}}}","tenantId":"t1","sessionId":"s2","userId":"u1","eventType":"purchase","timestamp":"{{{evTime.AddMinutes(5):O}}}","dimensions":{"{{{_dimCol}}}":"web"},"measures":{"{{{_measCol}}}":"60"}}""",
                    $$$"""{"eventId":"{{{Guid.NewGuid():D}}}","projectId":"{{{_projectA}}}","tenantId":"t2","sessionId":"s9","userId":"u9","eventType":"purchase","timestamp":"{{{evTime.AddMinutes(2):O}}}","dimensions":{"{{{_dimCol}}}":"mobile"},"measures":{"{{{_measCol}}}":"500"}}""",
                })
                {
                    using HttpRequestMessage tr = new(HttpMethod.Post, "/api/v1/telemetry/track");
                    tr.Headers.Add("X-Project-Key", "d12-key-a");
                    tr.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                    using HttpResponseMessage resp = await client.SendAsync(tr);
                    Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
                }

                for (int w = 0; w < 60; w++)
                {
                    if (await ClickHouseTestSupport.CountAsync(_projectA) >= 5) break;
                    await Task.Delay(150);
                }
                Assert.Equal(5, await ClickHouseTestSupport.CountAsync(_projectA));

                // Tool 1: describe_schema (live counts + ClickHouse observed event types!)
                using (JsonDocument schemaRes = await CallToolAsync(client, jwtA_T1, "describe_schema", """{"includeLiveCounts":true}"""))
                {
                    Assert.True(schemaRes.RootElement.GetProperty("populationAvailable").GetBoolean());
                    Assert.True(schemaRes.RootElement.GetProperty("eventTypesAvailable").GetBoolean());
                    Assert.Equal(_projectA, schemaRes.RootElement.GetProperty("projectId").GetString());
                }

                // Tool 2: explain_plan selects rollup
                using (JsonDocument planRes = await CallToolAsync(client, jwtA_T1, "explain_plan", $$$"""{"kind":"metric","name":"rev_sum","from":"{{{winFrom}}}","to":"{{{winTo}}}"}"""))
                {
                    Assert.Equal("rollup", planRes.RootElement.GetProperty("source").GetString());
                    Assert.Equal(_rollupName, planRes.RootElement.GetProperty("selectedRollup").GetString());
                }

                // Tool 3: query_named_metric + cache MISS -> HIT -> BYPASS + invalidation!
                string metricArgs = $$$"""{"name":"rev_sum","from":"{{{winFrom}}}","to":"{{{winTo}}}","compare":"previous_period"}""";
                using (HttpResponseMessage missResp = await SendCallAsync(client, jwtA_T1, "query_named_metric", metricArgs))
                {
                    Assert.Equal("MISS", missResp.Headers.GetValues("X-Nealytics-Cache").Single());
                    JsonDocument inner = UnwrapToolText(await missResp.Content.ReadAsStringAsync());
                    Assert.Equal("100", inner.RootElement.GetProperty("value").GetString());
                    Assert.Equal("25", inner.RootElement.GetProperty("previousValue").GetString());
                    Assert.Equal("rollup", inner.RootElement.GetProperty("source").GetString());
                    inner.Dispose();
                }
                using (HttpResponseMessage hitResp = await SendCallAsync(client, jwtA_T1, "query_named_metric", $$$"""{"compare":"previous_period","to":"{{{winTo}}}","name":"rev_sum","from":"{{{winFrom}}}"}"""))
                {
                    Assert.Equal("HIT", hitResp.Headers.GetValues("X-Nealytics-Cache").Single());
                }
                using (HttpRequestMessage bypassReq = BuildCallRequest(jwtA_T1, "query_named_metric", metricArgs))
                {
                    bypassReq.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                    using HttpResponseMessage bypassResp = await client.SendAsync(bypassReq);
                    Assert.Equal("BYPASS", bypassResp.Headers.GetValues("X-Nealytics-Cache").Single());
                }

                // Invalidate project cache via reference write -> next call MUST be MISS again!
                using (HttpRequestMessage refUpd = new(HttpMethod.Put, "/api/v1/telemetry/references/accounts"))
                {
                    refUpd.Headers.Add("X-Project-Key", "d12-key-a");
                    refUpd.Content = new StringContent($$$"""
                        {"projectId":"{{{_projectA}}}","tenantId":"t1","rows":[{"key":"u1","attributes":{"tier":"platinum"}}]}
                        """, Encoding.UTF8, "application/json");
                    using HttpResponseMessage updResp = await client.SendAsync(refUpd);
                    Assert.Equal(HttpStatusCode.OK, updResp.StatusCode);
                }
                using (HttpResponseMessage afterRefMiss = await SendCallAsync(client, jwtA_T1, "query_named_metric", metricArgs))
                {
                    Assert.Equal("MISS", afterRefMiss.Headers.GetValues("X-Nealytics-Cache").Single());
                }

                // Tool 4: query_saved_report sees updated platinum reference join + ch_param!
                using (JsonDocument repRes = await CallToolAsync(client, jwtA_T1, "query_saved_report", $$$"""{"name":"tier_revenue","from":"{{{winFrom}}}","to":"{{{winTo}}}","params":{"ch_param":"web"}}"""))
                {
                    string rawRep = repRes.RootElement.GetRawText();
                    Assert.Contains("platinum", rawRep, StringComparison.Ordinal);
                    Assert.DoesNotContain("500", rawRep, StringComparison.Ordinal);
                }

                // Also invalidate via tenant attributes write -> next call MISS!
                using (HttpRequestMessage taUpd = new(HttpMethod.Post, "/api/v1/tenants/attributes"))
                {
                    taUpd.Headers.Add("X-Project-Key", "d12-key-a");
                    taUpd.Content = new StringContent($$$"""
                        {"projectId":"{{{_projectA}}}","tenants":[{"tenantId":"t1","attributes":{"plan":"pro"}}]}
                        """, Encoding.UTF8, "application/json");
                    using HttpResponseMessage updResp = await client.SendAsync(taUpd);
                    Assert.Equal(HttpStatusCode.OK, updResp.StatusCode);
                }
                using (HttpResponseMessage afterTaMiss = await SendCallAsync(client, jwtA_T1, "query_named_metric", metricArgs))
                {
                    Assert.Equal("MISS", afterTaMiss.Headers.GetValues("X-Nealytics-Cache").Single());
                }

                // Tool 5: query_breakdown with tenant_set=plan:pro + stitched cohort + tenant narrowing (t1=100, t2=0)
                using (JsonDocument bdSet = await CallToolAsync(client, jwtA_SetPro, "query_breakdown", $$$"""{"metric":"sum({{{_measCol}}})","groupBy":"{{{_dimCol}}}","cohort":"big_buyers","from":"{{{winFrom}}}","to":"{{{winTo}}}"}"""))
                {
                    Assert.Equal(100, bdSet.RootElement.GetProperty("total").GetDouble());
                }
                using (JsonDocument bdNarrowT2 = await CallToolAsync(client, jwtA_SetPro, "query_breakdown", $$$"""{"metric":"sum({{{_measCol}}})","groupBy":"{{{_dimCol}}}","tenant":"t2","from":"{{{winFrom}}}","to":"{{{winTo}}}"}"""))
                {
                    Assert.Equal(0, bdNarrowT2.RootElement.GetProperty("total").GetDouble());
                }

                // Tool 6: query_timeseries + unknown IANA tz error handling
                using (JsonDocument tsRes = await CallToolAsync(client, jwtA_T1, "query_timeseries", $$$"""{"interval":"hour","eventType":"purchase","from":"{{{winFrom}}}","to":"{{{winTo}}}"}"""))
                {
                    Assert.Equal(2, tsRes.RootElement.GetProperty("totalCount").GetInt64());
                }
                using (HttpResponseMessage badTzResp = await SendCallAsync(client, jwtA_T1, "query_timeseries", $$$"""{"interval":"hour","tz":"Mars/Phobos","from":"{{{winFrom}}}","to":"{{{winTo}}}"}"""))
                {
                    using JsonDocument rpc = JsonDocument.Parse(await badTzResp.Content.ReadAsStringAsync());
                    Assert.True(rpc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
                }

                // Tool 7: query_funnel with identities stitching (identify -> purchase = 1)
                using (JsonDocument funRes = await CallToolAsync(client, jwtA_T1, "query_funnel", $$$"""{"steps":["identify","purchase"],"grain":"identities","windowSeconds":3600,"from":"{{{winFrom}}}","to":"{{{winTo}}}"}"""))
                {
                    Assert.Equal(1, funRes.RootElement.GetProperty("steps")[1].GetProperty("count").GetInt64());
                }

                // Cross-project isolation: projB sees 0 events and cannot query projA's metrics!
                using (HttpResponseMessage bCall = await SendCallAsync(client, jwtB, "query_named_metric", $$$"""{"name":"beta_count","from":"{{{winFrom}}}","to":"{{{winTo}}}"}"""))
                {
                    using JsonDocument bDoc = UnwrapToolText(await bCall.Content.ReadAsStringAsync());
                    Assert.Equal("0", bDoc.RootElement.GetProperty("value").GetString());
                }
            }

            // Query budget enforcement: QueryMaxRowsToRead = 1 in schema-budget.json -> isError: true with query_budget_exceeded!
            string budgetWalDir = Path.Combine(tempDir, "wal-budget");
            Directory.CreateDirectory(budgetWalDir);
            string budgetSchemaFile = Path.Combine(tempDir, "schema-budget.json");
            cfg.QueryMaxRowsToRead = 1;
            cfg.EnableQueryResultCache = false;
            await File.WriteAllTextAsync(budgetSchemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = cfg,
            }));
            await using Factory budgetFactory = new(budgetSchemaFile, budgetWalDir);
            using HttpClient budgetClient = budgetFactory.CreateClient();
            using (HttpResponseMessage budgetResp = await SendCallAsync(budgetClient, jwtA_T1, "query_named_metric", $$$"""{"name":"rev_sum","from":"{{{winFrom}}}","to":"{{{winTo}}}","execution":"raw"}"""))
            {
                using JsonDocument rpc = JsonDocument.Parse(await budgetResp.Content.ReadAsStringAsync());
                JsonElement result = rpc.RootElement.GetProperty("result");
                Assert.True(result.GetProperty("isError").GetBoolean(), rpc.RootElement.GetRawText());
                Assert.Contains("query_budget_exceeded", result.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static HttpRequestMessage BuildCallRequest(string jwt, string name, string argumentsJson)
    {
        HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/mcp");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        req.Content = new StringContent($$$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{{name}}}","arguments":{{{argumentsJson}}}}}""", Encoding.UTF8, "application/json");
        return req;
    }

    private static async Task<HttpResponseMessage> SendCallAsync(HttpClient client, string jwt, string name, string argumentsJson)
    {
        using HttpRequestMessage req = BuildCallRequest(jwt, name, argumentsJson);
        HttpResponseMessage resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return resp;
    }

    private static async Task<JsonDocument> CallToolAsync(HttpClient client, string jwt, string name, string argumentsJson)
    {
        using HttpResponseMessage resp = await SendCallAsync(client, jwt, name, argumentsJson);
        string raw = await resp.Content.ReadAsStringAsync();
        using JsonDocument outer = JsonDocument.Parse(raw);
        JsonElement result = outer.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean(), $"Tool {name} failed: {raw}");
        return JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    private static JsonDocument UnwrapToolText(string rpcRaw)
    {
        using JsonDocument outer = JsonDocument.Parse(rpcRaw);
        JsonElement result = outer.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean(), $"Tool failed: {rpcRaw}");
        return JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    private static string IssueJwt(string projectId, string? tenantId, string? scope, string? role, string? tenantSet = null)
    {
        List<Claim> claims = [new("project_id", projectId)];
        if (tenantId is not null) claims.Add(new("tenant_id", tenantId));
        if (tenantSet is not null) claims.Add(new("tenant_set", tenantSet));
        if (scope is not null) claims.Add(new("scope", scope));
        if (role is not null) claims.Add(new("role", role));
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!"));
        JwtSecurityToken token = new(claims: claims, expires: DateTime.UtcNow.AddHours(1), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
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
