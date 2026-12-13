using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportParquet;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Storage;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class ParquetImportIntegrationTests : IAsyncLifetime
{
    private readonly string _project = "e12_" + Guid.NewGuid().ToString("N")[..8];
    private string? _objectServerUrl;
    private WebApplication? _objectServer;
    private byte[] _directParquet = [];
    private byte[] _hostedParquet = [];
    private Factory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        // Generate REAL multi-row-group Parquet bytes from ClickHouse 25.3 itself when HTTP port is exported,
        // proving end-to-end ClickHouse C++ Arrow Parquet -> Nealytics ParquetFileReader -> ClickHouse ingestion!
        string? chHttpPort = Environment.GetEnvironmentVariable("NEALYTICS_TEST_CLICKHOUSE_HTTP_PORT");
        DateTime t1Utc = DateTime.UtcNow.AddMinutes(-2);
        DateTime t2Utc = DateTime.UtcNow.AddMinutes(-1);
        string nowSql = t1Utc.ToString("yyyy-MM-dd HH:mm:ss.000", System.Globalization.CultureInfo.InvariantCulture);
        string t1Iso = t1Utc.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        string t2Iso = t2Utc.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(chHttpPort))
        {
            Nealytics.ClickHouse.ClickHouseConnectionStringBuilder csb = new(ClickHouseTestSupport.ConnectionString);
            using HttpClient chHttp = new();
            string query = $"SELECT 't1' AS ten, concat('s', toString(number)) AS ses, 'buy' AS ev, "
                + $"toDateTime64(addMinutes(toDateTime64('{nowSql}', 3, 'UTC'), -toInt64(number)), 3, 'UTC') AS ts, "
                + $"toString(generateUUIDv4()) AS id, concat('cat_', toString(number % 2)) AS country_col "
                + $"FROM numbers(4) FORMAT Parquet SETTINGS output_format_parquet_row_group_size = 2, output_format_parquet_compression_method = 'snappy'";
            string url = $"http://{csb.Host}:{chHttpPort}/?query=" + Uri.EscapeDataString(query);
            _directParquet = await chHttp.GetByteArrayAsync(url);
            _hostedParquet = await chHttp.GetByteArrayAsync(url);
        }
        else
        {
            static async Task<byte[]> BuildFallbackAsync(string t1, string t2)
            {
                await using MemoryStream ms = new();
                var cols = new Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetColumnSpec[]
                {
                    new("ten", Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetColumnKind.String, false),
                    new("ses", Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetColumnKind.String, false),
                    new("ev", Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetColumnKind.String, false),
                    new("ts", Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetColumnKind.String, false),
                    new("id", Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetColumnKind.String, false),
                    new("country_col", Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetColumnKind.String, false),
                };
                await using var w = new Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetStreamWriter(
                    ms, cols, Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetCompressionKind.Snappy, 2);
                for (int i = 0; i < 4; i++)
                {
                    await w.WriteRowAsync(
                    [
                        Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetCell.FromString("t1"),
                        Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetCell.FromString($"s{i}"),
                        Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetCell.FromString("buy"),
                        Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetCell.FromString(i % 2 == 0 ? t1 : t2),
                        Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetCell.FromString(Guid.NewGuid().ToString("D")),
                        Nealytics.Engine.Infrastructure.Serialization.Parquet.ParquetCell.FromString($"cat_{i % 2}"),
                    ], CancellationToken.None);
                }
                await w.CompleteAsync(CancellationToken.None);
                return ms.ToArray();
            }
            _directParquet = await BuildFallbackAsync(t1Iso, t2Iso);
            _hostedParquet = await BuildFallbackAsync(t1Iso, t2Iso);
        }

        // Start a real localhost Kestrel HTTP Range-serving file server for checkpointed HttpImport Parquet!
        WebApplicationBuilder objBuilder = WebApplication.CreateBuilder();
        objBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        _objectServer = objBuilder.Build();
        _objectServer.MapMethods("/events.parquet", ["HEAD", "GET"], (HttpContext ctx) =>
        {
            ctx.Response.Headers.ETag = "\"pq-v1\"";
            if (HttpMethods.IsHead(ctx.Request.Method))
            {
                ctx.Response.ContentLength = _hostedParquet.Length;
                return Results.Ok();
            }
            string rangeHdr = ctx.Request.Headers.Range.ToString();
            if (rangeHdr.StartsWith("bytes=", StringComparison.Ordinal))
            {
                string[] parts = rangeHdr[6..].Split('-');
                long start = long.Parse(parts[0]);
                long end = string.IsNullOrEmpty(parts[1]) ? _hostedParquet.Length - 1 : long.Parse(parts[1]);
                int len = (int)(end - start + 1);
                ctx.Response.StatusCode = StatusCodes.Status206PartialContent;
                ctx.Response.ContentLength = len;
                ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{_hostedParquet.Length}";
                return Results.Bytes(_hostedParquet.AsSpan((int)start, len).ToArray(), "application/vnd.apache.parquet");
            }
            return Results.Bytes(_hostedParquet, "application/vnd.apache.parquet");
        });
        await _objectServer.StartAsync();
        _objectServerUrl = _objectServer.Urls.First() + "/events.parquet";

        _factory = new Factory(_project, _objectServerUrl);
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        await ClickHouseTestSupport.DeleteProjectsAsync(_project);
        _client.Dispose();
        await _factory.DisposeAsync();
        if (_objectServer is not null)
        {
            await _objectServer.DisposeAsync();
        }
    }

    [Fact]
    public async Task DirectUploadAndCheckpointedHttpRowGroupImportPersistClickHouseParquetRowsCleanly()
    {
        // 1. Direct HTTP upload via /api/v1/telemetry/import/parquet using ClickHouse-generated Parquet bytes:
        using HttpRequestMessage upReq = new(HttpMethod.Post, "/api/v1/telemetry/import/parquet");
        upReq.Headers.Add("X-Project-Key", "e12-key");
        upReq.Content = new ByteArrayContent(_directParquet);
        upReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.apache.parquet");
        using HttpResponseMessage upResp = await _client.SendAsync(upReq);
        Assert.Equal(HttpStatusCode.Accepted, upResp.StatusCode);
        using JsonDocument upDoc = JsonDocument.Parse(await upResp.Content.ReadAsStringAsync());
        Assert.Equal(4, upDoc.RootElement.GetProperty("acceptedRecords").GetInt64());

        // 2. Checkpointed multi-row-group HttpImport across explicit row-group offsets:
        using HttpRequestMessage inspectReq = new(HttpMethod.Post, "/api/v1/telemetry/import/http/pqsrc/inspect");
        inspectReq.Headers.Add("X-Project-Key", "e12-key");
        using HttpResponseMessage inspectResp = await _client.SendAsync(inspectReq);
        Assert.Equal(HttpStatusCode.OK, inspectResp.StatusCode);
        string snapJson = await inspectResp.Content.ReadAsStringAsync();

        Guid jobId = Guid.NewGuid();
        long offset = 0;
        long totalImportedFromHttp = 0;
        for (int step = 0; step < 8; step++)
        {
            Guid chunkId = Guid.NewGuid();
            using HttpRequestMessage chunkReq = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/pqsrc/jobs/{jobId}/chunks/{chunkId}?offset={offset}");
            chunkReq.Headers.Add("X-Project-Key", "e12-key");
            chunkReq.Content = new StringContent(snapJson, Encoding.UTF8, "application/json");
            using HttpResponseMessage chunkResp = await _client.SendAsync(chunkReq);
            Assert.Equal(HttpStatusCode.Accepted, chunkResp.StatusCode);
            using JsonDocument jobDoc = JsonDocument.Parse(await chunkResp.Content.ReadAsStringAsync());
            totalImportedFromHttp = jobDoc.RootElement.GetProperty("acceptedRecords").GetInt64();
            offset = jobDoc.RootElement.GetProperty("nextByteOffset").GetInt64();
            string status = jobDoc.RootElement.GetProperty("state").GetString()!;
            if (status == "complete")
            {
                break;
            }
            Assert.Equal("ready", status);
        }
        Assert.Equal(4, totalImportedFromHttp);
        Assert.Equal(_hostedParquet.Length, offset);

        // Flush batch processor & wait briefly for ClickHouse persistence, then query count = 8 (4 direct + 4 HTTP):
        for (int attempt = 0; attempt < 25; attempt++)
        {
            long count = await ClickHouseTestSupport.CountAsync(_project);
            if (count == 8)
            {
                return;
            }
            await Task.Delay(200);
        }
        Assert.Equal(8, await ClickHouseTestSupport.CountAsync(_project));
    }

    private sealed class Factory : TestWebApplicationFactory
    {
        private readonly string _directory;
        private readonly string _schemaFile;
        private readonly string? _prevSchema;

        public Factory(string project, string objectUrl)
        {
            _directory = Path.Combine(Path.GetTempPath(), $"nealytics_e12_wal_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            _schemaFile = _directory + ".schema.json";
            File.WriteAllText(_schemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = new()
                {
                    EnableParquetImport = true,
                    EnableImportJobs = true,
                    HttpSources =
                    [
                        new()
                        {
                            Name = "pqsrc",
                            ProjectId = project,
                            Url = objectUrl,
                            AllowInsecureHttp = true,
                            IdentityKey = Convert.ToBase64String(Enumerable.Repeat((byte)19, 32).ToArray()),
                            Format = "parquet",
                        },
                    ],
                    ParquetSourceMappings = new()
                    {
                        [project] = new()
                        {
                            Fields = new()
                            {
                                ["projectId"] = new() { Default = project },
                                ["tenantId"] = new() { Path = ["ten"] },
                                ["sessionId"] = new() { Path = ["ses"] },
                                ["eventType"] = new() { Path = ["ev"] },
                                ["timestamp"] = new() { Path = ["ts"] },
                                ["eventId"] = new() { Path = ["id"] },
                                ["country"] = new() { Path = ["country_col"] },
                            },
                        },
                    },
                    IngestionKeys = [new() { Key = "e12-key", Scope = "server", ProjectId = project }],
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
