using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse;

namespace Nealytics.Engine.Tests.Api;

[Collection("RealKestrelApi")]
public sealed class ApiAdversarialBreakerTests(RealKestrelApiClusterFixture fx)
{
    private static byte[] CreateGzipBomb(int uncompressedBytes)
    {
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            byte[] block = new byte[8192];
            Array.Fill(block, (byte)' ');
            int remaining = uncompressedBytes;
            while (remaining > 0)
            {
                int chunk = Math.Min(remaining, block.Length);
                gzip.Write(block, 0, chunk);
                remaining -= chunk;
            }
        }
        return output.ToArray();
    }

    private static byte[] CreateDeflateBomb(int uncompressedBytes)
    {
        using MemoryStream output = new();
        using (ZLibStream zlib = new(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            byte[] block = new byte[8192];
            Array.Fill(block, (byte)' ');
            int remaining = uncompressedBytes;
            while (remaining > 0)
            {
                int chunk = Math.Min(remaining, block.Length);
                zlib.Write(block, 0, chunk);
                remaining -= chunk;
            }
        }
        return output.ToArray();
    }

    private static byte[] CreateCorruptTrailerGzip(string payload)
    {
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(payload);
            gzip.Write(utf8, 0, utf8.Length);
        }
        byte[] full = output.ToArray();
        // Corrupt both a mid-stream deflate byte and the gzip CRC32 trailer so decompression always fails checksum/framing
        full[full.Length / 2] ^= 0xFF;
        full[^5] ^= 0xFF;
        return full;
    }

    private static ByteArrayContent CompressedContent(byte[] compressedBytes, string mediaType, string encoding)
    {
        ByteArrayContent content = new(compressedBytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        content.Headers.ContentEncoding.Add(encoding);
        return content;
    }

    private async Task<HttpResponseMessage> SendEndpointAsync(
        HttpMethod method,
        string pathAndQuery,
        string authKind,
        HttpContent content)
    {
        using HttpRequestMessage req = new(method, pathAndQuery) { Content = content };
        if (authKind == "server")
        {
            req.Headers.Add("X-Project-Key", RealKestrelApiClusterFixture.AlphaServerKey);
        }
        else if (authKind == "public")
        {
            req.Headers.Add("X-Project-Key", RealKestrelApiClusterFixture.AlphaPublicKey);
        }
        else if (authKind == "jwt")
        {
            string jwt = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, RealKestrelApiClusterFixture.Tenant1);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        }
        return await fx.Http.SendAsync(req);
    }

    public static IEnumerable<object[]> DecompressionBombTargets()
    {
        yield return ["POST", "/api/v1/telemetry/track", "server", "application/json", 128 * 1024, "gzip"];
        yield return ["POST", "/api/v1/telemetry/track", "server", "application/json", 128 * 1024, "deflate"];
        yield return ["POST", $"/api/v1/telemetry/beacon?k={RealKestrelApiClusterFixture.AlphaPublicKey}", "none", "application/json", 128 * 1024, "gzip"];
        yield return ["POST", "/api/v1/telemetry/validate", "server", "application/json", 128 * 1024, "gzip"];
        yield return ["POST", "/api/v1/tenants/attributes", "server", "application/json", 128 * 1024, "gzip"];
        yield return ["PUT", "/api/v1/telemetry/references/accounts", "server", "application/json", 128 * 1024, "gzip"];
        yield return ["POST", "/api/v1/telemetry/import/ndjson", "server", "application/x-ndjson", 128 * 1024, "gzip"];
        yield return ["POST", "/api/v1/telemetry/import/ndjson?referenceTable=accounts&tenantId=tenant-1", "server", "application/x-ndjson", 128 * 1024, "gzip"];
        yield return ["POST", "/api/v1/telemetry/import/csv", "server", "text/csv", 128 * 1024, "gzip"];
        yield return ["POST", "/api/v1/telemetry/import/csv?referenceTable=accounts&tenantId=tenant-1", "server", "text/csv", 128 * 1024, "gzip"];
        yield return ["POST", "/api/v1/telemetry/exports/fs_alpha", "server", "application/json", 32 * 1024, "gzip"];
        yield return ["POST", $"/api/v1/telemetry/exports/{Guid.NewGuid():D}/reconcile", "server", "application/json", 16 * 1024, "gzip"];
        yield return ["POST", "/api/v1/mcp", "jwt", "application/json", 24 * 1024, "gzip"];
    }

    [Theory]
    [MemberData(nameof(DecompressionBombTargets))]
    public async Task Decompression_Bomb_Is_Rejected_With_413_Never_Oom_Or_500(
        string methodName,
        string pathAndQuery,
        string authKind,
        string mediaType,
        int uncompressedBytes,
        string encoding)
    {
        byte[] bomb = encoding == "gzip"
            ? CreateGzipBomb(uncompressedBytes)
            : CreateDeflateBomb(uncompressedBytes);

        // Compressed payload is tiny (< 1 KiB), bypassing raw Content-Length wire limits.
        bomb.Length.Should().BeLessThan(2048);

        using ByteArrayContent content = CompressedContent(bomb, mediaType, encoding);
        using HttpResponseMessage res = await SendEndpointAsync(new HttpMethod(methodName), pathAndQuery, authKind, content);

        res.StatusCode.Should().Be(
            HttpStatusCode.RequestEntityTooLarge,
            $"decompression bomb ({bomb.Length}B -> {uncompressedBytes}B {encoding}) on {methodName} {pathAndQuery} must return 413, not {(int)res.StatusCode}");
    }

    public static IEnumerable<object[]> CorruptCompressionTargets()
    {
        string[] encodings = ["gzip", "deflate"];
        (string Method, string Path, string Auth, string Media)[] endpoints =
        [
            ("POST", "/api/v1/telemetry/track", "server", "application/json"),
            ("POST", $"/api/v1/telemetry/beacon?k={RealKestrelApiClusterFixture.AlphaPublicKey}", "none", "application/json"),
            ("POST", "/api/v1/telemetry/validate", "server", "application/json"),
            ("POST", "/api/v1/tenants/attributes", "server", "application/json"),
            ("PUT", "/api/v1/telemetry/references/accounts", "server", "application/json"),
            ("POST", "/api/v1/telemetry/import/ndjson", "server", "application/x-ndjson"),
            ("POST", "/api/v1/telemetry/import/ndjson?referenceTable=accounts&tenantId=tenant-1", "server", "application/x-ndjson"),
            ("POST", "/api/v1/telemetry/import/csv", "server", "text/csv"),
            ("POST", "/api/v1/telemetry/import/csv?referenceTable=accounts&tenantId=tenant-1", "server", "text/csv"),
            ("POST", "/api/v1/telemetry/import/parquet", "server", "application/vnd.apache.parquet"),
            ("POST", "/api/v1/telemetry/exports/fs_alpha", "server", "application/json"),
            ("POST", "/api/v1/telemetry/import/s3/s3_alpha/inspect", "server", "application/json"),
            ("POST", "/api/v1/mcp", "jwt", "application/json"),
        ];

        foreach ((string m, string p, string a, string media) in endpoints)
        {
            foreach (string enc in encodings)
            {
                yield return [m, p, a, media, enc, "garbage"];
            }
            yield return [m, p, a, media, "gzip", "truncated"];
        }
    }

    [Theory]
    [MemberData(nameof(CorruptCompressionTargets))]
    public async Task Corrupt_Or_Truncated_Compressed_Body_Returns_400_Never_500_Or_413(
        string methodName,
        string pathAndQuery,
        string authKind,
        string mediaType,
        string encoding,
        string corruptionKind)
    {
        byte[] bytes = corruptionKind == "truncated"
            ? CreateCorruptTrailerGzip("{\"projectId\":\"api_alpha\",\"tenantId\":\"tenant-1\",\"sessionId\":\"s1\",\"eventType\":\"page_view\"}")
            : Encoding.ASCII.GetBytes("definitely-not-valid-compressed-stream-0xdeadbeef");

        using ByteArrayContent content = CompressedContent(bytes, mediaType, encoding);
        using HttpResponseMessage res = await SendEndpointAsync(new HttpMethod(methodName), pathAndQuery, authKind, content);

        res.StatusCode.Should().Be(
            HttpStatusCode.BadRequest,
            $"corrupt {encoding} ({corruptionKind}) on {methodName} {pathAndQuery} must return 400 Bad Request, not {(int)res.StatusCode}");
    }

    [Theory]
    [InlineData("/api/v1/telemetry/track", "X-Project-Key: " + RealKestrelApiClusterFixture.AlphaServerKey)]
    [InlineData("/api/v1/telemetry/beacon?k=" + RealKestrelApiClusterFixture.AlphaPublicKey, "")]
    public async Task Raw_Tcp_Malformed_Chunked_Framing_Returns_400_Not_413_Or_500(string path, string extraHeader)
    {
        Uri uri = new(fx.BaseUrl);
        using TcpClient tcp = new();
        await tcp.ConnectAsync(uri.Host, uri.Port);
        await using NetworkStream stream = tcp.GetStream();

        string headerBlock =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: {uri.Host}:{uri.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            (string.IsNullOrEmpty(extraHeader) ? string.Empty : extraHeader + "\r\n") +
            "Connection: close\r\n\r\n" +
            "ZZZ_NOT_HEX\r\n{\"projectId\":\"api_alpha\"}\r\n0\r\n\r\n";

        byte[] raw = Encoding.ASCII.GetBytes(headerBlock);
        await stream.WriteAsync(raw);
        await stream.FlushAsync();

        using StreamReader reader = new(stream, Encoding.ASCII);
        string? statusLine = await reader.ReadLineAsync();
        statusLine.Should().NotBeNull();
        statusLine.Should().Contain(" 400 ", $"malformed chunked framing on {path} must return 400, got '{statusLine}'");

        using HttpResponseMessage health = await fx.Http.GetAsync("/health");
        health.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/api/v1/telemetry/track", "X-Project-Key: " + RealKestrelApiClusterFixture.AlphaServerKey)]
    [InlineData("/api/v1/telemetry/beacon?k=" + RealKestrelApiClusterFixture.AlphaPublicKey, "")]
    public async Task Raw_Tcp_Truncated_ContentLength_Returns_400_Not_413_Or_500(string path, string extraHeader)
    {
        Uri uri = new(fx.BaseUrl);
        using TcpClient tcp = new();
        await tcp.ConnectAsync(uri.Host, uri.Port);
        await using NetworkStream stream = tcp.GetStream();

        string partial = "{\"projectId\":\"api_alpha\"";
        string headerBlock =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: {uri.Host}:{uri.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            "Content-Length: 500\r\n" +
            (string.IsNullOrEmpty(extraHeader) ? string.Empty : extraHeader + "\r\n") +
            "Connection: close\r\n\r\n" +
            partial;

        await stream.WriteAsync(Encoding.ASCII.GetBytes(headerBlock));
        await stream.FlushAsync();
        tcp.Client.Shutdown(SocketShutdown.Send);

        using StreamReader reader = new(stream, Encoding.ASCII);
        string? statusLine = null;
        try
        {
            statusLine = await reader.ReadLineAsync();
        }
        catch (IOException)
        {
        }
        if (statusLine is not null)
        {
            statusLine.Should().Contain(" 400 ", $"truncated body on {path} must return 400, got '{statusLine}'");
        }

        using HttpResponseMessage health = await fx.Http.GetAsync("/health");
        health.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Raw_Invalid_Utf8_Bytes_Are_Rejected_Cleanly_Without_500()
    {
        byte[] invalidUtf8 = [0x7B, 0x22, 0x70, 0x72, 0x6F, 0x6A, 0x65, 0x63, 0x74, 0x49, 0x64, 0x22, 0x3A, 0x22, 0xFF, 0xFE, 0xC0, 0xAF, 0x22, 0x7D];

        using ByteArrayContent trackBody = new(invalidUtf8);
        trackBody.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        using HttpResponseMessage trackRes = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/track", RealKestrelApiClusterFixture.AlphaServerKey, trackBody);
        trackRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using ByteArrayContent valBody = new(invalidUtf8);
        valBody.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        using HttpResponseMessage valRes = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/validate", RealKestrelApiClusterFixture.AlphaServerKey, valBody);
        valRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        byte[] invalidUtf8Mcp = [0x7B, 0xFF, 0xFE, 0x7D];
        using ByteArrayContent mcpBody = new(invalidUtf8Mcp);
        mcpBody.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        string jwt = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, RealKestrelApiClusterFixture.Tenant1);
        using HttpResponseMessage mcpRes = await fx.SendWithJwtAsync(HttpMethod.Post, "/api/v1/mcp", jwt, mcpBody);
        ((int)mcpRes.StatusCode).Should().BeLessThan(500);
        string mcpText = await mcpRes.Content.ReadAsStringAsync();
        mcpText.Should().Contain("-32700");
    }

    [Fact]
    public async Task Deeply_Nested_Json_Bomb_Is_Rejected_Without_StackOverflow_Or_500()
    {
        string nested = new string('[', 128) + "1" + new string(']', 128);

        using HttpResponseMessage trackRes = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/track", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(nested, Encoding.UTF8, "application/json"));
        trackRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using HttpResponseMessage valRes = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/validate", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(nested, Encoding.UTF8, "application/json"));
        valRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        string jwt = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, RealKestrelApiClusterFixture.Tenant1);
        using HttpResponseMessage mcpRes = await fx.SendWithJwtAsync(
            HttpMethod.Post, "/api/v1/mcp", jwt,
            new StringContent(nested, Encoding.UTF8, "application/json"));
        ((int)mcpRes.StatusCode).Should().BeLessThan(500);
        (await mcpRes.Content.ReadAsStringAsync()).Should().Contain("-32700");
    }

    [Theory]
    [InlineData("{\"projectId\":\"api_alpha\",\"tenantId\":\"tenant-1\",\"sessionId\":\"s-trail-1\",\"eventType\":\"page_view\"} TRAILING_GARBAGE")]
    [InlineData("{\"projectId\":\"api_alpha\",\"tenantId\":\"tenant-1\",\"sessionId\":\"s-trail-2\",\"eventType\":\"page_view\"}{\"projectId\":\"api_alpha\",\"tenantId\":\"tenant-2\",\"sessionId\":\"s-trail-2\",\"eventType\":\"page_view\"}")]
    public async Task Track_Rejects_Trailing_Garbage_And_Smuggled_Second_Json_Object(string rawBody)
    {
        using HttpResponseMessage res = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/track", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(rawBody, Encoding.UTF8, "application/json"));

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Duplicate_Json_Key_Smuggling_Is_Rejected_Across_Track_Beacon_Validate_Ndjson_And_Mcp()
    {
        string smuggledTenant = $"smuggled-{Guid.NewGuid():N}";
        string nowIso = DateTime.UtcNow.ToString("O");
        string eventId = Guid.NewGuid().ToString("D");

        string dupTenantPayload =
            $"{{\"eventId\":\"{eventId}\",\"timestamp\":\"{nowIso}\",\"projectId\":\"api_alpha\"," +
            $"\"tenantId\":\"tenant-1\",\"tenantId\":\"{smuggledTenant}\",\"sessionId\":\"dup-s1\",\"eventType\":\"page_view\"}}";

        string dupMeasurePayload =
            $"{{\"projectId\":\"api_alpha\",\"tenantId\":\"tenant-1\",\"sessionId\":\"dup-s2\",\"eventType\":\"purchase\"," +
            "\"measures\":{\"revenue\":\"10\",\"revenue\":\"999999\"}}";

        // 1. /track duplicate tenantId & duplicate measure
        using (HttpResponseMessage r1 = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/track", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(dupTenantPayload, Encoding.UTF8, "application/json")))
        {
            r1.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (HttpResponseMessage r2 = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/track", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(dupMeasurePayload, Encoding.UTF8, "application/json")))
        {
            r2.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // 2. /beacon duplicate tenantId
        using (HttpResponseMessage r3 = await fx.Http.PostAsync(
            $"/api/v1/telemetry/beacon?k={RealKestrelApiClusterFixture.AlphaPublicKey}",
            new StringContent($"[{dupTenantPayload}]", Encoding.UTF8, "application/json")))
        {
            r3.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // 3. /validate duplicate tenantId
        using (HttpResponseMessage r4 = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/validate", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(dupTenantPayload, Encoding.UTF8, "application/json")))
        {
            r4.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // 4. /import/ndjson duplicate tenantId
        using (HttpResponseMessage r5 = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/import/ndjson", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(dupTenantPayload + "\n", Encoding.UTF8, "application/x-ndjson")))
        {
            r5.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // 5. /import/ndjson?referenceTable=accounts duplicate key
        string dupRefLine = "{\"tenantId\":\"tenant-1\",\"key\":\"u1\",\"key\":\"u2\",\"segment\":\"vip\"}\n";
        using (HttpResponseMessage r6 = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/import/ndjson?referenceTable=accounts&tenantId=tenant-1",
            RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(dupRefLine, Encoding.UTF8, "application/x-ndjson")))
        {
            r6.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // 6. /mcp duplicate method / params smuggling
        string jwt = fx.IssueJwt(RealKestrelApiClusterFixture.ProjectAlpha, RealKestrelApiClusterFixture.Tenant1);
        string dupMcp = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"method\":\"tools/list\"}";
        using (HttpResponseMessage r7 = await fx.SendWithJwtAsync(
            HttpMethod.Post, "/api/v1/mcp", jwt,
            new StringContent(dupMcp, Encoding.UTF8, "application/json")))
        {
            string body = await r7.Content.ReadAsStringAsync();
            body.Should().Contain("-32700");
        }

        // Confirm zero rows leaked into ClickHouse for smuggledTenant
        await using ClickHouseConnection conn = new(fx.ClickHouseConnectionString);
        await conn.OpenAsync();
        await using ClickHouseCommand cmd = conn.CreateCommand(
            $"SELECT count() FROM nealytics_core.global_events WHERE tenant_id = '{smuggledTenant}'");
        ulong count = Convert.ToUInt64(await cmd.ExecuteScalarAsync());
        count.Should().Be(0UL);
    }

    [Theory]
    [InlineData("internal_cost", "NaN")]
    [InlineData("internal_cost", "Infinity")]
    [InlineData("internal_cost", "-Infinity")]
    [InlineData("internal_cost", "1e309")]
    [InlineData("revenue", "NaN")]
    [InlineData("revenue", "Infinity")]
    [InlineData("revenue", "-Infinity")]
    public async Task Validate_Rejects_NonFinite_Float_Measures(string measureName, string rawValue)
    {
        string body = JsonSerializer.Serialize(new
        {
            projectId = RealKestrelApiClusterFixture.ProjectAlpha,
            tenantId = RealKestrelApiClusterFixture.Tenant1,
            sessionId = "s-nan-val",
            eventType = "purchase",
            measures = new Dictionary<string, string> { [measureName] = rawValue },
        });

        using HttpResponseMessage res = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/validate", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(body, Encoding.UTF8, "application/json"));

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("accepted").GetBoolean().Should().BeFalse(
            $"{measureName}={rawValue} must be rejected so ClickHouse Float64 aggregates are never poisoned");
        doc.RootElement.GetProperty("rejectedValues").EnumerateArray()
            .Select(e => e.GetString())
            .Should().Contain(v => v != null && v.Contains(measureName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Track_NonFinite_Float_Measures_Never_Poison_ClickHouse_Aggregates()
    {
        string tenant = $"nan-guard-{Guid.NewGuid():N}";
        string[] poisonedValues = ["NaN", "Infinity", "-Infinity"];

        foreach (string bad in poisonedValues)
        {
            string body = JsonSerializer.Serialize(new
            {
                projectId = RealKestrelApiClusterFixture.ProjectAlpha,
                tenantId = tenant,
                sessionId = $"s-{bad}",
                eventType = "purchase",
                measures = new Dictionary<string, string> { ["internal_cost"] = bad },
            });
            using HttpResponseMessage r = await fx.SendWithProjectKeyAsync(
                HttpMethod.Post, "/api/v1/telemetry/track", RealKestrelApiClusterFixture.AlphaServerKey,
                new StringContent(body, Encoding.UTF8, "application/json"));
            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        string goodBody = JsonSerializer.Serialize(new
        {
            projectId = RealKestrelApiClusterFixture.ProjectAlpha,
            tenantId = tenant,
            sessionId = "s-good",
            eventType = "purchase",
            measures = new Dictionary<string, string> { ["internal_cost"] = "42.5" },
        });
        using (HttpResponseMessage rGood = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/track", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(goodBody, Encoding.UTF8, "application/json")))
        {
            rGood.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        await using ClickHouseConnection conn = new(fx.ClickHouseConnectionString);
        await conn.OpenAsync();
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        ulong totalRows = 0;
        while (DateTime.UtcNow < deadline)
        {
            await using ClickHouseCommand cnt = conn.CreateCommand(
                $"SELECT count() FROM nealytics_core.global_events WHERE project_id = 'api_alpha' AND tenant_id = '{tenant}'");
            totalRows = Convert.ToUInt64(await cnt.ExecuteScalarAsync());
            if (totalRows == 4UL)
            {
                break;
            }
            await Task.Delay(200);
        }
        totalRows.Should().Be(4UL);

        await using ClickHouseCommand nonNullCmd = conn.CreateCommand(
            $"SELECT count(internal_cost), sum(internal_cost) FROM nealytics_core.global_events WHERE project_id = 'api_alpha' AND tenant_id = '{tenant}'");
        await using ClickHouseDataReader reader = await nonNullCmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        ulong nonNullCount = Convert.ToUInt64(reader.GetValue(0));
        double sumCost = Convert.ToDouble(reader.GetValue(1));

        nonNullCount.Should().Be(1UL, "NaN, Infinity, and -Infinity must be rejected and written as NULL");
        double.IsFinite(sumCost).Should().BeTrue("ClickHouse sum(internal_cost) must remain finite");
        sumCost.Should().BeApproximately(42.5, 0.0001);
    }

    [Theory]
    [InlineData("projectId", "api_alpha\u0000")]
    [InlineData("tenantId", "tenant-1\u0000evil")]
    [InlineData("tenantId", "tenant-1\u001binjected")]
    [InlineData("sessionId", "sess\u0000id")]
    [InlineData("eventType", "page_view\u0000")]
    [InlineData("eventType", "page_view\u0007forged")]
    [InlineData("userId", "user\u00001")]
    [InlineData("objectId", "obj\u001f1")]
    public async Task Control_Characters_And_Null_Bytes_In_Identifiers_Are_Rejected(string field, string badValue)
    {
        Dictionary<string, object?> payload = new()
        {
            ["projectId"] = RealKestrelApiClusterFixture.ProjectAlpha,
            ["tenantId"] = RealKestrelApiClusterFixture.Tenant1,
            ["sessionId"] = "s-ctrl",
            ["eventType"] = "page_view",
            ["userId"] = "u-ctrl",
            ["objectId"] = "o-ctrl",
        };
        payload[field] = badValue;
        string json = JsonSerializer.Serialize(payload);

        using HttpResponseMessage trackRes = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/track", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(json, Encoding.UTF8, "application/json"));
        trackRes.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{field} containing control char must be rejected on /track");

        using HttpResponseMessage valRes = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post, "/api/v1/telemetry/validate", RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(json, Encoding.UTF8, "application/json"));
        valRes.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument doc = JsonDocument.Parse(await valRes.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("accepted").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Concurrent_Quarantine_Replay_Storm_Enforces_Single_Delivery_Without_Double_Replay_Race()
    {
        Guid eventId = Guid.NewGuid();
        string tenant = $"qrace-{Guid.NewGuid():N}";
        // Timestamp 24h + 2s in the future triggers timestamp_too_far_ahead now, then becomes valid 3 seconds later!
        DateTime futureTs = DateTime.UtcNow.AddHours(24).AddSeconds(2);
        string ndjsonLine = JsonSerializer.Serialize(new
        {
            eventId = eventId.ToString("D"),
            timestamp = futureTs.ToString("O"),
            projectId = RealKestrelApiClusterFixture.ProjectAlpha,
            tenantId = tenant,
            sessionId = "qrace-sess",
            eventType = "page_view",
        }) + "\n";

        using (HttpResponseMessage imp = await fx.SendWithProjectKeyAsync(
            HttpMethod.Post,
            "/api/v1/telemetry/import/ndjson?onError=quarantine",
            RealKestrelApiClusterFixture.AlphaServerKey,
            new StringContent(ndjsonLine, Encoding.UTF8, "application/x-ndjson")))
        {
            imp.StatusCode.Should().Be(HttpStatusCode.Accepted);
            using JsonDocument doc = JsonDocument.Parse(await imp.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("quarantinedRecords").GetInt32().Should().Be(1);
        }

        // Locate the quarantined record ID for our eventId
        Guid quarantineId = Guid.Empty;
        using (HttpResponseMessage listRes = await fx.SendWithProjectKeyAsync(
            HttpMethod.Get,
            "/api/v1/telemetry/quarantine?limit=100&sourceKind=ndjson",
            RealKestrelApiClusterFixture.AlphaServerKey))
        {
            listRes.StatusCode.Should().Be(HttpStatusCode.OK);
            using JsonDocument listDoc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync());
            foreach (JsonElement item in listDoc.RootElement.GetProperty("items").EnumerateArray())
            {
                Guid candidate = item.GetProperty("quarantineId").GetGuid();
                using HttpResponseMessage detailRes = await fx.SendWithProjectKeyAsync(
                    HttpMethod.Get,
                    $"/api/v1/telemetry/quarantine/{candidate:D}",
                    RealKestrelApiClusterFixture.AlphaServerKey);
                string detailText = await detailRes.Content.ReadAsStringAsync();
                if (detailText.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(ndjsonLine.TrimEnd('\n'))), StringComparison.Ordinal))
                {
                    quarantineId = candidate;
                    break;
                }
            }
        }
        quarantineId.Should().NotBe(Guid.Empty);

        // Wait until timestamp is inside the 24h clock-skew window so replay is valid
        TimeSpan wait = futureTs.AddHours(-24) - DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait);
        }

        // Fire 24 simultaneous POST /replay requests through a release barrier
        const int concurrency = 24;
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<HttpStatusCode>[] tasks = Enumerable.Range(0, concurrency).Select(async _ =>
        {
            await gate.Task;
            using HttpResponseMessage r = await fx.SendWithProjectKeyAsync(
                HttpMethod.Post,
                $"/api/v1/telemetry/quarantine/{quarantineId:D}/replay",
                RealKestrelApiClusterFixture.AlphaServerKey);
            return r.StatusCode;
        }).ToArray();

        gate.SetResult();
        HttpStatusCode[] statuses = await Task.WhenAll(tasks);

        statuses.Should().NotContain(s => (int)s >= 500);
        int acceptedCount = statuses.Count(s => s == HttpStatusCode.Accepted);
        acceptedCount.Should().Be(1, "exactly ONE concurrent replay may succeed; others must get 409 quarantine_busy or 404");
        statuses.Where(s => s != HttpStatusCode.Accepted)
            .Should().OnlyContain(s =>
                s == HttpStatusCode.Conflict
                || s == HttpStatusCode.NotFound
                || s == HttpStatusCode.TooManyRequests);

        // Wait for ClickHouse flush and verify EXACTLY 1 raw row (no double WAL append!)
        await using ClickHouseConnection conn = new(fx.ClickHouseConnectionString);
        await conn.OpenAsync();
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        ulong rows = 0;
        while (DateTime.UtcNow < deadline)
        {
            await using ClickHouseCommand cmd = conn.CreateCommand(
                $"SELECT count() FROM nealytics_core.global_events WHERE event_id = '{eventId:D}'");
            rows = Convert.ToUInt64(await cmd.ExecuteScalarAsync());
            if (rows >= 1UL)
            {
                break;
            }
            await Task.Delay(200);
        }
        // Give any accidental second WAL append time to flush too
        await Task.Delay(1500);
        await using (ClickHouseCommand finalCmd = conn.CreateCommand(
            $"SELECT count() FROM nealytics_core.global_events WHERE event_id = '{eventId:D}'"))
        {
            rows = Convert.ToUInt64(await finalCmd.ExecuteScalarAsync());
        }
        rows.Should().Be(1UL, "concurrent replay storm must commit exactly 1 row to WAL/ClickHouse");
    }

    [Fact]
    public async Task Concurrent_Outbound_Export_Storm_Enforces_Idempotency_And_Conflict_Without_500()
    {
        Guid exportId = Guid.NewGuid();
        string bodyA = JsonSerializer.Serialize(new
        {
            exportId,
            tenantId = RealKestrelApiClusterFixture.Tenant1,
            from = fx.WindowStartUtc,
            to = fx.WindowEndUtc,
            eventType = "purchase",
        });
        string bodyConflict = JsonSerializer.Serialize(new
        {
            exportId,
            tenantId = RealKestrelApiClusterFixture.Tenant2,
            from = fx.WindowStartUtc,
            to = fx.WindowEndUtc,
            eventType = "purchase",
        });

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<HttpStatusCode>[] tasks = Enumerable.Range(0, 16).Select(async i =>
        {
            await gate.Task;
            string payload = i % 2 == 0 ? bodyA : bodyConflict;
            using HttpResponseMessage r = await fx.SendWithProjectKeyAsync(
                HttpMethod.Post,
                "/api/v1/telemetry/exports/fs_alpha",
                RealKestrelApiClusterFixture.AlphaServerKey,
                new StringContent(payload, Encoding.UTF8, "application/json"));
            return r.StatusCode;
        }).ToArray();

        gate.SetResult();
        HttpStatusCode[] statuses = await Task.WhenAll(tasks);

        statuses.Should().NotContain(s => (int)s >= 500);
        statuses.Should().Contain(HttpStatusCode.Accepted);
        statuses.Should().OnlyContain(s =>
            s == HttpStatusCode.Accepted
            || s == HttpStatusCode.TooManyRequests
            || s == HttpStatusCode.Conflict);
    }
}
