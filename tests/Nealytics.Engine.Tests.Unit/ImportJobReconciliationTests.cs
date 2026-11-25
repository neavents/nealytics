using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class ImportJobReconciliationTests : IClassFixture<ImportJobReconciliationTests.Fixture>
{
    private readonly NdjsonImportHttpTests.Factory _factory;
    public ImportJobReconciliationTests(Fixture fixture) => _factory = fixture.Host;
    private static string ReconcileRoute(Guid job) => "/api/v1/telemetry/import/jobs/" + job + "/reconcile";

    [Fact]
    public async Task DiscardClearsUncertainAttemptAllowsResumeAndRejectsDiscardedChunkRetry()
    {
        using var harness = new ImportJobTestSupport.Harness();
        var first = ImportJobTestSupport.Request(total: 6, offset: 0);
        Assert.Equal(202, (await harness.Append(first, "{}\n")).StatusCode);

        var uncertain = first with { ChunkId = Guid.NewGuid(), Offset = 3 };
        await Assert.ThrowsAsync<IOException>(() => harness.Append(uncertain, "{}\n",
            _ => Task.FromException<NdjsonImportResponse>(new IOException("commit uncertain"))));

        var before = harness.Coordinator.Get(first.JobId, "p");
        Assert.Equal("needs_reconciliation", before.Job!.State);
        Assert.Equal(3, before.Job.NextByteOffset);
        Assert.Equal(1, before.Job.AcceptedRecords);

        var reconciled = harness.Coordinator.Reconcile(first.JobId, "p", new("discard", null));
        Assert.Equal(200, reconciled.StatusCode);
        Assert.Equal("ready", reconciled.Job!.State);
        Assert.Equal(3, reconciled.Job.NextByteOffset);
        Assert.Equal(1, reconciled.Job.AcceptedRecords);
        Assert.Null(reconciled.Job.Receipt);

        // Restart preserves discarded ready state without marking uncertain again.
        harness.Restart();
        var recovered = harness.Coordinator.Get(first.JobId, "p");
        Assert.Equal(reconciled.Job, recovered.Job);

        // Retrying the exact discarded chunkId returns 409 chunk_conflict without NRE or ingestion.
        Assert.Equal(ImportJobResult.Reject(409, "chunk_conflict"),
            await harness.Append(uncertain, "{}\n", _ => throw new Exception("must not ingest discarded chunk")));

        // Uploading with a fresh chunkId from offset 3 completes the job.
        var replacement = uncertain with { ChunkId = Guid.NewGuid() };
        var completed = await harness.Append(replacement, "{}\n");
        Assert.Equal(202, completed.StatusCode);
        Assert.Equal("complete", completed.Job!.State);
        Assert.Equal(6, completed.Job.NextByteOffset);
        Assert.Equal(2, completed.Job.AcceptedRecords);
    }

    [Fact]
    public async Task ConfirmAdvancesReadyAndCompleteJobsWithDefaultOrExplicitAcceptedRecords()
    {
        using var harness = new ImportJobTestSupport.Harness();

        // Intermediate chunk confirmed with explicit acceptedRecords = 1 -> ready
        var job1 = ImportJobTestSupport.Request(total: 6, offset: 0);
        await Assert.ThrowsAsync<IOException>(() => harness.Append(job1, "{}\n",
            _ => Task.FromException<NdjsonImportResponse>(new IOException("uncertain"))));

        var ready = harness.Coordinator.Reconcile(job1.JobId, "p", new("confirm", 1));
        Assert.Equal(200, ready.StatusCode);
        Assert.Equal("ready", ready.Job!.State);
        Assert.Equal(3, ready.Job.NextByteOffset);
        Assert.Equal(1, ready.Job.AcceptedRecords);
        Assert.Equal(new NdjsonImportResponse(1, 3, null), ready.Job.Receipt);

        // Confirmed chunkId retry is idempotent.
        var retried = await harness.Append(job1, "{}\n", _ => throw new Exception("must not re-ingest"));
        Assert.Equal(202, retried.StatusCode);
        Assert.Equal(ready.Job, retried.Job);

        // Final chunk confirmed with null acceptedRecords defaults to 0 and marks job complete.
        var finalChunk = job1 with { ChunkId = Guid.NewGuid(), Offset = 3 };
        await Assert.ThrowsAsync<IOException>(() => harness.Append(finalChunk, "{}\n",
            _ => Task.FromException<NdjsonImportResponse>(new IOException("uncertain"))));

        var complete = harness.Coordinator.Reconcile(job1.JobId, "p", new("confirm", null));
        Assert.Equal(200, complete.StatusCode);
        Assert.Equal("complete", complete.Job!.State);
        Assert.Equal(6, complete.Job.NextByteOffset);
        Assert.Equal(1, complete.Job.AcceptedRecords);
        Assert.Equal(new NdjsonImportResponse(0, 3, null), complete.Job.Receipt);

        harness.Restart();
        Assert.Equal(complete.Job, harness.Coordinator.Get(job1.JobId, "p").Job);
    }

    [Fact]
    public void ConfirmSupportsExactUpperAcceptedBoundsInManifest()
    {
        using var harness = new ImportJobTestSupport.Harness();
        var request = ImportJobTestSupport.Request(total: 10_000, offset: 0);
        harness.Store.Save(ImportJobTestSupport.Pending(request) with
        {
            Status = "processing",
            ChunkBytes = 10_000
        });
        harness.Store.MarkUncertain(request.JobId);

        Assert.Equal(ImportJobResult.Reject(400, "invalid_job_reconcile_request"),
            harness.Coordinator.Reconcile(request.JobId, "p", new("confirm", 10_001)));

        var maxValid = harness.Coordinator.Reconcile(request.JobId, "p", new("confirm", 10_000));
        Assert.Equal(200, maxValid.StatusCode);
        Assert.Equal("complete", maxValid.Job!.State);
        Assert.Equal(10_000, maxValid.Job.AcceptedRecords);

        var zeroChunk = ImportJobTestSupport.Request(total: 0, offset: 0);
        harness.Store.Save(ImportJobTestSupport.Pending(zeroChunk) with
        {
            Status = "processing",
            ChunkBytes = 0
        });
        harness.Store.MarkUncertain(zeroChunk.JobId);

        var minValid = harness.Coordinator.Reconcile(zeroChunk.JobId, "p", new("confirm", 0));
        Assert.Equal(200, minValid.StatusCode);
        Assert.Equal("complete", minValid.Job!.State);
        Assert.Equal(0, minValid.Job.AcceptedRecords);
    }

    [Fact]
    public async Task AbortMarksUncertainJobRejectedAndBlocksFurtherChunksAcrossRestart()
    {
        using var harness = new ImportJobTestSupport.Harness();
        var first = ImportJobTestSupport.Request(total: 6, offset: 0);
        Assert.Equal(202, (await harness.Append(first, "{}\n")).StatusCode);

        var second = first with { ChunkId = Guid.NewGuid(), Offset = 3 };
        await Assert.ThrowsAsync<IOException>(() => harness.Append(second, "{}\n",
            _ => Task.FromException<NdjsonImportResponse>(new IOException("uncertain"))));

        var aborted = harness.Coordinator.Reconcile(first.JobId, "p", new("abort", null));
        Assert.Equal(200, aborted.StatusCode);
        Assert.Equal("rejected", aborted.Job!.State);
        Assert.Equal(3, aborted.Job.NextByteOffset);
        Assert.Equal(1, aborted.Job.AcceptedRecords);
        Assert.Equal(new NdjsonImportResponse(0, 0, "reconciliation_aborted"), aborted.Job.Receipt);

        harness.Restart();
        Assert.Equal(aborted.Job, harness.Coordinator.Get(first.JobId, "p").Job);
        Assert.Equal(ImportJobResult.Reject(409, "job_terminal"),
            await harness.Append(first with { ChunkId = Guid.NewGuid(), Offset = 3 }));
    }

    [Fact]
    public async Task CoordinatorRejectsInvalidRequestsBusyJobsMissingProjectsAndNonUncertainStates()
    {
        using var harness = new ImportJobTestSupport.Harness();
        var request = ImportJobTestSupport.Request(total: 6, offset: 0);
        Assert.Equal(202, (await harness.Append(request, "{}\n")).StatusCode);

        // Invalid request shapes return 400 invalid_job_reconcile_request.
        foreach (ImportJobReconcileRequest? bad in new ImportJobReconcileRequest?[]
        {
            null,
            new(null, null),
            new("", null),
            new("unknown", null),
            new("DISCARD", null),
            new("discard", 0),
            new("abort", 0),
            new("confirm", -1),
            new("confirm", 10_001)
        })
        {
            Assert.Equal(ImportJobResult.Reject(400, "invalid_job_reconcile_request"),
                harness.Coordinator.Reconcile(request.JobId, "p", bad));
        }

        // Missing job / cross-project isolation / ready non-reconcilable state.
        Assert.Equal(ImportJobResult.Reject(404, "job_not_found"),
            harness.Coordinator.Reconcile(Guid.NewGuid(), "p", new("discard", null)));
        Assert.Equal(ImportJobResult.Reject(404, "job_not_found"),
            harness.Coordinator.Reconcile(request.JobId, "other", new("discard", null)));
        Assert.Equal(ImportJobResult.Reject(409, "job_not_reconcilable"),
            harness.Coordinator.Reconcile(request.JobId, "p", new("discard", null)));

        // AcceptedRecords > state.ChunkBytes returns 400 invalid_job_reconcile_request and keeps state unchanged.
        var uncertain = request with { ChunkId = Guid.NewGuid(), Offset = 3 };
        await Assert.ThrowsAsync<IOException>(() => harness.Append(uncertain, "{}\n",
            _ => Task.FromException<NdjsonImportResponse>(new IOException("uncertain"))));
        Assert.Equal(ImportJobResult.Reject(400, "invalid_job_reconcile_request"),
            harness.Coordinator.Reconcile(request.JobId, "p", new("confirm", 4)));
        Assert.Equal("needs_reconciliation", harness.Coordinator.Get(request.JobId, "p").Job!.State);

        // Exactly ChunkBytes succeeds cleanly (kills > vs >= mutation).
        var validEdge = harness.Coordinator.Reconcile(request.JobId, "p", new("confirm", 3));
        Assert.Equal(200, validEdge.StatusCode);
        Assert.Equal("complete", validEdge.Job!.State);

        // Busy concurrent gate returns 429 job_busy.
        var busyJob = ImportJobTestSupport.Request(total: 3, offset: 0);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = harness.Append(busyJob, ingest: async _ =>
        {
            entered.SetResult();
            await release.Task;
            return new NdjsonImportResponse(1, 3, null);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ImportJobResult.Reject(429, "job_busy"),
            harness.Coordinator.Reconcile(busyJob.JobId, "p", new("discard", null)));
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(null, null, 401)]
    [InlineData("unknown", null, 401)]
    [InlineData("public-key", null, 403)]
    [InlineData("unpinned-key", null, 403)]
    [InlineData("unit-key-1", null, 403)]
    [InlineData("server-key", "unknown", 401)]
    [InlineData("unknown", "server-key", 404)]
    [InlineData(null, "server-key", 404)]
    public async Task ReconcileRouteEnforcesPinnedServerCredentialsAndHeaderPrecedence(string? query, string? header, int expected)
    {
        Guid job = Guid.NewGuid();
        using var request = JsonRequest(job, "{\"action\":\"discard\"}", query: query, header: header);
        using var response = await _factory.Client.SendAsync(request);
        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Fact]
    public async Task ReconcileRouteValidatesPayloadErrorsAndStorageFaultsEndToEnd()
    {
        await using var factory = new NdjsonImportHttpTests.Factory(configure: options => options.EnableImportJobs = true);
        using var client = factory.CreateClient();

        // Route metadata verification.
        var endpoint = Assert.Single(factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            route => route.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "ReconcileImportJob");
        Assert.Equal("/api/v1/telemetry/import/jobs/{jobId:guid}/reconcile", endpoint.RoutePattern.RawText);
        Assert.Equal(typeof(ImportJobResponse), Assert.Single(endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>()).Type);

        Guid job = Guid.NewGuid();

        // 415 unsupported media type.
        using (var wrongMedia = new HttpRequestMessage(HttpMethod.Post, ReconcileRoute(job) + "?k=server-key")
        {
            Content = new StringContent("{\"action\":\"discard\"}", Encoding.UTF8, "application/x-ndjson")
        })
        using (var response = await client.SendAsync(wrongMedia))
        {
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
            Assert.Equal("{\"error\":\"unsupported_content_type\"}", await response.Content.ReadAsStringAsync());
        }

        // 413 oversized control body (ContentLength and streamed paths).
        using (var large = JsonRequest(job, new string(' ', 4097)))
        using (var response = await client.SendAsync(large))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            Assert.Equal("{\"error\":\"control_body_too_large\"}", await response.Content.ReadAsStringAsync());
        }
        using (var streamedLarge = new HttpRequestMessage(HttpMethod.Post, ReconcileRoute(job) + "?k=server-key")
        {
            Content = new StreamedJsonContent(new byte[4097])
        })
        using (var response = await client.SendAsync(streamedLarge))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            Assert.Equal("{\"error\":\"control_body_too_large\"}", await response.Content.ReadAsStringAsync());
        }

        // 400 malformed JSON and invalid request body.
        using (var malformed = JsonRequest(job, "{"))
        using (var response = await client.SendAsync(malformed))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("{\"error\":\"invalid_job_reconcile_request\"}", await response.Content.ReadAsStringAsync());
        }

        // Real uncertain job seeded into store -> reconciled over HTTP -> queryable via GET.
        var store = factory.Services.GetRequiredService<ImportJobStore>();
        Guid chunk = Guid.NewGuid();
        string body = NdjsonRecordReaderTests.Event() + "\n";
        int bytes = Encoding.UTF8.GetByteCount(body);
        store.Save(new(1, job, "p", ImportJobTestSupport.Source, bytes,
            factory.Services.GetRequiredService<ImportJobContracts>().Find("p"),
            "processing", 0, 0, chunk, 0, bytes, ImportJobTestSupport.Hash(body), null));
        store.MarkUncertain(job);

        using (var confirm = JsonRequest(job, "{\"action\":\"confirm\",\"acceptedRecords\":1}"))
        using (var response = await client.SendAsync(confirm))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("complete", json.RootElement.GetProperty("state").GetString());
            Assert.Equal(1, json.RootElement.GetProperty("acceptedRecords").GetInt64());
            Assert.Equal(bytes, json.RootElement.GetProperty("nextByteOffset").GetInt64());
        }

        // Faulted journal returns 503 job_storage_unavailable on reconcile.
        Guid faultedJob = Guid.NewGuid();
        string tempPath = Path.Combine(Path.GetDirectoryName(factory.WalPath)!, "import-jobs", faultedJob.ToString("N") + ".tmp");
        File.WriteAllText(tempPath, "torn");
        using var faultWrite = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/import/jobs/" + faultedJob + "/chunks/" + Guid.NewGuid() + "?offset=0&k=server-key")
        {
            Content = new StringContent("", Encoding.UTF8, "application/x-ndjson")
        };
        faultWrite.Headers.Add("X-Import-Source", ImportJobTestSupport.Source);
        faultWrite.Headers.Add("X-Import-Source-Bytes", "0");
        using (var trigger = await client.SendAsync(faultWrite))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, trigger.StatusCode);
        }
        using (var reconcileFault = JsonRequest(job, "{\"action\":\"discard\"}"))
        using (var response = await client.SendAsync(reconcileFault))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("{\"error\":\"job_storage_unavailable\"}", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task ReconcileRouteCoversRawForbiddenAndUnreadableBodyBranches()
    {
        await using var factory = new ProjectContextHttpTests.Factory(customize: options =>
        {
            options.EnableNdjsonImport = true;
            options.EnableImportJobs = true;
            options.IngestionKeys.Add(new() { Key = "disallowed-server", Scope = "server", ProjectId = "missing" });
        });
        var endpoint = Assert.Single(factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            route => route.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "ReconcileImportJob");
        using var scope = factory.Services.CreateScope();

        var forbiddenContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        forbiddenContext.Request.RouteValues["jobId"] = Guid.NewGuid().ToString();
        forbiddenContext.Request.Headers["X-Project-Key"] = "disallowed-server";
        forbiddenContext.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(forbiddenContext);
        Assert.Equal(403, forbiddenContext.Response.StatusCode);

        var ioContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        ioContext.Request.RouteValues["jobId"] = Guid.NewGuid().ToString();
        ioContext.Request.Headers["X-Project-Key"] = "alpha-key";
        ioContext.Request.ContentType = "application/json";
        ioContext.Request.Body = new FailingStream(new BadHttpRequestException("bad frame", 400));
        ioContext.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(ioContext);
        Assert.Equal(503, ioContext.Response.StatusCode);
    }

    private static HttpRequestMessage JsonRequest(Guid job, string json, string? query = "server-key", string? header = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, ReconcileRoute(job) + (query is null ? "" : "?k=" + query))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (header is not null) request.Headers.Add("X-Project-Key", header);
        return request;
    }

    private sealed class StreamedJsonContent : HttpContent
    {
        private readonly byte[] _bytes;

        public StreamedJsonContent(byte[] bytes)
        {
            _bytes = bytes;
            Headers.ContentType = new("application/json");
        }

        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_bytes).AsTask();
    }

    private sealed class FailingStream(Exception failure) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw failure;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(failure);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public sealed class Fixture : IAsyncLifetime
    {
        public NdjsonImportHttpTests.Factory Host { get; } = new(configure: options => options.EnableImportJobs = true);
        public Task InitializeAsync() => Task.CompletedTask;
        public Task DisposeAsync() => Host.DisposeAsync().AsTask();
    }
}
