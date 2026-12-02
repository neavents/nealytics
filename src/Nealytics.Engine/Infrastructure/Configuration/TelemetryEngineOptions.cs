namespace Nealytics.Engine.Infrastructure.Configuration;

using System.Collections.Generic;

public sealed class DimensionOptions
{
    public string Name { get; set; } = "";

    public string Type { get; set; } = "String";

    public bool Retired { get; set; }
}

public sealed class MeasureOptions
{
    public string Name { get; set; } = "";

    public string Type { get; set; } = "";

    public string Aggregations { get; set; } = "sum,avg,min,max,count";

    public double? Minimum { get; set; }

    public double? Maximum { get; set; }

    public bool Retired { get; set; }

    public bool ServerOnly { get; set; }

    public string UnitDimension { get; set; } = "";
}

public sealed class TenantAttributeOptions
{
    public string Name { get; set; } = "";
}

public sealed class IngestionKeyOptions
{
    public string Key { get; set; } = "";

    public string Scope { get; set; } = "";

    public string ProjectId { get; set; } = "";

    public string EventTypes { get; set; } = "";
}

public sealed class ProjectKeyOptions
{
    public string Key { get; set; } = "";

    public string ProjectId { get; set; } = "";
}

public sealed class EventTypeRetentionOptions
{
    public string EventType { get; set; } = "";

    public int Days { get; set; }
}

public sealed class RollupOptions
{
    public string Name { get; set; } = "";

    public string Grain { get; set; } = "day";

    public string EventTypes { get; set; } = "";

    public string Dimensions { get; set; } = "";

    public string DistinctDimensions { get; set; } = "";

    public string Measures { get; set; } = "";

    public string TenantAttributes { get; set; } = "";
}

public sealed class TelemetryEngineOptions
{
    public List<DimensionOptions> Dimensions { get; set; } = [];

    public List<MeasureOptions> Measures { get; set; } = [];

    public List<RollupOptions> Rollups { get; set; } = [];

    public List<TenantAttributeOptions> TenantAttributes { get; set; } = [];

    public List<IngestionKeyOptions> IngestionKeys { get; set; } = [];

    public string ServerEventTypes { get; set; } = string.Empty;

    public int PublicKeyTimestampToleranceSeconds { get; set; } = 300;

    public int MaxTenantAttributeBatch { get; set; } = 10_000;

    public string AliasEventType { get; set; } = string.Empty;

    public string ClusterName { get; set; } = string.Empty;

    public string JwtIssuer { get; set; } = string.Empty;

    public string JwtAudience { get; set; } = string.Empty;

    public string JwtPublicKeyPem { get; set; } = string.Empty;

    public string JwtJwksUrl { get; set; } = string.Empty;

    public int JwtJwksRefreshMinutes { get; set; } = 60;

    public string ReadScopeClaim { get; set; } = string.Empty;

    public int MaxDimensions { get; set; } = 64;

    public int MaxMeasures { get; set; } = 64;

    public int RetentionDays { get; set; } = 90;

    public bool BackfillRollups { get; set; } = true;

    public int BackfillSessionsPerSlice { get; set; } = 50_000;

    public List<EventTypeRetentionOptions> EventTypeRetention { get; set; } = [];

    public List<ProjectKeyOptions> Projects { get; set; } = [];

    public string SchemaFile { get; set; } = string.Empty;

    public string ClickHouseConnectionString { get; set; } = "Host=127.0.0.1;Port=9000;Database=nealytics_core;";
    public string WriteAheadLogDirectory { get; set; } = "/var/log/nealytics_engine/";
    public int MemoryChannelCapacity { get; set; } = 100_000;
    public int MemoryChannelByteCapacity { get; set; } = 67_108_864;
    public int DatabaseBatchByteCapacity { get; set; } = 16_777_216;
    public long WalMaxBacklogBytes { get; set; } = 1_073_741_824;
    public int DeliveryJournalMaxRecords { get; set; } = 100_000;
    public long DeliveryJournalMaxBytes { get; set; } = 268_435_456;
    public int DeliveryRetryMaxAgeSeconds { get; set; } = 900;
    public int DatabaseBatchCommitSize { get; set; } = 10_000;
    public int ForceFlushIntervalSeconds { get; set; } = 3;
    public string AllowedProjectKeys { get; set; } = string.Empty;
    public string AdminReloadKey { get; set; } = string.Empty;
    public string JwtSymmetricKey { get; set; } = string.Empty;
    public int MaxRequestBodyBytes { get; set; } = 1_048_576;
    public int BeaconWalBatchRecords { get; set; } = 64;

    public string IngestionExecutionPath { get; set; } = "managed";
    public int MaxConcurrentIngestionRequests { get; set; } = 64;
    public long IngestionRequestByteBudget { get; set; } = 67_108_864;
    public int MaxQueryLimit { get; set; } = 10_000;
    public int RateLimitPermitCount { get; set; } = 1_000;
    public int RateLimitWindowSeconds { get; set; } = 10;
    public int RateLimitQueueSize { get; set; } = 500;
    public string CorsAllowedOrigins { get; set; } = string.Empty;
    public int JwtClockSkewSeconds { get; set; } = 30;
    public int MaxInsertRetries { get; set; } = 5;
    public int RetryBackoffCeilingMs { get; set; } = 30_000;
    public int DefaultSessionQueryRangeHours { get; set; } = 24;
    public int ConnectionPoolSize { get; set; } = 16;
    public int UnpooledConnectionLimit { get; set; } = 16;
    public int WriteConnectionPoolSize { get; set; } = 1;
    public int ProbeConnectionPoolSize { get; set; } = 1;
    public int MaintenanceConnectionPoolSize { get; set; } = 1;
    public int ConnectionAcquireTimeoutSeconds { get; set; } = 10;
    public int ProbeTimeoutSeconds { get; set; } = 2;

    public int ConnectionMaxIdleSeconds { get; set; } = 300;
    public int WalReplayRetryDelayMs { get; set; } = 10_000;
    public int WalFileBufferBytes { get; set; } = 65_536;
    public string WalIoBackend { get; set; } = "managed";
    public int WalRingEntries { get; set; } = 8;
    public int WalMaxPendingRecords { get; set; } = 4_096;
    public int WalMaxPendingBytes { get; set; } = 33_554_432;
    public int WalMaxRecordBytes { get; set; } = 16_777_216;
    public int WalMaxFlushRecords { get; set; } = 256;
    public int WalMaxFlushBytes { get; set; } = 16_777_216;
    public bool EnableWireCompression { get; set; } = true;
    public bool EnableAsyncInsert { get; set; } = false;
    public int MaxConcurrentConnections { get; set; } = 20_000;
    public bool EnableRequestDecompression { get; set; } = true;
    public bool EnablePrometheusScrape { get; set; } = false;

    public List<ProjectSchemaOptions> ProjectSchemas { get; set; } = [];
    public int MaxProjectSchemas { get; set; } = 128;
    public bool AllowLegacyProjectSchema { get; set; }
    public bool EnableAnalyticsRollupPlanning { get; set; }
    public bool AnalyticsRollupSourceIsAppendOnly { get; set; }

    public List<ComputedDimensionOptions> ComputedDimensions { get; set; } = [];
    public int MaxComputedDimensions { get; set; } = 32;

    public List<NamedMetricOptions> NamedMetrics { get; set; } = [];
    public int MaxNamedMetrics { get; set; } = 128;

    public List<EventSegmentOptions> EventSegments { get; set; } = [];
    public int MaxEventSegments { get; set; } = 128;

    public List<ActorCohortOptions> ActorCohorts { get; set; } = [];
    public int MaxActorCohorts { get; set; } = 32;

    public List<ReferenceTableOptions> ReferenceTables { get; set; } = [];
    public int MaxReferenceTables { get; set; } = 16;
    public int MaxReferenceRowBatch { get; set; } = 10_000;

    public List<SavedReportOptions> SavedReports { get; set; } = [];
    public int MaxSavedReports { get; set; } = 128;
    public KafkaConnectorOptions? Kafka { get; set; }
    public List<NamedKafkaSourceOptions> KafkaSources { get; set; } = [];

    public bool EnableCsvImport { get; set; }
    public Dictionary<string, SourceMappingOptions> CsvSourceMappings { get; set; } = [];
    public bool EnableParquetImport { get; set; }
    public int MaxParquetImportBytes { get; set; } = 67_108_864;
    public Dictionary<string, SourceMappingOptions> ParquetSourceMappings { get; set; } = [];
    public bool EnableNdjsonImport { get; set; }
    public Dictionary<string, SourceMappingOptions> NdjsonSourceMappings { get; set; } = [];
    public int ImportMaxLineBytes { get; set; } = 65_536;
    public int ImportMaxRecords { get; set; } = 1_000;
    public int ImportMaxConcurrency { get; set; } = 2;
    public bool EnableImportJobs { get; set; }
    public int ImportJobMaxJobs { get; set; } = 256;
    public int ImportMaxCompressedBytes { get; set; } = 16_777_216;
    public long ImportMaxDecompressedBytes { get; set; } = 67_108_864;
    public int ImportMaxDecompressionRatio { get; set; } = 32;
    public List<GcsSourceOptions> GcsSources { get; set; } = [];
    public List<HttpSourceOptions> HttpSources { get; set; } = [];
    public List<S3SourceOptions> S3Sources { get; set; } = [];
    public bool EnableOutboundSinks { get; set; }
    public int OutboundSinkMaxJobs { get; set; } = 256;
    public int OutboundSinkMaxRows { get; set; } = 100_000;
    public int OutboundSinkMaxPartBytes { get; set; } = 16_777_216;
    public List<OutboundSinkOptions> OutboundSinks { get; set; } = [];
    public bool EnablePostgresCdc { get; set; }
    public List<PostgresCdcSourceOptions> PostgresCdcSources { get; set; } = [];
    public int MaxConcurrentQueriesPerProject { get; set; } = 64;
    public int MaxConcurrentQueriesPerTenant { get; set; } = 32;
    public int QueryMaxExecutionSeconds { get; set; }
    public long QueryMaxRowsToRead { get; set; }
    public long QueryMaxBytesToRead { get; set; }
    public bool EnableQueryResultCache { get; set; }
    public int QueryResultCacheMaxBytes { get; set; } = 67_108_864;
    public int QueryResultCacheMaxEntryBytes { get; set; } = 262_144;
    public int QueryResultCacheTtlSeconds { get; set; } = 15;
    public bool EnableQuarantine { get; set; }
    public int QuarantineMaxRecords { get; set; } = 512;
    public int QuarantineMaxPayloadBytes { get; set; } = 16_384;
    public bool EnableMcpServer { get; set; }
    public int McpMaxRequestBytes { get; set; } = 32_768;
    public string ResourceBracket { get; set; } = "auto";
    public string ResourceBracketsFile { get; set; } = string.Empty;
    public long KestrelMaxReadBufferBytes { get; set; } = 65_536;
    public long KestrelMaxWriteBufferBytes { get; set; } = 65_536;
}
