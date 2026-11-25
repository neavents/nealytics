namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Collections.Generic;
using System.Linq;
using Nealytics.Engine.Infrastructure.Configuration;

public sealed class QueryColumns
{
    private static readonly string[] CoreGroupable =
    [
        "event_type",
        "object_id",
        "traffic_class",
        "page_path",
        "referrer",
        "session_id",
        "user_id",
        "tenant_id",
        "device_class",
        "os",
        "browser",
        "country",
    ];

    private readonly Dictionary<string, string> _byName;
    private readonly TenantAttributeRegistry? _tenantAttributes;
    private readonly ReferenceTableRegistry? _referenceTables;
    private readonly HashSet<string> _numeric = new(StringComparer.Ordinal);

    public QueryColumns(DimensionRegistry registry)
        : this(registry, null)
    {
    }

    public QueryColumns(DimensionRegistry registry, TenantAttributeRegistry? tenantAttributes)
        : this(registry, tenantAttributes, null)
    {
    }

    public QueryColumns(
        DimensionRegistry registry,
        TenantAttributeRegistry? tenantAttributes,
        ComputedDimensionRegistry? computed,
        ReferenceTableRegistry? referenceTables = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _tenantAttributes = tenantAttributes;
        _referenceTables = referenceTables;

        _byName = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (string column in CoreGroupable)
        {
            _byName[column] = column;
        }

        foreach (Dimension dimension in registry.Active)
        {
            _byName[dimension.Name] = dimension.Name;
        }

        if (computed is not null)
        {
            foreach (ComputedDimension dimension in computed.Declared)
            {
                _byName.Add(dimension.Name, dimension.Expression);
                if (dimension.Numeric)
                {
                    _numeric.Add(dimension.Name);
                }
            }
        }
        Allowed = [.. _byName.Keys.OrderBy(name => name, StringComparer.Ordinal)];
        TenantGroupColumns = tenantAttributes is null
            ? []
            : [.. tenantAttributes.Declared.Select(name => TenantAttributeRegistry.GroupPrefix + name)];
        ReferenceColumns = referenceTables is null ? [] : referenceTables.ColumnNames;
    }

    public IReadOnlyList<string> Allowed { get; }

    public IReadOnlyList<string> TenantGroupColumns { get; }

    public IReadOnlyList<string> ReferenceColumns { get; }

    public bool TryResolveGroupBy(string? requested, out string column)
    {
        if (TryResolve(requested, out column))
        {
            return true;
        }

        if (_tenantAttributes is not null && _tenantAttributes.TryResolveGroupColumn(requested, out string attribute))
        {
            column = TenantAttributeRegistry.GroupPrefix + attribute;
            return true;
        }

        if (_referenceTables is not null && _referenceTables.TryResolveColumn(requested, out ReferenceColumnRef reference))
        {
            column = reference.FullName;
            return true;
        }

        column = string.Empty;
        return false;
    }

    public bool TryResolveReference(string? requested, out ReferenceColumnRef reference)
    {
        if (_referenceTables is not null && _referenceTables.TryResolveColumn(requested, out reference))
        {
            return true;
        }

        reference = default!;
        return false;
    }

    public string GroupByRejectionMessage(string parameterName, string? requested) =>
        TenantGroupColumns.Count == 0 && ReferenceColumns.Count == 0
            ? RejectionMessage(parameterName, requested)
            : $"'{parameterName}' must be one of: {string.Join(", ", Allowed.Concat(TenantGroupColumns).Concat(ReferenceColumns))}. "
                + $"Got '{requested}', which is not a known column, an active dimension, a declared tenant attribute or a reference attribute.";

    public bool TryResolve(string? requested, out string column)
    {
        if (requested is not null && _byName.TryGetValue(requested, out string? canonical))
        {
            column = canonical;
            return true;
        }

        column = string.Empty;
        return false;
    }

    internal string ExpressionFor(string name) =>
        _byName.TryGetValue(name, out string? expression) ? expression : name;

    internal bool TryResolveNumeric(string? name, out string column)
    {
        if (name is not null && _numeric.Contains(name))
        {
            column = _byName[name];
            return true;
        }
        column = string.Empty;
        return false;
    }

    public string RejectionMessage(string parameterName, string? requested) =>
        $"'{parameterName}' must be one of: {string.Join(", ", Allowed)}. "
        + $"Got '{requested}', which is not a known column or an active dimension.";
}
