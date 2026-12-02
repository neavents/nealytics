namespace Nealytics.Engine.Features.ImportJobs;

using System;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Infrastructure.Networking;
using Nealytics.Engine.Infrastructure.Storage.Wal;

internal sealed class ImportJobCoordinator : IDisposable
{
    private delegate bool NonFinalBoundaryPredicate(ReadOnlySpan<byte> bytes, bool isFirstChunk);

    private readonly ImportJobStore _store;
    private readonly ImportJobContracts _contracts;
    private readonly ImportJobLimits _limits;
    private readonly ArrayPool<byte> _pool;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ImportJobCoordinator(ImportJobStore store, ImportJobContracts contracts, ImportJobLimits limits,
        ArrayPool<byte>? pool = null)
    {
        _store = store;
        _contracts = contracts;
        _limits = limits;
        _pool = pool ?? ArrayPool<byte>.Shared;
    }

    public ImportJobResult Get(Guid id, string project)
    {
        ImportJobState? state = _store.Find(id);
        return state is null || state.ProjectId != project ? ImportJobResult.Reject(404, "job_not_found")
            : new(200, state.Response(), null);
    }

    public ImportJobResult Delete(Guid id, string project)
    {
        if (!_gate.Wait(0))
        {
            return ImportJobResult.Reject(429, "job_busy");
        }
        try
        {
            ImportJobState? state = _store.Find(id);
            if (state is null || state.ProjectId != project)
            {
                return ImportJobResult.Reject(404, "job_not_found");
            }
            if (state.Status is not ("complete" or "rejected"))
            {
                return ImportJobResult.Reject(409, "job_not_terminal");
            }
            _store.Delete(id);
            return new(204, null, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ImportJobResult Reconcile(Guid id, string project, ImportJobReconcileRequest? request)
    {
        if (!IsValidReconcileRequest(request))
        {
            return ImportJobResult.Reject(400, "invalid_job_reconcile_request");
        }
        if (!_gate.Wait(0))
        {
            return ImportJobResult.Reject(429, "job_busy");
        }
        try
        {
            ImportJobState? state = _store.Find(id);
            if (state is null || state.ProjectId != project)
            {
                return ImportJobResult.Reject(404, "job_not_found");
            }
            if (state.Status != "needs_reconciliation")
            {
                return ImportJobResult.Reject(409, "job_not_reconcilable");
            }
            ImportJobState? updated = ReconcileState(state, request!);
            if (updated is null)
            {
                return ImportJobResult.Reject(400, "invalid_job_reconcile_request");
            }
            _store.Save(updated);
            return new(200, updated.Response(), null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ImportJobResult> AppendAsync(ImportJobRequest request, string project,
        PipeReader source, Func<PipeReader, Task<NdjsonImportResponse>> ingest, CancellationToken cancellationToken) =>
        AppendCoreAsync(request, project, "ndjson", _contracts.Find(project), source,
            static (bytes, _) => bytes[^1] == (byte)'\n',
            async (reader, _) => (await ingest(reader), null), cancellationToken);

    public Task<ImportJobResult> AppendCsvAsync(ImportJobRequest request, string project, string contract,
        int recordLimit, PipeReader source,
        Func<PipeReader, string?, Task<(NdjsonImportResponse Receipt, string? CsvHeader)>> ingest,
        CancellationToken cancellationToken) =>
        AppendCoreAsync(request, project, "csv", contract, source,
            (bytes, isFirstChunk) => CsvChunkBoundary.HasValidNonFinalBoundary(bytes, isFirstChunk, recordLimit),
            (reader, previous) => ingest(reader, previous?.CsvHeader), cancellationToken);

    public Task<ImportJobResult> AppendCompressedNdjsonAsync(
        ImportJobRequest request,
        string project,
        ReadOnlyMemory<byte> compressedBytes,
        string compression,
        Func<PipeReader, Task<NdjsonImportResponse>> ingest,
        CancellationToken cancellationToken) =>
        AppendCompressedCoreAsync(
            request,
            project,
            "ndjson",
            _contracts.Find(project),
            compressedBytes,
            compression,
            async (reader, _) => (await ingest(reader), null),
            cancellationToken);

    public Task<ImportJobResult> AppendCompressedCsvAsync(
        ImportJobRequest request,
        string project,
        string contract,
        ReadOnlyMemory<byte> compressedBytes,
        string compression,
        Func<PipeReader, string?, Task<(NdjsonImportResponse Receipt, string? CsvHeader)>> ingest,
        CancellationToken cancellationToken) =>
        AppendCompressedCoreAsync(
            request,
            project,
            "csv",
            contract,
            compressedBytes,
            compression,
            ingest,
            cancellationToken);

    private async Task<ImportJobResult> AppendCompressedCoreAsync(
        ImportJobRequest request,
        string project,
        string format,
        string contract,
        ReadOnlyMemory<byte> compressedBytes,
        string compression,
        Func<PipeReader, string?, Task<(NdjsonImportResponse Receipt, string? CsvHeader)>> ingest,
        CancellationToken cancellationToken)
    {
        if (!_gate.Wait(0))
        {
            return ImportJobResult.Reject(429, "job_busy");
        }
        try
        {
            if (request.Offset != 0 || compressedBytes.IsEmpty || compressedBytes.Length != request.SourceBytes)
            {
                return ImportJobResult.Reject(400, "invalid_chunk_boundary");
            }
            string effectiveContract = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(contract + ":compression=" + compression)));
            string hash = Convert.ToHexString(SHA256.HashData(compressedBytes.Span));
            ImportJobState? previous = _store.Find(request.JobId);
            ImportJobResult? conflict = Check(
                previous, request, project, format, effectiveContract, compressedBytes.Length, hash);
            if (conflict is not null)
            {
                return conflict;
            }
            cancellationToken.ThrowIfCancellationRequested();
            ImportJobState pending = new(1, request.JobId, project, request.SourceId, request.SourceBytes,
                effectiveContract, "processing", 0, previous?.AcceptedRecords ?? 0,
                request.ChunkId, 0, compressedBytes.Length, hash, null)
            {
                Format = format,
                Compression = compression,
                CsvHeader = previous?.CsvHeader
            };
            _store.Save(pending);
            try
            {
                NdjsonImportResponse receipt;
                string? csvHeader = null;
                try
                {
                    (receipt, csvHeader) = await CompressedStreamPump.RunAsync(
                        compressedBytes,
                        compression,
                        _limits.MaxDecompressedBytes,
                        _limits.MaxDecompressionRatio,
                        reader => ingest(reader, previous?.CsvHeader),
                        cancellationToken);
                }
                catch (DecompressionLimitException)
                {
                    receipt = new NdjsonImportResponse(0, 0, "decompression_limit_exceeded");
                }
                catch (InvalidDataException)
                {
                    receipt = new NdjsonImportResponse(0, 0, "invalid_compressed_stream");
                }

                bool completed = receipt.Error is null;
                NdjsonImportResponse storedReceipt = completed
                    ? receipt with { NextByteOffset = request.SourceBytes }
                    : receipt with { NextByteOffset = 0 };
                ImportJobState finished = pending with
                {
                    NextByteOffset = completed ? request.SourceBytes : 0,
                    AcceptedRecords = pending.AcceptedRecords + receipt.AcceptedRecords,
                    Status = completed ? "complete" : "rejected",
                    Receipt = storedReceipt,
                    CsvHeader = csvHeader ?? pending.CsvHeader
                };
                _store.Save(finished);
                return new(storedReceipt.StatusCode, finished.Response(), null);
            }
            catch
            {
                _store.MarkUncertain(request.JobId);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ImportJobResult> AppendParquetAsync(
        ImportJobRequest request,
        string project,
        string contract,
        int spanBytes,
        string chunkHash,
        Func<Task<NdjsonImportResponse>> ingest,
        CancellationToken cancellationToken)
    {
        if (!_gate.Wait(0))
        {
            return ImportJobResult.Reject(429, "job_busy");
        }
        try
        {
            if (spanBytes < 0 || spanBytes > request.SourceBytes - request.Offset || !ImportJobRequest.IsDigest(chunkHash))
            {
                return ImportJobResult.Reject(400, "invalid_chunk_boundary");
            }
            ImportJobState? previous = _store.Find(request.JobId);
            ImportJobResult? conflict = Check(previous, request, project, "parquet", contract, spanBytes, chunkHash);
            if (conflict is not null)
            {
                return conflict;
            }
            cancellationToken.ThrowIfCancellationRequested();
            ImportJobState pending = new(1, request.JobId, project, request.SourceId, request.SourceBytes,
                contract, "processing", request.Offset, previous?.AcceptedRecords ?? 0,
                request.ChunkId, request.Offset, spanBytes, chunkHash, null)
            {
                Format = "parquet",
                CsvHeader = null,
            };
            _store.Save(pending);
            try
            {
                NdjsonImportResponse receipt = await ingest();
                ImportJobState finished = pending with
                {
                    NextByteOffset = request.Offset + receipt.NextByteOffset,
                    AcceptedRecords = pending.AcceptedRecords + receipt.AcceptedRecords,
                    Status = receipt.Error is not null ? "rejected"
                        : request.Offset + receipt.NextByteOffset == request.SourceBytes ? "complete" : "ready",
                    Receipt = receipt,
                };
                _store.Save(finished);
                return new(receipt.StatusCode, finished.Response(), null);
            }
            catch
            {
                _store.MarkUncertain(request.JobId);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ImportJobResult> AppendCoreAsync(ImportJobRequest request, string project, string format,
        string contract, PipeReader source, NonFinalBoundaryPredicate hasValidNonFinalBoundary,
        Func<PipeReader, ImportJobState?, Task<(NdjsonImportResponse Receipt, string? CsvHeader)>> ingest,
        CancellationToken cancellationToken)
    {
        if (!_gate.Wait(0))
        {
            await source.CompleteAsync();
            return ImportJobResult.Reject(429, "job_busy");
        }
        try
        {
            using WalRecordBuffer buffer = new(_limits.ChunkBytes, _pool);
            if (!await ReadAsync(source, buffer, cancellationToken))
            {
                return ImportJobResult.Reject(413, "chunk_too_large");
            }
            ReadOnlyMemory<byte> bytes = buffer.WrittenMemory;
            if (bytes.Length > request.SourceBytes - request.Offset
                || (bytes.IsEmpty && request.SourceBytes != 0)
                || (request.Offset + bytes.Length < request.SourceBytes
                    && !hasValidNonFinalBoundary(bytes.Span, request.Offset == 0)))
            {
                return ImportJobResult.Reject(400, "invalid_chunk_boundary");
            }
            string hash = Convert.ToHexString(SHA256.HashData(bytes.Span));
            ImportJobState? previous = _store.Find(request.JobId);
            ImportJobResult? conflict = Check(previous, request, project, format, contract, bytes.Length, hash);
            if (conflict is not null)
            {
                return conflict;
            }
            cancellationToken.ThrowIfCancellationRequested();
            ImportJobState pending = new(1, request.JobId, project, request.SourceId, request.SourceBytes,
                contract, "processing", request.Offset, previous?.AcceptedRecords ?? 0,
                request.ChunkId, request.Offset, bytes.Length, hash, null)
            {
                Format = format,
                CsvHeader = previous?.CsvHeader
            };
            _store.Save(pending);
            try
            {
                PipeReader reader = PipeReader.Create(new ReadOnlySequence<byte>(bytes));
                NdjsonImportResponse receipt;
                string? csvHeader;
                try
                {
                    (receipt, csvHeader) = await ingest(reader, previous);
                }
                finally
                {
                    await reader.CompleteAsync();
                }
                ImportJobState finished = pending with
                {
                    NextByteOffset = request.Offset + receipt.NextByteOffset,
                    AcceptedRecords = pending.AcceptedRecords + receipt.AcceptedRecords,
                    Status = receipt.Error is not null ? "rejected"
                        : request.Offset + receipt.NextByteOffset == request.SourceBytes ? "complete" : "ready",
                    Receipt = receipt,
                    CsvHeader = csvHeader ?? pending.CsvHeader
                };
                _store.Save(finished);
                return new(receipt.StatusCode, finished.Response(), null);
            }
            catch
            {
                _store.MarkUncertain(request.JobId);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private ImportJobResult? Check(ImportJobState? state, ImportJobRequest request, string project,
        string format, string contract, int bytes, string hash)
    {
        if (state is null)
        {
            return request.Offset != 0 ? ImportJobResult.Reject(409, "offset_conflict")
                : _store.Count == _limits.Jobs ? ImportJobResult.Reject(409, "job_capacity") : null;
        }
        if (state.ProjectId != project)
        {
            return ImportJobResult.Reject(404, "job_not_found");
        }
        if (state.Format != format)
        {
            return ImportJobResult.Reject(409, "format_conflict");
        }
        if (state.SourceId != request.SourceId || state.SourceBytes != request.SourceBytes)
        {
            return ImportJobResult.Reject(409, "source_conflict");
        }
        if (state.Status is "needs_reconciliation" or "processing")
        {
            return ImportJobResult.Reject(409, "needs_reconciliation");
        }
        if (state.ChunkId == request.ChunkId)
        {
            return state.Receipt is null
                || state.ChunkOffset != request.Offset
                || state.ChunkBytes != bytes
                || state.ChunkHash != hash
                ? ImportJobResult.Reject(409, "chunk_conflict") : new(state.Receipt.StatusCode, state.Response(), null);
        }
        if (state.Status != "ready")
        {
            return ImportJobResult.Reject(409, "job_terminal");
        }
        if (state.Contract != contract)
        {
            return ImportJobResult.Reject(409, "contract_changed");
        }
        return state.NextByteOffset != request.Offset ? ImportJobResult.Reject(409, "offset_conflict") : null;
    }

    private async Task<bool> ReadAsync(PipeReader source, WalRecordBuffer buffer, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadResult read = await source.ReadAsync(cancellationToken);
                if (read.IsCanceled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                if (read.Buffer.Length > _limits.ChunkBytes - buffer.WrittenMemory.Length)
                {
                    return false;
                }
                foreach (ReadOnlyMemory<byte> segment in read.Buffer)
                {
                    buffer.Write(segment.Span);
                }
                source.AdvanceTo(read.Buffer.End);
                if (read.IsCompleted)
                {
                    return true;
                }
            }
        }
        finally
        {
            await source.CompleteAsync();
        }
    }

    public void Dispose() => _gate.Dispose();

    private static bool IsValidReconcileRequest(ImportJobReconcileRequest? request) =>
        request is not null
        && ((request.Action is "discard" or "abort" && request.AcceptedRecords is null)
            || (request.Action == "confirm" && request.AcceptedRecords is null or (>= 0 and <= 10_000)));

    private static ImportJobState? ReconcileState(ImportJobState state, ImportJobReconcileRequest request)
    {
        if (request.Action == "discard")
        {
            return state with { Status = "ready", NextByteOffset = state.ChunkOffset, Receipt = null };
        }
        if (request.Action == "abort")
        {
            return state with
            {
                Status = "rejected",
                NextByteOffset = state.ChunkOffset,
                Receipt = new(0, 0, "reconciliation_aborted")
            };
        }
        int accepted = request.AcceptedRecords ?? 0;
        if (state.Format != "parquet" && accepted > state.ChunkBytes)
        {
            return null;
        }
        long nextOffset = state.ChunkOffset + state.ChunkBytes;
        return state with
        {
            Status = nextOffset == state.SourceBytes ? "complete" : "ready",
            NextByteOffset = nextOffset,
            AcceptedRecords = state.AcceptedRecords + accepted,
            Receipt = new(accepted, state.ChunkBytes, null)
        };
    }
}
