namespace Nealytics.Engine.Features.OpenApiAndSdk;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Nealytics.Engine.Infrastructure.Configuration;

internal static class SdkCodeGenerator
{
    private static readonly FrozenSet<string> CSharpKeywords = FrozenSet.ToFrozenSet(
        [
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
            "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
            "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
            "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
            "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
            "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
            "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
            "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
            "void", "volatile", "while"
        ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> JsKeywords = FrozenSet.ToFrozenSet(
        [
            "await", "break", "case", "catch", "class", "const", "continue", "debugger", "default",
            "delete", "do", "else", "enum", "export", "extends", "false", "finally", "for", "function",
            "if", "implements", "import", "in", "instanceof", "interface", "let", "new", "null",
            "package", "private", "protected", "public", "return", "static", "super", "switch",
            "this", "throw", "true", "try", "typeof", "var", "void", "while", "with", "yield",
            "constructor", "prototype"
        ],
        StringComparer.Ordinal);

    public static bool IsSupportedLanguage(string? language) =>
        language is "ts" or "csharp" or "browser-js";

    public static string Generate(ProjectContext project, string language)
    {
        ArgumentNullException.ThrowIfNull(project);
        return language switch
        {
            "ts" => GenerateTypeScript(project),
            "csharp" => GenerateCSharp(project),
            "browser-js" => GenerateBrowserJs(project),
            _ => throw new ArgumentException($"Unsupported SDK target language '{language}'. Use ts, csharp, or browser-js.", nameof(language)),
        };
    }

    private static string GenerateTypeScript(ProjectContext project)
    {
        StringBuilder sb = new();
        List<Dimension> dims = project.Dimensions.Active.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        List<Measure> measures = project.Measures.Active.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        List<NamedMetric> metrics = project.NamedMetrics.Declared.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        List<SavedReport> reports = project.SavedReports.Declared.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        List<EventSegment> segments = project.EventSegments.Declared.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        List<ActorCohort> cohorts = project.ActorCohorts?.Declared.OrderBy(item => item.Name, StringComparer.Ordinal).ToList() ?? [];
        List<ReferenceTable> refTables = project.ReferenceTables?.Declared.OrderBy(item => item.Name, StringComparer.Ordinal).ToList() ?? [];
        List<string> groupCols = project.Analytics.Value.Allowed.OrderBy(item => item, StringComparer.Ordinal).ToList();

        sb.Append("export const PROJECT_ID = ").Append(QuoteLiteral(project.ProjectId ?? "default")).Append(" as const;\n");
        EmitTsUnion(sb, "MetricName", metrics.Select(m => m.Name));
        EmitTsUnion(sb, "ReportName", reports.Select(r => r.Name));
        EmitTsUnion(sb, "SegmentName", segments.Select(s => s.Name));
        EmitTsUnion(sb, "CohortName", cohorts.Select(c => c.Name));
        EmitTsUnion(sb, "GroupByColumn", groupCols);
        EmitTsUnion(sb, "ReferenceTableName", refTables.Select(t => t.Name));

        sb.Append("export interface ProjectDimensions {\n");
        foreach (Dimension d in dims)
        {
            sb.Append("  ").Append(QuoteLiteral(d.Name)).Append("?: string;\n");
        }
        sb.Append("}\n");

        sb.Append("export interface ProjectMeasures {\n");
        foreach (Measure m in measures)
        {
            sb.Append("  ").Append(QuoteLiteral(m.Name)).Append("?: string;\n");
        }
        sb.Append("}\n");

        sb.Append("export interface TrackEventRecord {\n");
        sb.Append("  eventId?: string;\n");
        sb.Append("  projectId?: string;\n");
        sb.Append("  tenantId: string;\n");
        sb.Append("  sessionId: string;\n");
        sb.Append("  userId?: string;\n");
        sb.Append("  eventType: string;\n");
        sb.Append("  objectId?: string;\n");
        sb.Append("  timestamp?: string;\n");
        sb.Append("  seq?: number;\n");
        sb.Append("  trafficClass?: string;\n");
        sb.Append("  pagePath?: string;\n");
        sb.Append("  referrer?: string;\n");
        sb.Append("  dimensions?: ProjectDimensions;\n");
        sb.Append("  measures?: ProjectMeasures;\n");
        sb.Append("}\n");

        sb.Append("export interface NamedMetricResponse { name: string; version: number; from: string; to: string; value: string | null; unit: string | null; segment: string | null; numericEncoding: string; source: string; accuracy: string; }\n");
        sb.Append("export interface SavedReportValue { name: string; metric: string; value: string | null; unit: string | null; }\n");
        sb.Append("export interface SavedReportGroup { name: string; value: string | null; }\n");
        sb.Append("export interface SavedReportRow { bucket: string | null; groups: SavedReportGroup[]; fields: SavedReportValue[]; }\n");
        sb.Append("export interface SavedReportResponse { name: string; version: number; from: string; to: string; segment: string | null; fields: SavedReportValue[]; rows: SavedReportRow[]; shape: string; numericEncoding: string; source: string; accuracy: string; }\n");
        sb.Append("export interface BreakdownRow { key: string; value: number; share: number; }\n");
        sb.Append("export interface BreakdownResponse { groupBy: string; metric: string; from: string; to: string; grain: string; source: string; total: number; groupCount: number; truncated: boolean; rows: BreakdownRow[]; }\n");
        sb.Append("export interface EventTimeSeriesPoint { bucket: string; series: string | null; count: number; }\n");
        sb.Append("export interface EventTimeSeriesResponse { projectId: string; tenantId: string; interval: string; from: string; to: string; totalCount: number; points: EventTimeSeriesPoint[]; }\n");
        sb.Append("export interface FunnelStepResult { step: number; label: string; count: number; conversion: number; stepConversion: number; }\n");
        sb.Append("export interface FunnelSegment { key: string; steps: FunnelStepResult[]; }\n");
        sb.Append("export interface FunnelResponse { grain: string; breakdownBy: string | null; windowSeconds: number; from: string; to: string; truncated: boolean; steps: FunnelStepResult[]; segments: FunnelSegment[]; }\n");

        HashSet<string> usedTypes = new(StringComparer.Ordinal);
        List<(SavedReport Report, string TypeName, List<(string ParamName, string FieldName, bool Required, string TsType)>)> reportParamTypes = [];
        foreach (SavedReport report in reports)
        {
            string typeName = AllocateUniqueName(usedTypes, ToPascalIdentifier(report.Name) + "ReportParams");
            HashSet<string> usedFields = new(StringComparer.Ordinal);
            List<(string, string, bool, string)> fieldMeta = [];
            sb.Append("export interface ").Append(typeName).Append(" {\n");
            foreach (ReportParameter param in report.Parameters)
            {
                string fieldName = AllocateUniqueName(usedFields, ToCamelIdentifier(param.Name, JsKeywords));
                string tsType = param.Type == "number" ? "number | string" : "string";
                string opt = param.Required ? string.Empty : "?";
                sb.Append("  ").Append(fieldName).Append(opt).Append(": ").Append(tsType).Append(";\n");
                fieldMeta.Add((param.Name, fieldName, param.Required, tsType));
            }
            sb.Append("}\n");
            reportParamTypes.Add((report, typeName, fieldMeta));
        }

        sb.Append("export interface NealyticsClientOptions { baseUrl: string; writeKey?: string; readToken?: string; fetchImpl?: typeof fetch; }\n");
        sb.Append("export class NealyticsClient {\n");
        sb.Append("  private readonly baseUrl: string;\n");
        sb.Append("  private readonly writeKey?: string;\n");
        sb.Append("  private readonly readToken?: string;\n");
        sb.Append("  private readonly fetchImpl: typeof fetch;\n");
        sb.Append("  constructor(options: NealyticsClientOptions) {\n");
        sb.Append("    this.baseUrl = options.baseUrl.replace(/\\/+$/, \"\");\n");
        sb.Append("    this.writeKey = options.writeKey;\n");
        sb.Append("    this.readToken = options.readToken;\n");
        sb.Append("    this.fetchImpl = options.fetchImpl ?? fetch;\n");
        sb.Append("  }\n");
        sb.Append("  async track(record: TrackEventRecord, signal?: AbortSignal): Promise<void> {\n");
        sb.Append("    const headers: Record<string, string> = { \"Content-Type\": \"application/json\" };\n");
        sb.Append("    if (this.writeKey) { headers[\"X-Project-Key\"] = this.writeKey; }\n");
        sb.Append("    const res = await this.fetchImpl(`${this.baseUrl}/api/v1/telemetry/track`, { method: \"POST\", headers, body: JSON.stringify(record), signal });\n");
        sb.Append("    if (!res.ok) { throw new Error(`Nealytics track failed: ${res.status}`); }\n");
        sb.Append("  }\n");
        sb.Append("  async getNamedMetric(name: MetricName, query: Record<string, string> = {}, signal?: AbortSignal): Promise<NamedMetricResponse> {\n");
        sb.Append("    return this.getJson(`/api/v1/analytics/metrics/${encodeURIComponent(name)}`, query, signal);\n");
        sb.Append("  }\n");
        sb.Append("  async getSavedReport(name: ReportName, query: Record<string, string> = {}, signal?: AbortSignal): Promise<SavedReportResponse> {\n");
        sb.Append("    return this.getJson(`/api/v1/analytics/reports/${encodeURIComponent(name)}`, query, signal);\n");
        sb.Append("  }\n");

        HashSet<string> usedMethods = new(StringComparer.Ordinal)
        {
            "track", "getNamedMetric", "getSavedReport", "getBreakdown", "getTimeSeries", "getFunnel", "getSchema", "getJson"
        };
        foreach ((SavedReport report, string typeName, List<(string ParamName, string FieldName, bool Required, string TsType)> fieldMeta) in reportParamTypes)
        {
            string methodName = AllocateUniqueName(usedMethods, "get" + ToPascalIdentifier(report.Name) + "Report");
            sb.Append("  async ").Append(methodName).Append("(params: ").Append(typeName).Append(" = {} as ").Append(typeName).Append(", query: Record<string, string> = {}, signal?: AbortSignal): Promise<SavedReportResponse> {\n");
            sb.Append("    const merged: Record<string, string> = { ...query };\n");
            foreach ((string paramName, string fieldName, bool _, string _) in fieldMeta)
            {
                sb.Append("    if (params.").Append(fieldName).Append(" !== undefined) { merged[").Append(QuoteLiteral("param." + paramName)).Append("] = String(params.").Append(fieldName).Append("); }\n");
            }
            sb.Append("    return this.getJson(`/api/v1/analytics/reports/").Append(Uri.EscapeDataString(report.Name)).Append("`, merged, signal);\n");
            sb.Append("  }\n");
        }

        sb.Append("  async getBreakdown(metric: string, groupBy: GroupByColumn, query: Record<string, string> = {}, signal?: AbortSignal): Promise<BreakdownResponse> {\n");
        sb.Append("    return this.getJson(\"/api/v1/analytics/breakdown\", { ...query, metric, groupBy }, signal);\n");
        sb.Append("  }\n");
        sb.Append("  async getTimeSeries(query: Record<string, string> = {}, signal?: AbortSignal): Promise<EventTimeSeriesResponse> {\n");
        sb.Append("    return this.getJson(\"/api/v1/analytics/timeseries\", query, signal);\n");
        sb.Append("  }\n");
        sb.Append("  async getFunnel(steps: string[], query: Record<string, string> = {}, signal?: AbortSignal): Promise<FunnelResponse> {\n");
        sb.Append("    const search = new URLSearchParams();\n");
        sb.Append("    for (const s of steps) { search.append(\"step\", s); }\n");
        sb.Append("    for (const [k, v] of Object.entries(query)) { search.set(k, v); }\n");
        sb.Append("    return this.getJsonRaw(`/api/v1/analytics/funnel?${search.toString()}`, signal);\n");
        sb.Append("  }\n");
        sb.Append("  private async getJson<T>(path: string, query: Record<string, string>, signal?: AbortSignal): Promise<T> {\n");
        sb.Append("    const search = new URLSearchParams(query);\n");
        sb.Append("    const suffix = search.toString();\n");
        sb.Append("    return this.getJsonRaw(suffix ? `${path}?${suffix}` : path, signal);\n");
        sb.Append("  }\n");
        sb.Append("  private async getJsonRaw<T>(pathAndQuery: string, signal?: AbortSignal): Promise<T> {\n");
        sb.Append("    const headers: Record<string, string> = {};\n");
        sb.Append("    if (this.readToken) { headers[\"Authorization\"] = `Bearer ${this.readToken}`; }\n");
        sb.Append("    const res = await this.fetchImpl(`${this.baseUrl}${pathAndQuery}`, { method: \"GET\", headers, signal });\n");
        sb.Append("    if (!res.ok) { throw new Error(`Nealytics query failed: ${res.status}`); }\n");
        sb.Append("    return (await res.json()) as T;\n");
        sb.Append("  }\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string GenerateCSharp(ProjectContext project)
    {
        StringBuilder sb = new();
        List<Dimension> dims = project.Dimensions.Active.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        List<Measure> measures = project.Measures.Active.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        List<NamedMetric> metrics = project.NamedMetrics.Declared.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        List<SavedReport> reports = project.SavedReports.Declared.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        List<ReferenceTable> refTables = project.ReferenceTables?.Declared.OrderBy(item => item.Name, StringComparer.Ordinal).ToList() ?? [];

        sb.Append("using System;\n");
        sb.Append("using System.Collections.Generic;\n");
        sb.Append("using System.Globalization;\n");
        sb.Append("using System.Net.Http;\n");
        sb.Append("using System.Net.Http.Headers;\n");
        sb.Append("using System.Text;\n");
        sb.Append("using System.Text.Json;\n");
        sb.Append("using System.Text.Json.Serialization;\n");
        sb.Append("using System.Threading;\n");
        sb.Append("using System.Threading.Tasks;\n\n");
        sb.Append("namespace Nealytics.GeneratedSdk;\n\n");

        sb.Append("public sealed class TrackEventRecord\n{\n");
        sb.Append("    public Guid? EventId { get; set; }\n");
        sb.Append("    public string ProjectId { get; set; } = ").Append(QuoteLiteral(project.ProjectId ?? string.Empty)).Append(";\n");
        sb.Append("    public string TenantId { get; set; } = string.Empty;\n");
        sb.Append("    public string SessionId { get; set; } = string.Empty;\n");
        sb.Append("    public string? UserId { get; set; }\n");
        sb.Append("    public string EventType { get; set; } = string.Empty;\n");
        sb.Append("    public string? ObjectId { get; set; }\n");
        sb.Append("    public DateTime? Timestamp { get; set; }\n");
        sb.Append("    public uint? Seq { get; set; }\n");
        sb.Append("    public string TrafficClass { get; set; } = string.Empty;\n");
        sb.Append("    public string PagePath { get; set; } = string.Empty;\n");
        sb.Append("    public string Referrer { get; set; } = string.Empty;\n");

        HashSet<string> recordProps = new(StringComparer.Ordinal)
        {
            "EventId", "ProjectId", "TenantId", "SessionId", "UserId", "EventType",
            "ObjectId", "Timestamp", "Seq", "TrafficClass", "PagePath", "Referrer",
            "ExtraDimensions", "ExtraMeasures", "ToWirePayload"
        };
        List<(string WireName, string PropName, DimensionValueKind Kind)> dimPropMap = [];
        foreach (Dimension dim in dims)
        {
            string propName = AllocateUniqueName(recordProps, "Dim" + ToPascalIdentifier(dim.Name));
            string csType = dim.Kind switch
            {
                DimensionValueKind.UInt64 => "ulong?",
                DimensionValueKind.Int64 => "long?",
                DimensionValueKind.DateTime => "DateTime?",
                _ => "string?",
            };
            sb.Append("    public ").Append(csType).Append(' ').Append(propName).Append(" { get; set; }\n");
            dimPropMap.Add((dim.Name, propName, dim.Kind));
        }

        List<(string WireName, string PropName)> measurePropMap = [];
        foreach (Measure measure in measures)
        {
            string propName = AllocateUniqueName(recordProps, "Measure" + ToPascalIdentifier(measure.Name));
            sb.Append("    public double? ").Append(propName).Append(" { get; set; }\n");
            measurePropMap.Add((measure.Name, propName));
        }

        sb.Append("    public Dictionary<string, string>? ExtraDimensions { get; set; }\n");
        sb.Append("    public Dictionary<string, string>? ExtraMeasures { get; set; }\n");
        sb.Append("    public WireTrackPayload ToWirePayload()\n    {\n");
        sb.Append("        Dictionary<string, string>? dims = ExtraDimensions is null ? null : new Dictionary<string, string>(ExtraDimensions, StringComparer.Ordinal);\n");
        foreach ((string wireName, string propName, DimensionValueKind kind) in dimPropMap)
        {
            if (kind == DimensionValueKind.DateTime)
            {
                sb.Append("        if (").Append(propName).Append(".HasValue) { dims ??= new Dictionary<string, string>(StringComparer.Ordinal); dims[").Append(QuoteLiteral(wireName)).Append("] = ").Append(propName).Append(".Value.ToUniversalTime().ToString(\"O\", CultureInfo.InvariantCulture); }\n");
            }
            else if (kind is DimensionValueKind.UInt64 or DimensionValueKind.Int64)
            {
                sb.Append("        if (").Append(propName).Append(".HasValue) { dims ??= new Dictionary<string, string>(StringComparer.Ordinal); dims[").Append(QuoteLiteral(wireName)).Append("] = ").Append(propName).Append(".Value.ToString(CultureInfo.InvariantCulture); }\n");
            }
            else
            {
                sb.Append("        if (").Append(propName).Append(" is not null) { dims ??= new Dictionary<string, string>(StringComparer.Ordinal); dims[").Append(QuoteLiteral(wireName)).Append("] = ").Append(propName).Append("; }\n");
            }
        }
        sb.Append("        Dictionary<string, string>? meas = ExtraMeasures is null ? null : new Dictionary<string, string>(ExtraMeasures, StringComparer.Ordinal);\n");
        foreach ((string wireName, string propName) in measurePropMap)
        {
            sb.Append("        if (").Append(propName).Append(".HasValue) { meas ??= new Dictionary<string, string>(StringComparer.Ordinal); meas[").Append(QuoteLiteral(wireName)).Append("] = ").Append(propName).Append(".Value.ToString(CultureInfo.InvariantCulture); }\n");
        }
        sb.Append("        return new WireTrackPayload\n        {\n");
        sb.Append("            EventId = EventId,\n");
        sb.Append("            ProjectId = ProjectId,\n");
        sb.Append("            TenantId = TenantId,\n");
        sb.Append("            SessionId = SessionId,\n");
        sb.Append("            UserId = UserId,\n");
        sb.Append("            EventType = EventType,\n");
        sb.Append("            ObjectId = ObjectId,\n");
        sb.Append("            Timestamp = Timestamp,\n");
        sb.Append("            Seq = Seq,\n");
        sb.Append("            TrafficClass = TrafficClass,\n");
        sb.Append("            PagePath = PagePath,\n");
        sb.Append("            Referrer = Referrer,\n");
        sb.Append("            Dimensions = dims,\n");
        sb.Append("            Measures = meas\n");
        sb.Append("        };\n    }\n}\n\n");

        sb.Append("public sealed class WireTrackPayload\n{\n");
        sb.Append("    public Guid? EventId { get; set; }\n");
        sb.Append("    public string ProjectId { get; set; } = string.Empty;\n");
        sb.Append("    public string TenantId { get; set; } = string.Empty;\n");
        sb.Append("    public string SessionId { get; set; } = string.Empty;\n");
        sb.Append("    public string? UserId { get; set; }\n");
        sb.Append("    public string EventType { get; set; } = string.Empty;\n");
        sb.Append("    public string? ObjectId { get; set; }\n");
        sb.Append("    public DateTime? Timestamp { get; set; }\n");
        sb.Append("    public uint? Seq { get; set; }\n");
        sb.Append("    public string TrafficClass { get; set; } = string.Empty;\n");
        sb.Append("    public string PagePath { get; set; } = string.Empty;\n");
        sb.Append("    public string Referrer { get; set; } = string.Empty;\n");
        sb.Append("    public Dictionary<string, string>? Dimensions { get; set; }\n");
        sb.Append("    public Dictionary<string, string>? Measures { get; set; }\n");
        sb.Append("}\n\n");

        sb.Append("public sealed class NamedMetricResponse { public string Name { get; set; } = string.Empty; public int Version { get; set; } public DateTime From { get; set; } public DateTime To { get; set; } public string? Value { get; set; } public string? Unit { get; set; } public string? Segment { get; set; } public string NumericEncoding { get; set; } = string.Empty; public string Source { get; set; } = string.Empty; public string Accuracy { get; set; } = string.Empty; public string? Compare { get; set; } public string? PreviousValue { get; set; } public string? Delta { get; set; } public string? DeltaPercent { get; set; } }\n");
        sb.Append("public sealed class SavedReportValue { public string Name { get; set; } = string.Empty; public string Metric { get; set; } = string.Empty; public string? Value { get; set; } public string? Unit { get; set; } }\n");
        sb.Append("public sealed class SavedReportGroup { public string Name { get; set; } = string.Empty; public string? Value { get; set; } }\n");
        sb.Append("public sealed class SavedReportRow { public DateTime? Bucket { get; set; } public List<SavedReportGroup> Groups { get; set; } = []; public List<SavedReportValue> Fields { get; set; } = []; }\n");
        sb.Append("public sealed class SavedReportResponse { public string Name { get; set; } = string.Empty; public int Version { get; set; } public DateTime From { get; set; } public DateTime To { get; set; } public string? Segment { get; set; } public List<SavedReportValue> Fields { get; set; } = []; public List<SavedReportRow> Rows { get; set; } = []; public string Shape { get; set; } = string.Empty; public string NumericEncoding { get; set; } = string.Empty; public string Source { get; set; } = string.Empty; public string Accuracy { get; set; } = string.Empty; }\n");
        sb.Append("public sealed class BreakdownRow { public string Key { get; set; } = string.Empty; public double Value { get; set; } public double Share { get; set; } }\n");
        sb.Append("public sealed class BreakdownResponse { public string GroupBy { get; set; } = string.Empty; public string Metric { get; set; } = string.Empty; public DateTime From { get; set; } public DateTime To { get; set; } public string Grain { get; set; } = string.Empty; public string Source { get; set; } = string.Empty; public double Total { get; set; } public long GroupCount { get; set; } public bool Truncated { get; set; } public List<BreakdownRow> Rows { get; set; } = []; }\n");
        sb.Append("public sealed class EventTimeSeriesPoint { public DateTime Bucket { get; set; } public string? Series { get; set; } public long Count { get; set; } }\n");
        sb.Append("public sealed class EventTimeSeriesResponse { public string ProjectId { get; set; } = string.Empty; public string TenantId { get; set; } = string.Empty; public string Interval { get; set; } = string.Empty; public DateTime From { get; set; } public DateTime To { get; set; } public long TotalCount { get; set; } public List<EventTimeSeriesPoint> Points { get; set; } = []; }\n");
        sb.Append("public sealed class FunnelStepResult { public int Step { get; set; } public string Label { get; set; } = string.Empty; public long Count { get; set; } public double Conversion { get; set; } public double StepConversion { get; set; } }\n");
        sb.Append("public sealed class FunnelSegment { public string Key { get; set; } = string.Empty; public List<FunnelStepResult> Steps { get; set; } = []; }\n");
        sb.Append("public sealed class FunnelResponse { public string Grain { get; set; } = string.Empty; public string? BreakdownBy { get; set; } public int WindowSeconds { get; set; } public DateTime From { get; set; } public DateTime To { get; set; } public bool Truncated { get; set; } public List<FunnelStepResult> Steps { get; set; } = []; public List<FunnelSegment> Segments { get; set; } = []; }\n");
        sb.Append("public sealed class ReferenceTableRowInput { public string Key { get; set; } = string.Empty; public string? TenantId { get; set; } public Dictionary<string, string?>? Attributes { get; set; } }\n");
        sb.Append("public sealed class ReferenceTableUpsertPayload { public string ProjectId { get; set; } = string.Empty; public string TenantId { get; set; } = string.Empty; public List<ReferenceTableRowInput>? Rows { get; set; } }\n");
        sb.Append("public sealed class ReferenceTableUpsertResponse { public string Table { get; set; } = string.Empty; public int Keys { get; set; } public int Values { get; set; } }\n\n");

        HashSet<string> usedClasses = new(StringComparer.Ordinal)
        {
            "TrackEventRecord", "WireTrackPayload", "NamedMetricResponse", "SavedReportValue", "SavedReportGroup",
            "SavedReportRow", "SavedReportResponse", "BreakdownRow", "BreakdownResponse", "EventTimeSeriesPoint",
            "EventTimeSeriesResponse", "FunnelStepResult", "FunnelSegment", "FunnelResponse",
            "ReferenceTableRowInput", "ReferenceTableUpsertPayload", "ReferenceTableUpsertResponse", "NealyticsSdkClient"
        };
        List<(SavedReport Report, string ClassName, List<(string WireName, string PropName, bool IsNumber)>)> reportClasses = [];
        foreach (SavedReport report in reports)
        {
            string className = AllocateUniqueName(usedClasses, ToPascalIdentifier(report.Name) + "ReportParameters");
            HashSet<string> usedProps = new(StringComparer.Ordinal);
            List<(string, string, bool)> paramProps = [];
            sb.Append("public sealed class ").Append(className).Append("\n{\n");
            foreach (ReportParameter param in report.Parameters)
            {
                string propName = AllocateUniqueName(usedProps, ToPascalIdentifier(param.Name));
                bool isNum = param.Type == "number";
                string csType = isNum ? "double?" : "string?";
                sb.Append("    public ").Append(csType).Append(' ').Append(propName).Append(" { get; set; }\n");
                paramProps.Add((param.Name, propName, isNum));
            }
            sb.Append("}\n\n");
            reportClasses.Add((report, className, paramProps));
        }

        sb.Append("public sealed class NealyticsSdkClient\n{\n");
        sb.Append("    private static readonly JsonSerializerOptions JsonOptions = new()\n    {\n");
        sb.Append("        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,\n");
        sb.Append("        PropertyNameCaseInsensitive = true,\n");
        sb.Append("        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,\n    };\n");
        sb.Append("    private readonly HttpClient _http;\n");
        sb.Append("    private readonly string? _writeKey;\n");
        sb.Append("    private readonly string? _readToken;\n");
        sb.Append("    public NealyticsSdkClient(HttpClient httpClient, string? writeKey = null, string? readToken = null)\n    {\n");
        sb.Append("        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));\n");
        sb.Append("        _writeKey = writeKey;\n");
        sb.Append("        _readToken = readToken;\n    }\n\n");

        sb.Append("    public async Task TrackAsync(TrackEventRecord record, CancellationToken cancellationToken = default)\n    {\n");
        sb.Append("        ArgumentNullException.ThrowIfNull(record);\n");
        sb.Append("        using HttpRequestMessage req = new(HttpMethod.Post, \"/api/v1/telemetry/track\");\n");
        sb.Append("        if (!string.IsNullOrEmpty(_writeKey)) { req.Headers.Add(\"X-Project-Key\", _writeKey); }\n");
        sb.Append("        req.Content = new StringContent(JsonSerializer.Serialize(record.ToWirePayload(), JsonOptions), Encoding.UTF8, \"application/json\");\n");
        sb.Append("        using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken);\n");
        sb.Append("        resp.EnsureSuccessStatusCode();\n    }\n\n");

        sb.Append("    public async Task<ReferenceTableUpsertResponse> UpsertReferenceTableAsync(string table, ReferenceTableUpsertPayload payload, CancellationToken cancellationToken = default)\n    {\n");
        sb.Append("        ArgumentNullException.ThrowIfNull(payload);\n");
        sb.Append("        using HttpRequestMessage req = new(HttpMethod.Put, \"/api/v1/telemetry/references/\" + Uri.EscapeDataString(table));\n");
        sb.Append("        if (!string.IsNullOrEmpty(_writeKey)) { req.Headers.Add(\"X-Project-Key\", _writeKey); }\n");
        sb.Append("        req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, \"application/json\");\n");
        sb.Append("        using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken);\n");
        sb.Append("        resp.EnsureSuccessStatusCode();\n");
        sb.Append("        string body = await resp.Content.ReadAsStringAsync(cancellationToken);\n");
        sb.Append("        return JsonSerializer.Deserialize<ReferenceTableUpsertResponse>(body, JsonOptions)!;\n    }\n\n");

        sb.Append("    public Task<NamedMetricResponse> GetNamedMetricAsync(string name, IReadOnlyDictionary<string, string>? query = null, CancellationToken cancellationToken = default) =>\n");
        sb.Append("        GetJsonAsync<NamedMetricResponse>(\"/api/v1/analytics/metrics/\" + Uri.EscapeDataString(name), query, cancellationToken);\n\n");

        sb.Append("    public Task<SavedReportResponse> GetSavedReportAsync(string name, IReadOnlyDictionary<string, string>? query = null, CancellationToken cancellationToken = default) =>\n");
        sb.Append("        GetJsonAsync<SavedReportResponse>(\"/api/v1/analytics/reports/\" + Uri.EscapeDataString(name), query, cancellationToken);\n\n");

        sb.Append("    public Task<BreakdownResponse> GetBreakdownAsync(string metric, string groupBy, IReadOnlyDictionary<string, string>? query = null, CancellationToken cancellationToken = default)\n    {\n");
        sb.Append("        Dictionary<string, string> all = query is null ? new(StringComparer.Ordinal) : new(query, StringComparer.Ordinal);\n");
        sb.Append("        all[\"metric\"] = metric;\n");
        sb.Append("        all[\"groupBy\"] = groupBy;\n");
        sb.Append("        return GetJsonAsync<BreakdownResponse>(\"/api/v1/analytics/breakdown\", all, cancellationToken);\n    }\n\n");

        sb.Append("    public Task<EventTimeSeriesResponse> GetTimeSeriesAsync(IReadOnlyDictionary<string, string>? query = null, CancellationToken cancellationToken = default) =>\n");
        sb.Append("        GetJsonAsync<EventTimeSeriesResponse>(\"/api/v1/analytics/timeseries\", query, cancellationToken);\n\n");

        sb.Append("    public Task<FunnelResponse> GetFunnelAsync(IReadOnlyList<string> steps, IReadOnlyDictionary<string, string>? query = null, CancellationToken cancellationToken = default)\n    {\n");
        sb.Append("        ArgumentNullException.ThrowIfNull(steps);\n");
        sb.Append("        StringBuilder q = new(\"/api/v1/analytics/funnel?\");\n");
        sb.Append("        for (int i = 0; i < steps.Count; i++)\n        {\n");
        sb.Append("            if (i > 0) { q.Append('&'); }\n");
        sb.Append("            q.Append(\"step=\").Append(Uri.EscapeDataString(steps[i]));\n        }\n");
        sb.Append("        if (query is not null)\n        {\n");
        sb.Append("            foreach (KeyValuePair<string, string> pair in query)\n            {\n");
        sb.Append("                q.Append('&').Append(Uri.EscapeDataString(pair.Key)).Append('=').Append(Uri.EscapeDataString(pair.Value));\n            }\n        }\n");
        sb.Append("        return SendGetAsync<FunnelResponse>(q.ToString(), cancellationToken);\n    }\n\n");

        HashSet<string> usedClientMethods = new(StringComparer.Ordinal)
        {
            "TrackAsync", "UpsertReferenceTableAsync", "GetNamedMetricAsync", "GetSavedReportAsync",
            "GetBreakdownAsync", "GetTimeSeriesAsync", "GetFunnelAsync", "GetJsonAsync", "SendGetAsync"
        };
        foreach (NamedMetric metric in metrics)
        {
            string mName = AllocateUniqueName(usedClientMethods, "GetMetric" + ToPascalIdentifier(metric.Name) + "Async");
            sb.Append("    public Task<NamedMetricResponse> ").Append(mName).Append("(IReadOnlyDictionary<string, string>? query = null, CancellationToken cancellationToken = default) =>\n");
            sb.Append("        GetNamedMetricAsync(").Append(QuoteLiteral(metric.Name)).Append(", query, cancellationToken);\n\n");
        }

        foreach ((SavedReport report, string className, List<(string WireName, string PropName, bool IsNumber)> paramProps) in reportClasses)
        {
            string rName = AllocateUniqueName(usedClientMethods, "GetReport" + ToPascalIdentifier(report.Name) + "Async");
            sb.Append("    public Task<SavedReportResponse> ").Append(rName).Append('(').Append(className).Append("? parameters = null, IReadOnlyDictionary<string, string>? query = null, CancellationToken cancellationToken = default)\n    {\n");
            sb.Append("        Dictionary<string, string> all = query is null ? new(StringComparer.Ordinal) : new(query, StringComparer.Ordinal);\n");
            sb.Append("        if (parameters is not null)\n        {\n");
            foreach ((string wireName, string propName, bool isNum) in paramProps)
            {
                if (isNum)
                {
                    sb.Append("            if (parameters.").Append(propName).Append(".HasValue) { all[").Append(QuoteLiteral("param." + wireName)).Append("] = parameters.").Append(propName).Append(".Value.ToString(CultureInfo.InvariantCulture); }\n");
                }
                else
                {
                    sb.Append("            if (parameters.").Append(propName).Append(" is not null) { all[").Append(QuoteLiteral("param." + wireName)).Append("] = parameters.").Append(propName).Append("; }\n");
                }
            }
            sb.Append("        }\n");
            sb.Append("        return GetSavedReportAsync(").Append(QuoteLiteral(report.Name)).Append(", all, cancellationToken);\n    }\n\n");
        }

        foreach (ReferenceTable refTable in refTables)
        {
            string refMethod = AllocateUniqueName(usedClientMethods, "Upsert" + ToPascalIdentifier(refTable.Name) + "ReferenceAsync");
            sb.Append("    public Task<ReferenceTableUpsertResponse> ").Append(refMethod).Append("(ReferenceTableUpsertPayload payload, CancellationToken cancellationToken = default) =>\n");
            sb.Append("        UpsertReferenceTableAsync(").Append(QuoteLiteral(refTable.Name)).Append(", payload, cancellationToken);\n\n");
        }

        sb.Append("    private Task<T> GetJsonAsync<T>(string path, IReadOnlyDictionary<string, string>? query, CancellationToken cancellationToken)\n    {\n");
        sb.Append("        if (query is null || query.Count == 0) { return SendGetAsync<T>(path, cancellationToken); }\n");
        sb.Append("        StringBuilder q = new(path);\n");
        sb.Append("        char sep = '?';\n");
        sb.Append("        foreach (KeyValuePair<string, string> pair in query)\n        {\n");
        sb.Append("            q.Append(sep).Append(Uri.EscapeDataString(pair.Key)).Append('=').Append(Uri.EscapeDataString(pair.Value));\n");
        sb.Append("            sep = '&';\n        }\n");
        sb.Append("        return SendGetAsync<T>(q.ToString(), cancellationToken);\n    }\n\n");

        sb.Append("    private async Task<T> SendGetAsync<T>(string pathAndQuery, CancellationToken cancellationToken)\n    {\n");
        sb.Append("        using HttpRequestMessage req = new(HttpMethod.Get, pathAndQuery);\n");
        sb.Append("        if (!string.IsNullOrEmpty(_readToken)) { req.Headers.Authorization = new AuthenticationHeaderValue(\"Bearer\", _readToken); }\n");
        sb.Append("        using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken);\n");
        sb.Append("        resp.EnsureSuccessStatusCode();\n");
        sb.Append("        string json = await resp.Content.ReadAsStringAsync(cancellationToken);\n");
        sb.Append("        return JsonSerializer.Deserialize<T>(json, JsonOptions)!;\n    }\n}\n");
        return sb.ToString();
    }

    private static string GenerateBrowserJs(ProjectContext project)
    {
        StringBuilder sb = new();
        List<string> dimNames = project.Dimensions.Active.Select(item => item.Name).OrderBy(item => item, StringComparer.Ordinal).ToList();
        List<string> publicMeasureNames = project.Measures.Active
            .Where(item => !item.ServerOnly)
            .Select(item => item.Name)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToList();

        sb.Append("export const PROJECT_ID = ").Append(QuoteLiteral(project.ProjectId ?? "default")).Append(";\n");
        sb.Append("export const NEALYTICS_DIMENSIONS = [").Append(string.Join(", ", dimNames.Select(QuoteLiteral))).Append("];\n");
        sb.Append("export const NEALYTICS_PUBLIC_MEASURES = [").Append(string.Join(", ", publicMeasureNames.Select(QuoteLiteral))).Append("];\n");
        sb.Append("const ALLOWED_DIMENSIONS = new Set(NEALYTICS_DIMENSIONS);\n");
        sb.Append("const ALLOWED_MEASURES = new Set(NEALYTICS_PUBLIC_MEASURES);\n");
        sb.Append("export class NealyticsBrowserTracker {\n");
        sb.Append("  constructor(options) {\n");
        sb.Append("    this.baseUrl = String(options.baseUrl || \"\").replace(/\\/+$/, \"\");\n");
        sb.Append("    this.publicKey = String(options.publicKey || \"\");\n");
        sb.Append("    this.maxQueueSize = Number.isInteger(options.maxQueueSize) && options.maxQueueSize > 0 ? options.maxQueueSize : 500;\n");
        sb.Append("    this.queue = [];\n");
        sb.Append("  }\n");
        sb.Append("  track(record) {\n");
        sb.Append("    const cleanDims = {};\n");
        sb.Append("    if (record && record.dimensions) {\n");
        sb.Append("      for (const [k, v] of Object.entries(record.dimensions)) {\n");
        sb.Append("        if (ALLOWED_DIMENSIONS.has(k) && v !== undefined && v !== null) { cleanDims[k] = String(v); }\n");
        sb.Append("      }\n");
        sb.Append("    }\n");
        sb.Append("    const cleanMeasures = {};\n");
        sb.Append("    if (record && record.measures) {\n");
        sb.Append("      for (const [k, v] of Object.entries(record.measures)) {\n");
        sb.Append("        if (ALLOWED_MEASURES.has(k) && v !== undefined && v !== null) { cleanMeasures[k] = String(v); }\n");
        sb.Append("      }\n");
        sb.Append("    }\n");
        sb.Append("    const payload = { ...record, projectId: PROJECT_ID, dimensions: cleanDims, measures: cleanMeasures };\n");
        sb.Append("    if (this.queue.length >= this.maxQueueSize) { this.queue.shift(); }\n");
        sb.Append("    this.queue.push(payload);\n");
        sb.Append("    return payload;\n");
        sb.Append("  }\n");
        sb.Append("  async flush() {\n");
        sb.Append("    if (this.queue.length === 0) { return 0; }\n");
        sb.Append("    const batch = this.queue.splice(0, this.queue.length);\n");
        sb.Append("    const headers = { \"Content-Type\": \"application/json\" };\n");
        sb.Append("    if (this.publicKey) { headers[\"X-Project-Key\"] = this.publicKey; }\n");
        sb.Append("    for (const item of batch) {\n");
        sb.Append("      const res = await fetch(`${this.baseUrl}/api/v1/telemetry/track`, { method: \"POST\", headers, body: JSON.stringify(item) });\n");
        sb.Append("      if (!res.ok) { throw new Error(`Nealytics track failed: ${res.status}`); }\n");
        sb.Append("    }\n");
        sb.Append("    return batch.length;\n");
        sb.Append("  }\n");
        sb.Append("  sendBeacon() {\n");
        sb.Append("    if (this.queue.length === 0 || typeof navigator === \"undefined\" || typeof navigator.sendBeacon !== \"function\") { return false; }\n");
        sb.Append("    const batch = this.queue.splice(0, this.queue.length);\n");
        sb.Append("    const blob = new Blob([JSON.stringify(batch)], { type: \"application/json\" });\n");
        sb.Append("    return navigator.sendBeacon(`${this.baseUrl}/api/v1/telemetry/beacon?k=${encodeURIComponent(this.publicKey)}`, blob);\n");
        sb.Append("  }\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private static void EmitTsUnion(StringBuilder sb, string typeName, IEnumerable<string> values)
    {
        List<string> items = values.ToList();
        sb.Append("export type ").Append(typeName).Append(" = ");
        if (items.Count == 0)
        {
            sb.Append("string;\n");
            return;
        }
        sb.Append(string.Join(" | ", items.Select(QuoteLiteral))).Append(";\n");
    }

    internal static string ToPascalIdentifier(string raw)
    {
        StringBuilder sb = new();
        bool upperNext = true;
        foreach (char ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                if (sb.Length == 0 && char.IsAsciiDigit(ch))
                {
                    sb.Append("N");
                }
                sb.Append(upperNext ? char.ToUpperInvariant(ch) : ch);
                upperNext = false;
            }
            else
            {
                upperNext = true;
            }
        }
        string result = sb.Length == 0 ? "Item" : sb.ToString();
        return CSharpKeywords.Contains(result) ? result + "Value" : result;
    }

    internal static string ToCamelIdentifier(string raw, FrozenSet<string> keywords)
    {
        string pascal = ToPascalIdentifier(raw);
        string camel = char.ToLowerInvariant(pascal[0]) + pascal[1..];
        return keywords.Contains(camel) ? camel + "Value" : camel;
    }

    private static string AllocateUniqueName(HashSet<string> used, string candidate)
    {
        string value = candidate;
        int suffix = 2;
        while (!used.Add(value))
        {
            value = candidate + suffix.ToString(CultureInfo.InvariantCulture);
            suffix++;
        }
        return value;
    }

    internal static string QuoteLiteral(string raw)
    {
        StringBuilder sb = new(raw.Length + 4);
        sb.Append('"');
        foreach (char ch in raw)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < ' ')
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
