namespace Nealytics.Engine.Features.ReloadConfiguration;

using Nealytics.Engine.Infrastructure.Configuration;
using System;
using System.Collections.Generic;

internal static class ReloadCompatibilityGuard
{
    public static IReadOnlyList<string> Check(
        TelemetryEngineOptions current,
        StorageSchema currentStorage,
        TelemetryEngineOptions candidate,
        StorageSchema candidateStorage)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(currentStorage);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(candidateStorage);

        List<string> reasons = [];
        CheckTopology(current, candidate, reasons);
        CheckDimensions(currentStorage.Dimensions, candidateStorage.Dimensions, reasons);
        CheckMeasures(currentStorage.Measures, candidateStorage.Measures, reasons);
        CheckTenantAttributes(currentStorage.TenantAttributes, candidateStorage.TenantAttributes, reasons);
        CheckReferenceTables(currentStorage.ReferenceTables, candidateStorage.ReferenceTables, reasons);
        CheckRollups(currentStorage.Rollups, candidateStorage.Rollups, reasons);
        return reasons;
    }

    public static bool RequiresStorageReconciliation(
        TelemetryEngineOptions current,
        StorageSchema currentStorage,
        TelemetryEngineOptions candidate,
        StorageSchema candidateStorage)
    {
        foreach (Dimension dimension in candidateStorage.Dimensions.Active)
        {
            if (!currentStorage.Dimensions.IsActive(dimension.Name))
            {
                return true;
            }
        }
        foreach (Measure measure in candidateStorage.Measures.Active)
        {
            if (!currentStorage.Measures.IsActive(measure.Name))
            {
                return true;
            }
        }
        if (!currentStorage.TenantAttributes.Enabled && candidateStorage.TenantAttributes.Enabled)
        {
            return true;
        }
        if (!(currentStorage.ReferenceTables?.Enabled ?? false) && (candidateStorage.ReferenceTables?.Enabled ?? false))
        {
            return true;
        }
        foreach (Rollup rollup in candidateStorage.Rollups.Declared)
        {
            if (!ContainsRollup(currentStorage.Rollups.Declared, rollup.Name))
            {
                return true;
            }
        }
        if (current.RetentionDays != candidate.RetentionDays)
        {
            return true;
        }
        return !EventTypeRetentionEquals(current.EventTypeRetention, candidate.EventTypeRetention);
    }

    private static void CheckTopology(
        TelemetryEngineOptions current,
        TelemetryEngineOptions candidate,
        List<string> reasons)
    {
        CheckString(reasons, "topology:ClickHouseConnectionString", current.ClickHouseConnectionString, candidate.ClickHouseConnectionString);
        CheckString(reasons, "topology:ClusterName", current.ClusterName, candidate.ClusterName);
        CheckString(reasons, "topology:WriteAheadLogDirectory", current.WriteAheadLogDirectory, candidate.WriteAheadLogDirectory);
        CheckString(reasons, "topology:WalIoBackend", current.WalIoBackend, candidate.WalIoBackend);
        CheckInt(reasons, "topology:WalRingEntries", current.WalRingEntries, candidate.WalRingEntries);
        CheckInt(reasons, "topology:WalFileBufferBytes", current.WalFileBufferBytes, candidate.WalFileBufferBytes);
        CheckLong(reasons, "topology:WalMaxBacklogBytes", current.WalMaxBacklogBytes, candidate.WalMaxBacklogBytes);
        CheckInt(reasons, "topology:WalMaxPendingRecords", current.WalMaxPendingRecords, candidate.WalMaxPendingRecords);
        CheckInt(reasons, "topology:WalMaxPendingBytes", current.WalMaxPendingBytes, candidate.WalMaxPendingBytes);
        CheckInt(reasons, "topology:WalMaxRecordBytes", current.WalMaxRecordBytes, candidate.WalMaxRecordBytes);
        CheckInt(reasons, "topology:WalMaxFlushRecords", current.WalMaxFlushRecords, candidate.WalMaxFlushRecords);
        CheckInt(reasons, "topology:WalMaxFlushBytes", current.WalMaxFlushBytes, candidate.WalMaxFlushBytes);
        CheckInt(reasons, "topology:MemoryChannelCapacity", current.MemoryChannelCapacity, candidate.MemoryChannelCapacity);
        CheckInt(reasons, "topology:MemoryChannelByteCapacity", current.MemoryChannelByteCapacity, candidate.MemoryChannelByteCapacity);
        CheckInt(reasons, "topology:DatabaseBatchByteCapacity", current.DatabaseBatchByteCapacity, candidate.DatabaseBatchByteCapacity);
        CheckInt(reasons, "topology:DatabaseBatchCommitSize", current.DatabaseBatchCommitSize, candidate.DatabaseBatchCommitSize);
        CheckInt(reasons, "topology:DeliveryJournalMaxRecords", current.DeliveryJournalMaxRecords, candidate.DeliveryJournalMaxRecords);
        CheckLong(reasons, "topology:DeliveryJournalMaxBytes", current.DeliveryJournalMaxBytes, candidate.DeliveryJournalMaxBytes);
        CheckInt(reasons, "topology:DeliveryRetryMaxAgeSeconds", current.DeliveryRetryMaxAgeSeconds, candidate.DeliveryRetryMaxAgeSeconds);
        CheckBool(reasons, "topology:EnableAsyncInsert", current.EnableAsyncInsert, candidate.EnableAsyncInsert);
        CheckBool(reasons, "topology:EnableWireCompression", current.EnableWireCompression, candidate.EnableWireCompression);
        CheckString(reasons, "topology:IngestionExecutionPath", current.IngestionExecutionPath, candidate.IngestionExecutionPath);
        CheckInt(reasons, "topology:MaxConcurrentIngestionRequests", current.MaxConcurrentIngestionRequests, candidate.MaxConcurrentIngestionRequests);
        CheckLong(reasons, "topology:IngestionRequestByteBudget", current.IngestionRequestByteBudget, candidate.IngestionRequestByteBudget);
        CheckInt(reasons, "topology:MaxRequestBodyBytes", current.MaxRequestBodyBytes, candidate.MaxRequestBodyBytes);
        CheckInt(reasons, "topology:MaxConcurrentConnections", current.MaxConcurrentConnections, candidate.MaxConcurrentConnections);
        CheckBool(reasons, "topology:EnableRequestDecompression", current.EnableRequestDecompression, candidate.EnableRequestDecompression);
        CheckInt(reasons, "topology:RateLimitPermitCount", current.RateLimitPermitCount, candidate.RateLimitPermitCount);
        CheckInt(reasons, "topology:RateLimitWindowSeconds", current.RateLimitWindowSeconds, candidate.RateLimitWindowSeconds);
        CheckInt(reasons, "topology:RateLimitQueueSize", current.RateLimitQueueSize, candidate.RateLimitQueueSize);
        CheckString(reasons, "topology:CorsAllowedOrigins", current.CorsAllowedOrigins, candidate.CorsAllowedOrigins);
        CheckBool(reasons, "topology:EnablePrometheusScrape", current.EnablePrometheusScrape, candidate.EnablePrometheusScrape);
        CheckString(reasons, "topology:JwtIssuer", current.JwtIssuer, candidate.JwtIssuer);
        CheckString(reasons, "topology:JwtAudience", current.JwtAudience, candidate.JwtAudience);
        CheckString(reasons, "topology:JwtPublicKeyPem", current.JwtPublicKeyPem, candidate.JwtPublicKeyPem);
        CheckString(reasons, "topology:JwtJwksUrl", current.JwtJwksUrl, candidate.JwtJwksUrl);
        CheckInt(reasons, "topology:JwtJwksRefreshMinutes", current.JwtJwksRefreshMinutes, candidate.JwtJwksRefreshMinutes);
        CheckString(reasons, "topology:JwtSymmetricKey", current.JwtSymmetricKey, candidate.JwtSymmetricKey);
        CheckInt(reasons, "topology:JwtClockSkewSeconds", current.JwtClockSkewSeconds, candidate.JwtClockSkewSeconds);
        CheckString(reasons, "topology:ReadScopeClaim", current.ReadScopeClaim, candidate.ReadScopeClaim);
        CheckBool(reasons, "topology:AllowLegacyProjectSchema", current.AllowLegacyProjectSchema, candidate.AllowLegacyProjectSchema);
        CheckInt(reasons, "topology:MaxProjectSchemas", current.MaxProjectSchemas, candidate.MaxProjectSchemas);
        CheckInt(reasons, "topology:ConnectionPoolSize", current.ConnectionPoolSize, candidate.ConnectionPoolSize);
        CheckInt(reasons, "topology:UnpooledConnectionLimit", current.UnpooledConnectionLimit, candidate.UnpooledConnectionLimit);
        CheckInt(reasons, "topology:WriteConnectionPoolSize", current.WriteConnectionPoolSize, candidate.WriteConnectionPoolSize);
        CheckInt(reasons, "topology:ProbeConnectionPoolSize", current.ProbeConnectionPoolSize, candidate.ProbeConnectionPoolSize);
        CheckInt(reasons, "topology:MaintenanceConnectionPoolSize", current.MaintenanceConnectionPoolSize, candidate.MaintenanceConnectionPoolSize);
        CheckInt(reasons, "topology:ConnectionAcquireTimeoutSeconds", current.ConnectionAcquireTimeoutSeconds, candidate.ConnectionAcquireTimeoutSeconds);
        CheckInt(reasons, "topology:ProbeTimeoutSeconds", current.ProbeTimeoutSeconds, candidate.ProbeTimeoutSeconds);
        CheckInt(reasons, "topology:ConnectionMaxIdleSeconds", current.ConnectionMaxIdleSeconds, candidate.ConnectionMaxIdleSeconds);
        CheckBool(reasons, "topology:EnableCsvImport", current.EnableCsvImport, candidate.EnableCsvImport);
        CheckBool(reasons, "topology:EnableParquetImport", current.EnableParquetImport, candidate.EnableParquetImport);
        CheckInt(reasons, "topology:MaxParquetImportBytes", current.MaxParquetImportBytes, candidate.MaxParquetImportBytes);
        CheckBool(reasons, "topology:EnableNdjsonImport", current.EnableNdjsonImport, candidate.EnableNdjsonImport);
        CheckInt(reasons, "topology:ImportMaxConcurrency", current.ImportMaxConcurrency, candidate.ImportMaxConcurrency);
        CheckBool(reasons, "topology:EnableImportJobs", current.EnableImportJobs, candidate.EnableImportJobs);
        CheckInt(reasons, "topology:ImportJobMaxJobs", current.ImportJobMaxJobs, candidate.ImportJobMaxJobs);
        CheckInt(reasons, "topology:ImportMaxCompressedBytes", current.ImportMaxCompressedBytes, candidate.ImportMaxCompressedBytes);
        CheckLong(reasons, "topology:ImportMaxDecompressedBytes", current.ImportMaxDecompressedBytes, candidate.ImportMaxDecompressedBytes);
        CheckInt(reasons, "topology:ImportMaxDecompressionRatio", current.ImportMaxDecompressionRatio, candidate.ImportMaxDecompressionRatio);
        CheckBool(reasons, "topology:EnableQuarantine", current.EnableQuarantine, candidate.EnableQuarantine);
        CheckInt(reasons, "topology:QuarantineMaxRecords", current.QuarantineMaxRecords, candidate.QuarantineMaxRecords);
        CheckInt(reasons, "topology:QuarantineMaxPayloadBytes", current.QuarantineMaxPayloadBytes, candidate.QuarantineMaxPayloadBytes);
        CheckBool(reasons, "topology:EnableQueryResultCache", current.EnableQueryResultCache, candidate.EnableQueryResultCache);
        CheckInt(reasons, "topology:QueryResultCacheMaxBytes", current.QueryResultCacheMaxBytes, candidate.QueryResultCacheMaxBytes);
        CheckInt(reasons, "topology:QueryResultCacheMaxEntryBytes", current.QueryResultCacheMaxEntryBytes, candidate.QueryResultCacheMaxEntryBytes);
        CheckInt(reasons, "topology:QueryResultCacheTtlSeconds", current.QueryResultCacheTtlSeconds, candidate.QueryResultCacheTtlSeconds);
        CheckInt(reasons, "topology:MaxConcurrentQueriesPerProject", current.MaxConcurrentQueriesPerProject, candidate.MaxConcurrentQueriesPerProject);
        CheckInt(reasons, "topology:MaxConcurrentQueriesPerTenant", current.MaxConcurrentQueriesPerTenant, candidate.MaxConcurrentQueriesPerTenant);
        CheckInt(reasons, "topology:QueryMaxExecutionSeconds", current.QueryMaxExecutionSeconds, candidate.QueryMaxExecutionSeconds);
        CheckLong(reasons, "topology:QueryMaxRowsToRead", current.QueryMaxRowsToRead, candidate.QueryMaxRowsToRead);
        CheckLong(reasons, "topology:QueryMaxBytesToRead", current.QueryMaxBytesToRead, candidate.QueryMaxBytesToRead);
        CheckBool(reasons, "topology:BackfillRollups", current.BackfillRollups, candidate.BackfillRollups);
        CheckInt(reasons, "topology:BackfillSessionsPerSlice", current.BackfillSessionsPerSlice, candidate.BackfillSessionsPerSlice);
        if (string.IsNullOrWhiteSpace(candidate.AdminReloadKey))
        {
            reasons.Add("topology:AdminReloadKey");
        }
        if (!KafkaEquals(current.Kafka, candidate.Kafka))
        {
            reasons.Add("topology:Kafka");
        }
        if (!KafkaSourceListEquals(current.KafkaSources, candidate.KafkaSources))
        {
            reasons.Add("topology:KafkaSources");
        }
        if (!HttpSourceListEquals(current.HttpSources, candidate.HttpSources))
        {
            reasons.Add("topology:HttpSources");
        }
        if (!GcsSourceListEquals(current.GcsSources, candidate.GcsSources))
        {
            reasons.Add("topology:GcsSources");
        }
        CheckBool(reasons, "topology:EnableOutboundSinks", current.EnableOutboundSinks, candidate.EnableOutboundSinks);
        CheckInt(reasons, "topology:OutboundSinkMaxJobs", current.OutboundSinkMaxJobs, candidate.OutboundSinkMaxJobs);
        CheckInt(reasons, "topology:OutboundSinkMaxRows", current.OutboundSinkMaxRows, candidate.OutboundSinkMaxRows);
        CheckInt(reasons, "topology:OutboundSinkMaxPartBytes", current.OutboundSinkMaxPartBytes, candidate.OutboundSinkMaxPartBytes);
        if (!S3SourceListEquals(current.S3Sources, candidate.S3Sources))
        {
            reasons.Add("topology:S3Sources");
        }
        if (!OutboundSinkListEquals(current.OutboundSinks, candidate.OutboundSinks))
        {
            reasons.Add("topology:OutboundSinks");
        }
        CheckBool(reasons, "topology:EnablePostgresCdc", current.EnablePostgresCdc, candidate.EnablePostgresCdc);
        if (!PostgresCdcSourceListEquals(current.PostgresCdcSources, candidate.PostgresCdcSources))
        {
            reasons.Add("topology:PostgresCdcSources");
        }
        CheckBool(reasons, "topology:EnableMcpServer", current.EnableMcpServer, candidate.EnableMcpServer);
        CheckInt(reasons, "topology:McpMaxRequestBytes", current.McpMaxRequestBytes, candidate.McpMaxRequestBytes);
    }

    private static void CheckDimensions(DimensionRegistry current, DimensionRegistry candidate, List<string> reasons)
    {
        Dictionary<string, Dimension> candidateMap = new(StringComparer.Ordinal);
        foreach (Dimension dim in candidate.Declared)
        {
            candidateMap[dim.Name] = dim;
        }
        foreach (Dimension dim in current.Declared)
        {
            if (!candidateMap.TryGetValue(dim.Name, out Dimension? next)
                || !string.Equals(dim.ClickHouseType, next.ClickHouseType, StringComparison.Ordinal)
                || !string.Equals(dim.DefaultExpression, next.DefaultExpression, StringComparison.Ordinal))
            {
                reasons.Add($"dimension_removed_or_type_changed:{dim.Name}");
            }
        }
    }

    private static void CheckMeasures(MeasureRegistry current, MeasureRegistry candidate, List<string> reasons)
    {
        Dictionary<string, Measure> candidateMap = new(StringComparer.Ordinal);
        foreach (Measure measure in candidate.Declared)
        {
            candidateMap[measure.Name] = measure;
        }
        foreach (Measure measure in current.Declared)
        {
            if (!candidateMap.TryGetValue(measure.Name, out Measure? next)
                || !string.Equals(measure.ClickHouseType, next.ClickHouseType, StringComparison.Ordinal))
            {
                reasons.Add($"measure_removed_or_type_changed:{measure.Name}");
            }
        }
    }

    private static void CheckTenantAttributes(
        TenantAttributeRegistry current,
        TenantAttributeRegistry candidate,
        List<string> reasons)
    {
        foreach (string attribute in current.Declared)
        {
            if (!candidate.IsDeclared(attribute))
            {
                reasons.Add($"tenant_attribute_removed:{attribute}");
            }
        }
    }

    private static void CheckReferenceTables(
        ReferenceTableRegistry? current,
        ReferenceTableRegistry? candidate,
        List<string> reasons)
    {
        if (current is null || !current.Enabled)
        {
            return;
        }

        foreach (ReferenceTable table in current.Declared)
        {
            ReferenceTable? next = candidate?.Find(table.Name);
            if (next is null || !string.Equals(table.JoinColumn, next.JoinColumn, StringComparison.Ordinal))
            {
                reasons.Add($"reference_table_removed_or_modified:{table.Name}");
                continue;
            }

            foreach (string attr in table.Attributes)
            {
                if (!next.HasAttribute(attr))
                {
                    reasons.Add($"reference_attribute_removed:{table.Name}.{attr}");
                }
            }
        }
    }

    private static void CheckRollups(RollupRegistry current, RollupRegistry candidate, List<string> reasons)
    {
        Dictionary<string, Rollup> candidateMap = new(StringComparer.Ordinal);
        foreach (Rollup rollup in candidate.Declared)
        {
            candidateMap[rollup.Name] = rollup;
        }
        foreach (Rollup rollup in current.Declared)
        {
            if (!candidateMap.TryGetValue(rollup.Name, out Rollup? next)
                || !string.Equals(RollupRegistry.BuildTableDdl(rollup), RollupRegistry.BuildTableDdl(next), StringComparison.Ordinal)
                || !string.Equals(RollupRegistry.BuildViewDdl(rollup), RollupRegistry.BuildViewDdl(next), StringComparison.Ordinal))
            {
                reasons.Add($"rollup_removed_or_modified:{rollup.Name}");
            }
        }
    }

    private static bool ContainsRollup(IReadOnlyList<Rollup> rollups, string name)
    {
        for (int i = 0; i < rollups.Count; i++)
        {
            if (string.Equals(rollups[i].Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static void CheckString(List<string> reasons, string code, string? left, string? right)
    {
        if (!string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.Ordinal))
        {
            reasons.Add(code);
        }
    }

    private static void CheckInt(List<string> reasons, string code, int left, int right)
    {
        if (left != right)
        {
            reasons.Add(code);
        }
    }

    private static void CheckLong(List<string> reasons, string code, long left, long right)
    {
        if (left != right)
        {
            reasons.Add(code);
        }
    }

    private static void CheckBool(List<string> reasons, string code, bool left, bool right)
    {
        if (left != right)
        {
            reasons.Add(code);
        }
    }

    private static bool EventTypeRetentionEquals(
        IReadOnlyList<EventTypeRetentionOptions>? left,
        IReadOnlyList<EventTypeRetentionOptions>? right)
    {
        IReadOnlyList<EventTypeRetentionOptions> a = left ?? [];
        IReadOnlyList<EventTypeRetentionOptions> b = right ?? [];
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].EventType, b[i].EventType, StringComparison.Ordinal) || a[i].Days != b[i].Days)
            {
                return false;
            }
        }
        return true;
    }

    private static bool KafkaSourceListEquals(
        IReadOnlyList<NamedKafkaSourceOptions>? left,
        IReadOnlyList<NamedKafkaSourceOptions>? right)
    {
        IReadOnlyList<NamedKafkaSourceOptions> a = left ?? [];
        IReadOnlyList<NamedKafkaSourceOptions> b = right ?? [];
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Name != b[i].Name || !KafkaEquals(a[i].ToConnectorOptions(), b[i].ToConnectorOptions()))
            {
                return false;
            }
        }
        return true;
    }

    private static bool KafkaEquals(KafkaConnectorOptions? left, KafkaConnectorOptions? right)
    {
        bool leftActive = left is not null && left.Enabled;
        bool rightActive = right is not null && right.Enabled;
        if (leftActive != rightActive)
        {
            return false;
        }
        if (!leftActive)
        {
            return true;
        }
        return left!.BootstrapServers == right!.BootstrapServers
            && left.Topic == right.Topic
            && left.GroupId == right.GroupId
            && left.ProjectKey == right.ProjectKey
            && left.InitialOffset == right.InitialOffset
            && left.SecurityProtocol == right.SecurityProtocol
            && left.SaslMechanism == right.SaslMechanism
            && left.SaslUsername == right.SaslUsername
            && left.SaslPassword == right.SaslPassword
            && left.SslCaLocation == right.SslCaLocation
            && left.MaxMessageBytes == right.MaxMessageBytes
            && left.QueueBufferKiB == right.QueueBufferKiB
            && left.MaxPollIntervalMs == right.MaxPollIntervalMs
            && left.PoisonSkipPartition == right.PoisonSkipPartition
            && left.PoisonSkipOffset == right.PoisonSkipOffset
            && left.PoisonPolicy == right.PoisonPolicy
            && SourceMappingEquals(left.SourceMapping, right.SourceMapping);
    }

    private static bool SourceMappingEquals(SourceMappingOptions? left, SourceMappingOptions? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        if (left is null || right is null || left.Fields.Count != right.Fields.Count)
        {
            return false;
        }
        foreach (KeyValuePair<string, SourceFieldOptions> pair in left.Fields)
        {
            if (!right.Fields.TryGetValue(pair.Key, out SourceFieldOptions? other)
                || !string.Equals(pair.Value.Default, other.Default, StringComparison.Ordinal)
                || !pair.Value.Path.AsSpan().SequenceEqual(other.Path))
            {
                return false;
            }
        }
        return true;
    }

    private static bool HttpSourceListEquals(IReadOnlyList<HttpSourceOptions>? left, IReadOnlyList<HttpSourceOptions>? right)
    {
        IReadOnlyList<HttpSourceOptions> a = left ?? [];
        IReadOnlyList<HttpSourceOptions> b = right ?? [];
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Name != b[i].Name || a[i].ProjectId != b[i].ProjectId || a[i].Url != b[i].Url
                || a[i].IdentityKey != b[i].IdentityKey || a[i].AllowInsecureHttp != b[i].AllowInsecureHttp
                || a[i].MaxObjectBytes != b[i].MaxObjectBytes || a[i].RequestTimeoutSeconds != b[i].RequestTimeoutSeconds
                || a[i].Format != b[i].Format || a[i].Compression != b[i].Compression
                || !DictionaryEquals(a[i].Headers, b[i].Headers))
            {
                return false;
            }
        }
        return true;
    }

    private static bool GcsSourceListEquals(IReadOnlyList<GcsSourceOptions>? left, IReadOnlyList<GcsSourceOptions>? right)
    {
        IReadOnlyList<GcsSourceOptions> a = left ?? [];
        IReadOnlyList<GcsSourceOptions> b = right ?? [];
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Name != b[i].Name || a[i].ProjectId != b[i].ProjectId || a[i].Endpoint != b[i].Endpoint
                || a[i].Bucket != b[i].Bucket || a[i].Prefix != b[i].Prefix
                || a[i].AccessKey != b[i].AccessKey || a[i].SecretKey != b[i].SecretKey
                || a[i].IdentityKey != b[i].IdentityKey || a[i].AllowInsecureHttp != b[i].AllowInsecureHttp
                || a[i].MaxObjectBytes != b[i].MaxObjectBytes || a[i].RequestTimeoutSeconds != b[i].RequestTimeoutSeconds
                || a[i].Format != b[i].Format || a[i].Compression != b[i].Compression
                || a[i].AutoSyncIntervalSeconds != b[i].AutoSyncIntervalSeconds
                || a[i].AutoSyncMaxObjectsPerPoll != b[i].AutoSyncMaxObjectsPerPoll)
            {
                return false;
            }
        }
        return true;
    }

    private static bool S3SourceListEquals(IReadOnlyList<S3SourceOptions>? left, IReadOnlyList<S3SourceOptions>? right)
    {
        IReadOnlyList<S3SourceOptions> a = left ?? [];
        IReadOnlyList<S3SourceOptions> b = right ?? [];
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Name != b[i].Name || a[i].ProjectId != b[i].ProjectId || a[i].Endpoint != b[i].Endpoint
                || a[i].Bucket != b[i].Bucket || a[i].Region != b[i].Region || a[i].Prefix != b[i].Prefix
                || a[i].AccessKey != b[i].AccessKey || a[i].SecretKey != b[i].SecretKey
                || a[i].SessionToken != b[i].SessionToken || a[i].PathStyle != b[i].PathStyle
                || a[i].AllowInsecureHttp != b[i].AllowInsecureHttp || a[i].MaxObjectBytes != b[i].MaxObjectBytes
                || a[i].RequestTimeoutSeconds != b[i].RequestTimeoutSeconds || a[i].Format != b[i].Format
                || a[i].Compression != b[i].Compression
                || a[i].AutoSyncIntervalSeconds != b[i].AutoSyncIntervalSeconds
                || a[i].AutoSyncMaxObjectsPerPoll != b[i].AutoSyncMaxObjectsPerPoll)
            {
                return false;
            }
        }
        return true;
    }

    private static bool OutboundSinkListEquals(
        IReadOnlyList<OutboundSinkOptions>? left,
        IReadOnlyList<OutboundSinkOptions>? right)
    {
        IReadOnlyList<OutboundSinkOptions> a = left ?? [];
        IReadOnlyList<OutboundSinkOptions> b = right ?? [];
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Name != b[i].Name || a[i].ProjectId != b[i].ProjectId || a[i].Provider != b[i].Provider
                || a[i].Format != b[i].Format || a[i].Compression != b[i].Compression
                || a[i].Endpoint != b[i].Endpoint || a[i].Bucket != b[i].Bucket || a[i].Container != b[i].Container
                || a[i].Region != b[i].Region || a[i].Prefix != b[i].Prefix
                || a[i].AccessKey != b[i].AccessKey || a[i].SecretKey != b[i].SecretKey || a[i].SessionToken != b[i].SessionToken
                || a[i].AccountName != b[i].AccountName || a[i].AccountKey != b[i].AccountKey
                || a[i].BootstrapServers != b[i].BootstrapServers || a[i].Topic != b[i].Topic
                || a[i].SecurityProtocol != b[i].SecurityProtocol || a[i].SaslMechanism != b[i].SaslMechanism
                || a[i].SaslUsername != b[i].SaslUsername || a[i].SaslPassword != b[i].SaslPassword
                || a[i].SslCaPem != b[i].SslCaPem || a[i].SigningSecret != b[i].SigningSecret
                || a[i].DirectoryPath != b[i].DirectoryPath || a[i].PathStyle != b[i].PathStyle
                || a[i].AllowInsecureHttp != b[i].AllowInsecureHttp || a[i].RequestTimeoutSeconds != b[i].RequestTimeoutSeconds
                || !DictionaryEquals(a[i].Headers, b[i].Headers))
            {
                return false;
            }
        }
        return true;
    }

    private static bool PostgresCdcSourceListEquals(
        IReadOnlyList<PostgresCdcSourceOptions>? left,
        IReadOnlyList<PostgresCdcSourceOptions>? right)
    {
        IReadOnlyList<PostgresCdcSourceOptions> a = left ?? [];
        IReadOnlyList<PostgresCdcSourceOptions> b = right ?? [];
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Name != b[i].Name || a[i].Enabled != b[i].Enabled || a[i].ProjectId != b[i].ProjectId
                || a[i].ProjectKey != b[i].ProjectKey || a[i].Host != b[i].Host || a[i].Port != b[i].Port
                || a[i].Database != b[i].Database || a[i].Username != b[i].Username || a[i].Password != b[i].Password
                || a[i].SslMode != b[i].SslMode || a[i].AllowInsecurePlaintext != b[i].AllowInsecurePlaintext
                || a[i].SslCaLocation != b[i].SslCaLocation || a[i].SlotName != b[i].SlotName
                || a[i].PublicationName != b[i].PublicationName || a[i].AutoCreateSlot != b[i].AutoCreateSlot
                || a[i].SnapshotMode != b[i].SnapshotMode || a[i].SnapshotBatchSize != b[i].SnapshotBatchSize
                || a[i].PollIdleMs != b[i].PollIdleMs || a[i].PoisonPolicy != b[i].PoisonPolicy
                || !PostgresCdcTableListEquals(a[i].Tables, b[i].Tables))
            {
                return false;
            }
        }
        return true;
    }

    private static bool PostgresCdcTableListEquals(
        IReadOnlyList<PostgresCdcTableBindingOptions>? left,
        IReadOnlyList<PostgresCdcTableBindingOptions>? right)
    {
        IReadOnlyList<PostgresCdcTableBindingOptions> a = left ?? [];
        IReadOnlyList<PostgresCdcTableBindingOptions> b = right ?? [];
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Schema != b[i].Schema || a[i].Table != b[i].Table || a[i].TargetKind != b[i].TargetKind
                || a[i].IncludeDeletes != b[i].IncludeDeletes || a[i].ReferenceTable != b[i].ReferenceTable
                || a[i].TenantIdColumn != b[i].TenantIdColumn || a[i].StaticTenantId != b[i].StaticTenantId
                || a[i].KeyColumn != b[i].KeyColumn || a[i].DeleteMode != b[i].DeleteMode
                || !System.Linq.Enumerable.SequenceEqual(a[i].KeyColumns ?? [], b[i].KeyColumns ?? [])
                || !SourceMappingEquals(a[i].SourceMapping, b[i].SourceMapping)
                || !DictionaryEquals(a[i].AttributeColumns, b[i].AttributeColumns))
            {
                return false;
            }
        }
        return true;
    }

    private static bool DictionaryEquals(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        if (left is null || right is null || left.Count != right.Count)
        {
            return false;
        }
        foreach (KeyValuePair<string, string> pair in left)
        {
            if (!right.TryGetValue(pair.Key, out string? other) || !string.Equals(pair.Value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }
}
