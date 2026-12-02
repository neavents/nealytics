namespace Nealytics.Engine.Features.ConfigDiffAndFixtures;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

internal static class ConfigDiffAnalyzer
{
    private const int MaxConfigBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };

    public static ConfigDiffResponse AnalyzeFiles(string baselinePath, string candidatePath)
    {
        TelemetryEngineOptions baseline = LoadValidatedConfig(baselinePath, "baseline");
        TelemetryEngineOptions candidate = LoadValidatedConfig(candidatePath, "candidate");
        return Analyze(baseline, candidate);
    }

    public static TelemetryEngineOptions LoadValidatedConfig(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"Missing path for {label} configuration.");
        }
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Configured {label} file does not exist.", fullPath);
        }
        FileInfo info = new(fullPath);
        if (info.Length > MaxConfigBytes)
        {
            throw new InvalidDataException($"Configured {label} file exceeds 16 MiB.");
        }
        string baseDir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        ConfigurationManager config = new();
        config.SetBasePath(baseDir);
        string rawJson = File.ReadAllText(fullPath);
        EnsureValidJsonSection(rawJson, label);
        config.AddJsonFile(Path.GetFileName(fullPath), optional: false, reloadOnChange: false);
        IConfigurationSection section = config.GetSection("TelemetryEngine");
        IConfiguration activeConfig = section.Exists() ? section : config;
        TelemetryEngineOptions options = section.Exists()
            ? (section.Get<TelemetryEngineOptions>() ?? new TelemetryEngineOptions())
            : (config.Get<TelemetryEngineOptions>() ?? new TelemetryEngineOptions());

        if (!string.IsNullOrWhiteSpace(options.SchemaFile))
        {
            string resolvedSchema = Path.IsPathRooted(options.SchemaFile)
                ? options.SchemaFile
                : Path.GetFullPath(Path.Combine(baseDir, options.SchemaFile));
            if (!File.Exists(resolvedSchema))
            {
                throw new InvalidOperationException($"Configured SchemaFile in {label} does not exist.");
            }
            ConfigurationManager merged = new();
            merged.SetBasePath(baseDir);
            merged.AddJsonFile(Path.GetFileName(fullPath), optional: false, reloadOnChange: false);
            merged.AddJsonFile(resolvedSchema, optional: false, reloadOnChange: false);
            IConfigurationSection mergedSection = merged.GetSection("TelemetryEngine");
            activeConfig = mergedSection.Exists() ? mergedSection : merged;
            options = mergedSection.Exists()
                ? (mergedSection.Get<TelemetryEngineOptions>() ?? options)
                : (merged.Get<TelemetryEngineOptions>() ?? options);
        }

        _ = ResourceBracketApplier.Apply(options, activeConfig, baseDir);
        ConfigurationValidationRunner.ValidateOptions(options);
        return options;
    }

    public static ConfigDiffResponse Analyze(TelemetryEngineOptions baseline, TelemetryEngineOptions candidate)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        ProjectCatalog baseCatalog = new(baseline, CompileDefault(baseline));
        ProjectCatalog candCatalog = new(candidate, CompileDefault(candidate));
        IReadOnlyList<string> blockingReasons = ReloadCompatibilityGuard.Check(
            baseline, baseCatalog.Storage, candidate, candCatalog.Storage);
        bool requiresStorage = ReloadCompatibilityGuard.RequiresStorageReconciliation(
            baseline, baseCatalog.Storage, candidate, candCatalog.Storage);

        List<ConfigDiffChangeItem> changes = [];
        foreach (string reason in blockingReasons)
        {
            changes.Add(new ConfigDiffChangeItem
            {
                Category = reason.StartsWith("topology:", StringComparison.Ordinal) ? "topology" : "storage",
                Severity = "breaking_or_restart_required",
                Path = reason,
                Reason = reason,
            });
        }

        DiffDimensions(baseCatalog.Storage.Dimensions, candCatalog.Storage.Dimensions, blockingReasons, changes);
        DiffMeasures(baseCatalog.Storage.Measures, candCatalog.Storage.Measures, blockingReasons, changes);
        DiffRollups(baseCatalog.Storage.Rollups, candCatalog.Storage.Rollups, blockingReasons, changes);
        DiffProjectContexts(baseCatalog, candCatalog, changes);
        DiffRuntimePolicies(baseline, candidate, changes);

        bool requiresRestart = blockingReasons.Count > 0;
        return new ConfigDiffResponse
        {
            CompatibleWithLiveReload = !requiresRestart,
            RequiresStorageMigration = requiresStorage && !requiresRestart,
            RequiresRestart = requiresRestart,
            BlockingReasons = blockingReasons,
            Changes = changes
                .OrderBy(item => item.Severity, StringComparer.Ordinal)
                .ThenBy(item => item.Path, StringComparer.Ordinal)
                .ToArray(),
        };
    }

    private static void DiffDimensions(
        DimensionRegistry current, DimensionRegistry candidate, IReadOnlyList<string> blocking, List<ConfigDiffChangeItem> changes)
    {
        foreach (Dimension d in candidate.Active)
        {
            if (!current.IsActive(d.Name) && !blocking.Any(r => r.Contains("dimension:" + d.Name, StringComparison.Ordinal)))
            {
                changes.Add(new ConfigDiffChangeItem
                {
                    Category = "schema",
                    Severity = "additive_migration",
                    Path = "Dimensions." + d.Name,
                    Reason = $"Add dimension '{d.Name}' ({d.ConfiguredType}).",
                });
            }
        }
    }

    private static void DiffMeasures(
        MeasureRegistry current, MeasureRegistry candidate, IReadOnlyList<string> blocking, List<ConfigDiffChangeItem> changes)
    {
        foreach (Measure m in candidate.Active)
        {
            if (!current.IsActive(m.Name) && !blocking.Any(r => r.Contains("measure:" + m.Name, StringComparison.Ordinal)))
            {
                changes.Add(new ConfigDiffChangeItem
                {
                    Category = "schema",
                    Severity = "additive_migration",
                    Path = "Measures." + m.Name,
                    Reason = $"Add measure '{m.Name}' ({m.ConfiguredType}).",
                });
            }
        }
    }

    private static void DiffRollups(
        RollupRegistry current, RollupRegistry candidate, IReadOnlyList<string> blocking, List<ConfigDiffChangeItem> changes)
    {
        foreach (Rollup r in candidate.Declared)
        {
            if (!current.Declared.Any(x => string.Equals(x.Name, r.Name, StringComparison.Ordinal))
                && !blocking.Any(b => b.Contains("rollup:" + r.Name, StringComparison.Ordinal)))
            {
                changes.Add(new ConfigDiffChangeItem
                {
                    Category = "rollup",
                    Severity = "additive_migration",
                    Path = "Rollups." + r.Name,
                    Reason = $"Add materialized view rollup '{r.Name}'.",
                });
            }
        }
    }

    private static void DiffProjectContexts(
        ProjectCatalog baseline, ProjectCatalog candidate, List<ConfigDiffChangeItem> changes)
    {
        Dictionary<string, ProjectContext> baseMap = baseline.Declared
            .ToDictionary(p => p.ProjectId!, StringComparer.Ordinal);
        Dictionary<string, ProjectContext> candMap = candidate.Declared
            .ToDictionary(p => p.ProjectId!, StringComparer.Ordinal);

        foreach (KeyValuePair<string, ProjectContext> pair in candMap)
        {
            if (!baseMap.TryGetValue(pair.Key, out ProjectContext? prev))
            {
                changes.Add(new ConfigDiffChangeItem
                {
                    Category = "project",
                    Severity = "safe_live_reload",
                    Path = "ProjectSchemas." + pair.Key,
                    Reason = $"Add project schema '{pair.Key}'.",
                });
                continue;
            }
            DiffNamedSet("metrics", $"ProjectSchemas.{pair.Key}.NamedMetrics",
                prev.NamedMetrics.Declared.Select(m => m.Name),
                pair.Value.NamedMetrics.Declared.Select(m => m.Name),
                prev.NamedMetrics, pair.Value.NamedMetrics, changes);
            DiffNamedSet("reports", $"ProjectSchemas.{pair.Key}.SavedReports",
                prev.SavedReports.Declared.Select(r => r.Name),
                pair.Value.SavedReports.Declared.Select(r => r.Name),
                prev.SavedReports, pair.Value.SavedReports, changes);
            DiffNamedSet("segments", $"ProjectSchemas.{pair.Key}.EventSegments",
                prev.EventSegments.Declared.Select(s => s.Name),
                pair.Value.EventSegments.Declared.Select(s => s.Name),
                prev.EventSegments, pair.Value.EventSegments, changes);
            DiffNamedSet("cohorts", $"ProjectSchemas.{pair.Key}.ActorCohorts",
                (prev.ActorCohorts?.Declared ?? []).Select(c => c.Name),
                (pair.Value.ActorCohorts?.Declared ?? []).Select(c => c.Name),
                prev.ActorCohorts, pair.Value.ActorCohorts, changes);
        }

        foreach (string removedProj in baseMap.Keys.Where(id => !candMap.ContainsKey(id)))
        {
            changes.Add(new ConfigDiffChangeItem
            {
                Category = "project",
                Severity = "safe_live_reload",
                Path = "ProjectSchemas." + removedProj,
                Reason = $"Remove project schema '{removedProj}'.",
            });
        }

        if (baseline.Declared.Count == 0 && candidate.Declared.Count == 0)
        {
            DiffNamedSet("metrics", "NamedMetrics",
                baseline.Default.NamedMetrics.Declared.Select(m => m.Name),
                candidate.Default.NamedMetrics.Declared.Select(m => m.Name),
                baseline.Default.NamedMetrics, candidate.Default.NamedMetrics, changes);
            DiffNamedSet("reports", "SavedReports",
                baseline.Default.SavedReports.Declared.Select(r => r.Name),
                candidate.Default.SavedReports.Declared.Select(r => r.Name),
                baseline.Default.SavedReports, candidate.Default.SavedReports, changes);
            DiffNamedSet("segments", "EventSegments",
                baseline.Default.EventSegments.Declared.Select(s => s.Name),
                candidate.Default.EventSegments.Declared.Select(s => s.Name),
                baseline.Default.EventSegments, candidate.Default.EventSegments, changes);
            DiffNamedSet("cohorts", "ActorCohorts",
                (baseline.Default.ActorCohorts?.Declared ?? []).Select(c => c.Name),
                (candidate.Default.ActorCohorts?.Declared ?? []).Select(c => c.Name),
                baseline.Default.ActorCohorts, candidate.Default.ActorCohorts, changes);
        }
    }

    private static void DiffNamedSet<T>(
        string category,
        string prefix,
        IEnumerable<string> prevNames,
        IEnumerable<string> nextNames,
        T? prevContainer,
        T? nextContainer,
        List<ConfigDiffChangeItem> changes)
    {
        HashSet<string> prevSet = new(prevNames, StringComparer.Ordinal);
        HashSet<string> nextSet = new(nextNames, StringComparer.Ordinal);
        foreach (string added in nextSet.Where(n => !prevSet.Contains(n)))
        {
            changes.Add(new ConfigDiffChangeItem
            {
                Category = category,
                Severity = "safe_live_reload",
                Path = $"{prefix}.{added}",
                Reason = $"Add declarative {category} definition '{added}'.",
            });
        }
        foreach (string removed in prevSet.Where(n => !nextSet.Contains(n)))
        {
            changes.Add(new ConfigDiffChangeItem
            {
                Category = category,
                Severity = "safe_live_reload",
                Path = $"{prefix}.{removed}",
                Reason = $"Remove declarative {category} definition '{removed}'.",
            });
        }
        foreach (string kept in prevSet.Where(nextSet.Contains))
        {
            string? leftJson = SerializeItem(prevContainer, kept);
            string? rightJson = SerializeItem(nextContainer, kept);
            if (!string.Equals(leftJson, rightJson, StringComparison.Ordinal))
            {
                changes.Add(new ConfigDiffChangeItem
                {
                    Category = category,
                    Severity = "safe_live_reload",
                    Path = $"{prefix}.{kept}",
                    Reason = $"Modify declarative {category} definition '{kept}'.",
                });
            }
        }
    }

    private static string? SerializeItem<T>(T? container, string name) => container switch
    {
        NamedMetricRegistry metrics => metrics.Find(name) is NamedMetric m
            ? $"{m.Version}|{m.Aggregation}|{m.Measure}|{m.Dimension}|{m.EventType}|{m.Unit}|{m.Accuracy}" : null,
        SavedReportRegistry reports => reports.Find(name) is SavedReport r
            ? JsonSerializer.Serialize(r, TelemetryAotContext.Default.SavedReport) : null,
        EventSegmentRegistry segments => segments.Find(name) is EventSegment s
            ? JsonSerializer.Serialize(s, TelemetryAotContext.Default.EventSegment) : null,
        ActorCohortRegistry cohorts => cohorts.Find(name) is ActorCohort c
            ? JsonSerializer.Serialize(c, TelemetryAotContext.Default.ActorCohort) : null,
        _ => null,
    };

    private static void DiffRuntimePolicies(
        TelemetryEngineOptions baseline, TelemetryEngineOptions candidate, List<ConfigDiffChangeItem> changes)
    {
        if (baseline.RetentionDays != candidate.RetentionDays)
        {
            changes.Add(new ConfigDiffChangeItem
            {
                Category = "retention",
                Severity = "additive_migration",
                Path = "RetentionDays",
                Reason = $"Update retention from {baseline.RetentionDays} to {candidate.RetentionDays} days.",
            });
        }
        if ((baseline.IngestionKeys?.Count ?? 0) != (candidate.IngestionKeys?.Count ?? 0)
            || (baseline.Projects?.Count ?? 0) != (candidate.Projects?.Count ?? 0))
        {
            changes.Add(new ConfigDiffChangeItem
            {
                Category = "keys",
                Severity = "safe_live_reload",
                Path = "IngestionKeys",
                Reason = "Update API ingestion key set.",
            });
        }
        if (baseline.EnableAnalyticsRollupPlanning != candidate.EnableAnalyticsRollupPlanning
            || baseline.AnalyticsRollupSourceIsAppendOnly != candidate.AnalyticsRollupSourceIsAppendOnly)
        {
            changes.Add(new ConfigDiffChangeItem
            {
                Category = "planning",
                Severity = "safe_live_reload",
                Path = "EnableAnalyticsRollupPlanning",
                Reason = "Update declarative rollup planning policy.",
            });
        }
        if (baseline.DefaultSessionQueryRangeHours != candidate.DefaultSessionQueryRangeHours
            || baseline.MaxQueryLimit != candidate.MaxQueryLimit)
        {
            changes.Add(new ConfigDiffChangeItem
            {
                Category = "limits",
                Severity = "safe_live_reload",
                Path = "QueryDefaults",
                Reason = "Update query default range or row limit.",
            });
        }
    }

    private static void EnsureValidJsonSection(string rawJson, string label)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException($"Configured {label} JSON root must be an object.");
            }
            _ = ReadJsonOptions;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Configured {label} JSON is malformed.", exception);
        }
    }

    internal static ProjectContext CompileDefault(TelemetryEngineOptions options) =>
        ProjectContext.Compile(string.Empty, options) with { ProjectId = null };
}
