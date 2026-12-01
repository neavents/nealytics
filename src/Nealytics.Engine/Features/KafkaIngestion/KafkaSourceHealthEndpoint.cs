namespace Nealytics.Engine.Features.KafkaIngestion;

using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

public static class KafkaSourceHealthEndpoint
{
    public static void MapKafkaSourceHealth(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/telemetry/sources/kafka", List)
            .WithName("ListKafkaSources").Produces<KafkaSourceListResponse>();
        endpoints.MapGet("/api/v1/telemetry/sources/kafka/default", GetDefault)
            .WithName("GetKafkaSourceHealth").Produces<KafkaSourceHealthResponse>();
        endpoints.MapGet("/api/v1/telemetry/sources/kafka/{name}/health", GetNamed)
            .WithName("GetNamedKafkaSourceHealth").Produces<KafkaSourceHealthResponse>();
    }

    private static IResult List(HttpContext context, ApiKeyValidator keys, KafkaSourceRegistry registry)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        return Results.Json(
            registry.ListForProject(policy!.PinnedProject!),
            TelemetryAotContext.Default.KafkaSourceListResponse);
    }

    private static IResult GetDefault(HttpContext context, ApiKeyValidator keys)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        KafkaSourceHealthResponse? snapshot = ResolveHealth(context, "default", policy!.PinnedProject!);
        return snapshot is null
            ? Results.NotFound()
            : Results.Json(snapshot, TelemetryAotContext.Default.KafkaSourceHealthResponse);
    }

    private static IResult GetNamed(string name, HttpContext context, ApiKeyValidator keys)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        KafkaSourceHealthResponse? snapshot = ResolveHealth(context, name, policy!.PinnedProject!);
        return snapshot is null
            ? Results.NotFound()
            : Results.Json(snapshot, TelemetryAotContext.Default.KafkaSourceHealthResponse);
    }

    private static KafkaSourceHealthResponse? ResolveHealth(HttpContext context, string name, string projectId)
    {
        KafkaSourceRegistry? registry = context.RequestServices.GetService<KafkaSourceRegistry>();
        if (registry is not null)
        {
            return registry.Snapshot(name, projectId);
        }
        if (string.Equals(name, "default", StringComparison.Ordinal))
        {
            KafkaConnectorSettings? settings = context.RequestServices.GetService<KafkaConnectorSettings>();
            KafkaSourceHealth? health = context.RequestServices.GetService<KafkaSourceHealth>();
            if (settings is not null && health is not null
                && string.Equals(projectId, settings.Policy.PinnedProject, StringComparison.Ordinal))
            {
                return health.Snapshot();
            }
        }
        return null;
    }

    private static IResult? Authenticate(HttpContext context, ApiKeyValidator keys, out IngestionKeyPolicy? policy)
    {
        context.Response.Headers.CacheControl = "no-store";
        string key = IngestValidation.ResolveProjectKey(context.Request);
        if (!keys.TryResolve(key, out policy))
        {
            policy = null;
            return Results.Unauthorized();
        }
        if (!policy.IsServer || string.IsNullOrEmpty(policy.PinnedProject)
            || !ApiKeyValidator.MayWriteProject(policy, policy.PinnedProject))
        {
            return Results.Forbid();
        }
        return null;
    }
}
