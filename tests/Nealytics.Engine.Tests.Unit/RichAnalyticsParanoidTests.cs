using System.Collections.Frozen;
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
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetEventTimeSeries;
using Nealytics.Engine.Features.GetNamedMetric;
using Nealytics.Engine.Features.GetPivot;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Features.GetSchema;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

namespace Nealytics.Engine.Tests.Unit;

public sealed class RichAnalyticsParanoidTests
{
    private static readonly DateTime Now = new(2090, 6, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ReadIdentity Identity = new() { ProjectId = "p1", TenantId = "t1" };

    private static (QueryColumns Columns, MeasureRegistry Measures) RichRegistries()
    {
        TelemetryEngineOptions options = new()
        {
            Dimensions =
            [
                new() { Name = "plan", Type = "LowCardinality" },
                new() { Name = "tag", Type = "String" },
                new() { Name = "currency", Type = "LowCardinality" },
            ],
            Measures =
            [
                new()
                {
                    Name = "amount",
                    Type = "Float64",
                    Aggregations = "sum,avg,min,max,count,p50,p95,approx_distinct,tdigest_p50,tdigest_p75,tdigest_p90,tdigest_p95,tdigest_p99",
                    UnitDimension = "currency",
                },
                new()
                {
                    Name = "latency_ms",
                    Type = "UInt32",
                    Aggregations = "sum,avg,p50,p95,approx_distinct,tdigest_p50,tdigest_p75,tdigest_p90,tdigest_p95,tdigest_p99",
                },
            ],
            TenantAttributes = [new() { Name = "tier" }],
            ComputedDimensions =
            [
                new() { Name = "band", Source = "latency_ms", Operation = "bucket", Width = 100 },
                new() { Name = "norm_tag", Source = "tag", Operation = "lower" },
            ],
        };
        DimensionRegistry dimensions = new(options);
        MeasureRegistry measures = new(options, dimensions);
        TenantAttributeRegistry tenantAttributes = new(options);
        ComputedDimensionRegistry computed = new(options, dimensions, measures);
        return (new QueryColumns(dimensions, tenantAttributes, computed), measures);
    }

    [Fact]
    public void FilterParserSupportsRichStringSetAndInequalityOperatorsWithExactBounds()
    {
        (QueryColumns columns, MeasureRegistry measures) = RichRegistries();

        FilterParser.Result ok = FilterParser.Parse(
            [
                "country!=AQ",
                "country:in(US, GB, DE)",
                "plan:not_in(free, trial)",
                "page_path:starts_with(/pricing)",
                "tag:is_empty",
                "tag:is_not_empty",
                "tenant.tier!=free",
                "tenant.tier:is_empty",
                "tenant.tier:in(pro, enterprise)",
                "latency_ms!=0",
                "band!=100",
                "   ",
            ],
            columns,
            measures,
            256);

        Assert.Equal(FilterParser.Outcome.Ok, ok.Outcome);
        Assert.Equal(11, ok.Filters.Count);
        Assert.Equal(FilterComparison.NotEqual, ok.Filters[0].Comparison);
        Assert.False(ok.Filters[0].IsMeasure);
        Assert.Equal("AQ", ok.Filters[0].Value);
        Assert.Equal(FilterComparison.In, ok.Filters[1].Comparison);
        Assert.Equal(["US", "GB", "DE"], ok.Filters[1].Values);
        Assert.Equal(FilterComparison.NotIn, ok.Filters[2].Comparison);
        Assert.Equal(["free", "trial"], ok.Filters[2].Values);
        Assert.Equal(FilterComparison.StartsWith, ok.Filters[3].Comparison);
        Assert.Equal("/pricing", ok.Filters[3].Value);
        Assert.Equal(FilterComparison.IsEmpty, ok.Filters[4].Comparison);
        Assert.Equal(FilterComparison.IsNotEmpty, ok.Filters[5].Comparison);
        Assert.Equal(FilterComparison.NotEqual, ok.Filters[9].Comparison);
        Assert.True(ok.Filters[9].IsMeasure);
        Assert.True(ok.Filters[10].IsMeasure);

        string maxSet = "country:in(" + string.Join(",", Enumerable.Range(0, 32).Select(i => "c" + i)) + ")";
        Assert.Equal(FilterParser.Outcome.Ok, FilterParser.Parse([maxSet], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.Ok, FilterParser.Parse(["tag:starts_with(" + new string('p', 256) + ")"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.Ok, FilterParser.Parse(["country!=" + new string('z', 256)], columns, measures, 256).Outcome);

        string tooMany = "country:in(" + string.Join(",", Enumerable.Range(0, 33).Select(i => "c" + i)) + ")";
        Assert.Equal(FilterParser.Outcome.Malformed, FilterParser.Parse([tooMany], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.Malformed, FilterParser.Parse(["country:in()"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.Malformed, FilterParser.Parse(["country:not_in()"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.Malformed, FilterParser.Parse(["country:in(US, )"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.Malformed, FilterParser.Parse(["country:in(US"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.Malformed, FilterParser.Parse(["country:starts_with()"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.Malformed, FilterParser.Parse(["country:starts_with(abc"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.ValueTooLong, FilterParser.Parse(["tag:starts_with(" + new string('p', 257) + ")"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.ValueTooLong, FilterParser.Parse(["country:in(" + new string('x', 257) + ")"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.ValueTooLong, FilterParser.Parse(["country!=" + new string('z', 257)], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.UnknownColumn, FilterParser.Parse(["unknown!=x"], columns, measures, 256).Outcome);
        Assert.Equal(FilterParser.Outcome.UnknownColumn, FilterParser.Parse(["country=x"], columns, measures, 256).Outcome);
        Assert.Contains("starts_with", FilterRejection.Message(
            FilterParser.Parse(["country:in()"], columns, measures, 256), columns, measures, 256));
        Assert.Contains("could not be parsed", FilterRejection.Message(
            new FilterParser.Result { Outcome = (FilterParser.Outcome)99, Offender = "x", Column = "y" }, columns, measures, 256));
    }

    [Fact]
    public void ScopeClauseRendersAllOperatorsAndParametersForRawAndRollupAndTenantAttributes()
    {
        (QueryColumns columns, MeasureRegistry measures) = RichRegistries();
        IReadOnlyList<QueryFilter> parsed = FilterParser.Parse(
            [
                "country:US",
                "country!=AQ",
                "plan:in(pro, ent)",
                "plan:not_in(free)",
                "page_path:starts_with(/docs)",
                "plan:is_empty",
                "page_path:is_not_empty",
                "tenant.tier!=away",
                "tenant.tier!=",
                "tenant.tier:is_empty",
                "tenant.tier:not_in(bad1, bad2)",
                "tenant.tier:starts_with(gold)",
                "latency_ms>=10",
            ],
            columns,
            measures,
            256).Filters;

        QueryScope scope = new()
        {
            ProjectId = "p1",
            TenantId = "t1",
            From = Now.AddHours(-2),
            To = Now,
            TrafficClass = "normal",
            Filters = parsed,
        };

        var rawSql = new StringBuilder();
        ScopeClause.AppendRaw(rawSql, scope, exclusiveEnd: true);
        string raw = rawSql.ToString();
        Assert.Contains("toString(country) = {filter0:String}", raw);
        Assert.Contains("ifNull(toString(country), '') != {filter1:String}", raw);
        Assert.Contains("ifNull(toString(plan), '') IN ({filter2_0:String}, {filter2_1:String})", raw);
        Assert.Contains("ifNull(toString(plan), '') NOT IN ({filter3_0:String})", raw);
        Assert.Contains("startsWith(ifNull(toString(page_path), ''), {filter4:String})", raw);
        Assert.Contains("ifNull(toString(plan), '') = ''", raw);
        Assert.Contains("ifNull(toString(page_path), '') != ''", raw);
        Assert.Contains("tenant_id NOT IN (SELECT tenant_id FROM nealytics_core.tenant_attributes FINAL WHERE project_id = {projectId:String} AND attribute = {filter7Attribute:String} AND value = {filter7:String})", raw);
        Assert.Contains("tenant_id IN (SELECT tenant_id FROM nealytics_core.tenant_attributes FINAL WHERE project_id = {projectId:String} AND attribute = {filter8Attribute:String} AND value != '')", raw);
        Assert.Contains("tenant_id NOT IN (SELECT tenant_id FROM nealytics_core.tenant_attributes FINAL WHERE project_id = {projectId:String} AND attribute = {filter9Attribute:String} AND value != '')", raw);
        Assert.Contains("tenant_id NOT IN (SELECT tenant_id FROM nealytics_core.tenant_attributes FINAL WHERE project_id = {projectId:String} AND attribute = {filter10Attribute:String} AND value IN ({filter10_0:String}, {filter10_1:String}))", raw);
        Assert.Contains("startsWith(value, {filter11:String})", raw);
        Assert.Contains("latency_ms >= {filter12:Float64}", raw);

        List<KeyValuePair<string, object?>> parameters = ScopeClause.Parameters(scope);
        Assert.Contains(parameters, p => p.Key == "filter2_1" && Equals(p.Value, "ent"));
        Assert.Contains(parameters, p => p.Key == "filter10_0" && Equals(p.Value, "bad1"));
        Assert.DoesNotContain(parameters, p => p.Key == "filter5");

        Rollup rollup = new(
            "r", "rollup_r", "rollup_r_mv", RollupGrain.Hour, "toStartOfHour",
            new[] { "action" }.ToFrozenSet(),
            [new("country", "LowCardinality(String)"), new("plan", "LowCardinality(String)"), new("page_path", "String")],
            [])
        {
            TenantAttributes = ["tier"],
        };
        var rollupSql = new StringBuilder();
        TenantSet tenantSet = new() { Attribute = "tier", Value = "pro" };
        Assert.Equal("tier:pro", tenantSet.Describe());
        ScopeClause.AppendRollup(rollupSql, scope with { TenantId = "", TenantSet = tenantSet }, "bucket", rollup);
        string rol = rollupSql.ToString();
        Assert.Contains("startsWith(page_path, {filter4:String})", rol);
        Assert.Contains("plan = ''", rol);
        Assert.Contains("tenant_attr_tier = {tenantSetValue:String}", rol);
        Assert.Contains("tenant_attr_tier != {filter7:String}", rol);

        // Also cover 3-arg AppendRollup and Values==null fallback on In/NotIn.
        var fallbackSql = new StringBuilder();
        QueryScope fallbackScope = new()
        {
            ProjectId = "p1",
            TenantId = "t1",
            From = Now.AddHours(-1),
            To = Now,
            Filters =
            [
                new QueryFilter { Column = "country", Value = "US", Comparison = FilterComparison.In },
                new QueryFilter { Column = "tenant.tier", Value = "free", Comparison = FilterComparison.NotIn },
            ],
        };
        ScopeClause.AppendRollup(fallbackSql, fallbackScope, "bucket");
        Assert.Contains("country IN ({filter0_0:String})", fallbackSql.ToString());
        Assert.Contains("value IN ({filter1_0:String})", fallbackSql.ToString());
        Assert.Equal("filter1_0", ScopeClause.Parameters(fallbackScope)[^1].Key);
    }

    [Fact]
    public void QueryFilterOperatorRejectsUnknownEnumAndFilterNodeValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => QueryFilter.Operator((FilterComparison)999));
        Assert.Throws<ArgumentNullException>(() => FilterNode.FromLeaf(QueryFilter.Equals("country", "US")).CollectLeaves(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            var sb = new StringBuilder();
            ScopeClause.AppendRaw(sb, new QueryScope
            {
                ProjectId = "p",
                TenantId = "t",
                From = Now.AddHours(-1),
                To = Now,
                Filters = [new QueryFilter { Column = "country", Value = "x", Comparison = (FilterComparison)999 }],
            });
        });
        Assert.Equal("=", QueryFilter.Operator(FilterComparison.Equal));
        Assert.Equal("!=", QueryFilter.Operator(FilterComparison.NotEqual));
        Assert.Equal("<", QueryFilter.Operator(FilterComparison.Less));
        Assert.Equal("<=", QueryFilter.Operator(FilterComparison.LessOrEqual));
        Assert.Equal(">", QueryFilter.Operator(FilterComparison.Greater));
        Assert.Equal(">=", QueryFilter.Operator(FilterComparison.GreaterOrEqual));
        Assert.Equal("IN", QueryFilter.Operator(FilterComparison.In));
        Assert.Equal("NOT IN", QueryFilter.Operator(FilterComparison.NotIn));
        Assert.Equal("starts_with", QueryFilter.Operator(FilterComparison.StartsWith));
        Assert.Equal("is_empty", QueryFilter.Operator(FilterComparison.IsEmpty));
        Assert.Equal("is_not_empty", QueryFilter.Operator(FilterComparison.IsNotEmpty));
    }

    [Fact]
    public void CompoundEventSegmentsEnforceDepthLeafBoundsAndPreserveUnitSafety()
    {
        EventSegmentGroupOptions DepthChain(int levels, string leaf)
        {
            EventSegmentGroupOptions node = new() { Filters = [leaf] };
            for (int i = 1; i < levels; i++)
            {
                node = new() { All = [node] };
            }
            return node;
        }

        TelemetryEngineOptions validOptions = new()
        {
            Dimensions = [new() { Name = "plan", Type = "LowCardinality" }, new() { Name = "tag" }, new() { Name = "currency", Type = "LowCardinality" }],
            Measures = [new() { Name = "amount", Type = "Float64", UnitDimension = "currency", Aggregations = "sum,avg" }],
            NamedMetrics =
            [
                new() { Name = "rev", Aggregation = "sum", Measure = "amount" },
                new() { Name = "hits", Aggregation = "count" },
            ],
            EventSegments =
            [
                new()
                {
                    Name = "vip_non_bot",
                    Filters = ["currency:USD"],
                    Any = [new() { Filters = ["plan:in(pro, ent)", "tag:starts_with(vip_)"] }],
                    None = [new() { Filters = ["country:AQ", "page_path:is_empty"] }],
                },
                new()
                {
                    Name = "unpinned_any",
                    Any = [new() { Filters = ["currency:USD", "country:US"] }],
                },
                new()
                {
                    Name = "depth4",
                    All = [DepthChain(3, "country:US")],
                },
                new()
                {
                    Name = "exact32",
                    Any = [new() { Filters = Enumerable.Repeat("country:US", 32).ToList() }],
                },
            ],
            SavedReports =
            [
                new() { Name = "rep_compound", Segment = "vip_non_bot", Fields = [new() { Name = "h", Metric = "hits" }, new() { Name = "r", Metric = "rev" }] },
                new() { Name = "rep_spoof", Segment = "unpinned_any", Fields = [new() { Name = "h", Metric = "hits" }, new() { Name = "r", Metric = "rev" }] },
            ],
        };

        DimensionRegistry d = new(validOptions);
        MeasureRegistry m = new(validOptions, d);
        QueryColumns c = new(d);
        EventSegmentRegistry segments = new(validOptions, c, m);
        NamedMetricRegistry metrics = new(validOptions, m, c);
        SavedReportRegistry reports = new(validOptions, metrics, segments);

        EventSegment vip = segments.Find("vip_non_bot")!;
        Assert.True(vip.IsCompound);
        Assert.NotNull(vip.CompiledTree);
        Assert.Equal(5, vip.CompiledTree!.LeafCount());
        Assert.Single(vip.PinnedFilters);
        Assert.Equal("currency", vip.PinnedFilters[0].Column);
        Assert.Equal(5, vip.CompiledFilters.Count);

        string json = JsonSerializer.Serialize(vip, TelemetryAotContext.Default.SchemaResponse.Options);
        Assert.Contains("\"any\"", json);
        Assert.Contains("\"none\"", json);

        // Compound segment pins currency:USD from top-level All, so sum(amount) succeeds with additional filters & SavedReport.
        NamedMetricRequestResult allowed = NamedMetricRequestFactory.Create(
            Identity, "rev", null, null, null, [], metrics, c, m, 24, Now, segments, "vip_non_bot",
            additionalFilters: [QueryFilter.Equals("country", "US")]);
        Assert.Equal(200, allowed.StatusCode);
        (string sql, IReadOnlyList<KeyValuePair<string, object?>> parameters) = GetNamedMetricQuery.BuildQuery(allowed.Request!);
        Assert.Contains("AND (toString(currency) = {segFilter0:String} AND (ifNull(toString(plan), '') IN ({segFilter1_0:String}, {segFilter1_1:String}) OR startsWith(ifNull(toString(tag), ''), {segFilter2:String})) AND NOT (toString(country) = {segFilter3:String} OR ifNull(toString(page_path), '') = ''))", sql);
        Assert.Contains(parameters, p => p.Key == "segFilter0" && Equals(p.Value, "USD"));
        Assert.Contains(parameters, p => p.Key == "segFilter1_1" && Equals(p.Value, "ent"));

        SavedReportRequestResult srAllowed = SavedReportRequestFactory.Create(
            Identity, "rep_compound", null, null, null, [], reports, metrics, segments, c, m, 24, Now);
        Assert.Equal(200, srAllowed.StatusCode);
        Assert.NotNull(srAllowed.Request!.Scope.SegmentTree);

        // Any-branch unit filter MUST NOT satisfy UnitSafety on metric or subsequent report fields!
        NamedMetricRequestResult spoofed = NamedMetricRequestFactory.Create(
            Identity, "rev", null, null, null, [], metrics, c, m, 24, Now, segments, "unpinned_any");
        Assert.Equal(400, spoofed.StatusCode);
        Assert.Contains("different units", spoofed.Error);
        SavedReportRequestResult srSpoofed = SavedReportRequestFactory.Create(
            Identity, "rep_spoof", null, null, null, [], reports, metrics, segments, c, m, 24, Now);
        Assert.Equal(400, srSpoofed.StatusCode);
        Assert.Contains("Field 'r'", srSpoofed.Error);

        // Invalid compound segment bounds.
        void AssertInvalidSegment(Action<TelemetryEngineOptions> mutate, string fragment)
        {
            TelemetryEngineOptions broken = new()
            {
                Dimensions = [new() { Name = "plan", Type = "LowCardinality" }, new() { Name = "currency", Type = "LowCardinality" }],
                Measures = [new() { Name = "amount", Type = "Float64", Aggregations = "sum" }],
                TenantAttributes = [new() { Name = "tier" }],
                EventSegments = [new() { Name = "bad" }],
            };
            mutate(broken);
            DimensionRegistry bd = new(broken);
            MeasureRegistry bm = new(broken, bd);
            QueryColumns bc = new(bd, new TenantAttributeRegistry(broken));
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => new EventSegmentRegistry(broken, bc, bm));
            Assert.Contains(fragment, ex.Message);
        }

        AssertInvalidSegment(o => o.EventSegments[0].All = [DepthChain(4, "country:US")], "nesting depth cannot exceed 4");
        AssertInvalidSegment(o => o.EventSegments[0].Any = [new() { Filters = Enumerable.Repeat("country:US", 33).ToList() }], "more than 32 total predicates");
        AssertInvalidSegment(o => o.EventSegments[0].All = [new()], "at least one filter or nested group");
        AssertInvalidSegment(o => o.EventSegments[0].Any = [null!], "cannot be null");
        AssertInvalidSegment(o => o.EventSegments[0].None = [new() { Filters = ["  "] }], "blank filter");
        AssertInvalidSegment(o => o.EventSegments[0].All = [new() { Filters = ["tenant.tier:pro"] }], "tenant attributes are not event fields");

        // Null nested group lists inside non-empty compound segment should be handled gracefully.
        TelemetryEngineOptions nullableSubLists = new()
        {
            EventSegments =
            [
                new()
                {
                    Name = "clean",
                    Filters = null!,
                    All = [new() { Filters = ["country:US"], All = null!, Any = null!, None = null! }],
                },
            ],
        };
        DimensionRegistry nd = new(nullableSubLists);
        EventSegmentRegistry nSeg = new(nullableSubLists, new QueryColumns(nd), new MeasureRegistry(nullableSubLists, nd));
        Assert.NotNull(nSeg.Find("clean")!.CompiledTree);
    }

    [Fact]
    public void ApproxDistinctAndTDigestCompileGenerateSqlAndPlanViaRollups()
    {
        TelemetryEngineOptions options = new()
        {
            EnableAnalyticsRollupPlanning = true,
            AnalyticsRollupSourceIsAppendOnly = true,
            Dimensions = [new() { Name = "tag", Type = "String" }, new() { Name = "bucket_tag", Type = "LowCardinality" }],
            Measures =
            [
                new() { Name = "dwell", Type = "Int64", Aggregations = "sum,p95,approx_distinct,tdigest_p50,tdigest_p75,tdigest_p90,tdigest_p95,tdigest_p99" },
            ],
            ComputedDimensions = [new() { Name = "low_tag", Source = "bucket_tag", Operation = "lower" }],
            NamedMetrics =
            [
                new() { Name = "uniq_users", Aggregation = "approx_distinct", Dimension = "user_id", Accuracy = "approximate", EventType = "view" },
                new() { Name = "uniq_bucket_all", Aggregation = "approx_distinct", Dimension = "bucket_tag", Accuracy = "approximate" },
                new() { Name = "uniq_dwell", Aggregation = "approx_distinct", Measure = "dwell", Accuracy = "approximate" },
                new() { Name = "uniq_computed", Aggregation = "approx_distinct", Dimension = "low_tag", Accuracy = "approximate" },
                new() { Name = "td_50", Aggregation = "tdigest_p50", Measure = "dwell", Accuracy = "approximate", EventType = "view" },
                new() { Name = "td_95", Aggregation = "tdigest_p95", Measure = "dwell", Accuracy = "approximate" },
                new() { Name = "q_95_approx", Aggregation = "p95", Measure = "dwell", Accuracy = "approximate", EventType = "view" },
                new() { Name = "events", Aggregation = "count" },
            ],
            Rollups =
            [
                new()
                {
                    Name = "hourly_sketches",
                    Grain = "hour",
                    Dimensions = "bucket_tag",
                    DistinctDimensions = "user_id,bucket_tag",
                    Measures = "dwell:approx_distinct,dwell:p95,dwell:tdigest_p95",
                },
            ],
        };

        DimensionRegistry dims = new(options);
        MeasureRegistry measures = new(options, dims);
        ComputedDimensionRegistry computed = new(options, dims, measures);
        QueryColumns cols = new(dims, new TenantAttributeRegistry(options), computed);
        NamedMetricRegistry metrics = new(options, measures, cols);
        RollupRegistry rollups = new(options, dims, measures);

        // Verify optional 2-arg ctor on NamedMetricRegistry works with non-computed columns.
        TelemetryEngineOptions compatOptions = new()
        {
            Dimensions = options.Dimensions,
            Measures = options.Measures,
            NamedMetrics = [options.NamedMetrics[0]],
        };
        NamedMetricRegistry compatRegistry = new(compatOptions, new MeasureRegistry(compatOptions, new DimensionRegistry(compatOptions)));
        Assert.NotNull(compatRegistry.Find("uniq_users"));

        // Verify null Dimension with formula passes and non-null Dimension with formula fails cleanly.
        TelemetryEngineOptions formulaDimOpts = new()
        {
            NamedMetrics =
            [
                new() { Name = "f_dim", Aggregation = "formula", Dimension = "country", Expression = new() { Operator = "constant", Value = "1" } },
            ],
        };
        Assert.Contains("cannot declare a measure, dimension or event type",
            Assert.Throws<InvalidOperationException>(() => new NamedMetricRegistry(formulaDimOpts, measures, cols)).Message);

        var sql = new StringBuilder();
        MetricAggregateSql.Append(sql, metrics.Find("uniq_users")!);
        Assert.Equal("toString(uniqCombined64(user_id))", sql.ToString());
        sql.Clear();
        MetricAggregateSql.Append(sql, metrics.Find("uniq_users")!, 0);
        Assert.Equal("toString(uniqCombined64If(user_id, event_type = {reportEvent0:String}))", sql.ToString());
        sql.Clear();
        MetricAggregateSql.Append(sql, metrics.Find("td_50")!);
        Assert.Equal("toString(quantileTDigestOrNull(0.5)(dwell))", sql.ToString());
        sql.Clear();
        MetricAggregateSql.Append(sql, metrics.Find("td_50")!, 1);
        Assert.Equal("toString(quantileTDigestOrNullIf(0.5)(dwell, event_type = {reportEvent1:String}))", sql.ToString());

        Rollup rollup = Assert.Single(rollups.Declared);
        rollups.MarkRoutable(rollup);
        string tableDdl = RollupRegistry.BuildTableDdl(rollup);
        string viewDdl = RollupRegistry.BuildViewDdl(rollup);
        Assert.Contains("distinct_user_id AggregateFunction(uniqCombined64, Nullable(String))", tableDdl);
        Assert.Contains("distinct_bucket_tag AggregateFunction(uniqCombined64, LowCardinality(String))", tableDdl);
        Assert.Contains("dwell_approx_distinct AggregateFunction(uniqCombined64, Nullable(Int64))", tableDdl);
        Assert.Contains("dwell_tdigest AggregateFunction(quantilesTDigest(0.5, 0.75, 0.9, 0.95, 0.99), Nullable(Int64))", tableDdl);
        Assert.Contains("uniqCombined64State(user_id) AS distinct_user_id", viewDdl);
        Assert.Contains("quantilesTDigestState(0.5, 0.75, 0.9, 0.95, 0.99)(dwell) AS dwell_tdigest", viewDdl);
        Assert.True(ClickHouseSchemaMigrator.DefinitionsAgree(tableDdl + " " + viewDdl, rollup));
        Assert.False(ClickHouseSchemaMigrator.DefinitionsAgree(tableDdl.Replace("distinct_user_id", "other_col", StringComparison.Ordinal), rollup));

        Assert.Equal("uniqCombined64Merge(dwell_approx_distinct)", rollup.MergeExpression("dwell", "approx_distinct", null));
        Assert.Equal("uniqCombined64MergeIf(dwell_approx_distinct, cond)", rollup.MergeExpression("dwell", "approx_distinct", "cond"));
        Assert.Equal("arrayElement(quantilesTDigestMergeIf(0.5, 0.75, 0.9, 0.95, 0.99)(dwell_tdigest, cond), 4)",
            rollup.MergeExpression("dwell", "tdigest_p95", "cond"));
        Assert.Equal(1, RollupRegistry.TDigestIndex("tdigest_p50"));
        Assert.Equal(2, RollupRegistry.TDigestIndex("tdigest_p75"));
        Assert.Equal(3, RollupRegistry.TDigestIndex("tdigest_p90"));
        Assert.Equal(4, RollupRegistry.TDigestIndex("tdigest_p95"));
        Assert.Equal(5, RollupRegistry.TDigestIndex("tdigest_p99"));
        Assert.Null(RollupRegistry.TDigestIndex("other"));

        SchemaRollup schemaRollup = SchemaRollup.From(rollup);
        Assert.Equal(["user_id", "bucket_tag"], schemaRollup.DistinctDimensions);

        AnalyticsPlanner planner = new(rollups, dims, Options.Create(options));
        QueryScope hybridScope = new()
        {
            ProjectId = "p1",
            TenantId = "t1",
            From = Now.AddMinutes(-125),
            To = Now.AddMinutes(5),
            Filters = [],
        };

        NamedMetric[] routableMetrics =
        [
            metrics.Find("uniq_users")!,
            metrics.Find("uniq_bucket_all")!,
            metrics.Find("uniq_dwell")!,
            metrics.Find("td_95")!,
            metrics.Find("q_95_approx")!,
        ];
        AnalyticsPlan hybridPlan = planner.Select(routableMetrics, hybridScope, null, "auto");
        Assert.Equal("hybrid", hybridPlan.Source);
        (string hybridSql, _) = AnalyticsPlanSql.Build(hybridPlan, routableMetrics, hybridScope, null);
        Assert.Contains("uniqCombined64Merge(__c0)", hybridSql);
        Assert.Contains("uniqCombined64MergeStateIf(distinct_user_id, event_type = {reportEvent0:String})", hybridSql);
        Assert.Contains("uniqCombined64MergeState(distinct_bucket_tag)", hybridSql);
        Assert.Contains("uniqCombined64State(if(event_type = {reportEvent0:String}, user_id, NULL))", hybridSql);
        Assert.Contains("uniqCombined64State(bucket_tag)", hybridSql);
        Assert.Contains("uniqCombined64State(dwell)", hybridSql);
        Assert.Contains("arrayElement(quantilesTDigestMerge(0.5, 0.75, 0.9, 0.95, 0.99)(__c3), 4)", hybridSql);
        Assert.Contains("arrayElement(quantilesMerge(0.5, 0.75, 0.9, 0.95, 0.99)(__c4), 4)", hybridSql);

        // SegmentTree planner checks: covered leaf vs uncovered/measure leaf.
        FilterNode coveredTree = FilterNode.FromGroup(FilterGroupKind.Any, [FilterNode.FromLeaf(QueryFilter.Equals("bucket_tag", "pro"))]);
        Assert.Equal("hybrid", planner.Select([metrics.Find("events")!], hybridScope with { SegmentTree = coveredTree }, null, "auto").Source);
        FilterNode uncoveredTree = FilterNode.FromGroup(FilterGroupKind.Any, [FilterNode.FromLeaf(QueryFilter.Equals("country", "US"))]);
        Assert.Equal("raw", planner.Select([metrics.Find("events")!], hybridScope with { SegmentTree = uncoveredTree }, null, "auto", explain: true).Source);
        FilterNode measureTree = FilterNode.FromGroup(FilterGroupKind.Any, [FilterNode.FromLeaf(new QueryFilter { Column = "dwell", Value = "5", IsMeasure = true })]);
        Assert.Equal("raw", planner.Select([metrics.Find("events")!], hybridScope with { SegmentTree = measureTree }, null, "auto", explain: true).Source);

        // Computed approx_distinct cannot use rollup directly; missing measure state falls back to raw.
        Assert.Equal("raw", planner.Select([metrics.Find("uniq_computed")!], hybridScope, null, "auto", explain: true).Source);
        Assert.Equal("raw", planner.Select([metrics.Find("td_50")!], hybridScope, null, "auto", explain: true).Source);

        // Validation failure cases.
        void AssertMetricInvalid(Action<NamedMetricOptions> change, string expectedFragment)
        {
            TelemetryEngineOptions copy = new()
            {
                Dimensions = options.Dimensions,
                Measures = options.Measures,
                NamedMetrics = [new() { Name = "x", Aggregation = "approx_distinct", Dimension = "user_id", Accuracy = "approximate" }],
            };
            change(copy.NamedMetrics[0]);
            DimensionRegistry dd = new(copy);
            MeasureRegistry dm = new(copy, dd);
            QueryColumns dc = new(dd);
            Assert.Contains(expectedFragment, Assert.Throws<InvalidOperationException>(() => new NamedMetricRegistry(copy, dm, dc)).Message);
        }

        AssertMetricInvalid(m => m.Accuracy = "exact", "approximate sketches require accuracy=approximate");
        AssertMetricInvalid(m => { m.Aggregation = "tdigest_p95"; m.Dimension = ""; m.Measure = "dwell"; m.Accuracy = "exact"; }, "approximate sketches require accuracy=approximate");
        AssertMetricInvalid(m => m.Measure = "dwell", "cannot be combined with a measure");
        AssertMetricInvalid(m => m.Dimension = "", "requires either a measure or a dimension");
        AssertMetricInvalid(m => m.Dimension = "missing_dim", "dimension is not a known active column");
        AssertMetricInvalid(m => { m.Aggregation = "sum"; m.Measure = "dwell"; m.Accuracy = "exact"; }, "cannot be combined");
        AssertMetricInvalid(m => { m.Aggregation = "formula"; m.Accuracy = "exact"; m.Expression = new() { Operator = "constant", Value = "1" }; }, "cannot declare a measure, dimension or event type");

        // Rollup validation failure cases for DistinctDimensions.
        options.Rollups[0].DistinctDimensions = "user_id,user_id";
        Assert.Contains("twice", Assert.Throws<InvalidOperationException>(() => new RollupRegistry(options, dims, measures)).Message);
        options.Rollups[0].DistinctDimensions = "unknown_dim";
        Assert.Contains("neither an active declared dimension nor a groupable core column", Assert.Throws<InvalidOperationException>(() => new RollupRegistry(options, dims, measures)).Message);
    }

    [Fact]
    public void ComparisonWindowHandlesBoundariesMathPrecisionZeroBaselineAndNegativeValues()
    {
        Assert.True(ComparisonWindow.TryParse(null, out ComparisonKind noneKind, out _));
        Assert.Equal(ComparisonKind.None, noneKind);
        Assert.Null(ComparisonWindow.Wire(ComparisonKind.None));
        Assert.Equal("previous_period", ComparisonWindow.Wire(ComparisonKind.PreviousPeriod));
        Assert.Equal("previous_week", ComparisonWindow.Wire(ComparisonKind.PreviousWeek));
        Assert.Equal("previous_year", ComparisonWindow.Wire(ComparisonKind.PreviousYear));
        Assert.False(ComparisonWindow.TryParse("LAST_WEEK", out _, out string? badErr));
        Assert.Contains("previous_period", badErr);

        DateTime from = new(2090, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        DateTime to = new(2090, 6, 15, 6, 0, 0, DateTimeKind.Utc);

        Assert.True(ComparisonWindow.TryResolvePreviousRange(ComparisonKind.None, from, to, out DateTime nFrom, out DateTime nTo, out _));
        Assert.Equal(default, nFrom);
        Assert.Equal(default, nTo);

        Assert.True(ComparisonWindow.TryParse("previous_period", out ComparisonKind pp, out _));
        Assert.True(ComparisonWindow.TryResolvePreviousRange(pp, from, to, out DateTime pFrom, out DateTime pTo, out _));
        Assert.Equal(from.AddHours(-6), pFrom);
        Assert.Equal(from, pTo);

        Assert.True(ComparisonWindow.TryParse("previous_week", out ComparisonKind pw, out _));
        Assert.True(ComparisonWindow.TryResolvePreviousRange(pw, from, to, out DateTime wFrom, out DateTime wTo, out _));
        Assert.Equal(from.AddDays(-7), wFrom);
        Assert.Equal(to.AddDays(-7), wTo);

        Assert.True(ComparisonWindow.TryParse("previous_year", out ComparisonKind py, out _));
        Assert.True(ComparisonWindow.TryResolvePreviousRange(py, from, to, out DateTime yFrom, out DateTime yTo, out _));
        Assert.Equal(from.AddYears(-1), yFrom);
        Assert.Equal(to.AddYears(-1), yTo);

        DateTime earliest = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.False(ComparisonWindow.TryResolvePreviousRange(pp, earliest, earliest.AddHours(1), out _, out _, out string? calErr));
        Assert.Contains("1900", calErr);
        DateTime latest = new(2301, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        Assert.False(ComparisonWindow.TryResolvePreviousRange(py, latest, latest.AddHours(1), out _, out _, out _));
        Assert.False(ComparisonWindow.TryResolvePreviousRange(pw, DateTime.MinValue, DateTime.MinValue.AddHours(1), out _, out _, out string? outErr));
        Assert.Contains("outside", outErr);
        Assert.False(ComparisonWindow.TryResolvePreviousRange((ComparisonKind)99, from, to, out _, out _, out string? invErr));
        Assert.Contains("invalid", invErr);

        Assert.Equal(("50", "50"), ComparisonWindow.ComputeDelta("150", "100"));
        Assert.Equal(("10", null), ComparisonWindow.ComputeDelta("10", "0"));
        Assert.Equal(("10", "100"), ComparisonWindow.ComputeDelta("0", "-10"));
        Assert.Equal((null, null), ComparisonWindow.ComputeDelta(null, "10"));
        Assert.Equal((null, null), ComparisonWindow.ComputeDelta("10", null));
        Assert.Equal("9007199254740993", ComparisonWindow.ComputeDelta("9007199254740995", "2").Delta);
        Assert.Null(ComparisonWindow.ComputeCountDeltaPercent(5, 0));
        Assert.Equal("-50", ComparisonWindow.ComputeCountDeltaPercent(5, 10));
        Assert.Equal("100", ComparisonWindow.ComputeCountDeltaPercent(20, 10));
    }

    private sealed class CompareHttpFactory : NoDatabaseWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                TelemetryEngineOptions declared = new()
                {
                    Dimensions = [new() { Name = "unit", Type = "LowCardinality" }],
                    NamedMetrics = [new() { Name = "activity", Aggregation = "count" }],
                    SavedReports = [new() { Name = "overview", Fields = [new() { Name = "activity", Metric = "activity" }] }],
                    TenantAttributes = [new() { Name = "cohort" }],
                };
                DimensionRegistry dims = new(declared);
                MeasureRegistry measures = new(declared, dims);
                TenantAttributeRegistry attrs = new(declared);
                ComputedDimensionRegistry computed = new(declared, dims, measures);
                QueryColumns cols = new(dims, attrs);
                QueryColumns analytics = new(dims, attrs, computed);
                NamedMetricRegistry metrics = new(declared, measures, analytics);
                EventSegmentRegistry segments = new(declared, analytics, measures);
                SavedReportRegistry reports = new(declared, metrics, segments);
                RollupRegistry rollups = new(declared, dims, measures, attrs);

                ProjectContext baseline = new(null, dims, measures, attrs, computed, cols,
                    new AnalyticsColumns(analytics), metrics, segments, reports, rollups);
                ProjectCatalog catalog = new(declared, baseline);

                services.AddSingleton(dims);
                services.AddSingleton(measures);
                services.AddSingleton(attrs);
                services.AddSingleton(computed);
                services.AddSingleton(cols);
                services.AddSingleton(new AnalyticsColumns(analytics));
                services.AddSingleton(metrics);
                services.AddSingleton(segments);
                services.AddSingleton(reports);
                services.AddSingleton(rollups);
                services.AddSingleton(catalog);
                services.PostConfigure<TelemetryEngineOptions>(options => options.ReadScopeClaim = "scope");
            });
        }
    }

    [Fact]
    public async Task AnalyticsHttpEndpointsValidateCompareWithoutGlobalEnvMutation()
    {
        await using CompareHttpFactory factory = new();
        using HttpClient client = factory.CreateClient();

        var token = new JwtSecurityToken(
            claims: [new Claim("scope", "*"), new Claim("project_id", "alpha"), new Claim("tenant_id", "t1"), new Claim("role", "admin")],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(NoDatabaseWebFactory.JwtKey)), SecurityAlgorithms.HmacSha256));
        string jwt = new JwtSecurityTokenHandler().WriteToken(token);

        async Task<(HttpStatusCode Status, string Body)> Send(string path)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            using HttpResponseMessage resp = await client.SendAsync(req);
            return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
        }

        foreach (string path in new[]
        {
            "/api/v1/analytics/metrics/activity?compare=bad",
            "/api/v1/analytics/reports/overview?compare=bad",
            "/api/v1/analytics/timeseries?compare=bad",
            "/api/v1/analytics/metrics/activity/explain?compare=bad",
            "/api/v1/analytics/reports/overview/explain?compare=bad",
            "/api/v1/analytics/metrics/activity?compare=previous_year&from=1900-01-01T00:00:00Z&to=1900-01-02T00:00:00Z",
            "/api/v1/analytics/timeseries?compare=previous_period&from=1900-01-01T00:00:00Z&to=1900-01-02T00:00:00Z",
        })
        {
            (HttpStatusCode status, _) = await Send(path);
            Assert.Equal(HttpStatusCode.BadRequest, status);
        }

        (HttpStatusCode explainStatus, _) = await Send(
            "/api/v1/analytics/reports/overview/explain?compare=previous_period&from=2090-01-02T00:00:00Z&to=2090-01-03T00:00:00Z");
        Assert.Equal(HttpStatusCode.OK, explainStatus);

        NamedMetricResponse omitted = new() { Name = "m", Version = 1, From = Now, To = Now };
        string omittedJson = JsonSerializer.Serialize(omitted, TelemetryAotContext.Default.NamedMetricResponse);
        Assert.DoesNotContain("previousValue", omittedJson);
        Assert.DoesNotContain("compare", omittedJson);

        NamedMetricResponse withCompare = new()
        {
            Name = "m",
            Version = 1,
            From = Now,
            To = Now.AddHours(1),
            Value = "10",
            Compare = "previous_period",
            PreviousFrom = Now.AddHours(-1),
            PreviousTo = Now,
            PreviousValue = "5",
            Delta = "5",
            DeltaPercent = "100",
        };
        string withJson = JsonSerializer.Serialize(withCompare, TelemetryAotContext.Default.NamedMetricResponse);
        Assert.Contains("\"compare\":\"previous_period\"", withJson);
        Assert.Contains("\"deltaPercent\":\"100\"", withJson);

        EventTimeSeriesResponse tsResp = new()
        {
            ProjectId = "p",
            TenantId = "t",
            Interval = "hour",
            From = Now,
            To = Now.AddHours(1),
            TotalCount = 3,
            Compare = "previous_week",
            PreviousFrom = Now.AddDays(-7),
            PreviousTo = Now.AddDays(-7).AddHours(1),
            PreviousTotalCount = 1,
            DeltaCount = 2,
            DeltaPercent = "200",
            PreviousPoints = [new() { Bucket = Now.AddDays(-7), Count = 1 }],
        };
        string tsJson = JsonSerializer.Serialize(tsResp, TelemetryAotContext.Default.EventTimeSeriesResponse);
        Assert.Contains("\"deltaCount\":2", tsJson);
        Assert.Contains("\"previousPoints\"", tsJson);

        SavedReportResponse srResp = new()
        {
            Name = "r",
            Version = 1,
            Compare = "previous_year",
            PreviousFrom = Now.AddYears(-1),
            PreviousTo = Now.AddYears(-1).AddHours(1),
            Fields = [new() { Name = "f", Metric = "m", Value = "2", PreviousValue = "1", Delta = "1", DeltaPercent = "100" }],
        };
        string srJson = JsonSerializer.Serialize(srResp, TelemetryAotContext.Default.SavedReportResponse);
        Assert.Contains("\"previousValue\":\"1\"", srJson);
    }

    [Fact]
    public void PivotAndBreakdownSupportTDigestAndApproxDistinctOnRollups()
    {
        TelemetryEngineOptions options = new()
        {
            Dimensions = [new() { Name = "widget", Type = "String" }],
            Measures = [new() { Name = "dwell", Type = "UInt32", Aggregations = "sum,approx_distinct,tdigest_p95" }],
            Rollups = [new() { Name = "daily_sketch", Grain = "day", Dimensions = "widget", Measures = "dwell:approx_distinct,dwell:tdigest_p95" }],
        };
        DimensionRegistry d = new(options);
        MeasureRegistry m = new(options, d);
        QueryColumns cols = new(d);
        RollupRegistry rollups = new(options, d, m);
        Rollup rollup = Assert.Single(rollups.Declared);
        rollups.MarkRoutable(rollup);

        BreakdownRequestResult br = BreakdownRequestFactory.Create(
            "p1", "t1", "tdigest_p95(dwell)", "widget", null, [],
            "2090-01-01T00:00:00Z", "2090-01-02T00:00:00Z", null, null, null, null, null, cols, m, 100, 24, Now);
        Assert.True(br.Success);
        RollupPlan? bPlan = RollupPlanner.Select(br.Request, rollups);
        Assert.NotNull(bPlan);
        Assert.Contains("quantilesTDigestMerge", bPlan!.Value.ValueExpression);

        PivotRequestResult pr = PivotRequestFactory.Create(
            "p1", "t1", "widget", ["approx_distinct(dwell)", "tdigest_p95(dwell):view"], [],
            "2090-01-01T00:00:00Z", "2090-01-02T00:00:00Z", null, null, null, null, null, null, cols, m, 100, 24, Now);
        Assert.True(pr.Success);
        PivotRollupPlan? pPlan = PivotRollupPlanner.Select(pr.Request, rollups);
        Assert.NotNull(pPlan);
        (string pSql, _) = GetPivotQuery.BuildQuery(pr.Request, pPlan);
        Assert.Contains("uniqCombined64Merge(dwell_approx_distinct)", pSql);
        Assert.Contains("quantilesTDigestMergeIf(0.5, 0.75, 0.9, 0.95, 0.99)(dwell_tdigest, event_type = {metric1EventType:String})", pSql);
    }

    [Fact]
    public void PlannerSqlAndSchemaCoverConditionalMeasureCountsSketchesAndNullabilityGuards()
    {
        TelemetryEngineOptions options = new()
        {
            EnableAnalyticsRollupPlanning = true,
            AnalyticsRollupSourceIsAppendOnly = true,
            RetentionDays = 365,
            Dimensions = [new() { Name = "plan", Type = "LowCardinality" }, new() { Name = "tag", Type = "String" }],
            Measures =
            [
                new() { Name = "latency_ms", Type = "UInt32", Aggregations = "sum,avg,count,approx_distinct,tdigest_p50,tdigest_p95" },
                new() { Name = "alt_ms", Type = "UInt32", Aggregations = "sum,approx_distinct,tdigest_p50" },
            ],
            EventSegments = [new() { Name = "paid", Filters = ["plan:pro"] }],
            NamedMetrics =
            [
                new() { Name = "cond_cnt", Aggregation = "count", Measure = "latency_ms", EventType = "view" },
                new() { Name = "cond_non_null_dim", Aggregation = "approx_distinct", Dimension = "plan", Accuracy = "approximate", EventType = "view" },
                new() { Name = "uncond_non_null_dim", Aggregation = "approx_distinct", Dimension = "plan", Accuracy = "approximate" },
                new() { Name = "missing_approx_m", Aggregation = "approx_distinct", Measure = "alt_ms", Accuracy = "approximate" },
                new() { Name = "missing_td_m", Aggregation = "tdigest_p50", Measure = "alt_ms", Accuracy = "approximate" },
                new() { Name = "cond_td_m", Aggregation = "tdigest_p95", Measure = "latency_ms", Accuracy = "approximate", EventType = "view" },
                new() { Name = "cond_approx_m", Aggregation = "approx_distinct", Measure = "latency_ms", Accuracy = "approximate", EventType = "view" },
            ],
            SavedReports =
            [
                new()
                {
                    Name = "simple_seg_report",
                    Segment = "paid",
                    Fields =
                    [
                        new() { Name = "c", Metric = "cond_cnt" },
                        new() { Name = "u", Metric = "uncond_non_null_dim" },
                    ],
                },
            ],
            Rollups =
            [
                new()
                {
                    Name = "partial_sketches",
                    Grain = "hour",
                    Dimensions = "plan,tag",
                    DistinctDimensions = "plan,tag",
                    Measures = "latency_ms:approx_distinct,latency_ms:tdigest_p95",
                },
                new()
                {
                    Name = "no_distinct",
                    Grain = "day",
                    Dimensions = "plan",
                    Measures = "latency_ms:sum",
                },
            ],
        };

        DimensionRegistry d = new(options);
        MeasureRegistry m = new(options, d);
        QueryColumns cols = new(d);
        NamedMetricRegistry metrics = new(options, m, cols);
        EventSegmentRegistry segments = new(options, cols, m);
        SavedReportRegistry reports = new(options, metrics, segments);
        RollupRegistry rollups = new(options, d, m);
        foreach (Rollup r in rollups.Declared)
        {
            rollups.MarkRoutable(r);
        }

        // MetricAggregateSql conditional count on a non-null measure emits isNotNull guard.
        StringBuilder countSql = new();
        MetricAggregateSql.Append(countSql, metrics.Find("cond_cnt")!, 0);
        Assert.Contains("countIf(isNotNull(latency_ms) AND event_type = {reportEvent0:String})", countSql.ToString());

        // NamedMetricRequestFactory extends non-compound segment filters with additionalFilters.
        QueryFilter countryUs = FilterParser.Parse(["country:US"], cols, m, 256).Filters[0];
        NamedMetricRequestResult extendedReq = NamedMetricRequestFactory.Create(
            Identity, "cond_cnt",
            "2090-06-15T00:00:00Z", "2090-06-15T02:00:00Z", null, ["tag:vip"],
            metrics, cols, m, 24, Now, segments, "paid",
            additionalFilters: [countryUs]);
        Assert.NotNull(extendedReq.Request);
        Assert.Equal(3, extendedReq.Request!.Scope.Filters.Count);

        AnalyticsPlanner planner = new(rollups, d, Options.Create(options));
        QueryScope hourlyScope = new()
        {
            ProjectId = "p1",
            TenantId = "t1",
            From = Now.AddHours(-3),
            To = Now.AddMinutes(-15),
            Filters = [],
        };

        AnalyticsPlan nonNullablePlan = planner.Select([metrics.Find("cond_non_null_dim")!], hourlyScope, null, "auto");
        Assert.Equal("raw", nonNullablePlan.Source);

        AnalyticsPlan approxMeasureRejected = planner.Select([metrics.Find("missing_approx_m")!], hourlyScope, null, "auto");
        Assert.Equal("raw", approxMeasureRejected.Source);

        AnalyticsPlan tdigestRejected = planner.Select([metrics.Find("missing_td_m")!], hourlyScope, null, "auto");
        Assert.Equal("raw", tdigestRejected.Source);

        AnalyticsPlan hybridCondApprox = planner.Select([metrics.Find("cond_approx_m")!], hourlyScope, null, "auto");
        Assert.Equal("hybrid", hybridCondApprox.Source);
        (string hybridSql, _) = AnalyticsPlanSql.Build(hybridCondApprox, [metrics.Find("cond_approx_m")!], hourlyScope, null);
        Assert.Contains("uniqCombined64MergeStateIf(latency_ms_approx_distinct", hybridSql);
        Assert.Contains("uniqCombined64State(if(event_type = {reportEvent0:String}, latency_ms, NULL))", hybridSql);

        AnalyticsPlan hybridUncond = planner.Select([metrics.Find("uncond_non_null_dim")!], hourlyScope, null, "auto");
        Assert.Equal("hybrid", hybridUncond.Source);
        (string uncondSql, _) = AnalyticsPlanSql.Build(hybridUncond, [metrics.Find("uncond_non_null_dim")!], hourlyScope, null);
        Assert.Contains("uniqCombined64State(plan)", uncondSql);

        AnalyticsPlan hybridCondTd = planner.Select([metrics.Find("cond_td_m")!], hourlyScope, null, "auto");
        Assert.Equal("hybrid", hybridCondTd.Source);
        (string tdSql, _) = AnalyticsPlanSql.Build(hybridCondTd, [metrics.Find("cond_td_m")!], hourlyScope, null);
        Assert.Contains("quantilesTDigestMergeStateIf(0.5, 0.75, 0.9, 0.95, 0.99)(latency_ms_tdigest", tdSql);

        SchemaRollup noDistinctSchema = SchemaRollup.From(rollups.Declared.Single(r => r.Name == "no_distinct"));
        Assert.Null(noDistinctSchema.DistinctDimensions);

        // Kill ComparisonWindow year-boundary and null/zero delta mutants.
        DateTime y1900From = new(1900, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        DateTime y1900To = new(1900, 1, 3, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(ComparisonWindow.TryResolvePreviousRange(ComparisonKind.PreviousPeriod, y1900From, y1900To, out DateTime pFrom, out DateTime pTo, out string? pErr));
        Assert.Null(pErr);
        Assert.Equal(1900, pFrom.Year);
        DateTime y2299From = new(2299, 12, 30, 0, 0, 0, DateTimeKind.Utc);
        DateTime y2299To = new(2299, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(ComparisonWindow.TryResolvePreviousRange(ComparisonKind.PreviousPeriod, y2299From, y2299To, out _, out _, out _));
        Assert.False(ComparisonWindow.TryResolvePreviousRange(ComparisonKind.PreviousPeriod, new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc), new(1900, 1, 3, 0, 0, 0, DateTimeKind.Utc), out _, out _, out string? underErr));
        Assert.NotNull(underErr);
        Assert.Equal((null, null), ComparisonWindow.ComputeDelta("bad", "1"));
        Assert.Equal((null, null), ComparisonWindow.ComputeDelta("1", "bad"));
        Assert.Equal(("5", null), ComparisonWindow.ComputeDelta("5", "0"));
        Assert.Equal(("5", "100"), ComparisonWindow.ComputeDelta("10", "5"));
        Assert.Null(ComparisonWindow.ComputeCountDeltaPercent(5, 0));
        Assert.Equal("100", ComparisonWindow.ComputeCountDeltaPercent(10, 5));
    }
}
