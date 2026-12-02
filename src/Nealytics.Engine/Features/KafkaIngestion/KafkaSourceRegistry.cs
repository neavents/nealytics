namespace Nealytics.Engine.Features.KafkaIngestion;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;

public sealed record KafkaSourceListResponse(KafkaSourceHealthResponse[] Sources);

internal sealed class KafkaSourceRuntime(
    string name,
    KafkaConnectorSettings settings,
    KafkaPoisonFence poisonFence,
    KafkaRecordParser parser,
    KafkaSourceHealth health,
    Func<IConsumer<Ignore, byte[]>> createConsumer)
{
    public string Name { get; } = name;
    public KafkaConnectorSettings Settings { get; } = settings;
    public KafkaPoisonFence PoisonFence { get; } = poisonFence;
    public KafkaRecordParser Parser { get; } = parser;
    public KafkaSourceHealth Health { get; } = health;
    public Func<IConsumer<Ignore, byte[]>> CreateConsumer { get; } = createConsumer;

    public KafkaConnector CreateWorker(
        DurableIngestDispatcher dispatcher,
        IHostApplicationLifetime lifetime,
        QuarantineStore? quarantine) =>
        new(Settings, Parser, dispatcher, CreateConsumer, lifetime, Health, PoisonFence, quarantine);
}

internal sealed class KafkaSourceRegistry
{
    public const int MaxEnabledSources = 16;

    private readonly FrozenDictionary<string, KafkaSourceRuntime> _runtimes;

    public KafkaSourceRegistry(IEnumerable<KafkaSourceRuntime> runtimes)
    {
        Dictionary<string, KafkaSourceRuntime> map = new(StringComparer.Ordinal);
        foreach (KafkaSourceRuntime runtime in runtimes)
        {
            map.Add(runtime.Name, runtime);
        }
        _runtimes = map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public int Count => _runtimes.Count;

    public KafkaSourceRuntime GetRequired(string name) =>
        _runtimes.TryGetValue(name, out KafkaSourceRuntime? runtime)
            ? runtime
            : throw new InvalidOperationException($"Kafka source '{name}' is not registered.");

    public KafkaSourceHealthResponse? Snapshot(string name, string projectId) =>
        _runtimes.TryGetValue(name, out KafkaSourceRuntime? runtime)
        && string.Equals(runtime.Settings.Policy.PinnedProject, projectId, StringComparison.Ordinal)
            ? runtime.Health.Snapshot()
            : null;

    public KafkaSourceListResponse ListForProject(string projectId)
    {
        KafkaSourceHealthResponse[] items = _runtimes.Values
            .Where(runtime => string.Equals(runtime.Settings.Policy.PinnedProject, projectId, StringComparison.Ordinal))
            .OrderBy(runtime => runtime.Name, StringComparer.Ordinal)
            .Select(runtime => runtime.Health.Snapshot())
            .ToArray();
        return new KafkaSourceListResponse(items);
    }

    public static IReadOnlyList<(string Name, KafkaConnectorOptions Options)> CollectAndValidateDeclarations(
        TelemetryEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.KafkaSources is null || options.KafkaSources.Count > MaxEnabledSources)
        {
            throw new InvalidOperationException("KafkaSources accepts at most 16 declarations.");
        }

        List<(string Name, KafkaConnectorOptions Options)> active = [];
        HashSet<string> declaredNames = new(StringComparer.Ordinal);
        HashSet<(string Brokers, string Topic, string Group)> activeEndpoints = [];

        if (options.Kafka is { Enabled: true } legacy)
        {
            declaredNames.Add("default");
            active.Add(("default", legacy));
            activeEndpoints.Add((legacy.BootstrapServers.Trim(), legacy.Topic.Trim(), legacy.GroupId.Trim()));
        }

        for (int index = 0; index < options.KafkaSources.Count; index++)
        {
            NamedKafkaSourceOptions? entry = options.KafkaSources[index];
            if (entry is null || !IsValidSourceName(entry.Name) || !declaredNames.Add(entry.Name))
            {
                throw new InvalidOperationException(
                    $"KafkaSources[{index}] has a missing, invalid or conflicting source Name.");
            }
            if (!entry.Enabled)
            {
                continue;
            }
            KafkaConnectorOptions converted = entry.ToConnectorOptions();
            if (!activeEndpoints.Add((converted.BootstrapServers.Trim(), converted.Topic.Trim(), converted.GroupId.Trim())))
            {
                throw new InvalidOperationException(
                    $"KafkaSources[{index}] duplicates an active (BootstrapServers, Topic, GroupId) consumer tuple.");
            }
            active.Add((entry.Name, converted));
        }

        if (active.Count > MaxEnabledSources)
        {
            throw new InvalidOperationException("At most 16 enabled Kafka sources may run concurrently.");
        }

        if (active.Count != 0 && options.EnableAnalyticsRollupPlanning && options.AnalyticsRollupSourceIsAppendOnly)
        {
            throw new InvalidOperationException(
                "Kafka at-least-once ingestion cannot qualify the append-only analytics rollup assertion.");
        }

        foreach ((string _, KafkaConnectorOptions connectorOptions) in active)
        {
            _ = KafkaPoisonFence.Create(connectorOptions);
        }

        return active;
    }

    public static void ValidateAll(TelemetryEngineOptions options, ApiKeyValidator keys, ProjectCatalog projects)
    {
        IReadOnlyList<(string Name, KafkaConnectorOptions Options)> active = CollectAndValidateDeclarations(options);
        foreach ((string _, KafkaConnectorOptions connectorOptions) in active)
        {
            _ = KafkaConnectorSettings.Create(connectorOptions, keys, projects, options.EnableQuarantine);
        }
    }

    public static KafkaSourceRuntime CompileNamedRuntime(
        string name,
        KafkaConnectorOptions connectorOptions,
        TelemetryEngineOptions engineOptions,
        ApiKeyValidator keys,
        ProjectCatalog projects,
        ILoggerFactory logging)
    {
        KafkaPoisonFence poisonFence = KafkaPoisonFence.Create(connectorOptions);
        KafkaConnectorSettings settings = KafkaConnectorSettings.Create(
            connectorOptions, keys, projects, engineOptions.EnableQuarantine);
        KafkaRecordParser parser = new(settings, engineOptions, logging);
        KafkaSourceHealth health = new(name, () => DateTime.UtcNow);
        Func<IConsumer<Ignore, byte[]>> createConsumer = () => new ConsumerBuilder<Ignore, byte[]>(settings.Consumer)
            .SetLogHandler((_, _) => { })
            .SetErrorHandler((_, error) => health.NativeError(error))
            .SetPartitionsAssignedHandler((_, partitions) => health.Assigned(partitions.Count))
            .SetPartitionsRevokedHandler((_, _) => health.Revoked())
            .SetPartitionsLostHandler((_, _) => health.Lost())
            .Build();
        return new KafkaSourceRuntime(name, settings, poisonFence, parser, health, createConsumer);
    }

    private static bool IsValidSourceName(string? name) =>
        !string.IsNullOrEmpty(name)
        && name.Length <= 64
        && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
}
