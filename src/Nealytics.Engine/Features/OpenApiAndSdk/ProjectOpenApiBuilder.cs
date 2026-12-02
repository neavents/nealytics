namespace Nealytics.Engine.Features.OpenApiAndSdk;

using System;
using System.Collections.Generic;
using System.Linq;
using Nealytics.Engine.Infrastructure.Configuration;

internal static class ProjectOpenApiBuilder
{
    public static OpenApiDocumentResponse Build(
        ProjectContext project,
        TelemetryEngineOptions options,
        long configRevision = 1)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);

        string projectLabel = string.IsNullOrEmpty(project.ProjectId) ? "default" : project.ProjectId;
        HashSet<string> usedOperationIds = new(StringComparer.Ordinal);
        Dictionary<string, OpenApiSchema> schemas = BuildComponentSchemas(project);
        Dictionary<string, OpenApiPathItem> paths = BuildPaths(project, options, usedOperationIds);

        return new OpenApiDocumentResponse
        {
            Openapi = "3.1.0",
            Info = new OpenApiInfo
            {
                Title = "Nealytics Engine Project API (" + projectLabel + ")",
                Version = "1.0.0",
                Description = "Declarative ingestion and analytics contract scoped strictly to project '" + projectLabel + "'.",
                ProjectId = projectLabel,
                ConfigRevision = configRevision,
            },
            Paths = paths,
            Components = new OpenApiComponents
            {
                Schemas = schemas,
                SecuritySchemes = new Dictionary<string, OpenApiSecurityScheme>(StringComparer.Ordinal)
                {
                    ["BearerReadJwt"] = new() { Type = "http", Scheme = "bearer", BearerFormat = "JWT" },
                    ["ProjectWriteKeyHeader"] = new() { Type = "apiKey", In = "header", Name = "X-Project-Key" },
                    ["ProjectBeaconKeyQuery"] = new() { Type = "apiKey", In = "query", Name = "k" },
                },
            },
        };
    }

    private static Dictionary<string, OpenApiSchema> BuildComponentSchemas(ProjectContext project)
    {
        Dictionary<string, OpenApiSchema> dimProps = new(StringComparer.Ordinal);
        foreach (Dimension dimension in project.Dimensions.Active.OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            dimProps[dimension.Name] = BuildDimensionSchema(dimension);
        }

        Dictionary<string, OpenApiSchema> measureProps = new(StringComparer.Ordinal);
        foreach (Measure measure in project.Measures.Active.OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            measureProps[measure.Name] = BuildMeasureSchema(measure);
        }

        Dictionary<string, OpenApiSchema> clientMeasureProps = new(StringComparer.Ordinal);
        foreach (Measure measure in project.Measures.Active.Where(item => !item.ServerOnly).OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            clientMeasureProps[measure.Name] = BuildMeasureSchema(measure);
        }

        Dictionary<string, OpenApiSchema> trackProps = new(StringComparer.Ordinal)
        {
            ["eventId"] = new() { Type = "string", Format = "uuid" },
            ["projectId"] = new() { Type = "string" },
            ["tenantId"] = new() { Type = "string" },
            ["sessionId"] = new() { Type = "string" },
            ["userId"] = new() { Type = "string" },
            ["eventType"] = new() { Type = "string" },
            ["objectId"] = new() { Type = "string" },
            ["timestamp"] = new() { Type = "string", Format = "date-time" },
            ["seq"] = new() { Type = "integer", Minimum = 0 },
            ["trafficClass"] = new() { Type = "string" },
            ["pagePath"] = new() { Type = "string" },
            ["referrer"] = new() { Type = "string" },
            ["dimensions"] = new() { Type = "object", Properties = dimProps, AdditionalProperties = new OpenApiSchema { Type = "string" } },
            ["measures"] = new() { Type = "object", Properties = measureProps, AdditionalProperties = new OpenApiSchema { Type = "string" } },
        };

        Dictionary<string, OpenApiSchema> beaconProps = new(trackProps, StringComparer.Ordinal)
        {
            ["measures"] = new OpenApiSchema
            {
                Type = "object",
                Properties = clientMeasureProps,
                AdditionalProperties = new OpenApiSchema { Type = "string" },
            },
        };

        return new Dictionary<string, OpenApiSchema>(StringComparer.Ordinal)
        {
            ["ProjectDimensions"] = new() { Type = "object", Properties = dimProps },
            ["ProjectMeasures"] = new() { Type = "object", Properties = measureProps },
            ["GlobalTelemetryPayload"] = new()
            {
                Type = "object",
                Properties = trackProps,
                Required = ["tenantId", "sessionId", "eventType"],
            },
            ["BeaconTelemetryPayload"] = new()
            {
                Type = "object",
                Properties = beaconProps,
                Required = ["tenantId", "sessionId", "eventType"],
            },
            ["NamedMetricResponse"] = new() { Type = "object" },
            ["SavedReportResponse"] = new() { Type = "object" },
            ["BreakdownResponse"] = new() { Type = "object" },
            ["EventTimeSeriesResponse"] = new() { Type = "object" },
            ["FunnelResponse"] = new() { Type = "object" },
            ["SchemaResponse"] = new() { Type = "object" },
            ["ReferenceTableUpsertPayload"] = new() { Type = "object" },
            ["ReferenceTableUpsertResponse"] = new() { Type = "object" },
        };
    }

    private static Dictionary<string, OpenApiPathItem> BuildPaths(
        ProjectContext project,
        TelemetryEngineOptions options,
        HashSet<string> usedOperationIds)
    {
        List<string> groupColumns = project.Analytics.Value.Allowed.OrderBy(item => item, StringComparer.Ordinal).ToList();
        List<string> metricChoices = BuildMetricChoices(project);
        List<string> segmentChoices = project.EventSegments.Declared.Select(item => item.Name).OrderBy(item => item, StringComparer.Ordinal).ToList();
        List<string> namedMetricChoices = project.NamedMetrics.Declared.Select(item => item.Name).OrderBy(item => item, StringComparer.Ordinal).ToList();
        List<string> reportChoices = project.SavedReports.Declared.Select(item => item.Name).OrderBy(item => item, StringComparer.Ordinal).ToList();
        List<string> cohortChoices = project.ActorCohorts?.Declared.Select(item => item.Name).OrderBy(item => item, StringComparer.Ordinal).ToList() ?? [];

        List<Dictionary<string, List<string>>> writeSec = [new() { ["ProjectWriteKeyHeader"] = [] }];
        List<Dictionary<string, List<string>>> beaconSec = [new() { ["ProjectBeaconKeyQuery"] = [] }];
        List<Dictionary<string, List<string>>> readSec = [new() { ["BearerReadJwt"] = [] }];

        SortedDictionary<string, OpenApiPathItem> paths = new(StringComparer.Ordinal)
        {
            ["/api/v1/telemetry/track"] = new OpenApiPathItem
            {
                Post = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "TrackEvent"),
                    Summary = "Ingest a single validated telemetry event",
                    Tags = ["Ingestion"],
                    Security = writeSec,
                    RequestBody = new OpenApiRequestBody
                    {
                        Required = true,
                        Content = JsonContent("#/components/schemas/GlobalTelemetryPayload"),
                    },
                    Responses = new Dictionary<string, OpenApiResponseSpec>(StringComparer.Ordinal)
                    {
                        ["202"] = new() { Description = "Accepted into durable WAL" },
                        ["400"] = new() { Description = "Rejected payload" },
                        ["401"] = new() { Description = "Invalid or missing project key" },
                    },
                },
            },
            ["/api/v1/telemetry/beacon"] = new OpenApiPathItem
            {
                Post = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "TrackBeaconBatch"),
                    Summary = "Ingest a browser beacon event array",
                    Tags = ["Ingestion"],
                    Security = beaconSec,
                    RequestBody = new OpenApiRequestBody
                    {
                        Required = true,
                        Content = new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal)
                        {
                            ["application/json"] = new()
                            {
                                Schema = new OpenApiSchema
                                {
                                    Type = "array",
                                    Items = new OpenApiSchema { Ref = "#/components/schemas/BeaconTelemetryPayload" },
                                },
                            },
                        },
                    },
                    Responses = new Dictionary<string, OpenApiResponseSpec>(StringComparer.Ordinal)
                    {
                        ["204"] = new() { Description = "Beacon accepted" },
                        ["401"] = new() { Description = "Invalid or missing public key" },
                    },
                },
            },
            ["/api/v1/schema"] = new OpenApiPathItem
            {
                Get = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "GetSchema"),
                    Summary = "Describe project schema, metrics, segments, cohorts, reports, and tables",
                    Tags = ["Metadata"],
                    Security = readSec,
                    Responses = JsonOk("#/components/schemas/SchemaResponse", "Project schema document"),
                },
            },
            ["/api/v1/openapi.json"] = new OpenApiPathItem
            {
                Get = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "GetProjectOpenApi"),
                    Summary = "Retrieve OpenAPI 3.1 contract scoped to this project",
                    Tags = ["Metadata"],
                    Security = readSec,
                    Responses = new Dictionary<string, OpenApiResponseSpec>(StringComparer.Ordinal)
                    {
                        ["200"] = new() { Description = "OpenAPI 3.1 JSON document" },
                    },
                },
            },
            ["/api/v1/analytics/breakdown"] = new OpenApiPathItem
            {
                Get = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "GetBreakdown"),
                    Summary = "Aggregate events, sessions, users, or declared measures by a single column",
                    Tags = ["Analytics"],
                    Security = readSec,
                    Parameters =
                    [
                        QueryParam("metric", true, StringEnumSchema(metricChoices)),
                        QueryParam("groupBy", true, StringEnumSchema(groupColumns)),
                        OptionalString("from"),
                        OptionalString("to"),
                        OptionalString("eventType"),
                        OptionalEnum("cohort", cohortChoices),
                        OptionalInt("limit", options.MaxQueryLimit),
                    ],
                    Responses = JsonOk("#/components/schemas/BreakdownResponse", "Breakdown aggregation response"),
                },
            },
            ["/api/v1/analytics/timeseries"] = new OpenApiPathItem
            {
                Get = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "GetEventTimeSeries"),
                    Summary = "Bucketed event time series with optional grouping and period comparison",
                    Tags = ["Analytics"],
                    Security = readSec,
                    Parameters =
                    [
                        QueryParam("interval", false, new OpenApiSchema { Type = "string", Enum = ["minute", "hour", "day", "week", "month"] }),
                        OptionalEnum("groupBy", groupColumns),
                        OptionalString("eventType"),
                        OptionalString("from"),
                        OptionalString("to"),
                        OptionalEnum("cohort", cohortChoices),
                        OptionalString("compare"),
                    ],
                    Responses = JsonOk("#/components/schemas/EventTimeSeriesResponse", "Time series response"),
                },
            },
            ["/api/v1/analytics/funnel"] = new OpenApiPathItem
            {
                Get = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "GetFunnel"),
                    Summary = "Ordered conversion funnel across event steps",
                    Tags = ["Analytics"],
                    Security = readSec,
                    Parameters =
                    [
                        new OpenApiParameter { Name = "step", In = "query", Required = true, Schema = new OpenApiSchema { Type = "array", Items = new OpenApiSchema { Type = "string" } } },
                        QueryParam("grain", false, new OpenApiSchema { Type = "string", Enum = ["session", "user", "identity"] }),
                        OptionalEnum("breakdownBy", groupColumns),
                        OptionalInt("windowSeconds", 2_592_000),
                        OptionalString("from"),
                        OptionalString("to"),
                        OptionalEnum("cohort", cohortChoices),
                    ],
                    Responses = JsonOk("#/components/schemas/FunnelResponse", "Funnel response"),
                },
            },
            ["/api/v1/analytics/metrics/{name}"] = new OpenApiPathItem
            {
                Get = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "GetNamedMetric"),
                    Summary = "Evaluate a declared named metric",
                    Tags = ["Metrics"],
                    Security = readSec,
                    Parameters =
                    [
                        PathParam("name", StringEnumSchema(namedMetricChoices)),
                        OptionalEnum("segment", segmentChoices),
                        OptionalEnum("cohort", cohortChoices),
                        OptionalString("from"),
                        OptionalString("to"),
                        OptionalString("compare"),
                    ],
                    Responses = JsonOk("#/components/schemas/NamedMetricResponse", "Named metric evaluation response"),
                },
            },
            ["/api/v1/analytics/reports/{name}"] = new OpenApiPathItem
            {
                Get = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "GetSavedReport"),
                    Summary = "Evaluate a declared saved report",
                    Tags = ["Reports"],
                    Security = readSec,
                    Parameters =
                    [
                        PathParam("name", StringEnumSchema(reportChoices)),
                        OptionalEnum("cohort", cohortChoices),
                        OptionalString("from"),
                        OptionalString("to"),
                        OptionalString("compare"),
                    ],
                    Responses = JsonOk("#/components/schemas/SavedReportResponse", "Saved report response"),
                },
            },
        };

        foreach (SavedReport report in project.SavedReports.Declared.OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            List<OpenApiParameter> reportParams =
            [
                OptionalString("from"),
                OptionalString("to"),
                OptionalString("compare"),
                OptionalEnum("cohort", cohortChoices),
            ];
            foreach (ReportParameter param in report.Parameters)
            {
                reportParams.Add(new OpenApiParameter
                {
                    Name = "param." + param.Name,
                    In = "query",
                    Required = param.Required,
                    Description = $"Filter on {param.Column} using {param.Comparison}",
                    Schema = new OpenApiSchema
                    {
                        Type = param.Type == "number" ? "number" : "string",
                        Default = param.Default,
                    },
                });
            }
            paths["/api/v1/analytics/reports/" + report.Name] = new OpenApiPathItem
            {
                Get = new OpenApiOperation
                {
                    OperationId = AllocateId(usedOperationIds, "GetReport" + ToPascalToken(report.Name)),
                    Summary = "Evaluate saved report '" + report.Name + "'",
                    Tags = ["Reports"],
                    Security = readSec,
                    Parameters = reportParams,
                    Responses = JsonOk("#/components/schemas/SavedReportResponse", "Saved report response"),
                },
            };
        }

        if (project.ReferenceTables is not null)
        {
            foreach (ReferenceTable refTable in project.ReferenceTables.Declared.OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                paths["/api/v1/telemetry/references/" + refTable.Name] = new OpenApiPathItem
                {
                    Put = new OpenApiOperation
                    {
                        OperationId = AllocateId(usedOperationIds, "UpsertReference" + ToPascalToken(refTable.Name)),
                        Summary = "Upsert reference lookup attributes for '" + refTable.Name + "'",
                        Tags = ["References"],
                        Security = writeSec,
                        RequestBody = new OpenApiRequestBody
                        {
                            Required = true,
                            Content = JsonContent("#/components/schemas/ReferenceTableUpsertPayload"),
                        },
                        Responses = JsonOk("#/components/schemas/ReferenceTableUpsertResponse", "Upserted row summary"),
                    },
                };
            }
        }

        return new Dictionary<string, OpenApiPathItem>(paths, StringComparer.Ordinal);
    }

    private static List<string> BuildMetricChoices(ProjectContext project)
    {
        List<string> choices = ["events", "sessions", "users"];
        foreach (Measure measure in project.Measures.Active.OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            foreach (string agg in measure.Aggregations.OrderBy(item => item, StringComparer.Ordinal))
            {
                choices.Add($"{agg}({measure.Name})");
            }
        }
        return choices;
    }

    private static OpenApiSchema BuildDimensionSchema(Dimension dimension) => dimension.Kind switch
    {
        DimensionValueKind.UInt64 => new() { Type = "integer", Minimum = 0 },
        DimensionValueKind.Int64 => new() { Type = "integer" },
        DimensionValueKind.DateTime => new() { Type = "string", Format = "date-time" },
        _ => new() { Type = "string" },
    };

    private static OpenApiSchema BuildMeasureSchema(Measure measure)
    {
        bool isInteger = measure.Kind is not (MeasureValueKind.Float32 or MeasureValueKind.Float64 or MeasureValueKind.Decimal);
        return new OpenApiSchema
        {
            Type = isInteger ? "integer" : "number",
            Minimum = measure.Minimum,
            Maximum = measure.Maximum,
            XServerOnly = measure.ServerOnly ? true : null,
        };
    }

    private static Dictionary<string, OpenApiMediaType> JsonContent(string refPath) =>
        new(StringComparer.Ordinal) { ["application/json"] = new() { Schema = new() { Ref = refPath } } };

    private static Dictionary<string, OpenApiResponseSpec> JsonOk(string refPath, string description) =>
        new(StringComparer.Ordinal)
        {
            ["200"] = new() { Description = description, Content = JsonContent(refPath) },
        };

    private static OpenApiParameter QueryParam(string name, bool required, OpenApiSchema schema) =>
        new() { Name = name, In = "query", Required = required, Schema = schema };

    private static OpenApiParameter PathParam(string name, OpenApiSchema schema) =>
        new() { Name = name, In = "path", Required = true, Schema = schema };

    private static OpenApiParameter OptionalString(string name) =>
        QueryParam(name, false, new OpenApiSchema { Type = "string" });

    private static OpenApiParameter OptionalInt(string name, int max) =>
        QueryParam(name, false, new OpenApiSchema { Type = "integer", Minimum = 1, Maximum = max });

    private static OpenApiParameter OptionalEnum(string name, List<string> choices) =>
        QueryParam(name, false, StringEnumSchema(choices));

    private static OpenApiSchema StringEnumSchema(List<string> choices) =>
        choices.Count == 0
            ? new() { Type = "string" }
            : new() { Type = "string", Enum = choices };

    private static string AllocateId(HashSet<string> used, string candidate)
    {
        string value = candidate;
        int suffix = 2;
        while (!used.Add(value))
        {
            value = candidate + suffix;
            suffix++;
        }
        return value;
    }

    private static string ToPascalToken(string raw)
    {
        List<char> chars = [];
        bool upperNext = true;
        foreach (char ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                chars.Add(upperNext ? char.ToUpperInvariant(ch) : ch);
                upperNext = false;
            }
            else
            {
                upperNext = true;
            }
        }
        return chars.Count == 0 ? "Item" : new string(chars.ToArray());
    }
}
