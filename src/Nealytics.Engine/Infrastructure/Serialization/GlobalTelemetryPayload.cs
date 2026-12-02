namespace Nealytics.Engine.Infrastructure.Serialization;

using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nealytics.Engine.Infrastructure.Storage.Delivery;
using Nealytics.Engine.Features.GetProjectTimeline;
using Nealytics.Engine.Features.GetSessionAnalytics;
using Nealytics.Engine.Features.GetEventTimeSeries;
using Nealytics.Engine.Features.GetNamedMetric;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Features.GetActiveUsers;
using Nealytics.Engine.Features.GetTopEvents;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetDistribution;
using Nealytics.Engine.Features.GetPivot;
using Nealytics.Engine.Features.GetFunnel;
using Nealytics.Engine.Features.GetRetention;
using Nealytics.Engine.Features.UpsertTenantAttributes;
using Nealytics.Engine.Features.GetSchema;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.ConfigDiffAndFixtures;
using Nealytics.Engine.Features.KafkaIngestion;
using Nealytics.Engine.Features.McpServer;
using Nealytics.Engine.Features.OpenApiAndSdk;
using Nealytics.Engine.Features.PostgresCdc;
using Nealytics.Engine.Features.PrefixSync;
using Nealytics.Engine.Features.ValidateTelemetry;

public sealed class GlobalTelemetryPayload
{
    public Guid EventId { get; set; } = Guid.NewGuid();

    [JsonInclude]
    [JsonPropertyName("_walRecordId")]
    internal Guid WalRecordId { get; set; }
    public string ProjectId { get; init; } = string.Empty;
    public string TenantId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string? UserId { get; init; }
    public string EventType { get; init; } = string.Empty;

    public string? ObjectId { get; init; }

    public Dictionary<string, string>? Dimensions { get; init; }

    public Dictionary<string, string>? Measures { get; init; }

    public uint Seq { get; init; }

    public string TrafficClass { get; init; } = string.Empty;

    public string PagePath { get; init; } = string.Empty;

    public string Referrer { get; init; } = string.Empty;

    public string DeviceClass { get; init; } = string.Empty;
    public string Os { get; init; } = string.Empty;
    public string Browser { get; init; } = string.Empty;
    public string Country { get; init; } = string.Empty;

    public string MetadataJson { get; set; } = "{}";
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GlobalTelemetryPayload))]
[JsonSerializable(typeof(Nealytics.Engine.Features.KafkaIngestion.KafkaSourceHealthResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.ImportNdjson.NdjsonImportResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.ImportJobs.ImportJobState))]
[JsonSerializable(typeof(Nealytics.Engine.Features.ImportJobs.ImportJobResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.ImportJobs.ImportJobPage))]
[JsonSerializable(typeof(Nealytics.Engine.Features.ImportJobs.ImportJobError))]
[JsonSerializable(typeof(Nealytics.Engine.Features.ImportJobs.ImportJobReconcileRequest))]
[JsonSerializable(typeof(Nealytics.Engine.Features.ValidateConfiguration.ConfigurationValidationResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.Quarantine.QuarantineEntry))]
[JsonSerializable(typeof(Nealytics.Engine.Features.Quarantine.QuarantineItemResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.Quarantine.QuarantineDetailResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.Quarantine.QuarantinePageResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.Quarantine.QuarantineReplayResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.Quarantine.QuarantineErrorResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.GcsImport.GcsObjectRequest))]
[JsonSerializable(typeof(Nealytics.Engine.Features.GcsImport.GcsObjectSnapshot))]
[JsonSerializable(typeof(Nealytics.Engine.Features.HttpImport.HttpObjectSnapshot))]
[JsonSerializable(typeof(Nealytics.Engine.Features.ImportCsv.CsvImportResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.ImportParquet.ParquetImportResponse))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Nealytics.Engine.Features.S3Import.S3ObjectRequest))]
[JsonSerializable(typeof(Nealytics.Engine.Features.S3Import.S3ObjectSnapshot))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.SourceMappingOptions))]
[JsonSerializable(typeof(TelemetryDeliveryUnit))]
[JsonSerializable(typeof(List<GlobalTelemetryPayload>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(ProjectTimelineResponse))]
[JsonSerializable(typeof(GlobalTimelineItem))]
[JsonSerializable(typeof(List<GlobalTimelineItem>))]
[JsonSerializable(typeof(SessionAnalyticsResponse))]
[JsonSerializable(typeof(SessionSummaryItem))]
[JsonSerializable(typeof(List<SessionSummaryItem>))]
[JsonSerializable(typeof(EventTimeSeriesResponse))]
[JsonSerializable(typeof(NamedMetricResponse))]
[JsonSerializable(typeof(SavedReportResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.GetAnalyticsPlan.AnalyticsPlanResponse))]
[JsonSerializable(typeof(EventTimeSeriesPoint))]
[JsonSerializable(typeof(List<EventTimeSeriesPoint>))]
[JsonSerializable(typeof(ActiveUsersResponse))]
[JsonSerializable(typeof(ActiveUsersPoint))]
[JsonSerializable(typeof(List<ActiveUsersPoint>))]
[JsonSerializable(typeof(TopEventsResponse))]
[JsonSerializable(typeof(TopEventItem))]
[JsonSerializable(typeof(List<TopEventItem>))]
[JsonSerializable(typeof(BreakdownResponse))]
[JsonSerializable(typeof(BreakdownRow))]
[JsonSerializable(typeof(List<BreakdownRow>))]
[JsonSerializable(typeof(SchemaResponse))]
[JsonSerializable(typeof(SchemaDimension))]
[JsonSerializable(typeof(SchemaMeasure))]
[JsonSerializable(typeof(List<SchemaDimension>))]
[JsonSerializable(typeof(List<SchemaMeasure>))]
[JsonSerializable(typeof(SchemaEventType))]
[JsonSerializable(typeof(List<SchemaEventType>))]
[JsonSerializable(typeof(FunnelResponse))]
[JsonSerializable(typeof(FunnelStepResult))]
[JsonSerializable(typeof(FunnelSegment))]
[JsonSerializable(typeof(List<FunnelStepResult>))]
[JsonSerializable(typeof(List<FunnelSegment>))]
[JsonSerializable(typeof(ValidateTelemetryResponse))]
[JsonSerializable(typeof(PivotResponse))]
[JsonSerializable(typeof(PivotRow))]
[JsonSerializable(typeof(List<PivotRow>))]
[JsonSerializable(typeof(PivotMetricDescriptor))]
[JsonSerializable(typeof(List<PivotMetricDescriptor>))]
[JsonSerializable(typeof(double[]))]
[JsonSerializable(typeof(double?[]))]
[JsonSerializable(typeof(DistributionResponse))]
[JsonSerializable(typeof(DistributionQuantile))]
[JsonSerializable(typeof(List<DistributionQuantile>))]
[JsonSerializable(typeof(DistributionBucket))]
[JsonSerializable(typeof(List<DistributionBucket>))]
[JsonSerializable(typeof(RetentionResponse))]
[JsonSerializable(typeof(RetentionCohort))]
[JsonSerializable(typeof(List<RetentionCohort>))]
[JsonSerializable(typeof(long[]))]
[JsonSerializable(typeof(TenantAttributesPayload))]
[JsonSerializable(typeof(TenantAttributesEntry))]
[JsonSerializable(typeof(List<TenantAttributesEntry>))]
[JsonSerializable(typeof(Dictionary<string, string?>))]
[JsonSerializable(typeof(TenantAttributesResponse))]
[JsonSerializable(typeof(ReloadConfigurationResponse))]
[JsonSerializable(typeof(ReloadErrorResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.EventSegmentGroupOptions))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.ActorCohort))]
[JsonSerializable(typeof(IReadOnlyList<Nealytics.Engine.Infrastructure.Configuration.ActorCohort>))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.ActorCohortClause))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.ActorCohortOptions))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.ActorCohortClauseOptions))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.ReferenceTable))]
[JsonSerializable(typeof(IReadOnlyList<Nealytics.Engine.Infrastructure.Configuration.ReferenceTable>))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.ReferenceTableOptions))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.ReferenceAttributeOptions))]
[JsonSerializable(typeof(Nealytics.Engine.Features.UpsertReferenceTable.ReferenceTableUpsertPayload))]
[JsonSerializable(typeof(Nealytics.Engine.Features.UpsertReferenceTable.ReferenceTableRowInput))]
[JsonSerializable(typeof(List<Nealytics.Engine.Features.UpsertReferenceTable.ReferenceTableRowInput>))]
[JsonSerializable(typeof(Nealytics.Engine.Features.UpsertReferenceTable.ReferenceTableUpsertResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.OutboundSinks.OutboundExportCreateRequest))]
[JsonSerializable(typeof(Nealytics.Engine.Features.OutboundSinks.OutboundExportReconcileRequest))]
[JsonSerializable(typeof(Nealytics.Engine.Features.OutboundSinks.OutboundExportState))]
[JsonSerializable(typeof(Nealytics.Engine.Features.OutboundSinks.OutboundExportResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.OutboundSinks.OutboundExportPageResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.OutboundSinks.OutboundExportErrorResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Features.OutboundSinks.OutboundSuccessManifest))]
[JsonSerializable(typeof(KafkaSourceListResponse))]
[JsonSerializable(typeof(PrefixSyncWatermarkEntry))]
[JsonSerializable(typeof(List<PrefixSyncWatermarkEntry>))]
[JsonSerializable(typeof(PrefixSyncState))]
[JsonSerializable(typeof(PrefixSyncEnvelope))]
[JsonSerializable(typeof(PrefixSyncSourceStatus))]
[JsonSerializable(typeof(PrefixSyncStatusListResponse))]
[JsonSerializable(typeof(PostgresCdcTableProgress))]
[JsonSerializable(typeof(List<PostgresCdcTableProgress>))]
[JsonSerializable(typeof(PostgresCdcSourceCheckpoint))]
[JsonSerializable(typeof(List<PostgresCdcSourceCheckpoint>))]
[JsonSerializable(typeof(PostgresCdcCheckpointState))]
[JsonSerializable(typeof(PostgresCdcCheckpointEnvelope))]
[JsonSerializable(typeof(PostgresCdcSourceHealthResponse))]
[JsonSerializable(typeof(PostgresCdcSourceListResponse))]
[JsonSerializable(typeof(OpenApiDocumentResponse))]
[JsonSerializable(typeof(DeveloperCliErrorResponse))]
[JsonSerializable(typeof(ConfigDiffResponse))]
[JsonSerializable(typeof(FixtureSuiteDocument))]
[JsonSerializable(typeof(FixtureRunResponse))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.SavedReport))]
[JsonSerializable(typeof(Nealytics.Engine.Infrastructure.Configuration.EventSegment))]
[JsonSerializable(typeof(McpJsonRpcResponse))]
[JsonSerializable(typeof(McpJsonRpcError))]
[JsonSerializable(typeof(McpProblemResponse))]
[JsonSerializable(typeof(McpPingResult))]
[JsonSerializable(typeof(McpInitializeResult))]
[JsonSerializable(typeof(McpCapabilities))]
[JsonSerializable(typeof(McpToolsCapability))]
[JsonSerializable(typeof(McpServerInfo))]
[JsonSerializable(typeof(McpToolsListResult))]
[JsonSerializable(typeof(McpToolDefinition))]
[JsonSerializable(typeof(List<McpToolDefinition>))]
[JsonSerializable(typeof(McpCallToolResult))]
[JsonSerializable(typeof(McpContentBlock))]
[JsonSerializable(typeof(List<McpContentBlock>))]
public partial class TelemetryAotContext : JsonSerializerContext
{
    internal static readonly JsonTypeInfo<string> RelaxedString = new TelemetryAotContext(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    }).String;
}
