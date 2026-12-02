namespace Nealytics.Engine.Features.ConfigDiffAndFixtures;

using System;
using System.Collections.Generic;

public sealed class FixtureSuiteDocument
{
    public string? ProjectId { get; init; }
    public List<FixtureTenantAttributeSeed>? TenantAttributes { get; init; }
    public List<FixtureReferenceRowSeed>? ReferenceRows { get; init; }
    public List<FixtureEventSeed>? Events { get; init; }
    public List<FixtureCaseSpec>? Cases { get; init; }
}

public sealed class FixtureTenantAttributeSeed
{
    public string TenantId { get; init; } = string.Empty;
    public Dictionary<string, string?>? Attributes { get; init; }
}

public sealed class FixtureReferenceRowSeed
{
    public string TenantId { get; init; } = string.Empty;
    public string Table { get; init; } = string.Empty;
    public string Key { get; init; } = string.Empty;
    public Dictionary<string, string?>? Attributes { get; init; }
}

public sealed class FixtureEventSeed
{
    public Guid? EventId { get; init; }
    public string TenantId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string? UserId { get; init; }
    public string EventType { get; init; } = string.Empty;
    public string? ObjectId { get; init; }
    public DateTime Timestamp { get; init; }
    public uint Seq { get; init; }
    public string? TrafficClass { get; init; }
    public string? PagePath { get; init; }
    public string? Referrer { get; init; }
    public string? DeviceClass { get; init; }
    public string? Os { get; init; }
    public string? Browser { get; init; }
    public string? Country { get; init; }
    public string? MetadataJson { get; init; }
    public Dictionary<string, string>? Dimensions { get; init; }
    public Dictionary<string, string>? Measures { get; init; }
}

public sealed class FixtureCaseSpec
{
    public string Name { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string TenantId { get; init; } = string.Empty;
    public string? TenantSet { get; init; }
    public string? Target { get; init; }
    public string? GroupBy { get; init; }
    public string? Interval { get; init; }
    public string? Segment { get; init; }
    public string? Cohort { get; init; }
    public string? EventType { get; init; }
    public string? Traffic { get; init; }
    public string? Execution { get; init; }
    public string? Accuracy { get; init; }
    public string? Compare { get; init; }
    public string? OrderBy { get; init; }
    public string? Grain { get; init; }
    public string? BreakdownBy { get; init; }
    public string? TimeZone { get; init; }
    public int? Limit { get; init; }
    public int? WindowSeconds { get; init; }
    public List<string>? Steps { get; init; }
    public List<string>? Filters { get; init; }
    public Dictionary<string, string>? Parameters { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }

    public int ExpectStatus { get; init; } = 200;
    public double? ExpectScalarValue { get; init; }
    public double? ExpectPreviousValue { get; init; }
    public double? Tolerance { get; init; }
    public int? ExpectRowCount { get; init; }
    public string? ExpectSource { get; init; }
    public string? ExpectSelectedRollup { get; init; }
    public List<Dictionary<string, string?>>? ExpectRows { get; init; }
}

public sealed class FixtureCaseResult
{
    public string Name { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public bool Passed { get; init; }
    public int ActualStatus { get; init; }
    public string? Error { get; init; }
    public string? Diagnostic { get; init; }
}

public sealed class FixtureRunResponse
{
    public bool AllPassed { get; init; }
    public int Total { get; init; }
    public int Passed { get; init; }
    public int Failed { get; init; }
    public string EffectiveProjectId { get; init; } = string.Empty;
    public IReadOnlyList<FixtureCaseResult> Results { get; init; } = [];
}
