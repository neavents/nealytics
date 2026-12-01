namespace Nealytics.Engine.Features.PrefixSync;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

public static class PrefixSyncEndpoint
{
    public static void MapPrefixSync(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/telemetry/sources/object-sync", List)
            .WithName("ListObjectPrefixSyncSources")
            .Produces<PrefixSyncStatusListResponse>();
    }

    private static IResult List(HttpContext context, ApiKeyValidator keys)
    {
        context.Response.Headers.CacheControl = "no-store";
        string key = IngestValidation.ResolveProjectKey(context.Request);
        if (!keys.TryResolve(key, out IngestionKeyPolicy? policy))
        {
            return Results.Unauthorized();
        }
        if (!policy.IsServer || string.IsNullOrEmpty(policy.PinnedProject)
            || !ApiKeyValidator.MayWriteProject(policy, policy.PinnedProject))
        {
            return Results.Forbid();
        }
        PrefixSyncCoordinator? coordinator = context.RequestServices.GetService<PrefixSyncCoordinator>();
        PrefixSyncStatusListResponse response = coordinator is null
            ? new PrefixSyncStatusListResponse([])
            : coordinator.ListForProject(policy.PinnedProject);
        return Results.Json(response, TelemetryAotContext.Default.PrefixSyncStatusListResponse);
    }
}
