namespace Nealytics.Engine.Features.ImportParquet;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Nealytics.Engine.Features.SourceMapping;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

internal sealed class ParquetProjectMapping
{
    private readonly SourceRecordMapping _mapping;
    private readonly string[] _requiredColumns;

    public ParquetProjectMapping(SourceMappingOptions declaration)
    {
        _mapping = SourceRecordMapping.Compile(declaration);
        if (declaration.Fields.Values.Any(field => field.Path.Length > 1))
        {
            throw new InvalidOperationException("Parquet bindings require literal single-column paths.");
        }
        _requiredColumns = declaration.Fields.Values
            .Where(field => field.Path.Length == 1)
            .Select(field => field.Path[0])
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public FrozenDictionary<string, int>? BindSchema(IReadOnlyList<ParquetSchemaColumn> schema)
    {
        string[] names = new string[schema.Count];
        for (int i = 0; i < schema.Count; i++)
        {
            names[i] = schema[i].Name;
        }
        return BindColumns(names);
    }

    public FrozenDictionary<string, int>? BindColumns(IReadOnlyList<string> columnNames)
    {
        Dictionary<string, int> columns = new(StringComparer.Ordinal);
        for (int index = 0; index < columnNames.Count; index++)
        {
            string name = columnNames[index];
            if (name.Length is < 1 or > 128 || !columns.TryAdd(name, index))
            {
                return null;
            }
        }
        return _requiredColumns.All(columns.ContainsKey)
            ? columns.ToFrozenDictionary(StringComparer.Ordinal)
            : null;
    }

    public GlobalTelemetryPayload Read(
        IReadOnlyDictionary<string, int> columns,
        IReadOnlyList<ParquetSchemaColumn> schema,
        IReadOnlyList<ParquetCell> row,
        int textLimit)
    {
        string[] cells = FormatRow(schema, row);
        return _mapping.Read(columns, cells, textLimit);
    }

    public GlobalTelemetryPayload ReadFromCells(
        IReadOnlyDictionary<string, int> columns,
        IReadOnlyList<string> cells,
        int textLimit) =>
        _mapping.Read(columns, cells, textLimit);

    public static string[] FormatRow(IReadOnlyList<ParquetSchemaColumn> schema, IReadOnlyList<ParquetCell> row)
    {
        string[] cells = new string[row.Count];
        for (int i = 0; i < row.Count; i++)
        {
            cells[i] = FormatCell(schema[i].Kind, row[i]);
        }
        return cells;
    }

    public static string FormatCell(ParquetColumnKind kind, ParquetCell cell)
    {
        if (cell.IsNull)
        {
            return string.Empty;
        }
        return kind switch
        {
            ParquetColumnKind.String => cell.StringValue ?? string.Empty,
            ParquetColumnKind.Int64 or ParquetColumnKind.Int32 => cell.Int64Value.ToString(CultureInfo.InvariantCulture),
            ParquetColumnKind.Double or ParquetColumnKind.Float => cell.DoubleValue.ToString("R", CultureInfo.InvariantCulture),
            ParquetColumnKind.Boolean => cell.BooleanValue ? "true" : "false",
            ParquetColumnKind.TimestampMillisUtc or ParquetColumnKind.TimestampMicrosUtc or ParquetColumnKind.Int96Timestamp =>
                DateTimeOffset.FromUnixTimeMilliseconds(cell.TimestampMillis).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            _ => string.Empty,
        };
    }
}

internal sealed class ParquetSourceMappings
{
    public const int MinMaxParquetBytes = 4_096;
    public const int MaxAllowedParquetBytes = 536_870_912;

    private FrozenDictionary<string, ParquetProjectMapping> _projects;

    public ParquetSourceMappings(TelemetryEngineOptions options, ProjectCatalog projects)
    {
        if (options.MaxParquetImportBytes is < MinMaxParquetBytes or > MaxAllowedParquetBytes)
        {
            throw new InvalidOperationException("MaxParquetImportBytes must be between 4096 and 536870912.");
        }
        if (options.ParquetSourceMappings is null || options.ParquetSourceMappings.Count > 128)
        {
            throw new InvalidOperationException("Parquet accepts at most 128 project source mappings.");
        }
        Dictionary<string, ParquetProjectMapping> mappings = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, SourceMappingOptions> entry in options.ParquetSourceMappings)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > 256
                || projects.Resolve(entry.Key) is null || entry.Value is null)
            {
                throw new InvalidOperationException("Parquet source mappings require configured project contexts and declarations.");
            }
            mappings.Add(entry.Key, new(entry.Value));
        }
        _projects = mappings.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public ParquetProjectMapping? Find(string project) =>
        Volatile.Read(ref _projects).GetValueOrDefault(project);

    internal void ReplaceFrom(ParquetSourceMappings next)
    {
        ArgumentNullException.ThrowIfNull(next);
        Volatile.Write(ref _projects, Volatile.Read(ref next._projects));
    }
}
