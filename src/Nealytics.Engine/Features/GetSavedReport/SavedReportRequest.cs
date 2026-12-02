namespace Nealytics.Engine.Features.GetSavedReport;

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;

public sealed record SavedReportRequest(SavedReport Definition, QueryScope Scope)
{
    public string Execution { get; init; } = "auto";
    public ComparisonKind Compare { get; init; }
    public DateTime? PreviousFrom { get; init; }
    public DateTime? PreviousTo { get; init; }
}

public readonly record struct SavedReportRequestResult(
    SavedReportRequest? Request, int StatusCode, string? Error);

public sealed class SavedReportValue
{
    public string Name { get; init; } = string.Empty;
    public string Metric { get; init; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Value { get; init; }
    public string? Unit { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousValue { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Delta { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeltaPercent { get; init; }
}

public sealed class SavedReportGroup
{
    public string Name { get; init; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Value { get; init; }
}

public sealed class SavedReportRow
{
    public DateTime? Bucket { get; init; }
    public IReadOnlyList<SavedReportGroup> Groups { get; init; } = Array.Empty<SavedReportGroup>();
    public IReadOnlyList<SavedReportValue> Fields { get; init; } = Array.Empty<SavedReportValue>();
}

public sealed class SavedReportResponse
{
    public string Name { get; init; } = string.Empty;
    public int Version { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public string? Segment { get; init; }
    public IReadOnlyList<SavedReportValue> Fields { get; init; } = Array.Empty<SavedReportValue>();
    public IReadOnlyList<SavedReportRow> Rows { get; init; } = Array.Empty<SavedReportRow>();
    public string Shape { get; init; } = "scalar";
    public string NumericEncoding { get; init; } = "string";
    public string Source { get; init; } = "raw";
    public string Accuracy { get; init; } = "exact";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Compare { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? PreviousFrom { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? PreviousTo { get; init; }
}
