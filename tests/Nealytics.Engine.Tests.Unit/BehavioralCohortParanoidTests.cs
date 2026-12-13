using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.GetActiveUsers;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetDistribution;
using Nealytics.Engine.Features.GetEventTimeSeries;
using Nealytics.Engine.Features.GetFunnel;
using Nealytics.Engine.Features.GetNamedMetric;
using Nealytics.Engine.Features.GetPivot;
using Nealytics.Engine.Features.GetRetention;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Features.GetSchema;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Unit;

public sealed class BehavioralCohortParanoidTests
{
    private static readonly DateTime Now = new(2090, 6, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ReadIdentity Identity = new() { ProjectId = "p1", TenantId = "t1" };

    private static (
        TelemetryEngineOptions Options,
        DimensionRegistry Dimensions,
        MeasureRegistry Measures,
        TenantAttributeRegistry TenantAttributes,
        QueryColumns Columns,
        ActorCohortRegistry Cohorts,
        NamedMetricRegistry Metrics,
        EventSegmentRegistry Segments,
        SavedReportRegistry Reports,
        RollupRegistry Rollups) BuildEnvironment(Action<TelemetryEngineOptions>? configure = null)
    {
        TelemetryEngineOptions options = new()
        {
            AliasEventType = "identify",
            EnableAnalyticsRollupPlanning = true,
            AnalyticsRollupSourceIsAppendOnly = true,
            RetentionDays = 365,
            Dimensions =
            [
                new() { Name = "plan", Type = "LowCardinality" },
                new() { Name = "currency", Type = "LowCardinality" },
            ],
            Measures =
            [
                new()
                {
                    Name = "revenue",
                    Type = "Float64",
                    Aggregations = "sum,avg,min,max,count",
                    UnitDimension = "currency",
                },
                new()
                {
                    Name = "duration_ms",
                    Type = "UInt32",
                    Aggregations = "sum,avg,min,max,count",
                },
            ],
            TenantAttributes = [new() { Name = "tier" }],
            NamedMetrics =
            [
                new() { Name = "purchases", Aggregation = "count", EventType = "purchase" },
            ],
            ActorCohorts =
            [
                new()
                {
                    Name = "power_buyers",
                    Include =
                    [
                        new() { EventType = "purchase", WindowDays = 30, Aggregation = "count", Operator = ">=", Threshold = 3 },
                        new() { EventType = "session_ping", WindowDays = 14, Aggregation = "distinct_days", Operator = ">", Threshold = 1 },
                        new()
                        {
                            EventType = "purchase",
                            WindowDays = 7,
                            Aggregation = "sum",
                            Measure = "revenue",
                            Operator = ">=",
                            Threshold = 100,
                            Filters = ["currency:USD", "plan:pro"],
                        },
                    ],
                    Exclude =
                    [
                        new() { EventType = "refund", WindowDays = 7, Aggregation = "count", Operator = ">=", Threshold = 1 },
                    ],
                },
                new()
                {
                    Name = "session_engagers",
                    ActorKey = "session_id",
                    StitchIdentity = false,
                    Include =
                    [
                        new() { EventType = "click", WindowDays = 1, Aggregation = "avg", Measure = "duration_ms", Operator = ">=", Threshold = 50 },
                    ],
                },
                new()
                {
                    Name = "object_watchers",
                    ActorKey = "object_id",
                    Include =
                    [
                        new() { EventType = "view", WindowDays = 90, Aggregation = "max", Measure = "duration_ms", Operator = "<=", Threshold = 5000 },
                    ],
                },
            ],
            SavedReports =
            [
                new()
                {
                    Name = "cohort_report",
                    Cohort = "power_buyers",
                    Fields = [new() { Name = "cnt", Metric = "purchases" }],
                },
            ],
            Rollups =
            [
                new()
                {
                    Name = "hourly_roll",
                    Grain = "hour",
                    EventTypes = "purchase",
                    Dimensions = "plan,country",
                    Measures = "duration_ms:sum",
                },
            ],
        };
        configure?.Invoke(options);

        DimensionRegistry d = new(options);
        MeasureRegistry m = new(options, d);
        TenantAttributeRegistry ta = new(options);
        ComputedDimensionRegistry c = new(options, d, m);
        QueryColumns cols = new(d, ta, c);
        ActorCohortRegistry cohorts = new(options, cols, m);
        NamedMetricRegistry metrics = new(options, m, cols);
        EventSegmentRegistry segments = new(options, cols, m);
        SavedReportRegistry reports = new(options, metrics, segments, cohorts);
        RollupRegistry rollups = new(options, d, m, ta);
        foreach (Rollup r in rollups.Declared)
        {
            rollups.MarkRoutable(r);
        }
        return (options, d, m, ta, cols, cohorts, metrics, segments, reports, rollups);
    }

    [Fact]
    public void ActorCohortRegistryValidatesAllBoundsAndRejectsInvalidDeclarations()
    {
        var env = BuildEnvironment();
        Assert.True(env.Cohorts.Enabled);
        Assert.Equal(3, env.Cohorts.Declared.Count);
        Assert.NotNull(env.Cohorts.Find("power_buyers"));
        Assert.Null(env.Cohorts.Find(null));
        Assert.Null(env.Cohorts.Find("missing"));

        static TelemetryEngineOptions BaseWith(params ActorCohortOptions[] items) => new()
        {
            Dimensions = [new() { Name = "currency", Type = "LowCardinality" }],
            Measures =
            [
                new() { Name = "revenue", Type = "Float64", Aggregations = "sum,avg", UnitDimension = "currency" },
                new() { Name = "score", Type = "Int64", Aggregations = "sum" },
            ],
            TenantAttributes = [new() { Name = "tier" }],
            ActorCohorts = [.. items],
        };

        static void AssertRejected(TelemetryEngineOptions opts, string expectedFragment)
        {
            DimensionRegistry d = new(opts);
            MeasureRegistry m = new(opts, d);
            QueryColumns c = new(d, new TenantAttributeRegistry(opts));
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => new ActorCohortRegistry(opts, c, m));
            Assert.Contains(expectedFragment, ex.Message);
        }

        AssertRejected(new TelemetryEngineOptions { MaxActorCohorts = 0 }, "MaxActorCohorts");
        AssertRejected(new TelemetryEngineOptions { MaxActorCohorts = 129 }, "MaxActorCohorts");

        TelemetryEngineOptions tooMany = BaseWith();
        tooMany.MaxActorCohorts = 1;
        tooMany.ActorCohorts =
        [
            new() { Name = "a", Include = [new() { EventType = "e" }] },
            new() { Name = "b", Include = [new() { EventType = "e" }] },
        ];
        AssertRejected(tooMany, "exceeds MaxActorCohorts");

        TelemetryEngineOptions nullEntry = BaseWith();
        nullEntry.ActorCohorts.Add(null!);
        AssertRejected(nullEntry, "declaration is null");

        AssertRejected(BaseWith(new ActorCohortOptions { Name = "BadName", Include = [new() { EventType = "e" }] }), "name must match");
        AssertRejected(BaseWith(
            new ActorCohortOptions { Name = "dup", Include = [new() { EventType = "e" }] },
            new ActorCohortOptions { Name = "dup", Include = [new() { EventType = "e" }] }), "duplicated");
        AssertRejected(BaseWith(new ActorCohortOptions { Name = "c1", ActorKey = "device_id", Include = [new() { EventType = "e" }] }), "actorKey must be");
        AssertRejected(BaseWith(new ActorCohortOptions { Name = "c1" }), "between 1 and 8");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [.. Enumerable.Range(0, 9).Select(_ => new ActorCohortClauseOptions { EventType = "e" })],
        }), "between 1 and 8");

        ActorCohortOptions withNullClause = new() { Name = "c1", Include = [null!] };
        AssertRejected(BaseWith(withNullClause), "clause is null");

        AssertRejected(BaseWith(new ActorCohortOptions { Name = "c1", Include = [new() { EventType = "" }] }), "eventType");
        AssertRejected(BaseWith(new ActorCohortOptions { Name = "c1", Include = [new() { EventType = "a\nb" }] }), "eventType");
        AssertRejected(BaseWith(new ActorCohortOptions { Name = "c1", Include = [new() { EventType = "e", WindowDays = 0 }] }), "windowDays");
        AssertRejected(BaseWith(new ActorCohortOptions { Name = "c1", Include = [new() { EventType = "e", WindowDays = 91 }] }), "windowDays");
        AssertRejected(BaseWith(new ActorCohortOptions { Name = "c1", Include = [new() { EventType = "e", Aggregation = "p95" }] }), "aggregation must be");
        AssertRejected(BaseWith(new ActorCohortOptions { Name = "c1", Include = [new() { EventType = "e", Operator = "LIKE" }] }), "operator must be");
        AssertRejected(BaseWith(new ActorCohortOptions { Name = "c1", Include = [new() { EventType = "e", Threshold = double.NaN }] }), "finite number");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [new() { EventType = "e", Filters = [.. Enumerable.Range(0, 17).Select(_ => "country:US")] }],
        }), "at most 16 filters");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [new() { EventType = "e", Filters = ["unknown_col:US"] }],
        }), "unknown_col");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [new() { EventType = "e", Filters = ["tenant.tier:gold"] }],
        }), "tenant attributes are not event fields");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [new() { EventType = "e", Aggregation = "count", Measure = "score" }],
        }), "measure must be empty");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [new() { EventType = "e", Aggregation = "distinct_days", Threshold = -1 }],
        }), "must not be negative");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [new() { EventType = "e", Aggregation = "sum", Measure = "" }],
        }), "measure is required");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [new() { EventType = "e", Aggregation = "sum", Measure = "missing" }],
        }), "measure is not declared");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [new() { EventType = "e", Aggregation = "min", Measure = "score" }],
        }), "does not support aggregation");
        AssertRejected(BaseWith(new ActorCohortOptions
        {
            Name = "c1",
            Include = [new() { EventType = "e", Aggregation = "sum", Measure = "revenue" }],
        }), "currency");

        TelemetryEngineOptions excludeOnlyDefaults = BaseWith(new ActorCohortOptions
        {
            Name = "ex_only",
            ActorKey = "   ",
            Include = null!,
            Exclude = [new() { EventType = "refund", Filters = null! }],
        });
        DimensionRegistry exD = new(excludeOnlyDefaults);
        ActorCohortRegistry exReg = new(excludeOnlyDefaults, new QueryColumns(exD), new MeasureRegistry(excludeOnlyDefaults, exD));
        Assert.Equal("user_id", Assert.Single(exReg.Declared).ActorKey);

        TelemetryEngineOptions nullListOpts = new() { ActorCohorts = null! };
        Assert.False(new ActorCohortRegistry(nullListOpts, new QueryColumns(new DimensionRegistry(nullListOpts)), new MeasureRegistry(nullListOpts, new DimensionRegistry(nullListOpts))).Enabled);

        TelemetryEngineOptions badReport = BaseWith(new ActorCohortOptions { Name = "ok", Include = [new() { EventType = "e" }] });
        badReport.NamedMetrics = [new() { Name = "ev", Aggregation = "count" }];
        badReport.SavedReports = [new() { Name = "r1", Cohort = "missing_cohort", Fields = [new() { Name = "c", Metric = "ev" }] }];
        DimensionRegistry rd = new(badReport);
        MeasureRegistry rm = new(badReport, rd);
        QueryColumns rc = new(rd);
        ActorCohortRegistry rCohorts = new(badReport, rc, rm);
        NamedMetricRegistry rMetrics = new(badReport, rm, rc);
        EventSegmentRegistry rSegments = new(badReport, rc, rm);
        InvalidOperationException reportEx = Assert.Throws<InvalidOperationException>(
            () => new SavedReportRegistry(badReport, rMetrics, rSegments, rCohorts));
        Assert.Contains("cohort is not declared", reportEx.Message);
    }

    [Fact]
    public void CohortClauseSqlGeneratesStitchedUnstitchedAndIsolatedSqlAndRollupsFallback()
    {
        var env = BuildEnvironment();
        ActorCohort power = env.Cohorts.Find("power_buyers")!;
        ActorCohort sess = env.Cohorts.Find("session_engagers")!;

        QueryScope stitchedScope = new()
        {
            ProjectId = "p1",
            TenantId = "t1",
            From = Now.AddDays(-7),
            To = Now,
            Filters = [],
            Cohort = power,
            AliasEventType = "identify",
        };
        List<KeyValuePair<string, object?>> p1 = ScopeClause.Parameters(stitchedScope);
        Assert.Contains(p1, k => k.Key == IdentityStitching.AliasParameter && (string?)k.Value == "identify");
        Assert.Contains(p1, k => k.Key == "cohort0From");
        Assert.Contains(p1, k => k.Key == "cohort3EventType" && (string?)k.Value == "refund");
        StringBuilder sql1 = new("SELECT count() FROM nealytics_core.global_events");
        ScopeClause.AppendRaw(sql1, stitchedScope, exclusiveEnd: true);
        string raw1 = sql1.ToString();
        Assert.Contains("coalesce(nullIf(user_id, ''), session_id) IN (WITH matched AS", raw1);
        Assert.Contains("coalesce(nullIf(user_id, ''), session_id) NOT IN (WITH matched AS", raw1);
        Assert.Contains("uniqExact(toDate(timestamp))", raw1);
        Assert.Contains("coalesce(sum(revenue), 0)", raw1);
        Assert.Contains("hop2.identity_id", raw1);

        QueryScope unstitchedScope = new()
        {
            ProjectId = "p1",
            TenantId = "",
            TenantSet = new() { Attribute = "tier", Value = "enterprise" },
            From = Now.AddHours(-2),
            To = Now,
            Filters = [],
            Cohort = sess,
        };
        StringBuilder sql2 = new("SELECT count() FROM nealytics_core.global_events");
        ScopeClause.AppendRaw(sql2, unstitchedScope);
        string raw2 = sql2.ToString();
        Assert.Contains("AND session_id != '' AND concat(toString(length(tenant_id)), ':', tenant_id, ':', session_id) IN (SELECT concat(toString(length(tenant_id)), ':', tenant_id, ':', session_id) FROM nealytics_core.global_events WHERE project_id = {projectId:String} AND tenant_id IN (", raw2);
        Assert.Contains("avgOrNull(duration_ms)", raw2);

        QueryScope tenantSetStitched = unstitchedScope with { Cohort = power, AliasEventType = "identify" };
        StringBuilder sql3 = new("SELECT count() FROM nealytics_core.global_events");
        ScopeClause.AppendRaw(sql3, tenantSetStitched);
        string raw3 = sql3.ToString();
        Assert.Contains("ON e.tenant_id = resolved.tenant_id AND e.session_id = resolved.anonymous_id", raw3);
        Assert.Contains("GROUP BY e_tenant_id, stitched_id", raw3);

        List<KeyValuePair<string, object?>> dupAlias = [new(IdentityStitching.AliasParameter, "identify")];
        CohortClauseSql.AddParameters(dupAlias, tenantSetStitched);
        Assert.Equal(1, dupAlias.Count(k => k.Key == IdentityStitching.AliasParameter));

        Assert.True(CohortClauseSql.TryResolve(env.Cohorts, "   ", Now, out ActorCohort? blankCohort, out _));
        Assert.Null(blankCohort);
        Assert.True(CohortClauseSql.TryValidateRange(null, new DateTime(1800, 1, 1, 0, 0, 0, DateTimeKind.Utc), out _));

        AnalyticsPlanner planner = new(env.Rollups, env.Dimensions, Options.Create(env.Options));
        AnalyticsPlan metricPlan = planner.Select(
            [env.Metrics.Find("purchases")!],
            stitchedScope with { From = Now.AddHours(-3), To = Now.AddHours(-1) },
            null,
            "auto",
            explain: true);
        Assert.Equal("raw", metricPlan.Source);
        Assert.Contains(metricPlan.Candidates, c => c.Reason == "The query filters by a behavioral actor cohort.");

        BreakdownRequestResult bRes = BreakdownRequestFactory.Create(
            "p1", "t1", "events", "country", "purchase", [],
            "2090-06-15T00:00:00Z", "2090-06-15T04:00:00Z", null, null, null, null, null,
            env.Columns, env.Measures, 100, 24, Now, null, env.Cohorts, "power_buyers", "identify");
        Assert.True(bRes.Success);
        Assert.Null(RollupPlanner.Select(bRes.Request, env.Rollups));

        PivotRequestResult pRes = PivotRequestFactory.Create(
            "p1", "t1", "country", ["events:purchase"], [],
            "2090-06-15T00:00:00Z", "2090-06-15T04:00:00Z", null, null, null, null, null, null,
            env.Columns, env.Measures, 100, 24, Now, null, env.Cohorts, "power_buyers", "identify");
        Assert.True(pRes.Success);
        Assert.Null(PivotRollupPlanner.Select(pRes.Request, env.Rollups));

        QueryScope funnelScope = new()
        {
            ProjectId = "p1",
            TenantId = "t1",
            To = Now,
            Cohort = env.Cohorts.Find("object_watchers"),
            AliasEventType = null,
        };
        StringBuilder funnelWhere = new();
        CohortClauseSql.AppendPredicates(funnelWhere, funnelScope);
        Assert.Contains("assumeNotNull(object_id) IN", funnelWhere.ToString());
        Assert.Contains("maxOrNull(duration_ms)", funnelWhere.ToString());
    }

    [Fact]
    public void RequestFactoriesAndRangeValidationRejectUnknownCohortsAndOutOfRangeLookbacks()
    {
        var env = BuildEnvironment();

        NamedMetricRequestResult badNamed = NamedMetricRequestFactory.Create(
            Identity, "purchases", "2090-06-15T00:00:00Z", "2090-06-15T04:00:00Z", null, [],
            env.Metrics, env.Columns, env.Measures, 24, Now, env.Segments, null,
            cohorts: env.Cohorts, cohort: "does_not_exist");
        Assert.Equal(400, badNamed.StatusCode);
        Assert.Contains("Unknown actor cohort", badNamed.Error);

        NamedMetricRequestResult oobCompare = NamedMetricRequestFactory.Create(
            Identity, "purchases", "1900-01-10T00:00:00Z", "1900-01-12T00:00:00Z", null, [],
            env.Metrics, env.Columns, env.Measures, 24, Now, env.Segments, null,
            compare: "previous_period", cohorts: env.Cohorts, cohort: "power_buyers", aliasEventType: "identify");
        Assert.Equal(400, oobCompare.StatusCode);
        Assert.Contains("1900", oobCompare.Error);

        Assert.False(CohortClauseSql.TryValidateRange(env.Cohorts.Find("power_buyers"), new DateTime(2300, 1, 1, 0, 0, 0, DateTimeKind.Utc), out string? highErr));
        Assert.Contains("1900 through 2299", highErr);

        SavedReportRequestResult reportDefaultCohort = SavedReportRequestFactory.Create(
            Identity, "cohort_report", "2090-06-15T00:00:00Z", "2090-06-15T04:00:00Z", null, [],
            env.Reports, env.Metrics, env.Segments, env.Columns, env.Measures, 24, Now,
            cohorts: env.Cohorts, cohort: null, aliasEventType: "identify");
        Assert.NotNull(reportDefaultCohort.Request);
        Assert.Equal("power_buyers", reportDefaultCohort.Request!.Scope.Cohort?.Name);
        Assert.Null(SavedReportRequestFactory.UnsupportedParameter(["cohort"]));

        EventTimeSeriesRequestResult tsBad = EventTimeSeriesRequestFactory.Create(
            "p1", "t1", null, "hour", "1900-01-05T00:00:00Z", "1900-01-10T00:00:00Z", null, null, null, null, [],
            env.Columns, env.Measures, 100, 24, Now, null, "previous_period", env.Cohorts, "power_buyers", "identify");
        Assert.False(tsBad.Success);
        Assert.Contains("1900", tsBad.ErrorMessage);

        EventTimeSeriesRequestResult tsBadCohort = EventTimeSeriesRequestFactory.Create(
            "p1", "t1", null, "hour", "2090-06-14T00:00:00Z", "2090-06-15T00:00:00Z", null, null, null, null, [],
            env.Columns, env.Measures, 100, 24, Now, null, null, env.Cohorts, "nope", "identify");
        Assert.False(tsBadCohort.Success);

        Assert.False(BreakdownRequestFactory.Create(
            "p1", "t1", "events", "country", null, [], null, null, null, null, null, null, null,
            env.Columns, env.Measures, 100, 24, Now, null, env.Cohorts, "nope").Success);
        Assert.False(PivotRequestFactory.Create(
            "p1", "t1", "country", ["events"], [], null, null, null, null, null, null, null, null,
            env.Columns, env.Measures, 100, 24, Now, null, env.Cohorts, "nope").Success);
        Assert.False(DistributionRequestFactory.Create(
            "p1", "t1", "duration_ms", null, [], null, null, null, null, null, null,
            env.Columns, env.Measures, 24, Now, null, env.Cohorts, "nope").Success);
        Assert.False(ActiveUsersRequestFactory.Create(
            "p1", "t1", null, "day", "user", null, null, null, null, null, null, [],
            env.Columns, env.Measures, 100, 24, Now, null, env.Cohorts, "nope").Success);
        Assert.False(RetentionRequestFactory.Create(
            "p1", "t1", "day", "users", null, [], null, null, null,
            env.Columns, env.Measures, "identify", Now, null, env.Cohorts, "nope").Success);
        Assert.False(FunnelRequestFactory.Create(
            "p1", "t1", ["view", "purchase"], "users", null, null, null, null, null,
            env.Columns, env.Measures, 100, 24, Now, null, "identify", env.Cohorts, "nope").Success);

        string json = JsonSerializer.Serialize(new SchemaResponse { ActorCohorts = env.Cohorts.Declared }, TelemetryAotContext.Default.SchemaResponse);
        Assert.Contains("\"actorCohorts\"", json);
        Assert.Contains("\"power_buyers\"", json);
    }

    [Fact]
    public void ValidateConfigCliValidatesAndRejectsActorCohorts()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"nealytics_c10_cfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            string schemaOk = Path.Combine(temp, "ok.json");
            File.WriteAllText(schemaOk, """
                {
                  "TelemetryEngine": {
                    "ActorCohorts": [
                      {
                        "Name": "active_buyers",
                        "Include": [ { "EventType": "purchase", "WindowDays": 30, "Aggregation": "count", "Operator": ">=", "Threshold": 2 } ]
                      }
                    ]
                  }
                }
                """);
            StringWriter stdout = new();
            StringWriter stderr = new();
            Dictionary<string, string?> okEnv = new()
            {
                ["TelemetryEngine:JwtSymmetricKey"] = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                ["TelemetryEngine:WriteAheadLogDirectory"] = Path.Combine(temp, "wal"),
                ["TelemetryEngine:SchemaFile"] = schemaOk,
            };
            bool handled = ConfigurationValidationRunner.TryRun(["--validate-config"], temp, okEnv, stdout, stderr, out int code);
            Assert.True(handled);
            Assert.Equal(0, code);

            string schemaBad = Path.Combine(temp, "bad.json");
            File.WriteAllText(schemaBad, """
                {
                  "TelemetryEngine": {
                    "ActorCohorts": [
                      {
                        "Name": "bad_buyers",
                        "Include": [ { "EventType": "purchase", "WindowDays": 91 } ]
                      }
                    ]
                  }
                }
                """);
            stdout = new();
            stderr = new();
            okEnv["TelemetryEngine:SchemaFile"] = schemaBad;
            handled = ConfigurationValidationRunner.TryRun(["--validate-config"], temp, okEnv, stdout, stderr, out code);
            Assert.True(handled);
            Assert.Equal(1, code);
            Assert.Contains("windowDays must be between 1 and 90", stderr.ToString());

            // Exact max limits in ActorCohortRegistry and SQL bounds in CohortClauseSql.
            TelemetryEngineOptions edgeOpts = new()
            {
                MaxActorCohorts = 1,
                Measures = [new() { Name = "amt", Type = "Float64", Aggregations = "sum" }],
                ActorCohorts =
                [
                    new()
                    {
                        Name = new string('c', 41),
                        Include =
                        [
                            new() { EventType = "a", WindowDays = 1, Aggregation = "count", Threshold = 0, Filters = Enumerable.Range(0, 16).Select(i => $"country:v{i}").ToList() },
                            new() { EventType = "b", WindowDays = 90, Aggregation = "sum", Measure = "amt", Threshold = 1 },
                            new() { EventType = "c", WindowDays = 7, Aggregation = "distinct_days", Threshold = 2 },
                            new() { EventType = "d", WindowDays = 7, Aggregation = "count", Threshold = 1 },
                        ],
                        Exclude =
                        [
                            new() { EventType = "e", WindowDays = 1, Aggregation = "count", Threshold = 1 },
                            new() { EventType = "f", WindowDays = 1, Aggregation = "count", Threshold = 1 },
                            new() { EventType = "g", WindowDays = 1, Aggregation = "count", Threshold = 1 },
                            new() { EventType = "h", WindowDays = 1, Aggregation = "count", Threshold = 1 },
                        ],
                    },
                ],
            };
            DimensionRegistry ed = new(edgeOpts);
            MeasureRegistry em = new(edgeOpts, ed);
            QueryColumns ec = new(ed);
            ActorCohortRegistry okReg = new(edgeOpts, ec, em);
            ActorCohort okCohort = Assert.Single(okReg.Declared);
            Assert.Equal(new string('c', 41), okCohort.Name);

            QueryScope cohortScope = new()
            {
                ProjectId = "p1",
                TenantId = string.Empty,
                TenantSet = new TenantSet { Attribute = "tier", Value = "ent" },
                From = new DateTime(1900, 4, 1, 0, 0, 0, DateTimeKind.Utc),
                To = new DateTime(1900, 4, 2, 0, 0, 0, DateTimeKind.Utc),
                Filters = [],
                Cohort = okCohort,
                AliasEventType = "alias_ev",
            };
            List<KeyValuePair<string, object?>> sqlParams = [];
            CohortClauseSql.AddParameters(sqlParams, in cohortScope);
            Assert.NotEmpty(sqlParams);
            StringBuilder cohortSql = new();
            CohortClauseSql.AppendPredicates(cohortSql, in cohortScope);
            string builtSql = cohortSql.ToString();
            Assert.Contains("concat(toString(length(tenant_id)), ':', tenant_id, ':',", builtSql);
            Assert.Contains("IN (", builtSql);
            Assert.Contains("NOT IN (", builtSql);

            Assert.True(CohortClauseSql.TryValidateRange(okCohort, new DateTime(1900, 4, 2, 0, 0, 0, DateTimeKind.Utc), out string? okErr));
            Assert.Null(okErr);
            Assert.False(CohortClauseSql.TryValidateRange(okCohort, new DateTime(1900, 1, 2, 0, 0, 0, DateTimeKind.Utc), out string? underErr));
            Assert.NotNull(underErr);
            Assert.False(CohortClauseSql.TryValidateRange(okCohort, new DateTime(2300, 1, 1, 0, 0, 0, DateTimeKind.Utc), out string? overErr));
            Assert.NotNull(overErr);

            edgeOpts.ActorCohorts[0].Include.Add(new() { EventType = "i", WindowDays = 1, Aggregation = "count", Threshold = 1 });
            Assert.Throws<InvalidOperationException>(() => new ActorCohortRegistry(edgeOpts, ec, em));
            edgeOpts.ActorCohorts[0].Include.RemoveAt(4);
            edgeOpts.ActorCohorts[0].Include[0].Filters!.Add("country:extra");
            Assert.Throws<InvalidOperationException>(() => new ActorCohortRegistry(edgeOpts, ec, em));
            edgeOpts.ActorCohorts[0].Include[0].Filters = null!;
            edgeOpts.ActorCohorts[0].Name = new string('c', 42);
            Assert.Throws<InvalidOperationException>(() => new ActorCohortRegistry(edgeOpts, ec, em));
            Assert.Throws<InvalidOperationException>(() => new ActorCohortRegistry(new TelemetryEngineOptions { MaxActorCohorts = 129 }, ec, em));
            Assert.NotNull(new ActorCohortRegistry(new TelemetryEngineOptions { MaxActorCohorts = 128 }, ec, em));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, true);
            }
        }
    }
}
