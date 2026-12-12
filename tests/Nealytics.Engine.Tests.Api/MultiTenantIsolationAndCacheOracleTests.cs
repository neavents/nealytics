using System;
using System.Collections.Generic;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.IdentityModel.Tokens;
using Nealytics.ClickHouse;

namespace Nealytics.Engine.Tests.Api;

[Collection("RealKestrelApi")]
public sealed class MultiTenantIsolationAndCacheOracleTests(RealKestrelApiClusterFixture fx)
{
    private const string TenantGoldA = "iso-gold-a";
    private const string TenantGoldB = "iso-gold-b";
    private const string TenantBronze = "iso-bronze-c";
    private const string SharedActorId = "iso-shared-actor";

    private static readonly SemaphoreSlim SeedGate = new(1, 1);
    private static bool _seeded;
    private static DateTime _alignedStartUtc;
    private static DateTime _alignedEndUtc;

    private async Task EnsureIsolationDatasetSeededAsync()
    {
        if (_seeded)
        {
            return;
        }
        await SeedGate.WaitAsync();
        try
        {
            if (_seeded)
            {
                return;
            }
            DateTime now = DateTime.UtcNow;
            DateTime hourFloor = new(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
            _alignedStartUtc = hourFloor.AddHours(-3);
            _alignedEndUtc = hourFloor.AddHours(1);

            await UpsertTenantTierAsync(TenantGoldA, "gold");
            await UpsertTenantTierAsync(TenantGoldB, "gold");
            await UpsertTenantTierAsync(TenantBronze, "bronze");

            await UpsertAccountSegmentAsync(TenantGoldA, SharedActorId, "seg_gold_a");
            await UpsertAccountSegmentAsync(TenantGoldB, SharedActorId, "seg_gold_b");
            await UpsertAccountSegmentAsync(TenantBronze, SharedActorId, "seg_bronze_c");

            DateTime tPrev = hourFloor.AddHours(-2).AddMinutes(15);
            DateTime tCurr = hourFloor.AddHours(-1).AddMinutes(15);

            await TrackAsync(RealKestrelApiClusterFixture.AlphaServerKey, RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldA, SharedActorId, "s-ga-1", "purchase", "US", "normal", "1.0", tPrev);
            await TrackAsync(RealKestrelApiClusterFixture.AlphaServerKey, RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldA, SharedActorId, "s-ga-2", "purchase", "US", "normal", "2.0", tCurr);
            await TrackAsync(RealKestrelApiClusterFixture.AlphaServerKey, RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldA, "u-ga-bot", "s-ga-3", "purchase", "US", "bot", "99.0", tCurr);
            await TrackAsync(RealKestrelApiClusterFixture.AlphaServerKey, RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldA, "u-ga-de", "s-ga-4", "purchase", "DE", "normal", null, tCurr);

            await TrackAsync(RealKestrelApiClusterFixture.AlphaServerKey, RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldB, SharedActorId, "s-gb-1", "purchase", "US", "normal", "500.0", tCurr);
            await TrackAsync(RealKestrelApiClusterFixture.AlphaServerKey, RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldB, SharedActorId, "s-gb-2", "purchase", "DE", "normal", "250.0", tCurr);

            await TrackAsync(RealKestrelApiClusterFixture.AlphaServerKey, RealKestrelApiClusterFixture.ProjectAlpha, TenantBronze, SharedActorId, "s-br-1", "purchase", "US", "normal", "7777.0", tCurr);

            await TrackAsync(RealKestrelApiClusterFixture.BetaServerKey, RealKestrelApiClusterFixture.ProjectBeta, TenantGoldA, SharedActorId, "s-beta-1", "page_view", "US", "normal", null, tCurr);

            await WaitForClickHouseCountAsync(RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldA, 4UL);
            await WaitForClickHouseCountAsync(RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldB, 2UL);
            await WaitForClickHouseCountAsync(RealKestrelApiClusterFixture.ProjectAlpha, TenantBronze, 1UL);
            await WaitForClickHouseCountAsync(RealKestrelApiClusterFixture.ProjectBeta, TenantGoldA, 1UL);
            _seeded = true;
        }
        finally
        {
            SeedGate.Release();
        }
    }

    private async Task UpsertTenantTierAsync(string tenantId, string tier)
    {
        string body = JsonSerializer.Serialize(new
        {
            projectId = RealKestrelApiClusterFixture.ProjectAlpha,
            tenants = new[]
            {
                new
                {
                    tenantId,
                    attributes = new Dictionary<string, string> { ["tier"] = tier },
                },
            },
        });
        using HttpResponseMessage res = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post,
            "/api/v1/tenants/attributes",
            RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(body, Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task UpsertAccountSegmentAsync(string tenantId, string userId, string segment)
    {
        string body = JsonSerializer.Serialize(new
        {
            projectId = RealKestrelApiClusterFixture.ProjectAlpha,
            tenantId,
            rows = new[]
            {
                new
                {
                    tenantId,
                    key = userId,
                    attributes = new Dictionary<string, string> { ["segment"] = segment },
                },
            },
        });
        using HttpResponseMessage res = await fx.SendWithProjectKeyAsync(
            HttpMethod.Put,
            "/api/v1/telemetry/references/accounts",
            RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(body, Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task TrackAsync(
        string key,
        string projectId,
        string tenantId,
        string userId,
        string sessionId,
        string eventType,
        string country,
        string trafficClass,
        string? revenue,
        DateTime timestampUtc)
    {
        Dictionary<string, object?> payload = new()
        {
            ["eventId"] = Guid.NewGuid().ToString("D"),
            ["timestamp"] = timestampUtc.ToString("O"),
            ["projectId"] = projectId,
            ["tenantId"] = tenantId,
            ["userId"] = userId,
            ["sessionId"] = sessionId,
            ["eventType"] = eventType,
            ["country"] = country,
            ["trafficClass"] = trafficClass,
        };
        if (revenue is not null)
        {
            payload["measures"] = new Dictionary<string, string> { ["revenue"] = revenue };
        }
        using HttpResponseMessage res = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post,
            "/api/v1/telemetry/track",
            key,
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    private async Task WaitForClickHouseCountAsync(string projectId, string tenantId, ulong expected)
    {
        await using ClickHouseConnection conn = new(fx.ClickHouseConnectionString);
        await conn.OpenAsync();
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        ulong count = 0;
        while (DateTime.UtcNow < deadline)
        {
            await using ClickHouseCommand cmd = conn.CreateCommand(
                $"SELECT count() FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");
            count = Convert.ToUInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            if (count >= expected)
            {
                return;
            }
            await Task.Delay(200);
        }
        count.Should().BeGreaterThanOrEqualTo(expected);
    }

    private static string IssueRawClaimsJwt(IEnumerable<Claim> claims)
    {
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes(RealKestrelApiClusterFixture.JwtSigningKey));
        SigningCredentials creds = new(key, SecurityAlgorithms.HmacSha256);
        DateTime now = DateTime.UtcNow;
        JwtSecurityToken token = new(
            issuer: RealKestrelApiClusterFixture.JwtIssuer,
            audience: RealKestrelApiClusterFixture.JwtAudience,
            claims: claims,
            notBefore: now.AddMinutes(-5),
            expires: now.AddHours(1),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static double ReadNumericMetric(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("value", out JsonElement val) || val.ValueKind == JsonValueKind.Null)
        {
            return 0.0;
        }
        return val.ValueKind == JsonValueKind.String
            ? double.Parse(val.GetString()!, CultureInfo.InvariantCulture)
            : val.GetDouble();
    }

    private string WindowQuery() =>
        $"from={Uri.EscapeDataString(_alignedStartUtc.ToString("O"))}&to={Uri.EscapeDataString(_alignedEndUtc.ToString("O"))}";

    [Fact]
    public async Task MultiTenant_And_CrossProject_Isolation_Prevents_Leakage_Across_Metrics_Reports_Cohorts_Refs_And_Mcp()
    {
        await EnsureIsolationDatasetSeededAsync();
        string window = WindowQuery();

        string jwtGoldA = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldA);
        string jwtGoldB = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldB);
        string jwtBronze = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, TenantBronze);
        string jwtGoldSet = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, null, tenantSet: "tier:gold");
        string jwtBetaSameTenant = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectBeta, TenantGoldA);

        using (HttpResponseMessage rA = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{window}", jwtGoldA))
        {
            rA.StatusCode.Should().Be(HttpStatusCode.OK);
            ReadNumericMetric(await rA.Content.ReadAsStringAsync()).Should().BeApproximately(3.0, 1e-6);
        }

        using (HttpResponseMessage rB = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{window}", jwtGoldB))
        {
            rB.StatusCode.Should().Be(HttpStatusCode.OK);
            ReadNumericMetric(await rB.Content.ReadAsStringAsync()).Should().BeApproximately(750.0, 1e-6);
        }

        using (HttpResponseMessage rSet = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{window}", jwtGoldSet))
        {
            rSet.StatusCode.Should().Be(HttpStatusCode.OK);
            ReadNumericMetric(await rSet.Content.ReadAsStringAsync()).Should().BeApproximately(753.0, 1e-6);
        }

        using (HttpResponseMessage rNarrow = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{window}&tenant={TenantGoldA}", jwtGoldSet))
        {
            rNarrow.StatusCode.Should().Be(HttpStatusCode.OK);
            ReadNumericMetric(await rNarrow.Content.ReadAsStringAsync()).Should().BeApproximately(3.0, 1e-6);
        }

        using (HttpResponseMessage rOutOfSet = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{window}&tenant={TenantBronze}", jwtGoldSet))
        {
            rOutOfSet.StatusCode.Should().Be(HttpStatusCode.OK);
            ReadNumericMetric(await rOutOfSet.Content.ReadAsStringAsync()).Should().BeApproximately(0.0, 1e-6);
        }

        using (HttpResponseMessage rForgedParam = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{window}&tenant={TenantBronze}", jwtGoldA))
        {
            rForgedParam.StatusCode.Should().Be(HttpStatusCode.OK);
            ReadNumericMetric(await rForgedParam.Content.ReadAsStringAsync()).Should().BeApproximately(3.0, 1e-6);
        }

        using (HttpResponseMessage rBeta = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/metrics/beta_events?{window}", jwtBetaSameTenant))
        {
            rBeta.StatusCode.Should().Be(HttpStatusCode.OK);
            ReadNumericMetric(await rBeta.Content.ReadAsStringAsync()).Should().BeApproximately(1.0, 1e-6);
        }

        using (HttpResponseMessage rCohortA = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{window}&cohort=power_users", jwtGoldA))
        {
            rCohortA.StatusCode.Should().Be(HttpStatusCode.OK);
            ReadNumericMetric(await rCohortA.Content.ReadAsStringAsync()).Should().BeApproximately(0.0, 1e-6);
        }

        using (HttpResponseMessage rCohortB = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{window}&cohort=power_users", jwtGoldB))
        {
            rCohortB.StatusCode.Should().Be(HttpStatusCode.OK);
            ReadNumericMetric(await rCohortB.Content.ReadAsStringAsync()).Should().BeApproximately(750.0, 1e-6);
        }

        using (HttpResponseMessage rRefA = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/reports/grouped_rev?{window}", jwtGoldA))
        {
            rRefA.StatusCode.Should().Be(HttpStatusCode.OK);
            string body = await rRefA.Content.ReadAsStringAsync();
            body.Should().Contain("seg_gold_a");
            body.Should().NotContain("seg_gold_b");
            body.Should().NotContain("seg_bronze_c");
        }

        using (HttpResponseMessage rRefBronze = await fx.SendWithJwtAsync(HttpMethod.Get, $"/api/v1/analytics/reports/grouped_rev?{window}", jwtBronze))
        {
            rRefBronze.StatusCode.Should().Be(HttpStatusCode.OK);
            string body = await rRefBronze.Content.ReadAsStringAsync();
            body.Should().Contain("seg_bronze_c");
            body.Should().NotContain("seg_gold_a");
            body.Should().NotContain("seg_gold_b");
        }

        string mcpCall = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name = "query_named_metric",
                arguments = new
                {
                    name = "total_rev",
                    from = _alignedStartUtc.ToString("O"),
                    to = _alignedEndUtc.ToString("O"),
                    tenant = TenantBronze,
                },
            },
        });
        using HttpResponseMessage mcpRes = await fx.SendWithJwtAsync(
            HttpMethod.Post,
            "/api/v1/mcp",
            jwtGoldA,
            new StringContent(mcpCall, Encoding.UTF8, "application/json"));
        mcpRes.StatusCode.Should().Be(HttpStatusCode.OK);
        string mcpBody = await mcpRes.Content.ReadAsStringAsync();
        mcpBody.Should().NotContain("7777");
    }

    [Theory]
    [InlineData("duplicate_tenant_id")]
    [InlineData("duplicate_project_id")]
    [InlineData("duplicate_tenant_set")]
    public async Task Duplicate_Jwt_Scope_Claims_Are_Rejected_With_403_Never_First_Claim_Wins(string scenario)
    {
        await EnsureIsolationDatasetSeededAsync();
        List<Claim> claims = [new("scope", "*"), new("role", "admin")];
        if (scenario == "duplicate_tenant_id")
        {
            claims.Add(new("project_id", RealKestrelApiClusterFixture.ProjectAlpha));
            claims.Add(new("tenant_id", TenantGoldA));
            claims.Add(new("tenant_id", TenantBronze));
        }
        else if (scenario == "duplicate_project_id")
        {
            claims.Add(new("project_id", RealKestrelApiClusterFixture.ProjectAlpha));
            claims.Add(new("project_id", RealKestrelApiClusterFixture.ProjectBeta));
            claims.Add(new("tenant_id", TenantGoldA));
        }
        else
        {
            claims.Add(new("project_id", RealKestrelApiClusterFixture.ProjectAlpha));
            claims.Add(new("tenant_set", "tier:gold"));
            claims.Add(new("tenant_set", "tier:bronze"));
        }

        string jwt = IssueRawClaimsJwt(claims);
        string window = WindowQuery();

        using HttpResponseMessage rMetric = await fx.SendWithJwtAsync(
            HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?{window}", jwt);
        rMetric.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using HttpResponseMessage rBreakdown = await fx.SendWithJwtAsync(
            HttpMethod.Get, $"/api/v1/analytics/breakdown?metric=events&groupBy=country&{window}", jwt);
        rBreakdown.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        string mcpPing = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "query_named_metric", arguments = new { name = "total_rev" } },
        });
        using HttpResponseMessage rMcp = await fx.SendWithJwtAsync(
            HttpMethod.Post,
            "/api/v1/mcp",
            jwt,
            new StringContent(mcpPing, Encoding.UTF8, "application/json"));
        rMcp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Analytics_Cache_Isolates_Tenants_TenantSets_Formats_Mcp_And_Never_Caches_Explain()
    {
        await EnsureIsolationDatasetSeededAsync();
        string uniquePath = $"/api/v1/analytics/metrics/total_rev?{WindowQuery()}&filter=country:US";

        string jwtA = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldA);
        string jwtB = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldB);
        string jwtSet = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, null, tenantSet: "tier:gold");
        string jwtAdmin = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldA, role: "admin");

        using (HttpResponseMessage missA = await fx.SendWithJwtAsync(HttpMethod.Get, uniquePath, jwtA))
        {
            missA.StatusCode.Should().Be(HttpStatusCode.OK);
            missA.Headers.GetValues("X-Nealytics-Cache").Single().Should().Be("MISS");
            ReadNumericMetric(await missA.Content.ReadAsStringAsync()).Should().BeApproximately(3.0, 1e-6);
        }

        using (HttpResponseMessage hitA = await fx.SendWithJwtAsync(HttpMethod.Get, uniquePath, jwtA))
        {
            hitA.StatusCode.Should().Be(HttpStatusCode.OK);
            hitA.Headers.GetValues("X-Nealytics-Cache").Single().Should().Be("HIT");
            ReadNumericMetric(await hitA.Content.ReadAsStringAsync()).Should().BeApproximately(3.0, 1e-6);
        }

        using (HttpResponseMessage missB = await fx.SendWithJwtAsync(HttpMethod.Get, uniquePath, jwtB))
        {
            missB.StatusCode.Should().Be(HttpStatusCode.OK);
            missB.Headers.GetValues("X-Nealytics-Cache").Single().Should().Be("MISS");
            ReadNumericMetric(await missB.Content.ReadAsStringAsync()).Should().BeApproximately(500.0, 1e-6);
        }

        using (HttpResponseMessage missSet = await fx.SendWithJwtAsync(HttpMethod.Get, uniquePath, jwtSet))
        {
            missSet.StatusCode.Should().Be(HttpStatusCode.OK);
            missSet.Headers.GetValues("X-Nealytics-Cache").Single().Should().Be("MISS");
            ReadNumericMetric(await missSet.Content.ReadAsStringAsync()).Should().BeApproximately(503.0, 1e-6);
        }

        using (HttpResponseMessage csvA = await fx.SendWithJwtAsync(HttpMethod.Get, uniquePath, jwtA, accept: "text/csv"))
        {
            csvA.StatusCode.Should().Be(HttpStatusCode.OK);
            csvA.Headers.GetValues("X-Nealytics-Cache").Single().Should().Be("MISS");
            csvA.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        }

        using (HttpResponseMessage ndjsonA = await fx.SendWithJwtAsync(HttpMethod.Get, uniquePath, jwtA, accept: "application/x-ndjson"))
        {
            ndjsonA.StatusCode.Should().Be(HttpStatusCode.OK);
            ndjsonA.Headers.GetValues("X-Nealytics-Cache").Single().Should().Be("MISS");
            ndjsonA.Content.Headers.ContentType!.MediaType.Should().Be("application/x-ndjson");
        }

        using (HttpResponseMessage parquetA = await fx.SendWithJwtAsync(HttpMethod.Get, uniquePath, jwtA, accept: "application/vnd.apache.parquet"))
        {
            parquetA.StatusCode.Should().Be(HttpStatusCode.OK);
            parquetA.Headers.GetValues("X-Nealytics-Cache").Single().Should().Be("MISS");
            byte[] bytes = await parquetA.Content.ReadAsByteArrayAsync();
            Encoding.ASCII.GetString(bytes, 0, 4).Should().Be("PAR1");
        }

        foreach (string explainUrl in new[]
        {
            $"/api/v1/analytics/metrics/total_rev/explain?{WindowQuery()}",
            $"/api/v1/analytics/reports/exec_summary/explain?{WindowQuery()}",
        })
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using HttpResponseMessage expRes = await fx.SendWithJwtAsync(HttpMethod.Get, explainUrl, jwtAdmin);
                expRes.StatusCode.Should().Be(HttpStatusCode.OK, await expRes.Content.ReadAsStringAsync());
                expRes.Headers.TryGetValues("X-Nealytics-Cache", out IEnumerable<string>? cacheHeader).Should().BeFalse();
            }
        }
    }

    public static IEnumerable<object[]> DifferentialOracleCases()
    {
        yield return [TenantGoldA, "/api/v1/analytics/metrics/total_rev", "traffic=normal"];
        yield return [TenantGoldA, "/api/v1/analytics/metrics/total_rev", "traffic=all"];
        yield return [TenantGoldA, "/api/v1/analytics/metrics/total_rev", "traffic=bot"];
        yield return [TenantGoldA, "/api/v1/analytics/metrics/total_rev", "filter=country:US"];
        yield return [TenantGoldA, "/api/v1/analytics/metrics/buy_count", "traffic=normal"];
        yield return [TenantGoldA, "/api/v1/analytics/metrics/avg_order", "traffic=normal"];
        yield return [TenantGoldB, "/api/v1/analytics/metrics/total_rev", "traffic=normal"];
        yield return [TenantGoldB, "/api/v1/analytics/metrics/total_rev", "filter=country:DE"];
        yield return [TenantGoldB, "/api/v1/analytics/metrics/total_rev", "compare=previous_period"];
        yield return ["SET:tier:gold", "/api/v1/analytics/metrics/total_rev", "traffic=normal"];
        yield return ["SET:tier:gold", "/api/v1/analytics/metrics/total_rev", "filter=country:US"];
    }

    [Theory]
    [MemberData(nameof(DifferentialOracleCases))]
    public async Task Differential_Raw_Vs_Auto_Execution_Matches_Exactly_Across_Filters_Traffic_And_TenantSets(
        string principalSpec,
        string path,
        string extraQuery)
    {
        await EnsureIsolationDatasetSeededAsync();
        string jwt = principalSpec.StartsWith("SET:", StringComparison.Ordinal)
            ? fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, null, tenantSet: principalSpec[4..])
            : fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, principalSpec);

        string baseUrl = $"{path}?{WindowQuery()}&{extraQuery}";
        using HttpResponseMessage rawRes = await fx.SendWithJwtAsync(HttpMethod.Get, baseUrl + "&execution=raw", jwt);
        using HttpResponseMessage autoRes = await fx.SendWithJwtAsync(HttpMethod.Get, baseUrl + "&execution=auto", jwt);

        rawRes.StatusCode.Should().Be(HttpStatusCode.OK, await rawRes.Content.ReadAsStringAsync());
        autoRes.StatusCode.Should().Be(HttpStatusCode.OK, await autoRes.Content.ReadAsStringAsync());

        double rawVal = ReadNumericMetric(await rawRes.Content.ReadAsStringAsync());
        double autoVal = ReadNumericMetric(await autoRes.Content.ReadAsStringAsync());
        autoVal.Should().BeApproximately(rawVal, 1e-9);
    }

    [Fact]
    public async Task Differential_Breakdown_Exact_Vs_Rollup_Matches_On_Aligned_Hour_Window()
    {
        await EnsureIsolationDatasetSeededAsync();
        string jwt = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, TenantGoldB);
        string url = $"/api/v1/analytics/breakdown?metric=sum(revenue)&groupBy=country&eventType=purchase&{WindowQuery()}";

        using HttpResponseMessage rawRes = await fx.SendWithJwtAsync(HttpMethod.Get, url + "&exact=true", jwt);
        using HttpResponseMessage autoRes = await fx.SendWithJwtAsync(HttpMethod.Get, url, jwt);

        rawRes.StatusCode.Should().Be(HttpStatusCode.OK);
        autoRes.StatusCode.Should().Be(HttpStatusCode.OK);

        Dictionary<string, double> ParseBuckets(string body)
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            Dictionary<string, double> map = new(StringComparer.Ordinal);
            foreach (JsonElement item in doc.RootElement.GetProperty("rows").EnumerateArray())
            {
                string key = item.GetProperty("key").GetString() ?? string.Empty;
                JsonElement valEl = item.GetProperty("value");
                double val = valEl.ValueKind == JsonValueKind.String
                    ? double.Parse(valEl.GetString()!, CultureInfo.InvariantCulture)
                    : valEl.GetDouble();
                map[key] = val;
            }
            return map;
        }

        Dictionary<string, double> rawBuckets = ParseBuckets(await rawRes.Content.ReadAsStringAsync());
        Dictionary<string, double> autoBuckets = ParseBuckets(await autoRes.Content.ReadAsStringAsync());
        autoBuckets.Should().BeEquivalentTo(rawBuckets);
        rawBuckets["US"].Should().BeApproximately(500.0, 1e-6);
        rawBuckets["DE"].Should().BeApproximately(250.0, 1e-6);
    }
}
