namespace Nealytics.Engine.Features.GcsImport;

using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ImportParquet;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

public static class GcsImportEndpoint
{
    public static void MapGcsImport(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/telemetry/import/gcs/{source}/inspect", InspectAsync)
            .WithName("InspectGcsObject")
            .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Write))
            .Produces<GcsObjectSnapshot>()
            .RequireRateLimiting("ndjson-import");
        endpoints.MapPost("/api/v1/telemetry/import/gcs/{source}/jobs/{jobId:guid}/chunks/{chunkId:guid}", AppendAsync)
            .WithName("ImportGcsChunk")
            .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Write))
            .Produces<ImportJobResponse>(202)
            .RequireRateLimiting("ndjson-import");
    }

    private static async Task<IResult> InspectAsync(string source, HttpContext context, GcsSources sources,
        ApiKeyValidator keys, GcsImportCoordinator coordinator, IOptions<TelemetryEngineOptions> options)
    {
        IResult? rejected = Authenticate(source, context, keys, sources, out _, out GcsSource? selected);
        if (rejected is not null)
        {
            return rejected;
        }
        try
        {
            GcsObjectRequest? request = await ObjectImportControl.ReadAsync(context, options.Value.MaxRequestBodyBytes,
                TelemetryAotContext.Default.GcsObjectRequest);
            if (request is null)
            {
                return Error(400, "invalid_object_request");
            }
            GcsObjectSnapshot snapshot = await coordinator.InspectAsync(selected!, request, context.RequestAborted);
            return Results.Json(snapshot, TelemetryAotContext.Default.GcsObjectSnapshot);
        }
        catch (GcsImportException exception)
        {
            return Error(exception.StatusCode, exception.Error);
        }
        catch (ObjectControlException exception)
        {
            return Error(exception.StatusCode, exception.Error);
        }
        catch (JsonException)
        {
            return Error(400, "invalid_object_request");
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            return Error(413, "control_body_too_large");
        }
    }

    private static async Task<IResult> AppendAsync(string source, Guid jobId, Guid chunkId, HttpContext context,
        GcsSources sources, ApiKeyValidator keys, GcsImportCoordinator coordinator,
        IOptions<TelemetryEngineOptions> options)
    {
        IResult? rejected = Authenticate(source, context, keys, sources, out IngestionKeyPolicy? policy, out GcsSource? selected);
        if (rejected is not null)
        {
            return rejected;
        }
        if (!long.TryParse(context.Request.Query["offset"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
        {
            return Error(400, "invalid_object_request");
        }
        try
        {
            GcsObjectSnapshot? request = await ObjectImportControl.ReadAsync(context, options.Value.MaxRequestBodyBytes,
                TelemetryAotContext.Default.GcsObjectSnapshot);
            if (request is null)
            {
                return Error(400, "invalid_object_request");
            }
            DateTime receivedAt = DateTime.UtcNow;
            ImportJobResult result = selected!.Format == "csv"
                ? await AppendCsvChunkAsync(selected, request, jobId, chunkId, offset, policy!, receivedAt, coordinator, context)
                : selected.Format == "parquet"
                    ? await AppendParquetChunkAsync(selected, request, jobId, chunkId, offset, policy!, receivedAt, options.Value.MaxParquetImportBytes, coordinator, context)
                    : await coordinator.AppendAsync(selected, request, jobId, chunkId, offset,
                        reader => context.RequestServices.GetRequiredService<NdjsonImporter>()
                            .IngestAsync(reader, policy!, receivedAt, context.RequestAborted),
                        context.RequestAborted);
            return result.Job is null ? Error(result.StatusCode, result.Error!)
                : Results.Json(result.Job, TelemetryAotContext.Default.ImportJobResponse, statusCode: result.StatusCode);
        }
        catch (GcsImportException exception)
        {
            return Error(exception.StatusCode, exception.Error);
        }
        catch (ObjectControlException exception)
        {
            return Error(exception.StatusCode, exception.Error);
        }
        catch (JsonException)
        {
            return Error(400, "invalid_object_request");
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            return Error(413, "control_body_too_large");
        }
        catch (IOException)
        {
            return Error(503, "job_storage_unavailable");
        }
    }

    private static Task<ImportJobResult> AppendCsvChunkAsync(GcsSource selected, GcsObjectSnapshot request,
        Guid jobId, Guid chunkId, long offset, IngestionKeyPolicy policy, DateTime receivedAt,
        GcsImportCoordinator coordinator, HttpContext context)
    {
        IServiceProvider services = context.RequestServices;
        CsvImporter importer = services.GetRequiredService<CsvImporter>();
        CsvProjectMapping mapping = services.GetRequiredService<CsvSourceMappings>().Find(selected.ProjectId)!;
        string contract = services.GetRequiredService<ImportJobContracts>().FindCsv(selected.ProjectId)!;
        int recordLimit = services.GetRequiredService<NdjsonImportLimits>().LineBytes;
        return coordinator.AppendCsvAsync(selected, request, jobId, chunkId, offset, contract, recordLimit,
            (reader, header) => importer.IngestChunkAsync(
                reader, mapping, policy, header, receivedAt, context.RequestAborted),
            context.RequestAborted);
    }

    private static Task<ImportJobResult> AppendParquetChunkAsync(GcsSource selected, GcsObjectSnapshot request,
        Guid jobId, Guid chunkId, long offset, IngestionKeyPolicy policy, DateTime receivedAt, int maxParquetBytes,
        GcsImportCoordinator coordinator, HttpContext context)
    {
        IServiceProvider services = context.RequestServices;
        ParquetImporter importer = services.GetRequiredService<ParquetImporter>();
        ParquetProjectMapping mapping = services.GetRequiredService<ParquetSourceMappings>().Find(selected.ProjectId)!;
        string contract = services.GetRequiredService<ImportJobContracts>().FindParquet(selected.ProjectId)!;
        return coordinator.AppendParquetAsync(selected, request, jobId, chunkId, offset, contract, maxParquetBytes,
            async (schema, rows, spanBytes) =>
            {
                ParquetImportResponse receipt = await importer.IngestRowsAsync(
                    schema, rows, spanBytes, mapping, policy, "parquet", "gcs", receivedAt, context.RequestAborted);
                return new NdjsonImportResponse(receipt.AcceptedRecords, receipt.NextByteOffset, receipt.Error);
            },
            context.RequestAborted);
    }

    private static IResult? Authenticate(string name, HttpContext context, ApiKeyValidator keys, GcsSources sources,
        out IngestionKeyPolicy? policy, out GcsSource? source)
    {
        source = null;
        IResult? rejected = ObjectImportControl.Authenticate(context, keys, out policy);
        if (rejected is not null)
        {
            return rejected;
        }
        source = sources.Find(name, policy!.PinnedProject!);
        return source is null ? Error(404, "source_not_found") : null;
    }

    private static IResult Error(int status, string error) =>
        Results.Json(new ImportJobError(error), TelemetryAotContext.Default.ImportJobError, statusCode: status);
}
