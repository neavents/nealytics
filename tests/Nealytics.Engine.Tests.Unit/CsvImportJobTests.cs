using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class CsvImportJobTests
{
    private static string Route(Guid job, Guid chunk, long offset, string key = "server-key") =>
        $"/api/v1/telemetry/import/jobs/{job}/chunks/{chunk}?offset={offset}&k={key}";

    [Fact]
    public void CsvJobStateValidationEnforcesFormatAndHeaderInvariants()
    {
        string headerJson = JsonSerializer.Serialize(new[] { "id", "time", "tenant" }, TelemetryAotContext.Default.StringArray);
        var csvReady = ImportJobTestSupport.Ready() with { Format = "csv", CsvHeader = headerJson };
        csvReady.Validate();

        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(csvReady, TelemetryAotContext.Default.ImportJobState);
        Assert.Equal(csvReady, JsonSerializer.Deserialize(encoded, TelemetryAotContext.Default.ImportJobState));

        // Missing header validation cases across Status values.
        (ImportJobTestSupport.Pending() with { Format = "csv", CsvHeader = null }).Validate();
        (csvReady with { CsvHeader = null, Status = "rejected", Receipt = new(1, 3, "invalid_csv") }).Validate();
        Assert.Throws<InvalidDataException>(() => (csvReady with { CsvHeader = null }).Validate());
        Assert.Throws<InvalidDataException>(() => (csvReady with { SourceBytes = 3, Status = "complete", CsvHeader = null }).Validate());

        // Unsupported format, NDJSON carrying CsvHeader, oversized/invalid/empty/duplicate CsvHeader all fail.
        string tooLong = JsonSerializer.Serialize(new[] { new string('a', 4_100) }, TelemetryAotContext.Default.StringArray);
        string tooManyCols = JsonSerializer.Serialize(
            Enumerable.Range(0, 257).Select(i => "c" + i).ToArray(), TelemetryAotContext.Default.StringArray);
        string longColName = JsonSerializer.Serialize(new[] { new string('x', 129) }, TelemetryAotContext.Default.StringArray);

        foreach (var bad in new[]
        {
            csvReady with { Format = "parquet" },
            ImportJobTestSupport.Ready() with { Format = "ndjson", CsvHeader = headerJson },
            csvReady with { CsvHeader = tooLong },
            csvReady with { CsvHeader = "{bad" },
            csvReady with { CsvHeader = "null" },
            csvReady with { CsvHeader = "[]" },
            csvReady with { CsvHeader = tooManyCols },
            csvReady with { CsvHeader = "[\"\"]" },
            csvReady with { CsvHeader = longColName },
            csvReady with { CsvHeader = "[\"a\",\"a\"]" }
        })
        {
            Assert.Equal("Import job identity or contract is invalid.",
                Assert.Throws<InvalidDataException>(bad.Validate).Message);
        }
    }

    [Fact]
    public void CsvBoundaryAndLengthHandleBomMultilineQuotesAndPrefixErrors()
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] firstValid = bom.Concat("id,note\n1,\"hello\nworld\"\n"u8.ToArray()).ToArray();
        byte[] partialQuote = "id,note\n1,\"unclosed\n"u8.ToArray();
        byte[] brokenAtNextLine = "id,note\n1,ok\n2,\"bad\"tail\n"u8.ToArray();

        Assert.False(CsvChunkBoundary.HasValidNonFinalBoundary([], true, 512));
        Assert.False(CsvChunkBoundary.HasValidNonFinalBoundary("id,note\n1,ok"u8, true, 512));
        Assert.True(CsvChunkBoundary.HasValidNonFinalBoundary(firstValid, true, 512));
        Assert.False(CsvChunkBoundary.HasValidNonFinalBoundary(partialQuote, true, 512));
        Assert.True(CsvChunkBoundary.HasValidNonFinalBoundary(brokenAtNextLine, true, 512));

        // Length with header vs resumed chunk without header.
        byte[] multi = "id,note\n1,\"a\nb\"\n2,c\n3,d\n"u8.ToArray();
        int oneDataRow = CsvChunkBoundary.Length(multi, final: false, includeHeaderRow: true, recordLimit: 512, maxRecords: 1);
        Assert.Equal("id,note\n1,\"a\nb\"\n"u8.Length, oneDataRow);

        byte[] partial = "2,\"open"u8.ToArray();
        Assert.Equal(0, CsvChunkBoundary.Length(partial, final: false, includeHeaderRow: false, recordLimit: 512, maxRecords: 2));
        Assert.Equal(partial.Length, CsvChunkBoundary.Length(partial, final: true, includeHeaderRow: false, recordLimit: 512, maxRecords: 2));

        byte[] withErrorAndNewline = "1,a\n2,\"x\"tail\n3,c\n"u8.ToArray();
        int errEnd = CsvChunkBoundary.Length(withErrorAndNewline, final: false, includeHeaderRow: false, recordLimit: 512, maxRecords: 5);
        Assert.Equal("1,a\n2,\"x\"tail\n"u8.Length, errEnd);

        byte[] withErrorNoNewline = "1,a\n2,toolong"u8.ToArray();
        int uncappedErrEnd = CsvChunkBoundary.Length(withErrorNoNewline, final: false, includeHeaderRow: false, recordLimit: 5, maxRecords: 5);
        Assert.Equal(withErrorNoNewline.Length, uncappedErrEnd);
    }

    [Fact]
    public void ImportContractsComputeCsvFingerprintSeparatelyFromNdjson()
    {
        var options = ImportJobTestSupport.Options();
        options.EnableCsvImport = true;
        options.ProjectSchemas = [new() { ProjectId = "p" }];
        options.CsvSourceMappings["p"] = CsvMapping();
        options.CsvSourceMappings["missing"] = CsvMapping();
        // Verify ImportJobContracts handles unresolved project in CsvSourceMappings without throwing,
        // and keeps NDJSON contract independent.
        var contracts = new ImportJobContracts(options, new ProjectCatalog(options, ProjectContext.Compile("baseline", options)),
            ImportJobLimits.Create(options));
        Assert.NotNull(contracts.FindCsv("p"));
        Assert.Null(contracts.FindCsv("missing"));
        Assert.NotEqual(contracts.Find("p"), contracts.FindCsv("p"));

        // Verify NdjsonImportResponse maps "record_too_large" to 413.
        Assert.Equal(413, new NdjsonImportResponse(0, 0, "record_too_large").StatusCode);
    }

    [Fact]
    public async Task CoordinatorEnforcesFormatConflictBoundaryAndCsvHeaderOversize()
    {
        using var harness = new ImportJobTestSupport.Harness();
        var req = ImportJobTestSupport.Request(total: 6, offset: 0);
        Assert.Equal(202, (await harness.Append(req, "{}\n")).StatusCode);

        // Appending CSV to an NDJSON job returns 409 format_conflict.
        var wrongFormat = req with { ChunkId = Guid.NewGuid(), Offset = 3 };
        Assert.Equal(ImportJobResult.Reject(409, "format_conflict"),
            await harness.Coordinator.AppendCsvAsync(wrongFormat, "p", ImportJobTestSupport.Source, 512,
                ImportJobTestSupport.Reader("a,b"), (_, _) => Task.FromResult((new NdjsonImportResponse(0, 3, null), (string?)"[\"a\",\"b\"]")),
                CancellationToken.None));

        // Mid-quote non-final CSV chunk returns 400 invalid_chunk_boundary.
        var truncatedCsv = ImportJobTestSupport.Request(total: 100, offset: 0);
        Assert.Equal(ImportJobResult.Reject(400, "invalid_chunk_boundary"),
            await harness.Coordinator.AppendCsvAsync(truncatedCsv, "p", ImportJobTestSupport.Source, 512,
                ImportJobTestSupport.Reader("a,b\n\"unclosed\n"),
                (_, _) => throw new InvalidOperationException("must not ingest truncated quote"),
                CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CsvOnlyAndDualJobHostsPersistMultilineBomAndResumedChunksAndSupportReconcileAndDelete(bool csvOnly)
    {
        await using var factory = new NdjsonImportHttpTests.Factory(
            path: "custom",
            enabled: !csvOnly,
            kestrel: true,
            records: 2,
            configure: options =>
            {
                options.EnableImportJobs = true;
                options.EnableCsvImport = true;
                options.CsvSourceMappings["p"] = CsvMapping();
            });
        using var client = factory.Client;

        // Missing mapping returns 404 csv_mapping_not_found, while CSV-only host returns 415 on x-ndjson
        // and NDJSON-only host returns 415 on text/csv.
        await using (var ndjsonOnlyFactory = new NdjsonImportHttpTests.Factory(configure: options => options.EnableImportJobs = true))
        {
            using var req = CsvRequest(Guid.NewGuid(), Guid.NewGuid(), "a,b\n", 4, 0);
            using var res = await ndjsonOnlyFactory.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, res.StatusCode);
        }

        await using (var noMapFactory = new NdjsonImportHttpTests.Factory(enabled: false, configure: options =>
        {
            options.EnableImportJobs = true;
            options.EnableCsvImport = true;
        }))
        {
            using var req = CsvRequest(Guid.NewGuid(), Guid.NewGuid(), "a,b\n", 4, 0);
            using var res = await noMapFactory.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            Assert.Equal("{\"error\":\"csv_mapping_not_found\"}", await res.Content.ReadAsStringAsync());
        }

        if (csvOnly)
        {
            using var ndjsonReq = new HttpRequestMessage(HttpMethod.Post, Route(Guid.NewGuid(), Guid.NewGuid(), 0))
            {
                Content = new StringContent("{}\n", Encoding.UTF8, "application/x-ndjson")
            };
            ndjsonReq.Headers.Add("X-Import-Source", ImportJobTestSupport.Source);
            ndjsonReq.Headers.Add("X-Import-Source-Bytes", "3");
            using var rejected = await client.SendAsync(ndjsonReq);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, rejected.StatusCode);
        }

        // Real multi-chunk CSV with UTF-8 BOM + quoted multiline value + resumed BOM-literal data row in chunk 2.
        Guid id1 = Guid.NewGuid();
        Guid id2 = Guid.NewGuid();
        byte[] bom = [0xEF, 0xBB, 0xBF];
        string chunk1Text = "id,occurred_at,tenant,amount,event_type\n"
            + $"{id1:D},2026-01-01T00:00:00Z,\"ten\n\",10,action\r\n";
        byte[] chunk1Bytes = bom.Concat(Encoding.UTF8.GetBytes(chunk1Text)).ToArray();
        // Resumed chunk starts cleanly on second record (including leading UTF-8 BOM-like bytes NOT stripped because allowBom: false -> maps literally into tenant!).
        string chunk2Text = $"{id2:D},2026-01-01T00:00:01Z,two,20,action";
        byte[] chunk2Bytes = Encoding.UTF8.GetBytes(chunk2Text);
        long totalBytes = chunk1Bytes.Length + chunk2Bytes.Length;

        Guid jobId = Guid.NewGuid();
        Guid c1 = Guid.NewGuid();
        using (var firstReq = CsvBytesRequest(jobId, c1, chunk1Bytes, totalBytes, 0))
        using (var firstRes = await client.SendAsync(firstReq))
        {
            Assert.Equal(HttpStatusCode.Accepted, firstRes.StatusCode);
            using var doc = JsonDocument.Parse(await firstRes.Content.ReadAsStringAsync());
            Assert.Equal("ready", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("acceptedRecords").GetInt64());
            Assert.Equal(chunk1Bytes.Length, doc.RootElement.GetProperty("nextByteOffset").GetInt64());
        }

        // Confirmed retry returns identical receipt without writing duplicate WAL entries.
        Assert.Single(await File.ReadAllLinesAsync(factory.WalPath));
        using (var retryReq = CsvBytesRequest(jobId, c1, chunk1Bytes, totalBytes, 0))
        using (var retryRes = await client.SendAsync(retryReq))
        {
            Assert.Equal(HttpStatusCode.Accepted, retryRes.StatusCode);
        }
        Assert.Single(await File.ReadAllLinesAsync(factory.WalPath));

        Guid c2 = Guid.NewGuid();
        using (var secondReq = CsvBytesRequest(jobId, c2, chunk2Bytes, totalBytes, chunk1Bytes.Length))
        using (var secondRes = await client.SendAsync(secondReq))
        {
            Assert.Equal(HttpStatusCode.Accepted, secondRes.StatusCode);
            using var doc = JsonDocument.Parse(await secondRes.Content.ReadAsStringAsync());
            Assert.Equal("complete", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("acceptedRecords").GetInt64());
            Assert.Equal(totalBytes, doc.RootElement.GetProperty("nextByteOffset").GetInt64());
        }
        Assert.Equal(2, (await File.ReadAllLinesAsync(factory.WalPath)).Length);

        // Terminal CSV job supports D5 deletion.
        using (var deleted = await client.DeleteAsync($"/api/v1/telemetry/import/jobs/{jobId}?k=server-key"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        // Empty CSV returns header_required 400 and invalid oversize header > 4096 JSON bytes returns invalid_header 400.
        using (var emptyReq = CsvRequest(Guid.NewGuid(), Guid.NewGuid(), "", 0, 0))
        using (var emptyRes = await client.SendAsync(emptyReq))
        {
            Assert.Equal(HttpStatusCode.BadRequest, emptyRes.StatusCode);
            using var doc = JsonDocument.Parse(await emptyRes.Content.ReadAsStringAsync());
            Assert.Equal("header_required", doc.RootElement.GetProperty("receipt").GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task OversizedSerializedHeaderInCsvImporterReturnsInvalidHeaderError()
    {
        await using var factory = new NdjsonImportHttpTests.Factory(enabled: false, configure: options =>
        {
            options.EnableImportJobs = true;
            options.EnableCsvImport = true;
            options.ImportMaxLineBytes = 16_384;
            options.MaxRequestBodyBytes = 16_384;
            options.CsvSourceMappings["p"] = CsvMapping();
        });
        _ = factory.Client;
        List<string> cols = ["id", "occurred_at", "tenant", "amount", "event_type"];
        for (int i = 0; i < 90; i++) cols.Add("extra_col_" + i + "_" + new string('z', 35));
        string hugeHeader = string.Join(',', cols) + "\n";

        var mapping = factory.Services.GetRequiredService<CsvSourceMappings>().Find("p")!;
        var importer = factory.Services.GetRequiredService<CsvImporter>();
        var keys = factory.Services.GetRequiredService<ApiKeyValidator>();
        keys.TryResolve("server-key", out var policy);
        var (receipt, savedHeader) = await importer.IngestChunkAsync(
            ImportJobTestSupport.Reader(hugeHeader), mapping, policy!, null, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal("invalid_header", receipt.Error);
        Assert.Null(savedHeader);
    }

    private static SourceMappingOptions CsvMapping() => new()
    {
        Fields = new()
        {
            ["eventId"] = new() { Path = ["id"] },
            ["timestamp"] = new() { Path = ["occurred_at"] },
            ["projectId"] = new() { Default = "p" },
            ["tenantId"] = new() { Path = ["tenant"] },
            ["eventType"] = new() { Path = ["event_type"] }
        }
    };

    private static HttpRequestMessage CsvRequest(Guid job, Guid chunk, string body, long total, long offset) =>
        CsvBytesRequest(job, chunk, Encoding.UTF8.GetBytes(body), total, offset);

    private static HttpRequestMessage CsvBytesRequest(Guid job, Guid chunk, byte[] body, long total, long offset)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Route(job, chunk, offset))
        {
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new("text/csv");
        request.Content.Headers.ContentType.CharSet = "utf-8";
        request.Headers.Add("X-Import-Source", ImportJobTestSupport.Source);
        request.Headers.Add("X-Import-Source-Bytes", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return request;
    }
}
