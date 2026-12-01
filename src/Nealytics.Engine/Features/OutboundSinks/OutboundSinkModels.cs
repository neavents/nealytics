namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nealytics.Engine.Infrastructure.Serialization;

public sealed record OutboundExportCreateRequest(
    Guid ExportId,
    string TenantId,
    DateTime From,
    DateTime To,
    string? SavedReport,
    string? EventType);

public sealed record OutboundExportReconcileRequest(string Action);

public sealed record OutboundExportState(
    int Version,
    Guid Id,
    string ProjectId,
    string TenantId,
    string SinkName,
    string Provider,
    string Format,
    string Compression,
    string ContractHash,
    string RequestHash,
    string Status,
    int RowCount,
    int PartBytes,
    string PartSha256,
    string? Error,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc)
{
    public OutboundExportResponse Response() => new(
        Id,
        ProjectId,
        TenantId,
        SinkName,
        Provider,
        Format,
        Compression,
        Status,
        RowCount,
        PartBytes,
        PartSha256,
        Error,
        CreatedAtUtc,
        CompletedAtUtc);

    public bool MatchesRequest(string contractHash, string requestHash) =>
        string.Equals(ContractHash, contractHash, StringComparison.Ordinal)
        && string.Equals(RequestHash, requestHash, StringComparison.Ordinal);

    public void Validate()
    {
        if (Version != 1
            || Id == Guid.Empty
            || string.IsNullOrWhiteSpace(ProjectId) || ProjectId.Length > 256
            || string.IsNullOrWhiteSpace(TenantId) || TenantId.Length > 256
            || string.IsNullOrWhiteSpace(SinkName) || SinkName.Length > 64
            || Provider is not ("s3" or "gcs" or "azure_blob" or "kafka" or "webhook" or "filesystem")
            || Format is not ("ndjson" or "csv" or "parquet")
            || Compression is not ("none" or "gzip" or "zstd")
            || (Format == "parquet" && Compression != "none")
            || !IsLowerHex64(ContractHash)
            || !IsLowerHex64(RequestHash)
            || Status is not ("pending" or "writing" or "committing" or "complete" or "needs_reconciliation" or "rejected")
            || RowCount < 0
            || PartBytes < 0)
        {
            throw new InvalidDataException("Outbound export state metadata is invalid.");
        }
        if (PartSha256.Length != 0 && !IsLowerHex64(PartSha256))
        {
            throw new InvalidDataException("Outbound export checksum metadata is invalid.");
        }
        if (Error is not null && Error.Length is < 1 or > 256)
        {
            throw new InvalidDataException("Outbound export error metadata is invalid.");
        }
    }

    internal static bool IsLowerHex64(string? value)
    {
        if (value is not { Length: 64 })
        {
            return false;
        }
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }
        return true;
    }

    internal static string ComputeRequestHash(OutboundExportCreateRequest request)
    {
        byte[] buffer = JsonSerializer.SerializeToUtf8Bytes(
            request,
            TelemetryAotContext.Default.OutboundExportCreateRequest);
        return Convert.ToHexStringLower(SHA256.HashData(buffer));
    }
}

public sealed record OutboundExportResponse(
    Guid ExportId,
    string ProjectId,
    string TenantId,
    string SinkName,
    string Provider,
    string Format,
    string Compression,
    string State,
    int RowCount,
    int PartBytes,
    string PartSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
    DateTime CreatedAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? CompletedAtUtc);

public sealed record OutboundExportPageResponse(
    OutboundExportResponse[] Exports,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? NextAfter);

public sealed record OutboundExportErrorResponse(string Error);

public sealed record OutboundSuccessManifest(
    Guid ExportId,
    string ProjectId,
    string TenantId,
    string SinkName,
    string Provider,
    string Format,
    string Compression,
    int RowCount,
    int PartBytes,
    string PartSha256,
    string PartObjectName,
    DateTime CompletedAtUtc);

internal sealed class OutboundExportException(int statusCode, string error) : Exception(error)
{
    public int StatusCode { get; } = statusCode;
    public string Error { get; } = error;
}
