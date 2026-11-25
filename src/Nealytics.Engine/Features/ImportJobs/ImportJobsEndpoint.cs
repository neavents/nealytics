namespace Nealytics.Engine.Features.ImportJobs;

using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

public static class ImportJobsEndpoint
{
    public static void MapImportJobs(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/telemetry/import/jobs", List)
            .WithName("ListImportJobs").Produces<ImportJobPage>();
        endpoints.MapGet("/api/v1/telemetry/import/jobs/{jobId:guid}", Get)
            .WithName("GetImportJob").Produces<ImportJobResponse>();
        endpoints.MapPost("/api/v1/telemetry/import/jobs/{jobId:guid}/chunks/{chunkId:guid}", AppendAsync)
            .WithName("AppendImportChunk")
            .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Write))
            .Produces<ImportJobResponse>(StatusCodes.Status202Accepted)
            .RequireRateLimiting("ndjson-import");
        endpoints.MapPost("/api/v1/telemetry/import/jobs/{jobId:guid}/reconcile", ReconcileAsync)
            .WithName("ReconcileImportJob")
            .Produces<ImportJobResponse>();
        endpoints.MapDelete("/api/v1/telemetry/import/jobs/{jobId:guid}", Delete)
            .WithName("DeleteImportJob")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static IResult List(HttpContext context, ApiKeyValidator keys, ImportJobStore jobs)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        ImportJobListRequest? request = ImportJobListRequest.Parse(context.Request.Query);
        if (request is null)
        {
            return Error(400, "invalid_job_list_request");
        }
        try
        {
            ImportJobPage page = jobs.List(policy!.PinnedProject!, request.Limit, request.After);
            return Results.Json(page, TelemetryAotContext.Default.ImportJobPage);
        }
        catch (IOException)
        {
            return Error(503, "job_storage_unavailable");
        }
    }

    private static IResult Get(Guid jobId, HttpContext context, ApiKeyValidator keys, ImportJobCoordinator jobs)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        try
        {
            return Result(jobs.Get(jobId, policy!.PinnedProject!));
        }
        catch (IOException)
        {
            return Result(ImportJobResult.Reject(503, "job_storage_unavailable"));
        }
    }

    private static async Task<IResult> AppendAsync(Guid jobId, Guid chunkId, HttpContext context,
        ApiKeyValidator keys, ImportJobCoordinator jobs, IngestionRequestReader reader,
        ImportJobLimits limits, ImportJobContracts contracts)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        NdjsonImporter? ndjsonImporter = context.RequestServices.GetService<NdjsonImporter>();
        CsvImporter? csvImporter = context.RequestServices.GetService<CsvImporter>();
        bool isNdjson = ndjsonImporter is not null && ImportNdjsonEndpoint.AcceptsContentType(context.Request.ContentType);
        bool isCsv = !isNdjson && csvImporter is not null && ImportCsvEndpoint.AcceptsContentType(context.Request.ContentType);
        if (!isNdjson && !isCsv)
        {
            return Result(ImportJobResult.Reject(415, "unsupported_content_type"));
        }
        CsvProjectMapping? mapping = isCsv
            ? context.RequestServices.GetRequiredService<CsvSourceMappings>().Find(policy!.PinnedProject!)
            : null;
        if (isCsv && mapping is null)
        {
            return Result(ImportJobResult.Reject(404, "csv_mapping_not_found"));
        }
        ImportJobRequest? request = ImportJobRequest.Parse(jobId, chunkId, context.Request);
        if (request is null)
        {
            return Result(ImportJobResult.Reject(400, "invalid_job_request"));
        }
        if (IngestValidation.ExceedsBodyLimit(context.Request.ContentLength, limits.ChunkBytes))
        {
            return Result(ImportJobResult.Reject(413, "chunk_too_large"));
        }
        IngestValidation.ApplyBodyLimit(context, limits.ChunkBytes);
        try
        {
            DateTime receivedAt = DateTime.UtcNow;
            ImportJobResult result = isNdjson
                ? await jobs.AppendAsync(request, policy!.PinnedProject!, reader.Open(context),
                    source => ndjsonImporter!.IngestAsync(source, policy, receivedAt, context.RequestAborted),
                    context.RequestAborted)
                : await jobs.AppendCsvAsync(request, policy!.PinnedProject!, contracts.FindCsv(policy.PinnedProject!)!,
                    context.RequestServices.GetRequiredService<NdjsonImportLimits>().LineBytes, reader.Open(context),
                    (source, header) => csvImporter!.IngestChunkAsync(
                        source, mapping!, policy, header, receivedAt, context.RequestAborted),
                    context.RequestAborted);
            return Result(result);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            return Result(ImportJobResult.Reject(413, "chunk_too_large"));
        }
        catch (IOException)
        {
            return Result(ImportJobResult.Reject(503, "job_storage_unavailable"));
        }
    }

    private static async Task<IResult> ReconcileAsync(Guid jobId, HttpContext context, ApiKeyValidator keys,
        ImportJobCoordinator jobs, IOptions<TelemetryEngineOptions> options)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        try
        {
            ImportJobReconcileRequest? request = await ObjectImportControl.ReadAsync(
                context, options.Value.MaxRequestBodyBytes, TelemetryAotContext.Default.ImportJobReconcileRequest);
            return Result(jobs.Reconcile(jobId, policy!.PinnedProject!, request));
        }
        catch (ObjectControlException exception)
        {
            return Error(exception.StatusCode, exception.Error);
        }
        catch (JsonException)
        {
            return Error(400, "invalid_job_reconcile_request");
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

    private static IResult Delete(Guid jobId, HttpContext context, ApiKeyValidator keys, ImportJobCoordinator jobs)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        try
        {
            return Result(jobs.Delete(jobId, policy!.PinnedProject!));
        }
        catch (IOException)
        {
            return Result(ImportJobResult.Reject(503, "job_storage_unavailable"));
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

    private static IResult Result(ImportJobResult result)
    {
        if (result.Job is null)
        {
            return result.Error is null ? Results.StatusCode(result.StatusCode) : Error(result.StatusCode, result.Error);
        }
        return Results.Json(result.Job, TelemetryAotContext.Default.ImportJobResponse, statusCode: result.StatusCode);
    }

    private static IResult Error(int statusCode, string error) =>
        Results.Json(new ImportJobError(error), TelemetryAotContext.Default.ImportJobError, statusCode: statusCode);
}
