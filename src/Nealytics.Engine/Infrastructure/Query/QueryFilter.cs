namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Collections.Generic;

public enum FilterComparison
{
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
    In,
    NotIn,
    StartsWith,
    IsEmpty,
    IsNotEmpty,
}

public readonly struct QueryFilter
{
    public string Column { get; init; }
    public string Value { get; init; }
    public IReadOnlyList<string>? Values { get; init; }
    public FilterComparison Comparison { get; init; }
    public bool IsMeasure { get; init; }
    public string? ReferenceJoinColumn { get; init; }

    public static QueryFilter Equals(string column, string value) =>
        new() { Column = column, Value = value, Comparison = FilterComparison.Equal };

    public static QueryFilter NotEquals(string column, string value) =>
        new() { Column = column, Value = value, Comparison = FilterComparison.NotEqual };

    public static QueryFilter In(string column, IReadOnlyList<string> values) =>
        new() { Column = column, Value = values[0], Values = values, Comparison = FilterComparison.In };

    public static QueryFilter NotIn(string column, IReadOnlyList<string> values) =>
        new() { Column = column, Value = values[0], Values = values, Comparison = FilterComparison.NotIn };

    public static QueryFilter StartsWith(string column, string prefix) =>
        new() { Column = column, Value = prefix, Comparison = FilterComparison.StartsWith };

    public static QueryFilter IsEmpty(string column) =>
        new() { Column = column, Value = string.Empty, Comparison = FilterComparison.IsEmpty };

    public static QueryFilter IsNotEmpty(string column) =>
        new() { Column = column, Value = string.Empty, Comparison = FilterComparison.IsNotEmpty };

    public static string Operator(FilterComparison comparison) => comparison switch
    {
        FilterComparison.Equal => "=",
        FilterComparison.NotEqual => "!=",
        FilterComparison.Less => "<",
        FilterComparison.LessOrEqual => "<=",
        FilterComparison.Greater => ">",
        FilterComparison.GreaterOrEqual => ">=",
        FilterComparison.In => "IN",
        FilterComparison.NotIn => "NOT IN",
        FilterComparison.StartsWith => "starts_with",
        FilterComparison.IsEmpty => "is_empty",
        FilterComparison.IsNotEmpty => "is_not_empty",
        _ => throw new ArgumentOutOfRangeException(nameof(comparison), comparison, "Unhandled comparison."),
    };
}
