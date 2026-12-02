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
using Nealytics.Engine.Infrastructure.Storage.Rollups;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class RichAnalyticsIntegrationTests : IAsyncLifetime
{
    private readonly string _project = "c9_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private Factory _factory = null!;
    private HttpClient _client = null!;
    private string TagDim => "c9_tag_" + _suffix;
    private string PlanDim => "c9_plan_" + _suffix;
    private string LatencyMeasure => "c9_lat_" + _suffix;
    private string RollupName => "c9_hr_" + _suffix;

    public async Task InitializeAsync()
    {
        await ClickHouseTestSupport.ExecuteAsync(
            $"ALTER TABLE nealytics_core.global_events"
            + $" ADD COLUMN {TagDim} Nullable(String),"
            + $" ADD COLUMN {PlanDim} LowCardinality(String) DEFAULT '',"
            + $" ADD COLUMN {LatencyMeasure} Nullable(Int64)");
        await ClickHouseTestSupport.ExecuteAsync(TenantAttributeRegistry.BuildTableDdl(""));
        await ClickHouseTestSupport.ExecuteAsync(
            $"INSERT INTO nealytics_core.tenant_attributes VALUES"
            + $" ('{_project}','tier','t1','enterprise',now64(3)),"
            + $" ('{_project}','tier','t2','free',now64(3))");

        // Dates carefully chosen in 2090 so rollup MV + backfill + previous_period/week/year are completely deterministic.
        // Current window: 2090-06-15T00:00Z .. 2090-06-15T04:00Z
        // Previous period: 2090-06-14T20:00Z .. 2090-06-15T00:00Z
        // Previous week:   2090-06-08T00:00Z .. 2090-06-08T04:00Z
        // Previous year:   2089-06-15T00:00Z .. 2089-06-15T04:00Z
        string EventRow(string project, string tenant, string userSql, string type, string time, string tagSql, string plan, string latSql, string country = "US", string pagePath = "/app") =>
            $"(generateUUIDv4(),'{project}','{tenant}','s1',{userSql},'{type}','normal','{country}','{pagePath}','{time}',{tagSql},'{plan}',{latSql})";

        string[] rows =
        [
            // Current window (2090-06-15 00:30 .. 03:30) for t1: 5 events
            EventRow(_project, "t1", "'u1'", "action", "2090-06-15 00:30:00.000", "'vip_alpha'", "pro", "100", "US", "/checkout/1"),
            EventRow(_project, "t1", "'u2'", "action", "2090-06-15 01:15:00.000", "'vip_beta'", "ent", "200", "GB", "/checkout/2"),
            EventRow(_project, "t1", "'u1'", "action", "2090-06-15 01:45:00.000", "NULL", "pro", "300", "US", "/home"),
            EventRow(_project, "t1", "'u3'", "action", "2090-06-15 02:30:00.000", "'regular'", "free", "400", "AQ", "/blocked"),
            EventRow(_project, "t1", "NULL", "other",  "2090-06-15 03:30:00.000", "''", "", "500", "DE", ""),

            // Zero-baseline isolation event vs t2 tenant isolation event
            EventRow(_project, "t2", "'u99'", "action", "2090-06-15 01:00:00.000", "'vip_alpha'", "pro", "999", "US", "/checkout/x"),

            // Previous period window (2090-06-14 20:00 .. 2090-06-15 00:00) for t1: 2 action events
            EventRow(_project, "t1", "'u1'", "action", "2090-06-14 21:00:00.000", "'vip_old'", "pro", "50", "US", "/checkout/old"),
            EventRow(_project, "t1", "'u4'", "action", "2090-06-14 22:00:00.000", "'other'", "ent", "150", "GB", "/home"),

            // Previous week window (2090-06-08 00:00 .. 04:00) for t1: 1 action event
            EventRow(_project, "t1", "'u5'", "action", "2090-06-08 01:00:00.000", "'vip_week'", "pro", "80", "US", "/checkout/wk"),

            // Previous year window (2089-06-15 00:00 .. 04:00) for t1: 4 action events
            EventRow(_project, "t1", "'u6'", "action", "2089-06-15 01:00:00.000", "'vip_yr'", "pro", "25", "US", "/checkout/yr1"),
            EventRow(_project, "t1", "'u7'", "action", "2089-06-15 01:20:00.000", "'vip_yr'", "pro", "50", "US", "/checkout/yr2"),
            EventRow(_project, "t1", "'u8'", "action", "2089-06-15 02:00:00.000", "'vip_yr'", "ent", "75", "GB", "/checkout/yr3"),
            EventRow(_project, "t1", "'u9'", "action", "2089-06-15 02:30:00.000", "'vip_yr'", "pro", "100", "GB", "/checkout/yr4"),
        ];

        await ClickHouseTestSupport.ExecuteAsync(
            $"INSERT INTO nealytics_core.global_events"
            + $" (event_id,project_id,tenant_id,session_id,user_id,event_type,traffic_class,country,page_path,timestamp,{TagDim},{PlanDim},{LatencyMeasure}) VALUES "
            + string.Join(',', rows));

        TelemetryEngineOptions options = new()
        {
            EnableAnalyticsRollupPlanning = true,
            AnalyticsRollupSourceIsAppendOnly = true,
            RetentionDays = 36_500,
            EnableQueryResultCache = true,
            Dimensions =
            [
                new() { Name = TagDim, Type = "String" },
                new() { Name = PlanDim, Type = "LowCardinality" },
            ],
            Measures =
            [
                new()
                {
                    Name = LatencyMeasure,
                    Type = "Int64",
                    Aggregations = "sum,avg,count,p95,approx_distinct,tdigest_p50,tdigest_p95",
                },
            ],
            TenantAttributes = [new() { Name = "tier" }],
            EventSegments =
            [
                new()
                {
                    Name = "vip_filtered",
                    All = [new() { Filters = ["country!=AQ"] }],
                    Any = [new() { Filters = [$"{PlanDim}:in(pro, ent)", $"{TagDim}:starts_with(vip_)"] }],
                    None = [new() { Filters = ["page_path:is_empty", $"{PlanDim}:is_empty"] }],
                },
            ],
            NamedMetrics =
            [
                new() { Name = "actions", Aggregation = "count", EventType = "action" },
                new() { Name = "absent_actions", Aggregation = "count", EventType = "never_happened" },
                new() { Name = "uniq_users", Aggregation = "approx_distinct", Dimension = "user_id", Accuracy = "approximate", EventType = "action" },
                new() { Name = "uniq_lat", Aggregation = "approx_distinct", Measure = LatencyMeasure, Accuracy = "approximate", EventType = "action" },
                new() { Name = "td_p50", Aggregation = "tdigest_p50", Measure = LatencyMeasure, Accuracy = "approximate", EventType = "action" },
                new() { Name = "td_p95", Aggregation = "tdigest_p95", Measure = LatencyMeasure, Accuracy = "approximate", EventType = "action" },
                new() { Name = "q_p95_approx", Aggregation = "p95", Measure = LatencyMeasure, Accuracy = "approximate", EventType = "action" },
            ],
            SavedReports =
            [
                new()
                {
                    Name = "scalar_summary",
                    Fields =
                    [
                        new() { Name = "events", Metric = "actions" },
                        new() { Name = "users", Metric = "uniq_users" },
                    ],
                },
                new()
                {
                    Name = "by_plan",
                    GroupBy = [PlanDim],
                    Fields = [new() { Name = "events", Metric = "actions" }],
                },
                new()
                {
                    Name = "hourly_series",
                    Interval = "hour",
                    Fields = [new() { Name = "events", Metric = "actions" }],
                },
            ],
            Rollups =
            [
                new()
                {
                    Name = RollupName,
                    Grain = "hour",
                    EventTypes = "action",
                    Dimensions = $"{PlanDim},country",
                    DistinctDimensions = "user_id",
                    Measures = $"{LatencyMeasure}:approx_distinct,{LatencyMeasure}:p95,{LatencyMeasure}:tdigest_p50,{LatencyMeasure}:tdigest_p95",
                },
            ],
        };

        _factory = new Factory(options);
        _client = _factory.CreateClient();

        // Create and backfill rollup against ClickHouse 25.3 so both rollup and raw comparisons are exercised!
        using IServiceScope scope = _factory.Services.CreateScope();
        ClickHouseConnectionFactory connections = scope.ServiceProvider.GetRequiredService<ClickHouseConnectionFactory>();
        RollupRegistry rollups = scope.ServiceProvider.GetRequiredService<RollupRegistry>();
        Rollup rollup = Assert.Single(rollups.Declared);
        await using PooledClickHouseConnection pooled = await connections.AcquireAsync(ClickHouseWorkload.Maintenance, CancellationToken.None);
        ClickHouseRollupReadiness readiness = new(pooled);
        await readiness.EnsureCreatedAsync("", CancellationToken.None);
        await ClickHouseTestSupport.ExecuteAsync(RollupRegistry.BuildTableDdl(rollup));
        await ClickHouseTestSupport.ExecuteAsync(RollupRegistry.BuildViewDdl(rollup));
        await ClickHouseTestSupport.ExecuteAsync(RollupRegistry.BuildBackfillSql(rollup, null));
        RollupStorageIdentity identity = await readiness.CaptureAsync(rollup, CancellationToken.None);
        await readiness.CompleteAsync(identity, true, CancellationToken.None);
        rollups.MarkRoutable(rollup);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        await ClickHouseTestSupport.DeleteProjectsAsync(_project);
        await ClickHouseTestSupport.ExecuteAsync($"DROP VIEW IF EXISTS nealytics_core.rollup_{RollupName}_mv");
        await ClickHouseTestSupport.ExecuteAsync($"DROP TABLE IF EXISTS nealytics_core.rollup_{RollupName}");
        await ClickHouseTestSupport.ExecuteAsync($"DELETE FROM nealytics_core.tenant_attributes WHERE project_id = '{_project}'");
        await ClickHouseTestSupport.ExecuteAsync(
            $"ALTER TABLE nealytics_core.global_events"
            + $" DROP COLUMN IF EXISTS {TagDim},"
            + $" DROP COLUMN IF EXISTS {PlanDim},"
            + $" DROP COLUMN IF EXISTS {LatencyMeasure}");
    }

    [Fact]
    public async Task CompoundSegmentsAndNewFilterOperatorsMatchExactClickHouseRows()
    {
        using HttpRequestMessage req = Authorized(
            "/api/v1/analytics/metrics/actions?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z"
            + $"&segment=vip_filtered&filter=country!=DE&filter={TagDim}:is_not_empty&filter=page_path:starts_with(/checkout)",
            "t1", "metrics");
        using HttpResponseMessage resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("2", doc.RootElement.GetProperty("value").GetString());

        // not_in & is_empty should match the NULL-tag action row inside 01:00..02:00.
        using HttpRequestMessage emptyReq = Authorized(
            "/api/v1/analytics/metrics/actions?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z"
            + $"&filter={TagDim}:is_empty&filter={PlanDim}:not_in(free, ent)",
            "t1", "metrics");
        using HttpResponseMessage emptyResp = await _client.SendAsync(emptyReq);
        Assert.Equal(HttpStatusCode.OK, emptyResp.StatusCode);
        using JsonDocument emptyDoc = JsonDocument.Parse(await emptyResp.Content.ReadAsStringAsync());
        Assert.Equal("1", emptyDoc.RootElement.GetProperty("value").GetString());

        // Cross-tenant t2 sees only its own event (1) and never t1's events.
        using HttpRequestMessage t2Req = Authorized(
            "/api/v1/analytics/metrics/actions?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&segment=vip_filtered",
            "t2", "metrics");
        using HttpResponseMessage t2Resp = await _client.SendAsync(t2Req);
        Assert.Equal(HttpStatusCode.OK, t2Resp.StatusCode);
        using JsonDocument t2Doc = JsonDocument.Parse(await t2Resp.Content.ReadAsStringAsync());
        Assert.Equal("1", t2Doc.RootElement.GetProperty("value").GetString());
    }

    [Fact]
    public async Task ApproxDistinctAndTDigestExecuteAccuratelyOnRawRollupAndHybridWindows()
    {
        // Aligned whole-hour range uses rollup!
        const string aligned = "from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&accuracy=approximate";
        using HttpRequestMessage usersReq = Authorized($"/api/v1/analytics/metrics/uniq_users?{aligned}", "t1", "metrics");
        using HttpResponseMessage usersResp = await _client.SendAsync(usersReq);
        Assert.Equal(HttpStatusCode.OK, usersResp.StatusCode);
        using JsonDocument usersDoc = JsonDocument.Parse(await usersResp.Content.ReadAsStringAsync());
        Assert.Equal("rollup", usersDoc.RootElement.GetProperty("source").GetString());
        Assert.Equal("3", usersDoc.RootElement.GetProperty("value").GetString());

        using HttpRequestMessage tdReq = Authorized($"/api/v1/analytics/metrics/td_p50?{aligned}", "t1", "metrics");
        using HttpResponseMessage tdResp = await _client.SendAsync(tdReq);
        Assert.Equal(HttpStatusCode.OK, tdResp.StatusCode);
        using JsonDocument tdDoc = JsonDocument.Parse(await tdResp.Content.ReadAsStringAsync());
        Assert.Equal("rollup", tdDoc.RootElement.GetProperty("source").GetString());
        double p50Val = double.Parse(tdDoc.RootElement.GetProperty("value").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(p50Val, 150d, 350d);

        using HttpRequestMessage qApproxReq = Authorized($"/api/v1/analytics/metrics/q_p95_approx?{aligned}", "t1", "metrics");
        using HttpResponseMessage qApproxResp = await _client.SendAsync(qApproxReq);
        Assert.Equal(HttpStatusCode.OK, qApproxResp.StatusCode);
        using JsonDocument qApproxDoc = JsonDocument.Parse(await qApproxResp.Content.ReadAsStringAsync());
        Assert.Equal("rollup", qApproxDoc.RootElement.GetProperty("source").GetString());

        // Hybrid range spans partial minutes inside rollup boundaries!
        const string hybrid = "from=2090-06-15T00:15:00Z&to=2090-06-15T02:45:00Z&accuracy=approximate";
        using HttpRequestMessage hybridReq = Authorized($"/api/v1/analytics/metrics/uniq_lat?{hybrid}", "t1", "metrics");
        using HttpResponseMessage hybridResp = await _client.SendAsync(hybridReq);
        Assert.Equal(HttpStatusCode.OK, hybridResp.StatusCode);
        using JsonDocument hybridDoc = JsonDocument.Parse(await hybridResp.Content.ReadAsStringAsync());
        Assert.Equal("hybrid", hybridDoc.RootElement.GetProperty("source").GetString());
        Assert.Equal("4", hybridDoc.RootElement.GetProperty("value").GetString());
    }

    [Fact]
    public async Task PeriodComparisonsComputeExactDeltasIsolateCacheKeysAndHandleZeroBaselines()
    {
        // Metrics compare=previous_period (4 current vs 2 previous -> delta +2, +100%)
        using HttpRequestMessage ppReq = Authorized(
            "/api/v1/analytics/metrics/actions?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&compare=previous_period",
            "t1", "metrics");
        using HttpResponseMessage ppResp = await _client.SendAsync(ppReq);
        Assert.Equal(HttpStatusCode.OK, ppResp.StatusCode);
        Assert.Equal("MISS", Assert.Single(ppResp.Headers.GetValues("X-Nealytics-Cache")));
        using JsonDocument ppDoc = JsonDocument.Parse(await ppResp.Content.ReadAsStringAsync());
        Assert.Equal("4", ppDoc.RootElement.GetProperty("value").GetString());
        Assert.Equal("2", ppDoc.RootElement.GetProperty("previousValue").GetString());
        Assert.Equal("2", ppDoc.RootElement.GetProperty("delta").GetString());
        Assert.Equal("100", ppDoc.RootElement.GetProperty("deltaPercent").GetString());
        Assert.Equal("previous_period", ppDoc.RootElement.GetProperty("compare").GetString());

        // Same URL hits cache, while compare=previous_week misses cache and yields 1 previous -> +3, +300%!
        using HttpResponseMessage ppHit = await _client.SendAsync(Authorized(
            "/api/v1/analytics/metrics/actions?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&compare=previous_period",
            "t1", "metrics"));
        Assert.Equal("HIT", Assert.Single(ppHit.Headers.GetValues("X-Nealytics-Cache")));

        using HttpResponseMessage pwResp = await _client.SendAsync(Authorized(
            "/api/v1/analytics/metrics/actions?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&compare=previous_week",
            "t1", "metrics"));
        Assert.Equal("MISS", Assert.Single(pwResp.Headers.GetValues("X-Nealytics-Cache")));
        using JsonDocument pwDoc = JsonDocument.Parse(await pwResp.Content.ReadAsStringAsync());
        Assert.Equal("1", pwDoc.RootElement.GetProperty("previousValue").GetString());
        Assert.Equal("3", pwDoc.RootElement.GetProperty("delta").GetString());
        Assert.Equal("300", pwDoc.RootElement.GetProperty("deltaPercent").GetString());

        // compare=previous_year (4 current vs 4 previous -> delta 0, 0%)
        using HttpResponseMessage pyResp = await _client.SendAsync(Authorized(
            "/api/v1/analytics/metrics/actions?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&compare=previous_year",
            "t1", "metrics"));
        using JsonDocument pyDoc = JsonDocument.Parse(await pyResp.Content.ReadAsStringAsync());
        Assert.Equal("4", pyDoc.RootElement.GetProperty("previousValue").GetString());
        Assert.Equal("0", pyDoc.RootElement.GetProperty("delta").GetString());
        Assert.Equal("0", pyDoc.RootElement.GetProperty("deltaPercent").GetString());

        // Zero baseline -> delta="0", deltaPercent omitted!
        using HttpResponseMessage zeroResp = await _client.SendAsync(Authorized(
            "/api/v1/analytics/metrics/absent_actions?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&compare=previous_period",
            "t1", "metrics"));
        using JsonDocument zeroDoc = JsonDocument.Parse(await zeroResp.Content.ReadAsStringAsync());
        Assert.Equal("0", zeroDoc.RootElement.GetProperty("delta").GetString());
        Assert.False(zeroDoc.RootElement.TryGetProperty("deltaPercent", out _));

        // TimeSeries comparison.
        using HttpResponseMessage tsResp = await _client.SendAsync(Authorized(
            "/api/v1/analytics/timeseries?interval=hour&eventType=action&from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&compare=previous_period",
            "t1", "timeseries"));
        Assert.Equal(HttpStatusCode.OK, tsResp.StatusCode);
        using JsonDocument tsDoc = JsonDocument.Parse(await tsResp.Content.ReadAsStringAsync());
        Assert.Equal(4, tsDoc.RootElement.GetProperty("totalCount").GetInt64());
        Assert.Equal(2, tsDoc.RootElement.GetProperty("previousTotalCount").GetInt64());
        Assert.Equal(2, tsDoc.RootElement.GetProperty("deltaCount").GetInt64());
        Assert.Equal("100", tsDoc.RootElement.GetProperty("deltaPercent").GetString());
        Assert.Equal(2, tsDoc.RootElement.GetProperty("previousPoints").GetArrayLength());

        // SavedReport scalar, table, and timeseries comparisons.
        using HttpResponseMessage scalarRep = await _client.SendAsync(Authorized(
            "/api/v1/analytics/reports/scalar_summary?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&compare=previous_week&accuracy=approximate",
            "t1", "reports"));
        Assert.Equal(HttpStatusCode.OK, scalarRep.StatusCode);
        using JsonDocument scalarDoc = JsonDocument.Parse(await scalarRep.Content.ReadAsStringAsync());
        Assert.Equal("1", scalarDoc.RootElement.GetProperty("fields")[0].GetProperty("previousValue").GetString());
        Assert.Equal("300", scalarDoc.RootElement.GetProperty("fields")[0].GetProperty("deltaPercent").GetString());
        Assert.Equal("1", scalarDoc.RootElement.GetProperty("fields")[1].GetProperty("previousValue").GetString());
        Assert.Equal("2", scalarDoc.RootElement.GetProperty("fields")[1].GetProperty("delta").GetString());

        using HttpResponseMessage tableRep = await _client.SendAsync(Authorized(
            "/api/v1/analytics/reports/by_plan?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&compare=previous_period",
            "t1", "reports"));
        Assert.Equal(HttpStatusCode.OK, tableRep.StatusCode);
        using JsonDocument tableDoc = JsonDocument.Parse(await tableRep.Content.ReadAsStringAsync());
        JsonElement proRow = tableDoc.RootElement.GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("groups")[0].GetProperty("value").GetString() == "pro");
        Assert.Equal("2", proRow.GetProperty("fields")[0].GetProperty("value").GetString());
        Assert.Equal("1", proRow.GetProperty("fields")[0].GetProperty("previousValue").GetString());
        Assert.Equal("100", proRow.GetProperty("fields")[0].GetProperty("deltaPercent").GetString());

        using HttpResponseMessage seriesRep = await _client.SendAsync(Authorized(
            "/api/v1/analytics/reports/hourly_series?from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z&compare=previous_year",
            "t1", "reports"));
        Assert.Equal(HttpStatusCode.OK, seriesRep.StatusCode);
        using JsonDocument seriesDoc = JsonDocument.Parse(await seriesRep.Content.ReadAsStringAsync());
        JsonElement hourOne = seriesDoc.RootElement.GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("bucket").GetDateTime() == new DateTime(2090, 6, 15, 1, 0, 0, DateTimeKind.Utc));
        Assert.Equal("2", hourOne.GetProperty("fields")[0].GetProperty("value").GetString());
        Assert.Equal("2", hourOne.GetProperty("fields")[0].GetProperty("previousValue").GetString());
        Assert.Equal("0", hourOne.GetProperty("fields")[0].GetProperty("delta").GetString());
    }

    private HttpRequestMessage Authorized(string path, string tenant, string scope)
    {
        var token = new JwtSecurityToken(
            claims: [new Claim("project_id", _project), new Claim("scope", scope), new Claim("tenant_id", tenant)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!")), SecurityAlgorithms.HmacSha256));
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return request;
    }

    private sealed class Factory : TestWebApplicationFactory
    {
        private readonly TelemetryEngineOptions _declared;
        private readonly string _directory;

        public Factory(TelemetryEngineOptions declared)
        {
            _declared = declared;
            _directory = Environment.GetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory")!;
            UseKestrel(0);
            ClientOptions.AllowAutoRedirect = false;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                DimensionRegistry dimensions = new(_declared);
                MeasureRegistry measures = new(_declared, dimensions);
                TenantAttributeRegistry attributes = new(_declared);
                ComputedDimensionRegistry computed = new(_declared, dimensions, measures);
                QueryColumns columns = new(dimensions, attributes);
                QueryColumns analytics = new(dimensions, attributes, computed);
                NamedMetricRegistry metrics = new(_declared, measures, analytics);
                EventSegmentRegistry segments = new(_declared, analytics, measures);
                SavedReportRegistry reports = new(_declared, metrics, segments);
                RollupRegistry rollups = new(_declared, dimensions, measures, attributes);

                services.AddSingleton(dimensions);
                services.AddSingleton(measures);
                services.AddSingleton(attributes);
                services.AddSingleton(computed);
                services.AddSingleton(columns);
                services.AddSingleton(new AnalyticsColumns(analytics));
                services.AddSingleton(metrics);
                services.AddSingleton(segments);
                services.AddSingleton(reports);
                services.AddSingleton(rollups);
                services.PostConfigure<TelemetryEngineOptions>(options =>
                {
                    options.ReadScopeClaim = "scope";
                    options.EnableAnalyticsRollupPlanning = _declared.EnableAnalyticsRollupPlanning;
                    options.AnalyticsRollupSourceIsAppendOnly = _declared.AnalyticsRollupSourceIsAppendOnly;
                    options.RetentionDays = _declared.RetentionDays;
                    options.EnableQueryResultCache = _declared.EnableQueryResultCache;
                    options.Dimensions = _declared.Dimensions;
                    options.Measures = _declared.Measures;
                    options.Rollups = _declared.Rollups;
                });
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
            await base.DisposeAsync();
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }
    }
}
