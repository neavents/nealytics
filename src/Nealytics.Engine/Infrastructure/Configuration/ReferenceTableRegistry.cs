namespace Nealytics.Engine.Infrastructure.Configuration;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

public sealed class ReferenceAttributeOptions
{
    public string Name { get; set; } = string.Empty;
}

public sealed class ReferenceTableOptions
{
    public string Name { get; set; } = string.Empty;
    public string JoinColumn { get; set; } = string.Empty;
    public List<ReferenceAttributeOptions> Attributes { get; set; } = [];
}

public sealed record ReferenceTable(
    string Name,
    string JoinColumn,
    IReadOnlyList<string> Attributes)
{
    private readonly FrozenSet<string> _attributeSet =
        Attributes.ToFrozenSet(StringComparer.Ordinal);

    public bool HasAttribute(string? attribute) =>
        attribute is not null && _attributeSet.Contains(attribute);
}

public sealed record ReferenceColumnRef(
    ReferenceTable Table,
    string Attribute,
    string FullName);

public sealed class ReferenceTableRegistry
{
    public const string Table = "reference_attributes";
    public const string Prefix = "ref.";
    public const int MaxAttributesPerTable = 16;
    public const int MaxKeyLength = 256;
    public const int MaxValueLength = 256;

    private static readonly Regex NamePattern =
        new("^[a-z][a-z0-9_]{0,30}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly FrozenSet<string> CoreJoinable = FrozenSet.ToFrozenSet(
    [
        "event_type",
        "object_id",
        "page_path",
        "referrer",
        "session_id",
        "user_id",
        "device_class",
        "os",
        "browser",
        "country",
    ], StringComparer.Ordinal);

    private readonly FrozenDictionary<string, ReferenceTable> _byName;

    public ReferenceTableRegistry(
        IOptions<TelemetryEngineOptions> options,
        DimensionRegistry dimensions)
        : this(options.Value, dimensions)
    {
    }

    public ReferenceTableRegistry(
        TelemetryEngineOptions options,
        DimensionRegistry dimensions)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(dimensions);

        if (options.MaxReferenceTables is < 1 or > 64)
        {
            throw new InvalidOperationException("TelemetryEngine:MaxReferenceTables must be between 1 and 64.");
        }

        if (options.MaxReferenceRowBatch is < 1 or > 50_000)
        {
            throw new InvalidOperationException("TelemetryEngine:MaxReferenceRowBatch must be between 1 and 50000.");
        }

        List<ReferenceTableOptions> configured = options.ReferenceTables ?? [];
        if (configured.Count > options.MaxReferenceTables)
        {
            throw new InvalidOperationException("TelemetryEngine:ReferenceTables exceeds MaxReferenceTables.");
        }

        List<ReferenceTable> tables = new(configured.Count);
        HashSet<string> seenTables = new(StringComparer.Ordinal);
        List<string> columns = [];

        for (int index = 0; index < configured.Count; index++)
        {
            ReferenceTableOptions declaration = configured[index]
                ?? throw Invalid(index, "declaration is null");

            string name = declaration.Name?.Trim() ?? string.Empty;
            if (!NamePattern.IsMatch(name))
            {
                throw Invalid(index, "name must match [a-z][a-z0-9_]{0,30}");
            }

            if (!seenTables.Add(name))
            {
                throw Invalid(index, "name is duplicated");
            }

            string joinColumn = declaration.JoinColumn?.Trim() ?? string.Empty;
            if (!CoreJoinable.Contains(joinColumn) && !dimensions.IsActive(joinColumn))
            {
                throw Invalid(index, "joinColumn must be an active declared dimension or joinable core column");
            }

            List<ReferenceAttributeOptions> configuredAttributes = declaration.Attributes ?? [];
            if (configuredAttributes.Count is < 1 or > MaxAttributesPerTable)
            {
                throw Invalid(index, $"provide between 1 and {MaxAttributesPerTable} attributes");
            }

            string[] attributes = new string[configuredAttributes.Count];
            HashSet<string> seenAttrs = new(StringComparer.Ordinal);
            for (int attrIndex = 0; attrIndex < configuredAttributes.Count; attrIndex++)
            {
                ReferenceAttributeOptions? attrOption = configuredAttributes[attrIndex];
                if (attrOption is null)
                {
                    throw Invalid(index, $"attributes[{attrIndex}] is null");
                }

                string attrName = attrOption.Name?.Trim() ?? string.Empty;
                if (!NamePattern.IsMatch(attrName))
                {
                    throw Invalid(index, $"attributes[{attrIndex}] name must match [a-z][a-z0-9_]{0,30}");
                }

                if (!seenAttrs.Add(attrName))
                {
                    throw Invalid(index, $"attributes[{attrIndex}] '{attrName}' is duplicated");
                }

                attributes[attrIndex] = attrName;
                columns.Add(Prefix + name + "." + attrName);
            }

            tables.Add(new ReferenceTable(name, joinColumn, Array.AsReadOnly(attributes)));
        }

        Declared = Array.AsReadOnly(tables.ToArray());
        ColumnNames = Array.AsReadOnly(columns.OrderBy(col => col, StringComparer.Ordinal).ToArray());
        _byName = tables.ToFrozenDictionary(table => table.Name, StringComparer.Ordinal);
    }

    private ReferenceTableRegistry(IReadOnlyList<ReferenceTable> tables)
    {
        Declared = Array.AsReadOnly(tables.ToArray());
        ColumnNames = Array.AsReadOnly(
            tables.SelectMany(table => table.Attributes.Select(attr => Prefix + table.Name + "." + attr))
                .OrderBy(col => col, StringComparer.Ordinal)
                .ToArray());
        _byName = tables.ToFrozenDictionary(table => table.Name, StringComparer.Ordinal);
    }

    public IReadOnlyList<ReferenceTable> Declared { get; }

    public IReadOnlyList<string> ColumnNames { get; }

    public bool Enabled => Declared.Count > 0;

    public static string QualifiedTable => RollupRegistry.Database + "." + Table;

    public ReferenceTable? Find(string? name) =>
        !string.IsNullOrEmpty(name) && _byName.TryGetValue(name, out ReferenceTable? table) ? table : null;

    public bool TryResolveColumn(string? requested, out ReferenceColumnRef resolved)
    {
        resolved = default!;
        if (requested is null || !requested.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        string remainder = requested[Prefix.Length..];
        int dot = remainder.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot >= remainder.Length - 1)
        {
            return false;
        }

        string tableName = remainder[..dot];
        string attrName = remainder[(dot + 1)..];
        if (!_byName.TryGetValue(tableName, out ReferenceTable? table) || !table.HasAttribute(attrName))
        {
            return false;
        }

        resolved = new ReferenceColumnRef(table, attrName, Prefix + tableName + "." + attrName);
        return true;
    }

    public static bool IsReferenceColumn(string? column) =>
        column is not null && column.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool TryParseColumn(string? column, out string table, out string attribute)
    {
        table = string.Empty;
        attribute = string.Empty;
        if (column is null || !column.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        string remainder = column[Prefix.Length..];
        int dot = remainder.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot >= remainder.Length - 1)
        {
            return false;
        }

        table = remainder[..dot];
        attribute = remainder[(dot + 1)..];
        return true;
    }

    internal static ReferenceTableRegistry FromDefinitions(IReadOnlyList<ReferenceTable> tables) =>
        new ReferenceTableRegistry(tables);

    public static string BuildTableDdl(string onCluster) =>
        "CREATE TABLE IF NOT EXISTS " + QualifiedTable + onCluster
        + " (project_id LowCardinality(String), tenant_id String, table_name LowCardinality(String), "
        + "attribute LowCardinality(String), key_value String, value String, updated_at DateTime64(3, 'UTC')) "
        + "ENGINE = ReplacingMergeTree(updated_at) "
        + "ORDER BY (project_id, tenant_id, table_name, attribute, key_value)";

    private static InvalidOperationException Invalid(int index, string reason) =>
        new InvalidOperationException($"TelemetryEngine:ReferenceTables[{index}]: {reason}.");
}
