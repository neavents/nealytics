namespace Nealytics.Engine.Features.OpenApiAndSdk;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

public static class OpenApiEndpoint
{
    public static void MapOpenApiSpec(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/openapi.json", (
            HttpContext context,
            ProjectRequestContext projectContext,
            TenantAttributeRegistry tenantAttributes,
            IOptions<TelemetryEngineOptions> options,
            ProjectCatalog catalog) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            ReadIdentity identity = ReadClaims.Resolve(context, tenantAttributes);
            if (identity.Rejected)
            {
                return identity.Rejection();
            }
            string? projectId = identity.ProjectId;
            if (string.IsNullOrWhiteSpace(projectId)
                || (string.IsNullOrWhiteSpace(identity.TenantId) && identity.TenantSet is null))
            {
                return Results.Forbid();
            }
            OpenApiDocumentResponse document = ProjectOpenApiBuilder.Build(
                projectContext.Current,
                options.Value,
                catalog.Revision);
            return Results.Json(document, TelemetryAotContext.Default.OpenApiDocumentResponse);
        })
        .WithName("GetProjectOpenApi")
        .Produces<OpenApiDocumentResponse>(StatusCodes.Status200OK)
        .RequireAuthorization()
        .RequireReadScope("schema");
    }
}
