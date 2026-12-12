namespace Nealytics.Engine.Features.McpServer;

using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

public static class McpServerEndpoint
{
    public static void MapMcpServer(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/mcp", async (
            HttpContext context,
            IOptions<TelemetryEngineOptions> options,
            TenantQueryGate gate,
            AnalyticsResultCache cache,
            CancellationToken cancellationToken) =>
        {
            if (McpToolDispatcher.HasForbiddenCredential(context.Request))
            {
                return Results.Json(
                    new McpProblemResponse
                    {
                        Type = "write_credential_rejected",
                        Title = "MCP endpoint rejects ingestion and admin reload credentials.",
                        Status = StatusCodes.Status403Forbidden,
                    },
                    TelemetryAotContext.Default.McpProblemResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            ClaimsPrincipal user = context.User;
            if (user.Identity?.IsAuthenticated != true)
            {
                return Results.Challenge();
            }

            if (!McpToolDispatcher.IsJsonContentType(context.Request.ContentType))
            {
                return Results.Json(
                    new McpProblemResponse
                    {
                        Type = "unsupported_media_type",
                        Title = "Content-Type must be application/json.",
                        Status = StatusCodes.Status415UnsupportedMediaType,
                    },
                    TelemetryAotContext.Default.McpProblemResponse,
                    statusCode: StatusCodes.Status415UnsupportedMediaType);
            }

            TelemetryEngineOptions engineOptions = options.Value;
            McpToolDispatcher.ReadBodyOutcome body;
            try
            {
                body = await McpToolDispatcher.TryReadBoundedBodyAsync(
                    context.Request, engineOptions.McpMaxRequestBytes, cancellationToken);
            }
            catch (BadHttpRequestException exception)
            {
                bool tooLarge = exception.StatusCode == StatusCodes.Status413PayloadTooLarge;
                int status = tooLarge
                    ? StatusCodes.Status413PayloadTooLarge
                    : StatusCodes.Status400BadRequest;
                return Results.Json(
                    new McpProblemResponse
                    {
                        Type = tooLarge ? "payload_too_large" : "invalid_request_body",
                        Title = tooLarge
                            ? $"MCP request body must not exceed {engineOptions.McpMaxRequestBytes} bytes."
                            : "MCP request body is malformed or could not be decompressed.",
                        Status = status,
                    },
                    TelemetryAotContext.Default.McpProblemResponse,
                    statusCode: status);
            }
            if (body.TooLarge)
            {
                return Results.Json(
                    new McpProblemResponse
                    {
                        Type = "payload_too_large",
                        Title = $"MCP request body must not exceed {engineOptions.McpMaxRequestBytes} bytes.",
                        Status = StatusCodes.Status413PayloadTooLarge,
                    },
                    TelemetryAotContext.Default.McpProblemResponse,
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            ProjectContext project = context.RequestServices.GetRequiredService<ProjectRequestContext>().Current;
            ReadIdentity baseIdentity = ReadClaims.Resolve(context, project.TenantAttributes);
            if (baseIdentity.Rejected)
            {
                return baseIdentity.Rejection();
            }

            if (string.IsNullOrWhiteSpace(baseIdentity.ProjectId)
                || (string.IsNullOrWhiteSpace(baseIdentity.TenantId) && baseIdentity.TenantSet is null))
            {
                return Results.Forbid();
            }

            return await McpToolDispatcher.HandleAsync(
                context,
                body.Bytes,
                baseIdentity,
                project,
                engineOptions,
                gate,
                cache,
                cancellationToken);
        })
        .WithName("PostMcpJsonRpc")
        .Produces<McpJsonRpcResponse>(StatusCodes.Status200OK);
    }
}
