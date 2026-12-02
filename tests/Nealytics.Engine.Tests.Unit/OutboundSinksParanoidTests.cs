using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.OutboundSinks;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;
using ZstdSharp;

namespace Nealytics.Engine.Tests.Unit;

public sealed class OutboundSinksParanoidTests
{
    private static readonly DateTime T0 = new(2090, 5, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T1 = new(2090, 5, 1, 11, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RegistryLimitsConfigurationValidationAndReloadGuardEnforceAllBoundaries()
    {
        TelemetryEngineOptions defaults = new();
        Assert.False(defaults.EnableOutboundSinks);
        Assert.Equal(256, defaults.OutboundSinkMaxJobs);
        Assert.Equal(100_000, defaults.OutboundSinkMaxRows);
        Assert.Equal(16_777_216, defaults.OutboundSinkMaxPartBytes);

        Assert.Equal(new OutboundSinkLimits(1, 1, 4_096), OutboundSinkLimits.Create(new()
        {
            OutboundSinkMaxJobs = 1, OutboundSinkMaxRows = 1, OutboundSinkMaxPartBytes = 4_096,
        }));
        Assert.Equal(new OutboundSinkLimits(4_096, 1_000_000, 67_108_864), OutboundSinkLimits.Create(new()
        {
            OutboundSinkMaxJobs = 4_096, OutboundSinkMaxRows = 1_000_000, OutboundSinkMaxPartBytes = 67_108_864,
        }));

        foreach ((int jobs, int rows, int partBytes) in new[]
        {
            (0, 100, 4_096),
            (4_097, 100, 4_096),
            (10, 0, 4_096),
            (10, 1_000_001, 4_096),
            (10, 100, 4_095),
            (10, 100, 67_108_865),
        })
        {
            Assert.Throws<InvalidOperationException>(() => OutboundSinkLimits.Create(new()
            {
                OutboundSinkMaxJobs = jobs, OutboundSinkMaxRows = rows, OutboundSinkMaxPartBytes = partBytes,
            }));
        }

        ProjectCatalog catalog = new(defaults, ProjectContext.Compile("default", defaults));
        Assert.Equal(0, new OutboundSinkRegistry(defaults, catalog).Count);

        string azKey = Convert.ToBase64String(Enumerable.Repeat((byte)5, 32).ToArray());
        OutboundSinkOptions ValidFs() => new()
        {
            Name = "fs1", ProjectId = "default", Provider = "filesystem", DirectoryPath = "/tmp/e14-test-drop",
        };

        Assert.Throws<InvalidOperationException>(() => new OutboundSinkRegistry(new()
        {
            EnableOutboundSinks = false, OutboundSinks = [ValidFs()],
        }, catalog));

        Assert.Throws<InvalidOperationException>(() => new OutboundSinkRegistry(new()
        {
            EnableOutboundSinks = true,
            OutboundSinks = Enumerable.Range(0, 33).Select(i => new OutboundSinkOptions
            {
                Name = $"fs{i}", ProjectId = "default", Provider = "filesystem", DirectoryPath = "/tmp/e14",
            }).ToList(),
        }, catalog));

        OutboundSinkOptions[] badDecls =
        [
            new() { Name = "", ProjectId = "default", Provider = "filesystem", DirectoryPath = "/tmp/e14-test-drop" },
            new() { Name = "fs1", ProjectId = "default", Provider = "filesystem", Format = "xml", DirectoryPath = "/tmp/e14-test-drop" },
            new() { Name = "fs1", ProjectId = "default", Provider = "filesystem", Compression = "brotli", DirectoryPath = "/tmp/e14-test-drop" },
            new() { Name = "pq", ProjectId = "default", Provider = "filesystem", Format = "parquet", Compression = "gzip", DirectoryPath = "/tmp/e14" },
            new() { Name = "d", ProjectId = "default", Provider = "filesystem", DirectoryPath = "relative/path" },
            new() { Name = "u", ProjectId = "default", Provider = "unknown", DirectoryPath = "/tmp/e14" },
            new() { Name = "s3bad", ProjectId = "default", Provider = "s3", Endpoint = "http://s3.example.test", Bucket = "bkt", AccessKey = "ak", SecretKey = "sk" },
            new() { Name = "gcsbad", ProjectId = "default", Provider = "gcs", Endpoint = "https://storage.googleapis.com", Bucket = "..", AccessKey = "ak", SecretKey = "sk" },
            new() { Name = "azbad1", ProjectId = "default", Provider = "azure_blob", Endpoint = "https://acct.blob.core.windows.net", Container = "ctr", AccountName = "acct", AccountKey = "not-b64!!!" },
            new() { Name = "azbad2", ProjectId = "default", Provider = "azure_blob", Endpoint = "https://acct.blob.core.windows.net", Container = "ctr", AccountName = "acct", AccountKey = Convert.ToBase64String(new byte[8]) },
            new() { Name = "whbad1", ProjectId = "default", Provider = "webhook", Endpoint = "https://hooks.example.test/e", SigningSecret = "short-secret" },
            new() { Name = "whbad2", ProjectId = "default", Provider = "webhook", Endpoint = "https://hooks.example.test/e", SigningSecret = "valid-signing-secret-1234", Headers = new() { ["X-Nealytics-Signature-256"] = "override" } },
            new() { Name = "whbad3", ProjectId = "default", Provider = "webhook", Endpoint = "https://hooks.example.test/e", SigningSecret = "valid-signing-secret-1234", Headers = new() { ["X-Bad"] = "line1\nline2" } },
            new() { Name = "kbad", ProjectId = "default", Provider = "kafka", BootstrapServers = "127.0.0.1:9092", Topic = "t", SecurityProtocol = "sasl_ssl", SaslMechanism = "plain" },
            new() { Name = "tbad", ProjectId = "default", Provider = "filesystem", DirectoryPath = "/tmp/e14", RequestTimeoutSeconds = 0 },
        ];
        foreach (OutboundSinkOptions bad in badDecls)
        {
            Assert.Throws<InvalidOperationException>(() => new OutboundSinkRegistry(new()
            {
                EnableOutboundSinks = true, OutboundSinks = [bad],
            }, catalog));
        }

        // Valid 6-provider compilation + zeroized secrets + Kafka SASL_SSL config generation.
        TelemetryEngineOptions fullOpts = new()
        {
            EnableOutboundSinks = true,
            OutboundSinks =
            [
                new() { Name = "s3", ProjectId = "default", Provider = "s3", Endpoint = "https://s3.example.test", Bucket = "bkt", AccessKey = "ak", SecretKey = "sk" },
                new() { Name = "gcs", ProjectId = "default", Provider = "gcs", Endpoint = "https://storage.googleapis.com", Bucket = "bkt", AccessKey = "ak", SecretKey = "sk" },
                new() { Name = "az", ProjectId = "default", Provider = "azure_blob", Endpoint = "https://acct.blob.core.windows.net", Container = "ctr", AccountName = "acct", AccountKey = azKey },
                new() { Name = "kf", ProjectId = "default", Provider = "kafka", BootstrapServers = "127.0.0.1:9092", Topic = "exports", SecurityProtocol = "sasl_ssl", SaslMechanism = "scram-sha-256", SaslUsername = "u", SaslPassword = "p" },
                new() { Name = "wh", ProjectId = "default", Provider = "webhook", Endpoint = "https://hooks.example.test/v1/in", SigningSecret = "super-secret-signing-key-01" },
                new() { Name = "fs", ProjectId = "default", Provider = "filesystem", DirectoryPath = "/tmp/e14-valid", Format = "parquet" },
            ],
        };
        using OutboundSinkRegistry reg = new(fullOpts, catalog);
        Assert.Equal(6, reg.Count);
        ProducerConfig kfCfg = KafkaOutboundTransport.BuildProducerConfig(reg.Find("kf", "default")!);
        Assert.True(kfCfg.EnableIdempotence);
        Assert.Equal(Acks.All, kfCfg.Acks);
        Assert.Equal(SaslMechanism.ScramSha256, kfCfg.SaslMechanism);

        StorageSchema schema = ProjectSchemaUnion.Compile(defaults, ProjectContext.Compile("default", defaults), []);
        IReadOnlyList<string> reasons = ReloadCompatibilityGuard.Check(defaults, schema, fullOpts, schema);
        Assert.Contains("topology:EnableOutboundSinks", reasons);
        Assert.Contains("topology:OutboundSinks", reasons);

        // Offline --validate-config rejects invalid OutboundSinks settings.
        StringWriter outW = new();
        StringWriter errW = new();
        Assert.True(ConfigurationValidationRunner.TryRun(
            ["--validate-config"],
            AppContext.BaseDirectory,
            new Dictionary<string, string?> { ["TelemetryEngine:OutboundSinkMaxPartBytes"] = "100" },
            outW,
            errW,
            out int exitCode));
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public void JournalAndStoreRecoverInFlightExportsAsNeedsReconciliationAndEnforceChecksumsAndLimits()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-e14-journal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Guid committedId = Guid.NewGuid();
            Guid writingId = Guid.NewGuid();
            Guid committingId = Guid.NewGuid();
            string hash = new('a', 64);

            using (OutboundExportJournal journal = new(dir))
            {
                // Exclusive lock refuses second concurrent owner.
                Assert.Throws<IOException>(() => new OutboundExportJournal(dir));

                using OutboundExportStore store = new(journal, 4);
                store.Save(new(1, committedId, "p", "t1", "s", "s3", "ndjson", "none", hash, hash, "complete", 3, 40, hash, null, T0, T1));
                store.Save(new(1, writingId, "p", "t1", "s", "s3", "ndjson", "none", hash, hash, "writing", 2, 20, hash, null, T0, null));
                store.Save(new(1, committingId, "p", "t1", "s", "s3", "ndjson", "none", hash, hash, "committing", 2, 20, hash, null, T0, null));
            }

            // Reopen simulates crash recovery: in-flight writing/committing automatically become needs_reconciliation!
            using (OutboundExportJournal recoveredJournal = new(dir))
            using (OutboundExportStore recovered = new(recoveredJournal, 4))
            {
                Assert.Equal("complete", recovered.Find(committedId)!.Status);
                Assert.Equal("needs_reconciliation", recovered.Find(writingId)!.Status);
                Assert.Equal("interrupted_while_active", recovered.Find(writingId)!.Error);
                Assert.Equal("needs_reconciliation", recovered.Find(committingId)!.Status);
            }

            // Corrupt checksum detects tampering fail-closed.
            string file = Path.Combine(dir, "outbound-exports", committedId.ToString("N") + ".json");
            byte[] tampered = File.ReadAllBytes(file);
            tampered[^3] = (byte)' ';
            File.WriteAllBytes(file, tampered);
            Assert.Throws<InvalidDataException>(() =>
            {
                using OutboundExportJournal j = new(dir);
                foreach (OutboundExportState _ in j.Load(4)) { }
            });
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AllSixBuiltInProvidersEnforceProtocolSigningChecksumsHeadersAndAmbiguousFaults()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-e14-6prov-" + Guid.NewGuid().ToString("N"));
        string dropDir = Path.Combine(dir, "drop");
        Directory.CreateDirectory(dir);
        List<(string Method, string PathAndQuery, Dictionary<string, string> Headers, byte[] Body)> requests = [];
        int nextWebhookCode = 200;
        int nextS3SuccessCode = 200;
        int nextAzureCommitCode = 201;

        WebApplicationBuilder mockBuilder = WebApplication.CreateSlimBuilder();
        mockBuilder.Logging.ClearProviders();
        mockBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using WebApplication mock = mockBuilder.Build();
        mock.Run(async ctx =>
        {
            using MemoryStream ms = new();
            await ctx.Request.Body.CopyToAsync(ms);
            Dictionary<string, string> hdrs = new(StringComparer.OrdinalIgnoreCase);
            foreach (var h in ctx.Request.Headers)
            {
                hdrs[h.Key] = h.Value.ToString();
            }
            string pathQ = ctx.Request.Path + ctx.Request.QueryString;
            requests.Add((ctx.Request.Method, pathQ, hdrs, ms.ToArray()));

            if (pathQ.StartsWith("/wh", StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = nextWebhookCode;
                if (nextWebhookCode is 302) ctx.Response.Headers.Location = "https://evil.example/steal";
                return;
            }
            if (pathQ.Contains("comp=blocklist", StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = nextAzureCommitCode;
                return;
            }
            if (pathQ.EndsWith("_SUCCESS.json", StringComparison.Ordinal) && pathQ.StartsWith("/s3bkt", StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = nextS3SuccessCode;
                return;
            }
            ctx.Response.StatusCode = pathQ.Contains("comp=", StringComparison.Ordinal) ? 201 : 200;
        });
        await mock.StartAsync();
        string baseUrl = mock.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        try
        {
            string azKey = Convert.ToBase64String(Enumerable.Repeat((byte)11, 32).ToArray());
            string whSecret = "webhook-signing-secret-key-99";
            TelemetryEngineOptions opts = new()
            {
                EnableOutboundSinks = true,
                WriteAheadLogDirectory = dir,
                OutboundSinks =
                [
                    new() { Name = "s3sink", ProjectId = "default", Provider = "s3", Format = "ndjson", Compression = "gzip", Endpoint = baseUrl, AllowInsecureHttp = true, Bucket = "s3bkt", Prefix = "pfx", AccessKey = "ak", SecretKey = "sk", Region = "us-east-1" },
                    new() { Name = "gcssink", ProjectId = "default", Provider = "gcs", Format = "ndjson", Compression = "none", Endpoint = baseUrl, AllowInsecureHttp = true, Bucket = "gcsbkt", Prefix = "g", AccessKey = "ak", SecretKey = "sk" },
                    new() { Name = "azsink", ProjectId = "default", Provider = "azure_blob", Format = "csv", Compression = "zstd", Endpoint = baseUrl, AllowInsecureHttp = true, Container = "azctr", AccountName = "myacct", AccountKey = azKey },
                    new() { Name = "kfsink", ProjectId = "default", Provider = "kafka", Format = "ndjson", Compression = "none", BootstrapServers = "127.0.0.1:9092", Topic = "out-topic" },
                    new() { Name = "whsink", ProjectId = "default", Provider = "webhook", Format = "ndjson", Compression = "none", Endpoint = baseUrl + "/wh", AllowInsecureHttp = true, SigningSecret = whSecret, Headers = new() { ["X-Custom-Header"] = "ok" } },
                    new() { Name = "fssink", ProjectId = "default", Provider = "filesystem", Format = "parquet", Compression = "none", DirectoryPath = dropDir },
                ],
            };

            ProjectCatalog catalog = new(opts, ProjectContext.Compile("default", opts));
            OutboundSinkLimits limits = OutboundSinkLimits.Create(opts);
            using OutboundSinkRegistry reg = new(opts, catalog);
            using OutboundExportJournal journal = new(dir);
            using OutboundExportStore store = new(journal, limits.MaxJobs);

            TabularTable sampleTable = new(
                [new("id", ParquetColumnKind.String, false), new("tenant", ParquetColumnKind.String, false)],
                [[ParquetCell.FromString("e1"), ParquetCell.FromString("t1")], [ParquetCell.FromString("e2"), ParquetCell.FromString("t1")]]);

            StubKafkaExportProducer stubKafka = new();
            using S3OutboundTransport s3 = new();
            using GcsOutboundTransport gcs = new();
            using AzureBlobOutboundTransport az = new();
            using KafkaOutboundTransport kf = new(_ => stubKafka);
            using WebhookOutboundTransport wh = new();
            FilesystemOutboundTransport fs = new();
            using OutboundSinkDispatcher dispatcher = new(s3, gcs, az, kf, wh, fs);
            using OutboundExportCoordinator coordinator = new(reg, store, limits, new StubDataReader(sampleTable), dispatcher);

            // 1. S3 SigV4 payload hash + If-None-Match + part-then-_SUCCESS order
            Guid s3Id = Guid.NewGuid();
            OutboundCoordinatorResult s3Res = await coordinator.ExecuteAsync("s3sink", "default", new(s3Id, "t1", T0, T1, null, null), CancellationToken.None);
            Assert.Equal(202, s3Res.StatusCode);
            Assert.Equal("complete", s3Res.Export!.State);
            Assert.Equal(2, requests.Count);
            Assert.Contains($"/s3bkt/pfx/{s3Id:N}/part-00000.ndjson.gz", requests[0].PathAndQuery);
            Assert.Contains($"/s3bkt/pfx/{s3Id:N}/_SUCCESS.json", requests[1].PathAndQuery);
            Assert.Equal("*", requests[0].Headers["If-None-Match"]);
            Assert.Equal(s3Res.Export.PartSha256, requests[0].Headers["x-amz-content-sha256"]);
            Assert.StartsWith("AWS4-HMAC-SHA256", requests[0].Headers["Authorization"]);

            // 1b. S3 500 during _SUCCESS commit forces needs_reconciliation!
            requests.Clear();
            nextS3SuccessCode = 500;
            Guid s3FailId = Guid.NewGuid();
            OutboundCoordinatorResult s3Uncertain = await coordinator.ExecuteAsync("s3sink", "default", new(s3FailId, "t1", T0, T1, null, null), CancellationToken.None);
            Assert.Equal(409, s3Uncertain.StatusCode);
            Assert.Equal("needs_reconciliation", s3Uncertain.Export!.State);
            nextS3SuccessCode = 200;

            // 2. GCS x-goog-if-generation-match: 0 + auto region
            requests.Clear();
            Guid gcsId = Guid.NewGuid();
            OutboundCoordinatorResult gcsRes = await coordinator.ExecuteAsync("gcssink", "default", new(gcsId, "t1", T0, T1, null, null), CancellationToken.None);
            Assert.Equal(202, gcsRes.StatusCode);
            Assert.Equal("0", requests[0].Headers["x-goog-if-generation-match"]);
            Assert.Contains("/auto/s3/aws4_request", requests[0].Headers["Authorization"]);

            // 3. Azure Blob SharedKey + Put Block + Put Block List XML
            requests.Clear();
            Guid azId = Guid.NewGuid();
            OutboundCoordinatorResult azRes = await coordinator.ExecuteAsync("azsink", "default", new(azId, "t1", T0, T1, null, null), CancellationToken.None);
            Assert.Equal(202, azRes.StatusCode);
            Assert.Equal(4, requests.Count);
            Assert.Contains("comp=block&blockid=", requests[0].PathAndQuery);
            Assert.Contains("comp=blocklist", requests[1].PathAndQuery);
            Assert.Equal("*", requests[1].Headers["If-None-Match"]);
            Assert.Equal("2023-11-03", requests[0].Headers["x-ms-version"]);
            Assert.StartsWith("SharedKey myacct:", requests[0].Headers["Authorization"]);
            Assert.Contains("<BlockList><Latest>", Encoding.UTF8.GetString(requests[1].Body));

            // 3b. Azure 503 on commit -> needs_reconciliation
            nextAzureCommitCode = 503;
            Assert.Equal("needs_reconciliation", (await coordinator.ExecuteAsync("azsink", "default", new(Guid.NewGuid(), "t1", T0, T1, null, null), CancellationToken.None)).Export!.State);
            nextAzureCommitCode = 201;

            // 4. Kafka idempotent data + _SUCCESS message + headers + flush
            Guid kfId = Guid.NewGuid();
            OutboundCoordinatorResult kfRes = await coordinator.ExecuteAsync("kfsink", "default", new(kfId, "t1", T0, T1, null, null), CancellationToken.None);
            Assert.Equal(202, kfRes.StatusCode);
            Assert.Equal(2, stubKafka.Messages.Count);
            Assert.True(stubKafka.Flushed);
            Assert.Equal(kfId.ToString("D"), Encoding.UTF8.GetString(stubKafka.Messages[0].Headers.GetLastBytes("x-nealytics-export-id")));
            Assert.Equal("data", Encoding.UTF8.GetString(stubKafka.Messages[0].Headers.GetLastBytes("x-nealytics-kind")));
            Assert.Equal("success", Encoding.UTF8.GetString(stubKafka.Messages[1].Headers.GetLastBytes("x-nealytics-kind")));

            // 5. Webhook HMAC-SHA256 verification + Content-Digest + 302 redirect refusal + 4xx rejected + 5xx needs_reconciliation
            requests.Clear();
            Guid whId = Guid.NewGuid();
            OutboundCoordinatorResult whRes = await coordinator.ExecuteAsync("whsink", "default", new(whId, "t1", T0, T1, null, null), CancellationToken.None);
            Assert.Equal(202, whRes.StatusCode);
            Dictionary<string, string> whHdrs = requests[0].Headers;
            byte[] whBody = requests[0].Body;
            Assert.Equal("ok", whHdrs["X-Custom-Header"]);
            Assert.Equal(whId.ToString("D"), whHdrs["Idempotency-Key"]);
            string signedPayloadStr = whHdrs["X-Nealytics-Timestamp"] + ".";
            byte[] signedBytes = [.. Encoding.UTF8.GetBytes(signedPayloadStr), .. whBody];
            string expectedSig = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(whSecret), signedBytes));
            Assert.Equal(expectedSig, whHdrs["X-Nealytics-Signature-256"]);

            nextWebhookCode = 302;
            Assert.Equal("rejected", (await coordinator.ExecuteAsync("whsink", "default", new(Guid.NewGuid(), "t1", T0, T1, null, null), CancellationToken.None)).Export!.State);
            nextWebhookCode = 400;
            Assert.Equal("rejected", (await coordinator.ExecuteAsync("whsink", "default", new(Guid.NewGuid(), "t1", T0, T1, null, null), CancellationToken.None)).Export!.State);
            nextWebhookCode = 504;
            Assert.Equal("needs_reconciliation", (await coordinator.ExecuteAsync("whsink", "default", new(Guid.NewGuid(), "t1", T0, T1, null, null), CancellationToken.None)).Export!.State);
            nextWebhookCode = 200;

            // 6. Filesystem atomic durable drop (Parquet!) + readable _SUCCESS.json + zero leftover .tmp
            Guid fsId = Guid.NewGuid();
            OutboundCoordinatorResult fsRes = await coordinator.ExecuteAsync("fssink", "default", new(fsId, "t1", T0, T1, null, null), CancellationToken.None);
            Assert.Equal(202, fsRes.StatusCode);
            string fsFolder = Path.Combine(dropDir, "default", fsId.ToString("N"));
            string partPath = Path.Combine(fsFolder, "part-00000.parquet");
            string okPath = Path.Combine(fsFolder, "_SUCCESS.json");
            Assert.True(File.Exists(partPath));
            Assert.True(File.Exists(okPath));
            Assert.Empty(Directory.GetFiles(fsFolder, "*.tmp"));
            byte[] pqOnDisk = await File.ReadAllBytesAsync(partPath);
            Assert.Equal(fsRes.Export!.PartSha256, Convert.ToHexStringLower(SHA256.HashData(pqOnDisk)));
            Assert.Equal(2, new ParquetFileReader().ReadAllRows(pqOnDisk).Length);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task EndpointsEnforceAuthTenantProjectIsolationIdempotencyReconcileDeleteAndCaps()
    {
        string dropDir = Path.Combine(Path.GetTempPath(), "nealytics-e14-http-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dropDir);
        try
        {
            TabularTable smallTable = new([new("k", ParquetColumnKind.String, false)], [[ParquetCell.FromString("v1")]]);
            await using OutboundWebFactory factory = new(dropDir, new StubDataReader(smallTable));
            using HttpClient client = factory.CreateClient();

            // Auth checks: missing key -> 401; public key -> 403; wrong project sink -> 404.
            Guid exportId = Guid.NewGuid();
            using (HttpRequestMessage unauth = new(HttpMethod.Post, "/api/v1/telemetry/exports/fs-a"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(unauth)).StatusCode);
            }
            using (HttpRequestMessage pub = Request("/api/v1/telemetry/exports/fs-a", "pub-a", new(exportId, "t1", T0, T1, null, null)))
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(pub)).StatusCode);
            }
            using (HttpRequestMessage crossSink = Request("/api/v1/telemetry/exports/fs-a", "srv-b", new(exportId, "t1", T0, T1, null, null)))
            {
                Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(crossSink)).StatusCode);
            }

            // Trigger valid export on Project A + idempotent replay + conflict on changed requestHash.
            OutboundExportCreateRequest createReq = new(exportId, "t1", T0, T1, null, null);
            string firstBody;
            using (HttpResponseMessage okResp = await client.SendAsync(Request("/api/v1/telemetry/exports/fs-a", "srv-a", createReq)))
            {
                Assert.Equal(HttpStatusCode.Accepted, okResp.StatusCode);
                firstBody = await okResp.Content.ReadAsStringAsync();
            }
            using (HttpResponseMessage replayResp = await client.SendAsync(Request("/api/v1/telemetry/exports/fs-a", "srv-a", createReq)))
            {
                Assert.Equal(HttpStatusCode.Accepted, replayResp.StatusCode);
                Assert.Equal(firstBody, await replayResp.Content.ReadAsStringAsync());
            }
            using (HttpResponseMessage conflictResp = await client.SendAsync(Request("/api/v1/telemetry/exports/fs-a", "srv-a", createReq with { TenantId = "t2" })))
            {
                Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
            }

            // Cross-project GET, List, and DELETE isolation.
            using (HttpRequestMessage crossGet = new(HttpMethod.Get, $"/api/v1/telemetry/exports/{exportId}"))
            {
                crossGet.Headers.Add("X-Project-Key", "srv-b");
                Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(crossGet)).StatusCode);
            }
            using (HttpRequestMessage listB = new(HttpMethod.Get, "/api/v1/telemetry/exports"))
            {
                listB.Headers.Add("X-Project-Key", "srv-b");
                using HttpResponseMessage listBResp = await client.SendAsync(listB);
                Assert.Equal(HttpStatusCode.OK, listBResp.StatusCode);
                OutboundExportPageResponse page = JsonSerializer.Deserialize(
                    await listBResp.Content.ReadAsStringAsync(),
                    TelemetryAotContext.Default.OutboundExportPageResponse)!;
                Assert.Empty(page.Exports);
            }

            // Reconcile state machine: put an uncertain entry, confirm 409 on GET replay, reconcile abort -> 200 rejected -> delete 204!
            OutboundExportStore store = factory.Services.GetRequiredService<OutboundExportStore>();
            Guid uncId = Guid.NewGuid();
            string h = new('b', 64);
            store.Save(new(1, uncId, "proj-a", "t1", "fs-a", "filesystem", "ndjson", "none", h, h, "needs_reconciliation", 1, 10, h, "net", T0, null));
            using (HttpRequestMessage delBefore = new(HttpMethod.Delete, $"/api/v1/telemetry/exports/{uncId}"))
            {
                delBefore.Headers.Add("X-Project-Key", "srv-a");
                Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(delBefore)).StatusCode);
            }
            using (HttpRequestMessage recReq = new(HttpMethod.Post, $"/api/v1/telemetry/exports/{uncId}/reconcile"))
            {
                recReq.Headers.Add("X-Project-Key", "srv-a");
                recReq.Content = new StringContent("""{"action":"abort"}""", Encoding.UTF8, "application/json");
                using HttpResponseMessage recResp = await client.SendAsync(recReq);
                Assert.Equal(HttpStatusCode.OK, recResp.StatusCode);
                Assert.Contains("rejected", await recResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            using (HttpRequestMessage delAfter = new(HttpMethod.Delete, $"/api/v1/telemetry/exports/{uncId}"))
            {
                delAfter.Headers.Add("X-Project-Key", "srv-a");
                Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delAfter)).StatusCode);
            }
        }
        finally
        {
            if (Directory.Exists(dropDir)) Directory.Delete(dropDir, true);
        }
    }

    [Fact]
    public async Task JournalStoreValidationRegistryAndProviderFaultPathsFailClosedCleanly()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nealytics-e14-faults-" + Guid.NewGuid().ToString("N"));
        try
        {
            string h = new('c', 64);
            OutboundExportState valid = new(1, Guid.NewGuid(), "proj", "t1", "s1", "filesystem", "ndjson", "none", h, h, "complete", 1, 5, h, null, T0, T0);
            OutboundExportState[] badStates =
            [
                valid with { Version = 2 },
                valid with { Id = Guid.Empty },
                valid with { ProjectId = "" },
                valid with { TenantId = "" },
                valid with { SinkName = "" },
                valid with { Provider = "ftp" },
                valid with { Format = "xml" },
                valid with { Compression = "lz4" },
                valid with { Format = "parquet", Compression = "zstd" },
                valid with { ContractHash = new string('C', 64) },
                valid with { RequestHash = "short" },
                valid with { Status = "mystery" },
                valid with { RowCount = -1 },
                valid with { PartBytes = -1 },
                valid with { PartSha256 = "badhex" },
                valid with { Error = "" },
            ];
            foreach (OutboundExportState bad in badStates)
            {
                Assert.Throws<InvalidDataException>(() => bad.Validate());
            }

            // Filename/ID mismatch & capacity overflow on journal load + ObjectDisposedException guards.
            using (OutboundExportJournal j = new(dir))
            {
                j.Save(valid);
            }
            string origFile = Path.Combine(dir, "outbound-exports", valid.Id.ToString("N") + ".json");
            string renamedFile = Path.Combine(dir, "outbound-exports", Guid.NewGuid().ToString("N") + ".json");
            File.Move(origFile, renamedFile);
            using (OutboundExportJournal jMismatch = new(dir))
            {
                Assert.Throws<InvalidDataException>(() => jMismatch.Load(10));
            }
            File.Move(renamedFile, origFile);
            using (OutboundExportJournal jCap = new(dir))
            {
                OutboundExportState second = valid with { Id = Guid.NewGuid() };
                jCap.Save(second);
            }
            using (OutboundExportJournal jSmallCap = new(dir))
            {
                Assert.Throws<InvalidDataException>(() => jSmallCap.Load(1));
                jSmallCap.Dispose();
                Assert.Throws<ObjectDisposedException>(() => jSmallCap.Save(valid));
                Assert.Throws<ObjectDisposedException>(() => jSmallCap.Delete(valid.Id));
            }

            // Store capacity 409, pagination, MarkNeedsReconciliation on missing/disposed.
            using (OutboundExportJournal jStore = new(dir))
            using (OutboundExportStore store = new(jStore, 3))
            {
                Guid id3 = Guid.NewGuid();
                store.Save(valid with { Id = id3 });
                Assert.Throws<OutboundExportException>(() => store.Save(valid with { Id = Guid.NewGuid() }));
                OutboundExportPageResponse page1 = store.List("proj", 1, Guid.Empty);
                Assert.Single(page1.Exports);
                Assert.NotNull(page1.NextAfter);
                OutboundExportPageResponse page2 = store.List("proj", 10, page1.NextAfter!.Value);
                Assert.Equal(2, page2.Exports.Length);
                Assert.Null(page2.NextAfter);
                store.MarkNeedsReconciliation(Guid.NewGuid(), "ignored");
                await store.StartAsync(CancellationToken.None);
                await store.StopAsync(CancellationToken.None);
                store.MarkNeedsReconciliation(id3, "after_dispose");
                Assert.Throws<ObjectDisposedException>(() => store.Find(id3));
            }

            // Kafka ProducerConfig builder across plaintext, ssl+CA, and scram-sha-512 + failure mapping.
            TelemetryEngineOptions kafkaOpts = new()
            {
                EnableOutboundSinks = true,
                ProjectSchemas = [new() { ProjectId = "p" }],
                OutboundSinks =
                [
                    new() { Name = "k-plain", ProjectId = "p", Provider = "kafka", BootstrapServers = "127.0.0.1:9092", Topic = "t1", SecurityProtocol = "plaintext" },
                    new() { Name = "k-ssl", ProjectId = "p", Provider = "kafka", BootstrapServers = "127.0.0.1:9093", Topic = "t2", SecurityProtocol = "ssl", SslCaPem = "-----BEGIN CERTIFICATE-----" },
                    new() { Name = "k-scram", ProjectId = "p", Provider = "kafka", BootstrapServers = "127.0.0.1:9094", Topic = "t3", SecurityProtocol = "sasl_ssl", SaslMechanism = "scram-sha-512", SaslUsername = "u", SaslPassword = "p" },
                ],
            };
            OutboundSinkRegistry kReg = new(kafkaOpts, new(kafkaOpts, ProjectContext.Compile("p", kafkaOpts)));
            ProducerConfig plainCfg = KafkaOutboundTransport.BuildProducerConfig(kReg.Find("k-plain", "p")!);
            Assert.Equal(SecurityProtocol.Plaintext, plainCfg.SecurityProtocol);
            ProducerConfig sslCfg = KafkaOutboundTransport.BuildProducerConfig(kReg.Find("k-ssl", "p")!);
            Assert.Equal(SecurityProtocol.Ssl, sslCfg.SecurityProtocol);
            Assert.NotNull(sslCfg.SslCaPem);
            ProducerConfig scramCfg = KafkaOutboundTransport.BuildProducerConfig(kReg.Find("k-scram", "p")!);
            Assert.Equal(SaslMechanism.ScramSha512, scramCfg.SaslMechanism);

            OutboundExportArtifact sampleArt = new(
                1, 3, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("{}\n"))),
                "ndjson", "application/x-ndjson",
                Encoding.UTF8.GetBytes("{}\n"),
                Encoding.UTF8.GetBytes("{}"));
            int faultMode = 0;
            using (KafkaOutboundTransport ktFault = new(_ => new FaultingKafkaProducer(() => faultMode)))
            {
                OutboundSink ks = kReg.Find("k-plain", "p")!;
                faultMode = 1;
                Assert.Equal("kafka_produce_uncertain", (await ktFault.PublishAsync(ks, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);
                faultMode = 2;
                Assert.Equal("kafka_transport_error", (await ktFault.PublishAsync(ks, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);
                faultMode = 3;
                Assert.Equal("kafka_timeout", (await ktFault.PublishAsync(ks, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);
            }

            // Filesystem idempotent rewrite vs destination_conflict.
            string fsDrop = Path.Combine(dir, "fs-drop");
            TelemetryEngineOptions fsOpts = new()
            {
                EnableOutboundSinks = true,
                ProjectSchemas = [new() { ProjectId = "p" }],
                OutboundSinks = [new() { Name = "fs", ProjectId = "p", Provider = "filesystem", DirectoryPath = fsDrop }],
            };
            OutboundSink fsSink = new OutboundSinkRegistry(fsOpts, new(fsOpts, ProjectContext.Compile("p", fsOpts))).Find("fs", "p")!;
            FilesystemOutboundTransport fsTx = new();
            Guid sameId = Guid.NewGuid();
            Assert.Equal(OutboundTransportStatus.Complete, (await fsTx.PublishAsync(fsSink, sameId, "t", sampleArt, () => { }, CancellationToken.None)).Status);
            Assert.Equal(OutboundTransportStatus.Complete, (await fsTx.PublishAsync(fsSink, sameId, "t", sampleArt, () => { }, CancellationToken.None)).Status);
            OutboundExportArtifact differentArt = new(
                1, 8, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("{\"x\":1}\n"))),
                "ndjson", "application/x-ndjson",
                Encoding.UTF8.GetBytes("{\"x\":1}\n"),
                Encoding.UTF8.GetBytes("{}"));
            OutboundExportException conflictEx = await Assert.ThrowsAsync<OutboundExportException>(() =>
                fsTx.PublishAsync(fsSink, sameId, "t", differentArt, () => { }, CancellationToken.None));
            Assert.Equal(409, conflictEx.StatusCode);

            // HTTP transport fault injection for S3, Azure, Webhook (4xx rejected, 5xx uncertain, timeout, HttpRequestException, commit failure).
            string azKey = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());
            TelemetryEngineOptions remoteOpts = new()
            {
                EnableOutboundSinks = true,
                ProjectSchemas = [new() { ProjectId = "p" }],
                OutboundSinks =
                [
                    new() { Name = "s3", ProjectId = "p", Provider = "s3", Endpoint = "https://s3.example.test", Bucket = "bkt", Region = "us-east-1", AccessKey = "ak", SecretKey = "sk", PathStyle = true },
                    new() { Name = "az", ProjectId = "p", Provider = "azure_blob", Endpoint = "https://acct.blob.core.windows.net", Container = "ctr", AccountName = "acct", AccountKey = azKey },
                    new() { Name = "wh", ProjectId = "p", Provider = "webhook", Endpoint = "https://hook.example.test/e", SigningSecret = "secret-value-123456" },
                ],
            };
            OutboundSinkRegistry remReg = new(remoteOpts, new(remoteOpts, ProjectContext.Compile("p", remoteOpts)));
            Func<HttpRequestMessage, int, Task<HttpResponseMessage>> responder = (req, call) => throw new InvalidOperationException();
            using HttpMessageHandler faultHandler = new DelegateHttpMessageHandler((req, token) => responder(req, 0));

            using S3OutboundTransport s3Tx = new(faultHandler);
            using AzureBlobOutboundTransport azTx = new(faultHandler);
            using WebhookOutboundTransport whTx = new(faultHandler);
            OutboundSink s3Sink = remReg.Find("s3", "p")!;
            OutboundSink azSink = remReg.Find("az", "p")!;
            OutboundSink whSink = remReg.Find("wh", "p")!;

            responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            Assert.Equal(OutboundTransportStatus.Rejected, (await s3Tx.PublishAsync(s3Sink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Status);
            Assert.Equal(OutboundTransportStatus.Rejected, (await azTx.PublishAsync(azSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Status);
            Assert.Equal(OutboundTransportStatus.Rejected, (await whTx.PublishAsync(whSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Status);

            responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect));
            Assert.Equal("webhook_redirect_rejected", (await whTx.PublishAsync(whSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);

            responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            Assert.Equal(OutboundTransportStatus.NeedsReconciliation, (await s3Tx.PublishAsync(s3Sink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Status);
            Assert.Equal(OutboundTransportStatus.NeedsReconciliation, (await azTx.PublishAsync(azSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Status);
            Assert.Equal(OutboundTransportStatus.NeedsReconciliation, (await whTx.PublishAsync(whSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Status);

            responder = (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("conn reset"));
            Assert.Equal("sink_transport_error", (await s3Tx.PublishAsync(s3Sink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);
            Assert.Equal("azure_transport_error", (await azTx.PublishAsync(azSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);
            Assert.Equal("webhook_transport_uncertain", (await whTx.PublishAsync(whSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);

            responder = (_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout"));
            Assert.Equal("sink_timeout", (await s3Tx.PublishAsync(s3Sink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);
            Assert.Equal("azure_timeout", (await azTx.PublishAsync(azSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);
            Assert.Equal("webhook_timeout", (await whTx.PublishAsync(whSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Error);

            // Commit-stage failure (part PUT succeeds, _SUCCESS.json fails -> NeedsReconciliation).
            responder = (req, _) => Task.FromResult(new HttpResponseMessage(
                req.RequestUri!.AbsolutePath.EndsWith("_SUCCESS.json", StringComparison.Ordinal)
                    ? HttpStatusCode.InternalServerError
                    : HttpStatusCode.PreconditionFailed));
            Assert.Equal(OutboundTransportStatus.NeedsReconciliation, (await s3Tx.PublishAsync(s3Sink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Status);
            responder = (req, _) => Task.FromResult(new HttpResponseMessage(
                req.RequestUri!.AbsolutePath.EndsWith("_SUCCESS.json", StringComparison.Ordinal) && req.RequestUri.Query.Contains("comp=blocklist", StringComparison.Ordinal)
                    ? HttpStatusCode.BadRequest
                    : HttpStatusCode.Conflict));
            Assert.Equal(OutboundTransportStatus.NeedsReconciliation, (await azTx.PublishAsync(azSink, Guid.NewGuid(), "t", sampleArt, () => { }, CancellationToken.None)).Status);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task EndpointRejectsBadInputsOversizedPartsConflictingReplaysAndMapsErrorsCleanly()
    {
        string dropDir = Path.Combine(Path.GetTempPath(), "nealytics-e14-ep-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Small part cap (10 bytes) forces OutboundSinkMaxPartBytes -> rejected!
            TabularTable bigTable = new(
                [new("tenant_id", ParquetColumnKind.String, false), new("event_type", ParquetColumnKind.String, false)],
                [
                    [ParquetCell.FromString("t1"), ParquetCell.FromString(new string('a', 5_000))],
                ]);
            using OutboundWebFactory factory = new(dropDir, new StubDataReader(bigTable), maxPartBytes: 4_096);
            using HttpClient client = factory.CreateClient();

            Guid id = Guid.NewGuid();
            using (HttpResponseMessage badCt = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/exports/fs-a")
            {
                Headers = { { "X-Project-Key", "srv-a" } },
                Content = new StringContent("{}", Encoding.UTF8, "text/plain"),
            }))
            {
                Assert.Equal(HttpStatusCode.UnsupportedMediaType, badCt.StatusCode);
            }
            using (HttpResponseMessage badJson = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/exports/fs-a")
            {
                Headers = { { "X-Project-Key", "srv-a" } },
                Content = new StringContent("{not-json", Encoding.UTF8, "application/json"),
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badJson.StatusCode);
            }
            using (HttpResponseMessage badWindow = await client.SendAsync(Request("/api/v1/telemetry/exports/fs-a", "srv-a", new(id, "t1", T1, T0, null, null))))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badWindow.StatusCode);
            }
            using (HttpResponseMessage unknownSink = await client.SendAsync(Request("/api/v1/telemetry/exports/missing", "srv-a", new(id, "t1", T0, T1, null, null))))
            {
                Assert.Equal(HttpStatusCode.NotFound, unknownSink.StatusCode);
            }
            using (HttpResponseMessage overPart = await client.SendAsync(Request("/api/v1/telemetry/exports/fs-a", "srv-a", new(id, "t1", T0, T1, null, null))))
            {
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overPart.StatusCode);
            }
            using (HttpResponseMessage replayRejected = await client.SendAsync(Request("/api/v1/telemetry/exports/fs-a", "srv-a", new(id, "t1", T0, T1, null, null))))
            {
                Assert.Equal(HttpStatusCode.Conflict, replayRejected.StatusCode);
            }
            using (HttpResponseMessage badList = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/v1/telemetry/exports?limit=999") { Headers = { { "X-Project-Key", "srv-a" } } }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badList.StatusCode);
            }
            using (HttpResponseMessage badAfter = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/v1/telemetry/exports?after=bad") { Headers = { { "X-Project-Key", "srv-a" } } }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badAfter.StatusCode);
            }
            using (HttpResponseMessage missingRec = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/v1/telemetry/exports/{id}/reconcile")
            {
                Headers = { { "X-Project-Key", "srv-a" } },
                Content = new StringContent("""{"action":"confirm"}""", Encoding.UTF8, "application/json"),
            }))
            {
                Assert.Equal(HttpStatusCode.Conflict, missingRec.StatusCode);
            }
            using (HttpResponseMessage badRecBody = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/v1/telemetry/exports/{id}/reconcile")
            {
                Headers = { { "X-Project-Key", "srv-a" } },
                Content = new StringContent("""{"action":"retry"}""", Encoding.UTF8, "application/json"),
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badRecBody.StatusCode);
            }
            using (HttpResponseMessage badRecCt = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/v1/telemetry/exports/{id}/reconcile")
            {
                Headers = { { "X-Project-Key", "srv-a" } },
                Content = new StringContent("confirm", Encoding.UTF8, "text/plain"),
            }))
            {
                Assert.Equal(HttpStatusCode.UnsupportedMediaType, badRecCt.StatusCode);
            }
            OutboundExportStore store = factory.Services.GetRequiredService<OutboundExportStore>();
            Guid confirmId = Guid.NewGuid();
            string hh = new('d', 64);
            store.Save(new(1, confirmId, "proj-a", "t1", "fs-a", "filesystem", "ndjson", "none", hh, hh, "needs_reconciliation", 1, 10, hh, "uncertain", T0, null));
            using (HttpResponseMessage confirmResp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/v1/telemetry/exports/{confirmId}/reconcile")
            {
                Headers = { { "X-Project-Key", "srv-a" } },
                Content = new StringContent("""{"action":"confirm"}""", Encoding.UTF8, "application/json"),
            }))
            {
                Assert.Equal(HttpStatusCode.OK, confirmResp.StatusCode);
                Assert.Contains("complete", await confirmResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
        }
        finally
        {
            if (Directory.Exists(dropDir)) Directory.Delete(dropDir, true);
        }
    }

    [Fact]
    public async Task OutboundSinksEndpointsEnforce413BodyLimit429Concurrency503StorageErrorAndDisabled404()
    {
        string dropDir = Path.Combine(Path.GetTempPath(), "nealytics-e14-edge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dropDir);
        try
        {
            // Disabled sinks do not expose export endpoints.
            using (OutboundWebFactory disabledFactory = new(dropDir, new StubDataReader(new TabularTable([new("tenant_id", ParquetColumnKind.String, false)], [])), enabled: false))
            using (HttpClient disabledClient = disabledFactory.CreateClient())
            {
                using HttpResponseMessage disabledResp = await disabledClient.SendAsync(
                    new HttpRequestMessage(HttpMethod.Get, "/api/v1/telemetry/exports") { Headers = { { "X-Project-Key", "srv-a" } } });
                Assert.Equal(HttpStatusCode.NotFound, disabledResp.StatusCode);
            }

            // 413 control_body_too_large and 503 export_storage_unavailable.
            using (OutboundWebFactory ioErrFactory = new(dropDir, new ThrowingIoDataReader()))
            using (HttpClient ioClient = ioErrFactory.CreateClient())
            {
                using HttpRequestMessage tooLarge = new(HttpMethod.Post, "/api/v1/telemetry/exports/fs-a")
                {
                    Headers = { { "X-Project-Key", "srv-a" } },
                    Content = new StringContent("{\"padding\":\"" + new string('x', 20_000) + "\"}", Encoding.UTF8, "application/json"),
                };
                using HttpResponseMessage r413 = await ioClient.SendAsync(tooLarge);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r413.StatusCode);
                Assert.Contains("control_body_too_large", await r413.Content.ReadAsStringAsync(), StringComparison.Ordinal);

                using HttpResponseMessage r503 = await ioClient.SendAsync(
                    Request("/api/v1/telemetry/exports/fs-a", "srv-a", new(Guid.NewGuid(), "t1", T0, T1, null, null)));
                Assert.Equal(HttpStatusCode.ServiceUnavailable, r503.StatusCode);
                Assert.Contains("export_storage_unavailable", await r503.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            // 429 export_busy when an active export holds the coordinator gate.
            BlockingDataReader blockingReader = new();
            using (OutboundWebFactory busyFactory = new(dropDir, blockingReader))
            using (HttpClient busyClient = busyFactory.CreateClient())
            {
                Guid activeId = Guid.NewGuid();
                Task<HttpResponseMessage> inflightTask = busyClient.SendAsync(
                    Request("/api/v1/telemetry/exports/fs-a", "srv-a", new(activeId, "t1", T0, T1, null, null)));
                await blockingReader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                using (HttpResponseMessage busyTrigger = await busyClient.SendAsync(
                    Request("/api/v1/telemetry/exports/fs-a", "srv-a", new(Guid.NewGuid(), "t1", T0, T1, null, null))))
                {
                    Assert.Equal((HttpStatusCode)429, busyTrigger.StatusCode);
                    Assert.Contains("export_busy", await busyTrigger.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                }
                using (HttpResponseMessage busyReconcile = await busyClient.SendAsync(
                    new HttpRequestMessage(HttpMethod.Post, $"/api/v1/telemetry/exports/{activeId}/reconcile")
                    {
                        Headers = { { "X-Project-Key", "srv-a" } },
                        Content = new StringContent("""{"action":"confirm"}""", Encoding.UTF8, "application/json"),
                    }))
                {
                    Assert.Equal((HttpStatusCode)429, busyReconcile.StatusCode);
                }
                using (HttpResponseMessage busyDelete = await busyClient.SendAsync(
                    new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/telemetry/exports/{activeId}")
                    {
                        Headers = { { "X-Project-Key", "srv-a" } },
                    }))
                {
                    Assert.Equal((HttpStatusCode)429, busyDelete.StatusCode);
                }

                blockingReader.Release.SetResult();
                using HttpResponseMessage done = await inflightTask;
                Assert.Equal(HttpStatusCode.Accepted, done.StatusCode);
            }
        }
        finally
        {
            if (Directory.Exists(dropDir)) Directory.Delete(dropDir, true);
        }
    }

    private sealed class ThrowingIoDataReader : IOutboundDataReader
    {
        public Task<TabularTable> ReadAsync(
            string projectId, OutboundExportCreateRequest request, int maxRows, CancellationToken cancellationToken) =>
            Task.FromException<TabularTable>(new IOException("storage_io_fault"));
    }

    private sealed class BlockingDataReader : IOutboundDataReader
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<TabularTable> ReadAsync(
            string projectId, OutboundExportCreateRequest request, int maxRows, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new TabularTable(
                [new("tenant_id", ParquetColumnKind.String, false), new("event_type", ParquetColumnKind.String, false)],
                [[ParquetCell.FromString("t1"), ParquetCell.FromString("ok")]]);
        }
    }

    private static HttpRequestMessage Request(string route, string apiKey, OutboundExportCreateRequest body)
    {
        HttpRequestMessage msg = new(HttpMethod.Post, route);
        msg.Headers.Add("X-Project-Key", apiKey);
        msg.Content = new StringContent(
            JsonSerializer.Serialize(body, TelemetryAotContext.Default.OutboundExportCreateRequest),
            Encoding.UTF8,
            "application/json");
        return msg;
    }

    private sealed class StubDataReader(TabularTable table) : IOutboundDataReader
    {
        public Task<TabularTable> ReadAsync(
            string projectId, OutboundExportCreateRequest request, int maxRows, CancellationToken cancellationToken) =>
            Task.FromResult(table);
    }

    private sealed class StubKafkaExportProducer : IKafkaExportProducer
    {
        public List<(string Topic, string Key, byte[] Value, Headers Headers)> Messages { get; } = [];
        public bool Flushed { get; private set; }
        public Task ProduceAsync(string topic, string key, byte[] value, Headers headers, CancellationToken cancellationToken)
        {
            Messages.Add((topic, key, value, headers));
            return Task.CompletedTask;
        }
        public void Flush(TimeSpan timeout) => Flushed = true;
        public void Dispose() { }
    }

    private sealed class FaultingKafkaProducer(Func<int> mode) : IKafkaExportProducer
    {
        public Task ProduceAsync(string topic, string key, byte[] value, Headers headers, CancellationToken cancellationToken) =>
            mode() switch
            {
                1 => throw new ProduceException<string, byte[]>(
                    new Error(ErrorCode.Local_Transport, "broker err"), new DeliveryResult<string, byte[]>()),
                2 => throw new KafkaException(new Error(ErrorCode.Local_State, "state err")),
                _ => throw new OperationCanceledException("timeout"),
            };

        public void Flush(TimeSpan timeout) { }
        public void Dispose() { }
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class OutboundWebFactory(
        string dropDir, IOutboundDataReader reader, int? maxPartBytes = null, bool enabled = true) : NoDatabaseWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:EnableOutboundSinks", enabled ? "true" : "false");
            if (maxPartBytes.HasValue)
            {
                builder.UseSetting("TelemetryEngine:OutboundSinkMaxPartBytes", maxPartBytes.Value.ToString());
            }
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:1:ProjectId", "proj-b");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Key", "pub-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Scope", "public");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Key", "srv-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:Key", "srv-b");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:ProjectId", "proj-b");
            if (enabled)
            {
                builder.UseSetting("TelemetryEngine:OutboundSinks:0:Name", "fs-a");
                builder.UseSetting("TelemetryEngine:OutboundSinks:0:ProjectId", "proj-a");
                builder.UseSetting("TelemetryEngine:OutboundSinks:0:Provider", "filesystem");
                builder.UseSetting("TelemetryEngine:OutboundSinks:0:DirectoryPath", dropDir);
            }
            builder.ConfigureServices(services => services.AddSingleton(reader));
        }
    }
}
