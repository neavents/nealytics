namespace Nealytics.Engine.Features.GetNamedMetric;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;

public static class NamedMetricRequestFactory
{
    public static NamedMetricRequestResult Create(
        ReadIdentity identity,
        string name,
        string? from,
        string? to,
        string? traffic,
        IReadOnlyList<string> filters,
        NamedMetricRegistry metrics,
        QueryColumns columns,
        MeasureRegistry measures,
        int defaultRangeHours,
        DateTime nowUtc,
        EventSegmentRegistry segments,
        string? segment,
        IReadOnlyList<QueryFilter>? additionalFilters = null,
        IReadOnlyList<string>? groupBy = null,
        string? execution = null,
        string? accuracy = null,
        string? compare = null,
        ActorCohortRegistry? cohorts = null,
        string? cohort = null,
        string? aliasEventType = null)
    {
        if (identity.Rejected)
        {
            return new(null, identity.Outcome == ReadIdentityOutcome.BadRequest ? 400 : 403, identity.ErrorMessage);
        }
        if (string.IsNullOrWhiteSpace(identity.ProjectId)
            || (string.IsNullOrWhiteSpace(identity.TenantId) && identity.TenantSet is null))
        {
            return new(null, 403, null);
        }
        if (identity.ProjectId.Length > 256 || identity.TenantId?.Length > 256)
        {
            return new(null, 400, "Project and tenant identifiers must not exceed 256 characters.");
        }
        NamedMetric? definition = metrics.Find(name);
        if (definition is null)
        {
            return new(null, 404, "Unknown named metric.");
        }
        string? executionViolation = AnalyticsExecution.Violation(execution, accuracy, [definition]);
        if (executionViolation is not null)
        {
            return new(null, 400, executionViolation);
        }
        if (!ComparisonWindow.TryParse(compare, out ComparisonKind compareKind, out string? compareError))
        {
            return new(null, 400, compareError);
        }
        EventSegment? selection = null;
        if (!string.IsNullOrEmpty(segment))
        {
            selection = segments.Find(segment);
            if (selection is null)
            {
                return new(null, 404, "Unknown event segment.");
            }
        }
        DateTime end = Milliseconds(nowUtc.ToUniversalTime());
        if (end.Year is < 1900 or > 2299 || defaultRangeHours is < 1 or > 3_506_328)
        {
            return new(null, 400, "The configured lookback and current time must fit the supported range.");
        }
        DateTime start = end.AddHours(-defaultRangeHours);
        if (!TryTime(from, start, out start) || !TryTime(to, end, out end) || start >= end)
        {
            return new(null, 400, "Use a valid UTC range [from, to) within years 1900 through 2299.");
        }
        if (!ComparisonWindow.TryResolvePreviousRange(
                compareKind, start, end, out DateTime prevStart, out DateTime prevEnd, out string? rangeError))
        {
            return new(null, 400, rangeError);
        }
        if (!CohortClauseSql.TryResolve(cohorts, cohort, end, out ActorCohort? resolvedCohort, out string? cohortError))
        {
            return new(null, 400, cohortError);
        }
        if (compareKind != ComparisonKind.None
            && !CohortClauseSql.TryValidateRange(resolvedCohort, prevEnd, out string? prevCohortError))
        {
            return new(null, 400, prevCohortError);
        }
        if (!TrafficFilter.TryParse(traffic, out string? trafficClass))
        {
            return new(null, 400, TrafficFilter.Rejection(traffic));
        }
        if (filters.Count > 32)
        {
            return new(null, 400, "At most 32 filters are supported.");
        }
        FilterParser.Result parsed = FilterParser.Parse(filters, columns, measures, 256);
        if (parsed.Outcome != FilterParser.Outcome.Ok)
        {
            return new(null, 400, FilterRejection.Message(parsed, columns, measures, 256));
        }
        IReadOnlyList<QueryFilter> combined = parsed.Filters;
        IReadOnlyList<QueryFilter> unitPinned = parsed.Filters;
        FilterNode? segmentTree = null;
        if (selection is not null)
        {
            if (selection.IsCompound && selection.CompiledTree is not null)
            {
                segmentTree = selection.CompiledTree;
                List<QueryFilter> pinned = new(selection.PinnedFilters.Count + parsed.Filters.Count);
                pinned.AddRange(selection.PinnedFilters);
                pinned.AddRange(parsed.Filters);
                unitPinned = pinned;
            }
            else
            {
                List<QueryFilter> conditions = new(selection.CompiledFilters.Count + parsed.Filters.Count);
                conditions.AddRange(selection.CompiledFilters);
                conditions.AddRange(parsed.Filters);
                combined = conditions;
                unitPinned = conditions;
            }
        }
        if (additionalFilters is not null && additionalFilters.Count != 0)
        {
            List<QueryFilter> extended = new(combined.Count + additionalFilters.Count);
            extended.AddRange(combined);
            extended.AddRange(additionalFilters);
            combined = extended;
            if (!ReferenceEquals(unitPinned, combined))
            {
                List<QueryFilter> extendedPinned = new(unitPinned.Count + additionalFilters.Count);
                extendedPinned.AddRange(unitPinned);
                extendedPinned.AddRange(additionalFilters);
                unitPinned = extendedPinned;
            }
            else
            {
                unitPinned = extended;
            }
        }
        string? violation = MetricProjection.UnitViolation(definition, measures, unitPinned, groupBy);
        if (violation is not null)
        {
            return new(null, 400, violation);
        }
        QueryScope scope = new QueryScope
        {
            ProjectId = identity.ProjectId,
            TenantId = identity.TenantId ?? string.Empty,
            TenantSet = identity.TenantSet,
            From = start,
            To = end,
            TrafficClass = trafficClass,
            EventType = definition.EventType,
            Filters = combined,
            SegmentTree = segmentTree,
            Cohort = resolvedCohort,
            AliasEventType = aliasEventType
        };
        string? budget = AnalyticsQueryBudget.Violation(scope.Filters, groupBy?.Select(columns.ExpressionFor), scope.SegmentTree);
        if (budget is not null)
        {
            return new(null, 400, budget);
        }
        return new(new NamedMetricRequest(definition, scope)
        {
            Segment = selection?.Name,
            Execution = string.IsNullOrEmpty(execution) ? "auto" : execution,
            Compare = compareKind,
            PreviousFrom = compareKind == ComparisonKind.None ? null : prevStart,
            PreviousTo = compareKind == ComparisonKind.None ? null : prevEnd
        }, 200, null);
    }

    private static bool TryTime(string? value, DateTime fallback, out DateTime result)
    {
        result = fallback;
        if (!string.IsNullOrEmpty(value))
        {
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed))
            {
                return false;
            }
            result = Milliseconds(parsed.UtcDateTime);
        }
        return result.Year is >= 1900 and <= 2299;
    }

    private static DateTime Milliseconds(DateTime value) =>
        new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
}
