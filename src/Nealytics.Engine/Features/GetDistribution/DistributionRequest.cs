namespace Nealytics.Engine.Features.GetDistribution;

using System;
using System.Collections.Generic;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;

public enum DistributionSubject
{
    Measure,
    SessionDuration,
    SessionEvents,
}

public readonly struct DistributionRequest
{
    public string ProjectId { get; init; }
    public string TenantId { get; init; }
    public TenantSet? TenantSet { get; init; }
    public DistributionSubject Subject { get; init; }
    public string? MeasureColumn { get; init; }
    public string Wire { get; init; }
    public string? EventType { get; init; }
    public IReadOnlyList<QueryFilter> Filters { get; init; }
    public string? TrafficClass { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public IReadOnlyList<double> Quantiles { get; init; }
    public IReadOnlyList<double> Edges { get; init; }
    public bool Approximate { get; init; }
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

public sealed class DistributionQuantile
{
    public double Q { get; init; }
    public double Value { get; init; }
}

public sealed class DistributionBucket
{
    public double? From { get; init; }
    public double? To { get; init; }
    public long Count { get; init; }
}

public sealed class DistributionResponse
{
    public string Of { get; init; } = string.Empty;
    public string Unit { get; init; } = string.Empty;
    public string? EventType { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public string Mode { get; init; } = "exact";
    public long Count { get; init; }
    public double Min { get; init; }
    public double Max { get; init; }
    public double Avg { get; init; }
    public IReadOnlyList<DistributionQuantile> Quantiles { get; init; } = Array.Empty<DistributionQuantile>();
    public IReadOnlyList<DistributionBucket> Buckets { get; init; } = Array.Empty<DistributionBucket>();
}
