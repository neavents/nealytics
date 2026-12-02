namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Collections.Generic;
using System.Globalization;
using Nealytics.Engine.Infrastructure.Configuration;

public static class FilterParser
{
    public const int MaxSetItems = 32;

    public enum Outcome
    {
        Ok,
        Malformed,
        UnknownColumn,
        ValueTooLong,
        NotANumber,
    }

    public readonly struct Result
    {
        public Outcome Outcome { get; init; }
        public IReadOnlyList<QueryFilter> Filters { get; init; }
        public string Offender { get; init; }
        public string Column { get; init; }
    }

    private static readonly (string Token, FilterComparison Comparison)[] Comparisons =
    [
        ("<=", FilterComparison.LessOrEqual),
        (">=", FilterComparison.GreaterOrEqual),
        ("!=", FilterComparison.NotEqual),
        ("<", FilterComparison.Less),
        (">", FilterComparison.Greater),
        ("=", FilterComparison.Equal),
    ];

    public static Result Parse(IReadOnlyList<string> raw, QueryColumns columns, int maxValueLength) =>
        Parse(raw, columns, null, maxValueLength);

    public static Result Parse(
        IReadOnlyList<string> raw, QueryColumns columns, MeasureRegistry? measures, int maxValueLength)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(columns);

        List<QueryFilter> filters = new(raw.Count);

        foreach (string entry in raw)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            int separator = entry.IndexOf(':', StringComparison.Ordinal);

            if (separator > 0 && IndexOfComparison(entry.AsSpan(0, separator)) < 0)
            {
                string name = entry[..separator];
                string value = entry[(separator + 1)..];

                if (!columns.TryResolveGroupBy(name, out string column))
                {
                    return Fail(Outcome.UnknownColumn, entry, name);
                }

                if (!TryParseColumnRhs(entry, name, column, value, maxValueLength, out QueryFilter parsedFilter, out Result error))
                {
                    return error;
                }

                if (columns.TryResolveReference(column, out ReferenceColumnRef reference))
                {
                    parsedFilter = parsedFilter with { ReferenceJoinColumn = reference.Table.JoinColumn };
                }

                filters.Add(parsedFilter);
                continue;
            }

            int operatorAt = IndexOfComparison(entry);

            if (operatorAt <= 0 || measures is null)
            {
                return Fail(Outcome.Malformed, entry, string.Empty);
            }

            (string Token, FilterComparison Comparison)? matched = ComparisonAt(entry, operatorAt);

            if (matched is null)
            {
                return Fail(Outcome.Malformed, entry, string.Empty);
            }

            (string token, FilterComparison comparison) = matched.Value;
            string leftName = entry[..operatorAt];
            string rightRaw = entry[(operatorAt + token.Length)..];
            string? measureColumn = ResolveMeasure(leftName, measures, columns);
            if (measureColumn is null)
            {
                if (comparison == FilterComparison.NotEqual
                    && !measures.IsActive(leftName)
                    && columns.TryResolveGroupBy(leftName, out string groupColumn))
                {
                    if (rightRaw.Length > maxValueLength)
                    {
                        return Fail(Outcome.ValueTooLong, entry, leftName);
                    }

                    QueryFilter notEqual = QueryFilter.NotEquals(groupColumn, rightRaw);
                    if (columns.TryResolveReference(groupColumn, out ReferenceColumnRef reference))
                    {
                        notEqual = notEqual with { ReferenceJoinColumn = reference.Table.JoinColumn };
                    }

                    filters.Add(notEqual);
                    continue;
                }

                return Fail(Outcome.UnknownColumn, entry, leftName);
            }

            if (rightRaw.Length > maxValueLength
                || !double.TryParse(rightRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                || !double.IsFinite(parsed))
            {
                return Fail(Outcome.NotANumber, entry, leftName);
            }

            filters.Add(new QueryFilter
            {
                Column = measureColumn,
                Value = parsed.ToString(CultureInfo.InvariantCulture),
                Comparison = comparison,
                IsMeasure = true,
            });
        }

        return new Result { Outcome = Outcome.Ok, Filters = filters, Offender = string.Empty, Column = string.Empty };
    }

    private static bool TryParseColumnRhs(
        string entry,
        string name,
        string column,
        string value,
        int maxValueLength,
        out QueryFilter filter,
        out Result failure)
    {
        filter = default;
        failure = default;

        if (string.Equals(value, "is_empty", StringComparison.Ordinal))
        {
            filter = QueryFilter.IsEmpty(column);
            return true;
        }

        if (string.Equals(value, "is_not_empty", StringComparison.Ordinal))
        {
            filter = QueryFilter.IsNotEmpty(column);
            return true;
        }

        if (value.StartsWith("starts_with(", StringComparison.Ordinal))
        {
            if (!value.EndsWith(')') || value.Length <= 13)
            {
                failure = Fail(Outcome.Malformed, entry, name);
                return false;
            }

            string prefix = value[12..^1];
            if (prefix.Length > maxValueLength)
            {
                failure = Fail(Outcome.ValueTooLong, entry, name);
                return false;
            }

            filter = QueryFilter.StartsWith(column, prefix);
            return true;
        }

        bool isIn = value.StartsWith("in(", StringComparison.Ordinal);
        bool isNotIn = !isIn && value.StartsWith("not_in(", StringComparison.Ordinal);
        if (isIn || isNotIn)
        {
            int start = isIn ? 3 : 7;
            if (!value.EndsWith(')') || value.Length <= start + 1)
            {
                failure = Fail(Outcome.Malformed, entry, name);
                return false;
            }

            string inner = value[start..^1];
            string[] parts = inner.Split(',');
            if (parts.Length > MaxSetItems)
            {
                failure = Fail(Outcome.Malformed, entry, name);
                return false;
            }

            string[] items = new string[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                string item = parts[i].Trim();
                if (item.Length == 0)
                {
                    failure = Fail(Outcome.Malformed, entry, name);
                    return false;
                }

                if (item.Length > maxValueLength)
                {
                    failure = Fail(Outcome.ValueTooLong, entry, name);
                    return false;
                }

                items[i] = item;
            }

            IReadOnlyList<string> readOnlyItems = Array.AsReadOnly(items);
            filter = isIn ? QueryFilter.In(column, readOnlyItems) : QueryFilter.NotIn(column, readOnlyItems);
            return true;
        }

        if (value.Length > maxValueLength)
        {
            failure = Fail(Outcome.ValueTooLong, entry, name);
            return false;
        }

        filter = QueryFilter.Equals(column, value);
        return true;
    }

    private static Result Fail(Outcome outcome, string offender, string column) =>
        new() { Outcome = outcome, Offender = offender, Column = column, Filters = [] };

    private static string? ResolveMeasure(string name, MeasureRegistry measures, QueryColumns columns)
    {
        Measure? measure = measures.Find(name);
        if (measure is not null)
        {
            return measure.Name;
        }
        return columns.TryResolveNumeric(name, out string column) ? column : null;
    }

    private static int IndexOfComparison(ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is '<' or '>' or '=' or '!')
            {
                return i;
            }
        }

        return -1;
    }

    private static (string Token, FilterComparison Comparison)? ComparisonAt(string entry, int index)
    {
        foreach ((string token, FilterComparison comparison) in Comparisons)
        {
            if (entry.AsSpan(index).StartsWith(token, StringComparison.Ordinal))
            {
                return (token, comparison);
            }
        }

        return null;
    }
}
