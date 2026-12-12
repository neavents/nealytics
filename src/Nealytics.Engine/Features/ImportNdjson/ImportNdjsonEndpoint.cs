namespace Nealytics.Engine.Features.ImportNdjson;

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.UpsertReferenceTable;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

public static class ImportNdjsonEndpoint
{
    public static void MapNdjsonImport(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/telemetry/import/ndjson", HandleAsync)
            .WithName("ImportNdjson")
            .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Write))
            .Produces<NdjsonImportResponse>(StatusCodes.Status202Accepted)
            .RequireRateLimiting("ndjson-import");
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context, NdjsonImporter importer, IngestionRequestReader reader,
        ApiKeyValidator keys, ProjectCatalog catalog, IReferenceAttributeWriter referenceWriter,
        AnalyticsResultCache cache, IOptions<TelemetryEngineOptions> options)
    {
        string key = IngestValidation.ResolveProjectKey(context.Request);
        if (!keys.TryResolve(key, out IngestionKeyPolicy? policy))
        {
            return Results.Unauthorized();
        }
        if (!policy.IsServer || string.IsNullOrEmpty(policy.PinnedProject))
        {
            return Results.Forbid();
        }
        if (!AcceptsContentType(context.Request.ContentType))
        {
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }
        int limit = options.Value.MaxRequestBodyBytes;
        string referenceTableName = context.Request.Query["referenceTable"].ToString().Trim();
        if (referenceTableName.Length != 0)
        {
            ReferenceTable? referenceTable = catalog.Resolve(policy.PinnedProject)?.ReferenceTables?.Find(referenceTableName);
            if (referenceTable is null)
            {
                return Results.NotFound();
            }
            if (IngestValidation.ExceedsBodyLimit(context.Request.ContentLength, limit))
            {
                NdjsonImportResponse refOversized = new(0, 0, "body_too_large");
                return Results.Json(refOversized, TelemetryAotContext.Default.NdjsonImportResponse, statusCode: refOversized.StatusCode);
            }
            IngestValidation.ApplyBodyLimit(context, limit);
            ReferenceUpsertParseResult refParsed;
            try
            {
                using LengthLimitedStream limited = new(context.Request.Body, limit);
                refParsed = await ReferenceTableIngestion.ParseNdjsonAsync(
                    limited,
                    referenceTable,
                    policy.PinnedProject,
                    context.Request.Query["tenantId"].ToString(),
                    options.Value.ImportMaxLineBytes,
                    options.Value.MaxReferenceRowBatch,
                    context.RequestAborted);
            }
            catch (BadHttpRequestException exception)
            {
                NdjsonImportResponse fault = new(
                    0,
                    0,
                    exception.StatusCode == StatusCodes.Status413PayloadTooLarge ? "body_too_large" : "invalid_body");
                return Results.Json(fault, TelemetryAotContext.Default.NdjsonImportResponse, statusCode: fault.StatusCode);
            }
            if (!refParsed.Success)
            {
                return Results.BadRequest(refParsed.ErrorMessage);
            }
            await referenceWriter.WriteAsync(refParsed.ProjectId, refParsed.Rows, DateTime.UtcNow, context.RequestAborted);
            cache.InvalidateProject(refParsed.ProjectId);
            return Results.Ok(new ReferenceTableUpsertResponse
            {
                Table = referenceTable.Name,
                Keys = refParsed.KeyCount,
                Values = refParsed.Rows.Count,
            });
        }
        string onError = context.Request.Query["onError"].ToString();
        if (!string.IsNullOrEmpty(onError) && onError is not ("stop" or "quarantine"))
        {
            NdjsonImportResponse badPolicy = new(0, 0, "invalid_error_policy");
            return Results.Json(badPolicy, TelemetryAotContext.Default.NdjsonImportResponse, statusCode: badPolicy.StatusCode);
        }
        bool quarantineOnError = onError == "quarantine";
        if (quarantineOnError && !options.Value.EnableQuarantine)
        {
            NdjsonImportResponse disabled = new(0, 0, "quarantine_disabled");
            return Results.Json(disabled, TelemetryAotContext.Default.NdjsonImportResponse, statusCode: disabled.StatusCode);
        }
        if (IngestValidation.ExceedsBodyLimit(context.Request.ContentLength, limit))
        {
            NdjsonImportResponse oversized = new NdjsonImportResponse(0, 0, "body_too_large");
            return Results.Json(oversized, TelemetryAotContext.Default.NdjsonImportResponse, statusCode: oversized.StatusCode);
        }
        IngestValidation.ApplyBodyLimit(context, limit);
        NdjsonImportResponse result;
        try
        {
            result = await importer.IngestAsync(
                reader.Open(context), policy, DateTime.UtcNow, context.RequestAborted, quarantineOnError);
        }
        catch (BadHttpRequestException exception)
        {
            result = new(
                0,
                0,
                exception.StatusCode == StatusCodes.Status413PayloadTooLarge ? "body_too_large" : "invalid_body");
        }
        return Results.Json(result, TelemetryAotContext.Default.NdjsonImportResponse, statusCode: result.StatusCode);
    }

    internal static bool AcceptsContentType(string? value)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out MediaTypeHeaderValue? parsed))
        {
            return false;
        }
        if (!string.Equals(parsed.MediaType.Value, "application/x-ndjson", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return !parsed.Charset.HasValue
            || string.Equals(HeaderUtilities.RemoveQuotes(parsed.Charset).Value, "utf-8", StringComparison.OrdinalIgnoreCase);
    }
}
