namespace Nealytics.Engine.Infrastructure.Configuration;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

public sealed class ProjectCatalog
{
    private sealed record Snapshot(
        ProjectContext Default,
        StorageSchema Storage,
        IReadOnlyList<ProjectContext> Declared,
        FrozenDictionary<string, ProjectContext> Contexts,
        bool AllowLegacy,
        long Revision);

    private readonly object _swapLock = new();
    private Snapshot _snapshot;

    public ProjectCatalog(TelemetryEngineOptions options, ProjectContext baseline)
    {
        _snapshot = BuildSnapshot(options, baseline, 1);
    }

    private static Snapshot BuildSnapshot(TelemetryEngineOptions options, ProjectContext baseline, long revision)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(baseline);
        if (options.MaxProjectSchemas is < 1 or > 1024)
        {
            throw new InvalidOperationException("MaxProjectSchemas must be between 1 and 1024.");
        }
        IReadOnlyList<ProjectSchemaOptions> declarations = options.ProjectSchemas ?? [];
        if (declarations.Count > options.MaxProjectSchemas)
        {
            throw new InvalidOperationException("ProjectSchemas exceeds MaxProjectSchemas.");
        }
        ProjectContext effectiveDefault = baseline;
        bool allowLegacy = declarations.Count == 0 || options.AllowLegacyProjectSchema;
        List<ProjectContext> contexts = new(declarations.Count);
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (ProjectSchemaOptions declaration in declarations)
        {
            string? id = declaration?.ProjectId?.Trim();
            if (string.IsNullOrEmpty(id) || id.Length > 256 || declaration!.Version != 1 || !names.Add(id))
            {
                throw new InvalidOperationException("Project schemas require unique nonblank identifiers up to 256 characters and version 1.");
            }
            contexts.Add(ProjectContext.Compile(id, declaration.Apply(options)));
        }
        StorageSchema storage = contexts.Count == 0
            ? new StorageSchema(baseline.Dimensions, baseline.Measures, baseline.TenantAttributes, baseline.Rollups)
            : ProjectSchemaUnion.Compile(options, baseline, contexts);
        if (contexts.Count != 0)
        {
            effectiveDefault = baseline with
            {
                Rollups = storage.Rollups.ShareReadiness(baseline.Rollups)
            };
        }
        List<ProjectContext> shared = new(contexts.Count);
        foreach (ProjectContext context in contexts)
        {
            shared.Add(context with { Rollups = storage.Rollups.ShareReadiness(context.Rollups) });
        }
        IReadOnlyList<ProjectContext> declared = Array.AsReadOnly(shared.ToArray());
        FrozenDictionary<string, ProjectContext> contextMap =
            shared.ToFrozenDictionary(context => context.ProjectId!, StringComparer.Ordinal);
        return new Snapshot(effectiveDefault, storage, declared, contextMap, allowLegacy, revision);
    }

    public ProjectContext Default => Volatile.Read(ref _snapshot).Default;
    public StorageSchema Storage => Volatile.Read(ref _snapshot).Storage;
    public IReadOnlyList<ProjectContext> Declared => Volatile.Read(ref _snapshot).Declared;
    public bool Enabled => Volatile.Read(ref _snapshot).Declared.Count != 0;
    public long Revision => Volatile.Read(ref _snapshot).Revision;

    public ProjectContext? Resolve(string? projectId)
    {
        Snapshot current = Volatile.Read(ref _snapshot);
        ProjectContext? context = null;
        return projectId is not null && current.Contexts.TryGetValue(projectId, out context) ? context
            : current.AllowLegacy ? current.Default : null;
    }

    internal long ReplaceFrom(ProjectCatalog next)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (_swapLock)
        {
            Snapshot nextSnapshot = Volatile.Read(ref next._snapshot);
            Snapshot currentSnapshot = _snapshot;
            Snapshot published = nextSnapshot with { Revision = currentSnapshot.Revision + 1 };
            Volatile.Write(ref _snapshot, published);
            return published.Revision;
        }
    }
}
