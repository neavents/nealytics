namespace Nealytics.Engine.Features.ReloadConfiguration;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Nealytics.Engine.Infrastructure.Serialization;
using System.Threading;
using System.Threading.Tasks;

public static class ReloadConfigurationEndpoint
{
    public static void MapConfigurationReload(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/telemetry/admin/reload", HandleAsync)
            .WithName("ReloadConfiguration")
            .Produces<ReloadConfigurationResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces<ReloadErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<ReloadErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ReloadErrorResponse>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        ConfigurationReloadCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        string? adminKey = context.Request.Headers["X-Admin-Key"].ToString();
        if (!coordinator.Authorize(adminKey))
        {
            return Results.Unauthorized();
        }
        ReloadAttemptResult outcome = await coordinator.ReloadAsync(cancellationToken);
        if (outcome.Response is not null)
        {
            return Results.Json(
                outcome.Response,
                TelemetryAotContext.Default.ReloadConfigurationResponse,
                statusCode: StatusCodes.Status200OK);
        }
        return Results.Json(
            outcome.Error!,
            TelemetryAotContext.Default.ReloadErrorResponse,
            statusCode: outcome.StatusCode);
    }
}
