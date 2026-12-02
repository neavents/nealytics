namespace Nealytics.Engine.Features.PrefixSync;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.GcsImport;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ImportParquet;
using Nealytics.Engine.Features.S3Import;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Networking;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

internal sealed class PrefixSyncCoordinator : IDisposable
{
    private sealed class MutableSourceStatus(string provider, string sourceName, string projectId, int intervalSeconds)
    {
        public string Provider { get; } = provider;
        public string SourceName { get; } = sourceName;
        public string ProjectId { get; } = projectId;
        public int IntervalSeconds { get; } = intervalSeconds;
        public long ImportedObjects;
        public long ImportedChunks;
        public DateTime? LastPollAtUtc;
        public string? LastKey;
        public string? LastError;
        public DateTime NextDueUtc = DateTime.MinValue;

        public PrefixSyncSourceStatus Snapshot() => new(
            Provider,
            SourceName,
            ProjectId,
            IntervalSeconds,
            ImportedObjects,
            ImportedChunks,
            LastPollAtUtc,
            LastKey,
            LastError);
    }

    private delegate Task<ImportJobResult> ProviderAppendHandler<in TSnapshot>(
        TSnapshot snapshot,
        Guid jobId,
        Guid chunkId,
        long offset,
        IngestionKeyPolicy policy,
        DateTime receivedAt,
        IServiceProvider scopeServices,
        CancellationToken cancellationToken);

    private readonly IServiceProvider _services;
    private readonly PrefixSyncWatermarkStore _watermarks;
    private readonly ImportJobStore _jobStore;
    private readonly ImportJobContracts _contracts;
    private readonly NdjsonImportLimits _inputLimits;
    private readonly TelemetryEngineOptions _options;
    private readonly S3Sources? _s3Sources;
    private readonly GcsSources? _gcsSources;
    private readonly ConcurrentDictionary<(string Provider, string Name), MutableSourceStatus> _statuses = new();
    private readonly SemaphoreSlim _pollGate = new(1, 1);

    public PrefixSyncCoordinator(
        IServiceProvider services,
        PrefixSyncWatermarkStore watermarks,
        ImportJobStore jobStore,
        ImportJobContracts contracts,
        NdjsonImportLimits inputLimits,
        IOptions<TelemetryEngineOptions> options,
        S3Sources? s3Sources = null,
        GcsSources? gcsSources = null)
    {
        _services = services;
        _watermarks = watermarks;
        _jobStore = jobStore;
        _contracts = contracts;
        _inputLimits = inputLimits;
        _options = options.Value;
        _s3Sources = s3Sources;
        _gcsSources = gcsSources;

        if (s3Sources is not null)
        {
            foreach (S3Source s3 in s3Sources.All.Where(s => s.AutoSyncIntervalSeconds > 0))
            {
                _statuses.TryAdd(("s3", s3.Name), new("s3", s3.Name, s3.ProjectId, s3.AutoSyncIntervalSeconds));
            }
        }
        if (gcsSources is not null)
        {
            foreach (GcsSource gcs in gcsSources.All.Where(s => s.AutoSyncIntervalSeconds > 0))
            {
                _statuses.TryAdd(("gcs", gcs.Name), new("gcs", gcs.Name, gcs.ProjectId, gcs.AutoSyncIntervalSeconds));
            }
        }
    }

    public bool HasActiveSources => !_statuses.IsEmpty;

    public PrefixSyncStatusListResponse ListForProject(string projectId)
    {
        PrefixSyncSourceStatus[] items = _statuses.Values
            .Where(item => string.Equals(item.ProjectId, projectId, StringComparison.Ordinal))
            .OrderBy(item => item.Provider, StringComparer.Ordinal)
            .ThenBy(item => item.SourceName, StringComparer.Ordinal)
            .Select(item => item.Snapshot())
            .ToArray();
        return new PrefixSyncStatusListResponse(items);
    }

    public async Task SyncDueSourcesAsync(DateTime utcNow, CancellationToken cancellationToken)
    {
        if (_statuses.IsEmpty)
        {
            return;
        }
        await _pollGate.WaitAsync(cancellationToken);
        try
        {
            if (_s3Sources is not null)
            {
                foreach (S3Source s3 in _s3Sources.All.Where(s => s.AutoSyncIntervalSeconds > 0))
                {
                    if (_statuses.TryGetValue(("s3", s3.Name), out MutableSourceStatus? status) && utcNow >= status.NextDueUtc)
                    {
                        await SyncS3SourceAsync(s3, status, utcNow, cancellationToken);
                    }
                }
            }
            if (_gcsSources is not null)
            {
                foreach (GcsSource gcs in _gcsSources.All.Where(s => s.AutoSyncIntervalSeconds > 0))
                {
                    if (_statuses.TryGetValue(("gcs", gcs.Name), out MutableSourceStatus? status) && utcNow >= status.NextDueUtc)
                    {
                        await SyncGcsSourceAsync(gcs, status, utcNow, cancellationToken);
                    }
                }
            }
        }
        finally
        {
            _pollGate.Release();
        }
    }

    public async Task SyncSourceOnceAsync(string provider, string sourceName, CancellationToken cancellationToken)
    {
        await _pollGate.WaitAsync(cancellationToken);
        try
        {
            if (provider == "s3" && _s3Sources is not null)
            {
                S3Source? s3 = _s3Sources.All.FirstOrDefault(s => s.Name == sourceName);
                if (s3 is not null)
                {
                    MutableSourceStatus status = _statuses.GetOrAdd(
                        ("s3", s3.Name),
                        _ => new("s3", s3.Name, s3.ProjectId, s3.AutoSyncIntervalSeconds));
                    await SyncS3SourceAsync(s3, status, DateTime.UtcNow, cancellationToken);
                }
            }
            else if (provider == "gcs" && _gcsSources is not null)
            {
                GcsSource? gcs = _gcsSources.All.FirstOrDefault(s => s.Name == sourceName);
                if (gcs is not null)
                {
                    MutableSourceStatus status = _statuses.GetOrAdd(
                        ("gcs", gcs.Name),
                        _ => new("gcs", gcs.Name, gcs.ProjectId, gcs.AutoSyncIntervalSeconds));
                    await SyncGcsSourceAsync(gcs, status, DateTime.UtcNow, cancellationToken);
                }
            }
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private Task SyncS3SourceAsync(
        S3Source source,
        MutableSourceStatus status,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        S3ObjectClient? client = _services.GetService<S3ObjectClient>();
        S3ImportCoordinator? coordinator = _services.GetService<S3ImportCoordinator>();
        if (client is null || coordinator is null)
        {
            return Task.CompletedTask;
        }
        return PollProviderAsync<S3ObjectSnapshot>(
            "s3",
            source.Name,
            source.ProjectId,
            source.Format,
            source.Compression,
            source.AutoSyncIntervalSeconds,
            source.AutoSyncMaxObjectsPerPoll,
            utcNow,
            status,
            token => client.ListObjectsAsync(source, token, null, cancellationToken),
            key => S3Sources.Key(source, key),
            async key =>
            {
                S3ObjectSnapshot snapshot = await coordinator.InspectAsync(
                    source, new S3ObjectRequest(key, null), cancellationToken);
                return (snapshot, snapshot.ETag);
            },
            (snapshot, jobId, chunkId, offset, policy, receivedAt, scopeServices, ct) =>
                DispatchChunkAsync(
                    "s3",
                    source.ProjectId,
                    source.Format,
                    scopeServices,
                    policy,
                    receivedAt,
                    ingest => coordinator.AppendAsync(source, snapshot, jobId, chunkId, offset, ingest, ct),
                    (contract, limit, ingest) => coordinator.AppendCsvAsync(source, snapshot, jobId, chunkId, offset, contract, limit, ingest, ct),
                    (contract, maxBytes, ingest) => coordinator.AppendParquetAsync(source, snapshot, jobId, chunkId, offset, contract, maxBytes, ingest, ct),
                    ct),
            exception => exception is S3ImportException s3Ex ? s3Ex.Error : "sync_poll_error",
            cancellationToken);
    }

    private Task SyncGcsSourceAsync(
        GcsSource source,
        MutableSourceStatus status,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        GcsObjectClient? client = _services.GetService<GcsObjectClient>();
        GcsImportCoordinator? coordinator = _services.GetService<GcsImportCoordinator>();
        if (client is null || coordinator is null)
        {
            return Task.CompletedTask;
        }
        return PollProviderAsync<GcsObjectSnapshot>(
            "gcs",
            source.Name,
            source.ProjectId,
            source.Format,
            source.Compression,
            source.AutoSyncIntervalSeconds,
            source.AutoSyncMaxObjectsPerPoll,
            utcNow,
            status,
            token => client.ListObjectsAsync(source, token, null, cancellationToken),
            key => GcsSources.Key(source, key),
            async key =>
            {
                GcsObjectSnapshot snapshot = await coordinator.InspectAsync(
                    source, new GcsObjectRequest(key, null), cancellationToken);
                return (snapshot, snapshot.ETag);
            },
            (snapshot, jobId, chunkId, offset, policy, receivedAt, scopeServices, ct) =>
                DispatchChunkAsync(
                    "gcs",
                    source.ProjectId,
                    source.Format,
                    scopeServices,
                    policy,
                    receivedAt,
                    ingest => coordinator.AppendAsync(source, snapshot, jobId, chunkId, offset, ingest, ct),
                    (contract, limit, ingest) => coordinator.AppendCsvAsync(source, snapshot, jobId, chunkId, offset, contract, limit, ingest, ct),
                    (contract, maxBytes, ingest) => coordinator.AppendParquetAsync(source, snapshot, jobId, chunkId, offset, contract, maxBytes, ingest, ct),
                    ct),
            exception => exception is GcsImportException gcsEx ? gcsEx.Error : "sync_poll_error",
            cancellationToken);
    }

    private async Task PollProviderAsync<TSnapshot>(
        string provider,
        string sourceName,
        string projectId,
        string format,
        string compression,
        int intervalSeconds,
        int maxObjectsPerPoll,
        DateTime utcNow,
        MutableSourceStatus status,
        Func<string?, Task<ListedObjectsPage>> listPageAsync,
        Func<string, bool> isKeyAllowed,
        Func<string, Task<(TSnapshot Snapshot, string ETag)>> inspectObjectAsync,
        ProviderAppendHandler<TSnapshot> appendChunkAsync,
        Func<Exception, string> mapError,
        CancellationToken cancellationToken)
    {
        status.NextDueUtc = utcNow.AddSeconds(Math.Max(5, intervalSeconds));
        status.LastPollAtUtc = utcNow;
        try
        {
            string? token = null;
            int visited = 0;
            do
            {
                ListedObjectsPage page = await listPageAsync(token);
                foreach (ListedObjectItem item in page.Items)
                {
                    if (visited >= maxObjectsPerPoll)
                    {
                        break;
                    }
                    if (!isKeyAllowed(item.Key) || (item.Bytes == 0 && item.Key.EndsWith('/')))
                    {
                        continue;
                    }
                    string hintTag = PrefixSyncIdentity.NormalizeETag(item.ETag);
                    if (hintTag.Length != 0 && _watermarks.IsCompleted(provider, sourceName, projectId, item.Key, hintTag))
                    {
                        continue;
                    }
                    visited++;
                    (TSnapshot snapshot, string etag) = await inspectObjectAsync(item.Key);
                    if (_watermarks.IsCompleted(provider, sourceName, projectId, item.Key, etag))
                    {
                        continue;
                    }
                    await ImportObjectLoopAsync(
                        provider,
                        sourceName,
                        projectId,
                        compression,
                        item.Key,
                        etag,
                        (jobId, chunkId, offset, policy, receivedAt, scopeServices, ct) =>
                            appendChunkAsync(snapshot, jobId, chunkId, offset, policy, receivedAt, scopeServices, ct),
                        status,
                        cancellationToken);
                }
                token = page.IsTruncated && visited < maxObjectsPerPoll ? page.NextContinuationToken : null;
            }
            while (!string.IsNullOrEmpty(token));
            status.LastError = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            status.LastError = mapError(exception);
        }
    }

    private async Task ImportObjectLoopAsync(
        string provider,
        string sourceName,
        string projectId,
        string compression,
        string key,
        string etag,
        Func<Guid, Guid, long, IngestionKeyPolicy, DateTime, IServiceProvider, CancellationToken, Task<ImportJobResult>> appendChunk,
        MutableSourceStatus status,
        CancellationToken cancellationToken)
    {
        Guid jobId = PrefixSyncIdentity.DeterministicGuid(
            "prefix-sync-job",
            string.Join('\n', provider, sourceName, projectId, key, etag));

        ImportJobState? existing = _jobStore.Find(jobId);
        if (existing is not null && existing.ProjectId == projectId && existing.Status == "complete")
        {
            _watermarks.MarkCompleted(provider, sourceName, projectId, key, etag, DateTime.UtcNow);
            status.LastKey = key;
            return;
        }

        long offset = existing is not null && existing.ProjectId == projectId && existing.Status == "ready"
            ? existing.NextByteOffset
            : 0;

        IngestionKeyPolicy policy = new(IngestionKeyScope.Server, projectId, EventTypePattern.None);

        while (true)
        {
            Guid chunkId = PrefixSyncIdentity.DeterministicGuid(
                "prefix-sync-chunk",
                jobId.ToString("N") + "\n" + offset.ToString(CultureInfo.InvariantCulture));
            await using AsyncServiceScope scope = _services.CreateAsyncScope();
            ImportJobResult result = await appendChunk(
                jobId, chunkId, offset, policy, DateTime.UtcNow, scope.ServiceProvider, cancellationToken);
            if (result.Job is null)
            {
                status.LastError = result.Error ?? "sync_import_rejected";
                return;
            }
            status.ImportedChunks++;
            if (result.Job.State == "complete")
            {
                _watermarks.MarkCompleted(provider, sourceName, projectId, key, etag, DateTime.UtcNow);
                status.ImportedObjects++;
                status.LastKey = key;
                return;
            }
            if (compression != "none" || result.Job.State != "ready" || result.Job.NextByteOffset <= offset)
            {
                status.LastError = result.Job.Receipt?.Error ?? "sync_import_incomplete";
                return;
            }
            offset = result.Job.NextByteOffset;
        }
    }

    private Task<ImportJobResult> DispatchChunkAsync(
        string provider,
        string projectId,
        string format,
        IServiceProvider scopeServices,
        IngestionKeyPolicy policy,
        DateTime receivedAt,
        Func<Func<PipeReader, Task<NdjsonImportResponse>>, Task<ImportJobResult>> appendNdjson,
        Func<string, int, Func<PipeReader, string?, Task<(NdjsonImportResponse, string?)>>, Task<ImportJobResult>> appendCsv,
        Func<string, int, Func<IReadOnlyList<ParquetSchemaColumn>, IReadOnlyList<ParquetCell[]>, long, Task<NdjsonImportResponse>>, Task<ImportJobResult>> appendParquet,
        CancellationToken cancellationToken)
    {
        if (format == "csv")
        {
            CsvImporter importer = scopeServices.GetRequiredService<CsvImporter>();
            CsvProjectMapping mapping = scopeServices.GetRequiredService<CsvSourceMappings>().Find(projectId)!;
            string contract = _contracts.FindCsv(projectId)!;
            return appendCsv(
                contract,
                _inputLimits.LineBytes,
                (reader, header) => importer.IngestChunkAsync(reader, mapping, policy, header, receivedAt, cancellationToken));
        }
        if (format == "parquet")
        {
            ParquetImporter importer = scopeServices.GetRequiredService<ParquetImporter>();
            ParquetProjectMapping mapping = scopeServices.GetRequiredService<ParquetSourceMappings>().Find(projectId)!;
            string contract = _contracts.FindParquet(projectId)!;
            return appendParquet(
                contract,
                _options.MaxParquetImportBytes,
                async (schema, rows, spanBytes) =>
                {
                    ParquetImportResponse receipt = await importer.IngestRowsAsync(
                        schema, rows, spanBytes, mapping, policy, "parquet", provider, receivedAt, cancellationToken);
                    return new NdjsonImportResponse(receipt.AcceptedRecords, receipt.NextByteOffset, receipt.Error);
                });
        }
        return appendNdjson(
            reader => scopeServices.GetRequiredService<NdjsonImporter>().IngestAsync(reader, policy, receivedAt, cancellationToken));
    }

    public void Dispose() => _pollGate.Dispose();
}
