using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetPivot;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Features.GetSchema;
using Nealytics.Engine.Features.GetTopEvents;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.UpsertReferenceTable;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Unit;

public sealed class ReferenceTableParanoidTests
{
    private static readonly DateTime Now = new(2090, 6, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly IngestionKeyPolicy ServerPolicy = new(IngestionKeyScope.Server, "p1", EventTypePattern.None);

    private static TelemetryEngineOptions RichOptions() => new()
    {
        Dimensions =
        [
            new() { Name = "sku", Type = "LowCardinality" },
            new() { Name = "region", Type = "String" },
        ],
        Measures =
        [
            new() { Name = "amount", Type = "Float64", Aggregations = "sum,avg,count" },
        ],
        TenantAttributes = [new() { Name = "tier" }],
        ReferenceTables =
        [
            new()
            {
                Name = "products",
                JoinColumn = "sku",
                Attributes = [new() { Name = "category" }, new() { Name = "brand" }],
            },
            new()
            {
                Name = "accounts",
                JoinColumn = "user_id",
                Attributes = [new() { Name = "segment" }],
            },
        ],
        NamedMetrics =
        [
            new() { Name = "ev", Aggregation = "count" },
            new() { Name = "shoe_ev", Aggregation = "count" },
        ],
        EventSegments =
        [
            new() { Name = "shoe_seg", Filters = ["ref.products.category:shoes"] },
        ],
        ActorCohorts =
        [
            new()
            {
                Name = "shoe_buyers",
                Include = [new() { EventType = "buy", WindowDays = 7, Aggregation = "count", Threshold = 1, Filters = ["ref.products.category:shoes"] }],
            },
        ],
        SavedReports =
        [
            new()
            {
                Name = "by_category",
                GroupBy = ["ref.products.category", "country"],
                Fields = [new() { Name = "events", Metric = "ev" }],
            },
        ],
        Rollups =
        [
            new()
            {
                Name = "hr_sku",
                Grain = "hour",
                Dimensions = "sku,country",
                Measures = "amount:sum",
            },
        ],
        EnableAnalyticsRollupPlanning = true,
        AnalyticsRollupSourceIsAppendOnly = true,
        RetentionDays = 365,
    };

    [Fact]
    public void ReferenceTableRegistryValidatesBoundsAndResolvesRefColumns()
    {
        TelemetryEngineOptions ok = RichOptions();
        DimensionRegistry d = new(ok);
        ReferenceTableRegistry reg = new(ok, d);

        Assert.True(reg.Enabled);
        Assert.Equal(2, reg.Declared.Count);
        Assert.Contains("ref.products.category", reg.ColumnNames);
        Assert.True(reg.TryResolveColumn("ref.products.category", out ReferenceColumnRef r));
        Assert.Equal("sku", r.Table.JoinColumn);
        Assert.True(reg.TryResolveColumn("ref.accounts.segment", out ReferenceColumnRef acc));
        Assert.Equal("user_id", acc.Table.JoinColumn);

        Assert.False(reg.TryResolveColumn(null, out _));
        Assert.False(reg.TryResolveColumn("sku", out _));
        Assert.False(reg.TryResolveColumn("ref.", out _));
        Assert.False(reg.TryResolveColumn("ref.products", out _));
        Assert.False(reg.TryResolveColumn("ref.products.", out _));
        Assert.False(reg.TryResolveColumn("ref..category", out _));
        Assert.False(reg.TryResolveColumn("ref.missing.category", out _));
        Assert.False(reg.TryResolveColumn("ref.products.missing", out _));

        Assert.False(ReferenceTableRegistry.TryParseColumn("country", out _, out _));
        Assert.False(ReferenceTableRegistry.TryParseColumn("ref.onlytable", out _, out _));
        Assert.True(ReferenceTableRegistry.TryParseColumn("ref.t.a", out string parsedT, out string parsedA));
        Assert.Equal("t", parsedT);
        Assert.Equal("a", parsedA);

        string ddl = ReferenceTableRegistry.BuildTableDdl("");
        Assert.Contains("ReplacingMergeTree(updated_at)", ddl);
        Assert.Contains("ORDER BY (project_id, tenant_id, table_name, attribute, key_value)", ddl);

        static void AssertInvalid(Action<TelemetryEngineOptions> mutate, string fragment)
        {
            TelemetryEngineOptions bad = new()
            {
                Dimensions = [new() { Name = "sku", Type = "String" }],
                Measures = [new() { Name = "amt", Type = "Int64" }],
            };
            mutate(bad);
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
                () => new ReferenceTableRegistry(Options.Create(bad), new DimensionRegistry(bad)));
            Assert.Contains(fragment, ex.Message);
        }

        AssertInvalid(o => o.MaxReferenceTables = 0, "MaxReferenceTables");
        AssertInvalid(o => o.MaxReferenceTables = 65, "MaxReferenceTables");
        AssertInvalid(o => o.MaxReferenceRowBatch = 0, "MaxReferenceRowBatch");
        AssertInvalid(o => o.MaxReferenceRowBatch = 50_001, "MaxReferenceRowBatch");
        AssertInvalid(o =>
        {
            o.MaxReferenceTables = 1;
            o.ReferenceTables =
            [
                new() { Name = "t1", JoinColumn = "sku", Attributes = [new() { Name = "a" }] },
                new() { Name = "t2", JoinColumn = "sku", Attributes = [new() { Name = "a" }] },
            ];
        }, "exceeds MaxReferenceTables");
        AssertInvalid(o => o.ReferenceTables = [null!], "declaration is null");
        AssertInvalid(o => o.ReferenceTables = [new() { Name = "Bad", JoinColumn = "sku", Attributes = [new() { Name = "a" }] }], "name must match");
        AssertInvalid(o => o.ReferenceTables =
        [
            new() { Name = "dup", JoinColumn = "sku", Attributes = [new() { Name = "a" }] },
            new() { Name = "dup", JoinColumn = "sku", Attributes = [new() { Name = "a" }] },
        ], "duplicated");
        AssertInvalid(o => o.ReferenceTables = [new() { Name = "t1", JoinColumn = "amt", Attributes = [new() { Name = "a" }] }], "joinColumn");
        AssertInvalid(o => o.ReferenceTables = [new() { Name = "t1", JoinColumn = "sku", Attributes = [] }], "between 1 and 16");
        AssertInvalid(o => o.ReferenceTables =
        [
            new()
            {
                Name = "t1",
                JoinColumn = "sku",
                Attributes = [.. Enumerable.Range(0, 17).Select(i => new ReferenceAttributeOptions { Name = $"a{i}" })],
            },
        ], "between 1 and 16");
        AssertInvalid(o => o.ReferenceTables = [new() { Name = "t1", JoinColumn = "sku", Attributes = [null!] }], "attributes[0] is null");
        AssertInvalid(o => o.ReferenceTables = [new() { Name = "t1", JoinColumn = "sku", Attributes = [new() { Name = "Bad" }] }], "name must match");
        AssertInvalid(o => o.ReferenceTables = [new()
        {
            Name = "t1",
            JoinColumn = "sku",
            Attributes = [new() { Name = "a" }, new() { Name = "a" }],
        }], "duplicated");
    }

    [Fact]
    public void SqlGenerationGroupingFilteringAndRollupFencesWorkForSingleAndTenantSet()
    {
        TelemetryEngineOptions opts = RichOptions();
        DimensionRegistry d = new(opts);
        MeasureRegistry m = new(opts, d);
        TenantAttributeRegistry ta = new(opts);
        ComputedDimensionRegistry c = new(opts, d, m);
        ReferenceTableRegistry refs = new(opts, d);
        QueryColumns cols = new(d, ta, c, refs);
        NamedMetricRegistry metrics = new(opts, m, cols);
        EventSegmentRegistry segments = new(opts, cols, m);
        ActorCohortRegistry cohorts = new(opts, cols, m);
        SavedReportRegistry reports = new(opts, metrics, segments, cohorts);
        RollupRegistry rollups = new(opts, d, m, ta);
        foreach (Rollup r in rollups.Declared)
        {
            rollups.MarkRoutable(r);
        }

        Assert.Contains("ref.products.category", cols.GroupByRejectionMessage("groupBy", "missing"));

        FilterParser.Result parsedFilters = FilterParser.Parse(
            [
                "ref.products.category:shoes",
                "ref.products.category!=boots",
                "ref.products.category:in(shoes,hats)",
                "ref.products.category:not_in(socks,gloves)",
                "ref.products.brand:starts_with(ac)",
                "ref.products.brand:is_empty",
                "ref.products.brand:is_not_empty",
                "ref.products.category:",
                "ref.products.category!=",
            ],
            cols, m, 256);
        Assert.Equal(FilterParser.Outcome.Ok, parsedFilters.Outcome);
        Assert.All(parsedFilters.Filters, f => Assert.Equal("sku", f.ReferenceJoinColumn));

        QueryScope singleScope = new()
        {
            ProjectId = "p1",
            TenantId = "t1",
            From = Now.AddHours(-2),
            To = Now,
            Filters = parsedFilters.Filters,
            SegmentTree = segments.Find("shoe_seg")?.CompiledTree,
            Cohort = cohorts.Find("shoe_buyers"),
        };
        List<KeyValuePair<string, object?>> singleParams = ScopeClause.Parameters(singleScope);
        StringBuilder singleSql = new("SELECT count() FROM nealytics_core.global_events");
        ScopeClause.AppendRaw(singleSql, singleScope);
        string renderedSingle = singleSql.ToString();
        Assert.Contains("ifNull(toString(sku), '') IN (SELECT rk FROM (SELECT key_value AS rk, argMax(value, updated_at) AS rv FROM nealytics_core.reference_attributes", renderedSingle);
        Assert.Contains("ifNull(toString(sku), '') NOT IN (SELECT rk FROM", renderedSingle);

        QueryScope setScope = singleScope with { TenantId = "", TenantSet = new() { Attribute = "tier", Value = "ent" } };
        StringBuilder setSql = new("SELECT count() FROM nealytics_core.global_events");
        ScopeClause.AppendRaw(setSql, setScope);
        Assert.Contains("concat(toString(length(tenant_id)), ':', tenant_id, ':', ifNull(toString(sku), '')) IN", setSql.ToString());

        AnalyticsPlanner planner = new(rollups, d, Options.Create(opts));
        Assert.Equal("raw", planner.Select([metrics.Find("ev")!], singleScope, null, "auto", explain: true).Source);
        Assert.Equal("raw", planner.Select([metrics.Find("ev")!], singleScope with { Filters = [], SegmentTree = null, Cohort = null }, reports.Find("by_category"), "auto", explain: true).Source);

        BreakdownRequestResult br = BreakdownRequestFactory.Create(
            "p1", "t1", "events", "ref.products.category", null, ["ref.products.brand:acme"],
            "2090-06-15T00:00:00Z", "2090-06-15T04:00:00Z", null, null, null, null, null,
            cols, m, 100, 24, Now);
        Assert.True(br.Success);
        Assert.Null(RollupPlanner.Select(br.Request, rollups));
        (string brSql, IReadOnlyList<KeyValuePair<string, object?>> brParams) = GetBreakdownQuery.BuildQuery(br.Request);
        Assert.Contains("WITH (SELECT (groupArray(rk), groupArray(rv))", brSql);
        Assert.Contains("transform(concat(toString(length(tenant_id)), ':', tenant_id, ':', ifNull(toString(sku), '')), __ref_map_0.1, __ref_map_0.2, '') AS key", brSql);
        Assert.Contains(brParams, p => p.Key == "refGroup0Table" && (string?)p.Value == "products");

        PivotRequestResult pv = PivotRequestFactory.Create(
            "p1", "t1", "ref.products.category", ["events"], ["ref.products.brand:acme"],
            "2090-06-15T00:00:00Z", "2090-06-15T04:00:00Z", null, null, null, null, null, null,
            cols, m, 100, 24, Now);
        Assert.True(pv.Success);
        Assert.Null(PivotRollupPlanner.Select(pv.Request, rollups));
        (string pvSql, _) = GetPivotQuery.BuildQuery(pv.Request);
        Assert.Contains("__ref_map_0.1, __ref_map_0.2, '') AS key", pvSql);

        (string srSql, _) = GetSavedReportQuery.BuildQuery(new SavedReportRequest(reports.Find("by_category")!, singleScope with { Filters = [], SegmentTree = null, Cohort = null }));
        Assert.Contains("WITH (SELECT (groupArray(rk), groupArray(rv))", srSql);
        Assert.Contains("transform(concat(toString(length(tenant_id)), ':', tenant_id, ':', ifNull(toString(sku), '')), __ref_map_0.1, __ref_map_0.2, ''), toString(country)", srSql);

        TopEventsRequestResult top = TopEventsRequestFactory.Create(
            "p1", "t1", "10", "ref.products.category", cols, m,
            "2090-06-15T00:00:00Z", "2090-06-15T04:00:00Z", null, null, 100, 24, Now);
        Assert.True(top.Success);
        (string topSql, _) = GetTopEventsQuery.BuildQuery(top.Request);
        Assert.Contains("__ref_map_0", topSql);
    }

    [Fact]
    public async Task ReferenceTableIngestionRejectsAllMalformedPayloadsAndParsesCsvAndNdjson()
    {
        ReferenceTable table = new("products", "sku", ["category", "brand"]);

        Assert.False(ReferenceTableIngestion.ParseJsonPayload(null, table, ServerPolicy, 10).Success);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { ProjectId = new string('p', 257), TenantId = "t1", Rows = [new()] }, table, ServerPolicy, 10).Success);
        Assert.Equal(403, ReferenceTableIngestion.ParseJsonPayload(new() { ProjectId = "p2", TenantId = "t1", Rows = [new()] }, table, ServerPolicy, 10).StatusCode);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { TenantId = "t1", Rows = [] }, table, ServerPolicy, 10).Success);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { TenantId = "t1", Rows = [new(), new()] }, table, ServerPolicy, 1).Success);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { TenantId = "bad\nt", Rows = [new()] }, table, ServerPolicy, 10).Success);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { TenantId = "t1", Rows = [null!] }, table, ServerPolicy, 10).Success);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { Rows = [new() { Key = "k1", Attributes = new() { ["category"] = "x" } }] }, table, ServerPolicy, 10).Success);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { TenantId = "t1", Rows = [new() { Key = "" }] }, table, ServerPolicy, 10).Success);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { TenantId = "t1", Rows = [new() { Key = "k1", Attributes = new() }] }, table, ServerPolicy, 10).Success);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { TenantId = "t1", Rows = [new() { Key = "k1", Attributes = new() { ["unknown"] = "v" } }] }, table, ServerPolicy, 10).Success);
        Assert.False(ReferenceTableIngestion.ParseJsonPayload(new() { TenantId = "t1", Rows = [new() { Key = "k1", Attributes = new() { ["category"] = new string('v', 257) } }] }, table, ServerPolicy, 10).Success);

        ReferenceUpsertParseResult jsonOk = ReferenceTableIngestion.ParseJsonPayload(
            new() { TenantId = "t1", Rows = [new() { Key = "k1", Attributes = new() { ["category"] = "shoes", ["brand"] = null } }] },
            table, ServerPolicy, 10);
        Assert.True(jsonOk.Success);
        Assert.Equal(2, jsonOk.Rows.Count);
        Assert.Equal(string.Empty, jsonOk.Rows[1].Value);

        static async Task<ReferenceUpsertParseResult> RunCsv(string csv, string? tenantId = "t1", int maxRows = 10)
        {
            await using MemoryStream ms = new(Encoding.UTF8.GetBytes(csv));
            return await ReferenceTableIngestion.ParseCsvAsync(
                PipeReader.Create(ms), tableStatic(), "p1", tenantId, 4096, maxRows, CancellationToken.None);
            static ReferenceTable tableStatic() => new("products", "sku", ["category", "brand"]);
        }

        Assert.False((await RunCsv("sku,category\nk1,shoes\n", tenantId: "bad\nt")).Success);
        Assert.False((await RunCsv("")).Success);
        Assert.False((await RunCsv("sku,key,category\n")).Success);
        Assert.False((await RunCsv("sku,tenant_id,tenantId,category\n")).Success);
        Assert.False((await RunCsv("sku,unknown\n")).Success);
        Assert.False((await RunCsv("sku\nk1\n")).Success);
        Assert.False((await RunCsv("sku,category\nk1,shoes\n", tenantId: "")).Success);
        Assert.False((await RunCsv("sku,category\nk1\n")).Success);
        Assert.False((await RunCsv("sku,category\nk1,shoes\nk2,boots\n", maxRows: 1)).Success);
        Assert.False((await RunCsv("sku,category\n,shoes\n")).Success);
        Assert.False((await RunCsv($"sku,category\nk1,{new string('x', 257)}\n")).Success);
        ReferenceUpsertParseResult csvOk = await RunCsv("tenant_id,sku,category,brand\nt9,s1,shoes,acme\n", tenantId: null);
        Assert.True(csvOk.Success);
        Assert.Equal("t9", csvOk.Rows[0].TenantId);

        static async Task<ReferenceUpsertParseResult> RunNdjson(byte[] raw, string? tenantId = "t1", int lineLimit = 4096, int maxRows = 10)
        {
            await using MemoryStream ms = new(raw);
            return await ReferenceTableIngestion.ParseNdjsonAsync(
                ms, new ReferenceTable("products", "sku", ["category", "brand"]), "p1", tenantId, lineLimit, maxRows, CancellationToken.None);
        }

        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"key\":\"k1\",\"category\":\"s\"}\n"), lineLimit: 5)).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("[]\n"))).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"tenantId\":123,\"key\":\"k1\",\"category\":\"s\"}\n"))).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"key\":true,\"category\":\"s\"}\n"))).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"key\":\"k1\",\"category\":{}}\n"))).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"key\":\"k1\",\"unknown\":\"s\"}\n"))).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"key\":\"k1\"}\n"))).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{bad json}\n"))).Success);
        Assert.False((await RunNdjson([0xFF, 0xFE, (byte)'\n'])).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"key\":\"k1\",\"category\":\"s\"}\n"), tenantId: "bad\nt")).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"key\":\"k1\",\"category\":\"s\"}\n{\"key\":\"k2\",\"category\":\"b\"}\n"), maxRows: 1)).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"tenant_id\":\"bad\\nt\",\"key\":\"k1\",\"category\":\"s\"}\n"), tenantId: null)).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("{\"tenant_id\":\"t1\",\"category\":\"s\"}\n"), tenantId: null)).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes($"{{\"key\":\"k1\",\"category\":\"{new string('x', 257)}\"}}\n"))).Success);
        Assert.False((await RunNdjson(Encoding.UTF8.GetBytes("\n"))).Success);
        ReferenceUpsertParseResult ndOk = await RunNdjson(Encoding.UTF8.GetBytes("\n{\"sku\":42,\"category\":true,\"brand\":null}\n"));
        Assert.True(ndOk.Success);
        Assert.Equal("42", ndOk.Rows[0].KeyValue);
        Assert.Equal("true", ndOk.Rows[0].Value);
        Assert.Equal("", ndOk.Rows[1].Value);

        List<KeyValuePair<string, object?>> paramList = [];
        ReferenceLookupSql.AddFilterParameters(paramList, "country", "f0");
        Assert.Empty(paramList);
        ReferenceLookupSql.AddFilterParameters(paramList, "ref.products.category", "f1");
        Assert.Equal(2, paramList.Count);
    }

    [Fact]
    public void ProjectSchemaUnionReloadGuardAndValidateConfigEnforceReferenceTableContracts()
    {
        TelemetryEngineOptions opts = RichOptions();
        ProjectContext baseCtx = ProjectContext.Compile("p1", opts);

        TelemetryEngineOptions match = new()
        {
            Dimensions = [new() { Name = "sku", Type = "LowCardinality" }],
            ReferenceTables = [new() { Name = "products", JoinColumn = "sku", Attributes = [new() { Name = "category" }] }],
        };
        ProjectContext goodOther = ProjectContext.Compile("p3", match);
        StorageSchema merged = ProjectSchemaUnion.Compile(opts, baseCtx, [goodOther]);
        Assert.NotNull(merged);

        TelemetryEngineOptions mismatch = new()
        {
            Dimensions = [new() { Name = "sku", Type = "String" }],
            ReferenceTables = [new() { Name = "products", JoinColumn = "country", Attributes = [new() { Name = "category" }] }],
        };
        ProjectContext badOther = ProjectContext.Compile("p2", mismatch);
        Assert.Throws<InvalidOperationException>(() => ProjectSchemaUnion.Compile(opts, baseCtx, [badOther]));

        TelemetryEngineOptions matchingExtra = new()
        {
            Dimensions = [new() { Name = "sku", Type = "LowCardinality" }],
            ReferenceTables = [new() { Name = "products", JoinColumn = "sku", Attributes = [new() { Name = "brand" }, new() { Name = "tier" }] }],
        };
        ProjectContext extraOther = ProjectContext.Compile("p4", matchingExtra);
        Assert.NotNull(ProjectSchemaUnion.Compile(opts, baseCtx, [extraOther]));

        Assert.Throws<InvalidOperationException>(() =>
        {
            QueryFilter orphan = QueryFilter.Equals("ref.products.category", "shoes");
            ReferenceLookupSql.AppendFilterPredicate(new StringBuilder(), in orphan, "p", "q", "t1", null);
        });
        Assert.False(baseCtx.Columns.TryResolveReference("country", out _));
        Assert.True(baseCtx.Columns.TryResolveReference("ref.products.category", out ReferenceColumnRef refCol));
        Assert.Equal("sku", refCol.Table.JoinColumn);
        Assert.Equal("category", refCol.Attribute);
        Assert.False(ReferenceTableRegistry.TryParseColumn("ref.products", out _, out _));

        TelemetryEngineOptions emptyOpts = new();
        ProjectContext emptyBase = ProjectContext.Compile("base", emptyOpts);
        StorageSchema before = ProjectSchemaUnion.Compile(emptyOpts, emptyBase, []);
        StorageSchema withRefs = ProjectSchemaUnion.Compile(opts, baseCtx, []);
        Assert.True(ReloadCompatibilityGuard.RequiresStorageReconciliation(emptyOpts, before, opts, withRefs));

        TelemetryEngineOptions droppedAttr = RichOptions();
        droppedAttr.ReferenceTables[0].Attributes.RemoveAt(1);
        StorageSchema droppedSchema = ProjectSchemaUnion.Compile(droppedAttr, ProjectContext.Compile("p1", droppedAttr), []);
        IReadOnlyList<string> reasons = ReloadCompatibilityGuard.Check(opts, withRefs, droppedAttr, droppedSchema);
        Assert.Contains("reference_attribute_removed:products.brand", reasons);

        droppedAttr.ReferenceTables[0] = new() { Name = "products", JoinColumn = "country", Attributes = [new() { Name = "category" }] };
        StorageSchema modifiedSchema = ProjectSchemaUnion.Compile(droppedAttr, ProjectContext.Compile("p1", droppedAttr), []);
        Assert.Contains("reference_table_removed_or_modified:products",
            ReloadCompatibilityGuard.Check(opts, withRefs, droppedAttr, modifiedSchema));

        string json = JsonSerializer.Serialize(new SchemaResponse
        {
            ReferenceTables = baseCtx.ReferenceTables!.Declared,
        }, TelemetryAotContext.Default.SchemaResponse);
        Assert.Contains("\"referenceTables\"", json);
    }

    [Fact]
    public async Task UpsertAndImportReferenceTableEndpointsValidateAuthLimitsAndWriteCleanly()
    {
        await using EndpointFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage unauth = await client.PutAsync("/api/v1/telemetry/references/products",
            new StringContent("{\"rows\":[]}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        using HttpRequestMessage forbiddenRole = new(HttpMethod.Put, "/api/v1/telemetry/references/products");
        forbiddenRole.Headers.Add("X-Project-Key", "pub-ref");
        forbiddenRole.Content = new StringContent("{\"rows\":[]}", Encoding.UTF8, "application/json");
        using HttpResponseMessage roleResp = await client.SendAsync(forbiddenRole);
        Assert.Equal(HttpStatusCode.Forbidden, roleResp.StatusCode);

        using HttpRequestMessage wrongProject = new(HttpMethod.Put, "/api/v1/telemetry/references/products");
        wrongProject.Headers.Add("X-Project-Key", "srv-ref");
        wrongProject.Content = new StringContent("{\"projectId\":\"other\",\"rows\":[]}", Encoding.UTF8, "application/json");
        using HttpResponseMessage wrongProjResp = await client.SendAsync(wrongProject);
        Assert.Equal(HttpStatusCode.Forbidden, wrongProjResp.StatusCode);

        using HttpRequestMessage notFound = new(HttpMethod.Put, "/api/v1/telemetry/references/missing");
        notFound.Headers.Add("X-Project-Key", "srv-ref");
        notFound.Content = new StringContent("{\"tenantId\":\"t1\",\"rows\":[{\"key\":\"s1\",\"attributes\":{\"category\":\"shoes\"}}]}", Encoding.UTF8, "application/json");
        using HttpResponseMessage nfResp = await client.SendAsync(notFound);
        Assert.Equal(HttpStatusCode.NotFound, nfResp.StatusCode);

        using HttpRequestMessage badJson = new(HttpMethod.Put, "/api/v1/telemetry/references/products");
        badJson.Headers.Add("X-Project-Key", "srv-ref");
        badJson.Content = new StringContent("{bad", Encoding.UTF8, "application/json");
        using HttpResponseMessage badJsonResp = await client.SendAsync(badJson);
        Assert.Equal(HttpStatusCode.BadRequest, badJsonResp.StatusCode);

        using HttpRequestMessage missingProject = new(HttpMethod.Put, "/api/v1/telemetry/references/products");
        missingProject.Headers.Add("X-Project-Key", "srv-unpinned");
        missingProject.Content = new StringContent("{\"rows\":[]}", Encoding.UTF8, "application/json");
        using HttpResponseMessage missingProjResp = await client.SendAsync(missingProject);
        Assert.Equal(HttpStatusCode.BadRequest, missingProjResp.StatusCode);

        using HttpRequestMessage badPayload = new(HttpMethod.Put, "/api/v1/telemetry/references/products");
        badPayload.Headers.Add("X-Project-Key", "srv-ref");
        badPayload.Content = new StringContent("{\"tenantId\":\"t1\",\"rows\":[]}", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badPayload)).StatusCode);

        using HttpRequestMessage validPut = new(HttpMethod.Put, "/api/v1/telemetry/references/products");
        validPut.Headers.Add("X-Project-Key", "srv-ref");
        validPut.Content = new StringContent(
            "{\"tenantId\":\"t1\",\"rows\":[{\"key\":\"s1\",\"attributes\":{\"category\":\"shoes\"}}]}",
            Encoding.UTF8, "application/json");
        using HttpResponseMessage okPut = await client.SendAsync(validPut);
        Assert.Equal(HttpStatusCode.OK, okPut.StatusCode);
        Assert.Equal(1, factory.Writer.Writes);

        using HttpRequestMessage csvMissing = new(HttpMethod.Post, "/api/v1/telemetry/import/csv?referenceTable=missing&tenantId=t1");
        csvMissing.Headers.Add("X-Project-Key", "srv-ref");
        csvMissing.Content = new StringContent("sku,category\ns1,shoes\n", Encoding.UTF8, "text/csv");
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(csvMissing)).StatusCode);

        using HttpRequestMessage csvBad = new(HttpMethod.Post, "/api/v1/telemetry/import/csv?referenceTable=products&tenantId=t1");
        csvBad.Headers.Add("X-Project-Key", "srv-ref");
        csvBad.Content = new StringContent("sku,unknown\ns1,shoes\n", Encoding.UTF8, "text/csv");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(csvBad)).StatusCode);

        using HttpRequestMessage csvOk = new(HttpMethod.Post, "/api/v1/telemetry/import/csv?referenceTable=products&tenantId=t1");
        csvOk.Headers.Add("X-Project-Key", "srv-ref");
        csvOk.Content = new StringContent("sku,category\ns1,shoes\n", Encoding.UTF8, "text/csv");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(csvOk)).StatusCode);

        using HttpRequestMessage ndMissing = new(HttpMethod.Post, "/api/v1/telemetry/import/ndjson?referenceTable=missing&tenantId=t1");
        ndMissing.Headers.Add("X-Project-Key", "srv-ref");
        ndMissing.Content = new StringContent("{\"sku\":\"s1\",\"category\":\"shoes\"}\n", Encoding.UTF8, "application/x-ndjson");
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(ndMissing)).StatusCode);

        using HttpRequestMessage ndBad = new(HttpMethod.Post, "/api/v1/telemetry/import/ndjson?referenceTable=products&tenantId=t1");
        ndBad.Headers.Add("X-Project-Key", "srv-ref");
        ndBad.Content = new StringContent("{bad\n", Encoding.UTF8, "application/x-ndjson");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(ndBad)).StatusCode);

        using HttpRequestMessage ndOk = new(HttpMethod.Post, "/api/v1/telemetry/import/ndjson?referenceTable=products&tenantId=t1");
        ndOk.Headers.Add("X-Project-Key", "srv-ref");
        ndOk.Content = new StringContent("{\"sku\":\"s1\",\"category\":\"shoes\"}\n", Encoding.UTF8, "application/x-ndjson");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(ndOk)).StatusCode);
        ReferenceTableRegistry regMax = new(new TelemetryEngineOptions
        {
            MaxReferenceTables = 1,
            MaxReferenceRowBatch = 50_000,
            ReferenceTables =
            [
                new()
                {
                    Name = "z_tbl",
                    JoinColumn = "sku",
                    Attributes = Enumerable.Range(0, 16).Select(i => new ReferenceAttributeOptions { Name = $"a{i:D2}" }).ToList(),
                },
            ],
        }, new DimensionRegistry(new TelemetryEngineOptions { Dimensions = [new() { Name = "sku", Type = "String" }] }));
        Assert.Equal("ref.z_tbl.a00", regMax.ColumnNames[0]);
        Assert.Equal("ref.z_tbl.a15", regMax.ColumnNames[^1]);
        Assert.Single(regMax.Declared);

        // ParseJsonPayload boundaries + ReferenceLookupSql exact SQL clauses.
        ReferenceTable tbl = new("products", "sku", ["category", "brand"]);
        ReferenceUpsertParseResult ok256 = ReferenceTableIngestion.ParseJsonPayload(
            new()
            {
                ProjectId = new string('p', 256),
                TenantId = new string('t', 256),
                Rows = [new() { Key = new string('k', 256), Attributes = new() { ["category"] = new string('v', 256) } }],
            },
            tbl,
            new(IngestionKeyScope.Unscoped, null, EventTypePattern.None),
            maxRows: 1);
        Assert.True(ok256.Success);
        Assert.Null(ok256.ErrorMessage);
        Assert.Equal(new string('p', 256), ok256.ProjectId);
        Assert.Equal(1, ok256.KeyCount);

        StringBuilder refSql = new();
        QueryFilter eqEmpty = QueryFilter.Equals("ref.products.category", "") with { ReferenceJoinColumn = "sku" };
        ReferenceLookupSql.AppendFilterPredicate(refSql, in eqEmpty, "p0", "f0", null, new TenantSet { Attribute = "tier", Value = "ent" });
        Assert.Contains("NOT IN (SELECT rk FROM", refSql.ToString());
        Assert.Contains("concat(toString(length(tenant_id)), ':', tenant_id, ':', key_value)", refSql.ToString());

        refSql.Clear();
        QueryFilter isNotEmpty = QueryFilter.IsNotEmpty("ref.products.category") with { ReferenceJoinColumn = "sku" };
        ReferenceLookupSql.AppendFilterPredicate(refSql, in isNotEmpty, "p1", "f1", "t1", null);
        Assert.Contains("IN (SELECT rk FROM", refSql.ToString());
        Assert.Contains("refGroup", ReferenceLookupSql.TableParameter(2) + "/" + ReferenceLookupSql.AttributeParameter(2));

        List<KeyValuePair<string, object?>> grpParams = [];
        ReferenceLookupSql.AddGroupParameter(grpParams, "country", 0);
        Assert.Empty(grpParams);
        ReferenceLookupSql.AddGroupParameter(grpParams, "ref.products.category", 1);
        Assert.Equal(2, grpParams.Count);

        using JsonDocument putDoc = JsonDocument.Parse(await okPut.Content.ReadAsStringAsync());
        Assert.Equal("products", putDoc.RootElement.GetProperty("table").GetString());
        Assert.Equal(1, putDoc.RootElement.GetProperty("keys").GetInt32());
        Assert.Equal(1, putDoc.RootElement.GetProperty("values").GetInt32());

        using HttpRequestMessage overLimitPut = new(HttpMethod.Put, "/api/v1/telemetry/references/products");
        overLimitPut.Headers.Add("X-Project-Key", "srv-ref");
        overLimitPut.Content = new StringContent(new string(' ', 2_000_000), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(overLimitPut)).StatusCode);

        using HttpRequestMessage wrongProjectPut = new(HttpMethod.Put, "/api/v1/telemetry/references/products");
        wrongProjectPut.Headers.Add("X-Project-Key", "srv-ref");
        wrongProjectPut.Content = new StringContent(
            "{\"projectId\":\"other\",\"tenantId\":\"t1\",\"rows\":[{\"key\":\"s1\",\"attributes\":{\"category\":\"shoes\"}}]}",
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(wrongProjectPut)).StatusCode);

        Assert.Equal(3, factory.Writer.Writes);
    }

    private sealed class StubWriter : IReferenceAttributeWriter
    {
        public int Writes { get; private set; }
        public Task WriteAsync(string projectId, IReadOnlyList<ReferenceAttributeRow> rows, DateTime updatedAtUtc, CancellationToken cancellationToken)
        {
            Writes++;
            return Task.CompletedTask;
        }
    }

    private sealed class EndpointFactory : NoDatabaseWebFactory
    {
        public StubWriter Writer { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:EnableCsvImport", "true");
            builder.UseSetting("TelemetryEngine:EnableNdjsonImport", "true");
            builder.UseSetting("TelemetryEngine:Dimensions:0:Name", "sku");
            builder.UseSetting("TelemetryEngine:Dimensions:0:Type", "String");
            builder.UseSetting("TelemetryEngine:ReferenceTables:0:Name", "products");
            builder.UseSetting("TelemetryEngine:ReferenceTables:0:JoinColumn", "sku");
            builder.UseSetting("TelemetryEngine:ReferenceTables:0:Attributes:0:Name", "category");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Key", "pub-ref");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Scope", "public");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:ProjectId", "p");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Key", "srv-ref");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:ProjectId", "p");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:Key", "srv-unpinned");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:Scope", "server");
            builder.ConfigureServices(services => services.AddSingleton<IReferenceAttributeWriter>(Writer));
        }
    }
}
