namespace Nealytics.Engine.Infrastructure.Configuration;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nealytics.Engine.Infrastructure.Query;

public sealed class EventSegmentGroupOptions
{
    public List<string> Filters { get; set; } = [];
    public List<EventSegmentGroupOptions> All { get; set; } = [];
    public List<EventSegmentGroupOptions> Any { get; set; } = [];
    public List<EventSegmentGroupOptions> None { get; set; } = [];
}

public sealed class EventSegmentOptions
{
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public List<string> Filters { get; set; } = [];
    public List<EventSegmentGroupOptions> All { get; set; } = [];
    public List<EventSegmentGroupOptions> Any { get; set; } = [];
    public List<EventSegmentGroupOptions> None { get; set; } = [];
}

public sealed record EventSegment(string Name, int Version, IReadOnlyList<string> Filters)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EventSegmentGroupOptions>? All { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EventSegmentGroupOptions>? Any { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EventSegmentGroupOptions>? None { get; init; }
    internal IReadOnlyList<QueryFilter> CompiledFilters { get; init; } = [];
    internal IReadOnlyList<QueryFilter> PinnedFilters { get; init; } = [];
    internal FilterNode? CompiledTree { get; init; }
    internal bool IsCompound { get; init; }
}

public sealed class EventSegmentRegistry
{
    public const int MaxDepth = 4;
    public const int MaxPredicates = 32;

    private static readonly Regex NamePattern = new(
        "^[a-z][a-z0-9_]{0,62}$", RegexOptions.Compiled);

    private readonly FrozenDictionary<string, EventSegment> _byName;

    public EventSegmentRegistry(TelemetryEngineOptions options, QueryColumns columns, MeasureRegistry measures)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(measures);
        if (options.MaxEventSegments is < 1 or > 1024)
        {
            throw new InvalidOperationException("TelemetryEngine:MaxEventSegments must be between 1 and 1024.");
        }
        List<EventSegmentOptions> configured = options.EventSegments ?? [];
        if (configured.Count > options.MaxEventSegments)
        {
            throw new InvalidOperationException("TelemetryEngine:EventSegments exceeds MaxEventSegments.");
        }

        List<EventSegment> definitions = new(configured.Count);
        HashSet<string> names = new(StringComparer.Ordinal);
        for (int index = 0; index < configured.Count; index++)
        {
            EventSegmentOptions declaration = configured[index]
                ?? throw Invalid(index, "declaration is null");
            string? name = declaration.Name?.Trim();
            if (name is null || !NamePattern.IsMatch(name))
            {
                throw Invalid(index, "name must match [a-z][a-z0-9_]{0,62}");
            }
            if (!names.Add(name))
            {
                throw Invalid(index, "name is duplicated");
            }
            if (declaration.Version != 1)
            {
                throw Invalid(index, "only version 1 is supported");
            }

            bool hasCompoundGroups = (declaration.All is not null && declaration.All.Count > 0)
                || (declaration.Any is not null && declaration.Any.Count > 0)
                || (declaration.None is not null && declaration.None.Count > 0);

            if (!hasCompoundGroups)
            {
                List<string>? filters = declaration.Filters;
                if (filters is null || filters.Count is < 1 or > MaxPredicates || filters.Any(string.IsNullOrWhiteSpace))
                {
                    throw Invalid(index, "provide between 1 and 32 nonblank filters");
                }
                IReadOnlyList<QueryFilter> compiled = ParseFilters(filters, index, columns, measures);
                bool hasComplexOperator = compiled.Any(f => f.Comparison is not (FilterComparison.Equal or FilterComparison.NotEqual
                    or FilterComparison.Less or FilterComparison.LessOrEqual or FilterComparison.Greater or FilterComparison.GreaterOrEqual));
                definitions.Add(new EventSegment(name, 1, Array.AsReadOnly(filters.ToArray()))
                {
                    CompiledFilters = compiled,
                    PinnedFilters = compiled,
                    CompiledTree = null,
                    IsCompound = hasComplexOperator
                });
                continue;
            }

            EventSegmentGroupOptions rootGroup = new()
            {
                Filters = declaration.Filters ?? [],
                All = declaration.All ?? [],
                Any = declaration.Any ?? [],
                None = declaration.None ?? []
            };

            int leafCount = 0;
            FilterNode rootTree = CompileGroup(rootGroup, FilterGroupKind.All, 1, ref leafCount, index, columns, measures);
            List<QueryFilter> allLeaves = new(leafCount);
            rootTree.CollectLeaves(allLeaves);
            List<QueryFilter> pinned = [];
            CollectPinnedUnitFilters(rootTree, pinned);

            definitions.Add(new EventSegment(
                name,
                1,
                Array.AsReadOnly((declaration.Filters ?? []).ToArray()))
            {
                All = declaration.All is { Count: > 0 } ? CopyGroups(declaration.All) : null,
                Any = declaration.Any is { Count: > 0 } ? CopyGroups(declaration.Any) : null,
                None = declaration.None is { Count: > 0 } ? CopyGroups(declaration.None) : null,
                CompiledFilters = Array.AsReadOnly(allLeaves.ToArray()),
                PinnedFilters = Array.AsReadOnly(pinned.ToArray()),
                CompiledTree = rootTree,
                IsCompound = true
            });
        }
        Declared = Array.AsReadOnly(definitions.ToArray());
        _byName = definitions.ToFrozenDictionary(definition => definition.Name, StringComparer.Ordinal);
    }

    public IReadOnlyList<EventSegment> Declared { get; }

    public EventSegment? Find(string? name) =>
        name is not null && _byName.TryGetValue(name, out EventSegment? definition) ? definition : null;

    private static FilterNode CompileGroup(
        EventSegmentGroupOptions group,
        FilterGroupKind kind,
        int depth,
        ref int leafCount,
        int index,
        QueryColumns columns,
        MeasureRegistry measures)
    {
        if (group is null)
        {
            throw Invalid(index, "segment combinator group cannot be null");
        }
        if (depth > MaxDepth)
        {
            throw Invalid(index, "segment combinator nesting depth cannot exceed 4");
        }

        List<FilterNode> children = [];

        if (group.Filters is not null)
        {
            if (group.Filters.Any(string.IsNullOrWhiteSpace))
            {
                throw Invalid(index, "segment combinator group contains a blank filter");
            }

            leafCount += group.Filters.Count;
            if (leafCount > MaxPredicates)
            {
                throw Invalid(index, "segment contains more than 32 total predicates");
            }

            if (group.Filters.Count > 0)
            {
                IReadOnlyList<QueryFilter> parsed = ParseFilters(group.Filters, index, columns, measures);
                foreach (QueryFilter item in parsed)
                {
                    children.Add(FilterNode.FromLeaf(item));
                }
            }
        }

        CompileChildGroups(group.All, FilterGroupKind.All, depth, ref leafCount, index, columns, measures, children);
        CompileChildGroups(group.Any, FilterGroupKind.Any, depth, ref leafCount, index, columns, measures, children);
        CompileChildGroups(group.None, FilterGroupKind.None, depth, ref leafCount, index, columns, measures, children);

        if (children.Count == 0)
        {
            throw Invalid(index, "every segment combinator group must declare at least one filter or nested group");
        }

        return FilterNode.FromGroup(kind, Array.AsReadOnly(children.ToArray()));
    }

    private static void CompileChildGroups(
        List<EventSegmentGroupOptions>? subGroups,
        FilterGroupKind kind,
        int depth,
        ref int leafCount,
        int index,
        QueryColumns columns,
        MeasureRegistry measures,
        List<FilterNode> children)
    {
        if (subGroups is null)
        {
            return;
        }

        foreach (EventSegmentGroupOptions child in subGroups)
        {
            children.Add(CompileGroup(child, kind, depth + 1, ref leafCount, index, columns, measures));
        }
    }

    private static IReadOnlyList<QueryFilter> ParseFilters(
        List<string> filters, int index, QueryColumns columns, MeasureRegistry measures)
    {
        FilterParser.Result parsed = FilterParser.Parse(filters, columns, measures, 256);
        if (parsed.Outcome != FilterParser.Outcome.Ok)
        {
            throw Invalid(index, FilterRejection.Message(parsed, columns, measures, 256));
        }
        if (parsed.Filters.Any(filter => TenantAttributeRegistry.IsGroupColumn(filter.Column)))
        {
            throw Invalid(index, "tenant attributes are not event fields");
        }
        return Array.AsReadOnly(parsed.Filters.ToArray());
    }

    private static void CollectPinnedUnitFilters(FilterNode node, List<QueryFilter> target)
    {
        if (node.Leaf is QueryFilter leaf)
        {
            if (leaf.Comparison == FilterComparison.Equal && !leaf.IsMeasure)
            {
                target.Add(leaf);
            }
            return;
        }

        if (node.Group == FilterGroupKind.All)
        {
            foreach (FilterNode child in node.Children)
            {
                CollectPinnedUnitFilters(child, target);
            }
        }
    }

    private static IReadOnlyList<EventSegmentGroupOptions> CopyGroups(List<EventSegmentGroupOptions> source)
    {
        EventSegmentGroupOptions[] copy = new EventSegmentGroupOptions[source.Count];
        for (int i = 0; i < source.Count; i++)
        {
            EventSegmentGroupOptions g = source[i];
            copy[i] = new EventSegmentGroupOptions
            {
                Filters = [.. g.Filters ?? []],
                All = g.All is { Count: > 0 } ? [.. CopyGroups(g.All)] : [],
                Any = g.Any is { Count: > 0 } ? [.. CopyGroups(g.Any)] : [],
                None = g.None is { Count: > 0 } ? [.. CopyGroups(g.None)] : [],
            };
        }
        return Array.AsReadOnly(copy);
    }

    private static InvalidOperationException Invalid(int index, string reason) =>
        new InvalidOperationException($"TelemetryEngine:EventSegments[{index}]: {reason}.");
}
