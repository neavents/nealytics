namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Nealytics.Engine.Infrastructure.Configuration;

public static class CohortClauseSql
{
    public static bool TryResolve(
        ActorCohortRegistry? cohorts,
        string? requested,
        DateTime toUtc,
        out ActorCohort? resolved,
        out string? error)
    {
        resolved = null;
        error = null;

        if (string.IsNullOrWhiteSpace(requested))
        {
            return true;
        }

        string name = requested.Trim();
        resolved = cohorts?.Find(name);
        if (resolved is null)
        {
            error = $"Unknown actor cohort '{name}'.";
            return false;
        }

        return TryValidateRange(resolved, toUtc, out error);
    }

    public static bool TryValidateRange(ActorCohort? cohort, DateTime toUtc, out string? error)
    {
        error = null;
        if (cohort is null)
        {
            return true;
        }

        if (toUtc.Year is < 1900 or > 2299)
        {
            error = "Cohort lookback window falls outside years 1900 through 2299.";
            return false;
        }

        int maxWindow = 0;
        for (int index = 0; index < cohort.Include.Count; index++)
        {
            maxWindow = Math.Max(maxWindow, cohort.Include[index].WindowDays);
        }

        for (int index = 0; index < cohort.Exclude.Count; index++)
        {
            maxWindow = Math.Max(maxWindow, cohort.Exclude[index].WindowDays);
        }

        DateTime windowStart = toUtc.AddDays(-maxWindow);
        if (windowStart.Year < 1900)
        {
            error = "Cohort lookback window falls outside years 1900 through 2299.";
            return false;
        }

        return true;
    }

    public static bool UsesStitching(ActorCohort cohort, string? aliasEventType) =>
        string.Equals(cohort.ActorKey, "user_id", StringComparison.Ordinal)
        && cohort.StitchIdentity
        && !string.IsNullOrWhiteSpace(aliasEventType);

    public static string TenantScopedKey(string tenantExpr, string actorExpr) =>
        "concat(toString(length(" + tenantExpr + ")), ':', " + tenantExpr + ", ':', " + actorExpr + ")";

    public static void AddParameters(List<KeyValuePair<string, object?>> parameters, in QueryScope scope)
    {
        if (scope.Cohort is not ActorCohort cohort)
        {
            return;
        }

        if (UsesStitching(cohort, scope.AliasEventType))
        {
            IdentityStitching.AddParameter(parameters, scope.AliasEventType!);
        }

        int clauseIndex = 0;
        for (int index = 0; index < cohort.Include.Count; index++)
        {
            AddClauseParameters(parameters, cohort.Include[index], clauseIndex++, scope.To);
        }

        for (int index = 0; index < cohort.Exclude.Count; index++)
        {
            AddClauseParameters(parameters, cohort.Exclude[index], clauseIndex++, scope.To);
        }
    }

    public static void AppendPredicates(StringBuilder sql, in QueryScope scope)
    {
        if (scope.Cohort is not ActorCohort cohort)
        {
            return;
        }

        bool stitched = UsesStitching(cohort, scope.AliasEventType);
        bool tenantScoped = scope.TenantSet is not null;
        string rawActor = stitched
            ? "coalesce(nullIf(user_id, ''), session_id)"
            : OuterActorExpression(cohort.ActorKey);
        string matchKey = tenantScoped ? TenantScopedKey("tenant_id", rawActor) : rawActor;

        sql.Append(" AND ").Append(rawActor).Append(" != ''");

        int clauseIndex = 0;
        for (int index = 0; index < cohort.Include.Count; index++)
        {
            sql.Append(" AND ").Append(matchKey).Append(" IN (");
            AppendSubquery(sql, scope, cohort, cohort.Include[index], clauseIndex++, stitched, tenantScoped);
            sql.Append(')');
        }

        for (int index = 0; index < cohort.Exclude.Count; index++)
        {
            sql.Append(" AND ").Append(matchKey).Append(" NOT IN (");
            AppendSubquery(sql, scope, cohort, cohort.Exclude[index], clauseIndex++, stitched, tenantScoped);
            sql.Append(')');
        }
    }

    private static void AddClauseParameters(
        List<KeyValuePair<string, object?>> parameters,
        ActorCohortClause clause,
        int clauseIndex,
        DateTime anchorTo)
    {
        parameters.Add(new KeyValuePair<string, object?>(FromParameter(clauseIndex), anchorTo.AddDays(-clause.WindowDays)));
        parameters.Add(new KeyValuePair<string, object?>(ToParameter(clauseIndex), anchorTo));
        parameters.Add(new KeyValuePair<string, object?>(EventTypeParameter(clauseIndex), clause.EventType));
        parameters.Add(new KeyValuePair<string, object?>(ThresholdParameter(clauseIndex), clause.Threshold));

        for (int filterIndex = 0; filterIndex < clause.Filters.Count; filterIndex++)
        {
            ScopeClause.AddFilterParameters(
                parameters,
                clause.Filters[filterIndex],
                FilterParameter(clauseIndex, filterIndex),
                FilterAttributeParameter(clauseIndex, filterIndex));
        }
    }

    private static void AppendSubquery(
        StringBuilder sql,
        in QueryScope scope,
        ActorCohort cohort,
        ActorCohortClause clause,
        int clauseIndex,
        bool stitched,
        bool tenantScoped)
    {
        StringBuilder innerWhere = new(256);
        ScopeClause.AppendProjectAndTenant(innerWhere, scope.TenantId, scope.TenantSet);
        innerWhere.Append(" AND timestamp >= {").Append(FromParameter(clauseIndex)).Append(":DateTime64}");
        innerWhere.Append(" AND timestamp < {").Append(ToParameter(clauseIndex)).Append(":DateTime64}");
        innerWhere.Append(" AND event_type = {").Append(EventTypeParameter(clauseIndex)).Append(":String}");

        for (int filterIndex = 0; filterIndex < clause.Filters.Count; filterIndex++)
        {
            innerWhere.Append(" AND ");
            ScopeClause.AppendFilterExpression(
                innerWhere,
                clause.Filters[filterIndex],
                FilterParameter(clauseIndex, filterIndex),
                FilterAttributeParameter(clauseIndex, filterIndex),
                normalise: true,
                rollup: null,
                tenantId: scope.TenantId,
                tenantSet: scope.TenantSet);
        }

        if (stitched)
        {
            if (tenantScoped)
            {
                AppendTenantStitchedSubquery(sql, scope, innerWhere, clause, clauseIndex);
                return;
            }

            sql.Append("WITH matched AS (SELECT ").Append(IdentityStitching.StitchedColumn).Append(" FROM ");
            IdentityStitching.AppendStitchedSource(sql, scope.TenantId, scope.TenantSet, innerWhere.ToString());
            sql.Append(" WHERE ").Append(IdentityStitching.StitchedColumn).Append(" != '' GROUP BY ")
                .Append(IdentityStitching.StitchedColumn).Append(" HAVING ");
            AppendHavingAggregate(sql, clause, clauseIndex);
            sql.Append("), links AS (");
            IdentityStitching.AppendLinks(sql, scope.TenantId, scope.TenantSet);
            sql.Append(") SELECT ").Append(IdentityStitching.StitchedColumn).Append(" FROM matched UNION ALL ")
                .Append("SELECT anonymous_id FROM links WHERE identity_id IN (SELECT ")
                .Append(IdentityStitching.StitchedColumn).Append(" FROM matched) UNION ALL ")
                .Append("SELECT hop1.anonymous_id FROM links AS hop1 INNER JOIN links AS hop2 ")
                .Append("ON hop1.identity_id = hop2.anonymous_id WHERE hop2.identity_id IN (SELECT ")
                .Append(IdentityStitching.StitchedColumn).Append(" FROM matched)");
            return;
        }

        if (string.Equals(cohort.ActorKey, "session_id", StringComparison.Ordinal))
        {
            innerWhere.Append(" AND session_id != ''");
        }
        else
        {
            innerWhere.Append(" AND ").Append(cohort.ActorKey).Append(" IS NOT NULL AND ")
                .Append(cohort.ActorKey).Append(" != ''");
        }

        string rawActor = OuterActorExpression(cohort.ActorKey);
        string selectedKey = tenantScoped ? TenantScopedKey("tenant_id", rawActor) : rawActor;
        string groupBy = tenantScoped ? "tenant_id, " + rawActor : rawActor;

        sql.Append("SELECT ").Append(selectedKey)
            .Append(" FROM nealytics_core.global_events").Append(innerWhere)
            .Append(" GROUP BY ").Append(groupBy)
            .Append(" HAVING ");
        AppendHavingAggregate(sql, clause, clauseIndex);
    }

    private static void AppendTenantStitchedSubquery(
        StringBuilder sql,
        in QueryScope scope,
        StringBuilder innerWhere,
        ActorCohortClause clause,
        int clauseIndex)
    {
        sql.Append("WITH links AS (SELECT tenant_id, session_id AS anonymous_id, ")
            .Append("argMax(assumeNotNull(coalesce(user_id, object_id)), timestamp) AS identity_id ")
            .Append("FROM nealytics_core.global_events");
        ScopeClause.AppendProjectAndTenant(sql, scope.TenantId, scope.TenantSet);
        sql.Append(" AND event_type = {").Append(IdentityStitching.AliasParameter).Append(":String}")
            .Append(" AND session_id != '' AND (user_id IS NOT NULL OR object_id IS NOT NULL)")
            .Append(" GROUP BY tenant_id, anonymous_id), resolved AS (SELECT hop1.tenant_id AS tenant_id, ")
            .Append("hop1.anonymous_id AS anonymous_id, ")
            .Append("if(hop2.identity_id != '', hop2.identity_id, hop1.identity_id) AS identity_id ")
            .Append("FROM links AS hop1 LEFT ANY JOIN links AS hop2 ")
            .Append("ON hop1.tenant_id = hop2.tenant_id AND hop1.identity_id = hop2.anonymous_id), ")
            .Append("matched AS (SELECT ")
            .Append(TenantScopedKey("e_tenant_id", "stitched_id")).Append(" AS scoped_actor FROM (")
            .Append("SELECT e.tenant_id AS e_tenant_id, e.*, multiIf(")
            .Append("ifNull(e.user_id, '') != '', ifNull(e.user_id, ''), ")
            .Append("resolved.identity_id != '', resolved.identity_id, ")
            .Append("e.session_id) AS stitched_id ")
            .Append("FROM (SELECT * FROM nealytics_core.global_events").Append(innerWhere).Append(") AS e ")
            .Append("LEFT ANY JOIN resolved ON e.tenant_id = resolved.tenant_id AND e.session_id = resolved.anonymous_id) ")
            .Append("WHERE stitched_id != '' GROUP BY e_tenant_id, stitched_id HAVING ");
        AppendHavingAggregate(sql, clause, clauseIndex);
        sql.Append(") SELECT scoped_actor FROM matched UNION ALL ")
            .Append("SELECT ").Append(TenantScopedKey("tenant_id", "anonymous_id"))
            .Append(" FROM links WHERE ").Append(TenantScopedKey("tenant_id", "identity_id"))
            .Append(" IN (SELECT scoped_actor FROM matched) UNION ALL ")
            .Append("SELECT ").Append(TenantScopedKey("hop1.tenant_id", "hop1.anonymous_id"))
            .Append(" FROM links AS hop1 INNER JOIN links AS hop2 ")
            .Append("ON hop1.tenant_id = hop2.tenant_id AND hop1.identity_id = hop2.anonymous_id WHERE ")
            .Append(TenantScopedKey("hop2.tenant_id", "hop2.identity_id"))
            .Append(" IN (SELECT scoped_actor FROM matched)");
    }

    private static string OuterActorExpression(string actorKey) => actorKey switch
    {
        "session_id" => "session_id",
        _ => "assumeNotNull(" + actorKey + ")",
    };

    private static void AppendHavingAggregate(StringBuilder sql, ActorCohortClause clause, int clauseIndex)
    {
        switch (clause.Aggregation)
        {
            case "count":
                sql.Append("toFloat64(count())");
                break;
            case "distinct_days":
                sql.Append("toFloat64(uniqExact(toDate(timestamp)))");
                break;
            case "sum":
                sql.Append("toFloat64(coalesce(sum(").Append(clause.Measure).Append("), 0))");
                break;
            default:
                sql.Append("toFloat64(").Append(clause.Aggregation).Append("OrNull(").Append(clause.Measure).Append("))");
                break;
        }

        sql.Append(' ').Append(clause.Operator).Append(" {")
            .Append(ThresholdParameter(clauseIndex)).Append(":Float64}");
    }

    private static string FromParameter(int clauseIndex) =>
        string.Create(CultureInfo.InvariantCulture, $"cohort{clauseIndex}From");

    private static string ToParameter(int clauseIndex) =>
        string.Create(CultureInfo.InvariantCulture, $"cohort{clauseIndex}To");

    private static string EventTypeParameter(int clauseIndex) =>
        string.Create(CultureInfo.InvariantCulture, $"cohort{clauseIndex}EventType");

    private static string ThresholdParameter(int clauseIndex) =>
        string.Create(CultureInfo.InvariantCulture, $"cohort{clauseIndex}Threshold");

    private static string FilterParameter(int clauseIndex, int filterIndex) =>
        string.Create(CultureInfo.InvariantCulture, $"cohort{clauseIndex}Filter{filterIndex}");

    private static string FilterAttributeParameter(int clauseIndex, int filterIndex) =>
        string.Create(CultureInfo.InvariantCulture, $"cohort{clauseIndex}Filter{filterIndex}Attr");
}
