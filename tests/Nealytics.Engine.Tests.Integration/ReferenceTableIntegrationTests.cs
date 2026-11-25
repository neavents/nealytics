using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Storage;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class ReferenceTableIntegrationTests : IAsyncLifetime
{
    private readonly string _project = "c11_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _otherProject = "c11o_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private Factory _factory = null!;
    private HttpClient _client = null!;
    private string SkuDim => "c11_sku_" + _suffix;

    public async Task InitializeAsync()
    {
        await ClickHouseTestSupport.ExecuteAsync(
            $"ALTER TABLE nealytics_core.global_events ADD COLUMN {SkuDim} LowCardinality(String) DEFAULT ''");
        await ClickHouseTestSupport.ExecuteAsync(TenantAttributeRegistry.BuildTableDdl(""));
        await ClickHouseTestSupport.ExecuteAsync(ReferenceTableRegistry.BuildTableDdl(""));
        await ClickHouseTestSupport.ExecuteAsync(
            $"INSERT INTO nealytics_core.tenant_attributes VALUES"
            + $" ('{_project}','tier','ab','ent',now64(3)),"
            + $" ('{_project}','tier','ab:c','ent',now64(3))");

        string EventRow(string project, string tenant, string type, string time, string sku) =>
            $"(generateUUIDv4(),'{project}','{tenant}','s1','u1','{type}','normal','US','/p','{time}','{sku}')";

        string[] rows =
        [
            EventRow(_project, "t1", "buy", "2090-06-15 01:00:00.000", "sku_1"),
            EventRow(_project, "t1", "buy", "2090-06-15 01:10:00.000", "sku_1"),
            EventRow(_project, "t1", "buy", "2090-06-15 01:20:00.000", "sku_2"),
            EventRow(_project, "t1", "buy", "2090-06-15 01:30:00.000", "sku_unmatched"),
            // Same project, different tenant -> isolated reference lookups AND length-prefixed collision check:
            // ("ab", "c:d") vs ("ab:c", "d")
            EventRow(_project, "ab",   "buy", "2090-06-15 02:00:00.000", "c:d"),
            EventRow(_project, "ab:c", "buy", "2090-06-15 02:10:00.000", "d"),
            // Different project -> completely isolated
            EventRow(_otherProject, "t1", "buy", "2090-06-15 01:00:00.000", "sku_1"),
        ];

        await ClickHouseTestSupport.ExecuteAsync(
            $"INSERT INTO nealytics_core.global_events"
            + $" (event_id,project_id,tenant_id,session_id,user_id,event_type,traffic_class,country,page_path,timestamp,{SkuDim}) VALUES "
            + string.Join(',', rows));

        TelemetryEngineOptions options = new()
        {
            EnableCsvImport = true,
            EnableNdjsonImport = true,
            EnableQueryResultCache = true,
            IngestionKeys =
            [
                new() { Key = "c11-srv-key", Scope = "server", ProjectId = _project },
                new() { Key = "c11-pub-key", Scope = "public", ProjectId = _project },
                new() { Key = "c11-other-srv-key", Scope = "server", ProjectId = _otherProject },
            ],
            Dimensions = [new() { Name = SkuDim, Type = "LowCardinality" }],
            TenantAttributes = [new() { Name = "tier" }],
            ReferenceTables =
            [
                new()
                {
                    Name = "products",
                    JoinColumn = SkuDim,
                    Attributes = [new() { Name = "category" }, new() { Name = "brand" }],
                },
            ],
            NamedMetrics =
            [
                new() { Name = "buys", Aggregation = "count", EventType = "buy" },
            ],
            SavedReports =
            [
                new()
                {
                    Name = "by_category",
                    GroupBy = ["ref.products.category"],
                    Fields = [new() { Name = "buys", Metric = "buys" }],
                },
            ],
        };

        _factory = new Factory(options);
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        await ClickHouseTestSupport.DeleteProjectsAsync(_project, _otherProject);
        await ClickHouseTestSupport.ExecuteAsync($"DELETE FROM nealytics_core.reference_attributes WHERE project_id IN ('{_project}','{_otherProject}')");
        await ClickHouseTestSupport.ExecuteAsync($"DELETE FROM nealytics_core.tenant_attributes WHERE project_id = '{_project}'");
        await ClickHouseTestSupport.ExecuteAsync($"ALTER TABLE nealytics_core.global_events DROP COLUMN IF EXISTS {SkuDim}");
    }

    [Fact]
    public async Task UpsertCsvNdjsonLookupFilteringGroupingCacheInvalidationAndIsolationWorkEndToEnd()
    {
        // 1. Auth & 404 guards
        using HttpRequestMessage unauthReq = new(HttpMethod.Put, "/api/v1/telemetry/references/products")
        {
            Content = new StringContent("{\"tenantId\":\"t1\",\"rows\":[]}", Encoding.UTF8, "application/json"),
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(unauthReq)).StatusCode);

        using HttpRequestMessage pubReq = new(HttpMethod.Put, "/api/v1/telemetry/references/products")
        {
            Content = new StringContent("{\"tenantId\":\"t1\",\"rows\":[]}", Encoding.UTF8, "application/json"),
        };
        pubReq.Headers.Add("X-Project-Key", "c11-pub-key");
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(pubReq)).StatusCode);

        using HttpRequestMessage missingReq = new(HttpMethod.Put, "/api/v1/telemetry/references/missing")
        {
            Content = new StringContent("{\"tenantId\":\"t1\",\"rows\":[{\"key\":\"sku_1\",\"attributes\":{\"category\":\"x\"}}]}", Encoding.UTF8, "application/json"),
        };
        missingReq.Headers.Add("X-Project-Key", "c11-srv-key");
        Assert.Equal(HttpStatusCode.NotFound, (await _client.SendAsync(missingReq)).StatusCode);

        // 2. PUT upsert for t1 + CSV upsert for ab + NDJSON upsert for ab:c + cross-project t1
        using HttpRequestMessage putReq = new(HttpMethod.Put, "/api/v1/telemetry/references/products")
        {
            Content = new StringContent(
                "{\"tenantId\":\"t1\",\"rows\":[{\"key\":\"sku_1\",\"attributes\":{\"category\":\"shoes\",\"brand\":\"acme\"}},{\"key\":\"sku_2\",\"attributes\":{\"category\":\"hats\",\"brand\":\"peak\"}}]}",
                Encoding.UTF8, "application/json"),
        };
        putReq.Headers.Add("X-Project-Key", "c11-srv-key");
        using HttpResponseMessage putResp = await _client.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);

        using HttpRequestMessage csvReq = new(HttpMethod.Post, "/api/v1/telemetry/import/csv?referenceTable=products&tenantId=ab")
        {
            Content = new StringContent("key,category,brand\nc:d,coll_one,b1\n", Encoding.UTF8, "text/csv"),
        };
        csvReq.Headers.Add("X-Project-Key", "c11-srv-key");
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(csvReq)).StatusCode);

        using HttpRequestMessage ndjsonReq = new(HttpMethod.Post, "/api/v1/telemetry/import/ndjson?referenceTable=products&tenantId=ab:c")
        {
            Content = new StringContent("{\"key\":\"d\",\"category\":\"coll_two\",\"brand\":\"b2\"}\n", Encoding.UTF8, "application/x-ndjson"),
        };
        ndjsonReq.Headers.Add("X-Project-Key", "c11-srv-key");
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(ndjsonReq)).StatusCode);

        const string win = "from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z";

        // 3. Query metrics with ref.* filters + verify cache MISS -> HIT -> PUT overwrite -> MISS!
        using HttpResponseMessage m1 = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/buys?{win}&filter=ref.products.category:shoes", "t1", "metrics"));
        Assert.Equal(HttpStatusCode.OK, m1.StatusCode);
        Assert.Equal("MISS", Assert.Single(m1.Headers.GetValues("X-Nealytics-Cache")));
        using JsonDocument d1 = JsonDocument.Parse(await m1.Content.ReadAsStringAsync());
        Assert.Equal("2", d1.RootElement.GetProperty("value").GetString());

        using HttpResponseMessage m2 = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/buys?{win}&filter=ref.products.category:shoes", "t1", "metrics"));
        Assert.Equal("HIT", Assert.Single(m2.Headers.GetValues("X-Nealytics-Cache")));

        // ReplacingMergeTree overwrite: rebrand sku_1 from shoes -> boots immediately invalidates cache & reads boots!
        await Task.Delay(20);
        using HttpRequestMessage putV2 = new(HttpMethod.Put, "/api/v1/telemetry/references/products")
        {
            Content = new StringContent(
                "{\"tenantId\":\"t1\",\"rows\":[{\"key\":\"sku_1\",\"attributes\":{\"category\":\"boots\",\"brand\":\"acme\"}}]}",
                Encoding.UTF8, "application/json"),
        };
        putV2.Headers.Add("X-Project-Key", "c11-srv-key");
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(putV2)).StatusCode);

        using HttpResponseMessage m3 = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/buys?{win}&filter=ref.products.category:shoes", "t1", "metrics"));
        Assert.Equal("MISS", Assert.Single(m3.Headers.GetValues("X-Nealytics-Cache")));
        using JsonDocument d3 = JsonDocument.Parse(await m3.Content.ReadAsStringAsync());
        Assert.Equal("0", d3.RootElement.GetProperty("value").GetString());

        // Unmatched key '' semantics: != boots includes sku_2 (hats) AND sku_unmatched ('') = 2; is_empty = 1; is_not_empty = 3
        using HttpResponseMessage neResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/buys?{win}&filter=ref.products.category!=boots", "t1", "metrics"));
        using JsonDocument neDoc = JsonDocument.Parse(await neResp.Content.ReadAsStringAsync());
        Assert.Equal("2", neDoc.RootElement.GetProperty("value").GetString());

        using HttpResponseMessage empResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/buys?{win}&filter=ref.products.category:is_empty", "t1", "metrics"));
        using JsonDocument empDoc = JsonDocument.Parse(await empResp.Content.ReadAsStringAsync());
        Assert.Equal("1", empDoc.RootElement.GetProperty("value").GetString());

        // 4. Grouping across Breakdown, Pivot, SavedReport, and TopEvents
        using HttpResponseMessage brResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/breakdown?groupBy=ref.products.category&metric=events&{win}&orderBy=key_asc", "t1", "breakdown"));
        Assert.Equal(HttpStatusCode.OK, brResp.StatusCode);
        using JsonDocument brDoc = JsonDocument.Parse(await brResp.Content.ReadAsStringAsync());
        JsonElement brRows = brDoc.RootElement.GetProperty("rows");
        Assert.Equal(3, brRows.GetArrayLength());
        Assert.Equal("", brRows[0].GetProperty("key").GetString());
        Assert.Equal("boots", brRows[1].GetProperty("key").GetString());
        Assert.Equal("hats", brRows[2].GetProperty("key").GetString());

        using HttpResponseMessage pvResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/pivot?groupBy=ref.products.category&metric=events&{win}&orderBy=key&order=asc", "t1", "pivot"));
        Assert.Equal(HttpStatusCode.OK, pvResp.StatusCode);

        using HttpResponseMessage srResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/reports/by_category?{win}", "t1", "reports"));
        Assert.Equal(HttpStatusCode.OK, srResp.StatusCode);

        using HttpResponseMessage topResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/top?dimension=ref.products.category&{win}", "t1", "top"));
        Assert.Equal(HttpStatusCode.OK, topResp.StatusCode);

        // 5. TenantSet collision check ("ab","c:d") vs ("ab:c","d"): filter coll_one hits only 1 row!
        using HttpResponseMessage collResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/buys?{win}&filter=ref.products.category:coll_one", "", "metrics", tenantSet: "tier:ent"));
        Assert.Equal(HttpStatusCode.OK, collResp.StatusCode);
        using JsonDocument collDoc = JsonDocument.Parse(await collResp.Content.ReadAsStringAsync());
        Assert.Equal("1", collDoc.RootElement.GetProperty("value").GetString());

        // 6. Cross-project isolation: _otherProject sees 0 rows with t1's boots!
        using HttpResponseMessage isoResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/buys?{win}&filter=ref.products.category:boots", "t1", "metrics", project: _otherProject));
        Assert.Equal(HttpStatusCode.OK, isoResp.StatusCode);
        using JsonDocument isoDoc = JsonDocument.Parse(await isoResp.Content.ReadAsStringAsync());
        Assert.Equal("0", isoDoc.RootElement.GetProperty("value").GetString());
    }

    private HttpRequestMessage Authorized(string url, string tenantId, string scope, string? project = null, string? tenantSet = null)
    {
        List<Claim> claims =
        [
            new("project_id", project ?? _project),
            new("scope", scope),
        ];
        if (!string.IsNullOrEmpty(tenantId))
        {
            claims.Add(new("tenant_id", tenantId));
        }
        if (!string.IsNullOrEmpty(tenantSet))
        {
            claims.Add(new("tenant_set", tenantSet));
        }

        JwtSecurityToken token = new(
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!")),
                SecurityAlgorithms.HmacSha256));
        string jwt = new JwtSecurityTokenHandler().WriteToken(token);

        HttpRequestMessage req = new(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return req;
    }

    private sealed class Factory : TestWebApplicationFactory
    {
        private readonly TelemetryEngineOptions _declared;
        private readonly string _directory;
        private readonly string _schemaFile;
        private readonly string? _prevSchema;

        public Factory(TelemetryEngineOptions declared)
        {
            _declared = declared;
            _directory = Path.Combine(Path.GetTempPath(), $"nealytics_c11_wal_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            _schemaFile = _directory + ".schema.json";
            File.WriteAllText(_schemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = new()
                {
                    EnableCsvImport = true,
                    EnableNdjsonImport = true,
                    EnableQueryResultCache = true,
                    IngestionKeys = declared.IngestionKeys,
                    Dimensions = declared.Dimensions,
                    TenantAttributes = declared.TenantAttributes,
                    ReferenceTables = declared.ReferenceTables,
                    NamedMetrics = declared.NamedMetrics,
                    SavedReports = declared.SavedReports,
                    ProjectSchemas =
                    [
                        new()
                        {
                            ProjectId = declared.IngestionKeys[0].ProjectId,
                            Dimensions = declared.Dimensions,
                            TenantAttributes = declared.TenantAttributes,
                            ReferenceTables = declared.ReferenceTables,
                            NamedMetrics = declared.NamedMetrics,
                            SavedReports = declared.SavedReports,
                        },
                        new()
                        {
                            ProjectId = declared.IngestionKeys[2].ProjectId,
                            Dimensions = declared.Dimensions,
                            ReferenceTables = declared.ReferenceTables,
                            NamedMetrics = declared.NamedMetrics,
                        },
                    ],
                },
            }));
            _prevSchema = Environment.GetEnvironmentVariable("TelemetryEngine__SchemaFile");
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _schemaFile);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:WriteAheadLogDirectory", _directory);
            builder.UseSetting("TelemetryEngine:EnableCsvImport", "true");
            builder.UseSetting("TelemetryEngine:EnableNdjsonImport", "true");
            builder.UseSetting("TelemetryEngine:EnableQueryResultCache", "true");
            builder.UseSetting("TelemetryEngine:ReadScopeClaim", "scope");
            builder.ConfigureServices(services =>
            {
                foreach (ServiceDescriptor descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)
                    && (d.ImplementationType == typeof(ClickHouseSchemaMigrator)
                        || d.ImplementationType == typeof(TelemetryBatchProcessor))).ToArray())
                {
                    services.Remove(descriptor);
                }
            });
        }

        public override async ValueTask DisposeAsync()
        {
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _prevSchema);
            await base.DisposeAsync();
            if (File.Exists(_schemaFile))
            {
                File.Delete(_schemaFile);
            }
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }
    }
}
