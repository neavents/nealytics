namespace Nealytics.Engine.Features.Quarantine;

using System;
using System.IO;
using System.Text.Json;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

public sealed record QuarantineLimits(int MaxRecords, int MaxPayloadBytes)
{
    public static QuarantineLimits Create(TelemetryEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.QuarantineMaxRecords is < 1 or > 4_096
            || options.QuarantineMaxPayloadBytes is < 256 or > 65_536)
        {
            throw new InvalidOperationException(
                "QuarantineMaxRecords must be 1-4096 and QuarantineMaxPayloadBytes must be 256-65536.");
        }
        return new(options.QuarantineMaxRecords, options.QuarantineMaxPayloadBytes);
    }
}

public enum QuarantineRecordOutcome
{
    Stored,
    Full,
    PayloadTooLarge,
    Faulted
}

public sealed record QuarantineEntry(
    Guid Id,
    string ProjectId,
    string SourceKind,
    string SourceName,
    long Position,
    string Error,
    string PayloadBase64,
    string? CsvHeader,
    DateTime CreatedAt)
{
    public void Validate(QuarantineLimits limits)
    {
        if (Id == Guid.Empty
            || string.IsNullOrWhiteSpace(ProjectId) || ProjectId.Length > 256
            || SourceKind is not ("kafka" or "ndjson" or "csv" or "parquet" or "postgres_cdc")
            || string.IsNullOrWhiteSpace(SourceName) || SourceName.Length > 512
            || Position < 0
            || string.IsNullOrWhiteSpace(Error) || Error.Length > 256
            || PayloadBase64 is null
            || (PayloadBase64.Length == 0 && SourceKind != "kafka"))
        {
            throw new InvalidDataException("Quarantine record metadata is invalid.");
        }
        byte[] decoded = [];
        try
        {
            decoded = Convert.FromBase64String(PayloadBase64);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("Quarantine record payload encoding is invalid.");
        }
        if (decoded.Length > limits.MaxPayloadBytes)
        {
            throw new InvalidDataException("Quarantine record payload exceeds configured limit.");
        }
        if (CsvHeader is not null)
        {
            if (SourceKind != "csv" || CsvHeader.Length > 4_096)
            {
                throw new InvalidDataException("Quarantine CSV header metadata is invalid.");
            }
            try
            {
                string[]? columns = JsonSerializer.Deserialize(CsvHeader, TelemetryAotContext.Default.StringArray);
                if (columns is null || columns.Length == 0 || columns.Length > 256)
                {
                    throw new InvalidDataException("Quarantine CSV header metadata is invalid.");
                }
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Quarantine CSV header metadata is invalid.");
            }
        }
    }

    internal int RawPayloadBytes() => Convert.FromBase64String(PayloadBase64).Length;

    internal QuarantineItemResponse ToItem() =>
        new(Id, ProjectId, SourceKind, SourceName, Position, Error, RawPayloadBytes(), CreatedAt);

    internal QuarantineDetailResponse ToDetail() =>
        new(Id, ProjectId, SourceKind, SourceName, Position, Error, PayloadBase64, CsvHeader, CreatedAt);
}

public sealed record QuarantineItemResponse(
    Guid QuarantineId,
    string ProjectId,
    string SourceKind,
    string SourceName,
    long Position,
    string Error,
    int PayloadBytes,
    DateTime CreatedAt);

public sealed record QuarantineDetailResponse(
    Guid QuarantineId,
    string ProjectId,
    string SourceKind,
    string SourceName,
    long Position,
    string Error,
    string PayloadBase64,
    string? CsvHeader,
    DateTime CreatedAt);

public sealed record QuarantinePageResponse(
    QuarantineItemResponse[] Items,
    Guid? NextAfter);

public sealed record QuarantineReplayResponse(
    Guid QuarantineId,
    Guid EventId);

public sealed record QuarantineErrorResponse(string Error);
