using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Octonica.ClickHouseClient;
using Nealytics.Engine.Features.GetSchema;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class LiveReloadIntegrationTests
{
    private const string AdminKey = "integration-admin-reload-key-1234";

    private static string Token(string project, string tenant, string scopes)
    {
        var token = new JwtSecurityToken(
            claims: [new Claim("project_id", project), new Claim("tenant_id", tenant), new Claim("scope", scopes)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!")),
                SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public async Task LiveReloadAddsPromotedColumnsMeasuresMetricsKeysAndInvalidatesCacheOnRealClickHouse()
    {
        string suffix = Guid.NewGuid().ToString("N")[..10];
        string project = "d9_int_" + suffix;
        string dim1 = "d9_reg_" + suffix;
        string dim2 = "d9_chn_" + suffix;
        string meas1 = "d9_amt_" + suffix;
        string meas2 = "d9_lat_" + suffix;
        string workDir = Path.Combine(Path.GetTempPath(), "nealytics-d9-ch-" + suffix);
        Directory.CreateDirectory(workDir);
        string walDir = Path.Combine(workDir, "wal");
        string schemaPath = Path.Combine(workDir, "schema.json");

        TelemetryEngineOptions BuildSchema(bool v2) => new()
        {
            AdminReloadKey = AdminKey,
            ClickHouseConnectionString = ClickHouseTestSupport.ConnectionString,
            WriteAheadLogDirectory = walDir,
            JwtSymmetricKey = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
            ReadScopeClaim = "scope",
            DatabaseBatchCommitSize = 1,
            ForceFlushIntervalSeconds = 1,
            EnableQueryResultCache = true,
            QueryResultCacheTtlSeconds = 60,
            AllowedProjectKeys = string.Empty,
            IngestionKeys =
            [
                new() { Key = "d9-k1", Scope = "server", ProjectId = project },
                ..(v2 ? new IngestionKeyOptions[] { new() { Key = "d9-k2", Scope = "server", ProjectId = project } } : [])
            ],
            ProjectSchemas =
            [
                new()
                {
                    ProjectId = project,
                    Dimensions =
                    [
                        new() { Name = dim1, Type = "LowCardinality" },
                        ..(v2 ? new DimensionOptions[] { new() { Name = dim2, Type = "LowCardinality" } } : [])
                    ],
                    Measures =
                    [
                        new() { Name = meas1, Type = "Int64", Aggregations = "sum,count" },
                        ..(v2 ? new MeasureOptions[] { new() { Name = meas2, Type = "Int64", Aggregations = "sum,avg" } } : [])
                    ],
                    NamedMetrics =
                    [
                        new() { Name = "orders_sum", EventType = "order", Measure = meas1, Aggregation = "sum" },
                        ..(v2 ? new NamedMetricOptions[] { new() { Name = "checkout_latency", EventType = "checkout", Measure = meas2, Aggregation = "sum" } } : [])
                    ]
                }
            ]
        };

        void SaveSchema(TelemetryEngineOptions o) =>
            File.WriteAllText(schemaPath, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions> { ["TelemetryEngine"] = o }));

        string? prevSchema = Environment.GetEnvironmentVariable("TelemetryEngine__SchemaFile");
        string? prevKeys = Environment.GetEnvironmentVariable("TelemetryEngine__AllowedProjectKeys");
        string? prevWal = Environment.GetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory");

        try
        {
            SaveSchema(BuildSchema(v2: false));
            await using var host = new TestWebApplicationFactory();
            Environment.SetEnvironmentVariable("TelemetryEngine__AllowedProjectKeys", null);
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", schemaPath);
            Environment.SetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory", walDir);

            using HttpClient client = host.CreateClient();

            // 1. Check initial ConfigRevision == 1 and ingest v1 event.
            using (var schemaReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/schema"))
            {
                schemaReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(project, "t1", "schema"));
                SchemaResponse schema1 = (await (await client.SendAsync(schemaReq)).Content.ReadFromJsonAsync<SchemaResponse>())!;
                Assert.Equal(1, schema1.ConfigRevision);
            }

            DateTime ts1 = DateTime.UtcNow.AddMinutes(-2);
            var ev1 = new
            {
                eventId = Guid.NewGuid(),
                projectId = project,
                tenantId = "t1",
                sessionId = "s1",
                eventType = "order",
                timestamp = ts1.ToString("O"),
                dimensions = new Dictionary<string, string> { [dim1] = "eu" },
                measures = new Dictionary<string, string> { [meas1] = "42" }
            };
            using var post1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/track?k=d9-k1");
            post1.Content = new StringContent(JsonSerializer.Serialize(ev1), Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(post1)).StatusCode);

            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                while (await ClickHouseTestSupport.CountAsync(project) < 1)
                {
                    await Task.Delay(50, cts.Token);
                }
            }

            // 2. Query metric twice -> MISS then HIT.
            string metricUrl = $"/api/v1/analytics/metrics/orders_sum?from={Uri.EscapeDataString(ts1.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(ts1.AddMinutes(5).ToString("O"))}";
            using (var q1 = new HttpRequestMessage(HttpMethod.Get, metricUrl))
            {
                q1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(project, "t1", "metrics"));
                HttpResponseMessage m1 = await client.SendAsync(q1);
                Assert.Equal(HttpStatusCode.OK, m1.StatusCode);
                Assert.Equal("MISS", m1.Headers.GetValues("X-Nealytics-Cache").Single());
            }
            using (var q2 = new HttpRequestMessage(HttpMethod.Get, metricUrl))
            {
                q2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(project, "t1", "metrics"));
                HttpResponseMessage m2 = await client.SendAsync(q2);
                Assert.Equal(HttpStatusCode.OK, m2.StatusCode);
                Assert.Equal("HIT", m2.Headers.GetValues("X-Nealytics-Cache").Single());
            }

            // 3. Mutate schema.json adding promoted column dim2, measure meas2, metric checkout_latency, and key d9-k2 -> live reload!
            SaveSchema(BuildSchema(v2: true));
            using (var reloadReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
            {
                reloadReq.Headers.Add("X-Admin-Key", AdminKey);
                HttpResponseMessage reloadRes = await client.SendAsync(reloadReq);
                Assert.Equal(HttpStatusCode.OK, reloadRes.StatusCode);
                ReloadConfigurationResponse reloaded = (await reloadRes.Content.ReadFromJsonAsync<ReloadConfigurationResponse>())!;
                Assert.Equal(2, reloaded.ConfigRevision);
                Assert.True(reloaded.StorageReconciled);
            }

            // Cache must have been invalidated on reload -> next metric read is MISS!
            using (var q3 = new HttpRequestMessage(HttpMethod.Get, metricUrl))
            {
                q3.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(project, "t1", "metrics"));
                HttpResponseMessage m3 = await client.SendAsync(q3);
                Assert.Equal(HttpStatusCode.OK, m3.StatusCode);
                Assert.Equal("MISS", m3.Headers.GetValues("X-Nealytics-Cache").Single());
            }

            static async Task<string?> ColumnTypeAsync(string columnName)
            {
                await using ClickHouseConnection conn = new(ClickHouseTestSupport.ConnectionString);
                await conn.OpenAsync();
                await using ClickHouseCommand cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT type FROM system.columns WHERE database='nealytics_core' AND table='global_events' AND name={col:String}";
                cmd.Parameters.Add(new ClickHouseParameter { ParameterName = "col", Value = columnName });
                object? res = await cmd.ExecuteScalarAsync();
                return res?.ToString();
            }

            // Verify ClickHouse added both new promoted columns to nealytics_core.global_events!
            Assert.Equal("LowCardinality(String)", await ColumnTypeAsync(dim2));
            Assert.Equal("Nullable(Int64)", await ColumnTypeAsync(meas2));

            // Ingest event using new key d9-k2 + new promoted dim2 + new measure meas2 -> query new named metric grouped by dim2!
            DateTime ts2 = DateTime.UtcNow.AddMinutes(-1);
            var ev2 = new
            {
                eventId = Guid.NewGuid(),
                projectId = project,
                tenantId = "t1",
                sessionId = "s2",
                eventType = "checkout",
                timestamp = ts2.ToString("O"),
                dimensions = new Dictionary<string, string> { [dim1] = "us", [dim2] = "mobile" },
                measures = new Dictionary<string, string> { [meas1] = "10", [meas2] = "275" }
            };
            using var post2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/track?k=d9-k2");
            post2.Content = new StringContent(JsonSerializer.Serialize(ev2), Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(post2)).StatusCode);

            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                while (await ClickHouseTestSupport.CountAsync(project) < 2)
                {
                    await Task.Delay(50, cts.Token);
                }
            }

            string newMetricUrl = $"/api/v1/analytics/metrics/checkout_latency?from={Uri.EscapeDataString(ts2.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(ts2.AddMinutes(5).ToString("O"))}";
            using (var qNew = new HttpRequestMessage(HttpMethod.Get, newMetricUrl))
            {
                qNew.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(project, "t1", "metrics"));
                HttpResponseMessage mNew = await client.SendAsync(qNew);
                Assert.Equal(HttpStatusCode.OK, mNew.StatusCode);
                string payload = await mNew.Content.ReadAsStringAsync();
                Assert.Contains("275", payload);
            }

            string breakdownUrl = $"/api/v1/analytics/breakdown?metric=sum({meas2})&groupBy={dim2}&from={Uri.EscapeDataString(ts2.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(ts2.AddMinutes(5).ToString("O"))}";
            using (var qBr = new HttpRequestMessage(HttpMethod.Get, breakdownUrl))
            {
                qBr.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(project, "t1", "breakdown"));
                HttpResponseMessage mBr = await client.SendAsync(qBr);
                Assert.Equal(HttpStatusCode.OK, mBr.StatusCode);
                string brPayload = await mBr.Content.ReadAsStringAsync();
                Assert.Contains("mobile", brPayload);
                Assert.Contains("275", brPayload);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", prevSchema);
            Environment.SetEnvironmentVariable("TelemetryEngine__AllowedProjectKeys", prevKeys);
            Environment.SetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory", prevWal);
            await ClickHouseTestSupport.DeleteProjectsAsync(project);
            await ClickHouseTestSupport.ExecuteAsync($"ALTER TABLE nealytics_core.global_events DROP COLUMN IF EXISTS {dim1}, DROP COLUMN IF EXISTS {dim2}, DROP COLUMN IF EXISTS {meas1}, DROP COLUMN IF EXISTS {meas2}");
            if (Directory.Exists(workDir)) Directory.Delete(workDir, true);
        }
    }
}
