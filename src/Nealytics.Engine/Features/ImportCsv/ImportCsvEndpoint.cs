namespace Nealytics.Engine.Features.ImportCsv;

using System;
using System.Collections.Generic;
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

public static class ImportCsvEndpoint
{
    public static void MapCsvImport(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/telemetry/import/csv", HandleAsync)
            .WithName("ImportCsv")
            .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Write))
            .Produces<CsvImportResponse>(StatusCodes.Status202Accepted)
            .RequireRateLimiting("ndjson-import");
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context, CsvImporter importer, CsvSourceMappings mappings, IngestionRequestReader reader,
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
                CsvImportResponse refOversized = new(0, 0, "body_too_large");
                return Results.Json(refOversized, TelemetryAotContext.Default.CsvImportResponse, statusCode: refOversized.StatusCode);
            }
            IngestValidation.ApplyBodyLimit(context, limit);
            ReferenceUpsertParseResult refParsed;
            try
            {
                refParsed = await ReferenceTableIngestion.ParseCsvAsync(
                    reader.Open(context),
                    referenceTable,
                    policy.PinnedProject,
                    context.Request.Query["tenantId"].ToString(),
                    options.Value.ImportMaxLineBytes,
                    options.Value.MaxReferenceRowBatch,
                    context.RequestAborted);
            }
            catch (BadHttpRequestException exception)
            {
                CsvImportResponse fault = new(
                    0,
                    0,
                    exception.StatusCode == StatusCodes.Status413PayloadTooLarge ? "body_too_large" : "invalid_body");
                return Results.Json(fault, TelemetryAotContext.Default.CsvImportResponse, statusCode: fault.StatusCode);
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
        CsvProjectMapping? mapping = mappings.Find(policy.PinnedProject);
        if (mapping is null)
        {
            return Results.NotFound();
        }
        string onError = context.Request.Query["onError"].ToString();
        if (!string.IsNullOrEmpty(onError) && onError is not ("stop" or "quarantine"))
        {
            CsvImportResponse badPolicy = new(0, 0, "invalid_error_policy");
            return Results.Json(badPolicy, TelemetryAotContext.Default.CsvImportResponse, statusCode: badPolicy.StatusCode);
        }
        bool quarantineOnError = onError == "quarantine";
        if (quarantineOnError && !options.Value.EnableQuarantine)
        {
            CsvImportResponse disabled = new(0, 0, "quarantine_disabled");
            return Results.Json(disabled, TelemetryAotContext.Default.CsvImportResponse, statusCode: disabled.StatusCode);
        }
        if (IngestValidation.ExceedsBodyLimit(context.Request.ContentLength, limit))
        {
            CsvImportResponse oversized = new(0, 0, "body_too_large");
            return Results.Json(oversized, TelemetryAotContext.Default.CsvImportResponse, statusCode: oversized.StatusCode);
        }
        IngestValidation.ApplyBodyLimit(context, limit);
        CsvImportResponse result;
        try
        {
            result = await importer.IngestAsync(
                reader.Open(context), mapping, policy, DateTime.UtcNow, context.RequestAborted, quarantineOnError);
        }
        catch (BadHttpRequestException exception)
        {
            result = new(
                0,
                0,
                exception.StatusCode == StatusCodes.Status413PayloadTooLarge ? "body_too_large" : "invalid_body");
        }
        return Results.Json(result, TelemetryAotContext.Default.CsvImportResponse, statusCode: result.StatusCode);
    }

    internal static bool AcceptsContentType(string? value)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out MediaTypeHeaderValue? parsed))
        {
            return false;
        }
        if (!string.Equals(parsed.MediaType.Value, "text/csv", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (parsed.Charset.HasValue
            && !string.Equals(HeaderUtilities.RemoveQuotes(parsed.Charset).Value, "utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return !HasInvalidHeaderParameter(parsed.Parameters);
    }

    private static bool HasInvalidHeaderParameter(IList<NameValueHeaderValue> parameters)
    {
        foreach (NameValueHeaderValue parameter in parameters)
        {
            if (parameter.Name.Equals("header", StringComparison.OrdinalIgnoreCase)
                && !HeaderUtilities.RemoveQuotes(parameter.Value).Equals("present", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
