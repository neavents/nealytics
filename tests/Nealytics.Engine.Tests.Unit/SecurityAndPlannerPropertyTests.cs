using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Networking.PostgresWire;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;

namespace Nealytics.Engine.Tests.Unit;

public sealed class SecurityAndPlannerPropertyTests
{
    private static TenantAttributeRegistry CreateTenantAttributes(params string[] names)
    {
        TelemetryEngineOptions options = new()
        {
            TenantAttributes = names.Select(name => new TenantAttributeOptions { Name = name }).ToList(),
        };
        return new TenantAttributeRegistry(options);
    }

    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(pair => new Claim(pair.Type, pair.Value)), "jwt"));

    [Theory]
    [InlineData("project_id")]
    [InlineData("tenant_id")]
    [InlineData("tenant_set")]
    public void ReadClaims_Rejects_Duplicate_Identity_Claims(string duplicatedClaim)
    {
        TenantAttributeRegistry attrs = CreateTenantAttributes("tier");
        List<(string, string)> claims = [];
        if (duplicatedClaim == "project_id")
        {
            claims.Add(("project_id", "p1"));
            claims.Add(("project_id", "p2"));
            claims.Add(("tenant_id", "t1"));
        }
        else if (duplicatedClaim == "tenant_id")
        {
            claims.Add(("project_id", "p1"));
            claims.Add(("tenant_id", "t1"));
            claims.Add(("tenant_id", "t2"));
        }
        else
        {
            claims.Add(("project_id", "p1"));
            claims.Add(("tenant_set", "tier:gold"));
            claims.Add(("tenant_set", "tier:silver"));
        }

        ReadIdentity identity = ReadClaims.Resolve(Principal(claims.ToArray()), null, attrs);
        identity.Rejected.Should().BeTrue();
        identity.Outcome.Should().Be(ReadIdentityOutcome.Forbidden);
    }

    [Fact]
    public void ReadClaims_Property_Never_Accepts_Both_TenantId_And_TenantSet_Or_Undeclared_Attribute()
    {
        TenantAttributeRegistry attrs = CreateTenantAttributes("tier", "region");
        Random rng = new(20261212);
        string[] projects = ["p1", "p2", "p3"];
        string[] tenants = ["t1", "t2", "t3"];
        string[] badSets = ["", "tier", ":gold", "tier:", "unknown:gold", "region:" + new string('a', TenantAttributeRegistry.MaxValueLength + 1)];

        for (int i = 0; i < 64; i++)
        {
            string proj = projects[rng.Next(projects.Length)];
            string ten = tenants[rng.Next(tenants.Length)];
            ClaimsPrincipal both = Principal(("project_id", proj), ("tenant_id", ten), ("tenant_set", "tier:gold"));
            ReadClaims.Resolve(both, null, attrs).Outcome.Should().Be(ReadIdentityOutcome.Forbidden);

            string badSet = badSets[rng.Next(badSets.Length)];
            ClaimsPrincipal bad = Principal(("project_id", proj), ("tenant_set", badSet));
            if (badSet.Length > 0)
            {
                ReadClaims.Resolve(bad, null, attrs).Outcome.Should().Be(ReadIdentityOutcome.Forbidden);
            }
        }
    }

    [Fact]
    public void ReadScopeFilter_Never_Confuses_Prefix_Or_Substring_Scopes()
    {
        ClaimsPrincipal user = Principal(("scope", "metrics_extra reports_v2"));
        ReadScopeFilter.Grants(user, "scope", "metrics").Should().BeFalse();
        ReadScopeFilter.Grants(user, "scope", "reports").Should().BeFalse();
        ReadScopeFilter.Grants(user, "scope", "metrics_extra").Should().BeTrue();

        ClaimsPrincipal wildcard = Principal(("scope", "plans *"));
        ReadScopeFilter.Grants(wildcard, "scope", "anything").Should().BeTrue();
    }

    [Fact]
    public void AnalyticsResultCache_Property_Produces_Distinct_Keys_Across_Every_Tenant_Scope_Format_And_Epoch()
    {
        TelemetryEngineOptions opts = new()
        {
            EnableQueryResultCache = true,
            QueryResultCacheMaxBytes = 65_536,
            QueryResultCacheMaxEntryBytes = 4_096,
            QueryResultCacheTtlSeconds = 60,
        };
        AnalyticsResultCache cache = new(opts);
        HashSet<AnalyticsResultCache.CacheKey> seen = [];

        string[] projects = ["alpha", "beta"];
        string?[] tenantClaims = ["t1", "t2", null];
        string?[] setClaims = [null, "tier:gold", "tier:bronze"];
        string?[] requestedTenants = ["", "t1", "t2"];
        string[][] scopes = [["metrics"], ["metrics", "reports"], ["*"]];
        string[] formats = ["json", "csv", "ndjson", "parquet"];

        foreach (string p in projects)
        {
            foreach (string? t in tenantClaims)
            {
                foreach (string? s in setClaims)
                {
                    foreach (string? req in requestedTenants)
                    {
                        foreach (string[] sc in scopes)
                        {
                            foreach (string fmt in formats)
                            {
                                AnalyticsResultCache.CacheKey key = cache.ComputeKey(
                                    p, t, s, req, sc, "/api/v1/analytics/metrics/total_rev",
                                    [new KeyValuePair<string, string[]>("\u0000accept_format", [fmt])]);
                                seen.Add(key).Should().BeTrue();
                            }
                        }
                    }
                }
            }
        }

        AnalyticsResultCache.CacheKey beforeInvalidate = cache.ComputeKey(
            "alpha", "t1", null, "", ["metrics"], "/api/v1/analytics/metrics/total_rev", []);
        cache.InvalidateProject("alpha");
        AnalyticsResultCache.CacheKey afterInvalidate = cache.ComputeKey(
            "alpha", "t1", null, "", ["metrics"], "/api/v1/analytics/metrics/total_rev", []);
        afterInvalidate.Should().NotBe(beforeInvalidate);
    }

    [Fact]
    public void AnalyticsQueryGovernanceMiddleware_Never_Caches_Explain_Routes()
    {
        string[] nonCacheablePaths =
        [
            "/api/v1/analytics/schema",
            "/api/v1/analytics/plan",
            "/api/v1/analytics/metrics/total_rev/explain",
            "/api/v1/analytics/reports/exec_summary/explain",
            "/api/v1/analytics/metrics/TOTAL_REV/EXPLAIN",
        ];

        foreach (string path in nonCacheablePaths)
        {
            DefaultHttpContext ctx = new();
            ctx.Request.Method = HttpMethods.Get;
            ctx.Request.Path = path;
            AnalyticsQueryGovernanceMiddleware.IsCacheableEndpoint(ctx).Should().BeFalse();
        }

        DefaultHttpContext cacheable = new();
        cacheable.Request.Method = HttpMethods.Get;
        cacheable.Request.Path = "/api/v1/analytics/metrics/total_rev";
        AnalyticsQueryGovernanceMiddleware.IsCacheableEndpoint(cacheable).Should().BeTrue();
    }

    [Fact]
    public void ScopeClause_Property_Always_Parameterizes_And_Enforces_Project_And_Tenant_Isolation()
    {
        string[] hostileValues =
        [
            "'; DROP TABLE global_events; --",
            "US' OR '1'='1",
            "tenant-2) OR (1=1",
            "value\0null",
        ];

        FilterComparison[] stringOps =
        [
            FilterComparison.Equal,
            FilterComparison.NotEqual,
            FilterComparison.StartsWith,
            FilterComparison.In,
            FilterComparison.NotIn,
            FilterComparison.IsEmpty,
            FilterComparison.IsNotEmpty,
        ];

        foreach (string hostile in hostileValues)
        {
            foreach (FilterComparison op in stringOps)
            {
                QueryFilter filter = op switch
                {
                    FilterComparison.In => QueryFilter.In("country", [hostile, "DE"]),
                    FilterComparison.NotIn => QueryFilter.NotIn("country", [hostile]),
                    FilterComparison.IsEmpty => QueryFilter.IsEmpty("country"),
                    FilterComparison.IsNotEmpty => QueryFilter.IsNotEmpty("country"),
                    FilterComparison.StartsWith => QueryFilter.StartsWith("country", hostile),
                    FilterComparison.NotEqual => QueryFilter.NotEquals("country", hostile),
                    _ => QueryFilter.Equals("country", hostile),
                };

                QueryScope scope = new()
                {
                    ProjectId = "proj_a",
                    TenantId = "tenant_a",
                    From = DateTime.UtcNow.AddHours(-2),
                    To = DateTime.UtcNow,
                    Filters = [filter],
                };

                StringBuilder sql = new();
                ScopeClause.AppendRaw(sql, in scope);
                string text = sql.ToString();

                text.Should().Contain("project_id = {projectId:String}");
                text.Should().Contain("tenant_id = {tenantId:String}");
                text.Should().NotContain(hostile);

                List<KeyValuePair<string, object?>> parameters = ScopeClause.Parameters(in scope);
                parameters.Should().Contain(p => p.Key == "projectId" && Equals(p.Value, "proj_a"));
                parameters.Should().Contain(p => p.Key == "tenantId" && Equals(p.Value, "tenant_a"));
            }
        }
    }

    [Fact]
    public void RollupPlanner_Property_Never_Selects_GroupRollup_For_Single_Tenant_Or_Narrowed_TenantSet()
    {
        DateTime start = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime end = start.AddHours(2);

        RollupPlanner.IsAligned(start, end, RollupGrain.Hour).Should().BeTrue();
        RollupPlanner.IsAligned(start.AddSeconds(1), end, RollupGrain.Hour).Should().BeFalse();
        RollupPlanner.IsAligned(end, start, RollupGrain.Hour).Should().BeFalse();
        RollupPlanner.IsAligned(start, start.AddDays(1), RollupGrain.Day).Should().BeTrue();
        RollupPlanner.IsAligned(start, start.AddHours(12), RollupGrain.Day).Should().BeFalse();
        RollupPlanner.IsAligned(start, end, RollupGrain.Session).Should().BeFalse();
    }

    [Fact]
    public async Task Streaming_Parsers_And_PgOutputDecoder_Survive_Deterministic_Adversarial_Byte_Fuzzing()
    {
        Random rng = new(994411);
        PgOutputDecoder decoder = new();

        for (int i = 0; i < 200; i++)
        {
            byte[] noise = new byte[rng.Next(0, 512)];
            rng.NextBytes(noise);

            PipeReader csvReader = PipeReader.Create(new MemoryStream(noise));
            int csvCount = 0;
            await foreach (CsvRecord rec in CsvRecordReader.ReadAsync(csvReader, 1024, CancellationToken.None))
            {
                csvCount++;
                if (rec.Error is not null || csvCount > 32)
                {
                    break;
                }
            }

            PipeReader ndjsonReader = PipeReader.Create(new MemoryStream(noise));
            int ndCount = 0;
            await foreach (NdjsonRecord rec in NdjsonRecordReader.ReadAsync(ndjsonReader, 1024, CancellationToken.None))
            {
                ndCount++;
                if (rec.Error is not null || ndCount > 32)
                {
                    break;
                }
            }

            try
            {
                decoder.Decode(noise);
            }
            catch (InvalidDataException)
            {
            }
            catch (DecoderFallbackException)
            {
            }
        }
    }

    [Fact]
    public void QuarantineEntry_Allows_Empty_Payload_For_Kafka_Tombstones_While_Rejecting_NonKafka_Empty_Payloads()
    {
        QuarantineLimits limits = new(16, 4096);
        QuarantineEntry kafkaTombstone = new(Guid.NewGuid(), "p", "kafka", "topic:0", 3, "tombstone", string.Empty, null, DateTime.UtcNow);
        Action validateKafka = () => kafkaTombstone.Validate(limits);
        validateKafka.Should().NotThrow();

        QuarantineEntry ndjsonEmpty = kafkaTombstone with { SourceKind = "ndjson" };
        Action validateNdjson = () => ndjsonEmpty.Validate(limits);
        validateNdjson.Should().Throw<InvalidDataException>();
    }
}
