namespace Nealytics.Engine.Features.McpServer;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nealytics.Engine.Features.GetAnalyticsPlan;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetEventTimeSeries;
using Nealytics.Engine.Features.GetFunnel;
using Nealytics.Engine.Features.GetNamedMetric;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Features.GetSchema;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

public static class McpToolDispatcher
{
    public const string ProtocolVersion2024 = "2024-11-05";
    public const string ProtocolVersion2025 = "2025-03-26";

    public const string ToolDescribeSchema = "describe_schema";
    public const string ToolQuerySavedReport = "query_saved_report";
    public const string ToolQueryNamedMetric = "query_named_metric";
    public const string ToolQueryBreakdown = "query_breakdown";
    public const string ToolQueryTimeSeries = "query_timeseries";
    public const string ToolQueryFunnel = "query_funnel";
    public const string ToolExplainPlan = "explain_plan";

    private const string BudgetExceededJson =
        "{\"type\":\"query_budget_exceeded\",\"title\":\"Query exceeded configured row or byte scan budget.\",\"status\":422}";

    public readonly record struct ReadBodyOutcome(bool TooLarge, byte[] Bytes);

    public static void ValidateOptions(TelemetryEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.McpMaxRequestBytes is < 4_096 or > 262_144)
        {
            throw new InvalidOperationException(
                "TelemetryEngine:McpMaxRequestBytes must be between 4096 and 262144.");
        }
    }

    public static bool HasForbiddenCredential(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Headers.ContainsKey("X-Project-Key")
            || request.Query.ContainsKey("k")
            || request.Headers.ContainsKey("X-Admin-Reload-Key")
            || request.Headers.ContainsKey("X-Admin-Key");
    }

    public static bool IsJsonContentType(string? rawContentType)
    {
        if (string.IsNullOrWhiteSpace(rawContentType))
        {
            return false;
        }
        int semicolon = rawContentType.IndexOf(';', StringComparison.Ordinal);
        string mediaType = (semicolon >= 0 ? rawContentType[..semicolon] : rawContentType).Trim();
        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<ReadBodyOutcome> TryReadBoundedBodyAsync(
        HttpRequest request,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContentLength.HasValue && request.ContentLength.Value > maxBytes)
        {
            return new ReadBodyOutcome(true, Array.Empty<byte>());
        }

        int initialCapacity = request.ContentLength is > 0 and <= 262_144
            ? (int)request.ContentLength.Value
            : 1024;
        using MemoryStream buffer = new(initialCapacity);
        byte[] chunk = new byte[Math.Min(8_192, maxBytes + 1)];
        long total = 0;
        while (true)
        {
            int read = await request.Body.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }
            total += read;
            if (total > maxBytes)
            {
                return new ReadBodyOutcome(true, Array.Empty<byte>());
            }
            buffer.Write(chunk, 0, read);
        }
        return new ReadBodyOutcome(false, buffer.ToArray());
    }

    public static async Task<IResult> HandleAsync(
        HttpContext context,
        byte[] bodyBytes,
        ReadIdentity baseIdentity,
        ProjectContext project,
        TelemetryEngineOptions options,
        TenantQueryGate gate,
        AnalyticsResultCache cache,
        CancellationToken cancellationToken)
    {
        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(bodyBytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            return RpcError(-32700, "Parse error.", null);
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                return RpcError(-32600, "JSON-RPC batch requests are not supported.", null);
            }
            if (root.ValueKind != JsonValueKind.Object)
            {
                return RpcError(-32600, "Invalid Request: expected a JSON-RPC 2.0 object.", null);
            }

            if (!TryReadRequestId(root, out bool hasId, out JsonElement? requestId))
            {
                return RpcError(-32600, "Invalid Request: 'id' must be a string, integer, or null.", null);
            }

            if (!root.TryGetProperty("jsonrpc", out JsonElement rpcProp)
                || rpcProp.ValueKind != JsonValueKind.String
                || !string.Equals(rpcProp.GetString(), "2.0", StringComparison.Ordinal))
            {
                return RpcError(-32600, "Invalid Request: 'jsonrpc' must be '2.0'.", requestId);
            }

            if (!root.TryGetProperty("method", out JsonElement methodProp)
                || methodProp.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(methodProp.GetString()))
            {
                return RpcError(-32600, "Invalid Request: 'method' must be a non-empty string.", requestId);
            }

            string method = methodProp.GetString()!;
            if (!hasId && method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                return Results.Accepted();
            }

            JsonElement paramsElement = default;
            bool hasParams = root.TryGetProperty("params", out paramsElement)
                && paramsElement.ValueKind != JsonValueKind.Null
                && paramsElement.ValueKind != JsonValueKind.Undefined;

            if (string.Equals(method, "ping", StringComparison.Ordinal))
            {
                return RpcOk(requestId, JsonSerializer.SerializeToElement(new McpPingResult(), TelemetryAotContext.Default.McpPingResult));
            }

            if (string.Equals(method, "initialize", StringComparison.Ordinal))
            {
                string protocolVersion = ProtocolVersion2024;
                if (hasParams)
                {
                    if (paramsElement.ValueKind != JsonValueKind.Object)
                    {
                        return RpcError(-32602, "Invalid params: expected object.", requestId);
                    }
                    if (paramsElement.TryGetProperty("protocolVersion", out JsonElement clientProto)
                        && clientProto.ValueKind == JsonValueKind.String
                        && string.Equals(clientProto.GetString(), ProtocolVersion2025, StringComparison.Ordinal))
                    {
                        protocolVersion = ProtocolVersion2025;
                    }
                }
                McpInitializeResult initResult = new()
                {
                    ProtocolVersion = protocolVersion,
                    Capabilities = new McpCapabilities
                    {
                        Tools = new McpToolsCapability { ListChanged = false },
                    },
                    ServerInfo = new McpServerInfo
                    {
                        Name = "nealytics-mcp",
                        Version = "3.0.0",
                    },
                };
                return RpcOk(requestId, JsonSerializer.SerializeToElement(initResult, TelemetryAotContext.Default.McpInitializeResult));
            }

            if (string.Equals(method, "tools/list", StringComparison.Ordinal))
            {
                IReadOnlyList<McpToolDefinition> tools = BuildAuthorizedTools(context.User, options.ReadScopeClaim, project);
                McpToolsListResult listResult = new() { Tools = tools };
                return RpcOk(requestId, JsonSerializer.SerializeToElement(listResult, TelemetryAotContext.Default.McpToolsListResult));
            }

            if (string.Equals(method, "tools/call", StringComparison.Ordinal))
            {
                return await ExecuteToolCallAsync(
                    context,
                    requestId,
                    hasParams,
                    paramsElement,
                    baseIdentity,
                    project,
                    options,
                    gate,
                    cache,
                    cancellationToken);
            }

            return RpcError(-32601, $"Method not found: '{method}'.", requestId);
        }
    }

    private static async Task<IResult> ExecuteToolCallAsync(
        HttpContext context,
        JsonElement? requestId,
        bool hasParams,
        JsonElement paramsElement,
        ReadIdentity baseIdentity,
        ProjectContext project,
        TelemetryEngineOptions options,
        TenantQueryGate gate,
        AnalyticsResultCache cache,
        CancellationToken cancellationToken)
    {
        if (!hasParams || paramsElement.ValueKind != JsonValueKind.Object)
        {
            return RpcError(-32602, "Invalid params: expected object with 'name'.", requestId);
        }

        if (!paramsElement.TryGetProperty("name", out JsonElement nameProp)
            || nameProp.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(nameProp.GetString()))
        {
            return RpcError(-32602, "Invalid params: 'name' must be a non-empty string.", requestId);
        }

        string toolName = nameProp.GetString()!;
        JsonElement arguments = default;
        if (paramsElement.TryGetProperty("arguments", out JsonElement rawArgs)
            && rawArgs.ValueKind != JsonValueKind.Null
            && rawArgs.ValueKind != JsonValueKind.Undefined)
        {
            if (rawArgs.ValueKind != JsonValueKind.Object)
            {
                return RpcError(-32602, "Invalid params: 'arguments' must be a JSON object.", requestId);
            }
            arguments = rawArgs;
        }
        else
        {
            using JsonDocument emptyDoc = JsonDocument.Parse("{}");
            arguments = emptyDoc.RootElement.Clone();
        }

        if (!IsKnownTool(toolName))
        {
            return RpcError(-32602, $"Unknown tool '{toolName}'.", requestId);
        }

        string explainKind = string.Empty;
        if (string.Equals(toolName, ToolExplainPlan, StringComparison.Ordinal)
            && arguments.TryGetProperty("kind", out JsonElement kindProp)
            && kindProp.ValueKind == JsonValueKind.String)
        {
            explainKind = kindProp.GetString() ?? string.Empty;
        }

        if (!IsToolAuthorized(context.User, options.ReadScopeClaim, toolName, explainKind))
        {
            return RpcError(-32003, "Forbidden: insufficient scope or role for tool.", requestId);
        }

        string queryTenant = context.Request.Query[ReadClaims.TenantParameter].ToString();
        if (!TryResolveEffectiveIdentity(context.User, arguments, baseIdentity, queryTenant, project.TenantAttributes, out ReadIdentity effectiveIdentity, out string requestedTenantArg, out string? tenantError))
        {
            return RpcOk(requestId, JsonSerializer.SerializeToElement(ToolError(tenantError!), TelemetryAotContext.Default.McpCallToolResult));
        }

        string projectKey = BoundProjectKey(effectiveIdentity.ProjectId);
        string? tenantGateKey = ResolveTenantGateKey(context.User, requestedTenantArg);
        if (!gate.TryEnter(projectKey, tenantGateKey, out TenantQueryGate.Lease lease))
        {
            context.Response.Headers.RetryAfter = "1";
            return Results.Json(
                new McpProblemResponse
                {
                    Type = "query_concurrency_exceeded",
                    Title = "Concurrent analytics query limit exceeded for project or tenant.",
                    Status = StatusCodes.Status429TooManyRequests,
                },
                TelemetryAotContext.Default.McpProblemResponse,
                statusCode: StatusCodes.Status429TooManyRequests,
                contentType: "application/problem+json");
        }

        using (lease)
        {
            bool cacheableTool = IsCacheableDataTool(toolName);
            bool bypassCache = ClientBypassesCache(context.Request);
            AnalyticsResultCache.CacheKey cacheKey = default;
            if (cache.Enabled && cacheableTool)
            {
                if (bypassCache)
                {
                    context.Response.Headers["X-Nealytics-Cache"] = "BYPASS";
                }
                else
                {
                    cacheKey = BuildMcpCacheKey(
                        cache, context.User, options.ReadScopeClaim, projectKey, requestedTenantArg, toolName, arguments);
                    if (cache.TryGet(cacheKey, out ReadOnlyMemory<byte> cachedPayload, out _))
                    {
                        McpCallToolResult? cached = JsonSerializer.Deserialize(cachedPayload.Span, TelemetryAotContext.Default.McpCallToolResult);
                        if (cached is not null)
                        {
                            context.Response.Headers["X-Nealytics-Cache"] = "HIT";
                            return RpcOk(requestId, JsonSerializer.SerializeToElement(cached, TelemetryAotContext.Default.McpCallToolResult));
                        }
                    }
                }
            }

            McpCallToolResult callResult;
            try
            {
                callResult = await DispatchToolAsync(
                    context, toolName, arguments, effectiveIdentity, project, options, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                                              && ClickHouseQueryBudgetFault.IsBudgetExceeded(exception))
            {
                callResult = ToolError(BudgetExceededJson);
            }

            if (cache.Enabled && cacheableTool && !bypassCache && !callResult.IsError)
            {
                byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(callResult, TelemetryAotContext.Default.McpCallToolResult);
                if (serialized.Length <= cache.MaxEntryBytes)
                {
                    cache.Store(cacheKey, projectKey, serialized, "application/json; charset=utf-8");
                }
                context.Response.Headers["X-Nealytics-Cache"] = "MISS";
            }

            return RpcOk(requestId, JsonSerializer.SerializeToElement(callResult, TelemetryAotContext.Default.McpCallToolResult));
        }
    }

    private static async Task<McpCallToolResult> DispatchToolAsync(
        HttpContext context,
        string toolName,
        JsonElement arguments,
        ReadIdentity identity,
        ProjectContext project,
        TelemetryEngineOptions options,
        CancellationToken cancellationToken)
    {
        return toolName switch
        {
            ToolDescribeSchema => await ExecuteDescribeSchemaAsync(context, arguments, identity, project, options, cancellationToken),
            ToolQuerySavedReport => await ExecuteSavedReportAsync(context, arguments, identity, project, options, cancellationToken),
            ToolQueryNamedMetric => await ExecuteNamedMetricAsync(context, arguments, identity, project, options, cancellationToken),
            ToolQueryBreakdown => await ExecuteBreakdownAsync(context, arguments, identity, project, options, cancellationToken),
            ToolQueryTimeSeries => await ExecuteTimeSeriesAsync(context, arguments, identity, project, options, cancellationToken),
            ToolQueryFunnel => await ExecuteFunnelAsync(context, arguments, identity, project, options, cancellationToken),
            ToolExplainPlan => ExecuteExplainPlan(context, arguments, identity, project, options),
            _ => ToolError($"Unknown tool '{toolName}'."),
        };
    }

    private static async Task<McpCallToolResult> ExecuteDescribeSchemaAsync(
        HttpContext context,
        JsonElement arguments,
        ReadIdentity identity,
        ProjectContext project,
        TelemetryEngineOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryGetOptionalBool(arguments, "includeLiveCounts", true, out bool includeLiveCounts, out string? argErr))
        {
            return ToolError(argErr!);
        }

        ProjectCatalog catalog = context.RequestServices.GetRequiredService<ProjectCatalog>();
        GetColumnPopulationQuery population = context.RequestServices.GetRequiredService<GetColumnPopulationQuery>();
        GetEventTypesQuery eventTypes = context.RequestServices.GetRequiredService<GetEventTypesQuery>();

        string projectId = identity.ProjectId!;
        string tenantId = identity.TenantId ?? string.Empty;
        TenantSet? tenantSet = identity.TenantSet;

        IReadOnlyDictionary<string, long> counts = new Dictionary<string, long>();
        bool populationAvailable = false;
        IReadOnlyList<SchemaEventType> observed = [];
        bool observedAvailable = false;

        if (includeLiveCounts)
        {
            try
            {
                counts = await population.ExecuteAsync(projectId, tenantId, tenantSet, DateTime.UtcNow, cancellationToken);
                populationAvailable = true;
            }
            catch (Exception)
            {
                populationAvailable = false;
            }

            try
            {
                observed = await eventTypes.ExecuteAsync(projectId, tenantId, tenantSet, DateTime.UtcNow, cancellationToken);
                observedAvailable = true;
            }
            catch (Exception)
            {
                observedAvailable = false;
            }
        }

        long CountFor(string name) => counts.TryGetValue(name, out long value) ? value : 0;

        HashSet<string> declared = new(
            project.Dimensions.Active.Select(dimension => dimension.Name), StringComparer.Ordinal);
        List<SchemaDimension> schemaDimensions = new(project.Dimensions.Active.Count);
        foreach (Dimension dimension in project.Dimensions.Active)
        {
            long nonEmpty = CountFor(dimension.Name);
            schemaDimensions.Add(new SchemaDimension
            {
                Name = dimension.Name,
                Type = dimension.ConfiguredType,
                Groupable = project.Columns.Allowed.Contains(dimension.Name),
                Filterable = project.Columns.Allowed.Contains(dimension.Name),
                NonEmptyCount = nonEmpty,
                Populated = populationAvailable && nonEmpty > 0,
            });
        }

        List<SchemaMeasure> schemaMeasures = new(project.Measures.Active.Count);
        List<string> metrics = ["events", "sessions", "users"];
        foreach (Measure measure in project.Measures.Active)
        {
            IReadOnlyList<string> aggregations = [.. measure.Aggregations.Order(StringComparer.Ordinal)];
            long nonEmpty = CountFor(measure.Name);
            schemaMeasures.Add(new SchemaMeasure
            {
                Name = measure.Name,
                Type = measure.ConfiguredType,
                Aggregations = aggregations,
                Minimum = measure.Minimum,
                Maximum = measure.Maximum,
                NonEmptyCount = nonEmpty,
                Populated = populationAvailable && nonEmpty > 0,
                UnitDimension = measure.UnitDimension,
                ServerOnly = measure.ServerOnly ? true : null,
            });
            foreach (string aggregation in aggregations)
            {
                metrics.Add($"{aggregation}({measure.Name})");
            }
        }

        List<SchemaRollup> schemaRollups = new(project.Rollups.Declared.Count);
        foreach (Rollup rollup in project.Rollups.Declared)
        {
            schemaRollups.Add(SchemaRollup.From(rollup));
        }

        SchemaResponse schema = new()
        {
            CoreColumns = [.. project.Columns.Allowed.Where(name => !declared.Contains(name))],
            Dimensions = schemaDimensions,
            Measures = schemaMeasures,
            Metrics = metrics,
            ProjectId = project.ProjectId,
            ConfigRevision = catalog.Revision,
            NamedMetrics = project.NamedMetrics.Declared,
            EventSegments = project.EventSegments.Declared,
            SavedReports = project.SavedReports.Declared,
            ComputedDimensions = project.ComputedDimensions.Declared,
            Grains = ["event", "session", "user"],
            Rollups = schemaRollups,
            RetentionDays = options.RetentionDays,
            EventTypes = observed,
            EventTypesAvailable = observedAvailable,
            PopulationAvailable = populationAvailable,
            TenantAttributes = project.TenantAttributes.Enabled ? project.Columns.TenantGroupColumns : null,
            TenantSet = tenantSet?.Describe(),
            ActorCohorts = project.ActorCohorts?.Enabled == true ? project.ActorCohorts.Declared : null,
            ReferenceTables = project.ReferenceTables?.Enabled == true ? project.ReferenceTables.Declared : null,
            AliasEventType = string.IsNullOrEmpty(options.AliasEventType) ? null : options.AliasEventType,
        };

        return ToolOk(JsonSerializer.Serialize(schema, TelemetryAotContext.Default.SchemaResponse));
    }

    private static async Task<McpCallToolResult> ExecuteSavedReportAsync(
        HttpContext context,
        JsonElement arguments,
        ReadIdentity identity,
        ProjectContext project,
        TelemetryEngineOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryGetString(arguments, "name", true, out string name, out string? err)
            || !TryGetString(arguments, "from", false, out string from, out err)
            || !TryGetString(arguments, "to", false, out string to, out err)
            || !TryGetString(arguments, "traffic", false, out string traffic, out err)
            || !TryGetStringArray(arguments, "filter", out string[] filters, out err)
            || !TryGetReportParameters(arguments, out Dictionary<string, string[]> reportParams, out err)
            || !TryGetString(arguments, "execution", false, out string execution, out err)
            || !TryGetString(arguments, "accuracy", false, out string accuracy, out err)
            || !TryGetString(arguments, "compare", false, out string compare, out err)
            || !TryGetString(arguments, "cohort", false, out string cohort, out err))
        {
            return ToolError(err!);
        }

        SavedReportRequestResult parsed = SavedReportRequestFactory.Create(
            identity, name, from, to, traffic, filters,
            project.SavedReports, project.NamedMetrics, project.EventSegments, project.Analytics.Value, project.Measures,
            options.DefaultSessionQueryRangeHours, DateTime.UtcNow, reportParams, execution, accuracy, compare,
            project.ActorCohorts, cohort, options.AliasEventType);
        if (parsed.Request is null)
        {
            return ToolError(parsed.Error ?? $"Request rejected with status {parsed.StatusCode}.");
        }

        string? unsupported = SavedReportRequestFactory.UnsupportedParameter(
            reportParams.Keys.Select(key => "param." + key),
            parsed.Request.Definition.Parameters);
        if (unsupported is not null)
        {
            return ToolError(unsupported);
        }

        GetSavedReportQuery query = context.RequestServices.GetRequiredService<GetSavedReportQuery>();
        SavedReportResponse response = await query.ExecuteAsync(parsed.Request, cancellationToken);
        return ToolOk(JsonSerializer.Serialize(response, TelemetryAotContext.Default.SavedReportResponse));
    }

    private static async Task<McpCallToolResult> ExecuteNamedMetricAsync(
        HttpContext context,
        JsonElement arguments,
        ReadIdentity identity,
        ProjectContext project,
        TelemetryEngineOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryGetString(arguments, "name", true, out string name, out string? err)
            || !TryGetString(arguments, "from", false, out string from, out err)
            || !TryGetString(arguments, "to", false, out string to, out err)
            || !TryGetString(arguments, "traffic", false, out string traffic, out err)
            || !TryGetStringArray(arguments, "filter", out string[] filters, out err)
            || !TryGetString(arguments, "segment", false, out string segment, out err)
            || !TryGetString(arguments, "execution", false, out string execution, out err)
            || !TryGetString(arguments, "accuracy", false, out string accuracy, out err)
            || !TryGetString(arguments, "compare", false, out string compare, out err)
            || !TryGetString(arguments, "cohort", false, out string cohort, out err))
        {
            return ToolError(err!);
        }

        NamedMetricRequestResult parsed = NamedMetricRequestFactory.Create(
            identity, name, from, to, traffic, filters,
            project.NamedMetrics, project.Analytics.Value, project.Measures,
            options.DefaultSessionQueryRangeHours, DateTime.UtcNow,
            project.EventSegments, segment, execution: execution, accuracy: accuracy, compare: compare,
            cohorts: project.ActorCohorts, cohort: cohort, aliasEventType: options.AliasEventType);
        if (parsed.Request is null)
        {
            return ToolError(parsed.Error ?? $"Request rejected with status {parsed.StatusCode}.");
        }

        GetNamedMetricQuery query = context.RequestServices.GetRequiredService<GetNamedMetricQuery>();
        NamedMetricResponse response = await query.ExecuteAsync(parsed.Request, cancellationToken);
        return ToolOk(JsonSerializer.Serialize(response, TelemetryAotContext.Default.NamedMetricResponse));
    }

    private static async Task<McpCallToolResult> ExecuteBreakdownAsync(
        HttpContext context,
        JsonElement arguments,
        ReadIdentity identity,
        ProjectContext project,
        TelemetryEngineOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryGetString(arguments, "metric", true, out string metric, out string? err)
            || !TryGetString(arguments, "groupBy", false, out string groupBy, out err)
            || !TryGetString(arguments, "eventType", false, out string eventType, out err)
            || !TryGetStringArray(arguments, "filter", out string[] filters, out err)
            || !TryGetString(arguments, "from", false, out string from, out err)
            || !TryGetString(arguments, "to", false, out string to, out err)
            || !TryGetScalarText(arguments, "limit", out string limit, out err)
            || !TryGetString(arguments, "orderBy", false, out string orderBy, out err)
            || !TryGetString(arguments, "traffic", false, out string traffic, out err)
            || !TryGetScalarText(arguments, "exact", out string exact, out err)
            || !TryGetString(arguments, "mode", false, out string mode, out err)
            || !TryGetString(arguments, "cohort", false, out string cohort, out err))
        {
            return ToolError(err!);
        }

        BreakdownRequestResult parsed = BreakdownRequestFactory.Create(
            identity.ProjectId, identity.TenantId, metric, groupBy, eventType, filters,
            from, to, limit, orderBy, traffic, exact, mode,
            project.Columns, project.Measures, options.MaxQueryLimit, options.DefaultSessionQueryRangeHours,
            DateTime.UtcNow, identity.TenantSet, project.ActorCohorts, cohort, options.AliasEventType);
        if (!parsed.Success)
        {
            return ToolError(parsed.ErrorMessage ?? $"Request rejected with status {parsed.ErrorStatusCode}.");
        }

        GetBreakdownQuery query = context.RequestServices.GetRequiredService<GetBreakdownQuery>();
        BreakdownResponse response = await query.ExecuteAsync(parsed.Request, cancellationToken);
        return ToolOk(JsonSerializer.Serialize(response, TelemetryAotContext.Default.BreakdownResponse));
    }

    private static async Task<McpCallToolResult> ExecuteTimeSeriesAsync(
        HttpContext context,
        JsonElement arguments,
        ReadIdentity identity,
        ProjectContext project,
        TelemetryEngineOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryGetString(arguments, "interval", true, out string interval, out string? err)
            || !TryGetString(arguments, "from", false, out string from, out err)
            || !TryGetString(arguments, "to", false, out string to, out err)
            || !TryGetScalarText(arguments, "limit", out string limit, out err)
            || !TryGetString(arguments, "eventType", false, out string eventType, out err)
            || !TryGetString(arguments, "groupBy", false, out string groupBy, out err)
            || !TryGetString(arguments, "tz", false, out string tz, out err)
            || !TryGetString(arguments, "traffic", false, out string traffic, out err)
            || !TryGetStringArray(arguments, "filter", out string[] filters, out err)
            || !TryGetString(arguments, "compare", false, out string compare, out err)
            || !TryGetString(arguments, "cohort", false, out string cohort, out err))
        {
            return ToolError(err!);
        }

        EventTimeSeriesRequestResult parsed = EventTimeSeriesRequestFactory.Create(
            identity.ProjectId, identity.TenantId, limit, interval, from, to,
            eventType, groupBy, tz, traffic, filters,
            project.Columns, project.Measures, options.MaxQueryLimit, options.DefaultSessionQueryRangeHours,
            DateTime.UtcNow, identity.TenantSet, compare, project.ActorCohorts, cohort, options.AliasEventType);
        if (!parsed.Success)
        {
            return ToolError(parsed.ErrorMessage ?? $"Request rejected with status {parsed.ErrorStatusCode}.");
        }

        GetEventTimeSeriesQuery query = context.RequestServices.GetRequiredService<GetEventTimeSeriesQuery>();
        try
        {
            EventTimeSeriesResponse response = await query.ExecuteAsync(parsed.Request, cancellationToken);
            return ToolOk(JsonSerializer.Serialize(response, TelemetryAotContext.Default.EventTimeSeriesResponse));
        }
        catch (Exception exception) when (ClickHouseArgumentFault.IsUnknownTimeZone(exception))
        {
            return ToolError(
                "'tz' is not a time zone ClickHouse knows. Use an IANA zone name such as Europe/Istanbul.");
        }
    }

    private static async Task<McpCallToolResult> ExecuteFunnelAsync(
        HttpContext context,
        JsonElement arguments,
        ReadIdentity identity,
        ProjectContext project,
        TelemetryEngineOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryGetStringArray(arguments, "steps", out string[] steps, out string? err)
            || !TryGetString(arguments, "grain", false, out string grain, out err)
            || !TryGetString(arguments, "breakdownBy", false, out string breakdownBy, out err)
            || !TryGetScalarText(arguments, "windowSeconds", out string windowSeconds, out err)
            || !TryGetString(arguments, "from", false, out string from, out err)
            || !TryGetString(arguments, "to", false, out string to, out err)
            || !TryGetScalarText(arguments, "limit", out string limit, out err)
            || !TryGetString(arguments, "cohort", false, out string cohort, out err))
        {
            return ToolError(err!);
        }

        if (steps.Length == 0)
        {
            return ToolError("'steps' argument is required.");
        }

        FunnelRequestResult parsed = FunnelRequestFactory.Create(
            identity.ProjectId, identity.TenantId, steps, grain, breakdownBy, windowSeconds,
            from, to, limit, project.Columns, project.Measures, options.MaxQueryLimit,
            options.DefaultSessionQueryRangeHours, DateTime.UtcNow, identity.TenantSet,
            options.AliasEventType, project.ActorCohorts, cohort);
        if (!parsed.Success)
        {
            return ToolError(parsed.ErrorMessage ?? $"Request rejected with status {parsed.ErrorStatusCode}.");
        }

        GetFunnelQuery query = context.RequestServices.GetRequiredService<GetFunnelQuery>();
        FunnelResponse response = await query.ExecuteAsync(parsed.Request, cancellationToken);
        return ToolOk(JsonSerializer.Serialize(response, TelemetryAotContext.Default.FunnelResponse));
    }

    private static McpCallToolResult ExecuteExplainPlan(
        HttpContext context,
        JsonElement arguments,
        ReadIdentity identity,
        ProjectContext project,
        TelemetryEngineOptions options)
    {
        if (!TryGetString(arguments, "kind", true, out string kind, out string? err)
            || !TryGetString(arguments, "name", true, out string name, out err)
            || !TryGetString(arguments, "from", false, out string from, out err)
            || !TryGetString(arguments, "to", false, out string to, out err)
            || !TryGetString(arguments, "traffic", false, out string traffic, out err)
            || !TryGetStringArray(arguments, "filter", out string[] filters, out err)
            || !TryGetString(arguments, "execution", false, out string execution, out err)
            || !TryGetString(arguments, "accuracy", false, out string accuracy, out err)
            || !TryGetString(arguments, "compare", false, out string compare, out err)
            || !TryGetString(arguments, "cohort", false, out string cohort, out err))
        {
            return ToolError(err!);
        }

        AnalyticsPlanner planner = context.RequestServices.GetRequiredService<AnalyticsPlanner>();
        if (string.Equals(kind, "metric", StringComparison.Ordinal))
        {
            if (!TryGetString(arguments, "segment", false, out string segment, out err))
            {
                return ToolError(err!);
            }
            NamedMetricRequestResult parsedMetric = NamedMetricRequestFactory.Create(
                identity, name, from, to, traffic, filters,
                project.NamedMetrics, project.Analytics.Value, project.Measures,
                options.DefaultSessionQueryRangeHours, DateTime.UtcNow,
                project.EventSegments, segment, execution: execution, accuracy: accuracy, compare: compare,
                cohorts: project.ActorCohorts, cohort: cohort, aliasEventType: options.AliasEventType);
            if (parsedMetric.Request is null)
            {
                return ToolError(parsedMetric.Error ?? $"Request rejected with status {parsedMetric.StatusCode}.");
            }
            NamedMetricRequest request = parsedMetric.Request;
            MetricProjection projection = new([request.Definition]);
            AnalyticsPlan plan = planner.Select(projection.Components, request.Scope, null, request.Execution, explain: true);
            AnalyticsPlanResponse response = new()
            {
                Name = request.Definition.Name,
                Version = request.Definition.Version,
                Accuracy = request.Definition.Accuracy,
                Source = plan.Source,
                SelectedRollup = plan.Rollup?.Name,
                Slices = plan.Slices,
                Candidates = plan.Candidates,
            };
            return ToolOk(JsonSerializer.Serialize(response, TelemetryAotContext.Default.AnalyticsPlanResponse));
        }

        if (string.Equals(kind, "report", StringComparison.Ordinal))
        {
            if (!TryGetReportParameters(arguments, out Dictionary<string, string[]> reportParams, out err))
            {
                return ToolError(err!);
            }
            SavedReportRequestResult parsedReport = SavedReportRequestFactory.Create(
                identity, name, from, to, traffic, filters,
                project.SavedReports, project.NamedMetrics, project.EventSegments, project.Analytics.Value, project.Measures,
                options.DefaultSessionQueryRangeHours, DateTime.UtcNow, reportParams, execution, accuracy, compare,
                project.ActorCohorts, cohort, options.AliasEventType);
            if (parsedReport.Request is null)
            {
                return ToolError(parsedReport.Error ?? $"Request rejected with status {parsedReport.StatusCode}.");
            }
            string? unsupported = SavedReportRequestFactory.UnsupportedParameter(
                reportParams.Keys.Select(key => "param." + key),
                parsedReport.Request.Definition.Parameters);
            if (unsupported is not null)
            {
                return ToolError(unsupported);
            }
            SavedReportRequest request = parsedReport.Request;
            MetricProjection projection = new(request.Definition.Fields.Select(field => field.Definition));
            AnalyticsPlan plan = planner.Select(projection.Components, request.Scope, request.Definition, request.Execution, explain: true);
            AnalyticsPlanResponse response = new()
            {
                Name = request.Definition.Name,
                Version = request.Definition.Version,
                Accuracy = AnalyticsExecution.Accuracy(request.Definition.Fields.Select(field => field.Definition)),
                Source = plan.Source,
                SelectedRollup = plan.Rollup?.Name,
                Slices = plan.Slices,
                Candidates = plan.Candidates,
            };
            return ToolOk(JsonSerializer.Serialize(response, TelemetryAotContext.Default.AnalyticsPlanResponse));
        }

        return ToolError("Parameter 'kind' must be 'metric' or 'report'.");
    }

    internal static IReadOnlyList<McpToolDefinition> BuildAuthorizedTools(
        ClaimsPrincipal user,
        string readScopeClaim,
        ProjectContext project)
    {
        List<McpToolDefinition> list = [];
        string[] metricNames = project.NamedMetrics.Declared.Select(m => m.Name).ToArray();
        string[] reportNames = project.SavedReports.Declared.Select(r => r.Name).ToArray();
        string[] segmentNames = project.EventSegments.Declared.Select(s => s.Name).ToArray();
        string[] cohortNames = project.ActorCohorts is { Enabled: true }
            ? project.ActorCohorts.Declared.Select(c => c.Name).ToArray()
            : [];
        string[] dimensions = project.Columns.Allowed.ToArray();
        string[] breakdownMetrics = BuildBreakdownMetricHints(project);

        if (HasScope(user, readScopeClaim, "schema"))
        {
            list.Add(new McpToolDefinition
            {
                Name = ToolDescribeSchema,
                Description = "Describe the active project schema: core columns, declared dimensions, measures, named metrics, segments, cohorts, reference tables, rollups, saved reports, and live event counts.",
                InputSchema = BuildToolSchema(writer =>
                {
                    WriteBoolProperty(writer, "includeLiveCounts", "Query live ClickHouse event type and non-empty column counts.");
                    WriteStringProperty(writer, "tenant", "Optional tenant identifier narrowing for tenant_set tokens.");
                }, []),
            });
        }

        if (HasScope(user, readScopeClaim, "reports"))
        {
            list.Add(new McpToolDefinition
            {
                Name = ToolQuerySavedReport,
                Description = "Execute a declared saved analytics report for the scoped project and tenant.",
                InputSchema = BuildToolSchema(writer =>
                {
                    WriteStringProperty(writer, "name", "Declared saved report name.", reportNames);
                    WriteCommonQueryProperties(writer, cohortNames);
                    writer.WriteStartObject("params");
                    writer.WriteString("type", "object");
                    writer.WriteString("description", "Declared report parameter overrides keyed by parameter name.");
                    writer.WriteEndObject();
                    WriteComparisonExecutionProperties(writer);
                }, ["name"]),
            });
        }

        if (HasScope(user, readScopeClaim, "metrics"))
        {
            list.Add(new McpToolDefinition
            {
                Name = ToolQueryNamedMetric,
                Description = "Evaluate a declared named metric over the requested UTC window.",
                InputSchema = BuildToolSchema(writer =>
                {
                    WriteStringProperty(writer, "name", "Declared named metric name.", metricNames);
                    WriteStringProperty(writer, "segment", "Optional declared event segment.", segmentNames);
                    WriteCommonQueryProperties(writer, cohortNames);
                    WriteComparisonExecutionProperties(writer);
                }, ["name"]),
            });
        }

        if (HasScope(user, readScopeClaim, "breakdown"))
        {
            list.Add(new McpToolDefinition
            {
                Name = ToolQueryBreakdown,
                Description = "Group an analytics metric by a single dimension column or ref.<table>.<attribute>.",
                InputSchema = BuildToolSchema(writer =>
                {
                    WriteStringProperty(writer, "metric", "Metric identifier (events, sessions, users, or agg(measure)).", breakdownMetrics);
                    WriteStringProperty(writer, "groupBy", "Column, computed dimension, tenant attribute, or ref.<table>.<attribute>.", dimensions);
                    WriteStringProperty(writer, "eventType", "Optional event_type filter.");
                    WriteStringProperty(writer, "limit", "Maximum rows returned (integer or numeric string).");
                    WriteStringProperty(writer, "orderBy", "Sort direction or field (value_desc, value_asc, key_asc, key_desc).");
                    WriteStringProperty(writer, "exact", "Set true for exact distinct counts instead of sketches.");
                    WriteStringProperty(writer, "mode", "Execution mode hint (auto, exact, fast).");
                    WriteCommonQueryProperties(writer, cohortNames);
                }, ["metric"]),
            });
        }

        if (HasScope(user, readScopeClaim, "timeseries"))
        {
            list.Add(new McpToolDefinition
            {
                Name = ToolQueryTimeSeries,
                Description = "Compute bucketed event time series counts over the requested interval and timezone.",
                InputSchema = BuildToolSchema(writer =>
                {
                    WriteStringProperty(writer, "interval", "Bucket interval (minute, five_minutes, hour, day, week, month).", ["minute", "five_minutes", "hour", "day", "week", "month"]);
                    WriteStringProperty(writer, "eventType", "Optional event_type filter.");
                    WriteStringProperty(writer, "groupBy", "Optional breakdown column.", dimensions);
                    WriteStringProperty(writer, "tz", "IANA time zone identifier (for example UTC or Europe/Istanbul).");
                    WriteStringProperty(writer, "limit", "Maximum series groups.");
                    WriteStringProperty(writer, "compare", "Optional period comparison (previous_period, previous_week, previous_year).");
                    WriteCommonQueryProperties(writer, cohortNames);
                }, ["interval"]),
            });
        }

        if (HasScope(user, readScopeClaim, "funnel"))
        {
            list.Add(new McpToolDefinition
            {
                Name = ToolQueryFunnel,
                Description = "Evaluate ordered step conversion funnel counts within a conversion window.",
                InputSchema = BuildToolSchema(writer =>
                {
                    WriteStringArrayProperty(writer, "steps", "Ordered list of event_type step names (at least 2).");
                    WriteStringProperty(writer, "grain", "Actor grain (sessions, users, identities).", ["sessions", "users", "identities"]);
                    WriteStringProperty(writer, "breakdownBy", "Optional breakdown column at entry step.", dimensions);
                    WriteStringProperty(writer, "windowSeconds", "Conversion window in seconds.");
                    WriteStringProperty(writer, "limit", "Maximum breakdown rows.");
                    WriteCommonQueryProperties(writer, cohortNames);
                }, ["steps"]),
            });
        }

        if (user.HasClaim("role", "admin")
            && HasScope(user, readScopeClaim, "plans")
            && (HasScope(user, readScopeClaim, "metrics") || HasScope(user, readScopeClaim, "reports")))
        {
            list.Add(new McpToolDefinition
            {
                Name = ToolExplainPlan,
                Description = "Inspect the hybrid rollup/raw query execution plan for a named metric or saved report without scanning ClickHouse rows.",
                InputSchema = BuildToolSchema(writer =>
                {
                    WriteStringProperty(writer, "kind", "Target definition kind (metric or report).", ["metric", "report"]);
                    WriteStringProperty(writer, "name", "Declared named metric or saved report name.");
                    WriteStringProperty(writer, "segment", "Optional segment when kind is metric.", segmentNames);
                    WriteCommonQueryProperties(writer, cohortNames);
                    WriteComparisonExecutionProperties(writer);
                    writer.WriteStartObject("params");
                    writer.WriteString("type", "object");
                    writer.WriteString("description", "Declared report parameter overrides when kind is report.");
                    writer.WriteEndObject();
                }, ["kind", "name"]),
            });
        }

        return list;
    }

    private static bool IsKnownTool(string toolName) => toolName is
        ToolDescribeSchema
        or ToolQuerySavedReport
        or ToolQueryNamedMetric
        or ToolQueryBreakdown
        or ToolQueryTimeSeries
        or ToolQueryFunnel
        or ToolExplainPlan;

    private static bool IsCacheableDataTool(string toolName) => toolName is
        ToolQuerySavedReport
        or ToolQueryNamedMetric
        or ToolQueryBreakdown
        or ToolQueryTimeSeries
        or ToolQueryFunnel;

    internal static bool IsToolAuthorized(
        ClaimsPrincipal user,
        string readScopeClaim,
        string toolName,
        string? explainKind = null)
    {
        return toolName switch
        {
            ToolDescribeSchema => HasScope(user, readScopeClaim, "schema"),
            ToolQuerySavedReport => HasScope(user, readScopeClaim, "reports"),
            ToolQueryNamedMetric => HasScope(user, readScopeClaim, "metrics"),
            ToolQueryBreakdown => HasScope(user, readScopeClaim, "breakdown"),
            ToolQueryTimeSeries => HasScope(user, readScopeClaim, "timeseries"),
            ToolQueryFunnel => HasScope(user, readScopeClaim, "funnel"),
            ToolExplainPlan => IsExplainAuthorized(user, readScopeClaim, explainKind),
            _ => false,
        };
    }

    private static bool IsExplainAuthorized(ClaimsPrincipal user, string readScopeClaim, string? explainKind)
    {
        if (!user.HasClaim("role", "admin") || !HasScope(user, readScopeClaim, "plans"))
        {
            return false;
        }
        if (string.Equals(explainKind, "report", StringComparison.Ordinal))
        {
            return HasScope(user, readScopeClaim, "reports");
        }
        if (string.Equals(explainKind, "metric", StringComparison.Ordinal))
        {
            return HasScope(user, readScopeClaim, "metrics");
        }
        return HasScope(user, readScopeClaim, "metrics") || HasScope(user, readScopeClaim, "reports");
    }

    private static bool HasScope(ClaimsPrincipal user, string readScopeClaim, string requiredScope) =>
        string.IsNullOrEmpty(readScopeClaim) || ReadScopeFilter.Grants(user, readScopeClaim, requiredScope);

    private static bool TryResolveEffectiveIdentity(
        ClaimsPrincipal user,
        JsonElement arguments,
        ReadIdentity baseIdentity,
        string queryTenant,
        TenantAttributeRegistry tenantAttributes,
        out ReadIdentity effectiveIdentity,
        out string requestedTenantArg,
        out string? error)
    {
        effectiveIdentity = baseIdentity;
        requestedTenantArg = string.IsNullOrEmpty(baseIdentity.TenantId) ? queryTenant : string.Empty;
        error = null;

        if (!arguments.TryGetProperty("tenant", out JsonElement tenantProp)
            || tenantProp.ValueKind == JsonValueKind.Null
            || tenantProp.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }

        if (tenantProp.ValueKind != JsonValueKind.String)
        {
            error = "Argument 'tenant' must be a string.";
            return false;
        }

        string candidate = tenantProp.GetString() ?? string.Empty;
        if (!string.IsNullOrEmpty(baseIdentity.TenantId))
        {
            if (candidate.Length > 0 && !string.Equals(candidate, baseIdentity.TenantId, StringComparison.Ordinal))
            {
                error = "Tenant override is forbidden for single-tenant credentials.";
                return false;
            }
            return true;
        }

        requestedTenantArg = candidate;
        ReadIdentity narrowed = ReadClaims.Resolve(user, candidate, tenantAttributes);
        if (narrowed.Rejected)
        {
            error = narrowed.ErrorMessage ?? "Requested tenant narrowing is forbidden for this tenant_set token.";
            return false;
        }
        effectiveIdentity = narrowed;
        return true;
    }

    private static AnalyticsResultCache.CacheKey BuildMcpCacheKey(
        AnalyticsResultCache cache,
        ClaimsPrincipal user,
        string readScopeClaim,
        string projectKey,
        string requestedTenantArg,
        string toolName,
        JsonElement arguments)
    {
        string? tenantClaim = user.FindFirst(ReadClaims.TenantClaim)?.Value;
        string? tenantSetClaim = user.FindFirst(ReadClaims.TenantSetClaim)?.Value;
        string[] readScopes = ExtractReadScopes(user, readScopeClaim);
        List<KeyValuePair<string, string[]>> sortedParams = [];
        AppendCanonicalArguments(sortedParams, string.Empty, arguments);
        sortedParams.Sort(static (left, right) => string.CompareOrdinal(left.Key, right.Key));
        return cache.ComputeKey(
            projectKey,
            tenantClaim,
            tenantSetClaim,
            requestedTenantArg,
            readScopes,
            "/api/v1/mcp/" + toolName,
            sortedParams);
    }

    private static void AppendCanonicalArguments(
        List<KeyValuePair<string, string[]>> target,
        string prefix,
        JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            string key = string.IsNullOrEmpty(prefix) ? prop.Name : prefix + "." + prop.Name;
            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.Object:
                    AppendCanonicalArguments(target, key, prop.Value);
                    break;
                case JsonValueKind.Array:
                    List<string> items = [];
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        items.Add(item.ToString());
                    }
                    target.Add(new KeyValuePair<string, string[]>(key, items.ToArray()));
                    break;
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    break;
                default:
                    target.Add(new KeyValuePair<string, string[]>(key, [prop.Value.ToString()]));
                    break;
            }
        }
    }

    private static string[] ExtractReadScopes(ClaimsPrincipal user, string readScopeClaim)
    {
        if (string.IsNullOrEmpty(readScopeClaim))
        {
            return Array.Empty<string>();
        }
        List<string> scopes = [];
        foreach (Claim claim in user.FindAll(readScopeClaim))
        {
            foreach (string token in claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                scopes.Add(token);
            }
        }
        scopes.Sort(StringComparer.Ordinal);
        return scopes.ToArray();
    }

    private static string BoundProjectKey(string? projectId) =>
        string.IsNullOrWhiteSpace(projectId) || projectId.Length > ReadClaims.MaxFieldLength
            ? "default"
            : projectId;

    private static string? ResolveTenantGateKey(ClaimsPrincipal user, string requestedTenant)
    {
        string? tenantId = user.FindFirst(ReadClaims.TenantClaim)?.Value;
        if (!string.IsNullOrEmpty(tenantId) && tenantId.Length <= ReadClaims.MaxFieldLength)
        {
            return tenantId;
        }
        if (!string.IsNullOrEmpty(requestedTenant) && requestedTenant.Length <= ReadClaims.MaxFieldLength)
        {
            return requestedTenant;
        }
        string? tenantSet = user.FindFirst(ReadClaims.TenantSetClaim)?.Value;
        if (!string.IsNullOrEmpty(tenantSet) && tenantSet.Length <= ReadClaims.MaxFieldLength + 64)
        {
            return tenantSet;
        }
        return null;
    }

    private static bool ClientBypassesCache(HttpRequest request)
    {
        string header = request.Headers.CacheControl.ToString();
        return header.Contains("no-cache", StringComparison.OrdinalIgnoreCase)
            || header.Contains("no-store", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadRequestId(JsonElement root, out bool hasId, out JsonElement? requestId)
    {
        hasId = root.TryGetProperty("id", out JsonElement idProp);
        if (!hasId)
        {
            requestId = null;
            return true;
        }
        if (idProp.ValueKind is JsonValueKind.String or JsonValueKind.Null)
        {
            requestId = idProp.Clone();
            return true;
        }
        if (idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out _))
        {
            requestId = idProp.Clone();
            return true;
        }
        requestId = null;
        return false;
    }

    private static IResult RpcOk(JsonElement? id, JsonElement result) => Results.Json(
        new McpJsonRpcResponse
        {
            Jsonrpc = "2.0",
            Id = id,
            Result = result,
        },
        TelemetryAotContext.Default.McpJsonRpcResponse,
        statusCode: StatusCodes.Status200OK);

    private static IResult RpcError(int code, string message, JsonElement? id) => Results.Json(
        new McpJsonRpcResponse
        {
            Jsonrpc = "2.0",
            Id = id,
            Error = new McpJsonRpcError
            {
                Code = code,
                Message = message,
            },
        },
        TelemetryAotContext.Default.McpJsonRpcResponse,
        statusCode: StatusCodes.Status200OK);

    private static McpCallToolResult ToolOk(string text) => new()
    {
        IsError = false,
        Content = [new McpContentBlock { Type = "text", Text = text }],
    };

    private static McpCallToolResult ToolError(string message) => new()
    {
        IsError = true,
        Content = [new McpContentBlock { Type = "text", Text = message }],
    };

    private static bool TryGetString(
        JsonElement arguments, string name, bool required, out string value, out string? error)
    {
        value = string.Empty;
        error = null;
        if (!arguments.TryGetProperty(name, out JsonElement prop)
            || prop.ValueKind == JsonValueKind.Null
            || prop.ValueKind == JsonValueKind.Undefined)
        {
            if (required)
            {
                error = $"Missing required string argument '{name}'.";
                return false;
            }
            return true;
        }
        if (prop.ValueKind != JsonValueKind.String)
        {
            error = $"Argument '{name}' must be a string.";
            return false;
        }
        value = prop.GetString() ?? string.Empty;
        if (required && string.IsNullOrWhiteSpace(value))
        {
            error = $"Argument '{name}' must not be empty.";
            return false;
        }
        return true;
    }

    private static bool TryGetOptionalBool(
        JsonElement arguments, string name, bool defaultValue, out bool value, out string? error)
    {
        value = defaultValue;
        error = null;
        if (!arguments.TryGetProperty(name, out JsonElement prop)
            || prop.ValueKind == JsonValueKind.Null
            || prop.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }
        if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            return true;
        }
        error = $"Argument '{name}' must be a boolean.";
        return false;
    }

    private static bool TryGetScalarText(
        JsonElement arguments, string name, out string value, out string? error)
    {
        value = string.Empty;
        error = null;
        if (!arguments.TryGetProperty(name, out JsonElement prop)
            || prop.ValueKind == JsonValueKind.Null
            || prop.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }
        switch (prop.ValueKind)
        {
            case JsonValueKind.String:
                value = prop.GetString() ?? string.Empty;
                return true;
            case JsonValueKind.Number:
                value = prop.GetRawText();
                return true;
            case JsonValueKind.True:
                value = "true";
                return true;
            case JsonValueKind.False:
                value = "false";
                return true;
            default:
                error = $"Argument '{name}' must be a scalar value.";
                return false;
        }
    }

    private static bool TryGetStringArray(
        JsonElement arguments, string name, out string[] values, out string? error)
    {
        values = Array.Empty<string>();
        error = null;
        if (!arguments.TryGetProperty(name, out JsonElement prop)
            || prop.ValueKind == JsonValueKind.Null
            || prop.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }
        if (prop.ValueKind != JsonValueKind.Array)
        {
            error = $"Argument '{name}' must be an array of strings.";
            return false;
        }
        List<string> list = [];
        foreach (JsonElement item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = $"All elements in '{name}' must be strings.";
                return false;
            }
            list.Add(item.GetString() ?? string.Empty);
        }
        values = list.ToArray();
        return true;
    }

    private static bool TryGetReportParameters(
        JsonElement arguments,
        out Dictionary<string, string[]> reportParams,
        out string? error)
    {
        reportParams = new Dictionary<string, string[]>(StringComparer.Ordinal);
        error = null;
        if (!arguments.TryGetProperty("params", out JsonElement prop)
            || prop.ValueKind == JsonValueKind.Null
            || prop.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }
        if (prop.ValueKind != JsonValueKind.Object)
        {
            error = "Argument 'params' must be a JSON object.";
            return false;
        }
        foreach (JsonProperty entry in prop.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.Array)
            {
                List<string> items = [];
                foreach (JsonElement item in entry.Value.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        error = $"Report parameter '{entry.Name}' array elements must be scalars.";
                        return false;
                    }
                    items.Add(item.ToString());
                }
                reportParams[entry.Name] = items.ToArray();
            }
            else if (entry.Value.ValueKind is JsonValueKind.Object)
            {
                error = $"Report parameter '{entry.Name}' must be a scalar or array of scalars.";
                return false;
            }
            else if (entry.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                reportParams[entry.Name] = [entry.Value.ToString()];
            }
        }
        return true;
    }

    private static string[] BuildBreakdownMetricHints(ProjectContext project)
    {
        List<string> hints = ["events", "sessions", "users"];
        foreach (Measure measure in project.Measures.Active)
        {
            foreach (string agg in measure.Aggregations.Order(StringComparer.Ordinal))
            {
                hints.Add($"{agg}({measure.Name})");
            }
        }
        return hints.ToArray();
    }

    private static JsonElement BuildToolSchema(Action<Utf8JsonWriter> writeProperties, string[] required)
    {
        using MemoryStream stream = new(512);
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WriteBoolean("additionalProperties", false);
            writer.WriteStartObject("properties");
            writeProperties(writer);
            writer.WriteEndObject();
            if (required.Length != 0)
            {
                writer.WriteStartArray("required");
                foreach (string name in required)
                {
                    writer.WriteStringValue(name);
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        using JsonDocument parsed = JsonDocument.Parse(stream.ToArray());
        return parsed.RootElement.Clone();
    }

    private static void WriteCommonQueryProperties(Utf8JsonWriter writer, string[] cohortNames)
    {
        WriteStringProperty(writer, "from", "UTC ISO-8601 inclusive start timestamp.");
        WriteStringProperty(writer, "to", "UTC ISO-8601 exclusive end timestamp.");
        WriteStringProperty(writer, "traffic", "Traffic class filter.");
        WriteStringArrayProperty(writer, "filter", "Dimension, reference, or measure filters (for example channel:eq:web).");
        WriteStringProperty(writer, "cohort", "Optional declared actor cohort name.", cohortNames);
        WriteStringProperty(writer, "tenant", "Optional tenant narrowing (permitted for tenant_set tokens only).");
    }

    private static void WriteComparisonExecutionProperties(Utf8JsonWriter writer)
    {
        WriteStringProperty(writer, "execution", "Execution mode hint (auto, exact, fast).", ["auto", "exact", "fast"]);
        WriteStringProperty(writer, "accuracy", "Accuracy target (exact, approximate).", ["exact", "approximate"]);
        WriteStringProperty(writer, "compare", "Period comparison mode.", ["previous_period", "previous_week", "previous_year"]);
    }

    private static void WriteStringProperty(
        Utf8JsonWriter writer, string name, string description, string[]? allowed = null)
    {
        writer.WriteStartObject(name);
        writer.WriteString("type", "string");
        writer.WriteString("description", description);
        if (allowed is { Length: > 0 })
        {
            writer.WriteStartArray("enum");
            foreach (string value in allowed)
            {
                writer.WriteStringValue(value);
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static void WriteBoolProperty(Utf8JsonWriter writer, string name, string description)
    {
        writer.WriteStartObject(name);
        writer.WriteString("type", "boolean");
        writer.WriteString("description", description);
        writer.WriteEndObject();
    }

    private static void WriteStringArrayProperty(Utf8JsonWriter writer, string name, string description)
    {
        writer.WriteStartObject(name);
        writer.WriteString("type", "array");
        writer.WriteString("description", description);
        writer.WriteStartObject("items");
        writer.WriteString("type", "string");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
