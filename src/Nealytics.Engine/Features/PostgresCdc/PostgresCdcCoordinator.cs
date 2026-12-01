namespace Nealytics.Engine.Features.PostgresCdc;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Features.UpsertReferenceTable;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;

internal sealed class PostgresCdcCoordinator : BackgroundService
{
    private readonly FrozenDictionary<string, PostgresCdcWorker> _workers;

    public bool AutoStartHostedLoop { get; set; } = true;

    public PostgresCdcCoordinator(
        PostgresCdcSourceRegistry registry,
        IPostgresCdcSessionFactory sessionFactory,
        PostgresCdcCheckpointStore checkpoints,
        DurableIngestDispatcher dispatcher,
        IReferenceAttributeWriter referenceWriter,
        AnalyticsResultCache cache,
        TelemetryEngineOptions options,
        ILoggerFactory logging,
        QuarantineStore? quarantine = null)
    {
        Dictionary<string, PostgresCdcWorker> map = new(StringComparer.Ordinal);
        foreach (CompiledPostgresCdcSource src in registry.All)
        {
            map.Add(src.Name, new PostgresCdcWorker(
                src, sessionFactory, checkpoints, dispatcher, referenceWriter, cache, options, logging, quarantine));
        }
        _workers = map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public PostgresCdcWorker? FindWorker(string name) =>
        _workers.TryGetValue(name, out PostgresCdcWorker? worker) ? worker : null;

    public PostgresCdcSourceListResponse ListForProject(string projectId)
    {
        PostgresCdcSourceHealthResponse[] items = _workers.Values
            .Where(worker => string.Equals(worker.Source.ProjectId, projectId, StringComparison.Ordinal))
            .OrderBy(worker => worker.Source.Name, StringComparer.Ordinal)
            .Select(worker => worker.HealthSnapshot())
            .ToArray();
        return new PostgresCdcSourceListResponse(items);
    }

    public PostgresCdcSourceHealthResponse? Snapshot(string name, string projectId) =>
        _workers.TryGetValue(name, out PostgresCdcWorker? worker)
        && string.Equals(worker.Source.ProjectId, projectId, StringComparison.Ordinal)
            ? worker.HealthSnapshot()
            : null;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AutoStartHostedLoop || _workers.Count == 0)
        {
            return Task.CompletedTask;
        }
        Task[] tasks = _workers.Values.Select(worker => worker.RunAsync(stoppingToken)).ToArray();
        return Task.WhenAll(tasks);
    }
}
