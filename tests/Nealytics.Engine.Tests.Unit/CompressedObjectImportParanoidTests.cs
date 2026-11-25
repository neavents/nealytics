using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.GcsImport;
using Nealytics.Engine.Features.HttpImport;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.S3Import;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Networking;
using ZstdSharp;

namespace Nealytics.Engine.Tests.Unit;

public sealed class CompressedObjectImportParanoidTests
{
    [Fact]
    public void OptionsSourceValidationDigestsAndReloadGuardEnforceAllCompressionBoundaries()
    {
        TelemetryEngineOptions defaults = new();
        Assert.Equal(16_777_216, defaults.ImportMaxCompressedBytes);
        Assert.Equal(67_108_864, defaults.ImportMaxDecompressedBytes);
        Assert.Equal(32, defaults.ImportMaxDecompressionRatio);

        TelemetryEngineOptions minValid = new()
        {
            EnableNdjsonImport = true,
            ImportMaxCompressedBytes = 1_024,
            ImportMaxDecompressedBytes = 1_024,
            ImportMaxDecompressionRatio = 2,
        };
        ImportJobLimits minLimits = ImportJobLimits.Create(minValid);
        Assert.Equal(1_024, minLimits.MaxCompressedBytes);
        Assert.Equal(1_024, minLimits.MaxDecompressedBytes);
        Assert.Equal(2, minLimits.MaxDecompressionRatio);

        TelemetryEngineOptions maxValid = new()
        {
            EnableNdjsonImport = true,
            ImportMaxCompressedBytes = 67_108_864,
            ImportMaxDecompressedBytes = 268_435_456,
            ImportMaxDecompressionRatio = 256,
        };
        ImportJobLimits maxLimits = ImportJobLimits.Create(maxValid);
        Assert.Equal(67_108_864, maxLimits.MaxCompressedBytes);
        Assert.Equal(268_435_456, maxLimits.MaxDecompressedBytes);
        Assert.Equal(256, maxLimits.MaxDecompressionRatio);

        (int Comp, long Decomp, int Ratio)[] invalidLimits =
        [
            (1_023, 1_024, 32),
            (67_108_865, 67_108_865, 32),
            (4_096, 4_095, 32),
            (67_108_864, 268_435_457, 32),
            (4_096, 65_536, 1),
            (4_096, 65_536, 257),
        ];
        foreach ((int comp, long decomp, int ratio) in invalidLimits)
        {
            TelemetryEngineOptions bad = new()
            {
                EnableNdjsonImport = true,
                ImportMaxCompressedBytes = comp,
                ImportMaxDecompressedBytes = decomp,
                ImportMaxDecompressionRatio = ratio,
            };
            Assert.Throws<InvalidOperationException>(() => ImportJobLimits.Create(bad));
            Assert.Throws<InvalidOperationException>(() => ImportJobLimits.ValidateDecompressionOptions(bad));
        }

        string identityKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
        ProjectCatalog emptyCatalog = new(defaults, ProjectContext.Compile("default", defaults));

        TelemetryEngineOptions MakeWithSources(string format, string compression, bool enableParquet = false) => new()
        {
            EnableImportJobs = true,
            EnableNdjsonImport = format == "ndjson",
            EnableCsvImport = format == "csv",
            EnableParquetImport = enableParquet,
            CsvSourceMappings = format == "csv"
                ? new()
                {
                    ["default"] = new()
                    {
                        Fields = new()
                        {
                            ["projectId"] = new() { Default = "default" },
                            ["tenantId"] = new() { Path = ["t"] },
                            ["eventType"] = new() { Path = ["e"] },
                            ["timestamp"] = new() { Path = ["ts"] },
                            ["eventId"] = new() { Path = ["id"] },
                        },
                    },
                }
                : [],
            ParquetSourceMappings = enableParquet
                ? new()
                {
                    ["default"] = new()
                    {
                        Fields = new()
                        {
                            ["projectId"] = new() { Default = "default" },
                            ["tenantId"] = new() { Path = ["t"] },
                            ["eventType"] = new() { Path = ["e"] },
                            ["timestamp"] = new() { Path = ["ts"] },
                            ["eventId"] = new() { Path = ["id"] },
                        },
                    },
                }
                : [],
            HttpSources = [new() { Name = "h1", ProjectId = "default", Url = "https://example.test/obj", IdentityKey = identityKey, Format = format, Compression = compression }],
            S3Sources = [new() { Name = "s1", ProjectId = "default", Endpoint = "https://s3.example.test", Bucket = "bkt", Region = "us-east-1", AccessKey = "ak", SecretKey = "sk", Format = format, Compression = compression }],
            GcsSources = [new() { Name = "g1", ProjectId = "default", Endpoint = "https://storage.googleapis.com", Bucket = "bkt", AccessKey = "ak", SecretKey = "sk", IdentityKey = identityKey, Format = format, Compression = compression }],
        };

        foreach (string goodComp in new[] { "none", "gzip", "zstd" })
        {
            TelemetryEngineOptions validNdjson = MakeWithSources("ndjson", goodComp);
            TelemetryEngineOptions validCsv = MakeWithSources("csv", goodComp);
            using HttpSources hs = new(validNdjson, emptyCatalog);
            using GcsSources gs = new(validNdjson, emptyCatalog);
            S3Sources ss = new(validNdjson, emptyCatalog);
            Assert.Equal(1, hs.Count);
            Assert.Equal(1, gs.Count);
            Assert.Equal(1, ss.Count);
            using HttpSources hsCsv = new(validCsv, emptyCatalog);
            Assert.Equal(1, hsCsv.Count);
        }

        foreach (string badComp in new[] { "", "brotli", "deflate", "GZIP", "zst" })
        {
            TelemetryEngineOptions bad = MakeWithSources("ndjson", badComp);
            Assert.Throws<InvalidOperationException>(() => new HttpSources(bad, emptyCatalog));
            Assert.Throws<InvalidOperationException>(() => new GcsSources(bad, emptyCatalog));
            Assert.Throws<InvalidOperationException>(() => new S3Sources(bad, emptyCatalog));
        }

        TelemetryEngineOptions pqGz = MakeWithSources("parquet", "gzip", enableParquet: true);
        TelemetryEngineOptions pqZst = MakeWithSources("parquet", "zstd", enableParquet: true);
        Assert.Throws<InvalidOperationException>(() => new HttpSources(pqGz, emptyCatalog));
        Assert.Throws<InvalidOperationException>(() => new GcsSources(pqGz, emptyCatalog));
        Assert.Throws<InvalidOperationException>(() => new S3Sources(pqZst, emptyCatalog));

        using HttpSources httpPlain = new(MakeWithSources("ndjson", "none"), emptyCatalog);
        using HttpSources httpGz = new(MakeWithSources("ndjson", "gzip"), emptyCatalog);
        Assert.NotEqual(
            httpPlain.Find("h1", "default")!.Identity("\"etag1\"", 100),
            httpGz.Find("h1", "default")!.Identity("\"etag1\"", 100));

        using GcsSources gcsPlain = new(MakeWithSources("ndjson", "none"), emptyCatalog);
        using GcsSources gcsZst = new(MakeWithSources("ndjson", "zstd"), emptyCatalog);
        Assert.NotEqual(
            gcsPlain.Find("g1", "default")!.Identity("k", 1, 1, "\"etag1\"", 100),
            gcsZst.Find("g1", "default")!.Identity("k", 1, 1, "\"etag1\"", 100));

        S3Sources s3Plain = new(MakeWithSources("ndjson", "none"), emptyCatalog);
        S3Sources s3Gz = new(MakeWithSources("ndjson", "gzip"), emptyCatalog);
        Assert.NotEqual(
            S3ObjectSnapshot.Identity(s3Plain.Find("s1", "default")!, "k", null, "\"etag1\"", 100),
            S3ObjectSnapshot.Identity(s3Gz.Find("s1", "default")!, "k", null, "\"etag1\"", 100));

        StorageSchema schema = ProjectSchemaUnion.Compile(defaults, ProjectContext.Compile("default", defaults), []);
        TelemetryEngineOptions changed = new()
        {
            ImportMaxCompressedBytes = 8_192,
            ImportMaxDecompressedBytes = 32_768,
            ImportMaxDecompressionRatio = 16,
            HttpSources = MakeWithSources("ndjson", "gzip").HttpSources,
            GcsSources = MakeWithSources("ndjson", "gzip").GcsSources,
            S3Sources = MakeWithSources("ndjson", "zstd").S3Sources,
        };
        IReadOnlyList<string> reasons = ReloadCompatibilityGuard.Check(MakeWithSources("ndjson", "none"), schema, changed, schema);
        Assert.Contains("topology:ImportMaxCompressedBytes", reasons);
        Assert.Contains("topology:ImportMaxDecompressedBytes", reasons);
        Assert.Contains("topology:ImportMaxDecompressionRatio", reasons);
        Assert.Contains("topology:HttpSources", reasons);
        Assert.Contains("topology:GcsSources", reasons);
        Assert.Contains("topology:S3Sources", reasons);

        // Offline --validate-config rejects out-of-range decompression bounds.
        StringWriter outW = new();
        StringWriter errW = new();
        bool ran = ConfigurationValidationRunner.TryRun(
            ["--validate-config"],
            AppContext.BaseDirectory,
            new Dictionary<string, string?> { ["TelemetryEngine:ImportMaxDecompressionRatio"] = "999" },
            outW,
            errW,
            out int exitCode);
        Assert.True(ran);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task BoundedDecompressionStreamAndPumpEnforceZipAndZstdBombsExactBoundsAndTruncation()
    {
        Assert.Throws<ArgumentNullException>(() => new BoundedDecompressionStream(null!, "gzip", 1024, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedDecompressionStream(new MemoryStream(), "gzip", 0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedDecompressionStream(new MemoryStream(), "gzip", 1024, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedDecompressionStream(new MemoryStream(), "lz4", 1024, 10));

        byte[] samplePayload = Encoding.UTF8.GetBytes("{\"a\":1}\n{\"a\":2}\n");
        byte[] gzSingle = CompressGzip(samplePayload);
        byte[] gzConcat = [.. CompressGzip("{\"a\":1}\n"u8.ToArray()), .. CompressGzip("{\"a\":2}\n"u8.ToArray())];
        byte[] zstSingle = CompressZstd(samplePayload);

        using (BoundedDecompressionStream syncStream = new(new MemoryStream(gzSingle), "gzip", 1024, 32))
        {
            Assert.True(syncStream.CanRead);
            Assert.False(syncStream.CanSeek);
            Assert.False(syncStream.CanWrite);
            Assert.Throws<NotSupportedException>(() => _ = syncStream.Length);
            Assert.Throws<NotSupportedException>(() => syncStream.Position = 1);
            Assert.Throws<NotSupportedException>(() => syncStream.Flush());
            Assert.Throws<NotSupportedException>(() => syncStream.Seek(0, SeekOrigin.Begin));
            Assert.Throws<NotSupportedException>(() => syncStream.SetLength(1));
            Assert.Throws<NotSupportedException>(() => syncStream.Write(new byte[1], 0, 1));

            byte[] outBuf = new byte[64];
            int total = 0;
            int n;
            while ((n = syncStream.Read(outBuf, total, outBuf.Length - total)) > 0)
            {
                total += n;
            }
            Assert.Equal(samplePayload, outBuf.AsSpan(0, total).ToArray());
            Assert.Equal(samplePayload.Length, syncStream.Position);
            Assert.Equal(gzSingle.Length, syncStream.CompressedBytesRead);
        }

        // Exact maxDecompressedBytes boundary passes; max - 1 trips DecompressionLimitException!
        string roundtripConcat = await CompressedStreamPump.RunAsync(
            gzConcat, "gzip", samplePayload.Length, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None);
        Assert.Equal("{\"a\":1}\n{\"a\":2}\n", roundtripConcat);

        string roundtripZst = await CompressedStreamPump.RunAsync(
            zstSingle, "zstd", samplePayload.Length, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None);
        Assert.Equal("{\"a\":1}\n{\"a\":2}\n", roundtripZst);

        await Assert.ThrowsAsync<DecompressionLimitException>(() => CompressedStreamPump.RunAsync(
            zstSingle, "zstd", samplePayload.Length - 1, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None));

        // 2 MB zero-byte bombs: ratio limit (32x) & hard cap trip DecompressionLimitException without allocating 2 MB!
        byte[] twoMbZeros = new byte[2 * 1024 * 1024];
        byte[] gzBomb = CompressGzip(twoMbZeros);
        byte[] zstBomb = CompressZstd(twoMbZeros);
        Assert.True(gzBomb.Length < 10_000);
        Assert.True(zstBomb.Length < 4_096);

        await Assert.ThrowsAsync<DecompressionLimitException>(() => CompressedStreamPump.RunAsync(
            gzBomb, "gzip", 67_108_864, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None));
        await Assert.ThrowsAsync<DecompressionLimitException>(() => CompressedStreamPump.RunAsync(
            zstBomb, "zstd", 67_108_864, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None));

        // Truncated & corrupt streams throw InvalidDataException("invalid_compressed_stream").
        await Assert.ThrowsAsync<InvalidDataException>(() => CompressedStreamPump.RunAsync(
            gzSingle.AsMemory(0, gzSingle.Length / 2), "gzip", 65_536, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => CompressedStreamPump.RunAsync(
            zstSingle.AsMemory(0, zstSingle.Length / 2), "zstd", 65_536, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => CompressedStreamPump.RunAsync(
            "not-compressed-at-all"u8.ToArray(), "zstd", 65_536, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None));
    }

    [Fact]
    public async Task CompressedObjectImportEndpointsHandleGzipZstdBombsCorruptionRetriesAndIsolation()
    {
        string nowIso = DateTime.UtcNow.AddMinutes(-2).ToString("O");
        string ndjsonBody = string.Join('\n',
            $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{nowIso}}","projectId":"proj-a","tenantId":"t1","eventType":"buy","country":"US"}""",
            $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{nowIso}}","projectId":"proj-a","tenantId":"t1","eventType":"buy","country":"CA"}""") + "\n";
        string csvBody = string.Join('\n',
            "ten,ev,ts,id",
            $"t1,buy,{nowIso},{Guid.NewGuid():D}",
            $"t1,buy,{nowIso},{Guid.NewGuid():D}") + "\n";

        byte[] gzNdjson = CompressGzip(Encoding.UTF8.GetBytes(ndjsonBody));
        byte[] zstNdjson = CompressZstd(Encoding.UTF8.GetBytes(ndjsonBody));
        byte[] gzCsv = CompressGzip(Encoding.UTF8.GetBytes(csvBody));
        byte[] zstCsv = CompressZstd(Encoding.UTF8.GetBytes(csvBody));
        byte[] zstBomb = CompressZstd(new byte[1024 * 1024]);
        byte[] corrupt = "bad-compressed-bytes"u8.ToArray();
        byte[] tooBigCompressed = new byte[4_097];

        Dictionary<string, byte[]> hosted = new(StringComparer.Ordinal)
        {
            ["/a.ndjson.gz"] = gzNdjson,
            ["/a.ndjson.zst"] = zstNdjson,
            ["/a.csv.gz"] = gzCsv,
            ["/a.csv.zst"] = zstCsv,
            ["/bomb.zst"] = zstBomb,
            ["/corrupt.zst"] = corrupt,
            ["/empty.gz"] = [],
            ["/big.gz"] = tooBigCompressed,
        };

        WebApplicationBuilder originBuilder = WebApplication.CreateSlimBuilder();
        originBuilder.Logging.ClearProviders();
        originBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using WebApplication origin = originBuilder.Build();
        origin.MapMethods("/{name}", ["HEAD", "GET"], (string name, HttpContext ctx) =>
        {
            if (!hosted.TryGetValue("/" + name, out byte[]? payload))
            {
                return Results.NotFound();
            }
            ctx.Response.Headers.ETag = "\"tag-1\"";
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
        await origin.StartAsync();
        string baseUrl = origin.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        await using CompressedWebFactory factory = new(baseUrl);
        using HttpClient client = factory.CreateClient();

        // 1. Valid .ndjson.gz, .ndjson.zst, .csv.gz, .csv.zst full roundtrips + idempotent replay + offset != 0 rejection!
        foreach ((string srcName, int expectedRows) in new[]
        {
            ("http-nd-gz", 2),
            ("http-nd-zst", 2),
            ("http-csv-gz", 2),
            ("http-csv-zst", 2),
        })
        {
            using HttpRequestMessage inspectReq = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{srcName}/inspect");
            inspectReq.Headers.Add("X-Project-Key", "k-a");
            using HttpResponseMessage inspectResp = await client.SendAsync(inspectReq);
            Assert.Equal(HttpStatusCode.OK, inspectResp.StatusCode);
            string snapJson = await inspectResp.Content.ReadAsStringAsync();

            Guid jobId = Guid.NewGuid();
            Guid chunkId = Guid.NewGuid();

            // Non-zero offset on compressed source rejected with 400 invalid_object_request.
            using (HttpRequestMessage badOffset = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{srcName}/jobs/{jobId}/chunks/{chunkId}?offset=1"))
            {
                badOffset.Headers.Add("X-Project-Key", "k-a");
                badOffset.Content = new StringContent(snapJson, Encoding.UTF8, "application/json");
                using HttpResponseMessage badResp = await client.SendAsync(badOffset);
                Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
            }

            using HttpRequestMessage runReq = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{srcName}/jobs/{jobId}/chunks/{chunkId}?offset=0");
            runReq.Headers.Add("X-Project-Key", "k-a");
            runReq.Content = new StringContent(snapJson, Encoding.UTF8, "application/json");
            using HttpResponseMessage runResp = await client.SendAsync(runReq);
            string firstJson = await runResp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Accepted, runResp.StatusCode);
            using JsonDocument jobDoc = JsonDocument.Parse(firstJson);
            Assert.Equal("complete", jobDoc.RootElement.GetProperty("state").GetString());
            Assert.Equal(expectedRows, jobDoc.RootElement.GetProperty("acceptedRecords").GetInt32());

            // Idempotent chunk replay returns identical 202 response without double-ingesting!
            using HttpRequestMessage replayReq = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{srcName}/jobs/{jobId}/chunks/{chunkId}?offset=0");
            replayReq.Headers.Add("X-Project-Key", "k-a");
            replayReq.Content = new StringContent(snapJson, Encoding.UTF8, "application/json");
            using HttpResponseMessage replayResp = await client.SendAsync(replayReq);
            Assert.Equal(HttpStatusCode.Accepted, replayResp.StatusCode);
            Assert.Equal(firstJson, await replayResp.Content.ReadAsStringAsync());

            // Cross-project isolation: key for Project B gets 404 for Project A source and Project A job.
            using HttpRequestMessage isoSource = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{srcName}/inspect");
            isoSource.Headers.Add("X-Project-Key", "k-b");
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(isoSource)).StatusCode);

            using HttpRequestMessage isoJob = new(HttpMethod.Get, $"/api/v1/telemetry/import/jobs/{jobId}");
            isoJob.Headers.Add("X-Project-Key", "k-b");
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(isoJob)).StatusCode);
        }

        // 2. Zip bomb -> 422 decompression_limit_exceeded ("rejected"); corrupt -> 422 invalid_compressed_stream;
        //    empty -> 422 invalid_compressed_stream; oversized -> 413 compressed_object_too_large!
        async Task<(HttpStatusCode Status, string Body)> RunSingleAsync(string srcName)
        {
            using HttpRequestMessage inspectReq = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{srcName}/inspect");
            inspectReq.Headers.Add("X-Project-Key", "k-a");
            using HttpResponseMessage inspectResp = await client.SendAsync(inspectReq);
            Assert.Equal(HttpStatusCode.OK, inspectResp.StatusCode);
            string snapJson = await inspectResp.Content.ReadAsStringAsync();

            Guid jobId = Guid.NewGuid();
            Guid chunkId = Guid.NewGuid();
            using HttpRequestMessage runReq = new(HttpMethod.Post, $"/api/v1/telemetry/import/http/{srcName}/jobs/{jobId}/chunks/{chunkId}?offset=0");
            runReq.Headers.Add("X-Project-Key", "k-a");
            runReq.Content = new StringContent(snapJson, Encoding.UTF8, "application/json");
            using HttpResponseMessage runResp = await client.SendAsync(runReq);
            return (runResp.StatusCode, await runResp.Content.ReadAsStringAsync());
        }

        (HttpStatusCode bombStatus, string bombBody) = await RunSingleAsync("http-bomb-zst");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bombStatus);
        Assert.Contains("decompression_limit_exceeded", bombBody, StringComparison.Ordinal);

        (HttpStatusCode badStatus, string badBody) = await RunSingleAsync("http-corrupt-zst");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badStatus);
        Assert.Contains("invalid_compressed_stream", badBody, StringComparison.Ordinal);

        (HttpStatusCode emptyStatus, string emptyBody) = await RunSingleAsync("http-empty-gz");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, emptyStatus);
        Assert.Contains("invalid_compressed_stream", emptyBody, StringComparison.Ordinal);

        (HttpStatusCode bigStatus, string bigBody) = await RunSingleAsync("http-big-gz");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigStatus);
        Assert.Contains("compressed_object_too_large", bigBody, StringComparison.Ordinal);
    }

    private static async Task<string> DrainToStringAsync(System.IO.Pipelines.PipeReader reader)
    {
        MemoryStream ms = new();
        while (true)
        {
            System.IO.Pipelines.ReadResult result = await reader.ReadAsync();
            foreach (ReadOnlyMemory<byte> seg in result.Buffer)
            {
                ms.Write(seg.Span);
            }
            reader.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
            {
                break;
            }
        }
        await reader.CompleteAsync();
        return Encoding.UTF8.GetString(ms.ToArray());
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

    private sealed class CompressedWebFactory(string baseUrl) : NoDatabaseWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            string idKey = Convert.ToBase64String(Enumerable.Repeat((byte)21, 32).ToArray());
            builder.UseSetting("TelemetryEngine:EnableImportJobs", "true");
            builder.UseSetting("TelemetryEngine:EnableNdjsonImport", "true");
            builder.UseSetting("TelemetryEngine:EnableCsvImport", "true");
            builder.UseSetting("TelemetryEngine:ImportMaxCompressedBytes", "4096");
            builder.UseSetting("TelemetryEngine:ImportMaxDecompressedBytes", "131072");
            builder.UseSetting("TelemetryEngine:ImportMaxDecompressionRatio", "32");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:1:ProjectId", "proj-b");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Key", "k-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Key", "k-b");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:ProjectId", "proj-b");
            builder.UseSetting("TelemetryEngine:CsvSourceMappings:proj-a:Fields:projectId:Default", "proj-a");
            builder.UseSetting("TelemetryEngine:CsvSourceMappings:proj-a:Fields:tenantId:Path:0", "ten");
            builder.UseSetting("TelemetryEngine:CsvSourceMappings:proj-a:Fields:eventType:Path:0", "ev");
            builder.UseSetting("TelemetryEngine:CsvSourceMappings:proj-a:Fields:timestamp:Path:0", "ts");
            builder.UseSetting("TelemetryEngine:CsvSourceMappings:proj-a:Fields:eventId:Path:0", "id");

            (string Name, string Path, string Format, string Compression)[] sources =
            [
                ("http-nd-gz", "/a.ndjson.gz", "ndjson", "gzip"),
                ("http-nd-zst", "/a.ndjson.zst", "ndjson", "zstd"),
                ("http-csv-gz", "/a.csv.gz", "csv", "gzip"),
                ("http-csv-zst", "/a.csv.zst", "csv", "zstd"),
                ("http-bomb-zst", "/bomb.zst", "ndjson", "zstd"),
                ("http-corrupt-zst", "/corrupt.zst", "ndjson", "zstd"),
                ("http-empty-gz", "/empty.gz", "ndjson", "gzip"),
                ("http-big-gz", "/big.gz", "ndjson", "gzip"),
            ];
            for (int i = 0; i < sources.Length; i++)
            {
                string p = $"TelemetryEngine:HttpSources:{i}";
                builder.UseSetting($"{p}:Name", sources[i].Name);
                builder.UseSetting($"{p}:ProjectId", "proj-a");
                builder.UseSetting($"{p}:Url", baseUrl + sources[i].Path);
                builder.UseSetting($"{p}:IdentityKey", idKey);
                builder.UseSetting($"{p}:AllowInsecureHttp", "true");
                builder.UseSetting($"{p}:Format", sources[i].Format);
                builder.UseSetting($"{p}:Compression", sources[i].Compression);
            }
        }
    }

    [Fact]
    public async Task MinimumBoundariesGraceThresholdCrcFlipDisposalAndS3GcsCompressedCoordinatorsAreExact()
    {
        byte[] single = CompressGzip("{\"a\":1}\n{\"a\":2}\n"u8.ToArray());

        // Minimum valid bounds: maxDecompressedBytes = 1, maxDecompressionRatio = 2.
        using (BoundedDecompressionStream minStream = new(new MemoryStream(single), "gzip", 1, 2))
        {
            Assert.Throws<DecompressionLimitException>(() => minStream.Read(new byte[16], 0, 16));
        }
        await using (BoundedDecompressionStream asyncDisposed = new(new MemoryStream(single), "gzip", 64, 2))
        {
            await asyncDisposed.DisposeAsync();
            Assert.Throws<ObjectDisposedException>(() => asyncDisposed.Read(new byte[8], 0, 8));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            {
                int r = await asyncDisposed.ReadAsync(new byte[8]);
                Assert.True(r >= 0);
            });
        }

        // Exact RatioGraceBytes (65_536) passes while 65_537 bytes > ratio*compressed trips DecompressionLimitException!
        byte[] exactGraceGz = CompressGzip(new byte[BoundedDecompressionStream.RatioGraceBytes]);
        byte[] gracePlusOneGz = CompressGzip(new byte[BoundedDecompressionStream.RatioGraceBytes + 1]);
        long okBytes = await CompressedStreamPump.RunAsync(
            exactGraceGz, "gzip", BoundedDecompressionStream.RatioGraceBytes, 32,
            async reader =>
            {
                long count = 0;
                while (true)
                {
                    System.IO.Pipelines.ReadResult r = await reader.ReadAsync();
                    count += r.Buffer.Length;
                    reader.AdvanceTo(r.Buffer.End);
                    if (r.IsCompleted) break;
                }
                return count;
            }, CancellationToken.None);
        Assert.Equal(BoundedDecompressionStream.RatioGraceBytes, okBytes);
        await Assert.ThrowsAsync<DecompressionLimitException>(() => CompressedStreamPump.RunAsync(
            gracePlusOneGz, "gzip", 1_048_576, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None));

        // >=20 byte truncated gzip & CRC32 bit flip in single-member trailer trigger ValidateGzipTrailer!
        byte[] largerPayload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"k\":\"value\"}\n", 40)));
        byte[] largerGz = CompressGzip(largerPayload);
        Assert.True(largerGz.Length > 30);
        await Assert.ThrowsAsync<InvalidDataException>(() => CompressedStreamPump.RunAsync(
            largerGz.AsMemory(0, largerGz.Length - 2), "gzip", 65_536, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None));

        byte[] crcFlipped = (byte[])largerGz.Clone();
        crcFlipped[^6] ^= 0xFF;
        await Assert.ThrowsAsync<InvalidDataException>(() => CompressedStreamPump.RunAsync(
            crcFlipped, "gzip", 65_536, 32,
            async reader => await DrainToStringAsync(reader), CancellationToken.None));

        // Direct ImportJobState & Coordinator compressed boundaries + S3 & GCS compressed coordinator end-to-end!
        ImportJobState badStateCompression = new(
            1, Guid.NewGuid(), "p", new('A', 64), 100, new('B', 64), "ready",
            100, 1, Guid.NewGuid(), 0, 100, new('C', 64), new NdjsonImportResponse(1, 100, null))
        {
            Compression = "brotli",
        };
        Assert.Throws<InvalidDataException>(() => badStateCompression.Validate());
        ImportJobState badPqComp = badStateCompression with { Format = "parquet", Compression = "gzip", CsvHeader = null };
        Assert.Throws<InvalidDataException>(() => badPqComp.Validate());

        string nowIso = DateTime.UtcNow.AddMinutes(-2).ToString("O");
        string ndBody = $$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{nowIso}}","projectId":"default","tenantId":"t1","eventType":"buy"}""" + "\n";
        byte[] gzNd = CompressGzip(Encoding.UTF8.GetBytes(ndBody));
        byte[] zstNd = CompressZstd(Encoding.UTF8.GetBytes(ndBody));

        using FakeRangeHttpHandler handler = new(new()
        {
            ["/bkt/obj.ndjson.gz"] = gzNd,
            ["/bkt/obj.ndjson.zst"] = zstNd,
        });

        string dir = Path.Combine(Path.GetTempPath(), "nealytics-s3gcs-comp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string idKey = Convert.ToBase64String(Enumerable.Repeat((byte)33, 32).ToArray());
            TelemetryEngineOptions opts = new()
            {
                EnableImportJobs = true,
                EnableNdjsonImport = true,
                S3Sources = [new() { Name = "s3gz", ProjectId = "default", Endpoint = "https://s3.example.test", Bucket = "bkt", Region = "us-east-1", AccessKey = "ak", SecretKey = "sk", Compression = "gzip" }],
                GcsSources = [new() { Name = "gcsz", ProjectId = "default", Endpoint = "https://storage.googleapis.com", Bucket = "bkt", AccessKey = "ak", SecretKey = "sk", IdentityKey = idKey, Compression = "zstd" }],
            };
            ProjectCatalog catalog = new(opts, ProjectContext.Compile("default", opts));
            ImportJobLimits limits = ImportJobLimits.Create(opts);
            NdjsonImportLimits inputLimits = NdjsonImportLimits.Create(opts);
            using ImportJobJournal journal = new(dir);
            using ImportJobStore store = new(journal, limits.Jobs);
            using ImportJobCoordinator coordinator = new(store, new ImportJobContracts(opts, catalog, limits), limits);

            S3Sources s3Sources = new(opts, catalog);
            using S3ObjectClient s3Client = new(limits, inputLimits, handler);
            using S3ImportCoordinator s3Coord = new(s3Client, coordinator, store, limits);
            S3Source s3Src = s3Sources.Find("s3gz", "default")!;
            S3ObjectSnapshot s3Snap = await s3Coord.InspectAsync(s3Src, new("obj.ndjson.gz", null), CancellationToken.None);
            ImportJobResult s3Res = await s3Coord.AppendAsync(
                s3Src, s3Snap, Guid.NewGuid(), Guid.NewGuid(), 0,
                _ => Task.FromResult(new NdjsonImportResponse(1, ndBody.Length, null)), CancellationToken.None);
            Assert.Equal(202, s3Res.StatusCode);
            Assert.Equal("complete", s3Res.Job!.State);

            using GcsSources gcsSources = new(opts, catalog);
            using GcsObjectClient gcsClient = new(limits, inputLimits, handler);
            using GcsImportCoordinator gcsCoord = new(gcsClient, coordinator, store, limits);
            GcsSource gcsSrc = gcsSources.Find("gcsz", "default")!;
            GcsObjectSnapshot gcsSnap = await gcsCoord.InspectAsync(gcsSrc, new("obj.ndjson.zst", 1), CancellationToken.None);
            ImportJobResult gcsRes = await gcsCoord.AppendAsync(
                gcsSrc, gcsSnap, Guid.NewGuid(), Guid.NewGuid(), 0,
                _ => Task.FromResult(new NdjsonImportResponse(1, ndBody.Length, null)), CancellationToken.None);
            Assert.Equal(202, gcsRes.StatusCode);
            Assert.Equal("complete", gcsRes.Job!.State);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private sealed class FakeRangeHttpHandler(Dictionary<string, byte[]> objects) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (!objects.TryGetValue(path, out byte[]? payload))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            HttpResponseMessage resp = new(request.Method == HttpMethod.Head ? HttpStatusCode.OK : HttpStatusCode.PartialContent);
            resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"fake-1\"");
            resp.Headers.TryAddWithoutValidation("x-goog-generation", "1");
            resp.Headers.TryAddWithoutValidation("x-goog-metageneration", "1");
            resp.Headers.TryAddWithoutValidation("x-goog-stored-content-encoding", "identity");
            resp.Headers.TryAddWithoutValidation("x-goog-stored-content-length", payload.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (request.Method == HttpMethod.Head)
            {
                resp.Content = new ByteArrayContent([]);
                resp.Content.Headers.ContentLength = payload.Length;
                return Task.FromResult(resp);
            }
            string range = request.Headers.Range!.ToString()[6..];
            string[] parts = range.Split('-');
            int start = int.Parse(parts[0]);
            int end = string.IsNullOrEmpty(parts[1]) ? payload.Length - 1 : int.Parse(parts[1]);
            int count = end - start + 1;
            resp.Content = new ByteArrayContent(payload.AsSpan(start, count).ToArray());
            resp.Content.Headers.ContentLength = count;
            resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start, end, payload.Length);
            return Task.FromResult(resp);
        }
    }
}
