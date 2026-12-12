namespace Nealytics.Engine.Features.ImportParquet;

using System;
using System.IO;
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

public static class ImportParquetEndpoint
{
    public static void MapParquetImport(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/telemetry/import/parquet", HandleAsync)
            .WithName("ImportParquet")
            .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Write))
            .Produces<ParquetImportResponse>(StatusCodes.Status202Accepted)
            .RequireRateLimiting("ndjson-import");
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        ParquetImporter importer,
        ParquetSourceMappings mappings,
        ApiKeyValidator keys,
        ProjectCatalog catalog,
        IReferenceAttributeWriter referenceWriter,
        AnalyticsResultCache cache,
        IOptions<TelemetryEngineOptions> options)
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

        int limit = options.Value.MaxParquetImportBytes;
        if (IngestValidation.ExceedsBodyLimit(context.Request.ContentLength, limit))
        {
            ParquetImportResponse oversized = new(0, 0, "body_too_large");
            return Results.Json(oversized, TelemetryAotContext.Default.ParquetImportResponse, statusCode: oversized.StatusCode);
        }
        IngestValidation.ApplyBodyLimit(context, limit);

        byte[]? payloadBytes;
        try
        {
            payloadBytes = await ReadBoundedBytesAsync(context.Request.Body, limit, context);
        }
        catch (BadHttpRequestException exception)
        {
            ParquetImportResponse fault = new(
                0,
                0,
                exception.StatusCode == StatusCodes.Status413PayloadTooLarge ? "body_too_large" : "invalid_body");
            return Results.Json(fault, TelemetryAotContext.Default.ParquetImportResponse, statusCode: fault.StatusCode);
        }
        if (payloadBytes is null)
        {
            ParquetImportResponse oversized = new(0, 0, "body_too_large");
            return Results.Json(oversized, TelemetryAotContext.Default.ParquetImportResponse, statusCode: oversized.StatusCode);
        }

        string referenceTableName = context.Request.Query["referenceTable"].ToString().Trim();
        if (referenceTableName.Length != 0)
        {
            ReferenceTable? referenceTable = catalog.Resolve(policy.PinnedProject)?.ReferenceTables?.Find(referenceTableName);
            if (referenceTable is null)
            {
                return Results.NotFound();
            }
            ReferenceUpsertParseResult refParsed = ParquetImporter.ParseReferenceRows(
                payloadBytes,
                referenceTable,
                policy.PinnedProject,
                context.Request.Query["tenantId"].ToString(),
                options.Value.MaxReferenceRowBatch);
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

        ParquetProjectMapping? mapping = mappings.Find(policy.PinnedProject);
        if (mapping is null)
        {
            return Results.NotFound();
        }

        string onError = context.Request.Query["onError"].ToString();
        if (!string.IsNullOrEmpty(onError) && onError is not ("stop" or "quarantine"))
        {
            ParquetImportResponse badPolicy = new(0, 0, "invalid_error_policy");
            return Results.Json(badPolicy, TelemetryAotContext.Default.ParquetImportResponse, statusCode: badPolicy.StatusCode);
        }
        bool quarantineOnError = onError == "quarantine";
        if (quarantineOnError && !options.Value.EnableQuarantine)
        {
            ParquetImportResponse disabled = new(0, 0, "quarantine_disabled");
            return Results.Json(disabled, TelemetryAotContext.Default.ParquetImportResponse, statusCode: disabled.StatusCode);
        }

        ParquetImportResponse result = await importer.IngestFileAsync(
            payloadBytes, mapping, policy, DateTime.UtcNow, context.RequestAborted, quarantineOnError);
        return Results.Json(result, TelemetryAotContext.Default.ParquetImportResponse, statusCode: result.StatusCode);
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(Stream body, int maxBytes, HttpContext context)
    {
        using MemoryStream ms = new(Math.Min(maxBytes, 65_536));
        byte[] scratch = new byte[Math.Min(65_536, maxBytes)];
        long total = 0;
        while (true)
        {
            int read = await body.ReadAsync(scratch, context.RequestAborted);
            if (read == 0)
            {
                return ms.ToArray();
            }
            total += read;
            if (total > maxBytes)
            {
                return null;
            }
            ms.Write(scratch, 0, read);
        }
    }

    private static bool AcceptsContentType(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? mediaType)
        && (mediaType.MediaType.Equals("application/vnd.apache.parquet", StringComparison.OrdinalIgnoreCase)
            || mediaType.MediaType.Equals("application/parquet", StringComparison.OrdinalIgnoreCase)
            || mediaType.MediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase));
}
