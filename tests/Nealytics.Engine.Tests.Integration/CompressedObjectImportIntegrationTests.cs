using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Infrastructure.Configuration;
using ZstdSharp;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class CompressedObjectImportIntegrationTests : IAsyncLifetime
{
    private readonly string _project = "e13_" + Guid.NewGuid().ToString("N")[..8];
    private WebApplication? _objectServer;
    private string _baseUrl = "";
    private Factory? _factory;
    private HttpClient? _client;

    public async Task InitializeAsync()
    {
        string nowIso = DateTime.UtcNow.AddMinutes(-2).ToString("O");
        string ndjsonGzPayload =
            $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{nowIso}}","projectId":"{{_project}}","tenantId":"t1","eventType":"buy","country":"US"}""" + "\n"
            + $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{nowIso}}","projectId":"{{_project}}","tenantId":"t1","eventType":"buy","country":"FR"}""" + "\n";
        string ndjsonZstPayload =
            $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{nowIso}}","projectId":"{{_project}}","tenantId":"t1","eventType":"buy","country":"DE"}""" + "\n"
            + $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{nowIso}}","projectId":"{{_project}}","tenantId":"t1","eventType":"buy","country":"JP"}""" + "\n";
        string csvGzPayload = string.Join('\n',
            "ten,ev,ts,id",
            $"t1,view,{nowIso},{Guid.NewGuid():D}",
            $"t1,view,{nowIso},{Guid.NewGuid():D}") + "\n";
        string csvZstPayload = string.Join('\n',
            "ten,ev,ts,id",
            $"t1,view,{nowIso},{Guid.NewGuid():D}",
            $"t1,view,{nowIso},{Guid.NewGuid():D}") + "\n";

        Dictionary<string, byte[]> files = new(StringComparer.Ordinal)
        {
            ["/events.ndjson.gz"] = CompressGzip(Encoding.UTF8.GetBytes(ndjsonGzPayload)),
            ["/events.ndjson.zst"] = CompressZstd(Encoding.UTF8.GetBytes(ndjsonZstPayload)),
            ["/events.csv.gz"] = CompressGzip(Encoding.UTF8.GetBytes(csvGzPayload)),
            ["/events.csv.zst"] = CompressZstd(Encoding.UTF8.GetBytes(csvZstPayload)),
            ["/bomb.gz"] = CompressGzip(new byte[2 * 1024 * 1024]),
        };

        WebApplicationBuilder serverBuilder = WebApplication.CreateSlimBuilder();
        serverBuilder.Logging.ClearProviders();
        serverBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        _objectServer = serverBuilder.Build();
        _objectServer.MapMethods("/{file}", ["HEAD", "GET"], (string file, HttpContext ctx) =>
        {
            if (!files.TryGetValue("/" + file, out byte[]? payload))
            {
                return Results.NotFound();
            }
            ctx.Response.Headers.ETag = "\"e13-v1\"";
            if (HttpMethods.IsHead(ctx.Request.Method))
            {
                ctx.Response.ContentLength = payload.Length;
                return Results.Ok();
            }
            string range = ctx.Request.Headers.Range.ToString();
            if (range.StartsWith("bytes=", StringComparison.Ordinal))
            {
                string[] parts = range[6..].Split('-');
                int start = int.Parse(parts[0]);
                int end = string.IsNullOrEmpty(parts[1]) ? payload.Length - 1 : int.Parse(parts[1]);
                int count = end - start + 1;
                ctx.Response.StatusCode = StatusCodes.Status206PartialContent;
                ctx.Response.ContentLength = count;
                ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{payload.Length}";
                return Results.Bytes(payload.AsSpan(start, count).ToArray(), "application/octet-stream");
            }
            return Results.Bytes(payload, "application/octet-stream");
        });
        await _objectServer.StartAsync();
        _baseUrl = _objectServer.Urls.Single();
        _factory = new Factory(_project, _baseUrl);
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        await ClickHouseTestSupport.DeleteProjectsAsync(_project);
        _client?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
        if (_objectServer is not null)
        {
            await _objectServer.DisposeAsync();
        }
    }

    [Fact]
    public async Task CompressedGzipAndZstdStreamsPersistExactRowsToClickHouseWhileZipBombFailsClosed()
    {
        // 1. Ingest all 4 compressed objects (2 rows each = 8 rows) + idempotent retry on events.ndjson.gz:
        foreach (string src in new[] { "nd-gz", "nd-zst", "csv-gz", "csv-zst" })
        {
            using HttpRequestMessage inspectReq = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{src}/inspect");
            inspectReq.Headers.Add("X-Project-Key", "e13-key");
            using HttpResponseMessage inspectResp = await _client!.SendAsync(inspectReq);
            Assert.Equal(HttpStatusCode.OK, inspectResp.StatusCode);
            string snap = await inspectResp.Content.ReadAsStringAsync();

            Guid jobId = Guid.NewGuid();
            Guid chunkId = Guid.NewGuid();
            using HttpRequestMessage req = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{src}/jobs/{jobId}/chunks/{chunkId}?offset=0");
            req.Headers.Add("X-Project-Key", "e13-key");
            req.Content = new StringContent(snap, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("complete", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("acceptedRecords").GetInt32());

            if (src == "nd-gz")
            {
                using HttpRequestMessage retry = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{src}/jobs/{jobId}/chunks/{chunkId}?offset=0");
                retry.Headers.Add("X-Project-Key", "e13-key");
                retry.Content = new StringContent(snap, Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Accepted, (await _client.SendAsync(retry)).StatusCode);
            }
        }

        // 2. Real gzip bomb trips 422 decompression_limit_exceeded & "rejected" without adding any rows:
        using (HttpRequestMessage bombInspect = new(HttpMethod.Post, "/api/v1/telemetry/import/http/bomb-gz/inspect"))
        {
            bombInspect.Headers.Add("X-Project-Key", "e13-key");
            using HttpResponseMessage biResp = await _client!.SendAsync(bombInspect);
            Assert.Equal(HttpStatusCode.OK, biResp.StatusCode);
            string snap = await biResp.Content.ReadAsStringAsync();

            Guid jobId = Guid.NewGuid();
            Guid chunkId = Guid.NewGuid();
            using HttpRequestMessage bombRun = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/bomb-gz/jobs/{jobId}/chunks/{chunkId}?offset=0");
            bombRun.Headers.Add("X-Project-Key", "e13-key");
            bombRun.Content = new StringContent(snap, Encoding.UTF8, "application/json");
            using HttpResponseMessage brResp = await _client.SendAsync(bombRun);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, brResp.StatusCode);
            Assert.Contains("decompression_limit_exceeded", await brResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Wait for ClickHouse flush and confirm exact count = 8!
        for (int i = 0; i < 25; i++)
        {
            if (await ClickHouseTestSupport.CountAsync(_project) == 8)
            {
                return;
            }
            await Task.Delay(200);
        }
        Assert.Equal(8, await ClickHouseTestSupport.CountAsync(_project));
    }

    private static byte[] CompressGzip(byte[] data)
    {
        using MemoryStream ms = new();
        using (GZipStream gz = new(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gz.Write(data);
        }
        return ms.ToArray();
    }

    private static byte[] CompressZstd(byte[] data)
    {
        using MemoryStream ms = new();
        using (CompressionStream zs = new(ms, level: 3))
        {
            zs.Write(data);
        }
        return ms.ToArray();
    }

    private sealed class Factory : TestWebApplicationFactory
    {
        private readonly string _directory;
        private readonly string _schemaFile;
        private readonly string? _prevSchema;

        public Factory(string project, string baseUrl)
        {
            _directory = Path.Combine(Path.GetTempPath(), $"nealytics_e13_wal_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            _schemaFile = _directory + ".schema.json";
            string idKey = Convert.ToBase64String(Enumerable.Repeat((byte)23, 32).ToArray());
            File.WriteAllText(_schemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = new()
                {
                    EnableImportJobs = true,
                    EnableNdjsonImport = true,
                    EnableCsvImport = true,
                    ImportMaxCompressedBytes = 1_048_576,
                    ImportMaxDecompressedBytes = 1_048_576,
                    ImportMaxDecompressionRatio = 32,
                    CsvSourceMappings = new()
                    {
                        [project] = new()
                        {
                            Fields = new()
                            {
                                ["projectId"] = new() { Default = project },
                                ["tenantId"] = new() { Path = ["ten"] },
                                ["eventType"] = new() { Path = ["ev"] },
                                ["timestamp"] = new() { Path = ["ts"] },
                                ["eventId"] = new() { Path = ["id"] },
                            },
                        },
                    },
                    HttpSources =
                    [
                        new() { Name = "nd-gz", ProjectId = project, Url = baseUrl + "/events.ndjson.gz", IdentityKey = idKey, AllowInsecureHttp = true, Format = "ndjson", Compression = "gzip" },
                        new() { Name = "nd-zst", ProjectId = project, Url = baseUrl + "/events.ndjson.zst", IdentityKey = idKey, AllowInsecureHttp = true, Format = "ndjson", Compression = "zstd" },
                        new() { Name = "csv-gz", ProjectId = project, Url = baseUrl + "/events.csv.gz", IdentityKey = idKey, AllowInsecureHttp = true, Format = "csv", Compression = "gzip" },
                        new() { Name = "csv-zst", ProjectId = project, Url = baseUrl + "/events.csv.zst", IdentityKey = idKey, AllowInsecureHttp = true, Format = "csv", Compression = "zstd" },
                        new() { Name = "bomb-gz", ProjectId = project, Url = baseUrl + "/bomb.gz", IdentityKey = idKey, AllowInsecureHttp = true, Format = "ndjson", Compression = "gzip" },
                    ],
                    IngestionKeys = [new() { Key = "e13-key", Scope = "server", ProjectId = project }],
                    ProjectSchemas = [new() { ProjectId = project }],
                },
            }));
            _prevSchema = Environment.GetEnvironmentVariable("TelemetryEngine__SchemaFile");
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _schemaFile);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:WriteAheadLogDirectory", _directory);
            builder.UseSetting("TelemetryEngine:BatchFlushIntervalMs", "100");
        }

        public override async ValueTask DisposeAsync()
        {
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _prevSchema);
            await base.DisposeAsync();
            if (File.Exists(_schemaFile)) File.Delete(_schemaFile);
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }
    }
}
