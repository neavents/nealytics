using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Storage;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class QueryGovernanceIntegrationTests
{
    private static string Token(string project, string tenant)
    {
        var token = new JwtSecurityToken(
            claims: [new Claim("project_id", project), new Claim("tenant_id", tenant)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!")),
                SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public async Task ReadScanBudgetTriggers422WithoutBlockingWritesAndCacheInvalidatesOnTenantAttributeUpsert()
    {
        string suffix = Guid.NewGuid().ToString("N")[..12];
        string project = "a9_int_" + suffix;
        string measure = "a9_amt_" + suffix;
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-a9-int-" + suffix);

        try
        {
            await ClickHouseTestSupport.ExecuteAsync(TenantAttributeRegistry.BuildTableDdl(""));
            await using (var seededHost = new NdjsonImportIntegrationTests.Factory(
                project, measure, "managed", false, directory: dir, preserveWal: true,
                configure: opts =>
                {
                    opts.EnableQueryResultCache = true;
                    opts.QueryResultCacheTtlSeconds = 60;
                    opts.TenantAttributes = [new() { Name = "tier" }];
                    opts.ProjectSchemas[0].TenantAttributes = [new() { Name = "tier" }];
                }))
            {
                using var client = seededHost.CreateClient();
                for (int i = 0; i < 6; i++)
                {
                    string body = JsonSerializer.Serialize(new
                    {
                        eventId = Guid.NewGuid(),
                        timestamp = DateTime.UtcNow.AddMinutes(-5),
                        projectId = project,
                        tenantId = "t",
                        eventType = "action",
                        measures = new Dictionary<string, string> { [measure] = "5" }
                    });
                    using var post = await client.PostAsync("/api/v1/telemetry/track?k=import-key",
                        new StringContent(body, Encoding.UTF8, "application/json"));
                    Assert.Equal(HttpStatusCode.Accepted, post.StatusCode);
                }
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (await ClickHouseTestSupport.CountAsync(project) != 6)
                {
                    await Task.Delay(25, deadline.Token);
                }

                // 1. Cache MISS -> HIT -> tenant attribute upsert invalidates project -> MISS.
                HttpRequestMessage QueryReq()
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/total");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(project, "t"));
                    return req;
                }

                using (var miss1 = await client.SendAsync(QueryReq()))
                {
                    Assert.Equal(HttpStatusCode.OK, miss1.StatusCode);
                    Assert.Equal("MISS", Assert.Single(miss1.Headers.GetValues("X-Nealytics-Cache")));
                    using var json = JsonDocument.Parse(await miss1.Content.ReadAsStringAsync());
                    Assert.Equal("30", json.RootElement.GetProperty("value").GetString());
                }

                using (var hit = await client.SendAsync(QueryReq()))
                {
                    Assert.Equal(HttpStatusCode.OK, hit.StatusCode);
                    Assert.Equal("HIT", Assert.Single(hit.Headers.GetValues("X-Nealytics-Cache")));
                    using var json = JsonDocument.Parse(await hit.Content.ReadAsStringAsync());
                    Assert.Equal("30", json.RootElement.GetProperty("value").GetString());
                }

                using (var attrReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tenants/attributes"))
                {
                    attrReq.Headers.Add("X-Project-Key", "import-key");
                    attrReq.Content = JsonContent.Create(new
                    {
                        projectId = project,
                        tenants = new[]
                        {
                            new
                            {
                                tenantId = "t",
                                attributes = new Dictionary<string, string?> { ["tier"] = "enterprise" }
                            }
                        }
                    });
                    using var attrRes = await client.SendAsync(attrReq);
                    Assert.Equal(HttpStatusCode.OK, attrRes.StatusCode);
                }

                using (var miss2 = await client.SendAsync(QueryReq()))
                {
                    Assert.Equal(HttpStatusCode.OK, miss2.StatusCode);
                    Assert.Equal("MISS", Assert.Single(miss2.Headers.GetValues("X-Nealytics-Cache")));
                }
            }

            // 2. Host with tight QueryMaxRowsToRead = 1 executes real SET on ClickHouse Read pool
            // and triggers ClickHouse overflow 422 query_budget_exceeded, while writes + /ready keep passing.
            await using var budgetedHost = new NdjsonImportIntegrationTests.Factory(
                project, measure, "managed", false, directory: dir, preserveWal: true,
                configure: opts =>
                {
                    opts.QueryMaxRowsToRead = 1;
                    opts.QueryMaxBytesToRead = 1_048_576;
                    opts.QueryMaxExecutionSeconds = 10;
                    opts.MaxConcurrentQueriesPerProject = 4;
                    opts.MaxConcurrentQueriesPerTenant = 1;
                });
            using (var client = budgetedHost.CreateClient())
            {
                using var readReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/total");
                readReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(project, "t"));
                using var budgetRes = await client.SendAsync(readReq);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, budgetRes.StatusCode);
                Assert.Contains("query_budget_exceeded", await budgetRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

                // Ingestion write pool and /ready probe pool remain unconstrained.
                string extra = JsonSerializer.Serialize(new
                {
                    eventId = Guid.NewGuid(),
                    timestamp = DateTime.UtcNow.AddMinutes(-5),
                    projectId = project,
                    tenantId = "t",
                    eventType = "action",
                    measures = new Dictionary<string, string> { [measure] = "7" }
                });
                using var writeRes = await client.PostAsync("/api/v1/telemetry/track?k=import-key",
                    new StringContent(extra, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.Accepted, writeRes.StatusCode);
                using var readyRes = await client.GetAsync("/ready");
                Assert.Equal(HttpStatusCode.OK, readyRes.StatusCode);
            }
        }
        finally
        {
            await ClickHouseTestSupport.DeleteProjectsAsync(project);
            await ClickHouseTestSupport.ExecuteAsync($"ALTER TABLE nealytics_core.global_events DROP COLUMN IF EXISTS {measure}");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
