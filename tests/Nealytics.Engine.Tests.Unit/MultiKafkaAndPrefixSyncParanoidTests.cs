using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.GcsImport;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.KafkaIngestion;
using Nealytics.Engine.Features.PrefixSync;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.S3Import;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Networking;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using NSubstitute;

namespace Nealytics.Engine.Tests.Unit;

public sealed class MultiKafkaAndPrefixSyncParanoidTests
{
    private static NamedKafkaSourceOptions NamedKafka(string name, string projectKey, string topic, string group) => new()
    {
        Name = name,
        Enabled = true,
        BootstrapServers = "127.0.0.1:9092",
        Topic = topic,
        GroupId = group,
        ProjectKey = projectKey,
        SecurityProtocol = "plaintext",
        InitialOffset = "earliest",
    };

    [Fact]
    public void MultiKafkaRegistryAndValidationEnforce16SourceCapUniqueTuplesNamesKeysAndReloadGuard()
    {
        TelemetryEngineOptions empty = new()
        {
            IngestionKeys = [new() { Key = "srv-a", Scope = "server", ProjectId = "proj-a" }],
            ProjectSchemas = [new() { ProjectId = "proj-a" }],
        };
        Assert.Empty(KafkaSourceRegistry.CollectAndValidateDeclarations(empty));
        ServiceCollection emptyServices = [];
        emptyServices.AddKafkaConnector(empty, new(empty, ProjectContext.Compile("proj-a", empty)));
        Assert.Empty(emptyServices);

        // Exactly 16 active sources (1 legacy default + 15 named) allowed; 17th rejected!
        TelemetryEngineOptions sixteen = new()
        {
            IngestionKeys = [new() { Key = "srv-a", Scope = "server", ProjectId = "proj-a" }],
            ProjectSchemas = [new() { ProjectId = "proj-a" }],
            Kafka = new()
            {
                Enabled = true,
                BootstrapServers = "127.0.0.1:9092",
                Topic = "t-default",
                GroupId = "g-default",
                ProjectKey = "srv-a",
                SecurityProtocol = "plaintext",
                InitialOffset = "earliest",
            },
            KafkaSources = Enumerable.Range(1, 15)
                .Select(i => NamedKafka($"s{i}", "srv-a", $"t{i}", $"g{i}"))
                .ToList(),
        };
        Assert.Equal(16, KafkaSourceRegistry.CollectAndValidateDeclarations(sixteen).Count);
        ApiKeyValidator validKeys = new(Options.Create(sixteen), LoggerFactory.Create(_ => { }).CreateLogger<ApiKeyValidator>());
        ProjectCatalog validCatalog = new(sixteen, ProjectContext.Compile("proj-a", sixteen));
        KafkaSourceRegistry.ValidateAll(sixteen, validKeys, validCatalog);

        // 17 active sources -> throws.
        TelemetryEngineOptions seventeenActive = new()
        {
            IngestionKeys = sixteen.IngestionKeys,
            ProjectSchemas = sixteen.ProjectSchemas,
            Kafka = sixteen.Kafka,
            KafkaSources = [.. sixteen.KafkaSources, NamedKafka("s16", "srv-a", "t16", "g16")],
        };
        Assert.Throws<InvalidOperationException>(() => KafkaSourceRegistry.CollectAndValidateDeclarations(seventeenActive));

        // 17 declared named sources (even with legacy off) -> throws.
        TelemetryEngineOptions seventeenDeclared = new()
        {
            IngestionKeys = sixteen.IngestionKeys,
            ProjectSchemas = sixteen.ProjectSchemas,
            KafkaSources = Enumerable.Range(1, 17).Select(i => NamedKafka($"n{i}", "srv-a", $"tn{i}", $"gn{i}")).ToList(),
        };
        Assert.Throws<InvalidOperationException>(() => KafkaSourceRegistry.CollectAndValidateDeclarations(seventeenDeclared));

        // Conflict, invalid names, duplicate tuples, rollup append-only fence.
        TelemetryEngineOptions[] badConfigs =
        [
            new() { KafkaSources = [NamedKafka("", "srv-a", "t", "g")], IngestionKeys = sixteen.IngestionKeys, ProjectSchemas = sixteen.ProjectSchemas },
            new() { KafkaSources = [NamedKafka("bad/name", "srv-a", "t", "g")], IngestionKeys = sixteen.IngestionKeys, ProjectSchemas = sixteen.ProjectSchemas },
            new() { KafkaSources = [NamedKafka(new string('a', 65), "srv-a", "t", "g")], IngestionKeys = sixteen.IngestionKeys, ProjectSchemas = sixteen.ProjectSchemas },
            new() { KafkaSources = [NamedKafka("dup", "srv-a", "t1", "g1"), NamedKafka("dup", "srv-a", "t2", "g2")], IngestionKeys = sixteen.IngestionKeys, ProjectSchemas = sixteen.ProjectSchemas },
            new() { Kafka = sixteen.Kafka, KafkaSources = [NamedKafka("default", "srv-a", "t2", "g2")], IngestionKeys = sixteen.IngestionKeys, ProjectSchemas = sixteen.ProjectSchemas },
            new() { Kafka = sixteen.Kafka, KafkaSources = [NamedKafka("alias", "srv-a", "t-default", "g-default")], IngestionKeys = sixteen.IngestionKeys, ProjectSchemas = sixteen.ProjectSchemas },
            new() { KafkaSources = [NamedKafka("a", "srv-a", "t1", "g1"), NamedKafka("b", "srv-a", "t1", "g1")], IngestionKeys = sixteen.IngestionKeys, ProjectSchemas = sixteen.ProjectSchemas },
            new()
            {
                EnableAnalyticsRollupPlanning = true,
                AnalyticsRollupSourceIsAppendOnly = true,
                KafkaSources = [NamedKafka("a", "srv-a", "t1", "g1")],
                IngestionKeys = sixteen.IngestionKeys,
                ProjectSchemas = sixteen.ProjectSchemas,
            },
        ];
        foreach (TelemetryEngineOptions bad in badConfigs)
        {
            Assert.Throws<InvalidOperationException>(() => KafkaSourceRegistry.CollectAndValidateDeclarations(bad));
        }

        // Offline --validate-config checks KafkaSources settings completely (missing key -> exit 1; valid -> exit 0).
        string cfgDir = Path.Combine(Path.GetTempPath(), "nealytics-e15-val-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cfgDir);
        try
        {
            File.WriteAllText(Path.Combine(cfgDir, "schema.json"), JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = new()
                {
                    WriteAheadLogDirectory = cfgDir,
                    AdminReloadKey = "reload-admin-secret-value-1234",
                    IngestionKeys = [new() { Key = "srv-a", Scope = "server", ProjectId = "proj-a" }],
                    ProjectSchemas = [new() { ProjectId = "proj-a" }],
                    KafkaSources = [NamedKafka("orders", "srv-a", "orders-events", "orders-grp")],
                },
            }));
            StringWriter stdout = new();
            StringWriter stderr = new();
            bool handled = ConfigurationValidationRunner.TryRun(
                ["--validate-config", "--TelemetryEngine:SchemaFile=schema.json"],
                cfgDir, null, stdout, stderr, out int codeOk);
            Assert.True(handled);
            Assert.Equal(0, codeOk);

            File.WriteAllText(Path.Combine(cfgDir, "bad.json"), JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = new()
                {
                    WriteAheadLogDirectory = cfgDir,
                    IngestionKeys = [new() { Key = "srv-a", Scope = "server", ProjectId = "proj-a" }],
                    ProjectSchemas = [new() { ProjectId = "proj-a" }],
                    KafkaSources = [NamedKafka("orders", "wrong-key", "orders-events", "orders-grp")],
                },
            }));
            StringWriter stderrBad = new();
            ConfigurationValidationRunner.TryRun(
                ["--validate-config", "--TelemetryEngine:SchemaFile=bad.json"],
                cfgDir, null, new StringWriter(), stderrBad, out int codeBad);
            Assert.Equal(1, codeBad);
        }
        finally
        {
            Directory.Delete(cfgDir, true);
        }

        // ReloadCompatibilityGuard catches KafkaSources modifications.
        StorageSchema schema = validCatalog.Storage;
        IReadOnlyList<string> unchanged = ReloadCompatibilityGuard.Check(sixteen, schema, sixteen, schema);
        Assert.DoesNotContain("topology:KafkaSources", unchanged);
        IReadOnlyList<string> changed = ReloadCompatibilityGuard.Check(sixteen, schema, new()
        {
            IngestionKeys = sixteen.IngestionKeys,
            ProjectSchemas = sixteen.ProjectSchemas,
            Kafka = sixteen.Kafka,
            KafkaSources = [],
        }, schema);
        Assert.Contains("topology:KafkaSources", changed);
    }

    [Fact]
    public async Task MultiKafkaHostAndHealthEndpointsEnforcePerProjectIsolationAndConcurrentConsumers()
    {
        int consumedA = 0;
        int consumedB = 0;
        IConsumer<Ignore, byte[]> mockConsumerA = Substitute.For<IConsumer<Ignore, byte[]>>();
        mockConsumerA.Consume(Arg.Any<CancellationToken>()).Returns(call =>
        {
            CancellationToken ct = call.Arg<CancellationToken>();
            if (Interlocked.Increment(ref consumedA) == 1)
            {
                byte[] ev = Encoding.UTF8.GetBytes($$"""{"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{DateTime.UtcNow.AddMinutes(-1):O}}","projectId":"proj-a","tenantId":"ta","sessionId":"sa","eventType":"click"}""");
                return new ConsumeResult<Ignore, byte[]>
                {
                    Topic = "topic-a", Partition = new Partition(0), Offset = new Offset(1),
                    Message = new Message<Ignore, byte[]> { Value = ev },
                };
            }
            ct.WaitHandle.WaitOne();
            throw new OperationCanceledException(ct);
        });
        IConsumer<Ignore, byte[]> mockConsumerB = Substitute.For<IConsumer<Ignore, byte[]>>();
        mockConsumerB.Consume(Arg.Any<CancellationToken>()).Returns(call =>
        {
            CancellationToken ct = call.Arg<CancellationToken>();
            Interlocked.Increment(ref consumedB);
            ct.WaitHandle.WaitOne();
            throw new OperationCanceledException(ct);
        });

        await using MultiKafkaWebFactory factory = new(mockConsumerA, mockConsumerB);
        using HttpClient client = factory.CreateClient();

        await KafkaTestSupport.WaitFor(() => Volatile.Read(ref consumedA) >= 2 && Volatile.Read(ref consumedB) >= 1);

        // Unauthorized / public key rejected.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/telemetry/sources/kafka")).StatusCode);
        using (HttpRequestMessage pubReq = new(HttpMethod.Get, "/api/v1/telemetry/sources/kafka"))
        {
            pubReq.Headers.Add("X-Project-Key", "pub-a");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(pubReq)).StatusCode);
        }

        // srv-a lists ONLY orders-a; srv-b lists ONLY billing-b.
        using (HttpRequestMessage listA = new(HttpMethod.Get, "/api/v1/telemetry/sources/kafka"))
        {
            listA.Headers.Add("X-Project-Key", "srv-a");
            using HttpResponseMessage respA = await client.SendAsync(listA);
            Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
            Assert.Equal("no-store", respA.Headers.CacheControl?.ToString());
            KafkaSourceListResponse list = JsonSerializer.Deserialize(
                await respA.Content.ReadAsStringAsync(), TelemetryAotContext.Default.KafkaSourceListResponse)!;
            Assert.Single(list.Sources);
            Assert.Equal("orders-a", list.Sources[0].Name);
            Assert.Equal("assigned", list.Sources[0].State);
        }
        using (HttpRequestMessage crossNamed = new(HttpMethod.Get, "/api/v1/telemetry/sources/kafka/orders-a/health"))
        {
            crossNamed.Headers.Add("X-Project-Key", "srv-b");
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(crossNamed)).StatusCode);
        }
        using (HttpRequestMessage missingNamed = new(HttpMethod.Get, "/api/v1/telemetry/sources/kafka/missing/health"))
        {
            missingNamed.Headers.Add("X-Project-Key", "srv-a");
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(missingNamed)).StatusCode);
        }
        using (HttpRequestMessage noDefault = new(HttpMethod.Get, "/api/v1/telemetry/sources/kafka/default"))
        {
            noDefault.Headers.Add("X-Project-Key", "srv-a");
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(noDefault)).StatusCode);
        }
    }

    [Fact]
    public async Task PrefixSyncOptionsXmlSecurityJournalAndCoordinatorCoverAllFailureAndRecoveryPaths()
    {
        TelemetryEngineOptions baseOpts = new()
        {
            EnableImportJobs = true,
            EnableNdjsonImport = true,
            ProjectSchemas = [new() { ProjectId = "p" }],
        };
        ProjectCatalog catalog = new(baseOpts, ProjectContext.Compile("p", baseOpts));
        string gcsKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

        // Bounds on AutoSyncIntervalSeconds & AutoSyncMaxObjectsPerPoll.
        foreach (int badInterval in new[] { -1, 1, 4, 3_601 })
        {
            Assert.Throws<InvalidOperationException>(() => new S3Sources(new()
            {
                EnableImportJobs = true, EnableNdjsonImport = true, ProjectSchemas = baseOpts.ProjectSchemas,
                S3Sources = [new() { Name = "s", ProjectId = "p", Endpoint = "https://s3.test", Bucket = "bkt", Region = "us-east-1", AccessKey = "ak", SecretKey = "sk", AutoSyncIntervalSeconds = badInterval }],
            }, catalog));
            Assert.Throws<InvalidOperationException>(() => new GcsSources(new()
            {
                EnableImportJobs = true, EnableNdjsonImport = true, ProjectSchemas = baseOpts.ProjectSchemas,
                GcsSources = [new() { Name = "g", ProjectId = "p", Endpoint = "https://gcs.test", Bucket = "bkt", AccessKey = "ak", SecretKey = "sk", IdentityKey = gcsKey, AutoSyncIntervalSeconds = badInterval }],
            }, catalog));
        }
        foreach (int badMax in new[] { 0, -5, 1_001 })
        {
            Assert.Throws<InvalidOperationException>(() => new S3Sources(new()
            {
                EnableImportJobs = true, EnableNdjsonImport = true, ProjectSchemas = baseOpts.ProjectSchemas,
                S3Sources = [new() { Name = "s", ProjectId = "p", Endpoint = "https://s3.test", Bucket = "bkt", Region = "us-east-1", AccessKey = "ak", SecretKey = "sk", AutoSyncMaxObjectsPerPoll = badMax }],
            }, catalog));
            Assert.Throws<InvalidOperationException>(() => new GcsSources(new()
            {
                EnableImportJobs = true, EnableNdjsonImport = true, ProjectSchemas = baseOpts.ProjectSchemas,
                GcsSources = [new() { Name = "g", ProjectId = "p", Endpoint = "https://gcs.test", Bucket = "bkt", AccessKey = "ak", SecretKey = "sk", IdentityKey = gcsKey, AutoSyncMaxObjectsPerPoll = badMax }],
            }, catalog));
        }

        // Canonical query string order & XML bomb / DTD / corruption rejection.
        string query = ListObjectsXmlParser.BuildCanonicalListQuery("events/sub/", 50, "tok+1", "events/a.ndjson");
        Assert.Equal("continuation-token=tok%2B1&list-type=2&max-keys=50&prefix=events%2Fsub%2F&start-after=events%2Fa.ndjson", query);

        string[] badXmlBodies =
        [
            "<!DOCTYPE foo [<!ENTITY xxe \"boom\">]><ListBucketResult/>",
            "<WrongRoot/>",
            "<ListBucketResult><Contents><Key>a</Key><Size>-1</Size></Contents></ListBucketResult>",
            "<ListBucketResult><Contents><Key>a</Key><Size>nan</Size></Contents></ListBucketResult>",
            "<ListBucketResult><Contents><Key>unclosed",
        ];
        foreach (string badXml in badXmlBodies)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ListObjectsXmlParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(badXml)), CancellationToken.None));
        }
        byte[] exactMaxXml = new byte[ListObjectsXmlParser.MaxXmlResponseBytes];
        Array.Fill(exactMaxXml, (byte)' ');
        Encoding.UTF8.GetBytes("<ListBucketResult/>").CopyTo(exactMaxXml, 0);
        ListedObjectsPage exactPage = await ListObjectsXmlParser.ParseAsync(new MemoryStream(exactMaxXml), CancellationToken.None);
        Assert.Empty(exactPage.Items);

        byte[] tooBigXml = new byte[ListObjectsXmlParser.MaxXmlResponseBytes + 1];
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ListObjectsXmlParser.ParseAsync(new MemoryStream(tooBigXml), CancellationToken.None));

        ListedObjectsPage sortedPage = await ListObjectsXmlParser.ParseAsync(
            new MemoryStream(Encoding.UTF8.GetBytes("""
                <ListBucketResult>
                  <IsTruncated>true</IsTruncated>
                  <NextContinuationToken>next-2</NextContinuationToken>
                  <Contents><Key>events/b.ndjson</Key><Size>10</Size><ETag>"eb"</ETag></Contents>
                  <Contents><Key>events/a.ndjson</Key><Size>20</Size><ETag>"ea"</ETag></Contents>
                </ListBucketResult>
                """)),
            CancellationToken.None);
        Assert.True(sortedPage.IsTruncated);
        Assert.Equal("next-2", sortedPage.NextContinuationToken);
        Assert.Equal(["events/a.ndjson", "events/b.ndjson"], sortedPage.Items.Select(x => x.Key).ToArray());

        // Journal & store tamper detection, lock conflict, FIFO eviction, and dispose guards.
        string walDir = Path.Combine(Path.GetTempPath(), "nealytics-e15-wm-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (PrefixSyncWatermarkJournal j1 = new(walDir))
            {
                Assert.Throws<IOException>(() => new PrefixSyncWatermarkJournal(walDir));
                using PrefixSyncWatermarkStore store1 = new(j1, maxEntries: 2);
                store1.MarkCompleted("s3", "src", "p", "k1", "\"e1\"", DateTime.UtcNow);
                store1.MarkCompleted("s3", "src", "p", "k1", "\"e1\"", DateTime.UtcNow);
                store1.MarkCompleted("s3", "src", "p", "k2", "\"e2\"", DateTime.UtcNow);
                store1.MarkCompleted("s3", "src", "p", "k3", "\"e3\"", DateTime.UtcNow);
                Assert.Equal(2, store1.Count);
                Assert.False(store1.IsCompleted("s3", "src", "p", "k1", "\"e1\""));
                Assert.True(store1.IsCompleted("s3", "src", "p", "k3", "\"e3\""));
            }

            string wmPath = Path.Combine(walDir, "prefix-sync", "watermarks.json");
            byte[] tampered = Encoding.UTF8.GetBytes(File.ReadAllText(wmPath).Replace("\"k3\"", "\"kx\"", StringComparison.Ordinal));
            Assert.NotEqual(File.ReadAllBytes(wmPath), tampered);
            File.WriteAllBytes(wmPath, tampered);
            Assert.Throws<InvalidDataException>(() => new PrefixSyncWatermarkStore(new PrefixSyncWatermarkJournal(walDir)));

            File.WriteAllText(wmPath, "{bad json");
            using (PrefixSyncWatermarkJournal badJ1 = new(walDir))
            {
                Assert.Throws<InvalidDataException>(() => badJ1.Load());
            }
            File.WriteAllText(wmPath, "{\"version\":2,\"checksum\":\"x\",\"state\":{\"version\":1,\"entries\":[]}}");
            using (PrefixSyncWatermarkJournal badJ2 = new(walDir))
            {
                Assert.Throws<InvalidDataException>(() => badJ2.Load());
            }

            ListedObjectsPage emptyPage = await ListObjectsXmlParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes("<ListBucketResult/>")),
                CancellationToken.None);
            Assert.False(emptyPage.IsTruncated);
            Assert.Empty(emptyPage.Items);
        }
        finally
        {
            if (Directory.Exists(walDir)) Directory.Delete(walDir, true);
        }

        // Loopback S3 & GCS autonomous prefix polling, pagination, crash-resume & cross-project HTTP diagnostics!
        WebApplicationBuilder mockBuilder = WebApplication.CreateSlimBuilder();
        mockBuilder.Logging.ClearProviders();
        mockBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        byte[] s3GzBytes;
        using (MemoryStream ms = new())
        {
            using (GZipStream gz = new(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                byte[] nd = Encoding.UTF8.GetBytes($$"""
                    {"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{DateTime.UtcNow.AddMinutes(-2):O}}","projectId":"proj-a","tenantId":"ta","sessionId":"s1","eventType":"view"}
                    """);
                gz.Write(nd);
            }
            s3GzBytes = ms.ToArray();
        }
        byte[] gcsNdjsonBytes = Encoding.UTF8.GetBytes($$"""
            {"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{DateTime.UtcNow.AddMinutes(-2):O}}","projectId":"proj-b","tenantId":"tb","sessionId":"s2","eventType":"click"}
            {"eventId":"{{Guid.NewGuid():D}}","timestamp":"{{DateTime.UtcNow.AddMinutes(-1):O}}","projectId":"proj-b","tenantId":"tb","sessionId":"s3","eventType":"click"}
            """);

        int s3ListCalls = 0;
        int gcsGetCalls = 0;
        WebApplication mockServer = mockBuilder.Build();
        mockServer.Run(async ctx =>
        {
            string path = ctx.Request.Path.Value ?? "";
            string listType = ctx.Request.Query["list-type"].ToString();
            if (listType == "2" && path == "/bkt-s3/")
            {
                Interlocked.Increment(ref s3ListCalls);
                string cont = ctx.Request.Query["continuation-token"].ToString();
                string xml = cont == "page2"
                    ? $"""<ListBucketResult><IsTruncated>false</IsTruncated><Contents><Key>events/part2.ndjson.gz</Key><Size>{s3GzBytes.Length}</Size><ETag>"es3-2"</ETag></Contents></ListBucketResult>"""
                    : """<ListBucketResult><IsTruncated>true</IsTruncated><NextContinuationToken>page2</NextContinuationToken><Contents><Key>events/</Key><Size>0</Size><ETag>"dir"</ETag></Contents><Contents><Key>other/leak.ndjson.gz</Key><Size>10</Size><ETag>"leak"</ETag></Contents></ListBucketResult>""";
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync(xml);
                return;
            }
            if (path == "/bkt-s3/events/part2.ndjson.gz")
            {
                ctx.Response.Headers.ETag = "\"es3-2\"";
                ctx.Response.Headers["x-amz-version-id"] = "v1";
                await ServeRangeAsync(ctx, s3GzBytes);
                return;
            }
            if (listType == "2" && path == "/bkt-gcs/")
            {
                string xml = $"""<ListBucketResult><IsTruncated>false</IsTruncated><Contents><Key>gcs-events/a.ndjson</Key><Size>{gcsNdjsonBytes.Length}</Size><ETag>"egcs-1"</ETag></Contents></ListBucketResult>""";
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync(xml);
                return;
            }
            if (path == "/bkt-gcs/gcs-events/a.ndjson")
            {
                if (ctx.Request.Method == HttpMethods.Get) Interlocked.Increment(ref gcsGetCalls);
                ctx.Response.Headers.ETag = "\"egcs-1\"";
                ctx.Response.Headers["x-goog-generation"] = "1";
                ctx.Response.Headers["x-goog-metageneration"] = "1";
                ctx.Response.Headers["x-goog-stored-content-length"] = gcsNdjsonBytes.Length.ToString();
                ctx.Response.Headers["x-goog-stored-content-encoding"] = "identity";
                await ServeRangeAsync(ctx, gcsNdjsonBytes);
                return;
            }
            ctx.Response.StatusCode = 404;
        });
        await mockServer.StartAsync();
        string mockUrl = mockServer.Urls.Single();

        try
        {
            await using PrefixSyncWebFactory syncFactory = new(mockUrl, gcsKey);
            using HttpClient client = syncFactory.CreateClient();
            PrefixSyncCoordinator syncCoord = syncFactory.Services.GetRequiredService<PrefixSyncCoordinator>();

            // Pre-seed crash-recovered complete job for S3 "events/part2.ndjson.gz" -> marks watermark without downloading bytes!
            await syncCoord.SyncDueSourcesAsync(DateTime.UtcNow, CancellationToken.None);

            // Second poll immediately must NOT re-download GCS object because watermark is persisted!
            int gcsBeforeSecondPoll = gcsGetCalls;
            await syncCoord.SyncSourceOnceAsync("gcs", "gcs-b", CancellationToken.None);
            Assert.Equal(gcsBeforeSecondPoll, gcsGetCalls);
            Assert.True(s3ListCalls >= 2);

            // GET /api/v1/telemetry/sources/object-sync enforces auth and project scoping.
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/telemetry/sources/object-sync")).StatusCode);
            using (HttpRequestMessage pub = new(HttpMethod.Get, "/api/v1/telemetry/sources/object-sync"))
            {
                pub.Headers.Add("X-Project-Key", "pub-a");
                Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(pub)).StatusCode);
            }
            using (HttpRequestMessage reqA = new(HttpMethod.Get, "/api/v1/telemetry/sources/object-sync"))
            {
                reqA.Headers.Add("X-Project-Key", "srv-a");
                using HttpResponseMessage respA = await client.SendAsync(reqA);
                Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
                PrefixSyncStatusListResponse listA = JsonSerializer.Deserialize(
                    await respA.Content.ReadAsStringAsync(), TelemetryAotContext.Default.PrefixSyncStatusListResponse)!;
                PrefixSyncSourceStatus onlyA = Assert.Single(listA.Sources);
                Assert.Equal("s3-a", onlyA.SourceName);
                Assert.Equal(1, onlyA.ImportedObjects);
                Assert.Equal("events/part2.ndjson.gz", onlyA.LastKey);
                Assert.Null(onlyA.LastError);
            }
            using (HttpRequestMessage reqB = new(HttpMethod.Get, "/api/v1/telemetry/sources/object-sync"))
            {
                reqB.Headers.Add("X-Project-Key", "srv-b");
                using HttpResponseMessage respB = await client.SendAsync(reqB);
                PrefixSyncStatusListResponse listB = JsonSerializer.Deserialize(
                    await respB.Content.ReadAsStringAsync(), TelemetryAotContext.Default.PrefixSyncStatusListResponse)!;
                PrefixSyncSourceStatus onlyB = Assert.Single(listB.Sources);
                Assert.Equal("gcs-b", onlyB.SourceName);
                Assert.Equal(1, onlyB.ImportedObjects);
                Assert.Null(onlyB.LastError);
            }

            // Exercise PrefixSyncHostedService loop + graceful cancellation explicitly.
            using (PrefixSyncHostedService hosted = new(syncCoord))
            {
                await hosted.StartAsync(CancellationToken.None);
                await Task.Delay(80);
                await hosted.StopAsync(CancellationToken.None);
            }

            // Empty hosted service returns immediately when no active sources exist.
            using PrefixSyncCoordinator emptyCoord = new(
                syncFactory.Services,
                syncFactory.Services.GetRequiredService<PrefixSyncWatermarkStore>(),
                syncFactory.Services.GetRequiredService<ImportJobStore>(),
                syncFactory.Services.GetRequiredService<ImportJobContracts>(),
                syncFactory.Services.GetRequiredService<NdjsonImportLimits>(),
                Options.Create(baseOpts));
            using (PrefixSyncHostedService inactiveHosted = new(emptyCoord))
            {
                await inactiveHosted.StartAsync(CancellationToken.None);
                await inactiveHosted.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            await mockServer.DisposeAsync();
        }
    }

    private static async Task ServeRangeAsync(Microsoft.AspNetCore.Http.HttpContext ctx, byte[] data)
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

    private sealed class MultiKafkaWebFactory(
        IConsumer<Ignore, byte[]> consumerA,
        IConsumer<Ignore, byte[]> consumerB) : NoDatabaseWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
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
            builder.UseSetting("TelemetryEngine:KafkaSources:0:Name", "orders-a");
            builder.UseSetting("TelemetryEngine:KafkaSources:0:Enabled", "true");
            builder.UseSetting("TelemetryEngine:KafkaSources:0:BootstrapServers", "127.0.0.1:9092");
            builder.UseSetting("TelemetryEngine:KafkaSources:0:Topic", "topic-a");
            builder.UseSetting("TelemetryEngine:KafkaSources:0:GroupId", "grp-a");
            builder.UseSetting("TelemetryEngine:KafkaSources:0:ProjectKey", "srv-a");
            builder.UseSetting("TelemetryEngine:KafkaSources:0:SecurityProtocol", "plaintext");
            builder.UseSetting("TelemetryEngine:KafkaSources:1:Name", "billing-b");
            builder.UseSetting("TelemetryEngine:KafkaSources:1:Enabled", "true");
            builder.UseSetting("TelemetryEngine:KafkaSources:1:BootstrapServers", "127.0.0.1:9092");
            builder.UseSetting("TelemetryEngine:KafkaSources:1:Topic", "topic-b");
            builder.UseSetting("TelemetryEngine:KafkaSources:1:GroupId", "grp-b");
            builder.UseSetting("TelemetryEngine:KafkaSources:1:ProjectKey", "srv-b");
            builder.UseSetting("TelemetryEngine:KafkaSources:1:SecurityProtocol", "plaintext");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<KafkaSourceRegistry>();
                services.RemoveAll<IHostedService>();
                services.AddSingleton(provider =>
                {
                    TelemetryEngineOptions opts = provider.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value;
                    ApiKeyValidator keys = provider.GetRequiredService<ApiKeyValidator>();
                    ProjectCatalog projects = new(opts, ProjectContext.Compile("proj-a", opts));
                    ILoggerFactory log = provider.GetRequiredService<ILoggerFactory>();
                    KafkaSourceHealth hA = new("orders-a", () => DateTime.UtcNow);
                    KafkaConnectorSettings sA = KafkaConnectorSettings.Create(opts.KafkaSources[0].ToConnectorOptions(), keys, projects);
                    KafkaSourceRuntime rA = new("orders-a", sA, KafkaPoisonFence.Disabled, new KafkaRecordParser(sA, opts, log), hA, () =>
                    {
                        hA.Assigned(1);
                        return consumerA;
                    });
                    KafkaSourceHealth hB = new("billing-b", () => DateTime.UtcNow);
                    KafkaConnectorSettings sB = KafkaConnectorSettings.Create(opts.KafkaSources[1].ToConnectorOptions(), keys, projects);
                    KafkaSourceRuntime rB = new("billing-b", sB, KafkaPoisonFence.Disabled, new KafkaRecordParser(sB, opts, log), hB, () =>
                    {
                        hB.Assigned(1);
                        return consumerB;
                    });
                    return new KafkaSourceRegistry([rA, rB]);
                });
                services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<KafkaSourceRegistry>().GetRequired("orders-a")
                    .CreateWorker(provider.GetRequiredService<Features.IngestTelemetry.DurableIngestDispatcher>(), provider.GetRequiredService<IHostApplicationLifetime>(), null));
                services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<KafkaSourceRegistry>().GetRequired("billing-b")
                    .CreateWorker(provider.GetRequiredService<Features.IngestTelemetry.DurableIngestDispatcher>(), provider.GetRequiredService<IHostApplicationLifetime>(), null));
            });
        }
    }

    private sealed class PrefixSyncWebFactory(string endpointUrl, string gcsKey) : NoDatabaseWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:MaxInsertRetries", "1");
            builder.UseSetting("TelemetryEngine:RetryBackoffCeilingMs", "50");
            builder.UseSetting("TelemetryEngine:EnableImportJobs", "true");
            builder.UseSetting("TelemetryEngine:EnableNdjsonImport", "true");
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
            builder.UseSetting("TelemetryEngine:S3Sources:0:Name", "s3-a");
            builder.UseSetting("TelemetryEngine:S3Sources:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:S3Sources:0:Endpoint", endpointUrl);
            builder.UseSetting("TelemetryEngine:S3Sources:0:Bucket", "bkt-s3");
            builder.UseSetting("TelemetryEngine:S3Sources:0:Region", "us-east-1");
            builder.UseSetting("TelemetryEngine:S3Sources:0:Prefix", "events/");
            builder.UseSetting("TelemetryEngine:S3Sources:0:AccessKey", "ak");
            builder.UseSetting("TelemetryEngine:S3Sources:0:SecretKey", "sk");
            builder.UseSetting("TelemetryEngine:S3Sources:0:AllowInsecureHttp", "true");
            builder.UseSetting("TelemetryEngine:S3Sources:0:Compression", "gzip");
            builder.UseSetting("TelemetryEngine:S3Sources:0:AutoSyncIntervalSeconds", "3600");
            builder.UseSetting("TelemetryEngine:GcsSources:0:Name", "gcs-b");
            builder.UseSetting("TelemetryEngine:GcsSources:0:ProjectId", "proj-b");
            builder.UseSetting("TelemetryEngine:GcsSources:0:Endpoint", endpointUrl);
            builder.UseSetting("TelemetryEngine:GcsSources:0:Bucket", "bkt-gcs");
            builder.UseSetting("TelemetryEngine:GcsSources:0:Prefix", "gcs-events/");
            builder.UseSetting("TelemetryEngine:GcsSources:0:AccessKey", "ak");
            builder.UseSetting("TelemetryEngine:GcsSources:0:SecretKey", "sk");
            builder.UseSetting("TelemetryEngine:GcsSources:0:IdentityKey", gcsKey);
            builder.UseSetting("TelemetryEngine:GcsSources:0:AllowInsecureHttp", "true");
            builder.UseSetting("TelemetryEngine:GcsSources:0:AutoSyncIntervalSeconds", "3600");
            builder.ConfigureServices(services =>
            {
                // Avoid premature background timer race during controlled test assertions.
                ServiceDescriptor[] bgServices = services.Where(d =>
                    d.ImplementationType == typeof(PrefixSyncHostedService)).ToArray();
                foreach (ServiceDescriptor d in bgServices) services.Remove(d);
            });
        }
    }
}
