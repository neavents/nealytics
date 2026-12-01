using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.PrefixSync;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class MultiKafkaAndPrefixSyncIntegrationTests : IAsyncLifetime
{
    private readonly string _projectA = "e15a_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _projectB = "e15b_" + Guid.NewGuid().ToString("N")[..8];
    private WebApplication? _objectServer;
    private string _endpoint = "";
    private byte[] _ndjsonData = [];
    private byte[] _csvGzData = [];
    private byte[] _parquetData = [];
    private string _s3ETag = "\"s3-v1\"";
    private bool _includeSecondS3Object;
    private byte[] _ndjsonDataV2 = [];

    public async Task InitializeAsync()
    {
        DateTime ts = DateTime.UtcNow.AddMinutes(-5);
        _ndjsonData = Encoding.UTF8.GetBytes(
            $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{ts:O}}","projectId":"{{_projectA}}","tenantId":"ta","sessionId":"s1","eventType":"view"}"""
            + "\n"
            + $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{ts.AddSeconds(1):O}}","projectId":"{{_projectA}}","tenantId":"ta","sessionId":"s2","eventType":"view"}"""
            + "\n");
        _ndjsonDataV2 = Encoding.UTF8.GetBytes(
            $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{ts.AddSeconds(5):O}}","projectId":"{{_projectA}}","tenantId":"ta","sessionId":"s3","eventType":"view"}"""
            + "\n");

        using (MemoryStream gzMs = new())
        {
            using (GZipStream gz = new(gzMs, CompressionLevel.Fastest, leaveOpen: true))
            {
                string csv = $"id,ts,ten,ses,ev\n{Guid.NewGuid():D},{ts:O},tb,cs1,signup\n";
                gz.Write(Encoding.UTF8.GetBytes(csv));
            }
            _csvGzData = gzMs.ToArray();
        }

        using (MemoryStream pqMs = new())
        {
            ParquetColumnSpec[] cols =
            [
                new("id", ParquetColumnKind.String, false),
                new("ts", ParquetColumnKind.String, false),
                new("ten", ParquetColumnKind.String, false),
                new("ses", ParquetColumnKind.String, false),
                new("ev", ParquetColumnKind.String, false),
            ];
            await using ParquetStreamWriter writer = new(pqMs, cols, ParquetCompressionKind.Snappy, 1);
            for (int i = 0; i < 2; i++)
            {
                await writer.WriteRowAsync(
                [
                    ParquetCell.FromString(Guid.NewGuid().ToString("D")),
                    ParquetCell.FromString(ts.AddSeconds(10 + i).ToString("O")),
                    ParquetCell.FromString("ta"),
                    ParquetCell.FromString($"pqs{i}"),
                    ParquetCell.FromString("buy"),
                ], CancellationToken.None);
            }
            await writer.CompleteAsync(CancellationToken.None);
            _parquetData = pqMs.ToArray();
        }

        WebApplicationBuilder serverBuilder = WebApplication.CreateSlimBuilder();
        serverBuilder.Logging.ClearProviders();
        serverBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        _objectServer = serverBuilder.Build();
        _objectServer.Run(async ctx =>
        {
            string path = ctx.Request.Path.Value ?? "";
            string listType = ctx.Request.Query["list-type"].ToString();
            if (listType == "2" && path == "/bkt-s3/")
            {
                StringBuilder xml = new();
                xml.Append("<ListBucketResult><IsTruncated>false</IsTruncated>");
                xml.Append($"<Contents><Key>nd/part1.ndjson</Key><Size>{_ndjsonData.Length}</Size><ETag>{_s3ETag}</ETag></Contents>");
                if (_includeSecondS3Object)
                {
                    xml.Append($"<Contents><Key>nd/part2.ndjson</Key><Size>{_ndjsonDataV2.Length}</Size><ETag>\"s3-v2\"</ETag></Contents>");
                }
                xml.Append("</ListBucketResult>");
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync(xml.ToString());
                return;
            }
            if (listType == "2" && path == "/bkt-s3-pq/")
            {
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync($"""<ListBucketResult><IsTruncated>false</IsTruncated><Contents><Key>pq/batch.parquet</Key><Size>{_parquetData.Length}</Size><ETag>"pq-1"</ETag></Contents></ListBucketResult>""");
                return;
            }
            if (listType == "2" && path == "/bkt-gcs/")
            {
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync($"""<ListBucketResult><IsTruncated>false</IsTruncated><Contents><Key>csv/events.csv.gz</Key><Size>{_csvGzData.Length}</Size><ETag>"gcs-gz-1"</ETag></Contents></ListBucketResult>""");
                return;
            }

            if (path == "/bkt-s3/nd/part1.ndjson")
            {
                await ServeS3Async(ctx, _ndjsonData, _s3ETag);
                return;
            }
            if (path == "/bkt-s3/nd/part2.ndjson")
            {
                await ServeS3Async(ctx, _ndjsonDataV2, "\"s3-v2\"");
                return;
            }
            if (path == "/bkt-s3-pq/pq/batch.parquet")
            {
                await ServeS3Async(ctx, _parquetData, "\"pq-1\"");
                return;
            }
            if (path == "/bkt-gcs/csv/events.csv.gz")
            {
                ctx.Response.Headers.ETag = "\"gcs-gz-1\"";
                ctx.Response.Headers["x-goog-generation"] = "7";
                ctx.Response.Headers["x-goog-metageneration"] = "1";
                ctx.Response.Headers["x-goog-stored-content-length"] = _csvGzData.Length.ToString();
                ctx.Response.Headers["x-goog-stored-content-encoding"] = "identity";
                await ServeBytesAsync(ctx, _csvGzData);
                return;
            }
            ctx.Response.StatusCode = 404;
        });
        await _objectServer.StartAsync();
        _endpoint = _objectServer.Urls.Single();
    }

    public async Task DisposeAsync()
    {
        await ClickHouseTestSupport.DeleteProjectsAsync(_projectA, _projectB);
        if (_objectServer is not null)
        {
            await _objectServer.DisposeAsync();
        }
    }

    [Fact]
    public async Task AutonomousPrefixPollerSyncsNdjsonGzipCsvAndMultiRowGroupParquetIntoClickHouseWithoutDuplicates()
    {
        await using Factory factory = new(_projectA, _projectB, _endpoint);
        using HttpClient client = factory.CreateClient();
        PrefixSyncCoordinator sync = factory.Services.GetRequiredService<PrefixSyncCoordinator>();

        // Poll initial S3 NDJSON (2 rows), S3 multi-row-group Parquet (2 rows -> 4 total for _projectA), and GCS gzipped CSV (1 row for _projectB).
        await sync.SyncDueSourcesAsync(DateTime.UtcNow, CancellationToken.None);

        for (int i = 0; i < 40; i++)
        {
            if (await ClickHouseTestSupport.CountAsync(_projectA) == 4
                && await ClickHouseTestSupport.CountAsync(_projectB) == 1)
            {
                break;
            }
            await Task.Delay(200);
        }
        Assert.Equal(4, await ClickHouseTestSupport.CountAsync(_projectA));
        Assert.Equal(1, await ClickHouseTestSupport.CountAsync(_projectB));

        // Repeat poll immediately via SyncSourceOnceAsync -> idempotent watermarks prevent any duplicate ClickHouse rows!
        await sync.SyncSourceOnceAsync("s3", "s3-nd", CancellationToken.None);
        await sync.SyncSourceOnceAsync("s3", "s3-pq", CancellationToken.None);
        await sync.SyncSourceOnceAsync("gcs", "gcs-csv-gz", CancellationToken.None);
        await Task.Delay(400);
        Assert.Equal(4, await ClickHouseTestSupport.CountAsync(_projectA));
        Assert.Equal(1, await ClickHouseTestSupport.CountAsync(_projectB));

        // New key added under S3 prefix -> incrementally imported without re-importing part1!
        _includeSecondS3Object = true;
        await sync.SyncSourceOnceAsync("s3", "s3-nd", CancellationToken.None);
        for (int i = 0; i < 30; i++)
        {
            if (await ClickHouseTestSupport.CountAsync(_projectA) == 5)
            {
                break;
            }
            await Task.Delay(200);
        }
        Assert.Equal(5, await ClickHouseTestSupport.CountAsync(_projectA));

        // Project-scoped object-sync status endpoint check.
        using HttpRequestMessage statusReqA = new(HttpMethod.Get, "/api/v1/telemetry/sources/object-sync");
        statusReqA.Headers.Add("X-Project-Key", "srv-a");
        using HttpResponseMessage statusRespA = await client.SendAsync(statusReqA);
        Assert.Equal(HttpStatusCode.OK, statusRespA.StatusCode);
        PrefixSyncStatusListResponse parsedA = JsonSerializer.Deserialize(
            await statusRespA.Content.ReadAsStringAsync(), TelemetryAotContext.Default.PrefixSyncStatusListResponse)!;
        Assert.Equal(2, parsedA.Sources.Length);
        Assert.All(parsedA.Sources, item => Assert.Equal(_projectA, item.ProjectId));
    }

    private static async Task ServeS3Async(HttpContext ctx, byte[] data, string etag)
    {
        ctx.Response.Headers.ETag = etag;
        ctx.Response.Headers["x-amz-version-id"] = "v1";
        await ServeBytesAsync(ctx, data);
    }

    private static async Task ServeBytesAsync(HttpContext ctx, byte[] data)
    {
        if (ctx.Request.Method == HttpMethods.Head)
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            return;
        }
        string rangeHeader = ctx.Request.Headers.Range.ToString();
        long start = 0;
        long end = data.Length - 1;
        if (rangeHeader.StartsWith("bytes=", StringComparison.Ordinal))
        {
            string[] parts = rangeHeader["bytes=".Length..].Split('-');
            start = long.Parse(parts[0]);
            if (parts.Length > 1 && parts[1].Length > 0) end = long.Parse(parts[1]);
        }
        int len = (int)(end - start + 1);
        ctx.Response.StatusCode = 206;
        ctx.Response.ContentLength = len;
        ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{data.Length}";
        await ctx.Response.Body.WriteAsync(data.AsMemory((int)start, len));
    }

    private sealed class Factory : TestWebApplicationFactory
    {
        private readonly string _directory;
        private readonly string _schemaFile;
        private readonly string? _prevSchema;

        public Factory(string projectA, string projectB, string endpoint)
        {
            _directory = Path.Combine(Path.GetTempPath(), $"nealytics_e15_wal_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            _schemaFile = _directory + ".schema.json";
            string gcsKey = Convert.ToBase64String(Enumerable.Repeat((byte)23, 32).ToArray());
            SourceMappingOptions tabMappingA = new()
            {
                Fields = new()
                {
                    ["projectId"] = new() { Default = projectA },
                    ["eventId"] = new() { Path = ["id"] },
                    ["timestamp"] = new() { Path = ["ts"] },
                    ["tenantId"] = new() { Path = ["ten"] },
                    ["sessionId"] = new() { Path = ["ses"] },
                    ["eventType"] = new() { Path = ["ev"] },
                },
            };
            SourceMappingOptions tabMappingB = new()
            {
                Fields = new()
                {
                    ["projectId"] = new() { Default = projectB },
                    ["eventId"] = new() { Path = ["id"] },
                    ["timestamp"] = new() { Path = ["ts"] },
                    ["tenantId"] = new() { Path = ["ten"] },
                    ["sessionId"] = new() { Path = ["ses"] },
                    ["eventType"] = new() { Path = ["ev"] },
                },
            };
            File.WriteAllText(_schemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = new()
                {
                    EnableImportJobs = true,
                    EnableNdjsonImport = true,
                    EnableCsvImport = true,
                    EnableParquetImport = true,
                    IngestionKeys =
                    [
                        new() { Key = "srv-a", Scope = "server", ProjectId = projectA },
                        new() { Key = "srv-b", Scope = "server", ProjectId = projectB },
                    ],
                    ProjectSchemas =
                    [
                        new() { ProjectId = projectA },
                        new() { ProjectId = projectB },
                    ],
                    CsvSourceMappings = new() { [projectB] = tabMappingB },
                    ParquetSourceMappings = new() { [projectA] = tabMappingA },
                    S3Sources =
                    [
                        new() { Name = "s3-nd", ProjectId = projectA, Endpoint = endpoint, Bucket = "bkt-s3", Region = "us-east-1", Prefix = "nd/", AccessKey = "ak", SecretKey = "sk", AllowInsecureHttp = true, AutoSyncIntervalSeconds = 3_600 },
                        new() { Name = "s3-pq", ProjectId = projectA, Endpoint = endpoint, Bucket = "bkt-s3-pq", Region = "us-east-1", Prefix = "pq/", AccessKey = "ak", SecretKey = "sk", AllowInsecureHttp = true, Format = "parquet", AutoSyncIntervalSeconds = 3_600 },
                    ],
                    GcsSources =
                    [
                        new() { Name = "gcs-csv-gz", ProjectId = projectB, Endpoint = endpoint, Bucket = "bkt-gcs", Prefix = "csv/", AccessKey = "ak", SecretKey = "sk", IdentityKey = gcsKey, AllowInsecureHttp = true, Format = "csv", Compression = "gzip", AutoSyncIntervalSeconds = 3_600 },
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
