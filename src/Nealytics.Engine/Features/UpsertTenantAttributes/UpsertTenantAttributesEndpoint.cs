namespace Nealytics.Engine.Features.UpsertTenantAttributes;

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

public static class UpsertTenantAttributesEndpoint
{
    public static void MapUpsertTenantAttributes(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/tenants/attributes", async (
            HttpContext context,
            ApiKeyValidator keyValidator,
            TenantAttributeRegistry registry,
            ITenantAttributeWriter writer,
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
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            IngestValidation.ApplyBodyLimit(context, limit);

            TenantAttributesPayload? payload;

            try
            {
                using LengthLimitedStream limited = new(context.Request.Body, limit);
                payload = await JsonSerializer.DeserializeAsync(
                    limited, TelemetryAotContext.Default.TenantAttributesPayload, cancellationToken);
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

            TenantAttributesRequestResult parsed = TenantAttributesRequestFactory.Create(
                payload, registry, options.Value.MaxTenantAttributeBatch);

            if (!parsed.Success)
            {
                return Results.BadRequest(parsed.ErrorMessage);
            }

            if (!ApiKeyValidator.MayWriteProject(policy, parsed.ProjectId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            await writer.WriteAsync(parsed.ProjectId, parsed.Rows, DateTime.UtcNow, cancellationToken);
            cache.InvalidateProject(parsed.ProjectId);

            return Results.Ok(new TenantAttributesResponse { Tenants = parsed.TenantCount, Values = parsed.Rows.Count });
        })
        .WithName("UpsertTenantAttributes")
        .WithMetadata(new ClickHouseWorkloadMetadata(ClickHouseWorkload.Maintenance))
        .Produces<TenantAttributesResponse>(StatusCodes.Status200OK)
        .RequireRateLimiting("ingestion");
    }
}
