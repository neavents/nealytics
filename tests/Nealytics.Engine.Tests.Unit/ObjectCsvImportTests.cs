using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nealytics.Engine.Features.GcsImport;
using Nealytics.Engine.Features.HttpImport;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.S3Import;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;
using static Nealytics.Engine.Tests.Unit.S3TransportTestSupport;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class ObjectCsvImportTests
{
    [Fact]
    public void SourcesValidateFormatFlagsAndMappingsUniformlyAcrossAdapters()
    {
        // CSV source requires EnableCsvImport and CsvSourceMappings[projectId]; CSV-only host accepts CSV and rejects NDJSON sources.
        static SourceMappingOptions Mapping() => CsvMapping();

        // Valid CSV-only hosts (EnableNdjsonImport = false, EnableCsvImport = true)
        var s3Csv = S3TestSupport.Options();
        s3Csv.Format = "csv";
        _ = new S3Sources(CsvOnlyOptions(o => o.S3Sources = [s3Csv]), Projects(CsvOnlyOptions()));
        var httpCsv = HttpObjectTestSupport.Options();
        httpCsv.Format = "csv";
        using (var _ = HttpObjectTestSupport.Catalog(httpCsv, o =>
        {
            o.EnableNdjsonImport = false;
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = Mapping();
        }))
        {
        }
        var gcsCsv = GcsTestSupport.Options();
        gcsCsv.Format = "csv";
        using (var _ = GcsTestSupport.Catalog(gcsCsv, o =>
        {
            o.EnableNdjsonImport = false;
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = Mapping();
        }))
        {
        }

        // Reject NDJSON sources when EnableNdjsonImport = false even if EnableCsvImport = true.
        Assert.Throws<InvalidOperationException>(() =>
            new S3Sources(CsvOnlyOptions(o => o.S3Sources = [S3TestSupport.Options()]), Projects(CsvOnlyOptions())));
        Assert.Throws<InvalidOperationException>(() =>
            HttpObjectTestSupport.Catalog(HttpObjectTestSupport.Options(), o =>
            {
                o.EnableNdjsonImport = false;
                o.EnableCsvImport = true;
                o.CsvSourceMappings["p"] = Mapping();
            }));
        Assert.Throws<InvalidOperationException>(() =>
            GcsTestSupport.Catalog(GcsTestSupport.Options(), o =>
            {
                o.EnableNdjsonImport = false;
                o.EnableCsvImport = true;
                o.CsvSourceMappings["p"] = Mapping();
            }));

        // Reject CSV sources when EnableCsvImport = false.
        Assert.Throws<InvalidOperationException>(() => S3TestSupport.Catalog(s3Csv));
        Assert.Throws<InvalidOperationException>(() => HttpObjectTestSupport.Catalog(httpCsv));
        Assert.Throws<InvalidOperationException>(() => GcsTestSupport.Catalog(gcsCsv));

        // Reject CSV sources when CsvSourceMappings lacks the project mapping.
        Assert.Throws<InvalidOperationException>(() => S3TestSupport.Catalog(s3Csv, o => o.EnableCsvImport = true));
        Assert.Throws<InvalidOperationException>(() => HttpObjectTestSupport.Catalog(httpCsv, o => o.EnableCsvImport = true));
        Assert.Throws<InvalidOperationException>(() => GcsTestSupport.Catalog(gcsCsv, o => o.EnableCsvImport = true));

        // Reject unknown format and reject all sources when both EnableNdjsonImport and EnableCsvImport are disabled.
        var badS3 = S3TestSupport.Options();
        badS3.Format = "parquet";
        Assert.Throws<InvalidOperationException>(() => S3TestSupport.Catalog(badS3, o =>
        {
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = Mapping();
        }));
        Assert.Throws<InvalidOperationException>(() => S3TestSupport.Catalog(s3Csv, o => o.EnableNdjsonImport = false));

        var badHttp = HttpObjectTestSupport.Options();
        badHttp.Format = "parquet";
        Assert.Throws<InvalidOperationException>(() => HttpObjectTestSupport.Catalog(badHttp, o =>
        {
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = Mapping();
        }));
        Assert.Throws<InvalidOperationException>(() => HttpObjectTestSupport.Catalog(httpCsv, o => o.EnableNdjsonImport = false));

        var badGcs = GcsTestSupport.Options();
        badGcs.Format = "parquet";
        Assert.Throws<InvalidOperationException>(() => GcsTestSupport.Catalog(badGcs, o =>
        {
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = Mapping();
        }));
        Assert.Throws<InvalidOperationException>(() => GcsTestSupport.Catalog(gcsCsv, o => o.EnableNdjsonImport = false));
    }

    [Fact]
    public void SnapshotAndSourceIdentitiesSeparateCsvAndNdjsonFormats()
    {
        var s3Ndjson = S3TestSupport.Source();
        var s3CsvOpt = S3TestSupport.Options();
        s3CsvOpt.Format = "csv";
        var s3Csv = S3TestSupport.Catalog(s3CsvOpt, o =>
        {
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = CsvMapping();
        }).Find("source", "p")!;
        Assert.NotEqual(
            S3ObjectSnapshot.Identity(s3Ndjson, "events/f", "v1", "\"tag\"", 128),
            S3ObjectSnapshot.Identity(s3Csv, "events/f", "v1", "\"tag\"", 128));

        var httpNdjsonOpt = HttpObjectTestSupport.Options();
        using var httpNdjsonCat = HttpObjectTestSupport.Catalog(httpNdjsonOpt);
        var httpCsvOpt = HttpObjectTestSupport.Options();
        httpCsvOpt.Format = "csv";
        using var httpCsvCat = HttpObjectTestSupport.Catalog(httpCsvOpt, o =>
        {
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = CsvMapping();
        });
        Assert.NotEqual(
            httpNdjsonCat.Find("source", "p")!.Identity("\"tag\"", 128),
            httpCsvCat.Find("source", "p")!.Identity("\"tag\"", 128));

        var gcsNdjsonOpt = GcsTestSupport.Options();
        using var gcsNdjsonCat = GcsTestSupport.Catalog(gcsNdjsonOpt);
        var gcsCsvOpt = GcsTestSupport.Options();
        gcsCsvOpt.Format = "csv";
        using var gcsCsvCat = GcsTestSupport.Catalog(gcsCsvOpt, o =>
        {
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = CsvMapping();
        });
        Assert.NotEqual(
            gcsNdjsonCat.Find("source", "p")!.Identity("events/f", 17, 3, "\"tag\"", 128),
            gcsCsvCat.Find("source", "p")!.Identity("events/f", 17, 3, "\"tag\"", 128));
    }

    [Fact]
    public async Task ObjectClientsFrameCsvRangesAndRejectOversizedRecordsUniformly()
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        string first = "id,tenant\n1,\"a\nb\"\n";
        string second = "2,ok\n";
        byte[] allBytes = [.. bom, .. Encoding.UTF8.GetBytes(first + second)];
        int firstLen = bom.Length + Encoding.UTF8.GetByteCount(first);

        // S3 CSV read + exact retry + oversized 413
        var s3Opt = S3TestSupport.Options();
        s3Opt.Format = "csv";
        var s3Source = S3TestSupport.Catalog(s3Opt, o =>
        {
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = CsvMapping();
        }).Find("source", "p")!;
        var s3Snapshot = new S3ObjectSnapshot("events/f.csv", "v1", "\"tag\"", allBytes.Length,
            S3ObjectSnapshot.Identity(s3Source, "events/f.csv", "v1", "\"tag\"", allBytes.Length));
        using (var s3Client = Client(new Handler(req =>
        {
            var range = Assert.Single(req.Headers.Range!.Ranges);
            int from = (int)range.From!.Value;
            int count = (int)(range.To!.Value - from + 1);
            return BytesResponse(allBytes, from, count, version: "v1");
        }), bytes: allBytes.Length, records: 1))
        {
            using var chunk0 = await s3Client.ReadChunkAsync(s3Source, s3Snapshot, 0, null, CancellationToken.None);
            Assert.Equal(firstLen, chunk0.Bytes.Length);
            using var retry = await s3Client.ReadChunkAsync(s3Source, s3Snapshot, 0, firstLen + 2, CancellationToken.None);
            Assert.Equal(firstLen + 2, retry.Bytes.Length);
        }
        using (var tinyS3 = Client(new Handler(_ => BytesResponse(allBytes, 0, 8, version: "v1")), bytes: 8, records: 1))
        {
            var err = await Assert.ThrowsAsync<S3ImportException>(() =>
                tinyS3.ReadChunkAsync(s3Source, s3Snapshot, 0, null, CancellationToken.None));
            Assert.Equal(413, err.StatusCode);
            Assert.Equal("source_record_too_large", err.Error);
        }

        // HTTP CSV read + oversized 413
        var httpOpt = HttpObjectTestSupport.Options();
        httpOpt.Format = "csv";
        using var httpCat = HttpObjectTestSupport.Catalog(httpOpt, o =>
        {
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = CsvMapping();
        });
        var httpSource = httpCat.Find("source", "p")!;
        var httpSnapshot = HttpObjectTestSupport.Snapshot(httpSource, allBytes.Length);
        using (var httpClient = HttpObjectTestSupport.Client(new Handler(req =>
        {
            var range = Assert.Single(req.Headers.Range!.Ranges);
            int from = (int)range.From!.Value;
            int count = (int)(range.To!.Value - from + 1);
            return BytesResponse(allBytes, from, count);
        }), bytes: allBytes.Length, records: 1))
        {
            using var chunk0 = await httpClient.ReadChunkAsync(httpSource, httpSnapshot, 0, null, CancellationToken.None);
            Assert.Equal(firstLen, chunk0.Bytes.Length);
            using var retry = await httpClient.ReadChunkAsync(httpSource, httpSnapshot, 0, firstLen + 2, CancellationToken.None);
            Assert.Equal(firstLen + 2, retry.Bytes.Length);
        }
        using (var tinyHttp = HttpObjectTestSupport.Client(new Handler(_ => BytesResponse(allBytes, 0, 8)), bytes: 8, records: 1))
        {
            var err = await Assert.ThrowsAsync<HttpImportException>(() =>
                tinyHttp.ReadChunkAsync(httpSource, httpSnapshot, 0, null, CancellationToken.None));
            Assert.Equal(413, err.StatusCode);
            Assert.Equal("source_record_too_large", err.Error);
        }

        // GCS CSV read + oversized 413
        var gcsOpt = GcsTestSupport.Options();
        gcsOpt.Format = "csv";
        using var gcsCat = GcsTestSupport.Catalog(gcsOpt, o =>
        {
            o.EnableCsvImport = true;
            o.CsvSourceMappings["p"] = CsvMapping();
        });
        var gcsSource = gcsCat.Find("source", "p")!;
        var gcsSnapshot = GcsTestSupport.Snapshot(gcsSource, allBytes.Length, "prefix/f.csv");
        using (var gcsClient = GcsTestSupport.Client(new Handler(req =>
        {
            var range = Assert.Single(req.Headers.Range!.Ranges);
            int from = (int)range.From!.Value;
            int count = (int)(range.To!.Value - from + 1);
            return GcsBytesResponse(allBytes, from, count);
        }), bytes: allBytes.Length, records: 1))
        {
            using var chunk0 = await gcsClient.ReadChunkAsync(gcsSource, gcsSnapshot, 0, null, CancellationToken.None);
            Assert.Equal(firstLen, chunk0.Bytes.Length);
            using var retry = await gcsClient.ReadChunkAsync(gcsSource, gcsSnapshot, 0, firstLen + 2, CancellationToken.None);
            Assert.Equal(firstLen + 2, retry.Bytes.Length);
        }
        using (var tinyGcs = GcsTestSupport.Client(new Handler(_ => GcsBytesResponse(allBytes, 0, 8)), bytes: 8, records: 1))
        {
            var err = await Assert.ThrowsAsync<GcsImportException>(() =>
                tinyGcs.ReadChunkAsync(gcsSource, gcsSnapshot, 0, null, CancellationToken.None));
            Assert.Equal(413, err.StatusCode);
            Assert.Equal("source_record_too_large", err.Error);
        }
    }

    [Theory]
    [InlineData("managed")]
    [InlineData("custom")]
    public async Task S3HttpAndGcsEndpointsIngestChunkedBomCsvOnCsvOnlyHosts(string execution)
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        Guid id1 = Guid.NewGuid();
        Guid id2 = Guid.NewGuid();
        string chunk1Text = "id,occurred_at,tenant,amount,event_type\n"
            + $"{id1:D},2026-01-01T00:00:00Z,\"ten\n\",10,action\r\n";
        string chunk2Text = $"{id2:D},2026-01-01T00:00:01Z,two,20,action";
        byte[] chunk1Bytes = [.. bom, .. Encoding.UTF8.GetBytes(chunk1Text)];
        byte[] body = [.. chunk1Bytes, .. Encoding.UTF8.GetBytes(chunk2Text)];

        var s3Opt = S3TestSupport.Options();
        s3Opt.Prefix = "events/";
        s3Opt.Format = "csv";
        var httpOpt = HttpObjectTestSupport.Options();
        httpOpt.Format = "csv";
        var gcsOpt = GcsTestSupport.Options();
        gcsOpt.Prefix = "events/";
        gcsOpt.Format = "csv";

        var s3Transport = RangeHandler(body, version: "v1");
        var httpTransport = RangeHandler(body);
        var gcsTransport = GcsRangeHandler(body);

        await using var baseFactory = new NdjsonImportHttpTests.Factory(path: execution, enabled: false, records: 1, configure: options =>
        {
            options.EnableCsvImport = true;
            options.EnableImportJobs = true;
            options.ImportMaxRecords = 1;
            options.CsvSourceMappings["p"] = CsvMapping();
            options.S3Sources = [s3Opt];
            options.HttpSources = [httpOpt];
            options.GcsSources = [gcsOpt];
        });
        await using WebApplicationFactory<Program> factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<S3ObjectClient>();
                services.AddSingleton(provider => new S3ObjectClient(
                    provider.GetRequiredService<ImportJobLimits>(),
                    provider.GetRequiredService<NdjsonImportLimits>(),
                    s3Transport));
                services.RemoveAll<HttpObjectClient>();
                services.AddSingleton(provider => new HttpObjectClient(
                    provider.GetRequiredService<ImportJobLimits>(),
                    provider.GetRequiredService<NdjsonImportLimits>(),
                    httpTransport));
                services.RemoveAll<GcsObjectClient>();
                services.AddSingleton(provider => new GcsObjectClient(
                    provider.GetRequiredService<ImportJobLimits>(),
                    provider.GetRequiredService<NdjsonImportLimits>(),
                    gcsTransport));
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Project-Key", "server-key");

        // NdjsonImporter is absent on CSV-only hosts; object endpoints resolve CsvImporter without requiring it.
        Assert.Null(factory.Services.GetService<NdjsonImporter>());

        // 1. S3 CSV inspect -> chunk 0 -> idempotent retry -> chunk 1 complete
        using (var s3Inspect = await client.PostAsJsonAsync("/api/v1/telemetry/import/s3/source/inspect",
            new S3ObjectRequest("events/file.csv", null)))
        {
            Assert.Equal(HttpStatusCode.OK, s3Inspect.StatusCode);
            var snap = JsonSerializer.Deserialize(
                await s3Inspect.Content.ReadAsStringAsync(), TelemetryAotContext.Default.S3ObjectSnapshot)!;
            Guid job = Guid.NewGuid();
            Guid c0 = Guid.NewGuid();
            string r0 = $"/api/v1/telemetry/import/s3/source/jobs/{job}/chunks/{c0}?offset=0";
            using var res0 = await client.PostAsJsonAsync(r0, snap);
            Assert.Equal(HttpStatusCode.Accepted, res0.StatusCode);
            string body0 = await res0.Content.ReadAsStringAsync();
            using var j0 = JsonDocument.Parse(body0);
            Assert.Equal("ready", j0.RootElement.GetProperty("state").GetString());
            Assert.Equal(chunk1Bytes.Length, j0.RootElement.GetProperty("nextByteOffset").GetInt64());

            using var retry0 = await client.PostAsJsonAsync(r0, snap);
            Assert.Equal(HttpStatusCode.Accepted, retry0.StatusCode);
            Assert.Equal(body0, await retry0.Content.ReadAsStringAsync());

            using var res1 = await client.PostAsJsonAsync(
                $"/api/v1/telemetry/import/s3/source/jobs/{job}/chunks/{Guid.NewGuid()}?offset={chunk1Bytes.Length}",
                snap);
            Assert.Equal(HttpStatusCode.Accepted, res1.StatusCode);
            using var j1 = JsonDocument.Parse(await res1.Content.ReadAsStringAsync());
            Assert.Equal("complete", j1.RootElement.GetProperty("state").GetString());
            Assert.Equal(2, j1.RootElement.GetProperty("acceptedRecords").GetInt64());
            Assert.Equal(body.Length, j1.RootElement.GetProperty("nextByteOffset").GetInt64());
        }

        // 2. HTTP CSV inspect -> chunk 0 -> retry -> chunk 1 complete
        using (var httpInspect = await client.PostAsync("/api/v1/telemetry/import/http/source/inspect", null))
        {
            Assert.Equal(HttpStatusCode.OK, httpInspect.StatusCode);
            var snap = (await httpInspect.Content.ReadFromJsonAsync<HttpObjectSnapshot>())!;
            Guid job = Guid.NewGuid();
            Guid c0 = Guid.NewGuid();
            string r0 = $"/api/v1/telemetry/import/http/source/jobs/{job}/chunks/{c0}?offset=0";
            using var res0 = await client.PostAsJsonAsync(r0, snap);
            Assert.Equal(HttpStatusCode.Accepted, res0.StatusCode);
            using var j0 = JsonDocument.Parse(await res0.Content.ReadAsStringAsync());
            Assert.Equal(chunk1Bytes.Length, j0.RootElement.GetProperty("nextByteOffset").GetInt64());

            using var res1 = await client.PostAsJsonAsync(
                $"/api/v1/telemetry/import/http/source/jobs/{job}/chunks/{Guid.NewGuid()}?offset={chunk1Bytes.Length}",
                snap);
            Assert.Equal(HttpStatusCode.Accepted, res1.StatusCode);
            using var j1 = JsonDocument.Parse(await res1.Content.ReadAsStringAsync());
            Assert.Equal("complete", j1.RootElement.GetProperty("state").GetString());
            Assert.Equal(2, j1.RootElement.GetProperty("acceptedRecords").GetInt64());
        }

        // 3. GCS CSV inspect -> chunk 0 -> chunk 1 complete
        using (var gcsInspect = await client.PostAsJsonAsync("/api/v1/telemetry/import/gcs/source/inspect",
            new GcsObjectRequest("events/file.csv", null)))
        {
            Assert.Equal(HttpStatusCode.OK, gcsInspect.StatusCode);
            var snap = JsonSerializer.Deserialize(
                await gcsInspect.Content.ReadAsStringAsync(), TelemetryAotContext.Default.GcsObjectSnapshot)!;
            Guid job = Guid.NewGuid();
            Guid c0 = Guid.NewGuid();
            using var res0 = await client.PostAsJsonAsync(
                $"/api/v1/telemetry/import/gcs/source/jobs/{job}/chunks/{c0}?offset=0", snap);
            Assert.Equal(HttpStatusCode.Accepted, res0.StatusCode);
            using var j0 = JsonDocument.Parse(await res0.Content.ReadAsStringAsync());
            Assert.Equal(chunk1Bytes.Length, j0.RootElement.GetProperty("nextByteOffset").GetInt64());

            using var res1 = await client.PostAsJsonAsync(
                $"/api/v1/telemetry/import/gcs/source/jobs/{job}/chunks/{Guid.NewGuid()}?offset={chunk1Bytes.Length}",
                snap);
            Assert.Equal(HttpStatusCode.Accepted, res1.StatusCode);
            using var j1 = JsonDocument.Parse(await res1.Content.ReadAsStringAsync());
            Assert.Equal("complete", j1.RootElement.GetProperty("state").GetString());
            Assert.Equal(2, j1.RootElement.GetProperty("acceptedRecords").GetInt64());
        }

        Assert.Equal(6, factory.Services.GetRequiredService<WriteAheadLogger>().UncommittedRecordCount);
    }

    [Fact]
    public async Task DualHostEnforcesFormatConflictBetweenNdjsonAndCsvObjectJobs()
    {
        var s3Csv = S3TestSupport.Options();
        s3Csv.Name = "csv-source";
        s3Csv.Prefix = "events/";
        s3Csv.Format = "csv";
        var s3Ndjson = S3TestSupport.Options();
        s3Ndjson.Name = "ndjson-source";
        s3Ndjson.Prefix = "events/";

        byte[] ndjsonBytes = Encoding.UTF8.GetBytes(NdjsonRecordReaderTests.Event() + "\n" + NdjsonRecordReaderTests.Event());
        var transport = RangeHandler(ndjsonBytes, version: "v1");

        await using var baseFactory = new NdjsonImportHttpTests.Factory(configure: options =>
        {
            options.EnableImportJobs = true;
            options.EnableCsvImport = true;
            options.ImportMaxRecords = 1;
            options.CsvSourceMappings["p"] = CsvMapping();
            options.S3Sources = [s3Csv, s3Ndjson];
        });
        await using WebApplicationFactory<Program> factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<S3ObjectClient>();
                services.AddSingleton(provider => new S3ObjectClient(
                    provider.GetRequiredService<ImportJobLimits>(),
                    provider.GetRequiredService<NdjsonImportLimits>(),
                    transport));
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Project-Key", "server-key");

        using var ndInspect = await client.PostAsJsonAsync("/api/v1/telemetry/import/s3/ndjson-source/inspect",
            new S3ObjectRequest("events/f.ndjson", null));
        var ndSnap = JsonSerializer.Deserialize(
            await ndInspect.Content.ReadAsStringAsync(), TelemetryAotContext.Default.S3ObjectSnapshot)!;

        Guid job = Guid.NewGuid();
        using var startNd = await client.PostAsJsonAsync(
            $"/api/v1/telemetry/import/s3/ndjson-source/jobs/{job}/chunks/{Guid.NewGuid()}?offset=0", ndSnap);
        Assert.Equal(HttpStatusCode.Accepted, startNd.StatusCode);

        using var csvInspect = await client.PostAsJsonAsync("/api/v1/telemetry/import/s3/csv-source/inspect",
            new S3ObjectRequest("events/f.csv", null));
        var csvSnap = JsonSerializer.Deserialize(
            await csvInspect.Content.ReadAsStringAsync(), TelemetryAotContext.Default.S3ObjectSnapshot)!;

        // Same jobId from another source fails source_conflict or contract_changed before appending CSV;
        // verify ImportJobContracts enforces separate CSV & NDJSON contracts for S3/HTTP/GCS dual hosts too.
        using var crossSource = await client.PostAsJsonAsync(
            $"/api/v1/telemetry/import/s3/csv-source/jobs/{job}/chunks/{Guid.NewGuid()}?offset=0", csvSnap);
        Assert.Equal(HttpStatusCode.Conflict, crossSource.StatusCode);
    }

    private static TelemetryEngineOptions CsvOnlyOptions(Action<TelemetryEngineOptions>? configure = null)
    {
        var options = new TelemetryEngineOptions
        {
            EnableNdjsonImport = false,
            EnableCsvImport = true,
            EnableImportJobs = true
        };
        options.CsvSourceMappings["p"] = CsvMapping();
        configure?.Invoke(options);
        return options;
    }

    private static ProjectCatalog Projects(TelemetryEngineOptions options) =>
        new(options, ProjectContext.Compile("baseline", options));

    private static SourceMappingOptions CsvMapping() => new()
    {
        Fields = new()
        {
            ["eventId"] = new() { Path = ["id"] },
            ["timestamp"] = new() { Path = ["occurred_at"] },
            ["projectId"] = new() { Default = "p" },
            ["tenantId"] = new() { Path = ["tenant"] },
            ["eventType"] = new() { Default = "action" }
        }
    };

    private static Handler RangeHandler(byte[] body, string? version = null) => new(request =>
    {
        if (request.Method == HttpMethod.Head)
        {
            var head = Response(version: version);
            head.Content.Headers.ContentLength = body.Length;
            return head;
        }
        var range = Assert.Single(request.Headers.Range!.Ranges);
        int from = (int)range.From!.Value;
        int count = (int)(range.To!.Value - from + 1);
        return BytesResponse(body, from, count, version);
    });

    private static Handler GcsRangeHandler(byte[] body) => new(request =>
    {
        if (request.Method == HttpMethod.Head)
        {
            return GcsTestSupport.Metadata(body.Length);
        }
        var range = Assert.Single(request.Headers.Range!.Ranges);
        int from = (int)range.From!.Value;
        int count = (int)(range.To!.Value - from + 1);
        return GcsBytesResponse(body, from, count);
    });

    private static HttpResponseMessage BytesResponse(byte[] body, int offset, int count, string? version = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(body.AsSpan(offset, count).ToArray())
        };
        response.Headers.ETag = new("\"tag\"");
        response.Content.Headers.ContentLength = count;
        response.Content.Headers.ContentRange = new(offset, offset + count - 1, body.Length);
        if (version is not null)
        {
            response.Headers.Add("x-amz-version-id", version);
        }
        return response;
    }

    private static HttpResponseMessage GcsBytesResponse(byte[] body, int offset, int count)
    {
        var response = BytesResponse(body, offset, count);
        response.Headers.Add("x-goog-generation", "17");
        response.Headers.Add("x-goog-metageneration", "3");
        response.Headers.Add("x-goog-stored-content-encoding", "identity");
        response.Headers.Add("x-goog-stored-content-length", body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }
}
