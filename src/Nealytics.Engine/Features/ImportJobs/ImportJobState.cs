namespace Nealytics.Engine.Features.ImportJobs;

using System;
using System.IO;
using Nealytics.Engine.Features.ImportNdjson;

public sealed record ImportJobState(
    int Version, Guid Id, string ProjectId, string SourceId, long SourceBytes, string Contract,
    string Status, long NextByteOffset, long AcceptedRecords, Guid ChunkId, long ChunkOffset,
    int ChunkBytes, string ChunkHash, NdjsonImportResponse? Receipt)
{
    public ImportJobResponse Response() => new(Id, SourceId, SourceBytes, Status,
        NextByteOffset, AcceptedRecords, ChunkId, Receipt);

    public int? ConfirmedChunkBytes(string project, Guid chunkId, string sourceId, long sourceBytes, long offset) =>
        ProjectId == project && ChunkId == chunkId && Receipt is not null && SourceId == sourceId
        && SourceBytes == sourceBytes && ChunkOffset == offset ? ChunkBytes : null;

    public void Validate()
    {
        ValidateIdentity();
        ValidateBoundaries();
        ValidateReceipt();
    }

    private void ValidateIdentity()
    {
        if (Version != 1 || Id == Guid.Empty || ChunkId == Guid.Empty)
        {
            throw new InvalidDataException("Import job identity or contract is invalid.");
        }
        if (string.IsNullOrWhiteSpace(ProjectId) || ProjectId.Length > 256)
        {
            throw new InvalidDataException("Import job identity or contract is invalid.");
        }
        if (!ImportJobRequest.IsDigest(SourceId) || !ImportJobRequest.IsDigest(Contract) || !ImportJobRequest.IsDigest(ChunkHash))
        {
            throw new InvalidDataException("Import job identity or contract is invalid.");
        }
    }

    private void ValidateBoundaries()
    {
        if (NextByteOffset < 0 || NextByteOffset > SourceBytes)
        {
            throw new InvalidDataException("Import job counters exceed their source boundaries.");
        }
        if (AcceptedRecords < 0 || AcceptedRecords > NextByteOffset)
        {
            throw new InvalidDataException("Import job counters exceed their source boundaries.");
        }
        if (ChunkOffset < 0 || ChunkOffset > NextByteOffset)
        {
            throw new InvalidDataException("Import job counters exceed their source boundaries.");
        }
        if (ChunkBytes is < 0 or > 1_048_576 || ChunkBytes > SourceBytes - ChunkOffset)
        {
            throw new InvalidDataException("Import job counters exceed their source boundaries.");
        }
    }

    private void ValidateReceipt()
    {
        if (Status == "processing")
        {
            if (Receipt is not null || NextByteOffset != ChunkOffset)
            {
                throw new InvalidDataException("An unconfirmed import chunk cannot contain a receipt.");
            }
            return;
        }
        if (Status == "ready" && Receipt is null)
        {
            if (NextByteOffset != ChunkOffset)
            {
                throw new InvalidDataException("Import job receipt does not match its committed progress.");
            }
            return;
        }
        if (Receipt is null
            || Receipt.AcceptedRecords is < 0 or > 10_000
            || Receipt.NextByteOffset < 0
            || Receipt.NextByteOffset > ChunkBytes
            || Receipt.AcceptedRecords > Receipt.NextByteOffset
            || Receipt.AcceptedRecords > AcceptedRecords
            || NextByteOffset - ChunkOffset != Receipt.NextByteOffset)
        {
            throw new InvalidDataException("Import job receipt does not match its committed progress.");
        }
        if (Receipt.Error is not null && Receipt.Error.Length is < 1 or > 128)
        {
            throw new InvalidDataException("Import job receipt does not match its committed progress.");
        }
        if (Receipt.Complete && Receipt.NextByteOffset != ChunkBytes)
        {
            throw new InvalidDataException("Import job receipt does not match its committed progress.");
        }
        if (Status != ExpectedStatus(Receipt))
        {
            throw new InvalidDataException("Import job receipt does not match its committed progress.");
        }
    }

    private string ExpectedStatus(NdjsonImportResponse receipt)
    {
        if (!receipt.Complete)
        {
            return "rejected";
        }
        return NextByteOffset == SourceBytes ? "complete" : "ready";
    }
}
