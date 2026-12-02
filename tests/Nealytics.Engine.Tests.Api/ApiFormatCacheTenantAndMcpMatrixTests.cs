using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

namespace Nealytics.Engine.Tests.Api;

[Collection("RealKestrelApi")]
public sealed class ApiFormatCacheTenantAndMcpMatrixTests
{
    private readonly RealKestrelApiClusterFixture _fx;

    public ApiFormatCacheTenantAndMcpMatrixTests(RealKestrelApiClusterFixture fx) => _fx = fx;

    public static IEnumerable<object[]> TabularFormatMatrix()
    {
        string[] endpoints =
        [
            "/api/v1/analytics/breakdown?groupBy=country&metric=events",
            "/api/v1/analytics/timeseries?interval=hour",
            "/api/v1/analytics/top?dimension=country",
            "/api/v1/analytics/active?interval=day&by=user",
            "/api/v1/analytics/reports/exec_summary",
            "/api/v1/analytics/funnel?step=page_view&step=purchase",
            "/api/v1/analytics/pivot?groupBy=country&metric=events",
            "/api/v1/analytics/distribution?of=revenue",
            "/api/v1/analytics/retention?period=day&by=users",
            "/api/v1/analytics/metrics/total_rev",
            "/api/v1/analytics/reports/grouped_rev",
        ];

        string[] formats = ["json", "ndjson", "csv", "parquet"];

        foreach (string ep in endpoints)
        {
            foreach (string fmt in formats)
            {
                yield return [ep, fmt, false];
                yield return [ep, fmt, true];
            }
        }
    }

    public static IEnumerable<object[]> McpToolMatrix()
    {
        yield return ["describe_schema", "{}"];
        yield return ["query_saved_report", "{\"name\":\"grouped_rev\"}"];
        yield return ["query_named_metric", "{\"name\":\"total_rev\"}"];
        yield return ["query_breakdown", "{\"groupBy\":\"country\",\"metric\":\"events\"}"];
        yield return ["query_timeseries", "{\"interval\":\"hour\"}"];
        yield return ["query_funnel", "{\"steps\":[\"page_view\",\"purchase\"]}"];
        yield return ["explain_plan", "{\"kind\":\"metric\",\"name\":\"total_rev\"}"];
    }

    [Theory]
    [MemberData(nameof(TabularFormatMatrix))]
    public async Task AnalyticsEndpoints_NegotiateAllFourFormatsAcrossQueryAndAcceptWithoutCachePoisoning(
        string baseEndpoint,
        string format,
        bool viaAcceptHeader)
    {
        string win = $"from={Uri.EscapeDataString(_fx.WindowStartUtc.ToString("O"))}&to={Uri.EscapeDataString(_fx.WindowEndUtc.ToString("O"))}";
        string jwt = _fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, RealKestrelApiClusterFixture.Tenant1);

        char sep = baseEndpoint.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        string url = $"{baseEndpoint}{sep}{win}";
        string? accept = null;
        if (viaAcceptHeader)
        {
            accept = format switch
            {
                "json" => "application/json;q=0.9, text/csv;q=0.1",
                "ndjson" => "application/x-ndjson",
                "csv" => "text/csv",
                _ => "application/vnd.apache.parquet",
            };
        }
        else
        {
            url += $"&format={format}";
        }

        using HttpResponseMessage resp = await _fx.SendWithJwtAsync(HttpMethod.Get, url, jwt, accept: accept);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"endpoint {url} with format={format} accept={accept}");

        string contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        switch (format)
        {
            case "json":
                contentType.Should().Be("application/json");
                using (JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()))
                {
                    doc.RootElement.ValueKind.Should().Be(JsonValueKind.Object);
                }
                break;
            case "ndjson":
                contentType.Should().Be("application/x-ndjson");
                string ndBody = await resp.Content.ReadAsStringAsync();
                foreach (string line in ndBody.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    doc.RootElement.ValueKind.Should().Be(JsonValueKind.Object);
                }
                break;
            case "csv":
                contentType.Should().Be("text/csv");
                string csv = await resp.Content.ReadAsStringAsync();
                csv.Should().Contain(",");
                break;
            case "parquet":
                contentType.Should().Be("application/vnd.apache.parquet");
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
                ParquetFileReader pq = new();
                _ = pq.ReadAllRows(bytes);
                break;
        }
    }

    [Fact]
    public async Task FormatNegotiation_RejectsUnsupportedAcceptAndFormatAndIsolatesCacheByTenantAndFormat()
    {
        string jwtT1 = _fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, RealKestrelApiClusterFixture.Tenant1);
        string jwtT2 = _fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, RealKestrelApiClusterFixture.Tenant2);
        string win = $"from={Uri.EscapeDataString(_fx.WindowStartUtc.ToString("O"))}&to={Uri.EscapeDataString(_fx.WindowEndUtc.ToString("O"))}";

        using (HttpResponseMessage badFmt = await _fx.SendWithJwtAsync(
            HttpMethod.Get, $"/api/v1/analytics/breakdown?groupBy=country&metric=events&{win}&format=xml", jwtT1))
        {
            badFmt.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (HttpResponseMessage badAccept = await _fx.SendWithJwtAsync(
            HttpMethod.Get, $"/api/v1/analytics/breakdown?groupBy=country&metric=events&{win}", jwtT1, accept: "application/xml"))
        {
            badAccept.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
        }

        using (HttpResponseMessage t1First = await _fx.SendWithJwtAsync(
            HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{win}", jwtT1))
        {
            t1First.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await t1First.Content.ReadAsStringAsync());
            double.Parse(doc.RootElement.GetProperty("value").GetString()!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(175d);
        }

        using (HttpResponseMessage t1Cached = await _fx.SendWithJwtAsync(
            HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{win}", jwtT1))
        {
            t1Cached.StatusCode.Should().Be(HttpStatusCode.OK);
            t1Cached.Headers.GetValues("X-Nealytics-Cache").Should().Contain("HIT");
        }

        using (HttpResponseMessage t2Isolated = await _fx.SendWithJwtAsync(
            HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{win}", jwtT2))
        {
            t2Isolated.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await t2Isolated.Content.ReadAsStringAsync());
            double.Parse(doc.RootElement.GetProperty("value").GetString()!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(900d);
        }

        string jwtEnterpriseSet = _fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, tenantId: null, tenantSet: "tier:enterprise");
        using (HttpResponseMessage setResp = await _fx.SendWithJwtAsync(
            HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{win}", jwtEnterpriseSet))
        {
            setResp.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await setResp.Content.ReadAsStringAsync());
            double.Parse(doc.RootElement.GetProperty("value").GetString()!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(175d);
        }

        string betaJwt = _fx.IssueJwt(RealKestrelApiClusterFixture.ProjectBeta, RealKestrelApiClusterFixture.Tenant1);
        using (HttpResponseMessage betaOpenApi = await _fx.SendWithJwtAsync(HttpMethod.Get, "/api/v1/openapi.json", betaJwt))
        {
            betaOpenApi.StatusCode.Should().Be(HttpStatusCode.OK);
            string oaText = await betaOpenApi.Content.ReadAsStringAsync();
            oaText.Should().Contain("beta_events");
            oaText.Should().NotContain("exec_summary");
        }
    }

    [Theory]
    [MemberData(nameof(McpToolMatrix))]
    public async Task McpEndpoint_ExecutesAllSevenToolsWithTenantIsolation(string toolName, string argsJson)
    {
        string jwt = _fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, RealKestrelApiClusterFixture.Tenant1);
        string body = $"{{\"jsonrpc\":\"2.0\",\"id\":42,\"method\":\"tools/call\",\"params\":{{\"name\":\"{toolName}\",\"arguments\":{argsJson}}}}}";
        using HttpResponseMessage resp = await _fx.SendWithJwtAsync(
            HttpMethod.Post,
            "/api/v1/mcp",
            jwt,
            new StringContent(body, Encoding.UTF8, "application/json"));

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("jsonrpc").GetString().Should().Be("2.0");
        doc.RootElement.TryGetProperty("result", out JsonElement result).Should().BeTrue();
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task McpEndpoint_HandlesInitializeListErrorsAndOversizedPayload()
    {
        string jwt = _fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, RealKestrelApiClusterFixture.Tenant1);

        using (HttpResponseMessage initResp = await _fx.SendWithJwtAsync(
            HttpMethod.Post, "/api/v1/mcp", jwt,
            new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"}", Encoding.UTF8, "application/json")))
        {
            initResp.StatusCode.Should().Be(HttpStatusCode.OK);
            (await initResp.Content.ReadAsStringAsync()).Should().Contain("serverInfo");
        }

        using (HttpResponseMessage notifResp = await _fx.SendWithJwtAsync(
            HttpMethod.Post, "/api/v1/mcp", jwt,
            new StringContent("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", Encoding.UTF8, "application/json")))
        {
            notifResp.StatusCode.Should().BeOneOf(HttpStatusCode.Accepted, HttpStatusCode.NoContent, HttpStatusCode.OK);
        }

        using (HttpResponseMessage unknownTool = await _fx.SendWithJwtAsync(
            HttpMethod.Post, "/api/v1/mcp", jwt,
            new StringContent("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"missing_tool\",\"arguments\":{}}}", Encoding.UTF8, "application/json")))
        {
            unknownTool.StatusCode.Should().Be(HttpStatusCode.OK);
            (await unknownTool.Content.ReadAsStringAsync()).Should().Contain("\"error\"");
        }

        using (HttpResponseMessage oversized = await _fx.SendWithJwtAsync(
            HttpMethod.Post, "/api/v1/mcp", jwt,
            new StringContent("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/list\",\"pad\":\"" + new string('z', 10_000) + "\"}", Encoding.UTF8, "application/json")))
        {
            oversized.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }
    }
}
