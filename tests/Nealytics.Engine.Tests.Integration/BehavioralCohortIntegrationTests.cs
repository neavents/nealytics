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
public sealed class BehavioralCohortIntegrationTests : IAsyncLifetime
{
    private readonly string _project = "c10_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _otherProject = "c10o_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private Factory _factory = null!;
    private HttpClient _client = null!;
    private string Amount => "c10_amt_" + _suffix;
    private string Currency => "c10_cur_" + _suffix;
    private string RollupName => "c10_hr_" + _suffix;

    public async Task InitializeAsync()
    {
        await ClickHouseTestSupport.ExecuteAsync(
            $"ALTER TABLE nealytics_core.global_events"
            + $" ADD COLUMN {Amount} Nullable(Float64),"
            + $" ADD COLUMN {Currency} LowCardinality(String) DEFAULT ''");
        await ClickHouseTestSupport.ExecuteAsync(TenantAttributeRegistry.BuildTableDdl(""));
        await ClickHouseTestSupport.ExecuteAsync(
            $"INSERT INTO nealytics_core.tenant_attributes VALUES"
            + $" ('{_project}','tier','t1','enterprise',now64(3)),"
            + $" ('{_project}','tier','t2','enterprise',now64(3))");

        // Current query window: 2090-06-15T00:00Z .. 2090-06-15T04:00Z
        // Cohort lookback: anchored to `to` (2090-06-15T04:00Z).
        // Actors:
        // - u1 (tenant t1): anonymous s0_a -> links to mid m1 -> links to u1 (2 hops!).
        //   Has 2 purchases of 60 USD (=120 >= 100, >= 2 purchases across 2 distinct days!) and NO refund.
        //   Anonymous s0_a ALSO has a 'view' inside 2090-06-15T01:00Z which MUST match via 2-hop stitching!
        // - u2 (tenant t1): 3 purchases totaling 200 USD, BUT refunded inside window -> excluded by Exclude clause!
        // - u3 (tenant t1): only 1 purchase of 200 USD -> fails count >= 2!
        // - u1 (tenant t2): same user_id in DIFFERENT tenant t2 with only 1 purchase -> must NOT merge with t1!
        // - u1 (_otherProject, tenant t1): in DIFFERENT project -> must NOT leak!
        string EventRow(string project, string tenant, string sid, string? uid, string type, string time, string? amtSql = null, string cur = "USD", string country = "US") =>
            $"(generateUUIDv4(),'{project}','{tenant}','{sid}',{(uid is null ? "NULL" : $"'{uid}'")},'{type}','normal','{country}','/p','{time}',{amtSql ?? "NULL"},'{cur}')";

        string[] rows =
        [
            // 2-hop identity links for u1 in t1: s0_a -> m1 -> u1 (in real global_events session_id links to user_id!)
            EventRow(_project, "t1", "s0_a", "m1", "identify", "2090-06-10 01:00:00.000"),
            EventRow(_project, "t1", "m1", "u1", "identify", "2090-06-10 02:00:00.000"),

            // u1 behavioral events across 2 distinct days inside 30d lookback:
            EventRow(_project, "t1", "s0_a", null, "purchase", "2090-06-12 10:00:00.000", "60", "USD", "US"),
            EventRow(_project, "t1", "s1_u1", "u1", "purchase", "2090-06-14 10:00:00.000", "60", "USD", "US"),
            // u1 target events in current window (one anonymous on s0_a, one identified u1)
            EventRow(_project, "t1", "s0_a", null, "view", "2090-06-15 01:00:00.000", null, "USD", "US"),
            EventRow(_project, "t1", "s1_u1", "u1", "checkout", "2090-06-15 02:00:00.000", "60", "USD", "US"),
            // u1 event in previous_period (2090-06-14T20:00Z .. 2090-06-15T00:00Z) where anchor prevTo = 2090-06-15T00:00Z still sees both purchases!
            EventRow(_project, "t1", "s1_u1", "u1", "view", "2090-06-14 21:00:00.000", null, "USD", "US"),

            // u2 in t1: meets include, hits Exclude (refund)
            EventRow(_project, "t1", "s_u2", "u2", "purchase", "2090-06-13 10:00:00.000", "100", "USD", "GB"),
            EventRow(_project, "t1", "s_u2", "u2", "purchase", "2090-06-14 10:00:00.000", "100", "USD", "GB"),
            EventRow(_project, "t1", "s_u2", "u2", "refund", "2090-06-14 12:00:00.000", null, "USD", "GB"),
            EventRow(_project, "t1", "s_u2", "u2", "view", "2090-06-15 01:30:00.000", null, "USD", "GB"),

            // u3 in t1: fails count >= 2
            EventRow(_project, "t1", "s_u3", "u3", "purchase", "2090-06-14 15:00:00.000", "250", "USD", "DE"),
            EventRow(_project, "t1", "s_u3", "u3", "view", "2090-06-15 03:00:00.000", null, "USD", "DE"),

            // Tenant t2 (same user_id 'u1', only 1 purchase) & _otherProject (same user_id 'u1', meets include in other project!)
            EventRow(_project, "t2", "s_t2", "u1", "purchase", "2090-06-14 11:00:00.000", "200", "USD", "FR"),
            EventRow(_project, "t2", "s_t2", "u1", "view", "2090-06-15 01:15:00.000", null, "USD", "FR"),
            EventRow(_otherProject, "t1", "s_op1", "u1", "purchase", "2090-06-13 09:00:00.000", "100", "USD", "CA"),
            EventRow(_otherProject, "t1", "s_op2", "u1", "purchase", "2090-06-14 09:00:00.000", "100", "USD", "CA"),
            EventRow(_otherProject, "t1", "s_op2", "u1", "view", "2090-06-15 01:45:00.000", null, "USD", "CA"),
        ];

        await ClickHouseTestSupport.ExecuteAsync(
            $"INSERT INTO nealytics_core.global_events"
            + $" (event_id,project_id,tenant_id,session_id,user_id,event_type,traffic_class,country,page_path,timestamp,{Amount},{Currency}) VALUES "
            + string.Join(',', rows));

        TelemetryEngineOptions options = new()
        {
            AliasEventType = "identify",
            EnableAnalyticsRollupPlanning = true,
            AnalyticsRollupSourceIsAppendOnly = true,
            RetentionDays = 36_500,
            Dimensions = [new() { Name = Currency, Type = "LowCardinality" }],
            Measures =
            [
                new()
                {
                    Name = Amount,
                    Type = "Float64",
                    Aggregations = "sum,avg,min,max,count",
                    UnitDimension = Currency,
                },
            ],
            TenantAttributes = [new() { Name = "tier" }],
            NamedMetrics =
            [
                new() { Name = "views", Aggregation = "count", EventType = "view" },
                new() { Name = "all_events", Aggregation = "count" },
            ],
            ActorCohorts =
            [
                new()
                {
                    Name = "loyal_usd_buyers",
                    Include =
                    [
                        new() { EventType = "purchase", WindowDays = 10, Aggregation = "count", Operator = ">=", Threshold = 2 },
                        new() { EventType = "purchase", WindowDays = 10, Aggregation = "distinct_days", Operator = ">=", Threshold = 2 },
                        new()
                        {
                            EventType = "purchase",
                            WindowDays = 10,
                            Aggregation = "sum",
                            Measure = Amount,
                            Operator = ">=",
                            Threshold = 120,
                            Filters = [$"{Currency}:USD"],
                        },
                    ],
                    Exclude =
                    [
                        new() { EventType = "refund", WindowDays = 10, Aggregation = "count", Operator = ">=", Threshold = 1 },
                    ],
                },
            ],
            SavedReports =
            [
                new()
                {
                    Name = "loyal_views",
                    Cohort = "loyal_usd_buyers",
                    Fields = [new() { Name = "v", Metric = "views" }],
                },
            ],
            Rollups =
            [
                new()
                {
                    Name = RollupName,
                    Grain = "hour",
                    Dimensions = "country",
                },
            ],
        };

        _factory = new Factory(options);
        _client = _factory.CreateClient();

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
        await ClickHouseTestSupport.DeleteProjectsAsync(_project, _otherProject);
        await ClickHouseTestSupport.ExecuteAsync($"DROP VIEW IF EXISTS nealytics_core.rollup_{RollupName}_mv");
        await ClickHouseTestSupport.ExecuteAsync($"DROP TABLE IF EXISTS nealytics_core.rollup_{RollupName}");
        await ClickHouseTestSupport.ExecuteAsync($"DELETE FROM nealytics_core.tenant_attributes WHERE project_id = '{_project}'");
        await ClickHouseTestSupport.ExecuteAsync(
            $"ALTER TABLE nealytics_core.global_events"
            + $" DROP COLUMN IF EXISTS {Amount},"
            + $" DROP COLUMN IF EXISTS {Currency}");
    }

    [Fact]
    public async Task BehavioralCohortExecutesTwoHopStitchedIncludeExcludeAndComparisonAccurately()
    {
        const string window = "from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z";

        // 1. Named metric with ?cohort=loyal_usd_buyers: u1 (anonymous view + checkout) = 2 events, u1 views = 1 (vs 3 without cohort: u1, u2, u3!)
        using HttpResponseMessage viewsResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/views?{window}&cohort=loyal_usd_buyers", "t1", "metrics"));
        Assert.Equal(HttpStatusCode.OK, viewsResp.StatusCode);
        using JsonDocument viewsDoc = JsonDocument.Parse(await viewsResp.Content.ReadAsStringAsync());
        Assert.Equal("1", viewsDoc.RootElement.GetProperty("value").GetString());
        Assert.Equal("raw", viewsDoc.RootElement.GetProperty("source").GetString());

        // 2. Compare=previous_period keeps point-in-time cohort anchor: u1 view at 2090-06-14T21:00Z matches (delta = 0).
        using HttpResponseMessage cmpResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/views?{window}&cohort=loyal_usd_buyers&compare=previous_period", "t1", "metrics"));
        Assert.Equal(HttpStatusCode.OK, cmpResp.StatusCode);
        using JsonDocument cmpDoc = JsonDocument.Parse(await cmpResp.Content.ReadAsStringAsync());
        Assert.Equal("1", cmpDoc.RootElement.GetProperty("value").GetString());
        Assert.Equal("1", cmpDoc.RootElement.GetProperty("previousValue").GetString());
        Assert.Equal("0", cmpDoc.RootElement.GetProperty("delta").GetString());

        // 3. SavedReport inheriting configured Cohort returns 1 view without needing ?cohort= in URL.
        using HttpResponseMessage repResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/reports/loyal_views?{window}", "t1", "reports"));
        Assert.Equal(HttpStatusCode.OK, repResp.StatusCode);
        using JsonDocument repDoc = JsonDocument.Parse(await repResp.Content.ReadAsStringAsync());
        Assert.Equal("1", repDoc.RootElement.GetProperty("fields")[0].GetProperty("value").GetString());

        // 4. TenantSet scope across t1 & t2 must still isolate each tenant's own behavior (t2 u1 is NOT promoted by t1 u1!).
        using HttpResponseMessage tsResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/views?{window}&cohort=loyal_usd_buyers", "", "metrics", tenantSet: "tier:enterprise"));
        Assert.Equal(HttpStatusCode.OK, tsResp.StatusCode);
        using JsonDocument tsDoc = JsonDocument.Parse(await tsResp.Content.ReadAsStringAsync());
        Assert.Equal("1", tsDoc.RootElement.GetProperty("value").GetString());

        // 5. Other endpoints (timeseries, breakdown, pivot, funnel, retention, active, distribution, explain, schema):
        using HttpResponseMessage brResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/breakdown?groupBy=country&metric=events&{window}&cohort=loyal_usd_buyers", "t1", "breakdown"));
        Assert.Equal(HttpStatusCode.OK, brResp.StatusCode);
        using JsonDocument brDoc = JsonDocument.Parse(await brResp.Content.ReadAsStringAsync());
        Assert.Equal("raw", brDoc.RootElement.GetProperty("source").GetString());
        Assert.Equal(2d, brDoc.RootElement.GetProperty("total").GetDouble());

        using HttpResponseMessage pvResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/pivot?groupBy=country&metric=events&{window}&cohort=loyal_usd_buyers", "t1", "pivot"));
        Assert.Equal(HttpStatusCode.OK, pvResp.StatusCode);
        using JsonDocument pvDoc = JsonDocument.Parse(await pvResp.Content.ReadAsStringAsync());
        Assert.Equal("raw", pvDoc.RootElement.GetProperty("source").GetString());
        Assert.Equal(2d, pvDoc.RootElement.GetProperty("totals")[0].GetDouble());

        using HttpResponseMessage tsSeriesResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/timeseries?interval=hour&{window}&cohort=loyal_usd_buyers&compare=previous_period", "t1", "timeseries"));
        Assert.Equal(HttpStatusCode.OK, tsSeriesResp.StatusCode);
        using JsonDocument tsSeriesDoc = JsonDocument.Parse(await tsSeriesResp.Content.ReadAsStringAsync());
        Assert.Equal(2, tsSeriesDoc.RootElement.GetProperty("totalCount").GetInt64());

        using HttpResponseMessage funResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/funnel?step=view&step=checkout&grain=identities&windowSeconds=7200&{window}&cohort=loyal_usd_buyers", "t1", "funnel"));
        Assert.Equal(HttpStatusCode.OK, funResp.StatusCode);
        using JsonDocument funDoc = JsonDocument.Parse(await funResp.Content.ReadAsStringAsync());
        Assert.Equal(1, funDoc.RootElement.GetProperty("steps")[0].GetProperty("count").GetInt64());
        Assert.Equal(1, funDoc.RootElement.GetProperty("steps")[1].GetProperty("count").GetInt64());

        using HttpResponseMessage retResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/retention?period=day&by=identities&{window}&cohort=loyal_usd_buyers", "t1", "retention"));
        Assert.Equal(HttpStatusCode.OK, retResp.StatusCode);

        using HttpResponseMessage actResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/active?interval=day&{window}&cohort=loyal_usd_buyers", "t1", "active"));
        Assert.Equal(HttpStatusCode.OK, actResp.StatusCode);

        using HttpResponseMessage distResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/distribution?of={Amount}&filter={Currency}:USD&{window}&cohort=loyal_usd_buyers", "t1", "distribution"));
        Assert.Equal(HttpStatusCode.OK, distResp.StatusCode);

        using HttpResponseMessage expResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/metrics/views/explain?{window}&cohort=loyal_usd_buyers", "t1", "metrics plans", role: "admin"));
        Assert.Equal(HttpStatusCode.OK, expResp.StatusCode);
        using JsonDocument expDoc = JsonDocument.Parse(await expResp.Content.ReadAsStringAsync());
        Assert.Equal("raw", expDoc.RootElement.GetProperty("source").GetString());

        using HttpResponseMessage schResp = await _client.SendAsync(
            Authorized("/api/v1/schema", "t1", "schema"));
        Assert.Equal(HttpStatusCode.OK, schResp.StatusCode);
        using JsonDocument schDoc = JsonDocument.Parse(await schResp.Content.ReadAsStringAsync());
        Assert.Equal("loyal_usd_buyers", schDoc.RootElement.GetProperty("actorCohorts")[0].GetProperty("name").GetString());
    }

    private HttpRequestMessage Authorized(string url, string tenantId, string scope, string? project = null, string? tenantSet = null, string? role = null)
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
        if (!string.IsNullOrEmpty(role))
        {
            claims.Add(new("role", role));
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

        public Factory(TelemetryEngineOptions declared)
        {
            _declared = declared;
            _directory = Path.Combine(Path.GetTempPath(), $"nealytics_c10_wal_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:WriteAheadLogDirectory", _directory);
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
                ActorCohortRegistry cohorts = new(_declared, analytics, measures);
                SavedReportRegistry reports = new(_declared, metrics, segments, cohorts);
                RollupRegistry rollups = new(_declared, dimensions, measures, attributes);

                AnalyticsColumns analyticsColumns = new(analytics);
                ProjectContext baselineProject = new(
                    null, dimensions, measures, attributes, computed, columns, analyticsColumns, metrics, segments, reports, rollups, cohorts);
                services.AddSingleton(dimensions);
                services.AddSingleton(measures);
                services.AddSingleton(attributes);
                services.AddSingleton(computed);
                services.AddSingleton(columns);
                services.AddSingleton(analyticsColumns);
                services.AddSingleton(metrics);
                services.AddSingleton(segments);
                services.AddSingleton(cohorts);
                services.AddSingleton(reports);
                services.AddSingleton(rollups);
                services.AddSingleton(new ProjectCatalog(_declared, baselineProject));
                services.PostConfigure<TelemetryEngineOptions>(options =>
                {
                    options.AliasEventType = _declared.AliasEventType;
                    options.ReadScopeClaim = "scope";
                    options.EnableAnalyticsRollupPlanning = _declared.EnableAnalyticsRollupPlanning;
                    options.AnalyticsRollupSourceIsAppendOnly = _declared.AnalyticsRollupSourceIsAppendOnly;
                    options.RetentionDays = _declared.RetentionDays;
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
