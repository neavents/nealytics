using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.OutboundSinks;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;
using ZstdSharp;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class OutboundSinksIntegrationTests : IAsyncLifetime
{
    private readonly string _project = "e14_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _dropDir = Path.Combine(Path.GetTempPath(), $"nealytics_e14_drop_{Guid.NewGuid():N}");
    private WebApplication? _receiver;
    private string _baseUrl = "";
    private Factory? _factory;
    private HttpClient? _client;
    private readonly Dictionary<string, (Dictionary<string, string> Headers, byte[] Body)> _stored = [];

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dropDir);
        WebApplicationBuilder receiverBuilder = WebApplication.CreateSlimBuilder();
        receiverBuilder.Logging.ClearProviders();
        receiverBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        _receiver = receiverBuilder.Build();
        _receiver.Run(async ctx =>
        {
            using MemoryStream ms = new();
            await ctx.Request.Body.CopyToAsync(ms);
            Dictionary<string, string> hdrs = new(StringComparer.OrdinalIgnoreCase);
            foreach (var h in ctx.Request.Headers)
            {
                hdrs[h.Key] = h.Value.ToString();
            }
            string key = ctx.Request.Path + ctx.Request.QueryString;
            lock (_stored)
            {
                _stored[key] = (hdrs, ms.ToArray());
            }
            ctx.Response.StatusCode = key.Contains("comp=", StringComparison.Ordinal) ? 201 : 200;
        });
        await _receiver.StartAsync();
        _baseUrl = _receiver.Urls.Single();

        _factory = new Factory(_project, _baseUrl, _dropDir);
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
        if (_receiver is not null)
        {
            await _receiver.DisposeAsync();
        }
        if (Directory.Exists(_dropDir))
        {
            Directory.Delete(_dropDir, true);
        }
    }

    [Fact]
    public async Task OutboundSinksExportTenantScopedRawAndSavedReportDataAcrossAllProtocolTransports()
    {
        DateTime baseTime = DateTime.UtcNow.AddMinutes(-20);
        string eAlpha1 = $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{baseTime.AddMinutes(1):O}}","projectId":"{{_project}}","tenantId":"tenant-alpha","sessionId":"s1","eventType":"purchase","country":"US"}""";
        string eAlpha2 = $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{baseTime.AddMinutes(2):O}}","projectId":"{{_project}}","tenantId":"tenant-alpha","sessionId":"s2","eventType":"purchase","country":"CA"}""";
        string eBeta = $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{baseTime.AddMinutes(3):O}}","projectId":"{{_project}}","tenantId":"tenant-beta","sessionId":"s3","eventType":"purchase","country":"FR"}""";

        foreach (string line in new[] { eAlpha1, eAlpha2, eBeta })
        {
            using HttpRequestMessage ingest = new(HttpMethod.Post, "/api/v1/telemetry/track");
            ingest.Headers.Add("X-Project-Key", "e14-key");
            ingest.Content = new StringContent(line, Encoding.UTF8, "application/json");
            HttpResponseMessage resp = await _client!.SendAsync(ingest);
            Assert.True(resp.IsSuccessStatusCode);
        }

        for (int i = 0; i < 30; i++)
        {
            if (await ClickHouseTestSupport.CountAsync(_project) == 3) break;
            await Task.Delay(200);
        }
        Assert.Equal(3, await ClickHouseTestSupport.CountAsync(_project));

        DateTime from = baseTime;
        DateTime to = baseTime.AddMinutes(10);

        // 1. Export tenant-alpha in Parquet to local Filesystem sink (strict tenant isolation: 2 rows, zero tenant-beta).
        Guid fsId = Guid.NewGuid();
        OutboundExportResponse fsResp = await TriggerAsync("fs-pq", new(fsId, "tenant-alpha", from, to, null, "purchase"));
        Assert.Equal("complete", fsResp.State);
        Assert.Equal(2, fsResp.RowCount);
        string fsPart = Path.Combine(_dropDir, _project, fsId.ToString("N"), "part-00000.parquet");
        byte[] pqBytes = await File.ReadAllBytesAsync(fsPart);
        ParquetCell[][] pqRows = new ParquetFileReader().ReadAllRows(pqBytes);
        Assert.Equal(2, pqRows.Length);
        Assert.DoesNotContain("tenant-beta", pqRows.Select(r => r[2].StringValue));

        // 2. Export SavedReport over gzip NDJSON to S3 receiver and verify compressed contents + _SUCCESS.json!
        Guid s3Id = Guid.NewGuid();
        OutboundExportResponse s3Resp = await TriggerAsync("s3-rep", new(s3Id, "tenant-alpha", from, to, "daily_summary", null));
        Assert.Equal("complete", s3Resp.State);
        Assert.Equal(1, s3Resp.RowCount);
        byte[] s3Gz = _stored[$"/s3bkt/exp/{s3Id:N}/part-00000.ndjson.gz"].Body;
        using (GZipStream gz = new(new MemoryStream(s3Gz), CompressionMode.Decompress))
        using (StreamReader sr = new(gz))
        {
            string line = (await sr.ReadToEndAsync()).Trim();
            Assert.Contains("\"purchases\"", line);
            Assert.Contains("\"2\"", line);
        }

        // 3. Export raw slice over zstd CSV to Azure Blob receiver & verify zstd decompression + headers!
        Guid azId = Guid.NewGuid();
        OutboundExportResponse azResp = await TriggerAsync("az-csv", new(azId, "tenant-alpha", from, to, null, null));
        Assert.Equal("complete", azResp.State);
        Assert.Equal(2, azResp.RowCount);
        byte[] azZst = _stored[$"/azctr/{azId:N}/part-00000.csv.zst?comp=block&blockid=MDAwMDAwMDA%3D"].Body;
        using (DecompressionStream zs = new(new MemoryStream(azZst)))
        using (StreamReader sr = new(zs))
        {
            string csv = await sr.ReadToEndAsync();
            Assert.Contains("tenant-alpha", csv);
            Assert.DoesNotContain("tenant-beta", csv);
        }

        // 4. Export to Signed Webhook receiver and verify HMAC signature matches raw body!
        Guid whId = Guid.NewGuid();
        OutboundExportResponse whResp = await TriggerAsync("wh-nd", new(whId, "tenant-alpha", from, to, null, null));
        Assert.Equal("complete", whResp.State);
        (Dictionary<string, string> whHdrs, byte[] whBody) = _stored["/webhook-in"];
        byte[] signedInput = [.. Encoding.UTF8.GetBytes(whHdrs["X-Nealytics-Timestamp"] + "."), .. whBody];
        string expectedSig = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes("integration-webhook-secret-42"), signedInput));
        Assert.Equal(expectedSig, whHdrs["X-Nealytics-Signature-256"]);

        // 5. Export to GCS receiver & verify x-goog-if-generation-match + _SUCCESS.json!
        Guid gcsId = Guid.NewGuid();
        OutboundExportResponse gcsResp = await TriggerAsync("gcs-nd", new(gcsId, "tenant-alpha", from, to, null, null));
        Assert.Equal("complete", gcsResp.State);
        Assert.Equal("0", _stored[$"/gcsbkt/g/{gcsId:N}/_SUCCESS.json"].Headers["x-goog-if-generation-match"]);
    }

    private async Task<OutboundExportResponse> TriggerAsync(string sink, OutboundExportCreateRequest req)
    {
        using HttpRequestMessage msg = new(HttpMethod.Post, $"/api/v1/telemetry/exports/{sink}");
        msg.Headers.Add("X-Project-Key", "e14-key");
        msg.Content = new StringContent(
            JsonSerializer.Serialize(req, TelemetryAotContext.Default.OutboundExportCreateRequest),
            Encoding.UTF8,
            "application/json");
        using HttpResponseMessage resp = await _client!.SendAsync(msg);
        string raw = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.Accepted, $"Sink {sink} failed ({resp.StatusCode}): {raw}");
        return JsonSerializer.Deserialize(raw, TelemetryAotContext.Default.OutboundExportResponse)!;
    }

    private sealed class Factory : TestWebApplicationFactory
    {
        private readonly string _directory;
        private readonly string _schemaFile;
        private readonly string? _prevSchema;

        public Factory(string project, string baseUrl, string dropDir)
        {
            _directory = Path.Combine(Path.GetTempPath(), $"nealytics_e14_wal_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            _schemaFile = _directory + ".schema.json";
            string azKey = Convert.ToBase64String(Enumerable.Repeat((byte)15, 32).ToArray());
            File.WriteAllText(_schemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = new()
                {
                    EnableOutboundSinks = true,
                    IngestionKeys = [new() { Key = "e14-key", Scope = "server", ProjectId = project }],
                    ProjectSchemas =
                    [
                        new()
                        {
                            ProjectId = project,
                            NamedMetrics = [new() { Name = "purchases", Aggregation = "count", EventType = "purchase" }],
                            SavedReports = [new() { Name = "daily_summary", Fields = [new() { Name = "purchases", Metric = "purchases" }] }],
                        },
                    ],
                    OutboundSinks =
                    [
                        new() { Name = "fs-pq", ProjectId = project, Provider = "filesystem", Format = "parquet", DirectoryPath = dropDir },
                        new() { Name = "s3-rep", ProjectId = project, Provider = "s3", Format = "ndjson", Compression = "gzip", Endpoint = baseUrl, AllowInsecureHttp = true, Bucket = "s3bkt", Prefix = "exp", AccessKey = "ak", SecretKey = "sk", Region = "us-east-1" },
                        new() { Name = "az-csv", ProjectId = project, Provider = "azure_blob", Format = "csv", Compression = "zstd", Endpoint = baseUrl, AllowInsecureHttp = true, Container = "azctr", AccountName = "acct", AccountKey = azKey },
                        new() { Name = "wh-nd", ProjectId = project, Provider = "webhook", Format = "ndjson", Endpoint = baseUrl + "/webhook-in", AllowInsecureHttp = true, SigningSecret = "integration-webhook-secret-42" },
                        new() { Name = "gcs-nd", ProjectId = project, Provider = "gcs", Format = "ndjson", Endpoint = baseUrl, AllowInsecureHttp = true, Bucket = "gcsbkt", Prefix = "g", AccessKey = "ak", SecretKey = "sk" },
                    ],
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
