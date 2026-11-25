namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Nealytics.Engine.Infrastructure.Configuration;

public static class ReferenceLookupSql
{
    public static string MapAlias(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"__ref_map_{index}");

    public static string TableParameter(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"refGroup{index}Table");

    public static string AttributeParameter(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"refGroup{index}Attr");

    public static string ScopedKey(string tenantExpr, string keyExpr) =>
        "concat(toString(length(" + tenantExpr + ")), ':', " + tenantExpr + ", ':', " + keyExpr + ")";

    public static void AddFilterParameters(
        List<KeyValuePair<string, object?>> parameters,
        string column,
        string prefixParam)
    {
        if (!ReferenceTableRegistry.TryParseColumn(column, out string table, out string attribute))
        {
            return;
        }

        parameters.Add(new KeyValuePair<string, object?>(prefixParam + "RefTable", table));
        parameters.Add(new KeyValuePair<string, object?>(prefixParam + "RefAttr", attribute));
    }

    public static void AppendFilterPredicate(
        StringBuilder sql,
        in QueryFilter filter,
        string baseParam,
        string prefixParam,
        string? tenantId,
        TenantSet? tenantSet)
    {
        string joinColumn = filter.ReferenceJoinColumn
            ?? throw new InvalidOperationException($"Reference column '{filter.Column}' is missing its join column.");
        string rawKey = "ifNull(toString(" + joinColumn + "), '')";
        string tableParam = prefixParam + "RefTable";
        string attrParam = prefixParam + "RefAttr";

        bool tenantScoped = tenantSet is not null;
        string eventKey = tenantScoped ? ScopedKey("tenant_id", rawKey) : rawKey;
        string refKey = tenantScoped ? ScopedKey("tenant_id", "key_value") : "key_value";

        bool matchEmpty = filter.Comparison == FilterComparison.IsEmpty
            || (filter.Comparison == FilterComparison.Equal && string.IsNullOrEmpty(filter.Value));
        if (matchEmpty)
        {
            sql.Append(eventKey).Append(" NOT IN (SELECT rk FROM (");
            AppendLatestSubquery(sql, refKey, tenantId, tenantSet, tableParam, attrParam);
            sql.Append(") WHERE rv != '')");
            return;
        }

        bool matchNonEmpty = filter.Comparison == FilterComparison.IsNotEmpty
            || (filter.Comparison == FilterComparison.NotEqual && string.IsNullOrEmpty(filter.Value));
        if (matchNonEmpty)
        {
            sql.Append(eventKey).Append(" IN (SELECT rk FROM (");
            AppendLatestSubquery(sql, refKey, tenantId, tenantSet, tableParam, attrParam);
            sql.Append(") WHERE rv != '')");
            return;
        }

        if (filter.Comparison is FilterComparison.NotEqual or FilterComparison.NotIn)
        {
            QueryFilter positive = filter.Comparison == FilterComparison.NotEqual
                ? QueryFilter.Equals(filter.Column, filter.Value)
                : QueryFilter.In(filter.Column, filter.Values ?? [filter.Value]);
            sql.Append(eventKey).Append(" NOT IN (SELECT rk FROM (");
            AppendLatestSubquery(sql, refKey, tenantId, tenantSet, tableParam, attrParam);
            sql.Append(") WHERE ");
            ScopeClause.AppendStringValueComparison(sql, "rv", positive, baseParam);
            sql.Append(')');
            return;
        }

        sql.Append(eventKey).Append(" IN (SELECT rk FROM (");
        AppendLatestSubquery(sql, refKey, tenantId, tenantSet, tableParam, attrParam);
        sql.Append(") WHERE ");
        ScopeClause.AppendStringValueComparison(sql, "rv", filter, baseParam);
        sql.Append(')');
    }

    public static void AddGroupParameter(
        List<KeyValuePair<string, object?>> parameters,
        string? column,
        int index = 0)
    {
        string table = string.Empty;
        string attribute = string.Empty;
        if (column is null || !ReferenceTableRegistry.TryParseColumn(column, out table, out attribute))
        {
            return;
        }

        parameters.Add(new KeyValuePair<string, object?>(TableParameter(index), table));
        parameters.Add(new KeyValuePair<string, object?>(AttributeParameter(index), attribute));
    }

    public static string Prelude(string column, string? tenantId, TenantSet? tenantSet, int index = 0)
    {
        _ = column;
        StringBuilder sql = new(256);
        sql.Append("(SELECT (groupArray(rk), groupArray(rv)) FROM (SELECT ")
            .Append(ScopedKey("tenant_id", "key_value")).Append(" AS rk, argMax(value, updated_at) AS rv FROM ")
            .Append(ReferenceTableRegistry.QualifiedTable);
        ScopeClause.AppendProjectAndTenant(sql, tenantId, tenantSet);
        sql.Append(" AND table_name = {").Append(TableParameter(index)).Append(":String}")
            .Append(" AND attribute = {").Append(AttributeParameter(index)).Append(":String}")
            .Append(" GROUP BY tenant_id, key_value)) AS ").Append(MapAlias(index));
        return sql.ToString();
    }

    public static string MappedKey(string joinColumn, int index = 0)
    {
        string alias = MapAlias(index);
        string eventKey = ScopedKey("tenant_id", "ifNull(toString(" + joinColumn + "), '')");
        return "transform(" + eventKey + ", " + alias + ".1, " + alias + ".2, '')";
    }

    private static void AppendLatestSubquery(
        StringBuilder sql,
        string refKey,
        string? tenantId,
        TenantSet? tenantSet,
        string tableParam,
        string attrParam)
    {
        sql.Append("SELECT ").Append(refKey).Append(" AS rk, argMax(value, updated_at) AS rv FROM ")
            .Append(ReferenceTableRegistry.QualifiedTable);
        ScopeClause.AppendProjectAndTenant(sql, tenantId, tenantSet);
        sql.Append(" AND table_name = {").Append(tableParam).Append(":String}")
            .Append(" AND attribute = {").Append(attrParam).Append(":String}")
            .Append(" GROUP BY tenant_id, key_value");
    }
}
