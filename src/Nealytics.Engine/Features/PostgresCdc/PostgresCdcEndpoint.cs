namespace Nealytics.Engine.Features.PostgresCdc;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

public static class PostgresCdcEndpoint
{
    public static void MapPostgresCdc(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/telemetry/sources/postgres", List)
            .WithName("ListPostgresCdcSources")
            .Produces<PostgresCdcSourceListResponse>();
        endpoints.MapGet("/api/v1/telemetry/sources/postgres/{name}/health", GetNamed)
            .WithName("GetPostgresCdcSourceHealth")
            .Produces<PostgresCdcSourceHealthResponse>();
    }

    private static IResult List(HttpContext context, ApiKeyValidator keys)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        PostgresCdcCoordinator? coordinator = context.RequestServices.GetService<PostgresCdcCoordinator>();
        PostgresCdcSourceListResponse result = coordinator is null
            ? new PostgresCdcSourceListResponse([])
            : coordinator.ListForProject(policy!.PinnedProject!);
        return Results.Json(result, TelemetryAotContext.Default.PostgresCdcSourceListResponse);
    }

    private static IResult GetNamed(string name, HttpContext context, ApiKeyValidator keys)
    {
        IResult? rejected = Authenticate(context, keys, out IngestionKeyPolicy? policy);
        if (rejected is not null)
        {
            return rejected;
        }
        PostgresCdcCoordinator? coordinator = context.RequestServices.GetService<PostgresCdcCoordinator>();
        PostgresCdcSourceHealthResponse? health = coordinator?.Snapshot(name, policy!.PinnedProject!);
        return health is null
            ? Results.NotFound()
            : Results.Json(health, TelemetryAotContext.Default.PostgresCdcSourceHealthResponse);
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
