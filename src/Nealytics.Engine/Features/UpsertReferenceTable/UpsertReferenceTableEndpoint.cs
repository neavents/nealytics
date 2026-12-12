namespace Nealytics.Engine.Features.UpsertReferenceTable;

using System;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

public static class UpsertReferenceTableEndpoint
{
    public static void MapUpsertReferenceTable(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut("/api/v1/telemetry/references/{table}", async (
            string table,
            HttpContext context,
            ApiKeyValidator keyValidator,
            ProjectCatalog catalog,
            IReferenceAttributeWriter writer,
            AnalyticsResultCache cache,
            IOptions<TelemetryEngineOptions> options,
            CancellationToken cancellationToken) =>
        {
            string key = IngestValidation.ResolveProjectKey(context.Request);
            if (key.Length == 0 || !keyValidator.TryResolve(key, out IngestionKeyPolicy? policy))
            {
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            if (!policy.IsServer)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            int limit = options.Value.MaxRequestBodyBytes;
            if (IngestValidation.ExceedsBodyLimit(context.Request.ContentLength, limit))
            {
                return Results.BadRequest("Reference payload exceeds MaxRequestBodyBytes.");
            }
            IngestValidation.ApplyBodyLimit(context, limit);

            ReferenceTableUpsertPayload? payload;
            try
            {
                using LengthLimitedStream limited = new(context.Request.Body, limit);
                payload = await JsonSerializer.DeserializeAsync(
                    limited, TelemetryAotContext.Default.ReferenceTableUpsertPayload, cancellationToken);
            }
            catch (BadHttpRequestException exception)
            {
                return Results.StatusCode(exception.StatusCode == StatusCodes.Status413PayloadTooLarge
                    ? StatusCodes.Status413PayloadTooLarge
                    : StatusCodes.Status400BadRequest);
            }
            catch (JsonException exception)
            {
                return Results.BadRequest(exception.Message);
            }

            string targetProject = payload is not null && !string.IsNullOrWhiteSpace(payload.ProjectId)
                ? payload.ProjectId.Trim()
                : policy.PinnedProject ?? string.Empty;
            if (string.IsNullOrWhiteSpace(targetProject))
            {
                return Results.BadRequest("ProjectId is required.");
            }

            if (!ApiKeyValidator.MayWriteProject(policy, targetProject))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            ProjectContext? project = catalog.Resolve(targetProject);
            ReferenceTable? declared = project?.ReferenceTables?.Find(table);
            if (declared is null)
            {
                return Results.NotFound();
            }

            ReferenceUpsertParseResult parsed = ReferenceTableIngestion.ParseJsonPayload(
                payload, declared, policy, options.Value.MaxReferenceRowBatch);
            if (!parsed.Success)
            {
                return parsed.StatusCode == StatusCodes.Status403Forbidden
                    ? Results.StatusCode(StatusCodes.Status403Forbidden)
                    : Results.BadRequest(parsed.ErrorMessage);
            }

            await writer.WriteAsync(parsed.ProjectId, parsed.Rows, DateTime.UtcNow, cancellationToken);
            cache.InvalidateProject(parsed.ProjectId);

            return Results.Ok(new ReferenceTableUpsertResponse
            {
                Table = declared.Name,
                Keys = parsed.KeyCount,
                Values = parsed.Rows.Count,
            });
        })
        .WithName("UpsertReferenceTable")
        .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Maintenance))
        .Produces<ReferenceTableUpsertResponse>(StatusCodes.Status200OK)
        .RequireRateLimiting("ingestion");
    }
}
