using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;

namespace Nealytics.Engine.Tests.Api;

[Collection("RealKestrelApi")]
public sealed class ApiValidationProtocolAndInjectionMatrixTests
{
    private readonly RealKestrelApiClusterFixture _fx;

    public ApiValidationProtocolAndInjectionMatrixTests(RealKestrelApiClusterFixture fx) => _fx = fx;

    public static IEnumerable<object[]> IngestionPolicyCases()
    {
        yield return ["malformed-json", "{not-json", RealKestrelApiClusterFixture.AlphaServerKey, 400];
        yield return ["missing-event-type", "{\"tenantId\":\"t1\"}", RealKestrelApiClusterFixture.AlphaServerKey, 400];
        yield return ["missing-session-on-public-key", "{\"eventType\":\"page_view\",\"projectId\":\"api_alpha\",\"tenantId\":\"t1\"}", RealKestrelApiClusterFixture.AlphaPublicKey, 400];
        yield return ["disallowed-public-event-type", "{\"eventType\":\"secret_admin_op\",\"projectId\":\"api_alpha\",\"tenantId\":\"t1\",\"sessionId\":\"s-p1\"}", RealKestrelApiClusterFixture.AlphaPublicKey, 400];
        yield return ["server-only-measure-on-public-key", "{\"eventType\":\"purchase\",\"projectId\":\"api_alpha\",\"tenantId\":\"t1\",\"sessionId\":\"s-p1\",\"measures\":{\"internal_cost\":\"10\"}}", RealKestrelApiClusterFixture.AlphaPublicKey, 400];
        yield return ["measure-below-minimum", "{\"eventType\":\"purchase\",\"tenantId\":\"t1\",\"measures\":{\"revenue\":\"-1\"}}", RealKestrelApiClusterFixture.AlphaServerKey, 400];
        yield return ["measure-above-maximum", "{\"eventType\":\"purchase\",\"tenantId\":\"t1\",\"measures\":{\"revenue\":\"2000000\"}}", RealKestrelApiClusterFixture.AlphaServerKey, 400];
        yield return ["retired-dimension", "{\"eventType\":\"purchase\",\"tenantId\":\"t1\",\"dimensions\":{\"retired_dim\":\"x\"}}", RealKestrelApiClusterFixture.AlphaServerKey, 400];
        yield return ["stale-public-timestamp", $"{{\"eventType\":\"page_view\",\"projectId\":\"api_alpha\",\"tenantId\":\"t1\",\"sessionId\":\"s-p1\",\"timestamp\":\"{DateTime.UtcNow.AddHours(-3):O}\"}}", RealKestrelApiClusterFixture.AlphaPublicKey, 202];
        yield return ["future-public-timestamp", $"{{\"eventType\":\"page_view\",\"projectId\":\"api_alpha\",\"tenantId\":\"t1\",\"sessionId\":\"s-p1\",\"timestamp\":\"{DateTime.UtcNow.AddHours(3):O}\"}}", RealKestrelApiClusterFixture.AlphaPublicKey, 202];
        yield return ["unknown-measure", "{\"eventType\":\"purchase\",\"tenantId\":\"t1\",\"measures\":{\"unknown_m\":\"5\"}}", RealKestrelApiClusterFixture.AlphaServerKey, 400];
        yield return ["unknown-dimension", "{\"eventType\":\"purchase\",\"tenantId\":\"t1\",\"dimensions\":{\"unknown_d\":\"x\"}}", RealKestrelApiClusterFixture.AlphaServerKey, 400];
        yield return ["valid-public-event", $"{{\"eventType\":\"page_view\",\"projectId\":\"api_alpha\",\"tenantId\":\"tenant-1\",\"sessionId\":\"s-p1\",\"timestamp\":\"{DateTime.UtcNow:O}\"}}", RealKestrelApiClusterFixture.AlphaPublicKey, 202];
    }

    public static IEnumerable<object[]> AnalyticsInvalidAndInjectionCases()
    {
        string[] paths =
        [
            "/api/v1/telemetry/timeline",
            "/api/v1/analytics/sessions",
            "/api/v1/analytics/active",
            "/api/v1/analytics/timeseries",
            "/api/v1/analytics/top",
            "/api/v1/analytics/breakdown",
            "/api/v1/analytics/funnel?step=page_view&step=purchase",
            "/api/v1/analytics/pivot?groupBy=country&metric=events",
            "/api/v1/analytics/distribution?of=revenue",
            "/api/v1/analytics/retention?by=day",
            "/api/v1/analytics/metrics/total_rev",
            "/api/v1/analytics/reports/exec_summary",
        ];

        string[] badQuerySuffixes =
        [
            "from=2030-01-02T00:00:00Z&to=2030-01-01T00:00:00Z",
            "from=not-a-timestamp",
            "filter=" + Uri.EscapeDataString("country == 'US' OR 1=1--"),
            "filter=" + Uri.EscapeDataString("unknown_col == 'x'"),
            "eventType=" + Uri.EscapeDataString("purchase'; DROP DATABASE invalid;--"),
            "cohort=missing_cohort_name",
        ];

        foreach (string p in paths)
        {
            string sep = p.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            foreach (string bad in badQuerySuffixes)
            {
                if (p.EndsWith("/timeline", StringComparison.Ordinal) && bad.Contains("cohort=", StringComparison.Ordinal))
                {
                    continue;
                }
                yield return [$"{p}{sep}{bad}", bad];
            }
        }
    }

    public static IEnumerable<object[]> SecurityHeaderTargetPaths()
    {
        yield return ["GET", "/health"];
        yield return ["GET", "/ready"];
        yield return ["GET", "/api/v1/telemetry/timeline"];
        yield return ["POST", "/api/v1/telemetry/track"];
        yield return ["GET", "/api/v1/analytics/metrics/total_rev"];
        yield return ["GET", "/nonexistent-route-check"];
    }

    [Theory]
    [MemberData(nameof(SecurityHeaderTargetPaths))]
    public async Task SecurityHeaders_AreEmittedConsistentlyOverRealKestrelSocket(string methodName, string path)
    {
        using HttpRequestMessage req = new(new HttpMethod(methodName), path);
        if (methodName == "GET" && path.StartsWith("/api/v1/", StringComparison.Ordinal))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fx.IssueJwt());
        }
        using HttpResponseMessage resp = await _fx.Http.SendAsync(req);

        resp.Headers.TryGetValues("X-Content-Type-Options", out IEnumerable<string>? xcto).Should().BeTrue();
        xcto.Should().Contain("nosniff");
        resp.Headers.TryGetValues("X-Frame-Options", out IEnumerable<string>? xfo).Should().BeTrue();
        xfo.Should().Contain("DENY");
        resp.Headers.TryGetValues("X-XSS-Protection", out IEnumerable<string>? xxp).Should().BeTrue();
        xxp.Should().Contain("0");
        resp.Headers.TryGetValues("Referrer-Policy", out IEnumerable<string>? rp).Should().BeTrue();
        rp.Should().Contain("strict-origin-when-cross-origin");
    }

    [Theory]
    [MemberData(nameof(IngestionPolicyCases))]
    public async Task IngestionPolicy_ValidateAndTrackEnforceIdenticalRejectionAndAcceptance(
        string caseName,
        string rawJson,
        string projectKey,
        int expectedTrackStatus)
    {
        _ = caseName;
        using HttpResponseMessage valResp = await _fx.SendWithProjectKeyAsync(
            HttpMethod.Post,
            "/api/v1/telemetry/validate",
            projectKey,
            new StringContent(rawJson, Encoding.UTF8, "application/json"));

        using HttpResponseMessage trkResp = await _fx.SendWithProjectKeyAsync(
            HttpMethod.Post,
            "/api/v1/telemetry/track",
            projectKey,
            new StringContent(rawJson, Encoding.UTF8, "application/json"));

        ((int)trkResp.StatusCode).Should().Be(expectedTrackStatus);
        if (expectedTrackStatus == 202)
        {
            valResp.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await valResp.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("accepted").GetBoolean().Should().BeTrue();
        }
        else if (rawJson == "{not-json")
        {
            valResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        else
        {
            valResp.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument doc = JsonDocument.Parse(await valResp.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("accepted").GetBoolean().Should().BeFalse();
        }
    }

    [Theory]
    [MemberData(nameof(AnalyticsInvalidAndInjectionCases))]
    public async Task AnalyticsQueryValidationAndInjectionMatrix_NeverReturns500(string pathAndQuery, string flavor)
    {
        string jwt = _fx.IssueJwt();
        using HttpResponseMessage resp = await _fx.SendWithJwtAsync(HttpMethod.Get, pathAndQuery, jwt);

        ((int)resp.StatusCode).Should().BeLessThan(500);
        if (!flavor.Contains("eventType=", StringComparison.Ordinal))
        {
            resp.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound, HttpStatusCode.OK);
        }
        else
        {
            resp.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task RealKestrelProtocol_GzipRequestChunkedBodyAndOversized413KeepSocketPoolHealthy()
    {
        string ev = $$"""{"eventId":"{{Guid.NewGuid():D}}","projectId":"{{RealKestrelApiClusterFixture.ProjectAlpha}}","tenantId":"{{RealKestrelApiClusterFixture.Tenant1}}","sessionId":"s-gz","userId":"u-alpha-1","eventType":"page_view","country":"US","timestamp":"{{DateTime.UtcNow:O}}"}""";
        byte[] gzBytes;
        using (MemoryStream ms = new())
        {
            await using (GZipStream gz = new(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                await gz.WriteAsync(Encoding.UTF8.GetBytes(ev));
            }
            gzBytes = ms.ToArray();
        }

        using (HttpRequestMessage gzReq = new(HttpMethod.Post, "/api/v1/telemetry/track"))
        {
            gzReq.Headers.Add("X-Project-Key", RealKestrelApiClusterFixture.AlphaServerKey);
            gzReq.Content = new ByteArrayContent(gzBytes);
            gzReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            gzReq.Content.Headers.ContentEncoding.Add("gzip");
            using HttpResponseMessage gzResp = await _fx.Http.SendAsync(gzReq);
            gzResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string ndjson = ev.Replace("s-gz", "s-chunked", StringComparison.Ordinal) + "\n";
        using (HttpRequestMessage chunkedReq = new(HttpMethod.Post, "/api/v1/telemetry/import/ndjson"))
        {
            chunkedReq.Headers.Add("X-Project-Key", RealKestrelApiClusterFixture.AlphaServerKey);
            chunkedReq.Headers.TransferEncodingChunked = true;
            chunkedReq.Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(ndjson)));
            chunkedReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
            using HttpResponseMessage chResp = await _fx.Http.SendAsync(chunkedReq);
            chResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string oversized = new('a', 70 * 1024);
        string bigJson = $"{{\"eventType\":\"page_view\",\"tenantId\":\"tenant-1\",\"dimensions\":{{\"plan_code\":\"{oversized}\"}}}}";
        try
        {
            using HttpResponseMessage bigResp = await _fx.SendWithProjectKeyAsync(
                HttpMethod.Post,
                "/api/v1/telemetry/track",
                RealKestrelApiClusterFixture.AlphaServerKey,
                new StringContent(bigJson, Encoding.UTF8, "application/json"));
            ((int)bigResp.StatusCode).Should().BeOneOf(413, 400);
        }
        catch (HttpRequestException)
        {
        }

        using HttpResponseMessage healthAfter = await _fx.Http.GetAsync("/health");
        healthAfter.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AnalyticsLimitsAndUnknownNamedResources_ReturnExplicitClientErrors()
    {
        string jwt = _fx.IssueJwt();
        using (HttpResponseMessage r0 = await _fx.SendWithJwtAsync(HttpMethod.Get, "/api/v1/analytics/breakdown?groupBy=country&limit=0", jwt))
        {
            r0.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using (HttpResponseMessage rMax = await _fx.SendWithJwtAsync(HttpMethod.Get, "/api/v1/analytics/breakdown?groupBy=country&limit=9999", jwt))
        {
            rMax.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using (HttpResponseMessage rBadLimit = await _fx.SendWithJwtAsync(HttpMethod.Get, "/api/v1/telemetry/timeline?limit=-1", jwt))
        {
            rBadLimit.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
        }
        using (HttpResponseMessage rMetric = await _fx.SendWithJwtAsync(HttpMethod.Get, "/api/v1/analytics/metrics/does_not_exist", jwt))
        {
            rMetric.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        using (HttpResponseMessage rReport = await _fx.SendWithJwtAsync(HttpMethod.Get, "/api/v1/analytics/reports/does_not_exist", jwt))
        {
            rReport.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        using (HttpResponseMessage rGroup = await _fx.SendWithJwtAsync(HttpMethod.Get, "/api/v1/analytics/breakdown?groupBy=invalid_column", jwt))
        {
            rGroup.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }
}
