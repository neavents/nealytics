namespace Nealytics.Engine.Infrastructure.Configuration;

using System;
using System.IO;
using Microsoft.Extensions.Configuration;

internal readonly record struct ResolvedResourceBracket(
    string BracketName,
    bool AutoSelected,
    HostResourceSnapshot Host);

internal static class ResourceBracketApplier
{
    private const long MaxOverrideFileBytes = 1024 * 1024;

    public static ResolvedResourceBracket Apply(
        TelemetryEngineOptions options,
        IConfiguration section,
        string basePath)
    {
        HostResourceSnapshot host = HostResourceDetector.Detect();
        return Apply(options, section, basePath, host);
    }

    internal static ResolvedResourceBracket Apply(
        TelemetryEngineOptions options,
        IConfiguration section,
        string basePath,
        HostResourceSnapshot host)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(section);

        ResourceBracketCatalog catalog = ResourceBracketsParser.LoadEmbedded();

        if (!string.IsNullOrWhiteSpace(options.ResourceBracketsFile))
        {
            string resolvedPath = Path.IsPathRooted(options.ResourceBracketsFile)
                ? options.ResourceBracketsFile
                : Path.GetFullPath(Path.Combine(basePath, options.ResourceBracketsFile));

            if (!File.Exists(resolvedPath))
            {
                throw new InvalidOperationException("Configured TelemetryEngine:ResourceBracketsFile does not exist.");
            }

            FileInfo info = new(resolvedPath);
            if (info.Length > MaxOverrideFileBytes)
            {
                throw new InvalidOperationException("Configured TelemetryEngine:ResourceBracketsFile exceeds 1 MiB limit.");
            }

            ResourceBracketCatalog overlay = ResourceBracketsParser.ParseYaml(File.ReadAllText(resolvedPath));
            catalog = catalog.MergeWith(overlay);
        }

        string requested = string.IsNullOrWhiteSpace(options.ResourceBracket)
            ? "auto"
            : options.ResourceBracket.Trim();

        bool autoSelected = string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase);
        ResourceBracketProfile chosen;

        if (autoSelected)
        {
            chosen = catalog.SelectForHost(host);
        }
        else if (!catalog.TryGet(requested, out ResourceBracketProfile? explicitProfile) || explicitProfile is null)
        {
            throw new InvalidOperationException($"Unknown TelemetryEngine:ResourceBracket '{requested}'.");
        }
        else
        {
            chosen = explicitProfile;
        }

        ApplyBracketDefaults(options, section, chosen);
        options.ResourceBracket = chosen.Name;
        return new ResolvedResourceBracket(chosen.Name, autoSelected, host);
    }

    private static void ApplyBracketDefaults(
        TelemetryEngineOptions options,
        IConfiguration section,
        ResourceBracketProfile profile)
    {
        if (profile.MemoryChannelCapacity is int mcc && !HasExplicit(section, nameof(TelemetryEngineOptions.MemoryChannelCapacity)))
            options.MemoryChannelCapacity = mcc;
        if (profile.MemoryChannelByteCapacity is int mcbc && !HasExplicit(section, nameof(TelemetryEngineOptions.MemoryChannelByteCapacity)))
            options.MemoryChannelByteCapacity = mcbc;
        if (profile.DatabaseBatchCommitSize is int dbcs && !HasExplicit(section, nameof(TelemetryEngineOptions.DatabaseBatchCommitSize)))
            options.DatabaseBatchCommitSize = dbcs;
        if (profile.DatabaseBatchByteCapacity is int dbbc && !HasExplicit(section, nameof(TelemetryEngineOptions.DatabaseBatchByteCapacity)))
            options.DatabaseBatchByteCapacity = dbbc;
        if (profile.ConnectionPoolSize is int cps && !HasExplicit(section, nameof(TelemetryEngineOptions.ConnectionPoolSize)))
            options.ConnectionPoolSize = cps;
        if (profile.UnpooledConnectionLimit is int ucl && !HasExplicit(section, nameof(TelemetryEngineOptions.UnpooledConnectionLimit)))
            options.UnpooledConnectionLimit = ucl;
        if (profile.MaxConcurrentConnections is int maxConn && !HasExplicit(section, nameof(TelemetryEngineOptions.MaxConcurrentConnections)))
            options.MaxConcurrentConnections = maxConn;
        if (profile.MaxConcurrentIngestionRequests is int maxIng && !HasExplicit(section, nameof(TelemetryEngineOptions.MaxConcurrentIngestionRequests)))
            options.MaxConcurrentIngestionRequests = maxIng;
        if (profile.IngestionRequestByteBudget is long irbb && !HasExplicit(section, nameof(TelemetryEngineOptions.IngestionRequestByteBudget)))
            options.IngestionRequestByteBudget = irbb;
        if (profile.WalMaxPendingRecords is int wmpr && !HasExplicit(section, nameof(TelemetryEngineOptions.WalMaxPendingRecords)))
            options.WalMaxPendingRecords = wmpr;
        if (profile.WalMaxPendingBytes is int wmpb && !HasExplicit(section, nameof(TelemetryEngineOptions.WalMaxPendingBytes)))
            options.WalMaxPendingBytes = wmpb;
        if (profile.WalMaxRecordBytes is int wmrb && !HasExplicit(section, nameof(TelemetryEngineOptions.WalMaxRecordBytes)))
            options.WalMaxRecordBytes = wmrb;
        if (profile.WalMaxFlushRecords is int wmfr && !HasExplicit(section, nameof(TelemetryEngineOptions.WalMaxFlushRecords)))
            options.WalMaxFlushRecords = wmfr;
        if (profile.WalMaxFlushBytes is int wmfb && !HasExplicit(section, nameof(TelemetryEngineOptions.WalMaxFlushBytes)))
            options.WalMaxFlushBytes = wmfb;
        if (profile.WalFileBufferBytes is int wfbb && !HasExplicit(section, nameof(TelemetryEngineOptions.WalFileBufferBytes)))
            options.WalFileBufferBytes = wfbb;
        if (profile.WalMaxBacklogBytes is long wmbb && !HasExplicit(section, nameof(TelemetryEngineOptions.WalMaxBacklogBytes)))
            options.WalMaxBacklogBytes = wmbb;
        if (profile.DeliveryJournalMaxRecords is int djmr && !HasExplicit(section, nameof(TelemetryEngineOptions.DeliveryJournalMaxRecords)))
            options.DeliveryJournalMaxRecords = djmr;
        if (profile.DeliveryJournalMaxBytes is long djmb && !HasExplicit(section, nameof(TelemetryEngineOptions.DeliveryJournalMaxBytes)))
            options.DeliveryJournalMaxBytes = djmb;
        if (profile.QueryResultCacheMaxBytes is int qrcmb && !HasExplicit(section, nameof(TelemetryEngineOptions.QueryResultCacheMaxBytes)))
            options.QueryResultCacheMaxBytes = qrcmb;
        if (profile.KestrelMaxReadBufferBytes is long kmrbb && !HasExplicit(section, nameof(TelemetryEngineOptions.KestrelMaxReadBufferBytes)))
            options.KestrelMaxReadBufferBytes = kmrbb;
        if (profile.KestrelMaxWriteBufferBytes is long kmwbb && !HasExplicit(section, nameof(TelemetryEngineOptions.KestrelMaxWriteBufferBytes)))
            options.KestrelMaxWriteBufferBytes = kmwbb;
    }

    private static bool HasExplicit(IConfiguration section, string key) =>
        section.GetSection(key).Value is not null;
}
