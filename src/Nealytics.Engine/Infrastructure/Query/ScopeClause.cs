namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Nealytics.Engine.Infrastructure.Configuration;

public readonly struct TenantSet
{
    public string Attribute { get; init; }
    public string Value { get; init; }

    public string Describe() => Attribute + ":" + Value;
}

public readonly struct QueryScope
{
    public string ProjectId { get; init; }
    public string TenantId { get; init; }
    public TenantSet? TenantSet { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public string? TrafficClass { get; init; }
    public string? EventType { get; init; }
    public IReadOnlyList<QueryFilter> Filters { get; init; }
    public FilterNode? SegmentTree { get; init; }
    public ActorCohort? Cohort { get; init; }
    public string? AliasEventType { get; init; }
}

public static class ScopeClause
{
    public static List<KeyValuePair<string, object?>> Parameters(in QueryScope scope, int capacity = 8)
    {
        List<KeyValuePair<string, object?>> parameters = new(capacity)
        {
            new KeyValuePair<string, object?>("projectId", scope.ProjectId),
            new KeyValuePair<string, object?>("tenantId", scope.TenantId),
            new KeyValuePair<string, object?>("fromTimestamp", scope.From),
            new KeyValuePair<string, object?>("toTimestamp", scope.To),
        };

        if (scope.TrafficClass is not null)
        {
            parameters.Add(new KeyValuePair<string, object?>("trafficClass", scope.TrafficClass));
        }

        AddTenantSetParameters(parameters, scope.TenantSet);

        if (!string.IsNullOrEmpty(scope.EventType))
        {
            parameters.Add(new KeyValuePair<string, object?>("eventType", scope.EventType));
        }

        IReadOnlyList<QueryFilter> filters = scope.Filters ?? [];
        for (int i = 0; i < filters.Count; i++)
        {
            AddFilterParameters(parameters, filters[i], FilterParameter(i), FilterAttributeParameter(i));
        }

        if (scope.SegmentTree is FilterNode segmentTree)
        {
            int nextIndex = 0;
            AddTreeParameters(parameters, segmentTree, ref nextIndex);
        }

        CohortClauseSql.AddParameters(parameters, scope);

        return parameters;
    }

    private static void AddTreeParameters(List<KeyValuePair<string, object?>> parameters, FilterNode node, ref int index)
    {
        if (node.Leaf is QueryFilter leaf)
        {
            AddFilterParameters(parameters, leaf, SegmentFilterParameter(index), SegmentAttributeParameter(index));
            index++;
            return;
        }

        foreach (FilterNode child in node.Children)
        {
            AddTreeParameters(parameters, child, ref index);
        }
    }

    internal static void AddFilterParameters(
        List<KeyValuePair<string, object?>> parameters,
        in QueryFilter filter,
        string baseParam,
        string attributeParam)
    {
        if (TenantAttributeRegistry.IsGroupColumn(filter.Column))
        {
            parameters.Add(new KeyValuePair<string, object?>(
                attributeParam, TenantAttributeRegistry.AttributeOf(filter.Column)));
        }

        if (ReferenceTableRegistry.IsReferenceColumn(filter.Column))
        {
            ReferenceLookupSql.AddFilterParameters(parameters, filter.Column, baseParam);
        }

        if (filter.Comparison is FilterComparison.IsEmpty or FilterComparison.IsNotEmpty)
        {
            return;
        }

        if (filter.Comparison is FilterComparison.In or FilterComparison.NotIn)
        {
            IReadOnlyList<string> values = filter.Values ?? [filter.Value];
            for (int item = 0; item < values.Count; item++)
            {
                parameters.Add(new KeyValuePair<string, object?>(SetItemParameter(baseParam, item), values[item]));
            }
            return;
        }

        object value = filter.IsMeasure
            ? double.Parse(filter.Value, NumberStyles.Float, CultureInfo.InvariantCulture)
            : filter.Value;
        parameters.Add(new KeyValuePair<string, object?>(baseParam, value));
    }

    public static void AddTenantSetParameters(List<KeyValuePair<string, object?>> parameters, TenantSet? set)
    {
        if (set is TenantSet members)
        {
            parameters.Add(new KeyValuePair<string, object?>("tenantSetAttribute", members.Attribute));
            parameters.Add(new KeyValuePair<string, object?>("tenantSetValue", members.Value));
        }
    }

    public static string TenantMembers =>
        "SELECT tenant_id FROM " + TenantAttributeRegistry.QualifiedTable
        + " FINAL WHERE project_id = {projectId:String} AND attribute = {tenantSetAttribute:String}"
        + " AND value = {tenantSetValue:String}";

    public static void AppendProjectAndTenant(StringBuilder sql, string? tenantId, TenantSet? set)
    {
        sql.Append(" WHERE project_id = {projectId:String} AND ");
        AppendTenant(sql, tenantId, set);
    }

    public static void AppendTenant(StringBuilder sql, string? tenantId, TenantSet? set)
    {
        if (set is null)
        {
            sql.Append("tenant_id = {tenantId:String}");
            return;
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            sql.Append("tenant_id = {tenantId:String} AND ");
        }

        sql.Append("tenant_id IN (").Append(TenantMembers).Append(')');
    }

    public static void AppendGroupRollupTenant(StringBuilder sql, TenantSet set)
    {
        sql.Append(" WHERE project_id = {projectId:String} AND ")
            .Append(RollupRegistry.TenantAttributeColumn(set.Attribute))
            .Append(" = {tenantSetValue:String}");
    }

    public static void AppendRaw(StringBuilder sql, in QueryScope scope, bool exclusiveEnd = false)
    {
        AppendProjectAndTenant(sql, scope.TenantId, scope.TenantSet);
        sql.Append(" AND timestamp >= {fromTimestamp:DateTime64} AND timestamp ")
            .Append(exclusiveEnd ? "<" : "<=").Append(" {toTimestamp:DateTime64}");
        sql.Append(TrafficFilter.Clause(scope.TrafficClass));

        if (!string.IsNullOrEmpty(scope.EventType))
        {
            sql.Append(" AND event_type = {eventType:String}");
        }

        AppendFilters(sql, scope.Filters, normalise: true, null, scope.TenantId, scope.TenantSet);
        AppendSegmentTree(sql, scope.SegmentTree, normalise: true, null, scope.TenantId, scope.TenantSet);
        CohortClauseSql.AppendPredicates(sql, scope);
    }

    public static void AppendRollup(StringBuilder sql, in QueryScope scope, string bucketColumn) =>
        AppendRollup(sql, scope, bucketColumn, null);

    public static void AppendRollup(StringBuilder sql, in QueryScope scope, string bucketColumn, Rollup? rollup)
    {
        if (rollup is { IsGroupRollup: true } && scope.TenantSet is TenantSet set)
        {
            AppendGroupRollupTenant(sql, set);
        }
        else
        {
            AppendProjectAndTenant(sql, scope.TenantId, scope.TenantSet);
        }

        sql.Append(" AND ").Append(bucketColumn).Append(" >= {fromTimestamp:DateTime64} AND ")
            .Append(bucketColumn).Append(" < {toTimestamp:DateTime64}");
        sql.Append(TrafficFilter.Clause(scope.TrafficClass));

        if (!string.IsNullOrEmpty(scope.EventType))
        {
            sql.Append(" AND event_type = {eventType:String}");
        }

        AppendFilters(sql, scope.Filters, normalise: false, rollup);
        AppendSegmentTree(sql, scope.SegmentTree, normalise: false, rollup);
    }

    public static bool HasMeasureFilter(IReadOnlyList<QueryFilter>? filters)
    {
        if (filters is null)
        {
            return false;
        }

        foreach (QueryFilter filter in filters)
        {
            if (filter.IsMeasure)
            {
                return true;
            }
        }

        return false;
    }

    private static void AppendFilters(
        StringBuilder sql,
        IReadOnlyList<QueryFilter>? filters,
        bool normalise,
        Rollup? rollup,
        string? tenantId = null,
        TenantSet? tenantSet = null)
    {
        if (filters is null)
        {
            return;
        }

        for (int i = 0; i < filters.Count; i++)
        {
            sql.Append(" AND ");
            AppendSingleFilter(sql, filters[i], FilterParameter(i), FilterAttributeParameter(i), normalise, rollup, tenantId, tenantSet);
        }
    }

    private static void AppendSegmentTree(
        StringBuilder sql,
        FilterNode? tree,
        bool normalise,
        Rollup? rollup,
        string? tenantId = null,
        TenantSet? tenantSet = null)
    {
        if (tree is null)
        {
            return;
        }

        int nextIndex = 0;
        sql.Append(" AND ");
        AppendNode(sql, tree, ref nextIndex, normalise, rollup, tenantId, tenantSet);
    }

    private static void AppendNode(
        StringBuilder sql,
        FilterNode node,
        ref int index,
        bool normalise,
        Rollup? rollup,
        string? tenantId,
        TenantSet? tenantSet)
    {
        if (node.Leaf is QueryFilter leaf)
        {
            AppendSingleFilter(sql, leaf, SegmentFilterParameter(index), SegmentAttributeParameter(index), normalise, rollup, tenantId, tenantSet);
            index++;
            return;
        }

        if (node.Group == FilterGroupKind.None)
        {
            sql.Append("NOT ");
        }

        string joiner = node.Group is FilterGroupKind.Any or FilterGroupKind.None ? " OR " : " AND ";
        sql.Append('(');
        for (int i = 0; i < node.Children.Count; i++)
        {
            if (i > 0)
            {
                sql.Append(joiner);
            }
            AppendNode(sql, node.Children[i], ref index, normalise, rollup, tenantId, tenantSet);
        }
        sql.Append(')');
    }

    internal static void AppendFilterExpression(
        StringBuilder sql,
        in QueryFilter filter,
        string baseParam,
        string attributeParam,
        bool normalise,
        Rollup? rollup,
        string? tenantId = null,
        TenantSet? tenantSet = null) =>
        AppendSingleFilter(sql, filter, baseParam, attributeParam, normalise, rollup, tenantId, tenantSet);

    internal static void AppendStringValueComparison(
        StringBuilder sql, string target, in QueryFilter filter, string baseParam) =>
        AppendStringComparison(sql, target, filter, baseParam);

    private static void AppendSingleFilter(
        StringBuilder sql,
        in QueryFilter filter,
        string baseParam,
        string attributeParam,
        bool normalise,
        Rollup? rollup,
        string? tenantId = null,
        TenantSet? tenantSet = null)
    {
        if (filter.IsMeasure)
        {
            sql.Append(filter.Column).Append(' ').Append(QueryFilter.Operator(filter.Comparison))
                .Append(" {").Append(baseParam).Append(":Float64}");
            return;
        }

        if (TenantAttributeRegistry.IsGroupColumn(filter.Column))
        {
            AppendTenantAttributeFilter(sql, filter, baseParam, attributeParam, rollup);
            return;
        }

        if (ReferenceTableRegistry.IsReferenceColumn(filter.Column))
        {
            ReferenceLookupSql.AppendFilterPredicate(sql, filter, baseParam, baseParam, tenantId, tenantSet);
            return;
        }

        string target = normalise
            ? filter.Comparison == FilterComparison.Equal
                ? "toString(" + filter.Column + ")"
                : "ifNull(toString(" + filter.Column + "), '')"
            : filter.Column;

        AppendStringComparison(sql, target, filter, baseParam);
    }

    private static void AppendStringComparison(
        StringBuilder sql, string target, in QueryFilter filter, string baseParam)
    {
        switch (filter.Comparison)
        {
            case FilterComparison.Equal:
                sql.Append(target).Append(" = {").Append(baseParam).Append(":String}");
                return;
            case FilterComparison.NotEqual:
                sql.Append(target).Append(" != {").Append(baseParam).Append(":String}");
                return;
            case FilterComparison.StartsWith:
                sql.Append("startsWith(").Append(target).Append(", {").Append(baseParam).Append(":String})");
                return;
            case FilterComparison.IsEmpty:
                sql.Append(target).Append(" = ''");
                return;
            case FilterComparison.IsNotEmpty:
                sql.Append(target).Append(" != ''");
                return;
            case FilterComparison.In:
            case FilterComparison.NotIn:
                sql.Append(target).Append(filter.Comparison == FilterComparison.In ? " IN (" : " NOT IN (");
                IReadOnlyList<string> values = filter.Values ?? [filter.Value];
                for (int item = 0; item < values.Count; item++)
                {
                    if (item > 0)
                    {
                        sql.Append(", ");
                    }
                    sql.Append('{').Append(SetItemParameter(baseParam, item)).Append(":String}");
                }
                sql.Append(')');
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(filter), filter.Comparison, "Unhandled string filter comparison.");
        }
    }

    private static void AppendTenantAttributeFilter(
        StringBuilder sql, in QueryFilter filter, string baseParam, string attributeParam, Rollup? rollup)
    {
        string attribute = TenantAttributeRegistry.AttributeOf(filter.Column);

        if (rollup is { IsGroupRollup: true } && rollup.HoldsTenantAttribute(attribute))
        {
            AppendStringComparison(sql, RollupRegistry.TenantAttributeColumn(attribute), filter, baseParam);
            return;
        }

        if (filter.Comparison == FilterComparison.IsEmpty)
        {
            sql.Append("tenant_id NOT IN (SELECT tenant_id FROM ").Append(TenantAttributeRegistry.QualifiedTable)
                .Append(" FINAL WHERE project_id = {projectId:String} AND attribute = {")
                .Append(attributeParam).Append(":String} AND value != '')");
            return;
        }

        if (filter.Comparison is FilterComparison.NotEqual or FilterComparison.NotIn)
        {
            if (filter.Comparison == FilterComparison.NotEqual && string.IsNullOrEmpty(filter.Value))
            {
                sql.Append("tenant_id IN (SELECT tenant_id FROM ").Append(TenantAttributeRegistry.QualifiedTable)
                    .Append(" FINAL WHERE project_id = {projectId:String} AND attribute = {")
                    .Append(attributeParam).Append(":String} AND value != '')");
                return;
            }

            QueryFilter positive = filter.Comparison == FilterComparison.NotEqual
                ? QueryFilter.Equals(filter.Column, filter.Value)
                : QueryFilter.In(filter.Column, filter.Values ?? [filter.Value]);
            sql.Append("tenant_id NOT IN (SELECT tenant_id FROM ").Append(TenantAttributeRegistry.QualifiedTable)
                .Append(" FINAL WHERE project_id = {projectId:String} AND attribute = {")
                .Append(attributeParam).Append(":String} AND ");
            AppendStringComparison(sql, "value", positive, baseParam);
            sql.Append(')');
            return;
        }

        sql.Append("tenant_id IN (SELECT tenant_id FROM ").Append(TenantAttributeRegistry.QualifiedTable)
            .Append(" FINAL WHERE project_id = {projectId:String} AND attribute = {")
            .Append(attributeParam).Append(":String} AND ");
        AppendStringComparison(sql, "value", filter, baseParam);
        sql.Append(')');
    }

    private static string FilterAttributeParameter(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"filter{index}Attribute");

    private static string FilterParameter(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"filter{index}");

    private static string SegmentAttributeParameter(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"segFilter{index}Attribute");

    private static string SegmentFilterParameter(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"segFilter{index}");

    private static string SetItemParameter(string baseParam, int item) =>
        string.Create(CultureInfo.InvariantCulture, $"{baseParam}_{item}");
}
