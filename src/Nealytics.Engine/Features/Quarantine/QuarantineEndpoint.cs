namespace Nealytics.Engine.Features.Quarantine;

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

public static class QuarantineEndpoint
{
    public static void MapQuarantine(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/telemetry/quarantine", List)
            .WithName("ListQuarantine")
            .Produces<QuarantinePageResponse>();
        endpoints.MapGet("/api/v1/telemetry/quarantine/{quarantineId:guid}", Get)
            .WithName("GetQuarantine")
            .Produces<QuarantineDetailResponse>();
        endpoints.MapPost("/api/v1/telemetry/quarantine/{quarantineId:guid}/replay", ReplayAsync)
            .WithName("ReplayQuarantine")
            .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Write))
            .Produces<QuarantineReplayResponse>(StatusCodes.Status202Accepted)
            .RequireRateLimiting("ndjson-import");
        endpoints.MapDelete("/api/v1/telemetry/quarantine/{quarantineId:guid}", Delete)
            .WithName("DeleteQuarantine")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static IResult List(HttpContext context, ApiKeyValidator keys, QuarantineStore store)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        int limit = 50;
        string rawLimit = context.Request.Query["limit"].ToString();
        if (!string.IsNullOrEmpty(rawLimit)
            && (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit is < 1 or > 100))
        {
            return Error(400, "invalid_quarantine_list_request");
        }
        Guid after = Guid.Empty;
        string rawAfter = context.Request.Query["after"].ToString();
        if (!string.IsNullOrEmpty(rawAfter) && !Guid.TryParseExact(rawAfter, "D", out after))
        {
            return Error(400, "invalid_quarantine_list_request");
        }
        string? sourceKind = context.Request.Query["sourceKind"].ToString();
        if (string.IsNullOrEmpty(sourceKind))
        {
            sourceKind = null;
        }
        else if (sourceKind is not ("kafka" or "ndjson" or "csv" or "parquet" or "postgres_cdc"))
        {
            return Error(400, "invalid_quarantine_list_request");
        }
        try
        {
            QuarantinePageResponse page = store.List(policy!.PinnedProject!, limit, after, sourceKind);
            return Results.Json(page, TelemetryAotContext.Default.QuarantinePageResponse);
        }
        catch (IOException)
        {
            return Error(503, "quarantine_storage_unavailable");
        }
    }

    private static IResult Get(Guid quarantineId, HttpContext context, ApiKeyValidator keys, QuarantineStore store)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        try
        {
            QuarantineEntry? entry = store.Find(quarantineId, policy!.PinnedProject!);
            return entry is null
                ? Error(404, "quarantine_not_found")
                : Results.Json(entry.ToDetail(), TelemetryAotContext.Default.QuarantineDetailResponse);
        }
        catch (IOException)
        {
            return Error(503, "quarantine_storage_unavailable");
        }
    }

    private static async Task<IResult> ReplayAsync(
        Guid quarantineId, HttpContext context, ApiKeyValidator keys,
        QuarantineReplayer replayer, CancellationToken cancellationToken)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        try
        {
            QuarantineReplayer.ReplayResult result = await replayer.ReplayAsync(quarantineId, policy!, cancellationToken);
            if (result.Error is not null)
            {
                return Error(result.StatusCode, result.Error);
            }
            return Results.Json(
                new QuarantineReplayResponse(result.QuarantineId, result.EventId),
                TelemetryAotContext.Default.QuarantineReplayResponse,
                statusCode: StatusCodes.Status202Accepted);
        }
        catch (IOException)
        {
            return Error(503, "quarantine_storage_unavailable");
        }
    }

    private static IResult Delete(Guid quarantineId, HttpContext context, ApiKeyValidator keys, QuarantineStore store)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        try
        {
            return store.TryDelete(quarantineId, policy!.PinnedProject!) switch
            {
                QuarantineDeleteOutcome.Deleted => Results.NoContent(),
                QuarantineDeleteOutcome.Busy => Error(409, "quarantine_busy"),
                _ => Error(404, "quarantine_not_found"),
            };
        }
        catch (IOException)
        {
            return Error(503, "quarantine_storage_unavailable");
        }
    }

    private static IResult? Authenticate(HttpContext context, ApiKeyValidator keys, out IngestionKeyPolicy? policy) =>
        ObjectImportControl.Authenticate(context, keys, out policy);

    private static IResult Error(int statusCode, string error) =>
        Results.Json(new QuarantineErrorResponse(error), TelemetryAotContext.Default.QuarantineErrorResponse, statusCode: statusCode);
}
