using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ImportParquet;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.UpsertReferenceTable;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

namespace Nealytics.Engine.Tests.Unit;

public sealed class ParquetImportParanoidTests
{
    private static readonly DateTime Now = new(2090, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ParquetSourceMappingsAndReloadGuardEnforceAllBoundaries()
    {
        TelemetryEngineOptions opts = new()
        {
            EnableParquetImport = true,
            MaxParquetImportBytes = 4_096,
            Dimensions = [new() { Name = "sku", Type = "String" }],
            ParquetSourceMappings = new()
            {
                ["p"] = new()
                {
                    Fields = new()
                    {
                        ["projectId"] = new() { Default = "p" },
                        ["tenantId"] = new() { Path = ["ten"] },
                        ["sessionId"] = new() { Path = ["ses"] },
                        ["eventType"] = new() { Path = ["ev"] },
                        ["timestamp"] = new() { Path = ["ts"] },
                        ["eventId"] = new() { Path = ["id"] },
                        ["dimensions.sku"] = new() { Path = ["sku"] },
                    },
                },
            },
        };
        ProjectCatalog catalog = new(opts, ProjectContext.Compile("default", opts));
        ParquetSourceMappings valid = new(opts, catalog);
        Assert.NotNull(valid.Find("p"));
        Assert.Null(valid.Find("missing"));

        opts.MaxParquetImportBytes = 4_095;
        Assert.Throws<InvalidOperationException>(() => new ParquetSourceMappings(opts, catalog));
        opts.MaxParquetImportBytes = ParquetSourceMappings.MaxAllowedParquetBytes + 1;
        Assert.Throws<InvalidOperationException>(() => new ParquetSourceMappings(opts, catalog));

        opts.MaxParquetImportBytes = 65_536;
        opts.ParquetSourceMappings["p"].Fields["tenantId"] = new() { Path = ["nested", "ten"] };
        Assert.Throws<InvalidOperationException>(() => new ParquetSourceMappings(opts, catalog));

        TelemetryEngineOptions other = new() { EnableParquetImport = false, MaxParquetImportBytes = 10_000 };
        TelemetryEngineOptions baseline = new() { EnableParquetImport = true, MaxParquetImportBytes = 65_536 };
        StorageSchema schema = ProjectSchemaUnion.Compile(baseline, ProjectContext.Compile("default", baseline), []);
        IReadOnlyList<string> reasons = ReloadCompatibilityGuard.Check(baseline, schema, other, schema);
        Assert.Contains("topology:EnableParquetImport", reasons);
        Assert.Contains("topology:MaxParquetImportBytes", reasons);
    }

    [Fact]
    public async Task ParquetObjectRangeReaderAndImportJobStateSupportMultiRowGroupCheckpoints()
    {
        byte[] pq = await BuildParquetBytesAsync(rowsCount: 6, rowsPerGroup: 2, brokenRowIndex: -1);
        long total = pq.Length;
        int fetches = 0;
        Task<byte[]> FetchRange(long start, int count, CancellationToken _)
        {
            fetches++;
            return Task.FromResult(pq.AsSpan((int)start, count).ToArray());
        }

        ParquetRowGroupBatch g0 = await ParquetObjectRangeReader.ReadRowGroupAsync(total, 0, 1_048_576, FetchRange, CancellationToken.None);
        Assert.Equal(0, g0.RowGroupIndex);
        Assert.Equal(2, g0.Rows.Length);
        Assert.True(g0.NextByteOffset > 0 && g0.NextByteOffset < total);

        ParquetRowGroupBatch g1 = await ParquetObjectRangeReader.ReadRowGroupAsync(total, g0.NextByteOffset, 1_048_576, FetchRange, CancellationToken.None);
        Assert.Equal(1, g1.RowGroupIndex);
        Assert.Equal(2, g1.Rows.Length);

        ParquetRowGroupBatch g2 = await ParquetObjectRangeReader.ReadRowGroupAsync(total, g1.NextByteOffset, 1_048_576, FetchRange, CancellationToken.None);
        Assert.Equal(2, g2.RowGroupIndex);
        Assert.Equal(total, g2.NextByteOffset);
        Assert.True(fetches >= 6);

        // Wrong offset between row groups fails cleanly.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ParquetObjectRangeReader.ReadRowGroupAsync(total, 5, 1_048_576, FetchRange, CancellationToken.None));

        // ImportJobState allows compressed parquet AcceptedRecords > NextByteOffset while preserving conflict checks.
        string tempDir = Path.Combine(Path.GetTempPath(), $"nealytics_e12_job_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using ImportJobJournal journal = new(tempDir);
            using ImportJobStore store = new(journal, 16);
            await store.StartAsync(CancellationToken.None);
            ImportJobContracts contracts = new(
                new() { EnableParquetImport = true, EnableImportJobs = true },
                new(new(), ProjectContext.Compile("p", new())),
                new(16, 1_048_576));
            using ImportJobCoordinator coordinator = new(store, contracts, new(16, 1_048_576));

            Guid jobId = Guid.NewGuid();
            Guid c0 = Guid.NewGuid();
            Guid c1 = Guid.NewGuid();
            string srcId = new('A', 64);

            ImportJobResult r0 = await coordinator.AppendParquetAsync(
                new(jobId, c0, srcId, total, 0), "p", contracts.Find("p"),
                g0.SpanBytes, g0.ChunkHash,
                () => Task.FromResult(new NdjsonImportResponse(200, g0.SpanBytes, null)),
                CancellationToken.None);
            Assert.Equal(202, r0.StatusCode);
            Assert.Equal("ready", r0.Job!.State);
            Assert.Equal(g0.NextByteOffset, r0.Job.NextByteOffset);

            // Idempotent replay of chunk 0 returns cached receipt.
            ImportJobResult replay0 = await coordinator.AppendParquetAsync(
                new(jobId, c0, srcId, total, 0), "p", contracts.Find("p"),
                g0.SpanBytes, g0.ChunkHash,
                () => throw new InvalidOperationException("must not re-ingest confirmed chunk"),
                CancellationToken.None);
            Assert.Equal(202, replay0.StatusCode);

            // Conflicting offset returns 409 offset_conflict.
            ImportJobResult badOffset = await coordinator.AppendParquetAsync(
                new(jobId, c1, srcId, total, g0.NextByteOffset + 1), "p", contracts.Find("p"),
                10, new string('B', 64),
                () => Task.FromResult(new NdjsonImportResponse(1, 10, null)),
                CancellationToken.None);
            Assert.Equal(409, badOffset.StatusCode);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ImportParquetEndpointHandlesAuthMappingErrorsQuarantineAndReferenceTables()
    {
        byte[] validPq = await BuildParquetBytesAsync(rowsCount: 3, rowsPerGroup: 3, brokenRowIndex: -1);
        byte[] mixedPq = await BuildParquetBytesAsync(rowsCount: 2, rowsPerGroup: 2, brokenRowIndex: 1);
        byte[] refPq = await BuildReferenceParquetAsync();

        await using EndpointFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage unauth = await client.PostAsync("/api/v1/telemetry/import/parquet", new ByteArrayContent(validPq));
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        using HttpRequestMessage wrongRole = Request(validPq, "pub-pq");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(wrongRole)).StatusCode);

        using HttpRequestMessage badMedia = Request(validPq, "srv-pq", contentType: "text/plain");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.SendAsync(badMedia)).StatusCode);

        using HttpRequestMessage corrupt = Request("NOT_PARQUET_BYTES"u8.ToArray(), "srv-pq");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(corrupt)).StatusCode);

        using HttpRequestMessage okReq = Request(validPq, "srv-pq");
        using HttpResponseMessage okResp = await client.SendAsync(okReq);
        Assert.Equal(HttpStatusCode.Accepted, okResp.StatusCode);
        ParquetImportResponse? okDto = JsonSerializer.Deserialize<ParquetImportResponse>(await okResp.Content.ReadAsStringAsync(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(okDto);
        Assert.Equal(3, okDto!.AcceptedRecords);
        Assert.Equal(validPq.Length, okDto.NextByteOffset);

        // Invalid row quarantined when ?onError=quarantine is enabled, AND replayed via QuarantineReplayer!
        using HttpRequestMessage qReq = Request(mixedPq, "srv-pq", suffix: "?onError=quarantine");
        using HttpResponseMessage qResp = await client.SendAsync(qReq);
        Assert.Equal(HttpStatusCode.Accepted, qResp.StatusCode);
        ParquetImportResponse? qDto = JsonSerializer.Deserialize<ParquetImportResponse>(await qResp.Content.ReadAsStringAsync(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(qDto);
        Assert.Equal(1, qDto!.AcceptedRecords);
        Assert.Equal(1, qDto.QuarantinedRecords);

        using (HttpRequestMessage listReq = new(HttpMethod.Get, "/api/v1/telemetry/quarantine?sourceKind=parquet"))
        {
            listReq.Headers.Add("X-Project-Key", "srv-pq");
            using HttpResponseMessage listResp = await client.SendAsync(listReq);
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            QuarantinePageResponse page = JsonSerializer.Deserialize(
                await listResp.Content.ReadAsStringAsync(),
                TelemetryAotContext.Default.QuarantinePageResponse)!;
            QuarantineItemResponse badItem = Assert.Single(page.Items);
            Assert.Equal("parquet", badItem.SourceKind);

            using HttpRequestMessage badReplayReq = new(HttpMethod.Post, $"/api/v1/telemetry/quarantine/{badItem.QuarantineId}/replay");
            badReplayReq.Headers.Add("X-Project-Key", "srv-pq");
            using HttpResponseMessage badReplayResp = await client.SendAsync(badReplayReq);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badReplayResp.StatusCode);
        }

        Guid replayEventId = Guid.NewGuid();
        byte[] validQuarantineRaw = Encoding.UTF8.GetBytes(
            $$"""{"ten":"t1","ses":"s9","ev":"buy","ts":"{{DateTime.UtcNow.AddMinutes(-1):O}}","id":"{{replayEventId:D}}","sku":"sku_9"}""");
        QuarantineStore qStore = factory.Services.GetRequiredService<QuarantineStore>();
        Assert.Equal(
            QuarantineRecordOutcome.Stored,
            qStore.TryRecord("p", "parquet", "http-parquet", 0, "transient", validQuarantineRaw, null, DateTime.UtcNow, out Guid validQId));
        using (HttpRequestMessage okReplayReq = new(HttpMethod.Post, $"/api/v1/telemetry/quarantine/{validQId}/replay"))
        {
            okReplayReq.Headers.Add("X-Project-Key", "srv-pq");
            using HttpResponseMessage okReplayResp = await client.SendAsync(okReplayReq);
            Assert.Equal(HttpStatusCode.Accepted, okReplayResp.StatusCode);
            QuarantineReplayResponse okReplayBody = JsonSerializer.Deserialize(
                await okReplayResp.Content.ReadAsStringAsync(),
                TelemetryAotContext.Default.QuarantineReplayResponse)!;
            Assert.Equal(replayEventId, okReplayBody.EventId);
        }

        // Reference table upsert via ?referenceTable=products!
        using HttpRequestMessage refReq = Request(refPq, "srv-pq", suffix: "?referenceTable=products&tenantId=t1");
        using HttpResponseMessage refResp = await client.SendAsync(refReq);
        Assert.Equal(HttpStatusCode.OK, refResp.StatusCode);
        Assert.Equal(1, factory.RefWriter.Writes);
    }

    [Fact]
    public async Task ParquetBoundaryErrorsReferenceValidationAndReplayerIsolationAreFailClosed()
    {
        TelemetryEngineOptions opts = new()
        {
            EnableParquetImport = true,
            Dimensions = [new() { Name = "sku", Type = "String" }],
            ProjectSchemas = [new() { ProjectId = "p" }],
            ParquetSourceMappings = new()
            {
                ["p"] = new()
                {
                    Fields = new()
                    {
                        ["projectId"] = new() { Default = "p" },
                        ["tenantId"] = new() { Path = ["ten"] },
                        ["sessionId"] = new() { Path = ["ses"] },
                        ["eventType"] = new() { Path = ["ev"] },
                        ["timestamp"] = new() { Path = ["ts"] },
                        ["eventId"] = new() { Path = ["id"] },
                        ["dimensions.sku"] = new() { Path = ["sku"] },
                    },
                },
            },
        };
        ProjectCatalog catalog = new(opts, ProjectContext.Compile("default", opts));
        ParquetSourceMappings mappings = new(opts, catalog);
        ParquetProjectMapping mapping = mappings.Find("p")!;
        Assert.Null(mapping.BindColumns(["ten", "ten"]));
        Assert.Null(mapping.BindColumns(["ten", ""]));
        Assert.Equal("", ParquetProjectMapping.FormatCell(ParquetColumnKind.String, ParquetCell.Null));
        Assert.Equal("42", ParquetProjectMapping.FormatCell(ParquetColumnKind.Int64, ParquetCell.FromInt64(42)));
        Assert.Equal("3.5", ParquetProjectMapping.FormatCell(ParquetColumnKind.Double, ParquetCell.FromDouble(3.5)));
        Assert.Equal("true", ParquetProjectMapping.FormatCell(ParquetColumnKind.Boolean, ParquetCell.FromBoolean(true)));
        Assert.Equal("false", ParquetProjectMapping.FormatCell(ParquetColumnKind.Boolean, ParquetCell.FromBoolean(false)));
        Assert.Equal(string.Empty, ParquetProjectMapping.FormatCell((ParquetColumnKind)999, ParquetCell.FromString("x")));
        Assert.Contains("T", ParquetProjectMapping.FormatCell(ParquetColumnKind.TimestampMillisUtc, ParquetCell.FromTimestampUtc(Now)));
        mappings.ReplaceFrom(new(opts, catalog));

        TelemetryEngineOptions badMappings = new() { EnableParquetImport = true, ParquetSourceMappings = null! };
        Assert.Throws<InvalidOperationException>(() => new ParquetSourceMappings(badMappings, catalog));
        badMappings.ParquetSourceMappings = new() { ["unknown"] = opts.ParquetSourceMappings["p"] };
        Assert.Throws<InvalidOperationException>(() => new ParquetSourceMappings(badMappings, catalog));

        TelemetryEngineOptions refOpts = new()
        {
            Dimensions = [new() { Name = "sku", Type = "String" }],
            ReferenceTables = [new() { Name = "products", JoinColumn = "sku", Attributes = [new() { Name = "category" }] }],
        };
        ReferenceTable table = new ReferenceTableRegistry(refOpts, new DimensionRegistry(refOpts)).Find("products")!;

        Assert.Equal(400, ParquetImporter.ParseReferenceRows(Array.Empty<byte>(), table, "p", "bad\n", 10).StatusCode);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows("PAR1bad"u8.ToArray(), table, "p", "t1", 10).StatusCode);

        static async Task<byte[]> BuildPqAsync(ParquetColumnSpec[] cols, ParquetCell[][] rows)
        {
            await using MemoryStream ms = new();
            await using ParquetStreamWriter w = new(ms, cols, ParquetCompressionKind.Snappy, 10);
            for (int i = 0; i < rows.Length; i++)
            {
                await w.WriteRowAsync(rows[i], CancellationToken.None);
            }
            await w.CompleteAsync(CancellationToken.None);
            return ms.ToArray();
        }

        byte[] emptyPq = await BuildPqAsync([new("sku", ParquetColumnKind.String, false), new("category", ParquetColumnKind.String, false)], []);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(emptyPq, table, "p", "t1", 10).StatusCode);

        byte[] twoRows = await BuildPqAsync(
            [new("sku", ParquetColumnKind.String, false), new("category", ParquetColumnKind.String, false)],
            [
                [ParquetCell.FromString("a"), ParquetCell.FromString("c1")],
                [ParquetCell.FromString("b"), ParquetCell.FromString("c2")],
            ]);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(twoRows, table, "p", "t1", 1).StatusCode);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(twoRows, table, "p", "", 10).StatusCode);

        byte[] dupTenant = await BuildPqAsync(
            [new("tenantId", ParquetColumnKind.String, false), new("tenant_id", ParquetColumnKind.String, false), new("sku", ParquetColumnKind.String, false), new("category", ParquetColumnKind.String, false)],
            [[ParquetCell.FromString("t1"), ParquetCell.FromString("t1"), ParquetCell.FromString("a"), ParquetCell.FromString("c1")]]);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(dupTenant, table, "p", null, 10).StatusCode);

        byte[] dupKey = await BuildPqAsync(
            [new("key", ParquetColumnKind.String, false), new("sku", ParquetColumnKind.String, false), new("category", ParquetColumnKind.String, false)],
            [[ParquetCell.FromString("a"), ParquetCell.FromString("a"), ParquetCell.FromString("c1")]]);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(dupKey, table, "p", "t1", 10).StatusCode);

        byte[] unknownCol = await BuildPqAsync(
            [new("sku", ParquetColumnKind.String, false), new("extra", ParquetColumnKind.String, false)],
            [[ParquetCell.FromString("a"), ParquetCell.FromString("x")]]);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(unknownCol, table, "p", "t1", 10).StatusCode);

        byte[] noAttr = await BuildPqAsync([new("sku", ParquetColumnKind.String, false)], [[ParquetCell.FromString("a")]]);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(noAttr, table, "p", "t1", 10).StatusCode);

        byte[] ctrlTenant = await BuildPqAsync(
            [new("tenantId", ParquetColumnKind.String, false), new("sku", ParquetColumnKind.String, false), new("category", ParquetColumnKind.String, false)],
            [[ParquetCell.FromString("bad\n"), ParquetCell.FromString("a"), ParquetCell.FromString("c1")]]);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(ctrlTenant, table, "p", null, 10).StatusCode);

        byte[] badKey = await BuildPqAsync(
            [new("sku", ParquetColumnKind.String, false), new("category", ParquetColumnKind.String, false)],
            [[ParquetCell.FromString("bad\n"), ParquetCell.FromString("c1")]]);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(badKey, table, "p", "t1", 10).StatusCode);

        byte[] hugeVal = await BuildPqAsync(
            [new("sku", ParquetColumnKind.String, false), new("category", ParquetColumnKind.String, false)],
            [[ParquetCell.FromString("s1"), ParquetCell.FromString(new string('v', ReferenceTableRegistry.MaxValueLength + 1))]]);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(hugeVal, table, "p", "t1", 10).StatusCode);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ParquetObjectRangeReader.ReadRowGroupAsync(8, 0, 4096, (_, _, _) => Task.FromResult(Array.Empty<byte>()), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ParquetObjectRangeReader.ReadRowGroupAsync(5000, 0, 4096, (_, _, _) => Task.FromResult(Array.Empty<byte>()), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ParquetObjectRangeReader.ReadRowGroupAsync(100, 0, 4096, (_, _, _) => Task.FromResult(new byte[10]), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
        {
            byte[] badTail = new byte[100];
            badTail[96] = (byte)'P'; badTail[97] = (byte)'A'; badTail[98] = (byte)'R'; badTail[99] = (byte)'1';
            BitConverter.TryWriteBytes(badTail.AsSpan(92, 4), 5000);
            return ParquetObjectRangeReader.ReadRowGroupAsync(100, 0, 4096, (_, _, _) => Task.FromResult(badTail), CancellationToken.None);
        });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
        {
            byte[] noHead = (byte[])emptyPq.Clone();
            noHead[0] = (byte)'X';
            return ParquetObjectRangeReader.ReadRowGroupAsync(noHead.Length, 0, 4096, (s, c, _) => Task.FromResult(noHead.AsSpan((int)s, c).ToArray()), CancellationToken.None);
        });
        ParquetRowGroupBatch emptyBatch = await ParquetObjectRangeReader.ReadRowGroupAsync(
            emptyPq.Length, 0, 4096, (s, c, _) => Task.FromResult(emptyPq.AsSpan((int)s, c).ToArray()), CancellationToken.None);
        Assert.Empty(emptyBatch.Rows);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ParquetObjectRangeReader.ReadRowGroupAsync(emptyPq.Length, 4, 4096, (s, c, _) => Task.FromResult(emptyPq.AsSpan((int)s, c).ToArray()), CancellationToken.None));

        await using StrictNoQuarantineFactory strictFactory = new();
        using HttpClient strictClient = strictFactory.CreateClient();

        using (HttpRequestMessage overLen = Request(new byte[4_097], "srv-no-pq"))
        {
            using HttpResponseMessage r = await strictClient.SendAsync(overLen);
            Assert.Equal((HttpStatusCode)413, r.StatusCode);
        }
        using (HttpRequestMessage streamOver = new(HttpMethod.Post, "/api/v1/telemetry/import/parquet"))
        {
            streamOver.Headers.Add("X-Project-Key", "srv-pq");
            streamOver.Content = new StreamContent(new MemoryStream(new byte[4_097]));
            streamOver.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.apache.parquet");
            using HttpResponseMessage r = await strictClient.SendAsync(streamOver);
            Assert.Equal((HttpStatusCode)413, r.StatusCode);
        }
        using (HttpRequestMessage missingRef = Request(twoRows, "srv-pq", suffix: "?referenceTable=missing"))
        {
            using HttpResponseMessage r = await strictClient.SendAsync(missingRef);
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }
        using (HttpRequestMessage badRef = Request(emptyPq, "srv-pq", suffix: "?referenceTable=products&tenantId=t1"))
        {
            using HttpResponseMessage r = await strictClient.SendAsync(badRef);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }
        using (HttpRequestMessage noMap = Request(twoRows, "srv-no-pq"))
        {
            using HttpResponseMessage r = await strictClient.SendAsync(noMap);
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }
        using (HttpRequestMessage badOnErr = Request(twoRows, "srv-pq", suffix: "?onError=invalid"))
        {
            using HttpResponseMessage r = await strictClient.SendAsync(badOnErr);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }
        using (HttpRequestMessage qDisabled = Request(twoRows, "srv-pq", suffix: "?onError=quarantine"))
        {
            using HttpResponseMessage r = await strictClient.SendAsync(qDisabled);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }

        await using EndpointFactory mapFactory = new();
        using HttpClient mapClient = mapFactory.CreateClient();
        QuarantineStore qStore = mapFactory.Services.GetRequiredService<QuarantineStore>();
        Assert.Equal(
            QuarantineRecordOutcome.Stored,
            qStore.TryRecord("no_pq", "parquet", "http-parquet", 0, "transient", "{}"u8.ToArray(), null, DateTime.UtcNow, out Guid missingMapQId));
        using HttpRequestMessage missReplay = new(HttpMethod.Post, $"/api/v1/telemetry/quarantine/{missingMapQId}/replay");
        missReplay.Headers.Add("X-Project-Key", "srv-no-pq");
        using HttpResponseMessage missReplayResp = await mapClient.SendAsync(missReplay);
        Assert.Equal(HttpStatusCode.NotFound, missReplayResp.StatusCode);
    }

    private sealed class StrictNoQuarantineFactory : NoDatabaseWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:EnableParquetImport", "true");
            builder.UseSetting("TelemetryEngine:MaxParquetImportBytes", "4096");
            builder.UseSetting("TelemetryEngine:EnableQuarantine", "false");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:projectId:Default", "p");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:tenantId:Path:0", "ten");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:sessionId:Path:0", "ses");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:eventType:Path:0", "ev");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:timestamp:Path:0", "ts");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:eventId:Path:0", "id");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ProjectId", "p");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:Dimensions:0:Name", "sku");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:Dimensions:0:Type", "String");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ReferenceTables:0:Name", "products");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ReferenceTables:0:JoinColumn", "sku");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ReferenceTables:0:Attributes:0:Name", "category");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:1:ProjectId", "no_pq");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Key", "srv-pq");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:ProjectId", "p");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Key", "srv-no-pq");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:ProjectId", "no_pq");
        }
    }

    private static HttpRequestMessage Request(
        byte[] body,
        string apiKey,
        string contentType = "application/vnd.apache.parquet",
        string suffix = "")
    {
        HttpRequestMessage msg = new(HttpMethod.Post, "/api/v1/telemetry/import/parquet" + suffix);
        msg.Headers.Add("X-Project-Key", apiKey);
        msg.Content = new ByteArrayContent(body);
        msg.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return msg;
    }

    private static async Task<byte[]> BuildParquetBytesAsync(int rowsCount, int rowsPerGroup, int brokenRowIndex)
    {
        ParquetColumnSpec[] cols =
        [
            new("ten", ParquetColumnKind.String, false),
            new("ses", ParquetColumnKind.String, false),
            new("ev", ParquetColumnKind.String, false),
            new("ts", ParquetColumnKind.TimestampMillisUtc, false),
            new("id", ParquetColumnKind.String, false),
            new("sku", ParquetColumnKind.String, true),
        ];
        await using MemoryStream ms = new();
        await using ParquetStreamWriter writer = new(ms, cols, ParquetCompressionKind.Snappy, maxRowsPerGroup: rowsPerGroup);
        for (int i = 0; i < rowsCount; i++)
        {
            await writer.WriteRowAsync(
            [
                ParquetCell.FromString("t1"),
                ParquetCell.FromString($"s{i}"),
                ParquetCell.FromString("buy"),
                ParquetCell.FromTimestampUtc(DateTime.UtcNow.AddMinutes(-i - 1)),
                ParquetCell.FromString(i == brokenRowIndex ? "not-a-guid" : Guid.NewGuid().ToString("D")),
                ParquetCell.FromString($"sku_{i}"),
            ], CancellationToken.None);
        }
        await writer.CompleteAsync(CancellationToken.None);
        return ms.ToArray();
    }

    private static async Task<byte[]> BuildReferenceParquetAsync()
    {
        ParquetColumnSpec[] cols =
        [
            new("sku", ParquetColumnKind.String, false),
            new("category", ParquetColumnKind.String, false),
        ];
        await using MemoryStream ms = new();
        await using ParquetStreamWriter writer = new(ms, cols, ParquetCompressionKind.Zstd, maxRowsPerGroup: 10);
        await writer.WriteRowAsync([ParquetCell.FromString("sku_1"), ParquetCell.FromString("shoes")], CancellationToken.None);
        await writer.CompleteAsync(CancellationToken.None);
        return ms.ToArray();
    }

    private sealed class StubRefWriter : IReferenceAttributeWriter
    {
        public int Writes { get; private set; }
        public Task WriteAsync(string projectId, IReadOnlyList<ReferenceAttributeRow> rows, DateTime updatedAtUtc, CancellationToken cancellationToken)
        {
            Writes++;
            return Task.CompletedTask;
        }
    }

    private sealed class EndpointFactory : NoDatabaseWebFactory
    {
        public StubRefWriter RefWriter { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:EnableParquetImport", "true");
            builder.UseSetting("TelemetryEngine:EnableQuarantine", "true");
            builder.UseSetting("TelemetryEngine:Dimensions:0:Name", "sku");
            builder.UseSetting("TelemetryEngine:Dimensions:0:Type", "String");
            builder.UseSetting("TelemetryEngine:ReferenceTables:0:Name", "products");
            builder.UseSetting("TelemetryEngine:ReferenceTables:0:JoinColumn", "sku");
            builder.UseSetting("TelemetryEngine:ReferenceTables:0:Attributes:0:Name", "category");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:projectId:Default", "p");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:tenantId:Path:0", "ten");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:sessionId:Path:0", "ses");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:eventType:Path:0", "ev");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:timestamp:Path:0", "ts");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:eventId:Path:0", "id");
            builder.UseSetting("TelemetryEngine:ParquetSourceMappings:p:Fields:dimensions.sku:Path:0", "sku");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Key", "pub-pq");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Scope", "public");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:ProjectId", "p");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Key", "srv-pq");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:ProjectId", "p");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ProjectId", "p");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:Dimensions:0:Name", "sku");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:Dimensions:0:Type", "String");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ReferenceTables:0:Name", "products");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ReferenceTables:0:JoinColumn", "sku");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ReferenceTables:0:Attributes:0:Name", "category");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:1:ProjectId", "no_pq");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:Key", "srv-no-pq");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:ProjectId", "no_pq");
            builder.ConfigureServices(services => services.AddSingleton<IReferenceAttributeWriter>(RefWriter));
        }
    }

    [Fact]
    public async Task ParquetResponseCodesExactBoundariesAndCoordinatorValidationEnforceContracts()
    {
        Assert.True(new ParquetImportResponse(2, 10, null).Complete);
        Assert.Equal(3, new ParquetImportResponse(2, 10, null).NextRecord);
        Assert.False(new ParquetImportResponse(0, 0, "body_too_large").Complete);
        Assert.Equal(413, new ParquetImportResponse(0, 0, "body_too_large").StatusCode);
        Assert.Equal(413, new ParquetImportResponse(0, 0, "record_too_large").StatusCode);
        Assert.Equal(413, new ParquetImportResponse(0, 0, "quarantine_payload_too_large").StatusCode);
        Assert.Equal(429, new ParquetImportResponse(0, 0, "quarantine_full").StatusCode);
        Assert.Equal(503, new ParquetImportResponse(0, 0, "quarantine_unavailable").StatusCode);
        Assert.Equal(400, new ParquetImportResponse(0, 0, "invalid_parquet").StatusCode);

        TelemetryEngineOptions refOpts = new()
        {
            Dimensions = [new() { Name = "sku", Type = "String" }],
            ReferenceTables = [new() { Name = "products", JoinColumn = "sku", Attributes = [new() { Name = "category" }] }],
        };
        ReferenceTable table = new ReferenceTableRegistry(refOpts, new DimensionRegistry(refOpts)).Find("products")!;

        await using MemoryStream pqMs = new();
        await using (ParquetStreamWriter w = new(pqMs, [new("sku", ParquetColumnKind.String, false), new("category", ParquetColumnKind.String, false)], ParquetCompressionKind.Snappy, 10))
        {
            await w.WriteRowAsync([ParquetCell.FromString("s1"), ParquetCell.FromString("c1")], CancellationToken.None);
            await w.CompleteAsync(CancellationToken.None);
        }
        byte[] pqBytes = pqMs.ToArray();

        // Exact 12-byte corrupt magic & exact 256 vs 257 tenantId boundary!
        Assert.Equal(400, ParquetImporter.ParseReferenceRows("PAR1xxxxxxxx"u8.ToArray(), table, "p", "t1", 10).StatusCode);
        Assert.Equal(200, ParquetImporter.ParseReferenceRows(pqBytes, table, "p", new string('t', 256), 10).StatusCode);
        Assert.Equal(400, ParquetImporter.ParseReferenceRows(pqBytes, table, "p", new string('t', 257), 10).StatusCode);

        string dir = Path.Combine(Path.GetTempPath(), "nealytics-pq-coord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            TelemetryEngineOptions jobOpts = new() { EnableParquetImport = true, EnableImportJobs = true };
            ProjectCatalog catalog = new(jobOpts, ProjectContext.Compile("default", jobOpts));
            ImportJobLimits limits = ImportJobLimits.Create(jobOpts);
            using ImportJobJournal journal = new(dir);
            using ImportJobStore store = new(journal, limits.Jobs);
            using ImportJobCoordinator coordinator = new(store, new ImportJobContracts(jobOpts, catalog, limits), limits);

            string srcId = new('A', 64);
            string hash = new('B', 64);
            Assert.Equal(400, (await coordinator.AppendParquetAsync(
                new(Guid.NewGuid(), Guid.NewGuid(), srcId, 10, 0), "default", new('C', 64), -1, hash,
                () => Task.FromResult(new NdjsonImportResponse(0, 0, null)), CancellationToken.None)).StatusCode);
            Assert.Equal(400, (await coordinator.AppendParquetAsync(
                new(Guid.NewGuid(), Guid.NewGuid(), srcId, 10, 0), "default", new('C', 64), 11, hash,
                () => Task.FromResult(new NdjsonImportResponse(0, 0, null)), CancellationToken.None)).StatusCode);
            Assert.Equal(400, (await coordinator.AppendParquetAsync(
                new(Guid.NewGuid(), Guid.NewGuid(), srcId, 10, 0), "default", new('C', 64), 10, "not-a-hash",
                () => Task.FromResult(new NdjsonImportResponse(0, 0, null)), CancellationToken.None)).StatusCode);

            Guid rejectedJobId = Guid.NewGuid();
            ImportJobResult rej = await coordinator.AppendParquetAsync(
                new(rejectedJobId, Guid.NewGuid(), srcId, 10, 0), "default", new('C', 64), 10, hash,
                () => Task.FromResult(new NdjsonImportResponse(0, 0, "invalid_parquet")), CancellationToken.None);
            Assert.Equal(400, rej.StatusCode);
            Assert.Equal("rejected", rej.Job!.State);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
