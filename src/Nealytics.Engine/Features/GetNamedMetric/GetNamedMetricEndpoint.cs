namespace Nealytics.Engine.Features.GetNamedMetric;

using System;
using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.AnalyticsOutput;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

public static class GetNamedMetricEndpoint
{
    public static void MapGetNamedMetric(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/analytics/metrics/{name}", async (
            string name,
            HttpContext context,
            NamedMetricRegistry metrics,
            EventSegmentRegistry segments,
            AnalyticsColumns columns,
            MeasureRegistry measures,
            TenantAttributeRegistry tenantAttributes,
            ActorCohortRegistry cohorts,
            IOptions<TelemetryEngineOptions> options,
            GetNamedMetricQuery query,
            CancellationToken cancellationToken) =>
        {
            NamedMetricRequestResult parsed = NamedMetricRequestFactory.Create(
                ReadClaims.Resolve(context, tenantAttributes), name,
                context.Request.Query["from"].ToString(), context.Request.Query["to"].ToString(),
                context.Request.Query["traffic"].ToString(),
                context.Request.Query["filter"].Select(value => value!).ToArray(),
                metrics, columns.Value, measures, options.Value.DefaultSessionQueryRangeHours, DateTime.UtcNow,
                segments, context.Request.Query["segment"].ToString(), execution: context.Request.Query["execution"].ToString(),
                accuracy: context.Request.Query["accuracy"].ToString(), compare: context.Request.Query["compare"].ToString(),
                cohorts: cohorts, cohort: context.Request.Query["cohort"].ToString(),
                aliasEventType: options.Value.AliasEventType);
            if (parsed.Request is null)
            {
                return parsed.StatusCode == 403 ? Results.Forbid() : Results.Json(parsed.Error!, TelemetryAotContext.RelaxedString, statusCode: parsed.StatusCode);
            }
            if (!AnalyticsTabularProjections.TryResolveFormat(context, out AnalyticsOutputFormatKind outputFormat, out IResult? formatFailure))
            {
                return formatFailure!;
            }
            NamedMetricResponse response = await query.ExecuteAsync(parsed.Request, cancellationToken);
            return AnalyticsTabularProjections.Respond(outputFormat, response, AnalyticsTabularProjections.FromNamedMetric);
        })
        .WithName("GetNamedMetric")
        .Produces<NamedMetricResponse>(StatusCodes.Status200OK)
        .RequireAuthorization()
        .RequireReadScope("metrics");
    }
}
