namespace Nealytics.Engine.Features.ImportJobs;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed class ImportJobContracts
{
    private readonly Dictionary<string, string> _projects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _csvProjects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _parquetProjects = new(StringComparer.Ordinal);
    private readonly string _default;

    public ImportJobContracts(TelemetryEngineOptions options, ProjectCatalog projects, ImportJobLimits limits)
    {
        _default = Fingerprint("import-contract-v1", projects.Default, null, options, limits);
        foreach (ProjectContext project in projects.Declared)
        {
            _projects.Add(project.ProjectId!, Fingerprint("import-contract-v1", project, null, options, limits));
        }
        foreach (KeyValuePair<string, SourceMappingOptions> mapping in options.NdjsonSourceMappings)
        {
            _projects[mapping.Key] = Fingerprint(
                "import-contract-v1", projects.Resolve(mapping.Key)!, mapping.Value, options, limits);
        }
        foreach (KeyValuePair<string, SourceMappingOptions> mapping in options.CsvSourceMappings)
        {
            ProjectContext? resolved = projects.Resolve(mapping.Key);
            if (resolved is not null)
            {
                _csvProjects[mapping.Key] = Fingerprint(
                    "import-contract-csv-v1", resolved, mapping.Value, options, limits);
            }
        }
        foreach (KeyValuePair<string, SourceMappingOptions> mapping in options.ParquetSourceMappings)
        {
            ProjectContext? resolved = projects.Resolve(mapping.Key);
            if (resolved is not null)
            {
                _parquetProjects[mapping.Key] = Fingerprint(
                    "import-contract-parquet-v1", resolved, mapping.Value, options, limits);
            }
        }
    }

    public string Find(string project) => _projects.GetValueOrDefault(project, _default);

    public string? FindCsv(string project) => _csvProjects.GetValueOrDefault(project);

    public string? FindParquet(string project) => _parquetProjects.GetValueOrDefault(project);

    private static string Fingerprint(string kind, ProjectContext project, SourceMappingOptions? mapping,
        TelemetryEngineOptions options, ImportJobLimits limits)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(kind);
            writer.WriteStringValue(TelemetryDeliverySchema.Fingerprint(new(project.Dimensions, project.Measures)));
            writer.WriteStringValue(options.ServerEventTypes);
            writer.WriteStringValue(options.AliasEventType);
            writer.WriteNumberValue(options.ImportMaxLineBytes);
            writer.WriteNumberValue(options.ImportMaxRecords);
            writer.WriteNumberValue(limits.ChunkBytes);
            foreach (Measure measure in project.Measures.Active)
            {
                writer.WriteStringValue(measure.UnitDimension);
                writer.WriteBooleanValue(measure.ServerOnly);
            }
            SourceMappingOptions? ordered = mapping is null ? null : new()
            {
                Fields = mapping.Fields.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)
            };
            JsonSerializer.Serialize(writer, ordered, TelemetryAotContext.Default.SourceMappingOptions);
            writer.WriteEndArray();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan));
    }
}
