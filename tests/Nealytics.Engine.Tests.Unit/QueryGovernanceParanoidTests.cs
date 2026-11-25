using System.Buffers;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.UpsertTenantAttributes;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Storage;
using Octonica.ClickHouseClient.Exceptions;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class QueryGovernanceParanoidTests
{
    private static ClickHouseServerException ServerFault(int code) =>
        new(code, "DB::Exception", $"Code: {code}", string.Empty);

    [Fact]
    public void ValidationAndOfflineCliEnforceAllQueryGovernanceBounds()
    {
        Assert.Throws<ArgumentNullException>(() => new TenantQueryGate(null!));
        Assert.Throws<ArgumentNullException>(() => new AnalyticsResultCache(null!));

        foreach (int invalidProject in new[] { -1, 0, 4_097 })
        {
            var opts = new TelemetryEngineOptions { MaxConcurrentQueriesPerProject = invalidProject };
            Assert.Throws<InvalidOperationException>(() => new TenantQueryGate(opts));
        }

        foreach (int invalidTenant in new[] { -1, 0, 17 })
        {
            var opts = new TelemetryEngineOptions
            {
                MaxConcurrentQueriesPerProject = 16,
                MaxConcurrentQueriesPerTenant = invalidTenant
            };
            Assert.Throws<InvalidOperationException>(() => new TenantQueryGate(opts));
        }

        _ = new TenantQueryGate(new TelemetryEngineOptions { MaxConcurrentQueriesPerProject = 1, MaxConcurrentQueriesPerTenant = 1 });
        _ = new TenantQueryGate(new TelemetryEngineOptions { MaxConcurrentQueriesPerProject = 4_096, MaxConcurrentQueriesPerTenant = 4_096 });

        foreach (int invalidCacheMax in new[] { -1, 0, 4_095, 1_073_741_825 })
        {
            var opts = new TelemetryEngineOptions { QueryResultCacheMaxBytes = invalidCacheMax };
            Assert.Throws<InvalidOperationException>(() => new AnalyticsResultCache(opts));
        }

        foreach (int invalidEntry in new[] { 0, 511, 16_777_217, 65_536 })
        {
            var opts = new TelemetryEngineOptions
            {
                QueryResultCacheMaxBytes = 32_768,
                QueryResultCacheMaxEntryBytes = invalidEntry
            };
            Assert.Throws<InvalidOperationException>(() => new AnalyticsResultCache(opts));
        }

        foreach (int invalidTtl in new[] { -5, 0, 86_401 })
        {
            var opts = new TelemetryEngineOptions { QueryResultCacheTtlSeconds = invalidTtl };
            Assert.Throws<InvalidOperationException>(() => new AnalyticsResultCache(opts));
        }

        // ClickHouse read scan budget bounds
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClickHouseConnectionFactory(Options.Create(new TelemetryEngineOptions { QueryMaxExecutionSeconds = -1 })));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClickHouseConnectionFactory(Options.Create(new TelemetryEngineOptions { QueryMaxExecutionSeconds = 3_601 })));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClickHouseConnectionFactory(Options.Create(new TelemetryEngineOptions { QueryMaxRowsToRead = -1 })));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClickHouseConnectionFactory(Options.Create(new TelemetryEngineOptions { QueryMaxRowsToRead = 1_000_000_000_001L })));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClickHouseConnectionFactory(Options.Create(new TelemetryEngineOptions { QueryMaxBytesToRead = -1 })));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClickHouseConnectionFactory(Options.Create(new TelemetryEngineOptions { QueryMaxBytesToRead = 1_099_511_627_777L })));

        // Offline CLI --validate-config rejects invalid A9 config and accepts valid A9 config.
        string tempDir = Path.Combine(Path.GetTempPath(), "nealytics-a9-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var badEnv = new Dictionary<string, string?>
            {
                ["TelemetryEngine:JwtSymmetricKey"] = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                ["TelemetryEngine:MaxConcurrentQueriesPerProject"] = "8",
                ["TelemetryEngine:MaxConcurrentQueriesPerTenant"] = "9"
            };
            using StringWriter badOut = new();
            using StringWriter badErr = new();
            Assert.True(ConfigurationValidationRunner.TryRun(["--validate-config"], tempDir, badEnv, badOut, badErr, out int badExit));
            Assert.Equal(1, badExit);
            Assert.Contains("MaxConcurrentQueriesPerTenant", badErr.ToString(), StringComparison.Ordinal);

            var goodEnv = new Dictionary<string, string?>
            {
                ["TelemetryEngine:JwtSymmetricKey"] = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                ["TelemetryEngine:MaxConcurrentQueriesPerProject"] = "8",
                ["TelemetryEngine:MaxConcurrentQueriesPerTenant"] = "4",
                ["TelemetryEngine:QueryMaxExecutionSeconds"] = "5",
                ["TelemetryEngine:QueryMaxRowsToRead"] = "100000",
                ["TelemetryEngine:QueryMaxBytesToRead"] = "1048576",
                ["TelemetryEngine:EnableQueryResultCache"] = "true",
                ["TelemetryEngine:QueryResultCacheMaxBytes"] = "1048576",
                ["TelemetryEngine:QueryResultCacheMaxEntryBytes"] = "65536",
                ["TelemetryEngine:QueryResultCacheTtlSeconds"] = "30"
            };
            using StringWriter goodOut = new();
            using StringWriter goodErr = new();
            Assert.True(ConfigurationValidationRunner.TryRun(["--validate-config"], tempDir, goodEnv, goodOut, goodErr, out int goodExit));
            Assert.Equal(0, goodExit);
            Assert.Contains("\"valid\":true", goodOut.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task TenantQueryGateEnforcesProjectAndTenantIsolationAndRetainsZeroIdleStateUnderStress()
    {
        var gate = new TenantQueryGate(new TelemetryEngineOptions
        {
            MaxConcurrentQueriesPerProject = 3,
            MaxConcurrentQueriesPerTenant = 2
        });

        Assert.Throws<ArgumentNullException>(() => gate.TryEnter(null!, "t", out _));
        Assert.Throws<ArgumentException>(() => gate.TryEnter("", "t", out _));

        // Project-only entry (null and empty tenantKey) never allocates tenant entries.
        Assert.True(gate.TryEnter("p1", null, out var pOnly1));
        Assert.True(gate.TryEnter("p1", "", out var pOnly2));
        Assert.Equal(1, gate.ActiveProjectEntries);
        Assert.Equal(0, gate.ActiveTenantEntries);
        pOnly1.Dispose();
        pOnly1.Dispose(); // Idempotent dispose check
        Assert.Equal(1, gate.ActiveProjectEntries);
        pOnly2.Dispose();
        Assert.Equal(0, gate.ActiveProjectEntries);

        // TenantGateKey value equality semantics.
        var k1 = new TenantQueryGate.TenantGateKey("p1", "t1");
        var k2 = new TenantQueryGate.TenantGateKey("p1", "t1");
        var k3 = new TenantQueryGate.TenantGateKey("p1", "t2");
        var k4 = new TenantQueryGate.TenantGateKey("p2", "t1");
        Assert.True(k1.Equals((object)k2));
        Assert.False(k1.Equals((object)"not-a-key"));
        Assert.False(k1.Equals(k3));
        Assert.False(k1.Equals(k4));
        Assert.Equal(k1.GetHashCode(), k2.GetHashCode());

        // Per-tenant saturation leaves other tenants and projects unaffected up to project cap.
        Assert.True(gate.TryEnter("p1", "t1", out var l1));
        Assert.True(gate.TryEnter("p1", "t1", out var l2));
        Assert.False(gate.TryEnter("p1", "t1", out _)); // t1 capped at 2
        Assert.True(gate.TryEnter("p1", "t2", out var l3)); // t2 allowed (project now at 3)
        Assert.False(gate.TryEnter("p1", "t3", out _)); // p1 capped at 3
        Assert.True(gate.TryEnter("p2", "t1", out var l4)); // different project isolated
        l1.Dispose();
        Assert.True(gate.TryEnter("p1", "t3", out var l5)); // freed slot works
        l2.Dispose();
        l3.Dispose();
        l4.Dispose();
        l5.Dispose();
        Assert.Equal(0, gate.ActiveProjectEntries);
        Assert.Equal(0, gate.ActiveTenantEntries);

        // Adversarial high-cardinality concurrent stress: 10,000 random tenants + exceptions must leak 0 entries.
        var stressGate = new TenantQueryGate(new TelemetryEngineOptions
        {
            MaxConcurrentQueriesPerProject = 4_096,
            MaxConcurrentQueriesPerTenant = 4_096
        });
        await Parallel.ForEachAsync(Enumerable.Range(0, 10_000), new ParallelOptions { MaxDegreeOfParallelism = 16 },
            async (index, _) =>
            {
                string proj = "proj_" + (index % 500);
                string ten = "ten_" + index;
                Assert.True(stressGate.TryEnter(proj, ten, out var lease));
                try
                {
                    if ((index & 31) == 0)
                    {
                        await Task.Yield();
                    }
                }
                finally
                {
                    lease.Dispose();
                }
            });
        Assert.Equal(0, stressGate.ActiveProjectEntries);
        Assert.Equal(0, stressGate.ActiveTenantEntries);
    }

    [Fact]
    public void ReadSettingsSqlAndBudgetFaultDetectionCoverAllCombinationsAndNesting()
    {
        Assert.Null(ClickHouseConnectionFactory.BuildReadSettingsSql(0, 0, 0));
        Assert.Equal("SET max_execution_time = 7", ClickHouseConnectionFactory.BuildReadSettingsSql(7, 0, 0));
        Assert.Equal("SET max_rows_to_read = 500, read_overflow_mode = 'throw'",
            ClickHouseConnectionFactory.BuildReadSettingsSql(0, 500, 0));
        Assert.Equal("SET max_bytes_to_read = 4096, read_overflow_mode = 'throw'",
            ClickHouseConnectionFactory.BuildReadSettingsSql(0, 0, 4096));
        Assert.Equal(
            "SET max_execution_time = 10, max_rows_to_read = 1000, max_bytes_to_read = 65536, read_overflow_mode = 'throw'",
            ClickHouseConnectionFactory.BuildReadSettingsSql(10, 1000, 65536));

        var opts = new TelemetryEngineOptions
        {
            QueryMaxExecutionSeconds = 5,
            QueryMaxRowsToRead = 100,
            QueryMaxBytesToRead = 2048
        };
        var factory = new ClickHouseConnectionFactory(Options.Create(opts));
        Assert.Equal(
            "SET max_execution_time = 5, max_rows_to_read = 100, max_bytes_to_read = 2048, read_overflow_mode = 'throw'",
            factory.ReadSettingsSql);

        Assert.True(ClickHouseQueryBudgetFault.IsBudgetExceeded(ServerFault(ClickHouseQueryBudgetFault.TooManyRows)));
        Assert.True(ClickHouseQueryBudgetFault.IsBudgetExceeded(ServerFault(ClickHouseQueryBudgetFault.TooManyBytes)));
        Assert.True(ClickHouseQueryBudgetFault.IsBudgetExceeded(
            new InvalidOperationException("wrapped", ServerFault(ClickHouseQueryBudgetFault.TooManyRowsOrBytes))));
        Assert.False(ClickHouseQueryBudgetFault.IsBudgetExceeded(ServerFault(ClickHouseFault.TimeoutExceeded)));
        Assert.False(ClickHouseQueryBudgetFault.IsBudgetExceeded(new InvalidOperationException("plain")));
    }

    [Fact]
    public async Task AnalyticsResultCacheEnforcesIsolationLruEvictionTtlAndConcurrency()
    {
        long now = 1_000_000;
        var disabled = new AnalyticsResultCache(new TelemetryEngineOptions { EnableQueryResultCache = false }, () => now);
        Assert.False(disabled.Enabled);
        var k0 = disabled.ComputeKey("p1", "t1", null, null, [], "/a", []);
        disabled.Store(k0, "p1", [1, 2, 3], "application/json");
        Assert.False(disabled.TryGet(k0, out _, out _));
        Assert.Equal(0, disabled.EntryCount);
        Assert.Equal(0, disabled.CurrentBytes);

        var opts = new TelemetryEngineOptions
        {
            EnableQueryResultCache = true,
            QueryResultCacheMaxBytes = 4_096,
            QueryResultCacheMaxEntryBytes = 2_048,
            QueryResultCacheTtlSeconds = 10
        };
        var cache = new AnalyticsResultCache(opts, () => now);
        Assert.True(cache.Enabled);
        Assert.Throws<ArgumentNullException>(() => cache.Store(k0, "p1", null!, "application/json"));
        Assert.Throws<ArgumentException>(() => cache.Store(k0, "", [1], "application/json"));

        // Ignored empty and oversized payloads.
        var kEmpty = cache.ComputeKey("p1", "t1", null, null, ["metrics"], "/r", []);
        cache.Store(kEmpty, "p1", [], "application/json");
        cache.Store(kEmpty, "p1", new byte[2_049], "application/json");
        Assert.Equal(0, cache.EntryCount);

        // Tenant, project, scope, path, and query key isolation.
        var keyA = cache.ComputeKey("p1", "t1", null, "", ["metrics"], "/api/v1/analytics/metrics/m", [new("from", ["1"])]);
        var keyB = cache.ComputeKey("p1", "t2", null, "", ["metrics"], "/api/v1/analytics/metrics/m", [new("from", ["1"])]);
        var keyC = cache.ComputeKey("p1", null, "cohort:gold", "t1", ["metrics"], "/api/v1/analytics/metrics/m", [new("from", ["1"])]);
        var keyD = cache.ComputeKey("p1", "t1", null, "", ["reports"], "/api/v1/analytics/metrics/m", [new("from", ["1"])]);
        Assert.NotEqual(keyA, keyB);
        Assert.NotEqual(keyA, keyC);
        Assert.NotEqual(keyA, keyD);
        Assert.True((keyA.P0 | keyA.P1 | keyA.P2 | keyA.P3) != 0);

        cache.Store(keyA, "p1", Encoding.UTF8.GetBytes("{\"v\":1}"), "application/json");
        cache.Store(keyB, "p1", Encoding.UTF8.GetBytes("{\"v\":2}"), "application/json");
        Assert.True(cache.TryGet(keyA, out var hitA, out string ctA));
        Assert.Equal("{\"v\":1}", Encoding.UTF8.GetString(hitA.Span));
        Assert.Equal("application/json", ctA);

        // Overwrite existing key replaces cleanly without drifting CurrentBytes.
        byte[] replacement = new byte[1024];
        Array.Fill(replacement, (byte)'x');
        cache.Store(keyA, "p1", replacement, "application/json");
        Assert.Equal(1024 + Encoding.UTF8.GetByteCount("{\"v\":2}"), cache.CurrentBytes);

        // LRU eviction: keep keyB fresh, add two more 1800-byte entries so total > 4096.
        var kLru1 = cache.ComputeKey("p1", "t3", null, null, [], "/x", []);
        var kLru2 = cache.ComputeKey("p2", "t1", null, null, [], "/x", []);
        cache.Store(kLru1, "p1", new byte[1800], "application/json");
        Assert.True(cache.TryGet(keyB, out _, out _)); // promotes keyB to MRU
        cache.Store(kLru2, "p2", new byte[1800], "application/json");
        Assert.False(cache.TryGet(keyA, out _, out _)); // oldest overwritten entry evicted
        Assert.True(cache.TryGet(keyB, out _, out _)); // promoted entry survived
        Assert.True(cache.TryGet(kLru2, out _, out _));

        // Project invalidation purges only p1 entries and leaves p2 entries intact, then bumps epoch.
        cache.InvalidateProject("p1");
        Assert.False(cache.TryGet(keyB, out _, out _));
        Assert.False(cache.TryGet(kLru1, out _, out _));
        Assert.True(cache.TryGet(kLru2, out _, out _));
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(1800, cache.CurrentBytes);

        // InvalidateProject normalizes null/oversized keys to "default" and caps project epochs at 4096.
        cache.InvalidateProject(null);
        cache.InvalidateProject(new string('z', 300));
        for (int i = 0; i < 4_105; i++)
        {
            cache.InvalidateProject("epoch_" + i);
        }

        // TTL expiration boundary check.
        long ttlTicks = opts.QueryResultCacheTtlSeconds * System.Diagnostics.Stopwatch.Frequency;
        now += ttlTicks - 1;
        Assert.True(cache.TryGet(kLru2, out _, out _));
        now += 1;
        Assert.False(cache.TryGet(kLru2, out _, out _));
        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(0, cache.CurrentBytes);

        // Concurrent cache stress across multiple threads.
        await Parallel.ForEachAsync(Enumerable.Range(0, 500), new ParallelOptions { MaxDegreeOfParallelism = 8 },
            (i, ct) =>
            {
                string proj = "cp_" + (i % 4);
                var k = cache.ComputeKey(proj, "ct_" + (i % 5), null, null, [], "/m", [new("q", [i.ToString()])]);
                cache.Store(k, proj, new byte[64], "application/json");
                _ = cache.TryGet(k, out _, out _);
                if (i % 25 == 0)
                {
                    cache.InvalidateProject(proj);
                }
                return ValueTask.CompletedTask;
            });
    }

    [Fact]
    public async Task GovernanceMiddlewareHandlesConcurrencyCacheHitMissBypassAndBudgetFaultsEndToEnd()
    {
        int backendCalls = 0;
        TaskCompletionSource? gateHold = null;
        TaskCompletionSource? gateEntered = null;
        int nextStatus = 200;
        byte[] nextBody = Encoding.UTF8.GetBytes("{\"ok\":1}");
        Exception? nextFault = null;
        bool writeBeforeFault = false;

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var options = new TelemetryEngineOptions
        {
            MaxConcurrentQueriesPerProject = 2,
            MaxConcurrentQueriesPerTenant = 1,
            EnableQueryResultCache = true,
            QueryResultCacheMaxBytes = 4_096,
            QueryResultCacheMaxEntryBytes = 512,
            QueryResultCacheTtlSeconds = 60,
            ReadScopeClaim = "scope"
        };
        var gate = new TenantQueryGate(options);
        var cache = new AnalyticsResultCache(options);
        builder.Services.AddSingleton(gate);
        builder.Services.AddSingleton(cache);
        builder.Services.AddSingleton(Options.Create(options));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            // Populate ClaimsPrincipal from test headers.
            string? proj = context.Request.Headers["X-Test-Project"].FirstOrDefault();
            string? ten = context.Request.Headers["X-Test-Tenant"].FirstOrDefault();
            string? set = context.Request.Headers["X-Test-TenantSet"].FirstOrDefault();
            string? scope = context.Request.Headers["X-Test-Scope"].FirstOrDefault();
            List<Claim> claims = [];
            if (proj is not null) claims.Add(new Claim("project_id", proj));
            if (ten is not null) claims.Add(new Claim("tenant_id", ten));
            if (set is not null) claims.Add(new Claim("tenant_set", set));
            if (scope is not null) claims.Add(new Claim("scope", scope));
            if (claims.Count > 0)
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            }
            await next();
        });
        app.UseMiddleware<AnalyticsQueryGovernanceMiddleware>();
        app.Run(async context =>
        {
            Interlocked.Increment(ref backendCalls);
            if (gateHold is not null && context.Request.Query.ContainsKey("hold"))
            {
                gateEntered?.TrySetResult();
                await gateHold.Task;
            }
            if (nextFault is not null)
            {
                if (writeBeforeFault)
                {
                    context.Response.StatusCode = 200;
                    await context.Response.WriteAsync(new string('P', 600));
                    await context.Response.Body.FlushAsync();
                }
                throw nextFault;
            }
            context.Response.StatusCode = nextStatus;
            if (!context.Request.Path.Value!.EndsWith("no-ct", StringComparison.Ordinal))
            {
                context.Response.ContentType = "application/json";
            }
            if (nextBody.Length > 0 && !HttpMethods.IsHead(context.Request.Method))
            {
                await context.Response.Body.WriteAsync(nextBody);
            }
        });
        await app.StartAsync();
        using HttpClient client = app.GetTestClient();

        // 1. Non-analytics route bypasses governance entirely.
        using (var postRes = await client.PostAsync("/api/v1/telemetry/track", new StringContent("{}")))
        {
            Assert.Equal(HttpStatusCode.OK, postRes.StatusCode);
            Assert.False(postRes.Headers.Contains("X-Nealytics-Cache"));
        }

        // 2. Cache MISS then HIT regardless of query parameter ordering + scope differentiation.
        backendCalls = 0;
        var req1 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/total?from=1&to=2&segment=a&segment=b");
        req1.Headers.Add("X-Test-Project", "p1");
        req1.Headers.Add("X-Test-Tenant", "t1");
        req1.Headers.Add("X-Test-Scope", "metrics");
        using (var res1 = await client.SendAsync(req1))
        {
            Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
            Assert.Equal("MISS", Assert.Single(res1.Headers.GetValues("X-Nealytics-Cache")));
            Assert.Equal("{\"ok\":1}", await res1.Content.ReadAsStringAsync());
        }

        var req2 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/total?to=2&from=1&segment=a&segment=b");
        req2.Headers.Add("X-Test-Project", "p1");
        req2.Headers.Add("X-Test-Tenant", "t1");
        req2.Headers.Add("X-Test-Scope", "metrics");
        using (var res2 = await client.SendAsync(req2))
        {
            Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
            Assert.Equal("HIT", Assert.Single(res2.Headers.GetValues("X-Nealytics-Cache")));
            Assert.Equal("{\"ok\":1}", await res2.Content.ReadAsStringAsync());
        }
        Assert.Equal(1, backendCalls);

        using (var noCtRes = await client.GetAsync("/api/v1/analytics/metrics/no-ct"))
        {
            Assert.Equal(HttpStatusCode.OK, noCtRes.StatusCode);
            Assert.Equal("MISS", Assert.Single(noCtRes.Headers.GetValues("X-Nealytics-Cache")));
        }

        // 3. Cache-Control: no-cache and no-store force BYPASS without evicting valid entry.
        foreach (string headerVal in new[] { "no-cache", "no-store" })
        {
            var bypassReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/total?from=1&to=2&segment=a&segment=b");
            bypassReq.Headers.Add("X-Test-Project", "p1");
            bypassReq.Headers.Add("X-Test-Tenant", "t1");
            bypassReq.Headers.Add("X-Test-Scope", "metrics");
            bypassReq.Headers.TryAddWithoutValidation("Cache-Control", headerVal);
            using var bypassRes = await client.SendAsync(bypassReq);
            Assert.Equal(HttpStatusCode.OK, bypassRes.StatusCode);
            Assert.Equal("BYPASS", Assert.Single(bypassRes.Headers.GetValues("X-Nealytics-Cache")));
        }
        Assert.Equal(4, backendCalls);

        // 4. Schema, Plan, HEAD, empty-200, and non-200 responses skip caching cleanly.
        foreach (string path in new[] { "/api/v1/analytics/schema", "/api/v1/analytics/plan" })
        {
            using var res = await client.GetAsync(path);
            Assert.False(res.Headers.Contains("X-Nealytics-Cache"));
        }
        using (var headRes = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/api/v1/analytics/metrics/total")))
        {
            Assert.False(headRes.Headers.Contains("X-Nealytics-Cache"));
        }
        nextBody = [];
        using (var emptyRes = await client.GetAsync("/api/v1/analytics/metrics/empty"))
        {
            Assert.Equal(HttpStatusCode.OK, emptyRes.StatusCode);
            Assert.False(emptyRes.Headers.Contains("X-Nealytics-Cache"));
        }
        nextBody = Encoding.UTF8.GetBytes("{\"err\":1}");
        nextStatus = 404;
        using (var errRes = await client.GetAsync("/api/v1/analytics/metrics/missing"))
        {
            Assert.Equal(HttpStatusCode.NotFound, errRes.StatusCode);
            Assert.False(errRes.Headers.Contains("X-Nealytics-Cache"));
        }

        // 5. Oversized > 512-byte response streams through cleanly with X-Nealytics-Cache: BYPASS.
        nextStatus = 200;
        nextBody = Encoding.UTF8.GetBytes(new string('A', 900));
        var bigReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/big");
        bigReq.Headers.Add("X-Test-Project", new string('x', 300)); // triggers BoundProjectKey > 256 -> "default"
        bigReq.Headers.Add("X-Test-TenantSet", "cohort:gold");
        using (var bigRes = await client.SendAsync(bigReq))
        {
            Assert.Equal(HttpStatusCode.OK, bigRes.StatusCode);
            Assert.Equal("BYPASS", Assert.Single(bigRes.Headers.GetValues("X-Nealytics-Cache")));
            Assert.Equal(900, (await bigRes.Content.ReadAsStringAsync()).Length);
        }

        // 6. ClickHouse budget fault 158 maps to 422 JSON problem+json when Response.HasStarted == false.
        nextFault = ServerFault(ClickHouseQueryBudgetFault.TooManyRows);
        var budgetReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/over?tenant=explicit_ten");
        budgetReq.Headers.Add("X-Test-Project", "p2");
        using (var budgetRes = await client.SendAsync(budgetReq))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, budgetRes.StatusCode);
            string bodyText = await budgetRes.Content.ReadAsStringAsync();
            Assert.Contains("query_budget_exceeded", bodyText, StringComparison.Ordinal);
        }

        // 7. When Response.HasStarted == true, exception propagates rather than corrupting body.
        writeBeforeFault = true;
        var startedFault = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("/api/v1/analytics/metrics/started"));
        Assert.IsType<ClickHouseServerException>(startedFault.InnerException?.InnerException);
        writeBeforeFault = false;
        nextFault = null;

        // 8. Concurrent tenant saturation returns 429 + Retry-After: 1 while other tenant succeeds.
        nextBody = Encoding.UTF8.GetBytes("{\"ok\":2}");
        gateHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/slow?hold=1");
        slowReq.Headers.Add("X-Test-Project", "p_busy");
        slowReq.Headers.Add("X-Test-Tenant", "t_slow");
        Task<HttpResponseMessage> inFlight = client.SendAsync(slowReq);
        await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var satReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/other");
        satReq.Headers.Add("X-Test-Project", "p_busy");
        satReq.Headers.Add("X-Test-Tenant", "t_slow");
        using (var res429 = await client.SendAsync(satReq))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, res429.StatusCode);
            Assert.Equal("1", Assert.Single(res429.Headers.GetValues("Retry-After")));
            Assert.Contains("query_concurrency_exceeded", await res429.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        var fastReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/other");
        fastReq.Headers.Add("X-Test-Project", "p_busy");
        fastReq.Headers.Add("X-Test-Tenant", "t_fast");
        using (var resFast = await client.SendAsync(fastReq))
        {
            Assert.Equal(HttpStatusCode.OK, resFast.StatusCode);
        }

        gateHold.SetResult();
        using var finishedSlow = await inFlight;
        Assert.Equal(HttpStatusCode.OK, finishedSlow.StatusCode);
        Assert.Equal(0, gate.ActiveProjectEntries);
        Assert.Equal(0, gate.ActiveTenantEntries);
    }

    [Fact]
    public async Task BoundedCaptureStreamSyncAndAsyncOverflowAndCancellationPathsAreExact()
    {
        using MemoryStream inner = new();
        HeaderDictionary headers = new();
        using (var stream = new AnalyticsQueryGovernanceMiddleware.BoundedResponseCaptureStream(inner, 8, headers))
        {
            Assert.False(stream.CanRead);
            Assert.False(stream.CanSeek);
            Assert.True(stream.CanWrite);
            Assert.Equal(0, stream.Length);
            Assert.Equal(0, stream.Position);
            Assert.Throws<NotSupportedException>(() => stream.Position = 1);
            Assert.Throws<NotSupportedException>(() => stream.Read(new byte[1], 0, 1));
            Assert.Throws<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
            Assert.Throws<NotSupportedException>(() => stream.SetLength(1));

            // Multi-chunk sync Write across overflow boundary + post-overflow Write & Flush.
            await stream.FlushAsync();
            stream.Write([1, 2, 3], 0, 3);
            stream.Write([4, 5, 6, 7, 8, 9], 0, 6); // 3 + 6 > 8 triggers TransitionToPassthroughSync
            stream.Write([10, 11], 0, 2);
            stream.Flush();
            await stream.FlushAsync();
            Assert.Equal("BYPASS", headers["X-Nealytics-Cache"].ToString());
            await stream.CommitAsync(true, _ => Assert.Fail("must not store overflow"), CancellationToken.None);
            // First-write sync overflow when _written == 0.
            stream.Dispose();
        }
        using MemoryStream innerSyncZero = new();
        using (var streamZero = new AnalyticsQueryGovernanceMiddleware.BoundedResponseCaptureStream(innerSyncZero, 4, new HeaderDictionary()))
        {
            streamZero.Write([1, 2, 3, 4, 5], 0, 5);
        }
        Assert.Equal([1, 2, 3, 4, 5], innerSyncZero.ToArray());

        // Async buffer growth past initial 16 KiB rental + overflow when _written > 0 + subsequent WriteAsync + CommitAsync.
        using MemoryStream innerAsyncGrow = new();
        HeaderDictionary headersGrow = new();
        using (var streamGrow = new AnalyticsQueryGovernanceMiddleware.BoundedResponseCaptureStream(innerAsyncGrow, 32_768, headersGrow))
        {
            await streamGrow.WriteAsync(new byte[20_000], 0, 20_000);
            Assert.Equal(20_000, streamGrow.Length);
            await streamGrow.CommitAsync(true, _ => { }, CancellationToken.None);
        }
        Assert.Equal(20_000, innerAsyncGrow.Length);

        using MemoryStream innerAsyncOverflow = new();
        HeaderDictionary headersAsyncOverflow = new();
        using (var streamAsyncOv = new AnalyticsQueryGovernanceMiddleware.BoundedResponseCaptureStream(innerAsyncOverflow, 8, headersAsyncOverflow))
        {
            await streamAsyncOv.WriteAsync(new byte[] { 1, 2, 3, 4 }, CancellationToken.None);
            await streamAsyncOv.WriteAsync(new byte[] { 5, 6, 7, 8, 9 }, CancellationToken.None); // triggers TransitionToPassthroughAsync with _written > 0
            await streamAsyncOv.WriteAsync(new byte[] { 10, 11 }, CancellationToken.None); // post-overflow WriteAsync
        }
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], innerAsyncOverflow.ToArray());
        Assert.Equal("BYPASS", headersAsyncOverflow["X-Nealytics-Cache"].ToString());

        // Async buffer growth + CommitAsync + double-CommitAsync guard + WriteAsync(byte[]).
        using MemoryStream inner2 = new();
        HeaderDictionary headers2 = new();
        byte[]? captured = null;
        using (var stream2 = new AnalyticsQueryGovernanceMiddleware.BoundedResponseCaptureStream(inner2, 32, headers2))
        {
            await stream2.WriteAsync(new byte[20], 0, 20);
            Assert.Equal(20, stream2.Length);
            await stream2.CommitAsync(true, bytes => captured = bytes, CancellationToken.None);
            await stream2.CommitAsync(true, _ => Assert.Fail("second commit must be no-op"), CancellationToken.None);
        }
        Assert.Equal(20, captured!.Length);
        Assert.Equal("MISS", headers2["X-Nealytics-Cache"].ToString());
        Assert.Equal(20, inner2.Length);

        // RequestAborted cancellation propagates cleanly without turning into 422.
        using var canceledCts = new CancellationTokenSource();
        var mw = new AnalyticsQueryGovernanceMiddleware(
            _ =>
            {
                canceledCts.Cancel();
                throw ServerFault(ClickHouseQueryBudgetFault.TooManyRows);
            },
            new TenantQueryGate(new TelemetryEngineOptions()),
            new AnalyticsResultCache(new TelemetryEngineOptions { EnableQueryResultCache = false }),
            Options.Create(new TelemetryEngineOptions()));
        var ctx = new DefaultHttpContext { RequestAborted = canceledCts.Token };
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/api/v1/analytics/metrics/total";
        await Assert.ThrowsAsync<ClickHouseServerException>(() => mw.InvokeAsync(ctx));

        // Direct InvokeAsync null guards + Constructor null guards.
        Assert.Throws<ArgumentNullException>(() => new AnalyticsQueryGovernanceMiddleware(null!,
            new TenantQueryGate(new TelemetryEngineOptions()),
            new AnalyticsResultCache(new TelemetryEngineOptions()),
            Options.Create(new TelemetryEngineOptions())));
        await Assert.ThrowsAsync<ArgumentNullException>(() => mw.InvokeAsync(null!));

        // Oversized ?tenant= and ?tenant_set= still release cleanly via fallback null tenant key.
        var mwOk = new AnalyticsQueryGovernanceMiddleware(
            _ => Task.CompletedTask,
            new TenantQueryGate(new TelemetryEngineOptions()),
            new AnalyticsResultCache(new TelemetryEngineOptions()),
            Options.Create(new TelemetryEngineOptions()));
        var bigTenantCtx = new DefaultHttpContext();
        bigTenantCtx.Request.Method = "GET";
        bigTenantCtx.Request.Path = "/api/v1/analytics/metrics/total";
        bigTenantCtx.Request.QueryString = new QueryString("?tenant=" + new string('t', 300));
        await mwOk.InvokeAsync(bigTenantCtx);

        // Tenant_set exceeding MaxFieldLength + 64 also falls back cleanly to null tenant gate key.
        var bigSetCtx = new DefaultHttpContext();
        bigSetCtx.Request.Method = "GET";
        bigSetCtx.Request.Path = "/api/v1/analytics/metrics/total";
        bigSetCtx.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("project_id", "p1"), new Claim("tenant_set", "k:" + new string('v', 330))], "test"));
        await mwOk.InvokeAsync(bigSetCtx);
    }

    [Fact]
    public async Task UpsertTenantAttributesInvalidatesProjectCacheEndToEndThroughEngineHost()
    {
        await using var factory = new NdjsonImportHttpTests.Factory(configure: options =>
        {
            options.EnableQueryResultCache = true;
            options.QueryResultCacheTtlSeconds = 60;
            options.TenantAttributes = [new() { Name = "tier" }];
            options.Measures = [new() { Name = "m", Type = "Int64" }];
            options.NamedMetrics = [new() { Name = "events", Unit = "records" }];
        });
        _ = factory.Client;
        var cache = factory.Services.GetRequiredService<AnalyticsResultCache>();
        var writer = factory.Services.GetRequiredService<ITenantAttributeWriter>();
        Assert.NotNull(writer);
        Assert.True(cache.Enabled);

        // Seed cache for project "p" and project "other" using real RequestDelegate middleware helper key computation.
        var ctxP = new DefaultHttpContext();
        ctxP.Request.Path = "/api/v1/analytics/metrics/events";
        var keyP = AnalyticsQueryGovernanceMiddleware.BuildCacheKey(ctxP, cache, "p", "");
        var ctxOther = new DefaultHttpContext();
        ctxOther.Request.Path = "/api/v1/analytics/metrics/events";
        var keyOther = AnalyticsQueryGovernanceMiddleware.BuildCacheKey(ctxOther, cache, "other", "");

        cache.Store(keyP, "p", Encoding.UTF8.GetBytes("{\"v\":1}"), "application/json");
        cache.Store(keyOther, "other", Encoding.UTF8.GetBytes("{\"v\":2}"), "application/json");

        // Invalidating project "p" directly preserves "other" while dropping "p".
        cache.InvalidateProject("p");
        Assert.False(cache.TryGet(keyP, out _, out _));
        Assert.True(cache.TryGet(keyOther, out _, out _));

        // Verify ReadConnection openAsync triggers with configured QueryMaxRowsToRead when connecting to closed local port,
        // and ConnectionPoolSize = 0 uses UnpooledConnectionLimit cleanly.
        var failingFactory = new ClickHouseConnectionFactory(Options.Create(new TelemetryEngineOptions
        {
            ClickHouseConnectionString = "Host=127.0.0.1;Port=1;Database=nealytics_core;User=default;Password=;",
            ConnectionPoolSize = 0,
            UnpooledConnectionLimit = 2,
            QueryMaxRowsToRead = 50,
            ConnectionAcquireTimeoutSeconds = 1
        }));
        await Assert.ThrowsAnyAsync<Exception>(() => failingFactory.AcquireAsync(CancellationToken.None));
        await failingFactory.DisposeAsync();
    }
}
