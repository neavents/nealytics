namespace Nealytics.Engine.Features.GcsImport;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ImportParquet;
using Nealytics.Engine.Infrastructure.Networking;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

internal sealed class GcsImportCoordinator(
    GcsObjectClient client, ImportJobCoordinator jobs, ImportJobStore store, ImportJobLimits limits) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<GcsObjectSnapshot> InspectAsync(GcsSource source, GcsObjectRequest request, CancellationToken cancellationToken)
    {
        Enter();
        try
        {
            return await client.InspectAsync(source, request, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ImportJobResult> AppendAsync(GcsSource source, GcsObjectSnapshot snapshot, Guid jobId,
        Guid chunkId, long offset, Func<PipeReader, Task<NdjsonImportResponse>> ingest, CancellationToken cancellationToken) =>
        AppendCoreAsync(source, snapshot, jobId, chunkId, offset,
            (request, reader) => jobs.AppendAsync(request, source.ProjectId, reader, ingest, cancellationToken),
            (request, compressed) => jobs.AppendCompressedNdjsonAsync(
                request, source.ProjectId, compressed, source.Compression, ingest, cancellationToken),
            cancellationToken);

    public Task<ImportJobResult> AppendCsvAsync(GcsSource source, GcsObjectSnapshot snapshot, Guid jobId,
        Guid chunkId, long offset, string contract, int recordLimit,
        Func<PipeReader, string?, Task<(NdjsonImportResponse Receipt, string? CsvHeader)>> ingest,
        CancellationToken cancellationToken) =>
        AppendCoreAsync(source, snapshot, jobId, chunkId, offset,
            (request, reader) => jobs.AppendCsvAsync(
                request, source.ProjectId, contract, recordLimit, reader, ingest, cancellationToken),
            (request, compressed) => jobs.AppendCompressedCsvAsync(
                request, source.ProjectId, contract, compressed, source.Compression, ingest, cancellationToken),
            cancellationToken);

    public async Task<ImportJobResult> AppendParquetAsync(
        GcsSource source,
        GcsObjectSnapshot snapshot,
        Guid jobId,
        Guid chunkId,
        long offset,
        string contract,
        int maxParquetBytes,
        Func<IReadOnlyList<ParquetSchemaColumn>, IReadOnlyList<ParquetCell[]>, long, Task<NdjsonImportResponse>> ingest,
        CancellationToken cancellationToken)
    {
        if (jobId == Guid.Empty || chunkId == Guid.Empty || !snapshot.IsValid(source)
            || offset < 0 || offset >= snapshot.Bytes)
        {
            return ImportJobResult.Reject(400, "invalid_object_request");
        }
        Enter();
        try
        {
            ParquetRowGroupBatch batch;
            try
            {
                batch = await ParquetObjectRangeReader.ReadRowGroupAsync(
                    snapshot.Bytes,
                    offset,
                    maxParquetBytes,
                    (start, count, token) => client.ReadRangeBytesAsync(source, snapshot, start, count, token),
                    cancellationToken);
            }
            catch (System.IO.InvalidDataException)
            {
                return ImportJobResult.Reject(400, "invalid_parquet");
            }
            return await jobs.AppendParquetAsync(
                new(jobId, chunkId, snapshot.SourceId, snapshot.Bytes, offset),
                source.ProjectId,
                contract,
                batch.SpanBytes,
                batch.ChunkHash,
                () => ingest(batch.Metadata.Columns, batch.Rows, batch.SpanBytes),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ImportJobResult> AppendCoreAsync(GcsSource source, GcsObjectSnapshot snapshot, Guid jobId,
        Guid chunkId, long offset, Func<ImportJobRequest, PipeReader, Task<ImportJobResult>> append,
        Func<ImportJobRequest, ReadOnlyMemory<byte>, Task<ImportJobResult>> appendCompressed,
        CancellationToken cancellationToken)
    {
        if (jobId == Guid.Empty || chunkId == Guid.Empty || !snapshot.IsValid(source)
            || offset < 0 || offset > snapshot.Bytes)
        {
            return ImportJobResult.Reject(400, "invalid_object_request");
        }
        if (source.Compression != "none")
        {
            if (offset != 0)
            {
                return ImportJobResult.Reject(400, "invalid_object_request");
            }
            if (snapshot.Bytes == 0)
            {
                return ImportJobResult.Reject(422, "invalid_compressed_stream");
            }
            if (snapshot.Bytes > limits.MaxCompressedBytes)
            {
                return ImportJobResult.Reject(413, "compressed_object_too_large");
            }
        }
        Enter();
        try
        {
            ImportJobState? previous = store.Find(jobId);
            int? exactLength = previous?.ConfirmedChunkBytes(source.ProjectId, chunkId,
                snapshot.SourceId, snapshot.Bytes, offset);
            if (source.Compression != "none")
            {
                if (exactLength > limits.MaxCompressedBytes)
                {
                    return ImportJobResult.Reject(409, "contract_changed");
                }
                byte[] compressed = await client.ReadRangeBytesAsync(
                    source, snapshot, 0, checked((int)snapshot.Bytes), cancellationToken);
                return await appendCompressed(new(jobId, chunkId, snapshot.SourceId, snapshot.Bytes, offset), compressed);
            }
            if (exactLength > limits.ChunkBytes)
            {
                return ImportJobResult.Reject(409, "contract_changed");
            }
            using ObjectSourceChunk chunk = await client.ReadChunkAsync(source, snapshot, offset, exactLength, cancellationToken);
            return await append(
                new(jobId, chunkId, snapshot.SourceId, snapshot.Bytes, offset),
                PipeReader.Create(new ReadOnlySequence<byte>(chunk.Bytes)));
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Enter()
    {
        if (!_gate.Wait(0))
        {
            throw new GcsImportException(429, "gcs_busy");
        }
    }

    public void Dispose() => _gate.Dispose();
}
