namespace Nealytics.Engine.Features.GetFunnel;

using System;
using System.Collections.Generic;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;

public enum FunnelGrain
{
    Sessions,
    Users,
    Identities,
}

public readonly struct FunnelStep
{
    public string EventType { get; init; }
    public string? FilterColumn { get; init; }
    public string? FilterValue { get; init; }
}

public readonly struct FunnelRequest
{
    public string ProjectId { get; init; }
    public string TenantId { get; init; }
    public TenantSet? TenantSet { get; init; }
    public IReadOnlyList<FunnelStep> Steps { get; init; }
    public FunnelGrain Grain { get; init; }
    public string? AliasEventType { get; init; }
    public string? BreakdownColumn { get; init; }
    public int WindowSeconds { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public int Limit { get; init; }
    public ActorCohort? Cohort { get; init; }
    public string? CohortAliasEventType { get; init; }
}

public sealed class FunnelStepResult
{
    public int Step { get; init; }
    public string Label { get; init; } = string.Empty;
    public long Count { get; init; }

    public double Conversion { get; init; }

    public double StepConversion { get; init; }
}

public sealed class FunnelSegment
{
    public string Key { get; init; } = string.Empty;
    public IReadOnlyList<FunnelStepResult> Steps { get; init; } = Array.Empty<FunnelStepResult>();
}

public sealed class FunnelResponse
{
    public string Grain { get; init; } = "session";
    public string? BreakdownBy { get; init; }
    public int WindowSeconds { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public bool Truncated { get; init; }
    public IReadOnlyList<FunnelStepResult> Steps { get; init; } = Array.Empty<FunnelStepResult>();
    public IReadOnlyList<FunnelSegment> Segments { get; init; } = Array.Empty<FunnelSegment>();
}
