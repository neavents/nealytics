using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;

namespace Nealytics.Engine.Tests.Api;

[Collection("RealKestrelApi")]
public sealed class ApiEndpointInventoryAndAuthMatrixTests
{
    public enum JwtFailureMode
    {
        MissingHeader,
        MalformedToken,
        WrongSigningKey,
        AlgNoneUnsigned,
        ExpiredToken,
        MissingTenantClaim,
        MissingProjectClaim,
        InsufficientScopeClaim,
    }

    public enum ProjectKeyAuthMode
    {
        MissingKey,
        UnknownKey,
        WrongProjectKey,
        PublicScopeKey,
    }

    private readonly RealKestrelApiClusterFixture _fx;

    public ApiEndpointInventoryAndAuthMatrixTests(RealKestrelApiClusterFixture fx) => _fx = fx;

    public static IEnumerable<object[]> JwtProtectedEndpoints()
    {
        string[] routes =
        [
            "GET /api/v1/schema",
            "GET /api/v1/openapi.json",
            "POST /api/v1/mcp",
            "GET /api/v1/telemetry/timeline",
            "GET /api/v1/analytics/sessions",
            "GET /api/v1/analytics/active",
            "GET /api/v1/analytics/timeseries",
            "GET /api/v1/analytics/top",
            "GET /api/v1/analytics/breakdown",
            "GET /api/v1/analytics/funnel?step=page_view&step=purchase",
            "GET /api/v1/analytics/pivot?groupBy=country&metric=events",
            "GET /api/v1/analytics/distribution?of=revenue",
            "GET /api/v1/analytics/retention?by=day",
            "GET /api/v1/analytics/metrics/total_rev",
            "GET /api/v1/analytics/metrics/total_rev/explain",
            "GET /api/v1/analytics/reports/exec_summary",
            "GET /api/v1/analytics/reports/exec_summary/explain",
        ];

        foreach (string route in routes)
        {
            foreach (JwtFailureMode mode in Enum.GetValues<JwtFailureMode>())
            {
                yield return [route, mode];
            }
        }
    }

    public static IEnumerable<object[]> ProjectKeyProtectedEndpoints()
    {
        (string Route, string JsonOrBody, string ContentType, bool PublicAllowed)[] routes =
        [
            ("POST /api/v1/telemetry/validate", "{\"eventType\":\"page_view\"}", "application/json", true),
            ("POST /api/v1/telemetry/track", "{\"eventType\":\"page_view\",\"tenantId\":\"tenant-1\"}", "application/json", true),
            ("POST /api/v1/telemetry/beacon", "[{\"eventType\":\"page_view\",\"tenantId\":\"tenant-1\",\"sessionId\":\"s-b\"}]", "application/json", true),
            ("POST /api/v1/tenants/attributes", "{\"projectId\":\"api_alpha\",\"tenants\":[{\"tenantId\":\"t\",\"attributes\":{\"tier\":\"pro\"}}]}", "application/json", false),
            ("PUT /api/v1/telemetry/references/accounts", "{\"projectId\":\"api_alpha\",\"tenantId\":\"tenant-1\",\"rows\":[]}", "application/json", false),
            ("POST /api/v1/telemetry/import/ndjson", "{}\n", "application/x-ndjson", false),
            ("POST /api/v1/telemetry/import/csv", "a,b\n1,2\n", "text/csv", false),
            ("POST /api/v1/telemetry/import/parquet", "NOTPAR1", "application/octet-stream", false),
            ("GET /api/v1/telemetry/import/jobs", "", "", false),
            ("GET /api/v1/telemetry/import/jobs/{jobId}", "", "", false),
            ("POST /api/v1/telemetry/import/jobs/{newId}/chunks/{chunkId}", "{}\n", "application/x-ndjson", false),
            ("POST /api/v1/telemetry/import/jobs/{jobId}/reconcile", "", "", false),
            ("DELETE /api/v1/telemetry/import/jobs/{newId}", "", "", false),
            ("POST /api/v1/telemetry/import/s3/s3_alpha/inspect", "", "", false),
            ("POST /api/v1/telemetry/import/s3/s3_alpha/jobs/{newId}/chunks/{chunkId}", "{}", "application/json", false),
            ("POST /api/v1/telemetry/import/http/http_alpha/inspect", "", "", false),
            ("POST /api/v1/telemetry/import/http/http_alpha/jobs/{newId}/chunks/{chunkId}", "{}", "application/json", false),
            ("POST /api/v1/telemetry/import/gcs/gcs_alpha/inspect", "", "", false),
            ("POST /api/v1/telemetry/import/gcs/gcs_alpha/jobs/{newId}/chunks/{chunkId}", "{}", "application/json", false),
            ("GET /api/v1/telemetry/sources/object-sync", "", "", false),
            ("GET /api/v1/telemetry/sources/kafka", "", "", false),
            ("GET /api/v1/telemetry/sources/kafka/default", "", "", false),
            ("GET /api/v1/telemetry/sources/kafka/kf_alpha/health", "", "", false),
            ("GET /api/v1/telemetry/sources/postgres", "", "", false),
            ("GET /api/v1/telemetry/sources/postgres/pg_alpha/health", "", "", false),
            ("GET /api/v1/telemetry/quarantine", "", "", false),
            ("GET /api/v1/telemetry/quarantine/{quarId}", "", "", false),
            ("POST /api/v1/telemetry/quarantine/{quarId}/replay", "{}", "application/json", false),
            ("DELETE /api/v1/telemetry/quarantine/{newId}", "", "", false),
            ("POST /api/v1/telemetry/exports/fs_alpha", "{\"tenantId\":\"tenant-1\"}", "application/json", false),
            ("GET /api/v1/telemetry/exports", "", "", false),
            ("GET /api/v1/telemetry/exports/{expId}", "", "", false),
            ("POST /api/v1/telemetry/exports/{expId}/reconcile", "", "", false),
            ("DELETE /api/v1/telemetry/exports/{newId}", "", "", false),
        ];

        foreach ((string Route, string JsonOrBody, string ContentType, bool PublicAllowed) item in routes)
        {
            foreach (ProjectKeyAuthMode mode in Enum.GetValues<ProjectKeyAuthMode>())
            {
                if (mode == ProjectKeyAuthMode.PublicScopeKey && item.PublicAllowed)
                {
                    continue;
                }
                yield return [item.Route, item.JsonOrBody, item.ContentType, mode];
            }
        }
    }

    [Fact]
    public async Task UnauthenticatedProbeEndpoints_Return200AcrossHealthReadyAndPrometheusMetrics()
    {
        using HttpResponseMessage health = await _fx.Http.GetAsync("/health");
        health.StatusCode.Should().Be(HttpStatusCode.OK);

        using HttpResponseMessage ready = await _fx.Http.GetAsync("/ready");
        ready.StatusCode.Should().Be(HttpStatusCode.OK);

        using HttpResponseMessage metrics = await _fx.Http.GetAsync("/metrics");
        metrics.StatusCode.Should().Be(HttpStatusCode.OK);
        (await metrics.Content.ReadAsStringAsync()).Should().Contain("nealytics_");
    }

    [Theory]
    [MemberData(nameof(JwtProtectedEndpoints))]
    public async Task JwtProtectedEndpoint_EnforcesStrictAuthAndScopeMatrix(string routeSpec, JwtFailureMode mode)
    {
        string[] parts = routeSpec.Split(' ', 2);
        HttpMethod method = new(parts[0]);
        string path = parts[1];

        using HttpRequestMessage req = new(method, path);
        if (method == HttpMethod.Post)
        {
            string mcpBody = mode == JwtFailureMode.InsufficientScopeClaim
                ? "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"query_named_metric\",\"arguments\":{\"name\":\"total_rev\"}}}"
                : "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}";
            req.Content = new StringContent(mcpBody, Encoding.UTF8, "application/json");
        }

        switch (mode)
        {
            case JwtFailureMode.MissingHeader:
                break;
            case JwtFailureMode.MalformedToken:
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not.a.valid-jwt");
                break;
            case JwtFailureMode.WrongSigningKey:
                req.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    _fx.IssueJwt(signingKeyOverride: "completely-wrong-signing-key-64-bytes-long-0123456789abcdefghijk!"));
                break;
            case JwtFailureMode.AlgNoneUnsigned:
            {
                string hdr = Base64Url("{\"alg\":\"none\",\"typ\":\"JWT\"}");
                string pay = Base64Url($"{{\"project_id\":\"{RealKestrelApiClusterFixture.ProjectAlpha}\",\"tenant_id\":\"tenant-1\"}}");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{hdr}.{pay}.");
                break;
            }
            case JwtFailureMode.ExpiredToken:
                req.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    _fx.IssueJwt(expiresUtc: DateTime.UtcNow.AddMinutes(-15)));
                break;
            case JwtFailureMode.MissingTenantClaim:
                req.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    _fx.IssueJwt(projectId: RealKestrelApiClusterFixture.ProjectAlpha, tenantId: null));
                break;
            case JwtFailureMode.MissingProjectClaim:
                req.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    _fx.IssueJwt(projectId: null, tenantId: RealKestrelApiClusterFixture.Tenant1));
                break;
            case JwtFailureMode.InsufficientScopeClaim:
                req.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    _fx.IssueJwt(scope: "unrelated_scope"));
                break;
        }

        using HttpResponseMessage resp = await _fx.Http.SendAsync(req);
        if (mode is JwtFailureMode.MissingHeader or JwtFailureMode.MalformedToken or JwtFailureMode.WrongSigningKey or JwtFailureMode.AlgNoneUnsigned or JwtFailureMode.ExpiredToken)
        {
            resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        else if (path.EndsWith("/mcp", StringComparison.Ordinal) && mode == JwtFailureMode.InsufficientScopeClaim)
        {
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            (await resp.Content.ReadAsStringAsync()).Should().Contain("-32003");
        }
        else
        {
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Theory]
    [MemberData(nameof(ProjectKeyProtectedEndpoints))]
    public async Task ProjectKeyEndpoint_EnforcesMissingUnknownPublicAndCrossProjectIsolation(
        string routeSpec,
        string body,
        string contentType,
        ProjectKeyAuthMode mode)
    {
        string[] parts = routeSpec.Split(' ', 2);
        HttpMethod method = new(parts[0]);
        string path = parts[1]
            .Replace("{jobId}", _fx.SeededJobId.ToString("D"))
            .Replace("{quarId}", _fx.SeededQuarantineId.ToString("D"))
            .Replace("{expId}", _fx.SeededExportId.ToString("D"))
            .Replace("{newId}", Guid.NewGuid().ToString("D"))
            .Replace("{chunkId}", Guid.NewGuid().ToString("D"));

        using HttpRequestMessage req = new(method, path);
        if (!string.IsNullOrEmpty(body) || method == HttpMethod.Post || method == HttpMethod.Put)
        {
            req.Content = new StringContent(body, Encoding.UTF8, string.IsNullOrEmpty(contentType) ? "application/json" : contentType);
        }

        switch (mode)
        {
            case ProjectKeyAuthMode.MissingKey:
                break;
            case ProjectKeyAuthMode.UnknownKey:
                if (path.Contains("/beacon", StringComparison.Ordinal))
                {
                    req.RequestUri = new Uri(path + "?k=completely-unknown-key", UriKind.Relative);
                }
                else
                {
                    req.Headers.Add("X-Project-Key", "completely-unknown-key");
                }
                break;
            case ProjectKeyAuthMode.PublicScopeKey:
                req.Headers.Add("X-Project-Key", RealKestrelApiClusterFixture.AlphaPublicKey);
                break;
            case ProjectKeyAuthMode.WrongProjectKey:
                if (path.Contains("/beacon", StringComparison.Ordinal))
                {
                    req.RequestUri = new Uri(path + "?k=" + RealKestrelApiClusterFixture.BetaServerKey, UriKind.Relative);
                }
                else
                {
                    req.Headers.Add("X-Project-Key", RealKestrelApiClusterFixture.BetaServerKey);
                }
                break;
        }

        using HttpResponseMessage resp = await _fx.Http.SendAsync(req);
        if (mode is ProjectKeyAuthMode.MissingKey or ProjectKeyAuthMode.UnknownKey or ProjectKeyAuthMode.PublicScopeKey)
        {
            resp.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
            return;
        }

        if (path.Contains("/import/jobs", StringComparison.Ordinal)
            || path.Contains("/quarantine", StringComparison.Ordinal)
            || path.Contains("/exports/", StringComparison.Ordinal)
            || path.Contains("/sources/", StringComparison.Ordinal)
            || path.Contains("/import/s3/", StringComparison.Ordinal)
            || path.Contains("/import/http/", StringComparison.Ordinal)
            || path.Contains("/import/gcs/", StringComparison.Ordinal)
            || path.Contains("/tenants/attributes", StringComparison.Ordinal)
            || path.Contains("/references/", StringComparison.Ordinal))
        {
            if (path.EndsWith("/import/jobs", StringComparison.Ordinal)
                || path.EndsWith("/quarantine", StringComparison.Ordinal)
                || path.EndsWith("/exports", StringComparison.Ordinal)
                || path.EndsWith("/sources/object-sync", StringComparison.Ordinal)
                || path.EndsWith("/sources/kafka", StringComparison.Ordinal)
                || path.EndsWith("/sources/postgres", StringComparison.Ordinal))
            {
                resp.StatusCode.Should().Be(HttpStatusCode.OK);
                string json = await resp.Content.ReadAsStringAsync();
                json.Should().NotContain(_fx.SeededJobId.ToString("D"));
                json.Should().NotContain(_fx.SeededExportId.ToString("D"));
                json.Should().NotContain("kf_alpha");
                json.Should().NotContain("pg_alpha");
            }
            else if (path.EndsWith("/sources/kafka/default", StringComparison.Ordinal))
            {
                resp.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
            }
            else
            {
                resp.StatusCode.Should().BeOneOf(
                    HttpStatusCode.Unauthorized,
                    HttpStatusCode.Forbidden,
                    HttpStatusCode.NotFound,
                    HttpStatusCode.BadRequest);
            }
        }
        else if (path.Contains("/beacon", StringComparison.Ordinal))
        {
            resp.StatusCode.Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.BadRequest);
        }
        else if (path.Contains("/import/csv", StringComparison.Ordinal) || path.Contains("/import/parquet", StringComparison.Ordinal))
        {
            resp.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.BadRequest);
        }
        else
        {
            resp.StatusCode.Should().BeOneOf(HttpStatusCode.Accepted, HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task AdminReloadEndpoint_EnforcesAdminKeyAndReloadsLiveSchema()
    {
        using (HttpRequestMessage noKey = new(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
        using (HttpResponseMessage r1 = await _fx.Http.SendAsync(noKey))
        {
            r1.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using (HttpRequestMessage badKey = new(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
        {
            badKey.Headers.Add("X-Admin-Key", "wrong-key");
            using HttpResponseMessage r2 = await _fx.Http.SendAsync(badKey);
            r2.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using (HttpRequestMessage okReq = new(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
        {
            okReq.Headers.Add("X-Admin-Key", RealKestrelApiClusterFixture.AdminReloadKey);
            using HttpResponseMessage r3 = await _fx.Http.SendAsync(okReq);
            r3.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    private static string Base64Url(string utf8)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(utf8))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
