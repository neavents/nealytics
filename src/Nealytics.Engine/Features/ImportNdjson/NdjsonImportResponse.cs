namespace Nealytics.Engine.Features.ImportNdjson;

using Microsoft.AspNetCore.Http;
using System.Text.Json.Serialization;

public sealed record NdjsonImportResponse(
    int AcceptedRecords, long NextByteOffset,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int QuarantinedRecords = 0)
{
    public int NextLine => AcceptedRecords + 1;
    public bool Complete => Error is null;

    internal int StatusCode => Error is null ? StatusCodes.Status202Accepted
        : Error is "line_too_large" or "record_too_large" or "body_too_large" or "quarantine_payload_too_large"
            ? StatusCodes.Status413PayloadTooLarge
        : Error is "decompression_limit_exceeded" or "invalid_compressed_stream"
            ? StatusCodes.Status422UnprocessableEntity
        : Error == "quarantine_full" ? StatusCodes.Status429TooManyRequests
        : Error == "quarantine_unavailable" ? StatusCodes.Status503ServiceUnavailable
        : StatusCodes.Status400BadRequest;
}
