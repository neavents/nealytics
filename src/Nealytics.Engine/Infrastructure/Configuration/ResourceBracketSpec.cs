namespace Nealytics.Engine.Infrastructure.Configuration;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;

internal sealed class ResourceBracketProfile
{
    public required string Name { get; init; }
    public long MaxMemoryMiB { get; init; } = long.MaxValue;
    public double MaxCpuCores { get; init; } = 10_000.0;
    public int? MemoryChannelCapacity { get; init; }
    public int? MemoryChannelByteCapacity { get; init; }
    public int? DatabaseBatchCommitSize { get; init; }
    public int? DatabaseBatchByteCapacity { get; init; }
    public int? ConnectionPoolSize { get; init; }
    public int? UnpooledConnectionLimit { get; init; }
    public int? MaxConcurrentConnections { get; init; }
    public int? MaxConcurrentIngestionRequests { get; init; }
    public long? IngestionRequestByteBudget { get; init; }
    public int? WalMaxPendingRecords { get; init; }
    public int? WalMaxPendingBytes { get; init; }
    public int? WalMaxRecordBytes { get; init; }
    public int? WalMaxFlushRecords { get; init; }
    public int? WalMaxFlushBytes { get; init; }
    public int? WalFileBufferBytes { get; init; }
    public long? WalMaxBacklogBytes { get; init; }
    public int? DeliveryJournalMaxRecords { get; init; }
    public long? DeliveryJournalMaxBytes { get; init; }
    public int? QueryResultCacheMaxBytes { get; init; }
    public long? KestrelMaxReadBufferBytes { get; init; }
    public long? KestrelMaxWriteBufferBytes { get; init; }

    internal ResourceBracketProfile MergeWith(ResourceBracketProfile overlay) => new()
    {
        Name = Name,
        MaxMemoryMiB = overlay.MaxMemoryMiB != long.MaxValue ? overlay.MaxMemoryMiB : MaxMemoryMiB,
        MaxCpuCores = overlay.MaxCpuCores < 10_000.0 ? overlay.MaxCpuCores : MaxCpuCores,
        MemoryChannelCapacity = overlay.MemoryChannelCapacity ?? MemoryChannelCapacity,
        MemoryChannelByteCapacity = overlay.MemoryChannelByteCapacity ?? MemoryChannelByteCapacity,
        DatabaseBatchCommitSize = overlay.DatabaseBatchCommitSize ?? DatabaseBatchCommitSize,
        DatabaseBatchByteCapacity = overlay.DatabaseBatchByteCapacity ?? DatabaseBatchByteCapacity,
        ConnectionPoolSize = overlay.ConnectionPoolSize ?? ConnectionPoolSize,
        UnpooledConnectionLimit = overlay.UnpooledConnectionLimit ?? UnpooledConnectionLimit,
        MaxConcurrentConnections = overlay.MaxConcurrentConnections ?? MaxConcurrentConnections,
        MaxConcurrentIngestionRequests = overlay.MaxConcurrentIngestionRequests ?? MaxConcurrentIngestionRequests,
        IngestionRequestByteBudget = overlay.IngestionRequestByteBudget ?? IngestionRequestByteBudget,
        WalMaxPendingRecords = overlay.WalMaxPendingRecords ?? WalMaxPendingRecords,
        WalMaxPendingBytes = overlay.WalMaxPendingBytes ?? WalMaxPendingBytes,
        WalMaxRecordBytes = overlay.WalMaxRecordBytes ?? WalMaxRecordBytes,
        WalMaxFlushRecords = overlay.WalMaxFlushRecords ?? WalMaxFlushRecords,
        WalMaxFlushBytes = overlay.WalMaxFlushBytes ?? WalMaxFlushBytes,
        WalFileBufferBytes = overlay.WalFileBufferBytes ?? WalFileBufferBytes,
        WalMaxBacklogBytes = overlay.WalMaxBacklogBytes ?? WalMaxBacklogBytes,
        DeliveryJournalMaxRecords = overlay.DeliveryJournalMaxRecords ?? DeliveryJournalMaxRecords,
        DeliveryJournalMaxBytes = overlay.DeliveryJournalMaxBytes ?? DeliveryJournalMaxBytes,
        QueryResultCacheMaxBytes = overlay.QueryResultCacheMaxBytes ?? QueryResultCacheMaxBytes,
        KestrelMaxReadBufferBytes = overlay.KestrelMaxReadBufferBytes ?? KestrelMaxReadBufferBytes,
        KestrelMaxWriteBufferBytes = overlay.KestrelMaxWriteBufferBytes ?? KestrelMaxWriteBufferBytes,
    };
}

internal sealed class ResourceBracketCatalog
{
    private readonly List<ResourceBracketProfile> _ordered;
    private readonly Dictionary<string, ResourceBracketProfile> _byName;

    public ResourceBracketCatalog(List<ResourceBracketProfile> ordered)
    {
        _ordered = ordered;
        _byName = new Dictionary<string, ResourceBracketProfile>(ordered.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ordered.Count; i++)
        {
            _byName[ordered[i].Name] = ordered[i];
        }
    }

    public IReadOnlyList<ResourceBracketProfile> Ordered => _ordered;

    public bool TryGet(string name, out ResourceBracketProfile? profile) => _byName.TryGetValue(name, out profile);

    public ResourceBracketProfile SelectForHost(HostResourceSnapshot host)
    {
        int memoryMatch = _ordered.Count - 1;
        for (int i = 0; i < _ordered.Count; i++)
        {
            if (host.MemoryMiB <= _ordered[i].MaxMemoryMiB)
            {
                memoryMatch = i;
                break;
            }
        }

        int cpuMatch = _ordered.Count - 1;
        for (int i = 0; i < _ordered.Count; i++)
        {
            if (host.CpuCores <= _ordered[i].MaxCpuCores)
            {
                cpuMatch = i;
                break;
            }
        }

        return _ordered[Math.Min(memoryMatch, cpuMatch)];
    }

    public ResourceBracketCatalog MergeWith(ResourceBracketCatalog overlay)
    {
        List<ResourceBracketProfile> merged = new(_ordered.Count + overlay.Ordered.Count);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < _ordered.Count; i++)
        {
            ResourceBracketProfile existing = _ordered[i];
            if (overlay.TryGet(existing.Name, out ResourceBracketProfile? patch) && patch is not null)
            {
                merged.Add(existing.MergeWith(patch));
            }
            else
            {
                merged.Add(existing);
            }
            seen.Add(existing.Name);
        }

        for (int i = 0; i < overlay.Ordered.Count; i++)
        {
            ResourceBracketProfile added = overlay.Ordered[i];
            if (!seen.Contains(added.Name))
            {
                merged.Add(added);
            }
        }

        return new ResourceBracketCatalog(merged);
    }
}

internal static class ResourceBracketsParser
{
    internal const string EmbeddedResourceName = "Nealytics.Engine.Infrastructure.Configuration.resource-brackets.yaml";
    private static readonly Lazy<ResourceBracketCatalog> EmbeddedCatalog = new(LoadEmbeddedCore);

    public static ResourceBracketCatalog LoadEmbedded() => EmbeddedCatalog.Value;

    private static ResourceBracketCatalog LoadEmbeddedCore()
    {
        Assembly assembly = typeof(ResourceBracketsParser).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(EmbeddedResourceName);
        if (stream is null)
        {
            throw new InvalidOperationException($"Missing embedded resource '{EmbeddedResourceName}'.");
        }

        using StreamReader reader = new(stream);
        return ParseYaml(reader.ReadToEnd());
    }

    public static ResourceBracketCatalog ParseYaml(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            throw new InvalidOperationException("Resource brackets YAML cannot be empty.");
        }

        List<ResourceBracketProfile> profiles = [];
        HashSet<string> seenNames = new(StringComparer.OrdinalIgnoreCase);

        bool inBrackets = false;
        int bracketIndent = -1;
        int propertyIndent = -1;
        string? currentName = null;
        MutableProfile? current = null;

        string[] lines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            string line = lines[lineIdx];
            string stripped = StripComment(line);
            if (string.IsNullOrWhiteSpace(stripped))
            {
                continue;
            }

            int indent = CountLeadingSpaces(stripped);
            if (indent < 0)
            {
                throw new InvalidOperationException($"Tabs are not permitted in resource brackets YAML at line {lineIdx + 1}.");
            }

            string trimmed = stripped.Trim();
            int colon = trimmed.IndexOf(':');
            if (colon <= 0)
            {
                throw new InvalidOperationException($"Invalid YAML mapping entry '{trimmed}' at line {lineIdx + 1}.");
            }

            string key = trimmed[..colon].Trim();
            string rawValue = trimmed[(colon + 1)..].Trim();

            if (!inBrackets)
            {
                if (indent != 0 || !string.Equals(key, "brackets", StringComparison.Ordinal) || rawValue.Length != 0)
                {
                    throw new InvalidOperationException($"Expected top-level 'brackets:' header at line {lineIdx + 1}.");
                }
                inBrackets = true;
                continue;
            }

            if (bracketIndent < 0 || indent == bracketIndent)
            {
                if (rawValue.Length != 0)
                {
                    throw new InvalidOperationException($"Bracket entry '{key}' must start a nested mapping at line {lineIdx + 1}.");
                }
                if (indent == 0)
                {
                    throw new InvalidOperationException($"Unexpected top-level key '{key}' outside 'brackets:' at line {lineIdx + 1}.");
                }

                bracketIndent = indent;
                propertyIndent = -1;
                CommitCurrent(profiles, ref currentName, ref current);

                if (string.Equals(key, "auto", StringComparison.OrdinalIgnoreCase) || !seenNames.Add(key))
                {
                    throw new InvalidOperationException($"Invalid or duplicate resource bracket name '{key}'.");
                }

                currentName = key;
                current = new MutableProfile { Name = key };
                continue;
            }

            if (indent < bracketIndent || current is null)
            {
                throw new InvalidOperationException($"Unexpected indentation for key '{key}' at line {lineIdx + 1}.");
            }

            if (propertyIndent < 0)
            {
                propertyIndent = indent;
            }
            else if (indent != propertyIndent)
            {
                throw new InvalidOperationException($"Inconsistent indentation for property '{key}' at line {lineIdx + 1}.");
            }

            if (rawValue.Length == 0)
            {
                throw new InvalidOperationException($"Missing value for resource bracket property '{key}' in '{currentName}' at line {lineIdx + 1}.");
            }

            ApplyProperty(current, key, Unquote(rawValue), lineIdx + 1);
        }

        CommitCurrent(profiles, ref currentName, ref current);
        if (profiles.Count == 0)
        {
            throw new InvalidOperationException("Resource brackets YAML must define at least one bracket.");
        }

        return new ResourceBracketCatalog(profiles);
    }

    private static void CommitCurrent(
        List<ResourceBracketProfile> profiles,
        ref string? currentName,
        ref MutableProfile? current)
    {
        if (current is not null)
        {
            profiles.Add(current.Build());
            current = null;
            currentName = null;
        }
    }

    private static string StripComment(string line)
    {
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '#')
            {
                return line[..i];
            }
        }
        return line;
    }

    private static int CountLeadingSpaces(string line)
    {
        int count = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == ' ')
            {
                count++;
                continue;
            }
            if (c == '\t')
            {
                return -1;
            }
            break;
        }
        return count;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }
        return value;
    }

    private static int ParsePositiveInt(string value, string key, int lineNumber)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
        {
            throw new InvalidOperationException($"Resource bracket property '{key}' must be a positive integer at line {lineNumber}.");
        }
        return parsed;
    }

    private static long ParsePositiveLong(string value, string key, int lineNumber)
    {
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) || parsed <= 0)
        {
            throw new InvalidOperationException($"Resource bracket property '{key}' must be a positive 64-bit integer at line {lineNumber}.");
        }
        return parsed;
    }

    private static double ParsePositiveDouble(string value, string key, int lineNumber)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) || !double.IsFinite(parsed) || parsed <= 0)
        {
            throw new InvalidOperationException($"Resource bracket property '{key}' must be a positive number at line {lineNumber}.");
        }
        return parsed;
    }

    private static void ApplyProperty(MutableProfile target, string key, string value, int lineNumber)
    {
        switch (key)
        {
            case "max_memory_mib": target.MaxMemoryMiB = ParsePositiveLong(value, key, lineNumber); break;
            case "max_cpu_cores": target.MaxCpuCores = ParsePositiveDouble(value, key, lineNumber); break;
            case "memory_channel_capacity": target.MemoryChannelCapacity = ParsePositiveInt(value, key, lineNumber); break;
            case "memory_channel_byte_capacity": target.MemoryChannelByteCapacity = ParsePositiveInt(value, key, lineNumber); break;
            case "database_batch_commit_size": target.DatabaseBatchCommitSize = ParsePositiveInt(value, key, lineNumber); break;
            case "database_batch_byte_capacity": target.DatabaseBatchByteCapacity = ParsePositiveInt(value, key, lineNumber); break;
            case "connection_pool_size": target.ConnectionPoolSize = ParsePositiveInt(value, key, lineNumber); break;
            case "unpooled_connection_limit": target.UnpooledConnectionLimit = ParsePositiveInt(value, key, lineNumber); break;
            case "max_concurrent_connections": target.MaxConcurrentConnections = ParsePositiveInt(value, key, lineNumber); break;
            case "max_concurrent_ingestion_requests": target.MaxConcurrentIngestionRequests = ParsePositiveInt(value, key, lineNumber); break;
            case "ingestion_request_byte_budget": target.IngestionRequestByteBudget = ParsePositiveLong(value, key, lineNumber); break;
            case "wal_max_pending_records": target.WalMaxPendingRecords = ParsePositiveInt(value, key, lineNumber); break;
            case "wal_max_pending_bytes": target.WalMaxPendingBytes = ParsePositiveInt(value, key, lineNumber); break;
            case "wal_max_record_bytes": target.WalMaxRecordBytes = ParsePositiveInt(value, key, lineNumber); break;
            case "wal_max_flush_records": target.WalMaxFlushRecords = ParsePositiveInt(value, key, lineNumber); break;
            case "wal_max_flush_bytes": target.WalMaxFlushBytes = ParsePositiveInt(value, key, lineNumber); break;
            case "wal_file_buffer_bytes": target.WalFileBufferBytes = ParsePositiveInt(value, key, lineNumber); break;
            case "wal_max_backlog_bytes": target.WalMaxBacklogBytes = ParsePositiveLong(value, key, lineNumber); break;
            case "delivery_journal_max_records": target.DeliveryJournalMaxRecords = ParsePositiveInt(value, key, lineNumber); break;
            case "delivery_journal_max_bytes": target.DeliveryJournalMaxBytes = ParsePositiveLong(value, key, lineNumber); break;
            case "query_result_cache_max_bytes": target.QueryResultCacheMaxBytes = ParsePositiveInt(value, key, lineNumber); break;
            case "kestrel_max_read_buffer_bytes": target.KestrelMaxReadBufferBytes = ParsePositiveLong(value, key, lineNumber); break;
            case "kestrel_max_write_buffer_bytes": target.KestrelMaxWriteBufferBytes = ParsePositiveLong(value, key, lineNumber); break;
            default:
                throw new InvalidOperationException($"Unknown resource bracket property '{key}' at line {lineNumber}.");
        }
    }

    private sealed class MutableProfile
    {
        public required string Name { get; init; }
        public long MaxMemoryMiB { get; set; } = long.MaxValue;
        public double MaxCpuCores { get; set; } = 10_000.0;
        public int? MemoryChannelCapacity { get; set; }
        public int? MemoryChannelByteCapacity { get; set; }
        public int? DatabaseBatchCommitSize { get; set; }
        public int? DatabaseBatchByteCapacity { get; set; }
        public int? ConnectionPoolSize { get; set; }
        public int? UnpooledConnectionLimit { get; set; }
        public int? MaxConcurrentConnections { get; set; }
        public int? MaxConcurrentIngestionRequests { get; set; }
        public long? IngestionRequestByteBudget { get; set; }
        public int? WalMaxPendingRecords { get; set; }
        public int? WalMaxPendingBytes { get; set; }
        public int? WalMaxRecordBytes { get; set; }
        public int? WalMaxFlushRecords { get; set; }
        public int? WalMaxFlushBytes { get; set; }
        public int? WalFileBufferBytes { get; set; }
        public long? WalMaxBacklogBytes { get; set; }
        public int? DeliveryJournalMaxRecords { get; set; }
        public long? DeliveryJournalMaxBytes { get; set; }
        public int? QueryResultCacheMaxBytes { get; set; }
        public long? KestrelMaxReadBufferBytes { get; set; }
        public long? KestrelMaxWriteBufferBytes { get; set; }

        public ResourceBracketProfile Build() => new()
        {
            Name = Name,
            MaxMemoryMiB = MaxMemoryMiB,
            MaxCpuCores = MaxCpuCores,
            MemoryChannelCapacity = MemoryChannelCapacity,
            MemoryChannelByteCapacity = MemoryChannelByteCapacity,
            DatabaseBatchCommitSize = DatabaseBatchCommitSize,
            DatabaseBatchByteCapacity = DatabaseBatchByteCapacity,
            ConnectionPoolSize = ConnectionPoolSize,
            UnpooledConnectionLimit = UnpooledConnectionLimit,
            MaxConcurrentConnections = MaxConcurrentConnections,
            MaxConcurrentIngestionRequests = MaxConcurrentIngestionRequests,
            IngestionRequestByteBudget = IngestionRequestByteBudget,
            WalMaxPendingRecords = WalMaxPendingRecords,
            WalMaxPendingBytes = WalMaxPendingBytes,
            WalMaxRecordBytes = WalMaxRecordBytes,
            WalMaxFlushRecords = WalMaxFlushRecords,
            WalMaxFlushBytes = WalMaxFlushBytes,
            WalFileBufferBytes = WalFileBufferBytes,
            WalMaxBacklogBytes = WalMaxBacklogBytes,
            DeliveryJournalMaxRecords = DeliveryJournalMaxRecords,
            DeliveryJournalMaxBytes = DeliveryJournalMaxBytes,
            QueryResultCacheMaxBytes = QueryResultCacheMaxBytes,
            KestrelMaxReadBufferBytes = KestrelMaxReadBufferBytes,
            KestrelMaxWriteBufferBytes = KestrelMaxWriteBufferBytes,
        };
    }
}
