namespace Nealytics.Engine.Features.ImportParquet;

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

public sealed record ParquetImportResponse(
    int AcceptedRecords,
    long NextByteOffset,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int QuarantinedRecords = 0)
{
    public int NextRecord => AcceptedRecords + 1;
    public bool Complete => Error is null;

    internal int StatusCode => Error is null ? StatusCodes.Status202Accepted
        : Error is "record_too_large" or "body_too_large" or "quarantine_payload_too_large"
            ? StatusCodes.Status413PayloadTooLarge
        : Error == "quarantine_full" ? StatusCodes.Status429TooManyRequests
        : Error == "quarantine_unavailable" ? StatusCodes.Status503ServiceUnavailable
        : StatusCodes.Status400BadRequest;
}
