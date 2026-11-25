using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Infrastructure.Storage.Wal;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class ImportJobRetentionTests : IClassFixture<ImportJobRetentionTests.Fixture>
{
    private readonly NdjsonImportHttpTests.Factory _factory;
    public ImportJobRetentionTests(Fixture fixture) => _factory = fixture.Host;
    private static string Route(Guid job) => "/api/v1/telemetry/import/jobs/" + job;

    [Fact]
    public void JournalDeleteUnlinksManifestThenSynchronizesAndChecksOwnership()
    {
        string directory = Path.Combine(Path.GetTempPath(), "nealytics-retention-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            List<string> calls = [];
            using (var journal = new ImportJobJournal(directory,
                (path, mode) => new(path, mode, FileAccess.ReadWrite, FileShare.None),
                path => { WalDirectoryDurability.Synchronize(path); calls.Add("sync:" + Path.GetFileName(path)); },
                (source, target) => File.Move(source, target, true),
                path => { calls.Add("unlink:" + Path.GetFileName(path)); File.Delete(path); }))
            {
                var state = ImportJobTestSupport.Ready() with { SourceBytes = 3, Status = "complete" };
                Assert.Equal("Import job manifest is missing.",
                    Assert.Throws<IOException>(() => journal.Delete(state.Id)).Message);

                journal.Save(state);
                calls.Clear();

                journal.Delete(state.Id);
                Assert.Equal(new[] { "unlink:" + state.Id.ToString("N") + ".json", "sync:import-jobs" }, calls);
                Assert.Empty(journal.Load(2));
            }

            // Default File.Delete constructor also deletes manifest permanently.
            using (var defaultJournal = new ImportJobJournal(directory))
            {
                var state = ImportJobTestSupport.Ready() with { SourceBytes = 3, Status = "complete" };
                defaultJournal.Save(state);
                Assert.True(File.Exists(Path.Combine(directory, "import-jobs", state.Id.ToString("N") + ".json")));
                defaultJournal.Delete(state.Id);
                Assert.False(File.Exists(Path.Combine(directory, "import-jobs", state.Id.ToString("N") + ".json")));

                defaultJournal.Dispose();
                Assert.Throws<ObjectDisposedException>(() => defaultJournal.Delete(state.Id));
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void StoreDeleteValidatesExistenceFaultsOnIoErrorsAndReclaimsCapacity()
    {
        using (var harness = new ImportJobTestSupport.Harness())
        {
            // Missing id throws InvalidOperationException without faulting store.
            Assert.Equal("Import job does not exist.",
                Assert.Throws<InvalidOperationException>(() => harness.Store.Delete(Guid.NewGuid())).Message);
            Assert.Equal(0, harness.Store.Count);

            var first = ImportJobTestSupport.Ready() with { SourceBytes = 3, Status = "complete" };
            var second = ImportJobTestSupport.Ready(ImportJobTestSupport.Request(total: 3)) with { SourceBytes = 3, Status = "complete" };
            harness.Store.Save(first);
            harness.Store.Save(second);
            Assert.Equal(2, harness.Store.Count);
            Assert.Throws<InvalidOperationException>(() => harness.Store.Save(
                ImportJobTestSupport.Ready(ImportJobTestSupport.Request(total: 3)) with { SourceBytes = 3, Status = "complete" }));

            harness.Store.Delete(first.Id);
            Assert.Equal(1, harness.Store.Count);
            Assert.Null(harness.Store.Find(first.Id));

            var third = ImportJobTestSupport.Ready(ImportJobTestSupport.Request(total: 3)) with { SourceBytes = 3, Status = "complete" };
            harness.Store.Save(third);
            Assert.Equal(2, harness.Store.Count);

            harness.Restart();
            Assert.Null(harness.Store.Find(first.Id));
            Assert.Equal(second, harness.Store.Find(second.Id));
            Assert.Equal(third, harness.Store.Find(third.Id));
        }

        // Unlink failure faults store so subsequent operations throw IOException.
        using var faultyHarness = new ImportJobTestSupport.Harness(directory => new ImportJobJournal(
            directory,
            (path, mode) => new(path, mode, FileAccess.ReadWrite, FileShare.None),
            WalDirectoryDurability.Synchronize,
            (source, target) => File.Move(source, target, true),
            _ => throw new IOException("unlink failed")));
        var saved = ImportJobTestSupport.Ready() with { SourceBytes = 3, Status = "complete" };
        faultyHarness.Store.Save(saved);
        Assert.Throws<IOException>(() => faultyHarness.Store.Delete(saved.Id));
        Assert.Equal("Import job journal is unavailable until restart.",
            Assert.Throws<IOException>(() => faultyHarness.Store.Delete(saved.Id)).Message);
        Assert.Equal("Import job journal is unavailable until restart.",
            Assert.Throws<IOException>(() => faultyHarness.Store.Count).Message);
    }

    [Fact]
    public async Task CoordinatorDeleteAllowsOnlyTerminalStatesEnforcesIsolationAndFencesBusyJobs()
    {
        using var harness = new ImportJobTestSupport.Harness();

        // Missing & cross-project isolation.
        Assert.Equal(ImportJobResult.Reject(404, "job_not_found"),
            harness.Coordinator.Delete(Guid.NewGuid(), "p"));

        // Non-terminal "ready" refuses deletion.
        var partial = ImportJobTestSupport.Request(total: 6, offset: 0);
        Assert.Equal(202, (await harness.Append(partial, "{}\n")).StatusCode);
        Assert.Equal(ImportJobResult.Reject(404, "job_not_found"),
            harness.Coordinator.Delete(partial.JobId, "other"));
        Assert.Equal(ImportJobResult.Reject(409, "job_not_terminal"),
            harness.Coordinator.Delete(partial.JobId, "p"));

        // Non-terminal "needs_reconciliation" refuses deletion; after "abort" -> "rejected", deletion succeeds.
        var failedSecond = partial with { ChunkId = Guid.NewGuid(), Offset = 3 };
        await Assert.ThrowsAsync<IOException>(() => harness.Append(failedSecond, "{}\n",
            _ => Task.FromException<NdjsonImportResponse>(new IOException("crash"))));
        Assert.Equal(ImportJobResult.Reject(409, "job_not_terminal"),
            harness.Coordinator.Delete(partial.JobId, "p"));

        Assert.Equal("rejected", harness.Coordinator.Reconcile(partial.JobId, "p", new("abort", null)).Job!.State);
        Assert.Equal(new ImportJobResult(204, null, null), harness.Coordinator.Delete(partial.JobId, "p"));
        Assert.Equal(0, harness.Store.Count);

        // Complete job can be deleted and same jobId can be reused afterward.
        var completed = ImportJobTestSupport.Request(total: 3, offset: 0, job: partial.JobId);
        Assert.Equal("complete", (await harness.Append(completed, "{}\n")).Job!.State);
        Assert.Equal(new ImportJobResult(204, null, null), harness.Coordinator.Delete(completed.JobId, "p"));
        Assert.Equal(ImportJobResult.Reject(404, "job_not_found"), harness.Coordinator.Get(completed.JobId, "p"));

        // Active "processing" job holding gate returns 429 job_busy, and direct in-memory "processing" state returns 409 job_not_terminal.
        var busy = ImportJobTestSupport.Request(total: 3, offset: 0);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = harness.Append(busy, ingest: async _ =>
        {
            entered.SetResult();
            await release.Task;
            return new NdjsonImportResponse(1, 3, null);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ImportJobResult.Reject(429, "job_busy"), harness.Coordinator.Delete(busy.JobId, "p"));
        release.SetResult();
        await inFlight.WaitAsync(TimeSpan.FromSeconds(5));

        var syntheticProcessing = ImportJobTestSupport.Pending();
        harness.Store.Save(syntheticProcessing);
        Assert.Equal(ImportJobResult.Reject(409, "job_not_terminal"),
            harness.Coordinator.Delete(syntheticProcessing.Id, "p"));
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
    public async Task DeleteRouteEnforcesPinnedServerCredentialsAndHeaderPrecedence(string? query, string? header, int expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, Route(Guid.NewGuid()) + (query is null ? "" : "?k=" + query));
        if (header is not null) request.Headers.Add("X-Project-Key", header);
        using var response = await _factory.Client.SendAsync(request);
        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Fact]
    public async Task DeleteRouteRemovesTerminalJobReclaimsCapacityCoversRawAuthAndHandlesFaults()
    {
        await using var factory = new NdjsonImportHttpTests.Factory(configure: options =>
        {
            options.EnableImportJobs = true;
            options.ImportJobMaxJobs = 1;
        });
        using var client = factory.CreateClient();

        // Verify endpoint metadata.
        var endpoint = Assert.Single(factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            route => route.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "DeleteImportJob");
        Assert.Equal("/api/v1/telemetry/import/jobs/{jobId:guid}", endpoint.RoutePattern.RawText);

        // Complete a job via HTTP -> saturates ImportJobMaxJobs = 1.
        Guid firstJob = Guid.NewGuid();
        string body = NdjsonRecordReaderTests.Event();
        int bodyBytes = Encoding.UTF8.GetByteCount(body);
        using (var upload = Upload(firstJob, Guid.NewGuid(), body, bodyBytes, 0))
        using (var created = await client.SendAsync(upload))
        {
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        }
        using (var blocked = Upload(Guid.NewGuid(), Guid.NewGuid(), body, bodyBytes, 0))
        using (var capacity = await client.SendAsync(blocked))
        {
            Assert.Equal(HttpStatusCode.Conflict, capacity.StatusCode);
            Assert.Equal("{\"error\":\"job_capacity\"}", await capacity.Content.ReadAsStringAsync());
        }

        // Delete terminal job -> 204 No Content with empty body; GET returns 404; listing is empty.
        using (var delete = await client.DeleteAsync(Route(firstJob) + "?k=server-key"))
        {
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            Assert.Equal("", await delete.Content.ReadAsStringAsync());
        }
        using (var missing = await client.GetAsync(Route(firstJob) + "?k=server-key"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        using (var listing = await client.GetAsync("/api/v1/telemetry/import/jobs?k=server-key"))
        {
            Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
            var page = (await listing.Content.ReadFromJsonAsync<ImportJobPage>())!;
            Assert.Empty(page.Jobs);
        }

        // Capacity reclaimed: new rejected job succeeds, and can also be deleted (leaving WAL intact).
        Guid rejectedJob = Guid.NewGuid();
        using (var badUpload = Upload(rejectedJob, Guid.NewGuid(), "{\n", 2, 0))
        using (var badResult = await client.SendAsync(badUpload))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badResult.StatusCode);
        }
        Assert.Single(await File.ReadAllLinesAsync(factory.WalPath));

        // Fault storage via deleted missing manifest on disk -> DELETE returns 503 job_storage_unavailable.
        File.Delete(Path.Combine(Path.GetDirectoryName(factory.WalPath)!, "import-jobs", rejectedJob.ToString("N") + ".json"));
        using (var faultDelete = await client.DeleteAsync(Route(rejectedJob) + "?k=server-key"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, faultDelete.StatusCode);
            Assert.Equal("{\"error\":\"job_storage_unavailable\"}", await faultDelete.Content.ReadAsStringAsync());
        }

        // Raw RequestDelegate 403 branch for disallowed project key.
        await using var projectHost = new ProjectContextHttpTests.Factory(customize: options =>
        {
            options.EnableNdjsonImport = true;
            options.EnableImportJobs = true;
            options.IngestionKeys.Add(new() { Key = "disallowed-server", Scope = "server", ProjectId = "missing" });
        });
        var rawEndpoint = Assert.Single(projectHost.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            route => route.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "DeleteImportJob");
        using var scope = projectHost.Services.CreateScope();
        var rawContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        rawContext.Request.RouteValues["jobId"] = Guid.NewGuid().ToString();
        rawContext.Request.Headers["X-Project-Key"] = "disallowed-server";
        rawContext.Response.Body = new MemoryStream();
        await rawEndpoint.RequestDelegate!(rawContext);
        Assert.Equal(403, rawContext.Response.StatusCode);
    }

    private static HttpRequestMessage Upload(Guid job, Guid chunk, string body, long total, long offset)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Route(job) + "/chunks/" + chunk + "?offset=" + offset + "&k=server-key")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson")
        };
        request.Headers.Add("X-Import-Source", ImportJobTestSupport.Source);
        request.Headers.Add("X-Import-Source-Bytes", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return request;
    }

    public sealed class Fixture : IAsyncLifetime
    {
        public NdjsonImportHttpTests.Factory Host { get; } = new(configure: options => options.EnableImportJobs = true);
        public Task InitializeAsync() => Task.CompletedTask;
        public Task DisposeAsync() => Host.DisposeAsync().AsTask();
    }
}
