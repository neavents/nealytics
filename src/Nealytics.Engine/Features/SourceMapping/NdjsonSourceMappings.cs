namespace Nealytics.Engine.Features.SourceMapping;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Threading;
using Nealytics.Engine.Infrastructure.Configuration;

internal sealed class NdjsonSourceMappings
{
    private FrozenDictionary<string, SourceRecordMapping> _projects;

    public NdjsonSourceMappings(TelemetryEngineOptions options, ProjectCatalog projects)
    {
        if (options.NdjsonSourceMappings is null || options.NdjsonSourceMappings.Count > 128)
        {
            throw new InvalidOperationException("NDJSON accepts at most 128 project source mappings.");
        }
        Dictionary<string, SourceRecordMapping> compiled = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, SourceMappingOptions> entry in options.NdjsonSourceMappings)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > 256
                || projects.Resolve(entry.Key) is null || entry.Value is null)
            {
                throw new InvalidOperationException("NDJSON source mappings require configured project contexts and declarations.");
            }
            compiled.Add(entry.Key, SourceRecordMapping.Compile(entry.Value));
        }
        _projects = compiled.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public SourceRecordMapping? Find(string project) =>
        Volatile.Read(ref _projects).GetValueOrDefault(project);

    internal void ReplaceFrom(NdjsonSourceMappings next)
    {
        ArgumentNullException.ThrowIfNull(next);
        Volatile.Write(ref _projects, Volatile.Read(ref next._projects));
    }
}
