using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.HealthCheckCli;
using Nealytics.Engine.Features.McpServer;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class FootprintAndHealthCheckParanoidTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public HttpRequestMessage? LastRequest { get; private set; }
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequest = request;
            return responder(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private static string IssueJwt(
        string? projectId = "alpha",
        string? tenantId = "t1",
        string? scope = "*",
        string? role = "admin")
    {
        List<Claim> claims = [];
        if (projectId is not null) claims.Add(new Claim("project_id", projectId));
        if (tenantId is not null) claims.Add(new Claim("tenant_id", tenantId));
        if (scope is not null) claims.Add(new Claim("scope", scope));
        if (role is not null) claims.Add(new Claim("role", role));
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes(NoDatabaseWebFactory.JwtKey));
        JwtSecurityToken token = new(
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public void TryRunReturnsFalseWithoutWritingWhenHealthCheckFlagIsAbsent()
    {
        foreach (string[] args in new[]
        {
            Array.Empty<string>(),
            new[] { "--urls", "http://127.0.0.1:5000" },
            new[] { "--validate-config" },
            new[] { "--diff-config", "--baseline", "a.json", "--candidate", "b.json" },
            new[] { "--HEALTHCHECK" },
        })
        {
            using StringWriter stdout = new();
            using StringWriter stderr = new();
            StubHttpMessageHandler handler = new((_, _) => throw new InvalidOperationException("Must not probe HTTP"));

            bool handled = HealthCheckCliRunner.TryRun(args, "http://127.0.0.1:5000", handler, TimeSpan.FromSeconds(2), stdout, stderr, out int exitCode);

            Assert.False(handled);
            Assert.Equal(0, exitCode);
            Assert.Equal(0, handler.CallCount);
            Assert.Equal(string.Empty, stdout.ToString());
            Assert.Equal(string.Empty, stderr.ToString());
        }
    }

    [Fact]
    public void TryRunGuardsNullArgumentsAndNonPositiveTimeouts()
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        StubHttpMessageHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        ArgumentNullException nullArgs = Assert.Throws<ArgumentNullException>(() =>
            HealthCheckCliRunner.TryRun(null!, null, handler, TimeSpan.FromSeconds(1), stdout, stderr, out _));
        Assert.Equal("args", nullArgs.ParamName);
        ArgumentNullException nullOut = Assert.Throws<ArgumentNullException>(() =>
            HealthCheckCliRunner.TryRun(["--healthcheck"], null, handler, TimeSpan.FromSeconds(1), null!, stderr, out _));
        Assert.Equal("standardOutput", nullOut.ParamName);
        ArgumentNullException nullErr = Assert.Throws<ArgumentNullException>(() =>
            HealthCheckCliRunner.TryRun(["--healthcheck"], null, handler, TimeSpan.FromSeconds(1), stdout, null!, out _));
        Assert.Equal("standardError", nullErr.ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            HealthCheckCliRunner.TryRun(["--healthcheck"], null, handler, TimeSpan.Zero, stdout, stderr, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            HealthCheckCliRunner.TryRun(["--healthcheck"], null, handler, TimeSpan.FromMilliseconds(-1), stdout, stderr, out _));
    }

    [Theory]
    [MemberData(nameof(InvalidCliArgCases))]
    public void InvalidArgumentsReturnExitCode2WithJsonError(string[] args, string expectedMessageFragment)
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        StubHttpMessageHandler handler = new((_, _) => throw new InvalidOperationException("Must not probe HTTP on bad args"));

        bool handled = HealthCheckCliRunner.TryRun(args, null, handler, TimeSpan.FromSeconds(1), stdout, stderr, out int exitCode);

        Assert.True(handled);
        Assert.Equal(2, exitCode);
        Assert.Equal(0, handler.CallCount);
        Assert.Equal(string.Empty, stdout.ToString());

        using JsonDocument doc = JsonDocument.Parse(stderr.ToString().Trim());
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        string error = doc.RootElement.GetProperty("error").GetString()!;
        Assert.Contains(expectedMessageFragment, error, StringComparison.Ordinal);
    }

    public static TheoryData<string[], string> InvalidCliArgCases() => new()
    {
        { ["--healthcheck", "--url"], "--url requires a non-empty HTTP or HTTPS URL" },
        { ["--healthcheck", "--url", "   "], "--url requires a non-empty HTTP or HTTPS URL" },
        { ["--healthcheck", "--url", "http://127.0.0.1:5000/health", "--url", "http://127.0.0.1:5001/health"], "only be specified once" },
        { ["--healthcheck", "--unknown"], "Unsupported --healthcheck argument '--unknown'" },
        { ["--healthcheck", "--url=http://127.0.0.1:5000/health"], "Unsupported --healthcheck argument" },
        { ["--healthcheck", "--url", "/relative/health"], "not a valid absolute HTTP or HTTPS URL" },
        { ["--healthcheck", "--url", "ftp://127.0.0.1:5000/health"], "not a valid absolute HTTP or HTTPS URL" },
    };

    [Theory]
    [InlineData(null, "http://127.0.0.1:5000/health")]
    [InlineData("", "http://127.0.0.1:5000/health")]
    [InlineData("   ", "http://127.0.0.1:5000/health")]
    [InlineData("http://0.0.0.0:8080", "http://127.0.0.1:8080/health")]
    [InlineData("http://+:9090", "http://127.0.0.1:9090/health")]
    [InlineData("HTTPS://+:9443", "https://127.0.0.1:9443/health")]
    [InlineData("http://*:7070", "http://127.0.0.1:7070/health")]
    [InlineData("HTTPS://*:7443", "https://127.0.0.1:7443/health")]
    [InlineData("http://[::]:6060", "http://127.0.0.1:6060/health")]
    [InlineData("  ;  http://+:8080  ", "http://127.0.0.1:8080/health")]
    [InlineData("https://0.0.0.0:8443;http://0.0.0.0:8080", "https://127.0.0.1:8443/health")]
    [InlineData("unix:/tmp/kestrel.sock;http://127.0.0.1:5123/base/", "http://127.0.0.1:5123/base/health")]
    [InlineData("ftp://example.com;not-a-uri", "http://127.0.0.1:5000/health")]
    public void ResolveDefaultHealthUriHandlesWildcardsMultipleBindingsAndFallbacks(string? configuredUrls, string expectedUri)
    {
        Uri resolved = HealthCheckCliRunner.ResolveDefaultHealthUri(configuredUrls);
        Assert.Equal(expectedUri, resolved.ToString());
    }

    [Fact]
    public void ExplicitUrlOverridesConfiguredUrlsRegardlessOfFlagOrder()
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        StubHttpMessageHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        bool handled = HealthCheckCliRunner.TryRun(
            ["--url", "https://127.0.0.1:9999/custom-health", "--healthcheck"],
            "http://0.0.0.0:8080",
            handler,
            TimeSpan.FromSeconds(2),
            stdout,
            stderr,
            out int exitCode);

        Assert.True(handled);
        Assert.Equal(0, exitCode);
        Assert.Equal(1, handler.CallCount);
        Assert.False(handler.Disposed);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal("https://127.0.0.1:9999/custom-health", handler.LastRequest.RequestUri!.ToString());
        Assert.Equal("healthy", stdout.ToString().Trim());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Theory]
    [InlineData(200)]
    [InlineData(204)]
    [InlineData(299)]
    public void TwoXxResponsesReturnZeroAndWriteHealthy(int statusCode)
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        StubHttpMessageHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)));

        bool handled = HealthCheckCliRunner.TryRun(
            ["--healthcheck"],
            "http://0.0.0.0:5000",
            handler,
            TimeSpan.FromSeconds(2),
            stdout,
            stderr,
            out int exitCode);

        Assert.True(handled);
        Assert.Equal(0, exitCode);
        Assert.Equal("http://127.0.0.1:5000/health", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("healthy", stdout.ToString().Trim());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Theory]
    [InlineData(199)]
    [InlineData(300)]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(503)]
    public void NonTwoXxResponsesReturnExitCode1WithJsonError(int statusCode)
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        StubHttpMessageHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)));

        bool handled = HealthCheckCliRunner.TryRun(
            ["--healthcheck"],
            "http://127.0.0.1:5000",
            handler,
            TimeSpan.FromSeconds(2),
            stdout,
            stderr,
            out int exitCode);

        Assert.True(handled);
        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, stdout.ToString());

        using JsonDocument doc = JsonDocument.Parse(stderr.ToString().Trim());
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains($"returned HTTP {statusCode}.", doc.RootElement.GetProperty("error").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public void TransportFailuresAndTimeoutsReturnExitCode1WithJsonError()
    {
        foreach (Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> failingResponder in new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[]
        {
            (_, _) => throw new HttpRequestException("connection refused"),
            async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
        })
        {
            using StringWriter stdout = new();
            using StringWriter stderr = new();
            StubHttpMessageHandler handler = new(failingResponder);

            bool handled = HealthCheckCliRunner.TryRun(
                ["--healthcheck", "--url", "http://127.0.0.1:5000/health"],
                null,
                handler,
                TimeSpan.FromMilliseconds(40),
                stdout,
                stderr,
                out int exitCode);

            Assert.True(handled);
            Assert.Equal(1, exitCode);
            Assert.Equal(string.Empty, stdout.ToString());

            using JsonDocument doc = JsonDocument.Parse(stderr.ToString().Trim());
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Contains("Health probe to 'http://127.0.0.1:5000/health' failed:", doc.RootElement.GetProperty("error").GetString()!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LiveLoopbackTcpProbeSucceedsOn200AndFailsWhenClosed()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string? priorUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");

        using CancellationTokenSource acceptCts = new(TimeSpan.FromSeconds(3));
        Task acceptTask = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(acceptCts.Token);
                await using NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[1024];
                int _ = await stream.ReadAsync(buffer, acceptCts.Token);
                string rawResponse = i == 0
                    ? "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"
                    : "HTTP/1.1 302 Found\r\nLocation: /ok-redirect\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                byte[] responseBytes = Encoding.ASCII.GetBytes(rawResponse);
                await stream.WriteAsync(responseBytes, acceptCts.Token);
                await stream.FlushAsync(acceptCts.Token);
            }
        });

        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", $"http://0.0.0.0:{port}");
            using StringWriter stdout = new();
            using StringWriter stderr = new();

            bool handledOk = HealthCheckCliRunner.TryRun(["--healthcheck"], stdout, stderr, out int exitOk);
            Assert.True(handledOk);
            Assert.Equal(0, exitOk);
            Assert.Equal("healthy", stdout.ToString().Trim());
            Assert.Equal(string.Empty, stderr.ToString());

            using StringWriter redirOut = new();
            using StringWriter redirErr = new();
            bool handledRedir = HealthCheckCliRunner.TryRun(["--healthcheck"], redirOut, redirErr, out int exitRedir);
            await acceptTask;

            Assert.True(handledRedir);
            Assert.Equal(1, exitRedir);
            Assert.Equal(string.Empty, redirOut.ToString());
            Assert.Contains("returned HTTP 302.", redirErr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            listener.Stop();
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", priorUrls);
        }

        using StringWriter closedOut = new();
        using StringWriter closedErr = new();
        bool handledClosed = HealthCheckCliRunner.TryRun(["--healthcheck", "--url", $"http://127.0.0.1:{port}/health"], closedOut, closedErr, out int exitClosed);
        Assert.True(handledClosed);
        Assert.Equal(1, exitClosed);
        using JsonDocument doc = JsonDocument.Parse(closedErr.ToString().Trim());
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task McpEndpointRejectsXAdminKeyAndTrimSafeErrorEndpointsSerializeJsonStrings()
    {
        Assert.Throws<ArgumentNullException>(() => McpToolDispatcher.HasForbiddenCredential(null!));

        DefaultHttpContext directCtx = new();
        directCtx.Request.Headers["X-Admin-Key"] = "secret";
        Assert.True(McpToolDispatcher.HasForbiddenCredential(directCtx.Request));

        await using ProjectContextHttpTests.Factory factory = new(customize: options =>
        {
            options.EnableMcpServer = true;
            options.AdminReloadKey = "admin-key-1234567890";
        });
        using HttpClient client = factory.CreateClient();

        using HttpRequestMessage mcpWithAdminKey = new(HttpMethod.Post, "/api/v1/mcp");
        mcpWithAdminKey.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt());
        mcpWithAdminKey.Headers.Add("X-Admin-Key", "admin-key-1234567890");
        mcpWithAdminKey.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage mcpResponse = await client.SendAsync(mcpWithAdminKey);
        Assert.Equal(HttpStatusCode.Forbidden, mcpResponse.StatusCode);
        using JsonDocument mcpDoc = JsonDocument.Parse(await mcpResponse.Content.ReadAsStringAsync());
        Assert.Equal("write_credential_rejected", mcpDoc.RootElement.GetProperty("type").GetString());

        foreach (string missingPath in new[]
        {
            "/api/v1/analytics/metrics/unknown_metric?from=2090-01-01T00:00:00Z&to=2090-01-01T01:00:00Z",
            "/api/v1/analytics/reports/unknown_report?from=2090-01-01T00:00:00Z&to=2090-01-01T01:00:00Z",
            "/api/v1/analytics/metrics/unknown_metric/explain?from=2090-01-01T00:00:00Z&to=2090-01-01T01:00:00Z",
            "/api/v1/analytics/reports/unknown_report/explain?from=2090-01-01T00:00:00Z&to=2090-01-01T01:00:00Z",
        })
        {
            using HttpRequestMessage getMissing = new(HttpMethod.Get, missingPath);
            getMissing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt());
            using HttpResponseMessage resp = await client.SendAsync(getMissing);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
            string body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("\\u0027", body, StringComparison.Ordinal);
            string? decoded = JsonSerializer.Deserialize<string>(body);
            Assert.False(string.IsNullOrWhiteSpace(decoded));
        }

        foreach (string forbiddenPath in new[]
        {
            "/api/v1/analytics/metrics/activity?from=2090-01-01T00:00:00Z&to=2090-01-01T01:00:00Z",
            "/api/v1/analytics/reports/overview?from=2090-01-01T00:00:00Z&to=2090-01-01T01:00:00Z",
            "/api/v1/analytics/metrics/activity/explain?from=2090-01-01T00:00:00Z&to=2090-01-01T01:00:00Z",
            "/api/v1/analytics/reports/overview/explain?from=2090-01-01T00:00:00Z&to=2090-01-01T01:00:00Z",
        })
        {
            using HttpRequestMessage getForbidden = new(HttpMethod.Get, forbiddenPath);
            getForbidden.Headers.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt(tenantId: null));
            using HttpResponseMessage resp = await client.SendAsync(getForbidden);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            string body = await resp.Content.ReadAsStringAsync();
            Assert.True(string.IsNullOrEmpty(body));
        }
    }

    [Fact]
    public void CsprojAndDockerfilePreserveSingleFileOptimizationAndTrimSettings()
    {
        DirectoryInfo root = RepositoryFiles.Root();
        string csprojPath = Path.Combine(root.FullName, "src", "Nealytics.Engine", "Nealytics.Engine.csproj");
        XDocument csproj = XDocument.Load(csprojPath);
        XElement propertyGroup = csproj.Root!.Elements("PropertyGroup").First();

        Assert.Equal("true", propertyGroup.Element("SelfContained")!.Value);
        Assert.Equal("true", propertyGroup.Element("PublishSingleFile")!.Value);
        Assert.Equal("true", propertyGroup.Element("IncludeNativeLibrariesForSelfExtract")!.Value);
        Assert.Equal("false", propertyGroup.Element("EnableCompressionInSingleFile")!.Value);
        Assert.Equal("true", propertyGroup.Element("PublishTrimmed")!.Value);
        Assert.Equal("partial", propertyGroup.Element("TrimMode")!.Value);
        Assert.Equal("true", propertyGroup.Element("EnableTrimAnalyzer")!.Value);
        Assert.Equal("true", propertyGroup.Element("SuppressTrimAnalysisWarnings")!.Value);
        Assert.Equal("1", propertyGroup.Element("GarbageCollectionAdaptationMode")!.Value);
        Assert.Contains(csproj.Root.Descendants("TrimmerRootAssembly"), element =>
            string.Equals((string?)element.Attribute("Include"), "Nealytics.Engine", StringComparison.Ordinal));

        XElement? stripTarget = csproj.Root.Elements("Target")
            .FirstOrDefault(target => string.Equals((string?)target.Attribute("Name"), "ExcludeRedundantLibrdkafkaNativeAssets", StringComparison.Ordinal));
        Assert.NotNull(stripTarget);
        string stripTargetText = stripTarget!.ToString();
        Assert.Contains("alpine-librdkafka", stripTargetText, StringComparison.Ordinal);
        Assert.Contains("centos8-librdkafka", stripTargetText, StringComparison.Ordinal);

        string dockerfilePath = Path.Combine(root.FullName, "Dockerfile");
        string dockerfile = File.ReadAllText(dockerfilePath);
        int runtimeMarker = dockerfile.IndexOf(" AS runtime", StringComparison.Ordinal);
        Assert.True(runtimeMarker > 0);
        string runtimeStage = dockerfile[runtimeMarker..];
        Assert.DoesNotContain("curl", runtimeStage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("apt-get", runtimeStage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("""CMD ["/app/Nealytics.Engine", "--healthcheck"]""", runtimeStage, StringComparison.Ordinal);
    }
}
