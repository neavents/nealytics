namespace Nealytics.Engine.Features.GetEventTimeSeries;

using System;
using System.Collections.Generic;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;

public readonly struct EventTimeSeriesRequest
{
    public string ProjectId { get; init; }
    public string TenantId { get; init; }
    public TenantSet? TenantSet { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public TimeSeriesInterval Interval { get; init; }
    public string? EventType { get; init; }
    public string? GroupByColumn { get; init; }
    public string? TimeZone { get; init; }
    public string? TrafficClass { get; init; }

    public IReadOnlyList<QueryFilter> Filters { get; init; }

    public int Limit { get; init; }

    public ComparisonKind Compare { get; init; }
    public DateTime? PreviousFrom { get; init; }
    public DateTime? PreviousTo { get; init; }
    public ActorCohort? Cohort { get; init; }
    public string? AliasEventType { get; init; }

    public QueryScope Scope => new()
    {
        ProjectId = ProjectId,
        TenantId = TenantId,
        TenantSet = TenantSet,
        From = From,
        To = To,
        TrafficClass = TrafficClass,
        EventType = EventType,
        Filters = Filters,
        Cohort = Cohort,
        AliasEventType = AliasEventType,
    };
}
