using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.ConfigDiffAndFixtures;
using Nealytics.Engine.Features.McpServer;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class McpServerParanoidTests
{
    private const string JwtSigningKey = NoDatabaseWebFactory.JwtKey;

    private static string IssueJwt(
        string? projectId = "alpha",
        string? tenantId = "t1",
        string? tenantSet = null,
        string? scope = "*",
        string? role = "admin")
    {
        List<Claim> claims = [];
        if (projectId is not null)
        {
            claims.Add(new Claim("project_id", projectId));
        }
        if (tenantId is not null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }
        if (tenantSet is not null)
        {
            claims.Add(new Claim("tenant_set", tenantSet));
        }
        if (scope is not null)
        {
            claims.Add(new Claim("scope", scope));
        }
        if (role is not null)
        {
            claims.Add(new Claim("role", role));
        }
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes(JwtSigningKey));
        JwtSecurityToken token = new(
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static HttpRequestMessage PostMcp(string jsonBody, string? bearerToken, string? contentType = "application/json", string query = "")
    {
        HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/mcp" + query);
        if (bearerToken is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
        req.Content = contentType is null
            ? new ByteArrayContent(Encoding.UTF8.GetBytes(jsonBody))
            : new StringContent(jsonBody, Encoding.UTF8, MediaTypeHeaderValue.Parse(contentType));
        return req;
    }

    private static async Task<JsonDocument> SendJsonAsync(HttpClient client, HttpRequestMessage req, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using HttpResponseMessage resp = await client.SendAsync(req);
        string raw = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == expected, $"Expected {(int)expected}, got {(int)resp.StatusCode}: {raw}");
        return JsonDocument.Parse(raw);
    }

    [Fact]
    public async Task DisabledByDefaultReturnsNotFound()
    {
        await using ProjectContextHttpTests.Factory factory = new();
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage req = PostMcp("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", IssueJwt());
        using HttpResponseMessage resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(4095)]
    [InlineData(262145)]
    public void InvalidMcpMaxRequestBytesIsRejectedAtValidationAndDiff(int badLimit)
    {
        TelemetryEngineOptions opts = new()
        {
            WriteAheadLogDirectory = Path.GetTempPath(),
            JwtSymmetricKey = JwtSigningKey,
            McpMaxRequestBytes = badLimit,
        };
        Assert.Throws<InvalidOperationException>(() => McpToolDispatcher.ValidateOptions(opts));
        Assert.Throws<InvalidOperationException>(() => ConfigurationValidationRunner.ValidateOptions(opts));

        foreach (int exactValid in new[] { 4_096, 262_144 })
        {
            McpToolDispatcher.ValidateOptions(new TelemetryEngineOptions
            {
                WriteAheadLogDirectory = Path.GetTempPath(),
                JwtSymmetricKey = JwtSigningKey,
                McpMaxRequestBytes = exactValid,
            });
        }
    }

    [Fact]
    public void ReloadCompatibilityAndConfigDiffDetectMcpTopologyChanges()
    {
        TelemetryEngineOptions baseline = new()
        {
            WriteAheadLogDirectory = Path.GetTempPath(),
            JwtSymmetricKey = JwtSigningKey,
            EnableMcpServer = false,
            McpMaxRequestBytes = 32_768,
        };
        TelemetryEngineOptions toggleMcp = new()
        {
            WriteAheadLogDirectory = Path.GetTempPath(),
            JwtSymmetricKey = JwtSigningKey,
            EnableMcpServer = true,
            McpMaxRequestBytes = 65_536,
        };
        ProjectCatalog baseCatalog = new(baseline, ConfigDiffAnalyzer.CompileDefault(baseline));
        ProjectCatalog nextCatalog = new(toggleMcp, ConfigDiffAnalyzer.CompileDefault(toggleMcp));
        IReadOnlyList<string> reasons = ReloadCompatibilityGuard.Check(baseline, baseCatalog.Storage, toggleMcp, nextCatalog.Storage);
        Assert.Contains("topology:EnableMcpServer", reasons);
        Assert.Contains("topology:McpMaxRequestBytes", reasons);

        ConfigDiffResponse diff = ConfigDiffAnalyzer.Analyze(baseline, toggleMcp);
        Assert.True(diff.RequiresRestart);
        Assert.Contains("topology:EnableMcpServer", diff.BlockingReasons);
        Assert.Contains("topology:McpMaxRequestBytes", diff.BlockingReasons);
        Assert.Contains(diff.Changes, c => c.Reason == "topology:EnableMcpServer" && c.Severity == "breaking_or_restart_required");
        Assert.Contains(diff.Changes, c => c.Reason == "topology:McpMaxRequestBytes" && c.Severity == "breaking_or_restart_required");
    }

    [Fact]
    public async Task EnforcesStrictReadCredentialTransportAndSizeGates()
    {
        await using ProjectContextHttpTests.Factory factory = new(customize: o =>
        {
            o.EnableMcpServer = true;
            o.McpMaxRequestBytes = 4_096;
            o.AdminReloadKey = "super-secret-reload-key-1234";
        });
        using HttpClient client = factory.CreateClient();

        // Missing auth -> 401
        using (HttpResponseMessage r = await client.SendAsync(PostMcp("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", null)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        }

        // Write/admin credentials MUST be explicitly rejected with 403 write_credential_rejected — even alongside a valid Bearer JWT!
        foreach ((string headerName, string headerVal, string query) in new[]
        {
            ("X-Project-Key", "alpha-key", ""),
            ("", "", "?k=alpha-key"),
            ("X-Admin-Reload-Key", "super-secret-reload-key-1234", ""),
        })
        {
            using HttpRequestMessage anonWrite = PostMcp("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", null, "application/json", query);
            if (!string.IsNullOrEmpty(headerName)) anonWrite.Headers.Add(headerName, headerVal);
            using JsonDocument d1 = await SendJsonAsync(client, anonWrite, HttpStatusCode.Forbidden);
            Assert.Equal("write_credential_rejected", d1.RootElement.GetProperty("type").GetString());

            using HttpRequestMessage mixedWrite = PostMcp("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", IssueJwt(), "application/json", query);
            if (!string.IsNullOrEmpty(headerName)) mixedWrite.Headers.Add(headerName, headerVal);
            using JsonDocument d2 = await SendJsonAsync(client, mixedWrite, HttpStatusCode.Forbidden);
            Assert.Equal("write_credential_rejected", d2.RootElement.GetProperty("type").GetString());
        }

        // Missing claims or undeclared project or invalid tenant_set -> 403; overlong ?tenant= -> 400
        foreach (string? jwt in new[]
        {
            IssueJwt(projectId: null, tenantId: "t1"),
            IssueJwt(projectId: "unknown_proj", tenantId: "t1"),
            IssueJwt(projectId: "alpha", tenantId: null, tenantSet: null),
            IssueJwt(projectId: "alpha", tenantId: "t1", tenantSet: "cohort:a"),
        })
        {
            using HttpResponseMessage r = await client.SendAsync(PostMcp("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", jwt));
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        using (HttpResponseMessage badTenant = await client.SendAsync(
            PostMcp("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", IssueJwt(tenantId: null, tenantSet: "cohort:a"), query: "?tenant=" + new string('x', 257))))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badTenant.StatusCode);
        }

        // Content-Type checks -> 415
        foreach (string? badCt in new string?[] { null, "text/plain", "application/x-www-form-urlencoded" })
        {
            using JsonDocument errDoc = await SendJsonAsync(
                client, PostMcp("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", IssueJwt(), badCt), HttpStatusCode.UnsupportedMediaType);
            Assert.Equal("unsupported_media_type", errDoc.RootElement.GetProperty("type").GetString());
        }

        // Content-Type with charset parameter succeeds
        using (JsonDocument okCharset = await SendJsonAsync(
            client, PostMcp("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", IssueJwt(), "application/json")))
        {
            Assert.True(okCharset.RootElement.TryGetProperty("result", out _));
        }

        // Exact 4_096-byte boundary succeeds via both Content-Length and chunked stream!
        string exactPrefix = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"pad\":\"";
        string exactSuffix = "\"}";
        string exact4096 = exactPrefix + new string('b', 4_096 - exactPrefix.Length - exactSuffix.Length) + exactSuffix;
        Assert.Equal(4_096, Encoding.UTF8.GetByteCount(exact4096));
        using (JsonDocument okExact = await SendJsonAsync(client, PostMcp(exact4096, IssueJwt(), "application/json; charset=utf-8")))
        {
            Assert.True(okExact.RootElement.TryGetProperty("result", out _));
        }
        HttpRequestMessage exactChunked = new(HttpMethod.Post, "/api/v1/mcp");
        exactChunked.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt());
        exactChunked.Headers.TransferEncodingChunked = true;
        StreamContent exactStream = new(new NonSeekableMemoryStream(Encoding.UTF8.GetBytes(exact4096)));
        exactStream.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        exactChunked.Content = exactStream;
        using (JsonDocument okExactChunk = await SendJsonAsync(client, exactChunked))
        {
            Assert.True(okExactChunk.RootElement.TryGetProperty("result", out _));
        }

        // Size limit via known Content-Length -> 413
        string oversized = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"pad\":\"" + new string('a', 5_000) + "\"}";
        using (JsonDocument largeDoc = await SendJsonAsync(client, PostMcp(oversized, IssueJwt()), HttpStatusCode.RequestEntityTooLarge))
        {
            Assert.Equal("payload_too_large", largeDoc.RootElement.GetProperty("type").GetString());
        }

        // Size limit via chunked non-seekable stream (null Content-Length) -> 413
        HttpRequestMessage chunkedReq = new(HttpMethod.Post, "/api/v1/mcp");
        chunkedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt());
        chunkedReq.Headers.TransferEncodingChunked = true;
        StreamContent streamContent = new(new NonSeekableMemoryStream(Encoding.UTF8.GetBytes(oversized)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        chunkedReq.Content = streamContent;
        using (JsonDocument chunkLarge = await SendJsonAsync(client, chunkedReq, HttpStatusCode.RequestEntityTooLarge))
        {
            Assert.Equal("payload_too_large", chunkLarge.RootElement.GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task HandlesJsonRpcEnvelopeProtocolAndNotificationMatrix()
    {
        await using ProjectContextHttpTests.Factory factory = new(customize: o => o.EnableMcpServer = true);
        using HttpClient client = factory.CreateClient();
        string jwt = IssueJwt();

        // Parse error -> -32700 with id = null
        using (JsonDocument parseErr = await SendJsonAsync(client, PostMcp("{not json", jwt)))
        {
            Assert.Equal(JsonValueKind.Null, parseErr.RootElement.GetProperty("id").ValueKind);
            Assert.Equal(-32700, parseErr.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Batch arrays rejected (-32600), scalar root rejected (-32600)
        foreach (string badRoot in new[] { """[{"jsonrpc":"2.0","id":1,"method":"ping"}]""", "\"string\"", "42", "null" })
        {
            using JsonDocument d = await SendJsonAsync(client, PostMcp(badRoot, jwt));
            Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("id").ValueKind);
            Assert.Equal(-32600, d.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Invalid id types (fractional, bool, array, object) -> -32600 with id = null
        foreach (string badId in new[] { "1.5", "true", "[1]", "{\"a\":1}" })
        {
            using JsonDocument d = await SendJsonAsync(client, PostMcp($$$"""{"jsonrpc":"2.0","id":{{{badId}}},"method":"ping"}""", jwt));
            Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("id").ValueKind);
            Assert.Equal(-32600, d.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Wrong/missing jsonrpc or missing/blank method preserves string id
        foreach (string badEnv in new[]
        {
            """{"id":"req-1","method":"ping"}""",
            """{"jsonrpc":"1.0","id":"req-1","method":"ping"}""",
            """{"jsonrpc":"2.0","id":"req-1"}""",
            """{"jsonrpc":"2.0","id":"req-1","method":""}""",
            """{"jsonrpc":"2.0","id":"req-1","method":123}""",
        })
        {
            using JsonDocument d = await SendJsonAsync(client, PostMcp(badEnv, jwt));
            Assert.Equal("req-1", d.RootElement.GetProperty("id").GetString());
            Assert.Equal(-32600, d.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Notification without id -> 202 Accepted; notification with id -> -32601; ping without id -> 200 RPC result
        using (HttpResponseMessage notifResp = await client.SendAsync(PostMcp("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", jwt)))
        {
            Assert.Equal(HttpStatusCode.Accepted, notifResp.StatusCode);
            Assert.Empty(await notifResp.Content.ReadAsStringAsync());
        }
        using (JsonDocument notifWithId = await SendJsonAsync(client, PostMcp("""{"jsonrpc":"2.0","id":99,"method":"notifications/initialized"}""", jwt)))
        {
            Assert.Equal(-32601, notifWithId.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
        using (JsonDocument pingNoId = await SendJsonAsync(client, PostMcp("""{"jsonrpc":"2.0","method":"ping"}""", jwt)))
        {
            Assert.True(pingNoId.RootElement.TryGetProperty("result", out _));
        }

        // initialize negotiation (null params, non-string protocolVersion, 2024-11-05, 2025-03-26)
        using (JsonDocument init2024 = await SendJsonAsync(client, PostMcp("""{"jsonrpc":"2.0","id":7,"method":"initialize","params":null}""", jwt)))
        {
            Assert.Equal(7, init2024.RootElement.GetProperty("id").GetInt32());
            Assert.Equal("2024-11-05", init2024.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
            Assert.Equal("nealytics-mcp", init2024.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        }
        using (JsonDocument initNumProto = await SendJsonAsync(client, PostMcp("""{"jsonrpc":"2.0","id":7,"method":"initialize","params":{"protocolVersion":123}}""", jwt)))
        {
            Assert.Equal("2024-11-05", initNumProto.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        }
        using (JsonDocument init2025 = await SendJsonAsync(client, PostMcp("""{"jsonrpc":"2.0","id":"v","method":"initialize","params":{"protocolVersion":"2025-03-26"}}""", jwt)))
        {
            Assert.Equal("2025-03-26", init2025.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        }
        using (JsonDocument initBadParams = await SendJsonAsync(client, PostMcp("""{"jsonrpc":"2.0","id":8,"method":"initialize","params":[]}""", jwt)))
        {
            Assert.Equal(-32602, initBadParams.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Unknown method -> -32601
        using (JsonDocument unknownMethod = await SendJsonAsync(client, PostMcp("""{"jsonrpc":"2.0","id":9,"method":"resources/list"}""", jwt)))
        {
            Assert.Equal(-32601, unknownMethod.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // tools/call param validation -> -32602
        foreach (string badCall in new[]
        {
            """{"jsonrpc":"2.0","id":10,"method":"tools/call"}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":[]}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":""}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"ping","arguments":"bad"}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"run_custom_sql","arguments":{}}}""",
        })
        {
            using JsonDocument d = await SendJsonAsync(client, PostMcp(badCall, jwt));
            Assert.Equal(-32602, d.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    [Fact]
    public async Task FiltersToolsByScopeAndRoleRejectsUnauthorizedCallsAndEnforcesTenantAndConcurrencyGates()
    {
        await using ProjectContextHttpTests.Factory factory = new(customize: o =>
        {
            o.EnableMcpServer = true;
            o.MaxConcurrentQueriesPerTenant = 1;
            o.MaxConcurrentQueriesPerProject = 4;
        });
        using HttpClient client = factory.CreateClient();

        // 1. tools/list subset matrix
        (string? scope, string? role, string[] expectedTools)[] matrix =
        [
            ("schema metrics", null, ["describe_schema", "query_named_metric"]),
            ("reports", null, ["query_saved_report"]),
            ("breakdown timeseries funnel", null, ["query_breakdown", "query_timeseries", "query_funnel"]),
            ("plans metrics", null, ["query_named_metric"]),
            ("plans", "admin", []),
            ("plans metrics", "admin", ["query_named_metric", "explain_plan"]),
            ("*", null, ["describe_schema", "query_saved_report", "query_named_metric", "query_breakdown", "query_timeseries", "query_funnel"]),
            ("*", "admin", ["describe_schema", "query_saved_report", "query_named_metric", "query_breakdown", "query_timeseries", "query_funnel", "explain_plan"]),
        ];

        foreach ((string? scope, string? role, string[] expected) in matrix)
        {
            using JsonDocument doc = await SendJsonAsync(
                client, PostMcp("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", IssueJwt(scope: scope, role: role)));
            string[] actual = doc.RootElement.GetProperty("result").GetProperty("tools")
                .EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToArray();
            Assert.Equal(expected, actual);
        }

        // Project isolation inside tools/list schemas (alpha sees alpha metrics/reports; beta sees none of alpha's!)
        using (JsonDocument alphaTools = await SendJsonAsync(client, PostMcp("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", IssueJwt(projectId: "alpha"))))
        {
            string alphaJson = alphaTools.RootElement.GetRawText();
            Assert.Contains("overview", alphaJson, StringComparison.Ordinal);
            Assert.DoesNotContain("category", alphaJson, StringComparison.Ordinal);
        }
        using (JsonDocument betaTools = await SendJsonAsync(client, PostMcp("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", IssueJwt(projectId: "beta"))))
        {
            string betaJson = betaTools.RootElement.GetRawText();
            Assert.DoesNotContain("overview", betaJson, StringComparison.Ordinal);
            Assert.Contains("category", betaJson, StringComparison.Ordinal);
        }

        // 2. Unauthorized tools/call -> -32003
        using (JsonDocument noSchema = await SendJsonAsync(
            client, PostMcp("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"describe_schema"}}""", IssueJwt(scope: "metrics"))))
        {
            Assert.Equal(-32003, noSchema.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
        using (JsonDocument noAdminExplain = await SendJsonAsync(
            client, PostMcp("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"metric","name":"activity"}}}""", IssueJwt(scope: "plans metrics", role: null))))
        {
            Assert.Equal(-32003, noAdminExplain.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
        using (JsonDocument explainReportDenied = await SendJsonAsync(
            client, PostMcp("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"report","name":"overview"}}}""", IssueJwt(scope: "plans metrics", role: "admin"))))
        {
            Assert.Equal(-32003, explainReportDenied.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // 3. Single-tenant token cannot spoof arguments.tenant
        using (JsonDocument tenantSpoof = await SendJsonAsync(
            client, PostMcp("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"describe_schema","arguments":{"tenant":"other-tenant"}}}""", IssueJwt(tenantId: "t1"))))
        {
            Assert.True(tenantSpoof.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("single-tenant", tenantSpoof.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        }

        // Non-string arguments.tenant -> isError
        using (JsonDocument tenantBadType = await SendJsonAsync(
            client, PostMcp("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"describe_schema","arguments":{"tenant":123}}}""", IssueJwt(tenantId: "t1"))))
        {
            Assert.True(tenantBadType.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        }

        // 4. TenantQueryGate saturation -> HTTP 429 + Retry-After: 1
        TenantQueryGate gate = factory.Services.GetRequiredService<TenantQueryGate>();
        Assert.True(gate.TryEnter("alpha", "t1", out TenantQueryGate.Lease held));
        using (held)
        {
            using HttpResponseMessage busyResp = await client.SendAsync(
                PostMcp("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"describe_schema"}}""", IssueJwt(projectId: "alpha", tenantId: "t1")));
            Assert.Equal(HttpStatusCode.TooManyRequests, busyResp.StatusCode);
            Assert.Equal("1", busyResp.Headers.RetryAfter?.Delta?.TotalSeconds.ToString());
            using JsonDocument busyJson = JsonDocument.Parse(await busyResp.Content.ReadAsStringAsync());
            Assert.Equal("query_concurrency_exceeded", busyJson.RootElement.GetProperty("type").GetString());
        }

        // 5. Offline describe_schema (graceful DB fallback) and explain_plan (no DB required) + factory validation errors
        using (JsonDocument schemaOffline = await SendJsonAsync(
            client, PostMcp("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"describe_schema","arguments":{"includeLiveCounts":false,"tenant":"t1"}}}""", IssueJwt())))
        {
            Assert.False(schemaOffline.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            string payload = schemaOffline.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            using JsonDocument sdoc = JsonDocument.Parse(payload);
            Assert.Equal("alpha", sdoc.RootElement.GetProperty("projectId").GetString());
            Assert.False(sdoc.RootElement.GetProperty("populationAvailable").GetBoolean());
        }

        using (JsonDocument explainMetric = await SendJsonAsync(
            client, PostMcp("""{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"metric","name":"activity","from":"2090-01-01T00:00:00Z","to":"2090-01-01T03:00:00Z"}}}""", IssueJwt())))
        {
            Assert.False(explainMetric.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("activity", explainMetric.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        }

        using (JsonDocument explainReport = await SendJsonAsync(
            client, PostMcp("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"report","name":"overview","from":"2090-01-01T00:00:00Z","to":"2090-01-01T03:00:00Z","execution":"raw"}}}""", IssueJwt())))
        {
            Assert.False(explainReport.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("overview", explainReport.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        }

        // tenant_set with invalid narrowed tenant -> isError: true
        using (JsonDocument badSetNarrow = await SendJsonAsync(
            client, PostMcp("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"describe_schema\",\"arguments\":{\"tenant\":\"" + new string('z', 257) + "\"}}}", IssueJwt(tenantId: null, tenantSet: "cohort:a"))))
        {
            Assert.True(badSetNarrow.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        }

        // Tool validation & scalar/array parsing branch coverage -> isError: true
        foreach (string errCall in new[]
        {
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"describe_schema","arguments":{"includeLiveCounts":"yes"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"funnel","name":"x"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"metric","name":""}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"metric","name":123}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"metric","name":"activity","segment":99}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"metric","name":"missing_metric"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"report","name":"missing_report"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"report","name":"overview","params":{"bogus":"1"}}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"report","name":"overview","params":{"p":["a","b"],"bogus":"1"}}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"report","name":"overview","params":{"p":[{"x":1}]}}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"explain_plan","arguments":{"kind":"report","name":"overview","params":{"p":{"nested":1}}}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_saved_report","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_saved_report","arguments":{"name":"missing_report"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_saved_report","arguments":{"name":"overview","params":"bad"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_named_metric","arguments":{"name":"missing_metric","filter":"not_array"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_named_metric","arguments":{"name":"missing_metric"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_breakdown","arguments":{"metric":"bad_metric","limit":50,"exact":true,"orderBy":"value_desc"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_breakdown","arguments":{"metric":"bad_metric","limit":"50","exact":false}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_breakdown","arguments":{"metric":"bad_metric","limit":{}}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_timeseries","arguments":{"interval":"invalid","limit":10}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_funnel","arguments":{"steps":[]}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_funnel","arguments":{"steps":["only_one"]}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"query_funnel","arguments":{"steps":[1,2]}}}""",
        })
        {
            using JsonDocument errRes = await SendJsonAsync(client, PostMcp(errCall, IssueJwt()));
            Assert.True(errRes.RootElement.GetProperty("result").GetProperty("isError").GetBoolean(), $"Expected isError=true for {errCall}");
        }
    }

    private sealed class NonSeekableMemoryStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
