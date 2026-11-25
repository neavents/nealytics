using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.KafkaIngestion;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Features.SourceMapping;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage.Wal;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class QuarantineParanoidTests
{
    [Fact]
    public void LimitsValidationKafkaPoisonPolicyAndQuarantineEntryInvariantsEnforceAllBounds()
    {
        Assert.Throws<ArgumentNullException>(() => QuarantineLimits.Create(null!));
        foreach (int invalidCount in new[] { -1, 0, 4_097 })
        {
            Assert.Throws<InvalidOperationException>(() =>
                QuarantineLimits.Create(new TelemetryEngineOptions { QuarantineMaxRecords = invalidCount }));
        }
        foreach (int invalidBytes in new[] { 0, 255, 65_537 })
        {
            Assert.Throws<InvalidOperationException>(() =>
                QuarantineLimits.Create(new TelemetryEngineOptions { QuarantineMaxPayloadBytes = invalidBytes }));
        }
        QuarantineLimits minLimits = QuarantineLimits.Create(new TelemetryEngineOptions
        {
            QuarantineMaxRecords = 1,
            QuarantineMaxPayloadBytes = 256
        });
        QuarantineLimits maxLimits = QuarantineLimits.Create(new TelemetryEngineOptions
        {
            QuarantineMaxRecords = 4_096,
            QuarantineMaxPayloadBytes = 65_536
        });
        Assert.Equal(1, minLimits.MaxRecords);
        Assert.Equal(256, minLimits.MaxPayloadBytes);
        Assert.Equal(4_096, maxLimits.MaxRecords);
        Assert.Equal(65_536, maxLimits.MaxPayloadBytes);

        QuarantineLimits validLimits = QuarantineLimits.Create(new TelemetryEngineOptions
        {
            QuarantineMaxRecords = 64,
            QuarantineMaxPayloadBytes = 512
        });

        // Kafka PoisonPolicy bounds
        var kOpts = new TelemetryEngineOptions
        {
            IngestionKeys = [new() { Key = "k1", Scope = "server", ProjectId = "p" }],
            ProjectSchemas = [new() { ProjectId = "p" }]
        };
        var keys = new ApiKeyValidator(Microsoft.Extensions.Options.Options.Create(kOpts), NullLogger<ApiKeyValidator>.Instance);
        var projects = new ProjectCatalog(kOpts, ProjectContext.Compile("baseline", kOpts));
        var badPolicyKafka = new KafkaConnectorOptions
        {
            Enabled = true, BootstrapServers = "localhost:9092", Topic = "events", GroupId = "g",
            ProjectKey = "k1", SecurityProtocol = "plaintext", PoisonPolicy = "drop"
        };
        Assert.Throws<InvalidOperationException>(() => KafkaConnectorSettings.Create(badPolicyKafka, keys, projects, true));
        badPolicyKafka.PoisonPolicy = "quarantine";
        Assert.Throws<InvalidOperationException>(() => KafkaConnectorSettings.Create(badPolicyKafka, keys, projects, false));
        _ = KafkaConnectorSettings.Create(badPolicyKafka, keys, projects, true);

        // ConfigurationValidationRunner validates EnableQuarantine limits & Kafka PoisonPolicy.
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-d8-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var badCli = new Dictionary<string, string?>
            {
                ["TelemetryEngine:JwtSymmetricKey"] = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                ["TelemetryEngine:EnableQuarantine"] = "true",
                ["TelemetryEngine:QuarantineMaxRecords"] = "0"
            };
            using StringWriter swOut = new();
            using StringWriter swErr = new();
            Assert.True(ConfigurationValidationRunner.TryRun(["--validate-config"], dir, badCli, swOut, swErr, out int badExit));
            Assert.Equal(1, badExit);

            var goodCli = new Dictionary<string, string?>
            {
                ["TelemetryEngine:JwtSymmetricKey"] = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                ["TelemetryEngine:EnableQuarantine"] = "true",
                ["TelemetryEngine:QuarantineMaxRecords"] = "16",
                ["TelemetryEngine:QuarantineMaxPayloadBytes"] = "512"
            };
            using StringWriter swOkOut = new();
            using StringWriter swOkErr = new();
            Assert.True(ConfigurationValidationRunner.TryRun(["--validate-config"], dir, goodCli, swOkOut, swOkErr, out int okExit));
            Assert.Equal(0, okExit);
        }
        finally
        {
            Directory.Delete(dir, true);
        }

        // QuarantineEntry validation exact inclusive boundaries & failure matrix.
        string okPayload = Convert.ToBase64String("{}"u8.ToArray());
        var validEntry = new QuarantineEntry(Guid.NewGuid(), "p", "ndjson", "upload", 1, "invalid_json", okPayload, null, DateTime.UtcNow);
        validEntry.Validate(validLimits);
        (validEntry with
        {
            ProjectId = new string('p', 256),
            SourceName = new string('s', 512),
            Position = 0,
            Error = new string('e', 256),
            PayloadBase64 = Convert.ToBase64String(new byte[512]),
            SourceKind = "csv",
            CsvHeader = JsonSerializer.Serialize(new[] { new string('x', 4_090) }, TelemetryAotContext.Default.StringArray)
        }).Validate(validLimits);
        (validEntry with
        {
            SourceKind = "csv",
            CsvHeader = JsonSerializer.Serialize(Enumerable.Range(0, 256).Select(i => "c" + i).ToArray(), TelemetryAotContext.Default.StringArray)
        }).Validate(validLimits);

        string longHeader = JsonSerializer.Serialize(new[] { new string('x', 4_100) }, TelemetryAotContext.Default.StringArray);
        string tooManyHeaderCols = JsonSerializer.Serialize(Enumerable.Range(0, 257).Select(i => "c" + i).ToArray(), TelemetryAotContext.Default.StringArray);
        foreach (var bad in new[]
        {
            validEntry with { Id = Guid.Empty },
            validEntry with { ProjectId = "" },
            validEntry with { ProjectId = new string('p', 257) },
            validEntry with { SourceKind = "parquet" },
            validEntry with { SourceName = "" },
            validEntry with { SourceName = new string('s', 513) },
            validEntry with { Position = -1 },
            validEntry with { Error = "" },
            validEntry with { Error = new string('e', 257) },
            validEntry with { PayloadBase64 = "" },
            validEntry with { PayloadBase64 = "not-base64!!!" },
            validEntry with { PayloadBase64 = Convert.ToBase64String(new byte[513]) },
            validEntry with { SourceKind = "ndjson", CsvHeader = "[\"a\"]" },
            validEntry with { SourceKind = "csv", CsvHeader = longHeader },
            validEntry with { SourceKind = "csv", CsvHeader = "{bad" },
            validEntry with { SourceKind = "csv", CsvHeader = "null" },
            validEntry with { SourceKind = "csv", CsvHeader = "[]" },
            validEntry with { SourceKind = "csv", CsvHeader = tooManyHeaderCols }
        })
        {
            Assert.Throws<InvalidDataException>(() => bad.Validate(validLimits));
        }
    }

    [Fact]
    public async Task QuarantineJournalAndStoreEnforceDurabilityChecksumsCapsAndFailClosedFaultLatch()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-d8-journal-" + Guid.NewGuid().ToString("N"), "nested");
        var limits = new QuarantineLimits(2, 256);

        try
        {
            // Missing nested parent dirs created cleanly + lease prevents concurrent owner.
            using (var journal = new QuarantineJournal(dir))
            {
                Assert.Throws<IOException>(() => new QuarantineJournal(dir));

                string qDir = Path.Combine(Path.GetFullPath(dir), "quarantine");
                // Exactly MaxRecords (2) valid temp files succeed & get cleaned on Load.
                File.WriteAllText(Path.Combine(qDir, Guid.NewGuid().ToString("N") + ".tmp"), "partial1");
                File.WriteAllText(Path.Combine(qDir, Guid.NewGuid().ToString("N") + ".tmp"), "partial2");
                Assert.Empty(journal.Load(limits).ToArray());
                Assert.Empty(Directory.GetFiles(qDir, "*.tmp"));

                // Exact 65-byte empty-payload .json manifest (sha256 + newline, no json) fails framing check.
                byte[] emptyFramed = new byte[65];
                Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData([])), emptyFramed.AsSpan(0, 64));
                emptyFramed[64] = (byte)'\n';
                string emptyJsonFile = Path.Combine(qDir, Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllBytes(emptyJsonFile, emptyFramed);
                Assert.Throws<InvalidDataException>(() => journal.Load(limits).ToArray());
                File.Delete(emptyJsonFile);

                // Non-GUID temp file fails recovery cleanly.
                string badTmp = Path.Combine(qDir, "notguid.tmp");
                File.WriteAllText(badTmp, "x");
                Assert.Throws<InvalidDataException>(() => journal.Load(limits).ToArray());
                File.Delete(badTmp);

                // Excess temp files (> limit) fail cleanly.
                string[] extraTmps = Enumerable.Range(0, 3).Select(_ => Path.Combine(qDir, Guid.NewGuid().ToString("N") + ".tmp")).ToArray();
                foreach (string f in extraTmps) File.WriteAllText(f, "x");
                Assert.Throws<InvalidDataException>(() => journal.Load(limits).ToArray());
                foreach (string f in extraTmps) File.Delete(f);
            }

            // Store persistence across restart + tampered file / mismatch ID detection.
            Guid savedId;
            using (var store1 = new QuarantineStore(new QuarantineJournal(dir), limits))
            {
                Assert.Equal(QuarantineRecordOutcome.PayloadTooLarge,
                    store1.TryRecord("p", "kafka", "t:0", 0, "   ", new byte[300], null, DateTime.UtcNow, out _));
                Assert.Equal(QuarantineRecordOutcome.Stored,
                    store1.TryRecord("p", "kafka", "t:0", 1, new string('e', 300), "{bad}"u8.ToArray(), null, DateTime.UtcNow, out savedId));
                Assert.Equal(QuarantineRecordOutcome.Stored,
                    store1.TryRecord("other", "ndjson", "upload", 2, "invalid_json", "{}"u8.ToArray(), null, DateTime.UtcNow, out _));
                Assert.Equal(QuarantineRecordOutcome.Full,
                    store1.TryRecord("p", "ndjson", "upload", 3, "invalid_json", "{}"u8.ToArray(), null, DateTime.UtcNow, out _));
                Assert.Equal(2, store1.Count);
            }

            // Exceeding limit across restart fails Load cleanly.
            Assert.Throws<InvalidDataException>(() => new QuarantineStore(new QuarantineJournal(dir), new QuarantineLimits(1, 256)));

            // Tampering checksum triggers InvalidDataException on startup load.
            string qPath = Path.Combine(Path.GetFullPath(dir), "quarantine");
            string file = Path.Combine(qPath, savedId.ToString("N") + ".json");
            byte[] bytes = File.ReadAllBytes(file);
            bytes[^2] ^= 0x01;
            File.WriteAllBytes(file, bytes);
            Assert.Throws<InvalidDataException>(() => new QuarantineStore(new QuarantineJournal(dir), limits));

            // Identity mismatch triggers InvalidDataException.
            File.Delete(file);
            using (var s = new QuarantineStore(new QuarantineJournal(dir), limits))
            {
                s.TryRecord("p", "kafka", "t:0", 1, "bad", "{bad}"u8.ToArray(), null, DateTime.UtcNow, out Guid id);
                string wrongName = Path.Combine(qPath, Guid.NewGuid().ToString("N") + ".json");
                File.Move(Path.Combine(qPath, id.ToString("N") + ".json"), wrongName);
                File.WriteAllBytes(Path.Combine(qPath, Guid.NewGuid().ToString("N") + ".json"), [1, 2, 3]);
            }
            Assert.Throws<InvalidDataException>(() => new QuarantineStore(new QuarantineJournal(dir), limits));

            // Empty json framing fail cleanly + I/O fault latches store fail-closed.
            foreach (string f in Directory.GetFiles(qPath, "*.json")) File.Delete(f);
            bool failWrite = false;
            var faultJournal = new QuarantineJournal(
                dir,
                (p, m) => new FileStream(p, m, FileAccess.ReadWrite, FileShare.Read),
                _ => { },
                (src, dst) =>
                {
                    if (failWrite) throw new IOException("disk full");
                    File.Move(src, dst, true);
                },
                path =>
                {
                    if (failWrite) throw new IOException("unlink failed");
                    File.Delete(path);
                });
            using var storeFault = new QuarantineStore(faultJournal, limits);
            Assert.Equal(QuarantineRecordOutcome.Stored, storeFault.TryRecord("p", "kafka", "t:0", 1, "bad", "{}"u8.ToArray(), null, DateTime.UtcNow, out Guid faultId));
            failWrite = true;
            Assert.Equal(QuarantineRecordOutcome.Faulted, storeFault.TryRecord("p", "kafka", "t:0", 2, "bad", "{}"u8.ToArray(), null, DateTime.UtcNow, out _));
            Assert.Equal(QuarantineRecordOutcome.Faulted, storeFault.TryRecord("p", "kafka", "t:0", 3, "bad", "{}"u8.ToArray(), null, DateTime.UtcNow, out _));
            Assert.Throws<IOException>(() => storeFault.Find(faultId, "p"));
            Assert.Throws<IOException>(() => storeFault.List("p", 10, Guid.Empty, null));
            Assert.Throws<IOException>(() => storeFault.Delete(faultId, "p"));
            await storeFault.StopAsync(CancellationToken.None);
            storeFault.Dispose();
        }
        finally
        {
            string root = Path.GetDirectoryName(Path.GetFullPath(dir))!;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task EndpointsAndImportersSupportQuarantineUploadListInspectReplayDeleteAndFailClosedIsolation()
    {
        // Disabled host rejects ?onError=quarantine, unknown ?onError, and /quarantine returns 404.
        await using (var disabledFactory = new NdjsonImportHttpTests.Factory(configure: opts => opts.EnableCsvImport = false))
        {
            using var resPolicy = await disabledFactory.Client.PostAsync(
                "/api/v1/telemetry/import/ndjson?k=server-key&onError=bogus",
                new StringContent("{}\n", Encoding.UTF8, "application/x-ndjson"));
            Assert.Equal(HttpStatusCode.BadRequest, resPolicy.StatusCode);
            Assert.Contains("invalid_error_policy", await resPolicy.Content.ReadAsStringAsync());

            using var resDisabled = await disabledFactory.Client.PostAsync(
                "/api/v1/telemetry/import/ndjson?k=server-key&onError=quarantine",
                new StringContent("{}\n", Encoding.UTF8, "application/x-ndjson"));
            Assert.Equal(HttpStatusCode.BadRequest, resDisabled.StatusCode);
            Assert.Contains("quarantine_disabled", await resDisabled.Content.ReadAsStringAsync());

            using var resNotFound = await disabledFactory.Client.GetAsync("/api/v1/telemetry/quarantine?k=server-key");
            Assert.Equal(HttpStatusCode.NotFound, resNotFound.StatusCode);
        }

        // Enabled quarantine host with strict max 8 entries & max 512 bytes + project isolation ("p" vs "p2").
        await using var factory = new NdjsonImportHttpTests.Factory(records: 10, configure: opts =>
        {
            opts.EnableQuarantine = true;
            opts.QuarantineMaxRecords = 8;
            opts.QuarantineMaxPayloadBytes = 512;
            opts.EnableCsvImport = true;
            opts.MaxRequestBodyBytes = 16_384;
            opts.ProjectSchemas = [new() { ProjectId = "p" }, new() { ProjectId = "p2" }];
            opts.IngestionKeys.Add(new() { Key = "p2-key", Scope = "server", ProjectId = "p2", EventTypes = "action" });
            opts.CsvSourceMappings["p"] = new()
            {
                Fields = new()
                {
                    ["eventId"] = new() { Path = ["id"] },
                    ["timestamp"] = new() { Path = ["time"] },
                    ["projectId"] = new() { Default = "p" },
                    ["tenantId"] = new() { Path = ["tenant"] },
                    ["eventType"] = new() { Default = "action" }
                }
            };
        });
        var client = factory.Client;
        client.DefaultRequestHeaders.Add("X-Project-Key", "server-key");

        // Auth guards & invalid query parameter guards.
        using (var unauth = await factory.CreateClient().GetAsync("/api/v1/telemetry/quarantine"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        }
        foreach (string badQuery in new[] { "?limit=0", "?limit=101", "?after=bad", "?sourceKind=s3" })
        {
            using var r = await client.GetAsync("/api/v1/telemetry/quarantine" + badQuery);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }

        // Mixed NDJSON batch: valid1 + 5 distinct malformed/policy errors + valid2.
        string ValidEvent(string? proj = null, DateTime? ts = null) => JsonSerializer.Serialize(new
        {
            eventId = Guid.NewGuid(),
            timestamp = (ts ?? DateTime.UtcNow.AddMinutes(-2)).ToString("O"),
            projectId = proj ?? "p",
            tenantId = "t",
            eventType = "action"
        });
        string wrongProjEvent = ValidEvent(proj: "other");
        string ndjsonStream = string.Join('\n',
            ValidEvent(),
            "{not_json",
            "123",
            "{\"timestamp\":\"2026-01-01T00:00:00Z\"}",
            "{\"eventId\":\"" + Guid.NewGuid() + "\",\"timestamp\":\"not-date\"}",
            wrongProjEvent,
            ValidEvent()) + "\n";

        using (var ndRes = await client.PostAsync(
            "/api/v1/telemetry/import/ndjson?onError=quarantine",
            new StringContent(ndjsonStream, Encoding.UTF8, "application/x-ndjson")))
        {
            Assert.Equal(HttpStatusCode.Accepted, ndRes.StatusCode);
            var parsed = JsonSerializer.Deserialize(await ndRes.Content.ReadAsStringAsync(), TelemetryAotContext.Default.NdjsonImportResponse)!;
            Assert.Equal(2, parsed.AcceptedRecords);
            Assert.Equal(5, parsed.QuarantinedRecords);
            Assert.Equal(Encoding.UTF8.GetByteCount(ndjsonStream), parsed.NextByteOffset);
        }

        // Mixed CSV batch: valid1 + column_count error + valid2 (2 more accepted, 1 quarantined -> total 6 quarantined!).
        byte[] csvBom = [0xEF, 0xBB, 0xBF];
        string csvText = "id,time,tenant\n"
            + $"{Guid.NewGuid()},2026-01-01T00:00:00Z,t\n"
            + "broken,col\n"
            + $"{Guid.NewGuid()},2026-01-01T00:00:02Z,t\n";
        byte[] csvPayload = [.. csvBom, .. Encoding.UTF8.GetBytes(csvText)];
        using (var csvRes = await client.PostAsync(
            "/api/v1/telemetry/import/csv?onError=quarantine",
            new ByteArrayContent(csvPayload) { Headers = { ContentType = new("text/csv") } }))
        {
            Assert.Equal(HttpStatusCode.Accepted, csvRes.StatusCode);
            var parsed = JsonSerializer.Deserialize(await csvRes.Content.ReadAsStringAsync(), TelemetryAotContext.Default.CsvImportResponse)!;
            Assert.Equal(2, parsed.AcceptedRecords);
            Assert.Equal(1, parsed.QuarantinedRecords);
            Assert.Equal(csvPayload.Length, parsed.NextByteOffset);
        }

        // Paginate quarantine items across ?limit=2 & filter ?sourceKind=csv & cross-project 404 isolation.
        var page1 = JsonSerializer.Deserialize(
            await (await client.GetAsync("/api/v1/telemetry/quarantine?limit=2")).Content.ReadAsStringAsync(),
            TelemetryAotContext.Default.QuarantinePageResponse)!;
        Assert.Equal(2, page1.Items.Length);
        Assert.NotNull(page1.NextAfter);

        var csvPage = JsonSerializer.Deserialize(
            await (await client.GetAsync("/api/v1/telemetry/quarantine?sourceKind=csv")).Content.ReadAsStringAsync(),
            TelemetryAotContext.Default.QuarantinePageResponse)!;
        var csvEntryItem = Assert.Single(csvPage.Items);

        // Foreign project p2 cannot inspect, replay, or delete p's entry.
        using var foreignClient = factory.CreateClient();
        foreignClient.DefaultRequestHeaders.Add("X-Project-Key", "p2-key");
        Assert.Equal(HttpStatusCode.NotFound, (await foreignClient.GetAsync("/api/v1/telemetry/quarantine/" + csvEntryItem.QuarantineId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await foreignClient.PostAsync($"/api/v1/telemetry/quarantine/{csvEntryItem.QuarantineId}/replay", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await foreignClient.DeleteAsync($"/api/v1/telemetry/quarantine/{csvEntryItem.QuarantineId}")).StatusCode);

        // Detail inspect + unfixable CSV entry replay -> 422 retained in store.
        var detail = JsonSerializer.Deserialize(
            await (await client.GetAsync("/api/v1/telemetry/quarantine/" + csvEntryItem.QuarantineId)).Content.ReadAsStringAsync(),
            TelemetryAotContext.Default.QuarantineDetailResponse)!;
        Assert.Equal("[\"id\",\"time\",\"tenant\"]", detail.CsvHeader);
        using (var failReplay = await client.PostAsync($"/api/v1/telemetry/quarantine/{csvEntryItem.QuarantineId}/replay", null))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, failReplay.StatusCode);
        }

        // Inject a fixable Kafka + CSV quarantine record (e.g. policy-rejected only temporarily, OR valid canonical record recorded manually into store) -> replay returns 202 + removes from store.
        var store = factory.Services.GetRequiredService<QuarantineStore>();
        byte[] fixableNdjson = Encoding.UTF8.GetBytes(ValidEvent(proj: "p"));
        store.TryRecord("p", "kafka", "events:0", 99, "transient_test", fixableNdjson, null, DateTime.UtcNow, out Guid replayId);
        using (var okReplay = await client.PostAsync($"/api/v1/telemetry/quarantine/{replayId}/replay", null))
        {
            Assert.Equal(HttpStatusCode.Accepted, okReplay.StatusCode);
            var replayBody = JsonSerializer.Deserialize(await okReplay.Content.ReadAsStringAsync(), TelemetryAotContext.Default.QuarantineReplayResponse)!;
            Assert.Equal(replayId, replayBody.QuarantineId);
            Assert.NotEqual(Guid.Empty, replayBody.EventId);
        }
        Assert.Null(store.Find(replayId, "p"));
        Assert.Equal(5, factory.Wal.UncommittedRecordCount);

        // Delete remaining CSV entry -> 204 No Content -> next GET returns 404.
        using (var delRes = await client.DeleteAsync($"/api/v1/telemetry/quarantine/{csvEntryItem.QuarantineId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/telemetry/quarantine/{csvEntryItem.QuarantineId}")).StatusCode);

        // Fill remaining 3 slots to hit max 8, then verify NDJSON & CSV stop fail-closed with 429 quarantine_full.
        while (store.Count < 8)
        {
            store.TryRecord("p", "ndjson", "fill", store.Count, "err", "{bad}"u8.ToArray(), null, DateTime.UtcNow, out _);
        }
        using (var fullNd = await client.PostAsync(
            "/api/v1/telemetry/import/ndjson?onError=quarantine",
            new StringContent("{bad}\n", Encoding.UTF8, "application/x-ndjson")))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, fullNd.StatusCode);
            Assert.Contains("quarantine_full", await fullNd.Content.ReadAsStringAsync());
        }
        using (var fullCsv = await client.PostAsync(
            "/api/v1/telemetry/import/csv?onError=quarantine",
            new StringContent("id,time,tenant\nbad\n", Encoding.UTF8, "text/csv")))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, fullCsv.StatusCode);
            Assert.Contains("quarantine_full", await fullCsv.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task KafkaConnectorQuarantinesPoisonRecordsWhileHonoringD6FenceAndStoppingWhenQuarantineSaturates()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-d8-kafka-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var opts = new TelemetryEngineOptions
            {
                WriteAheadLogDirectory = dir,
                EnableQuarantine = true,
                QuarantineMaxRecords = 2,
                QuarantineMaxPayloadBytes = 512,
                IngestionKeys = [new() { Key = "k1", Scope = "server", ProjectId = "p", EventTypes = "action" }],
                ProjectSchemas = [new() { ProjectId = "p" }],
                Kafka = new()
                {
                    Enabled = true, BootstrapServers = "localhost:9092", Topic = "events", GroupId = "g",
                    ProjectKey = "k1", SecurityProtocol = "plaintext", PoisonPolicy = "quarantine",
                    PoisonSkipPartition = 0, PoisonSkipOffset = 0
                }
            };
            var keys = new ApiKeyValidator(Microsoft.Extensions.Options.Options.Create(opts), NullLogger<ApiKeyValidator>.Instance);
            var catalog = new ProjectCatalog(opts, ProjectContext.Compile("baseline", opts));
            var settings = KafkaConnectorSettings.Create(opts.Kafka, keys, catalog, true);
            var parser = new KafkaRecordParser(settings, opts, NullLoggerFactory.Instance);
            var poisonFence = KafkaPoisonFence.Create(opts.Kafka);
            using var store = new QuarantineStore(new QuarantineJournal(dir), QuarantineLimits.Create(opts));
            await using var host = new NdjsonImportHttpTests.Factory();
            var dispatcher = host.Services.GetRequiredService<DurableIngestDispatcher>();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            var health = new KafkaSourceHealth();

            // Sequence on partition 0:
            // offset 0: poison skipped by D6 PoisonFence (NOT added to quarantine!)
            // offset 1: poison quarantined (count = 1)
            // offset 2: poison quarantined (count = 2 -> now FULL!)
            // offset 3: poison MUST throw InvalidOperationException and NOT commit offset 4!
            int seq = 0;
            byte[]?[] messages = ["{bad-0"u8.ToArray(), "{bad-1"u8.ToArray(), "{bad-2"u8.ToArray(), "{bad-3"u8.ToArray()];
            var committed = new List<long>();
            var consumer = new FakeConsumer(() =>
            {
                if (seq >= messages.Length) throw new OperationCanceledException();
                int idx = seq++;
                return new ConsumeResult<Ignore, byte[]>
                {
                    Topic = "events",
                    Partition = new Partition(0),
                    Offset = new Offset(idx),
                    Message = new Message<Ignore, byte[]> { Value = messages[idx]! }
                };
            }, offsets => committed.Add(offsets.Single().Offset.Value));

            using var connector = new KafkaConnector(
                settings, parser, dispatcher, () => consumer, lifetime, health, poisonFence, store);

            await connector.StartAsync(CancellationToken.None);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => connector.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("partition 0, offset 3", ex.Message);
            Assert.Equal([1, 2, 3], committed);
            Assert.Equal(2, store.Count);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task QuarantineJournalStoreAndKafkaNullPayloadEdgePathsAreCovered()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-d8-edge-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 1. Journal constructor exception disposes lease cleanly and rethrows.
            Assert.Throws<IOException>(() => new QuarantineJournal(
                dir,
                (p, m) => new FileStream(p, m, FileAccess.ReadWrite, FileShare.Read),
                _ => throw new IOException("sync failed"),
                (s, d) => File.Move(s, d, true)));

            // 2. Identity mismatch isolated from corrupt framing + null JSON body.
            string qPath = Path.Combine(Path.GetFullPath(dir), "quarantine");
            using (var s = new QuarantineStore(new QuarantineJournal(dir), new QuarantineLimits(4, 256)))
            {
                Assert.Equal(4, s.Limits.MaxRecords);
                Assert.Equal(QuarantineRecordOutcome.Stored,
                    s.TryRecord("p", "kafka", "t:0", 1, "   ", "{}"u8.ToArray(), null, DateTime.UtcNow, out Guid id));
                Assert.Equal("invalid_record", s.Find(id, "p")!.Error);
                File.Move(Path.Combine(qPath, id.ToString("N") + ".json"), Path.Combine(qPath, Guid.NewGuid().ToString("N") + ".json"));
            }
            Assert.Throws<InvalidDataException>(() => new QuarantineStore(new QuarantineJournal(dir), new QuarantineLimits(4, 256)));
            foreach (string f in Directory.GetFiles(qPath, "*.json")) File.Delete(f);

            byte[] nullBody = "null"u8.ToArray();
            byte[] framedNull = new byte[65 + nullBody.Length];
            Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(nullBody)), framedNull.AsSpan(0, 64));
            framedNull[64] = (byte)'\n';
            Buffer.BlockCopy(nullBody, 0, framedNull, 65, nullBody.Length);
            File.WriteAllBytes(Path.Combine(qPath, Guid.NewGuid().ToString("N") + ".json"), framedNull);
            Assert.Throws<InvalidDataException>(() => new QuarantineStore(new QuarantineJournal(dir), new QuarantineLimits(4, 256)));
            foreach (string f in Directory.GetFiles(qPath, "*.json")) File.Delete(f);

            // 3. Delete I/O failure latches _faulted and throws IOException.
            bool failDelete = false;
            var delJournal = new QuarantineJournal(
                dir,
                (p, m) => new FileStream(p, m, FileAccess.ReadWrite, FileShare.Read),
                _ => { },
                (s, d) => File.Move(s, d, true),
                p => { if (failDelete) throw new IOException("delete fail"); File.Delete(p); });
            using (var delStore = new QuarantineStore(delJournal, new QuarantineLimits(4, 256)))
            {
                Assert.Equal(QuarantineRecordOutcome.Stored,
                    delStore.TryRecord("p", "kafka", "t:0", 1, "bad", "{}"u8.ToArray(), null, DateTime.UtcNow, out Guid delId));
                // Exact 256-byte payload + exact 256-char error preserved; List bounds & OrderBy pagination checked.
                Assert.Equal(QuarantineRecordOutcome.Stored,
                    delStore.TryRecord("p", "kafka", "t:0", 2, new string('x', 256), new byte[256], null, DateTime.UtcNow, out Guid exactId));
                Assert.Equal(256, delStore.Find(exactId, "p")!.Error.Length);
                Assert.Throws<ArgumentNullException>(() => delStore.TryRecord("p", "kafka", "t:0", 1, "e", null!, null, DateTime.UtcNow, out _));
                Assert.Throws<ArgumentOutOfRangeException>(() => delStore.List("p", 0, Guid.Empty, null));
                Assert.Throws<ArgumentOutOfRangeException>(() => delStore.List("p", 101, Guid.Empty, null));
                QuarantinePageResponse exactOne = delStore.List("p", 1, Guid.Empty, null);
                Assert.Single(exactOne.Items);
                Assert.NotNull(exactOne.NextAfter);
                QuarantinePageResponse exactTwo = delStore.List("p", 2, Guid.Empty, null);
                Assert.Equal(2, exactTwo.Items.Length);
                Assert.Null(exactTwo.NextAfter);
                Assert.True(exactTwo.Items[0].QuarantineId.CompareTo(exactTwo.Items[1].QuarantineId) < 0);

                failDelete = true;
                var delIo = Assert.Throws<IOException>(() => delStore.Delete(delId, "p"));
                Assert.False(string.IsNullOrWhiteSpace(delIo.Message));
                var readyIo = Assert.Throws<IOException>(() => delStore.Find(delId, "p"));
                Assert.Contains("unavailable", readyIo.Message);
                Assert.Equal(QuarantineRecordOutcome.Faulted,
                    delStore.TryRecord("p", "kafka", "t:0", 3, "bad", "{}"u8.ToArray(), null, DateTime.UtcNow, out _));
                delStore.Dispose();
                Assert.Throws<ObjectDisposedException>(() => delStore.Find(delId, "p"));
            }

            // 4. KafkaConnector null Message.Value in quarantine mode records [] without crashing.
            string kDir = Path.Combine(dir, "kafka");
            var opts = new TelemetryEngineOptions
            {
                WriteAheadLogDirectory = kDir,
                EnableQuarantine = true,
                QuarantineMaxRecords = 4,
                QuarantineMaxPayloadBytes = 256,
                IngestionKeys = [new() { Key = "k1", Scope = "server", ProjectId = "p", EventTypes = "action" }],
                ProjectSchemas = [new() { ProjectId = "p" }],
                Kafka = new()
                {
                    Enabled = true, BootstrapServers = "localhost:9092", Topic = "events", GroupId = "g",
                    ProjectKey = "k1", SecurityProtocol = "plaintext", PoisonPolicy = "quarantine"
                }
            };
            var keys = new ApiKeyValidator(Microsoft.Extensions.Options.Options.Create(opts), NullLogger<ApiKeyValidator>.Instance);
            var catalog = new ProjectCatalog(opts, ProjectContext.Compile("baseline", opts));
            var settings = KafkaConnectorSettings.Create(opts.Kafka, keys, catalog, true);
            var parser = new KafkaRecordParser(settings, opts, NullLoggerFactory.Instance);
            using var kStore = new QuarantineStore(new QuarantineJournal(kDir), QuarantineLimits.Create(opts));
            await using var host = new NdjsonImportHttpTests.Factory();
            int count = 0;
            var consumer = new FakeConsumer(() =>
            {
                if (count++ > 0) throw new OperationCanceledException();
                return new ConsumeResult<Ignore, byte[]>
                {
                    Topic = "events",
                    Partition = new Partition(0),
                    Offset = new Offset(0),
                    Message = new Message<Ignore, byte[]> { Value = null! }
                };
            }, _ => { });
            using var connector = new KafkaConnector(
                settings, parser, host.Services.GetRequiredService<DurableIngestDispatcher>(),
                () => consumer, host.Services.GetRequiredService<IHostApplicationLifetime>(),
                new KafkaSourceHealth(), KafkaPoisonFence.Disabled, kStore);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await connector.StartAsync(cts.Token);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => connector.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("Stopped", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task QuarantineReplayerAndHttpEndpointsCoverEveryErrorValidation503AndPolicyBranch()
    {
        // A. Replay unit matrix covering ParseJsonRecord & ParseCsvRecordAsync & missing project/csv mapping.
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-d8-replayer-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var host = new NdjsonImportHttpTests.Factory();
            var dispatcher = host.Services.GetRequiredService<DurableIngestDispatcher>();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            var opts = new TelemetryEngineOptions
            {
                WriteAheadLogDirectory = dir,
                EnableQuarantine = true,
                EnableCsvImport = true,
                QuarantineMaxRecords = 50,
                QuarantineMaxPayloadBytes = 2048,
                IngestionKeys =
                [
                    new() { Key = "k1", Scope = "server", ProjectId = "p", EventTypes = "action" },
                    new() { Key = "k2", Scope = "server", ProjectId = "unknown", EventTypes = "action" }
                ],
                ProjectSchemas = [new() { ProjectId = "p" }],
                CsvSourceMappings = new()
                {
                    ["p"] = new()
                    {
                        Fields = new()
                        {
                            ["eventId"] = new() { Path = ["id"] },
                            ["timestamp"] = new() { Path = ["ts"] },
                            ["projectId"] = new() { Default = "p" },
                            ["tenantId"] = new() { Path = ["t"] },
                            ["eventType"] = new() { Path = ["k"] }
                        }
                    }
                },
                NdjsonSourceMappings = new()
                {
                    ["p"] = new()
                    {
                        Fields = new()
                        {
                            ["eventId"] = new() { Path = ["id"] },
                            ["timestamp"] = new() { Path = ["ts"] },
                            ["projectId"] = new() { Default = "p" },
                            ["tenantId"] = new() { Path = ["t"] },
                            ["eventType"] = new() { Path = ["k"] }
                        }
                    }
                }
            };
            var keys = new ApiKeyValidator(Microsoft.Extensions.Options.Options.Create(opts), NullLogger<ApiKeyValidator>.Instance);
            Assert.True(keys.TryResolve("k1", out IngestionKeyPolicy? keyPolicy));
            Assert.True(keys.TryResolve("k2", out IngestionKeyPolicy? unknownPolicy));
            var catalog = new ProjectCatalog(opts, ProjectContext.Compile("baseline", opts));
            using var store = new QuarantineStore(new QuarantineJournal(dir), QuarantineLimits.Create(opts));
            var replayer = new QuarantineReplayer(
                store, catalog, dispatcher, opts, lifetime, NullLoggerFactory.Instance,
                new NdjsonSourceMappings(opts, catalog), new CsvSourceMappings(opts, catalog), null);

            Assert.Equal("quarantine_not_found", (await replayer.ReplayAsync(Guid.NewGuid(), keyPolicy!, CancellationToken.None)).Error);

            store.TryRecord("unknown", "ndjson", "upload", 1, "e", "{}"u8.ToArray(), null, DateTime.UtcNow, out Guid unknownProjId);
            Assert.Equal("project_not_found", (await replayer.ReplayAsync(unknownProjId, unknownPolicy!, CancellationToken.None)).Error);

            var noCsvReplayer = new QuarantineReplayer(store, catalog, dispatcher, opts, lifetime, NullLoggerFactory.Instance);
            store.TryRecord("p", "csv", "upload", 1, "e", "a"u8.ToArray(), "[\"id\"]", DateTime.UtcNow, out Guid noCsvId);
            Assert.Equal("csv_mapping_not_found", (await noCsvReplayer.ReplayAsync(noCsvId, keyPolicy!, CancellationToken.None)).Error);

            // CSV parse failure variants on replay
            string badHeaderJson = JsonSerializer.Serialize(new[] { "wrong" });
            string goodHeaderJson = JsonSerializer.Serialize(new[] { "id", "ts", "t", "k" });
            (byte[] Bytes, string? Hdr, string Kind, string ExpectedError)[] cases =
            [
                ("1,2"u8.ToArray(), badHeaderJson, "csv", "invalid_header"),
                ("\"unclosed"u8.ToArray(), goodHeaderJson, "csv", "invalid_csv"),
                ("only_one"u8.ToArray(), goodHeaderJson, "csv", "column_count"),
                ("not-guid,2026-11-25T10:00:00Z,t1,action"u8.ToArray(), goodHeaderJson, "csv", "invalid_mapping"),
                // Mapped JSON invalid_mapping
                ("{\"id\":\"bad\"}"u8.ToArray(), null, "ndjson", "invalid_mapping"),
                // Kafka unmapped raw JSON checks
                ("[]"u8.ToArray(), null, "kafka", "invalid_record"),
                ("{}"u8.ToArray(), null, "kafka", "explicit_event_id_required"),
                ("{\"eventId\":123}"u8.ToArray(), null, "kafka", "explicit_event_id_required"),
                ("{\"eventId\":\"bad\"}"u8.ToArray(), null, "kafka", "explicit_event_id_required"),
                ("{\"eventId\":\"00000000-0000-0000-0000-000000000000\"}"u8.ToArray(), null, "kafka", "explicit_event_id_required"),
                ("{\"eventId\":\"11111111-1111-1111-1111-111111111111\",\"timestamp\":\"2026-11-25T10:00:00+02:00\"}"u8.ToArray(), null, "kafka", "explicit_utc_timestamp_required"),
                ("{\"eventId\":\"11111111-1111-1111-1111-111111111111\",\"timestamp\":\"1800-01-01T00:00:00Z\"}"u8.ToArray(), null, "kafka", "timestamp_out_of_range"),
                ("{\"eventId\":\"11111111-1111-1111-1111-111111111111\",\"timestamp\":\"2300-01-01T00:00:00Z\"}"u8.ToArray(), null, "kafka", "timestamp_out_of_range"),
                ("{broken"u8.ToArray(), null, "kafka", "invalid_json"),
                ("{\"eventId\":\"11111111-1111-1111-1111-111111111111\",\"timestamp\":\"2026-11-25T10:00:00Z\",\"projectId\":\"other-p\",\"tenantId\":\"t1\",\"eventType\":\"action\"}"u8.ToArray(), null, "kafka", "project_not_permitted_for_key")
            ];
            foreach ((byte[] b, string? h, string kind, string err) in cases)
            {
                store.TryRecord("p", kind, "src", 1, "e", b, h, DateTime.UtcNow, out Guid cid);
                QuarantineReplayer.ReplayResult res = await replayer.ReplayAsync(cid, keyPolicy!, CancellationToken.None);
                Assert.Equal(422, res.StatusCode);
                Assert.Equal(err, res.Error);
            }

            // Valid mapped NDJSON & Kafka replay success (covering both mapped & unmapped kafkaSettings branches)
            store.TryRecord("p", "ndjson", "upload", 9, "e",
                "{\"id\":\"22222222-2222-2222-2222-222222222222\",\"ts\":\"2026-11-25T10:00:00Z\",\"t\":\"t1\",\"k\":\"action\"}"u8.ToArray(),
                null, DateTime.UtcNow, out Guid mappedId);
            QuarantineReplayer.ReplayResult mappedOk = await replayer.ReplayAsync(mappedId, keyPolicy!, CancellationToken.None);
            Assert.Equal(202, mappedOk.StatusCode);

            opts.Kafka = new()
            {
                Enabled = true, BootstrapServers = "localhost:9092", Topic = "events", GroupId = "g",
                ProjectKey = "k1", SecurityProtocol = "plaintext", PoisonPolicy = "quarantine"
            };
            var kSettings = KafkaConnectorSettings.Create(opts.Kafka, keys, catalog, true);
            var kafkaReplayer = new QuarantineReplayer(
                store, catalog, dispatcher, opts, lifetime, NullLoggerFactory.Instance,
                new NdjsonSourceMappings(opts, catalog), new CsvSourceMappings(opts, catalog), kSettings);
            store.TryRecord("other", "kafka", "events:0", 1, "e", "{}"u8.ToArray(), null, DateTime.UtcNow, out _);
            store.TryRecord("p", "kafka", "events:0", 2, "e",
                "{\"eventId\":\"33333333-3333-3333-3333-333333333333\",\"timestamp\":\"2026-11-25T10:00:00Z\",\"projectId\":\"p\",\"tenantId\":\"t1\",\"eventType\":\"action\"}"u8.ToArray(),
                null, DateTime.UtcNow, out Guid kafkaOkId);
            QuarantinePageResponse otherPage = store.List("other", 10, Guid.Empty, null);
            Assert.Single(otherPage.Items);
            QuarantinePageResponse pPage = store.List("p", 10, Guid.Empty, null);
            Assert.Equal(10, pPage.Items.Length);
            Assert.NotNull(pPage.NextAfter);
            QuarantineReplayer.ReplayResult kafkaOk = await kafkaReplayer.ReplayAsync(kafkaOkId, keyPolicy!, CancellationToken.None);
            Assert.Equal(202, kafkaOk.StatusCode);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        // B. HTTP Endpoint matrix: disabled CSV quarantine, bad query params, auth 401 on GET/DELETE {id}, upload quarantine caps, 503 on faulted store.
        static void ConfigureAlphaCsv(TelemetryEngineOptions o)
        {
            o.EnableCsvImport = true;
            o.EnableNdjsonImport = true;
            o.CsvSourceMappings["alpha"] = new()
            {
                Fields = new()
                {
                    ["eventId"] = new() { Path = ["eventId"] },
                    ["timestamp"] = new() { Path = ["timestamp"] },
                    ["projectId"] = new() { Default = "alpha" },
                    ["tenantId"] = new() { Path = ["tenantId"] },
                    ["eventType"] = new() { Path = ["eventType"] }
                }
            };
        }

        await using (var disabledHost = new ProjectContextHttpTests.Factory(customize: o =>
        {
            ConfigureAlphaCsv(o);
            o.EnableQuarantine = false;
        }))
        {
            using HttpClient dc = disabledHost.CreateClient();
            dc.DefaultRequestHeaders.Add("X-Project-Key", "alpha-key");
            var badPolicy = await dc.PostAsync("/api/v1/telemetry/import/csv?onError=bogus",
                new StringContent("eventId,timestamp,tenantId,eventType\nbad\n", Encoding.UTF8, "text/csv"));
            Assert.Equal(HttpStatusCode.BadRequest, badPolicy.StatusCode);

            var disabledQ = await dc.PostAsync("/api/v1/telemetry/import/csv?onError=quarantine",
                new StringContent("eventId,timestamp,tenantId,eventType\nbad\n", Encoding.UTF8, "text/csv"));
            Assert.Equal(HttpStatusCode.BadRequest, disabledQ.StatusCode);
            Assert.Contains("quarantine_disabled", await disabledQ.Content.ReadAsStringAsync());
        }

        bool failQuarantineIo = false;
        string faultDir = Path.Combine(Path.GetTempPath(), "nealytics-d8-httpfault-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var qHost = new ProjectContextHttpTests.Factory(
                customize: o =>
                {
                    ConfigureAlphaCsv(o);
                    o.EnableQuarantine = true;
                    o.QuarantineMaxRecords = 2;
                    o.QuarantineMaxPayloadBytes = 256;
                },
                configure: services =>
                {
                    foreach (ServiceDescriptor d in services.Where(d => d.ServiceType == typeof(QuarantineStore)).ToArray())
                    {
                        services.Remove(d);
                    }
                    services.AddSingleton(sp =>
                    {
                        var journal = new QuarantineJournal(
                            faultDir,
                            (p, m) => new FileStream(p, m, FileAccess.ReadWrite, FileShare.Read),
                            _ => { },
                            (s, dst) =>
                            {
                                if (failQuarantineIo) throw new IOException("disk full");
                                File.Move(s, dst, true);
                            });
                        return new QuarantineStore(journal, new QuarantineLimits(2, 256));
                    });
                }))
            {
                using HttpClient client = qHost.CreateClient();

                // 401 on GET/{id}, POST/{id}/replay, and DELETE/{id} without key
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/v1/telemetry/quarantine/{Guid.NewGuid()}")).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync($"/api/v1/telemetry/quarantine/{Guid.NewGuid()}/replay", null)).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync($"/api/v1/telemetry/quarantine/{Guid.NewGuid()}")).StatusCode);

                client.DefaultRequestHeaders.Add("X-Project-Key", "alpha-key");
                // List validation query params + exact error tags + endpoint route names
                var qRoutes = qHost.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>()
                    .Endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
                    .Select(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>()?.EndpointName)
                    .ToHashSet();
                Assert.Contains("ListQuarantine", qRoutes);
                Assert.Contains("GetQuarantine", qRoutes);
                Assert.Contains("ReplayQuarantine", qRoutes);
                Assert.Contains("DeleteQuarantine", qRoutes);

                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/telemetry/quarantine?limit=1")).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/telemetry/quarantine?limit=100")).StatusCode);
                Assert.Contains("invalid_quarantine_list_request", await (await client.GetAsync("/api/v1/telemetry/quarantine?limit=0")).Content.ReadAsStringAsync());
                Assert.Contains("invalid_quarantine_list_request", await (await client.GetAsync("/api/v1/telemetry/quarantine?limit=101")).Content.ReadAsStringAsync());
                Assert.Contains("invalid_quarantine_list_request", await (await client.GetAsync("/api/v1/telemetry/quarantine?limit=abc")).Content.ReadAsStringAsync());
                Assert.Contains("invalid_quarantine_list_request", await (await client.GetAsync("/api/v1/telemetry/quarantine?after=not-guid")).Content.ReadAsStringAsync());
                Assert.Contains("invalid_quarantine_list_request", await (await client.GetAsync("/api/v1/telemetry/quarantine?sourceKind=ftp")).Content.ReadAsStringAsync());
                Assert.Contains("quarantine_not_found", await (await client.GetAsync($"/api/v1/telemetry/quarantine/{Guid.NewGuid()}")).Content.ReadAsStringAsync());
                Assert.Contains("quarantine_not_found", await (await client.DeleteAsync($"/api/v1/telemetry/quarantine/{Guid.NewGuid()}")).Content.ReadAsStringAsync());
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/telemetry/quarantine?sourceKind=csv")).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/telemetry/quarantine?sourceKind=kafka")).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/telemetry/quarantine?sourceKind=ndjson")).StatusCode);

                // CSV malformed header fails fast even with ?onError=quarantine; payload too large + full caps
                var badHeaderCsv = await client.PostAsync("/api/v1/telemetry/import/csv?onError=quarantine",
                    new StringContent("\"unclosed\n", Encoding.UTF8, "text/csv"));
                Assert.Equal(HttpStatusCode.BadRequest, badHeaderCsv.StatusCode);

                string bigRow = "11111111-1111-1111-1111-111111111111," + new string('x', 300) + ",t1,click\n";
                var csvTooLarge = await client.PostAsync("/api/v1/telemetry/import/csv?onError=quarantine",
                    new StringContent("eventId,timestamp,tenantId,eventType\n" + bigRow, Encoding.UTF8, "text/csv"));
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, csvTooLarge.StatusCode);

                var ndjsonTooLarge = await client.PostAsync("/api/v1/telemetry/import/ndjson?onError=quarantine",
                    new StringContent("{\"padding\":\"" + new string('x', 300) + "\"}\n", Encoding.UTF8, "application/x-ndjson"));
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, ndjsonTooLarge.StatusCode);

                // Fill 1 entry -> then trigger faulted I/O -> 503 on List/Get/Replay/Delete & quarantine_unavailable on uploads
                var oneCsv = await client.PostAsync("/api/v1/telemetry/import/csv?onError=quarantine",
                    new StringContent("eventId,timestamp,tenantId,eventType\nbad1\n", Encoding.UTF8, "text/csv"));
                Assert.Equal(HttpStatusCode.Accepted, oneCsv.StatusCode);

                failQuarantineIo = true;
                var faultTrigger = await client.PostAsync("/api/v1/telemetry/import/ndjson?onError=quarantine",
                    new StringContent("{bad2\n", Encoding.UTF8, "application/x-ndjson"));
                Assert.Equal(HttpStatusCode.ServiceUnavailable, faultTrigger.StatusCode);
                Assert.Contains("quarantine_unavailable", await faultTrigger.Content.ReadAsStringAsync());

                var faultCsv = await client.PostAsync("/api/v1/telemetry/import/csv?onError=quarantine",
                    new StringContent("eventId,timestamp,tenantId,eventType\nbad3\n", Encoding.UTF8, "text/csv"));
                Assert.Equal(HttpStatusCode.ServiceUnavailable, faultCsv.StatusCode);
                Assert.Contains("quarantine_unavailable", await faultCsv.Content.ReadAsStringAsync());

                Assert.Contains("quarantine_storage_unavailable", await (await client.GetAsync("/api/v1/telemetry/quarantine")).Content.ReadAsStringAsync());
                Assert.Contains("quarantine_storage_unavailable", await (await client.GetAsync($"/api/v1/telemetry/quarantine/{Guid.NewGuid()}")).Content.ReadAsStringAsync());
                Assert.Contains("quarantine_storage_unavailable", await (await client.PostAsync($"/api/v1/telemetry/quarantine/{Guid.NewGuid()}/replay", null)).Content.ReadAsStringAsync());
                Assert.Contains("quarantine_storage_unavailable", await (await client.DeleteAsync($"/api/v1/telemetry/quarantine/{Guid.NewGuid()}")).Content.ReadAsStringAsync());
            }

            // Fresh 2-slot host (after qHost disposed) to verify quarantine_full on both CSV & NDJSON
            failQuarantineIo = false;
            await using var fullHost = new ProjectContextHttpTests.Factory(customize: o =>
            {
                ConfigureAlphaCsv(o);
                o.EnableQuarantine = true;
                o.QuarantineMaxRecords = 2;
                o.QuarantineMaxPayloadBytes = 256;
            });
            using HttpClient fullClient = fullHost.CreateClient();
            fullClient.DefaultRequestHeaders.Add("X-Project-Key", "alpha-key");
            var fullNdjson = await fullClient.PostAsync("/api/v1/telemetry/import/ndjson?onError=quarantine",
                new StringContent("{bad1\n{bad2\n{bad3\n", Encoding.UTF8, "application/x-ndjson"));
            Assert.Equal(HttpStatusCode.TooManyRequests, fullNdjson.StatusCode);
            Assert.Contains("quarantine_full", await fullNdjson.Content.ReadAsStringAsync());
            var fullCsv = await fullClient.PostAsync("/api/v1/telemetry/import/csv?onError=quarantine",
                new StringContent("eventId,timestamp,tenantId,eventType\nbad\n", Encoding.UTF8, "text/csv"));
            Assert.Equal(HttpStatusCode.TooManyRequests, fullCsv.StatusCode);
            Assert.Contains("quarantine_full", await fullCsv.Content.ReadAsStringAsync());
        }
        finally
        {
            if (Directory.Exists(faultDir)) Directory.Delete(faultDir, true);
        }
    }

    [Fact]
    public async Task NdjsonRecordReaderReassemblesMultiFlushFragmentedValidAndQuarantinedLines()
    {
        Guid expectedEventId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var pipe = new Pipe();
        string validLine = "{\"eventId\":\"11111111-1111-1111-1111-111111111111\",\"tenantId\":\"t1\",\"eventType\":\"click\",\"timestamp\":\"2026-11-25T10:00:00Z\"}";
        string badLine = "{\"event_id\":\"bad-json\"";
        Task writerTask = Task.Run(async () =>
        {
            byte[] validHalf1 = Encoding.UTF8.GetBytes(validLine[..35]);
            byte[] validHalf2 = Encoding.UTF8.GetBytes(validLine[35..] + "\n");
            byte[] badHalf1 = Encoding.UTF8.GetBytes(badLine[..10]);
            byte[] badHalf2 = Encoding.UTF8.GetBytes(badLine[10..] + "\n");
            await pipe.Writer.WriteAsync(validHalf1);
            await pipe.Writer.FlushAsync();
            await pipe.Writer.WriteAsync(validHalf2);
            await pipe.Writer.FlushAsync();
            await pipe.Writer.WriteAsync(badHalf1);
            await pipe.Writer.FlushAsync();
            await pipe.Writer.WriteAsync(badHalf2);
            await pipe.Writer.FlushAsync();
            await pipe.Writer.CompleteAsync();
        });

        var records = new List<NdjsonRecord>();
        await foreach (NdjsonRecord record in NdjsonRecordReader.ReadAsync(pipe.Reader, 1024, CancellationToken.None, retainRawBytes: true))
        {
            records.Add(record);
        }

        await writerTask;
        Assert.Equal(2, records.Count);
        Assert.Null(records[0].Error);
        Assert.NotNull(records[0].Payload);
        Assert.Equal(expectedEventId, records[0].Payload!.EventId);
        Assert.NotNull(records[1].Error);
        Assert.Equal(badLine, Encoding.UTF8.GetString(records[1].RawBytes!));
    }

    private sealed class FakeConsumer(Func<ConsumeResult<Ignore, byte[]>> next, Action<IEnumerable<TopicPartitionOffset>> onCommit)
        : IConsumer<Ignore, byte[]>
    {
        public string MemberId => "m";
        public List<TopicPartition> Assignment => [];
        public List<string> Subscription => ["events"];
        public IConsumerGroupMetadata ConsumerGroupMetadata => null!;
        public Handle Handle => null!;
        public string Name => "fake";
        public int AddBrokers(string brokers) => 0;
        public void Assign(TopicPartition partition) { }
        public void Assign(TopicPartitionOffset partition) { }
        public void Assign(IEnumerable<TopicPartitionOffset> partitions) { }
        public void Assign(IEnumerable<TopicPartition> partitions) { }
        public void Close() { }
        public List<TopicPartitionOffset> Commit() => [];
        public void Commit(IEnumerable<TopicPartitionOffset> offsets) => onCommit(offsets);
        public void Commit(ConsumeResult<Ignore, byte[]> result) { }
        public List<TopicPartitionOffset> Committed(TimeSpan timeout) => [];
        public List<TopicPartitionOffset> Committed(IEnumerable<TopicPartition> partitions, TimeSpan timeout) => [];
        public ConsumeResult<Ignore, byte[]> Consume(int millisecondsTimeout) => next();
        public ConsumeResult<Ignore, byte[]> Consume(CancellationToken cancellationToken = default) => next();
        public ConsumeResult<Ignore, byte[]> Consume(TimeSpan timeout) => next();
        public void Dispose() { }
        public WatermarkOffsets GetWatermarkOffsets(TopicPartition topicPartition) => new(Offset.Unset, Offset.Unset);
        public void IncrementalAssign(IEnumerable<TopicPartitionOffset> partitions) { }
        public void IncrementalAssign(IEnumerable<TopicPartition> partitions) { }
        public void IncrementalUnassign(IEnumerable<TopicPartition> partitions) { }
        public List<TopicPartitionOffset> OffsetsForTimes(IEnumerable<TopicPartitionTimestamp> timestampsToSearch, TimeSpan timeout) => [];
        public void Pause(IEnumerable<TopicPartition> partitions) { }
        public Offset Position(TopicPartition partition) => Offset.Unset;
        public WatermarkOffsets QueryWatermarkOffsets(TopicPartition topicPartition, TimeSpan timeout) => new(Offset.Unset, Offset.Unset);
        public void Resume(IEnumerable<TopicPartition> partitions) { }
        public void Seek(TopicPartitionOffset tpo) { }
        public void SetSaslCredentials(string username, string password) { }
        public void StoreOffset(ConsumeResult<Ignore, byte[]> result) { }
        public void StoreOffset(TopicPartitionOffset offset) { }
        public void Subscribe(IEnumerable<string> topics) { }
        public void Subscribe(string topic) { }
        public void Unassign() { }
        public void Unsubscribe() { }
    }
}
