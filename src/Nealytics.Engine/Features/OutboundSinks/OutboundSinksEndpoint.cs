namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Globalization;
using System.IO;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

public static class OutboundSinksEndpoint
{
    public static void MapOutboundSinks(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/telemetry/exports/{sink}", TriggerAsync)
            .WithName("TriggerOutboundExport")
            .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Read))
            .Produces<OutboundExportResponse>(StatusCodes.Status202Accepted);
        endpoints.MapGet("/api/v1/telemetry/exports", List)
            .WithName("ListOutboundExports")
            .Produces<OutboundExportPageResponse>();
        endpoints.MapGet("/api/v1/telemetry/exports/{exportId:guid}", Get)
            .WithName("GetOutboundExport")
            .Produces<OutboundExportResponse>();
        endpoints.MapPost("/api/v1/telemetry/exports/{exportId:guid}/reconcile", ReconcileAsync)
            .WithName("ReconcileOutboundExport")
            .Produces<OutboundExportResponse>();
        endpoints.MapDelete("/api/v1/telemetry/exports/{exportId:guid}", Delete)
            .WithName("DeleteOutboundExport")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> TriggerAsync(
        string sink,
        HttpContext context,
        ApiKeyValidator keys,
        OutboundExportCoordinator coordinator,
        IOptions<TelemetryEngineOptions> options)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        if (!IsJsonBody(context.Request.ContentType))
        {
            return Error(415, "unsupported_content_type");
        }
        int limit = Math.Min(options.Value.MaxRequestBodyBytes, 16_384);
        if (IngestValidation.ExceedsBodyLimit(context.Request.ContentLength, limit))
        {
            return Error(413, "control_body_too_large");
        }
        IngestValidation.ApplyBodyLimit(context, limit);
        OutboundExportCreateRequest? body;
        try
        {
            using LengthLimitedStream limited = new(context.Request.Body, limit);
            body = await JsonSerializer.DeserializeAsync(
                limited,
                TelemetryAotContext.Default.OutboundExportCreateRequest,
                context.RequestAborted);
        }
        catch (JsonException)
        {
            return Error(400, "invalid_export_request");
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            return Error(413, "control_body_too_large");
        }
        catch (IOException)
        {
            return Error(400, "control_body_unavailable");
        }
        try
        {
            OutboundCoordinatorResult result = await coordinator.ExecuteAsync(
                sink, policy!.PinnedProject!, body, context.RequestAborted);
            return Respond(result);
        }
        catch (OutboundExportException exception)
        {
            return Error(exception.StatusCode, exception.Error);
        }
        catch (IOException)
        {
            return Error(503, "export_storage_unavailable");
        }
    }

    private static IResult List(HttpContext context, ApiKeyValidator keys, OutboundExportStore store)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        int limit = 50;
        string rawLimit = context.Request.Query["limit"].ToString();
        if (!string.IsNullOrEmpty(rawLimit)
            && (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100))
        {
            return Error(400, "invalid_export_list_request");
        }
        Guid after = Guid.Empty;
        string rawAfter = context.Request.Query["after"].ToString();
        if (!string.IsNullOrEmpty(rawAfter) && !Guid.TryParseExact(rawAfter, "D", out after))
        {
            return Error(400, "invalid_export_list_request");
        }
        try
        {
            return Results.Json(
                store.List(policy!.PinnedProject!, limit, after),
                TelemetryAotContext.Default.OutboundExportPageResponse);
        }
        catch (IOException)
        {
            return Error(503, "export_storage_unavailable");
        }
    }

    private static IResult Get(Guid exportId, HttpContext context, ApiKeyValidator keys, OutboundExportCoordinator coordinator)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        try
        {
            return Respond(coordinator.Get(exportId, policy!.PinnedProject!));
        }
        catch (IOException)
        {
            return Error(503, "export_storage_unavailable");
        }
    }

    private static async Task<IResult> ReconcileAsync(
        Guid exportId,
        HttpContext context,
        ApiKeyValidator keys,
        OutboundExportCoordinator coordinator,
        IOptions<TelemetryEngineOptions> options)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        if (!IsJsonBody(context.Request.ContentType))
        {
            return Error(415, "unsupported_content_type");
        }
        int limit = Math.Min(options.Value.MaxRequestBodyBytes, 4_096);
        if (IngestValidation.ExceedsBodyLimit(context.Request.ContentLength, limit))
        {
            return Error(413, "control_body_too_large");
        }
        IngestValidation.ApplyBodyLimit(context, limit);
        OutboundExportReconcileRequest? body;
        try
        {
            using LengthLimitedStream limited = new(context.Request.Body, limit);
            body = await JsonSerializer.DeserializeAsync(
                limited,
                TelemetryAotContext.Default.OutboundExportReconcileRequest,
                context.RequestAborted);
        }
        catch (JsonException)
        {
            return Error(400, "invalid_export_reconcile_request");
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            return Error(413, "control_body_too_large");
        }
        catch (IOException)
        {
            return Error(400, "control_body_unavailable");
        }
        try
        {
            return Respond(coordinator.Reconcile(exportId, policy!.PinnedProject!, body));
        }
        catch (IOException)
        {
            return Error(503, "export_storage_unavailable");
        }
    }

    private static IResult Delete(Guid exportId, HttpContext context, ApiKeyValidator keys, OutboundExportCoordinator coordinator)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        try
        {
            return Respond(coordinator.Delete(exportId, policy!.PinnedProject!));
        }
        catch (IOException)
        {
            return Error(503, "export_storage_unavailable");
        }
    }

    private static IResult? Authenticate(HttpContext context, ApiKeyValidator keys, out IngestionKeyPolicy? policy)
    {
        string key = IngestValidation.ResolveProjectKey(context.Request);
        if (!keys.TryResolve(key, out policy))
        {
            return Results.Unauthorized();
        }
        if (!policy.IsServer || string.IsNullOrEmpty(policy.PinnedProject))
        {
            return Results.Forbid();
        }
        return ApiKeyValidator.MayWriteProject(policy, policy.PinnedProject) ? null : Results.Forbid();
    }

    private static bool IsJsonBody(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? media)
        && string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
        && (media.CharSet is null || media.CharSet.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase));

    private static IResult Respond(OutboundCoordinatorResult result)
    {
        if (result.Export is null)
        {
            return result.Error is null ? Results.StatusCode(result.StatusCode) : Error(result.StatusCode, result.Error);
        }
        return Results.Json(result.Export, TelemetryAotContext.Default.OutboundExportResponse, statusCode: result.StatusCode);
    }

    private static IResult Error(int statusCode, string error) =>
        Results.Json(new OutboundExportErrorResponse(error), TelemetryAotContext.Default.OutboundExportErrorResponse, statusCode: statusCode);
}
