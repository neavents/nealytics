namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Numerics;

public enum ComparisonKind
{
    None,
    PreviousPeriod,
    PreviousWeek,
    PreviousYear,
}

public static class ComparisonWindow
{
    public static bool TryParse(string? raw, out ComparisonKind kind, out string? error)
    {
        if (string.IsNullOrEmpty(raw))
        {
            kind = ComparisonKind.None;
            error = null;
            return true;
        }

        switch (raw)
        {
            case "previous_period":
                kind = ComparisonKind.PreviousPeriod;
                error = null;
                return true;
            case "previous_week":
                kind = ComparisonKind.PreviousWeek;
                error = null;
                return true;
            case "previous_year":
                kind = ComparisonKind.PreviousYear;
                error = null;
                return true;
            default:
                kind = ComparisonKind.None;
                error = "'compare' must be one of: previous_period, previous_week, previous_year.";
                return false;
        }
    }

    public static string? Wire(ComparisonKind kind) => kind switch
    {
        ComparisonKind.PreviousPeriod => "previous_period",
        ComparisonKind.PreviousWeek => "previous_week",
        ComparisonKind.PreviousYear => "previous_year",
        _ => null,
    };

    public static bool TryResolvePreviousRange(
        ComparisonKind kind,
        DateTime fromUtc,
        DateTime toUtc,
        out DateTime previousFromUtc,
        out DateTime previousToUtc,
        out string? error)
    {
        if (kind == ComparisonKind.None)
        {
            previousFromUtc = default;
            previousToUtc = default;
            error = null;
            return true;
        }

        try
        {
            switch (kind)
            {
                case ComparisonKind.PreviousPeriod:
                    TimeSpan duration = toUtc - fromUtc;
                    previousToUtc = fromUtc;
                    previousFromUtc = fromUtc - duration;
                    break;
                case ComparisonKind.PreviousWeek:
                    previousFromUtc = fromUtc.AddDays(-7);
                    previousToUtc = toUtc.AddDays(-7);
                    break;
                case ComparisonKind.PreviousYear:
                    previousFromUtc = fromUtc.AddYears(-1);
                    previousToUtc = toUtc.AddYears(-1);
                    break;
                default:
                    previousFromUtc = default;
                    previousToUtc = default;
                    error = "'compare' is invalid.";
                    return false;
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            previousFromUtc = default;
            previousToUtc = default;
            error = "Comparison window falls outside the supported UTC calendar range.";
            return false;
        }

        if (previousFromUtc.Year is < 1900 or > 2299 || previousToUtc.Year is < 1900 or > 2299)
        {
            error = "Comparison window falls outside years 1900 through 2299.";
            return false;
        }

        error = null;
        return true;
    }

    public static (string? Delta, string? DeltaPercent) ComputeDelta(string? currentRaw, string? previousRaw)
    {
        FormulaNumber? current = FormulaNumber.Parse(currentRaw);
        FormulaNumber? previous = FormulaNumber.Parse(previousRaw);
        if (current is null || previous is null)
        {
            return (null, null);
        }

        FormulaNumber? delta = FormulaNumber.Apply("subtract", current.Value, previous.Value);
        if (delta is null)
        {
            return (null, null);
        }

        string deltaText = delta.Value.Format();
        if (previous.Value.Numerator.IsZero)
        {
            return (deltaText, null);
        }

        FormulaNumber absPrevious = new FormulaNumber(BigInteger.Abs(previous.Value.Numerator), previous.Value.Denominator);
        FormulaNumber? ratio = FormulaNumber.Apply("divide", delta.Value, absPrevious);
        if (ratio is null)
        {
            return (deltaText, null);
        }

        FormulaNumber? percent = FormulaNumber.Apply("multiply", ratio.Value, new FormulaNumber(100, BigInteger.One));
        return (deltaText, percent?.Format());
    }

    public static string? ComputeCountDeltaPercent(long current, long previous)
    {
        if (previous == 0)
        {
            return null;
        }

        FormulaNumber delta = new FormulaNumber(new BigInteger(current) - new BigInteger(previous), BigInteger.One);
        FormulaNumber absPrevious = new FormulaNumber(BigInteger.Abs(new BigInteger(previous)), BigInteger.One);
        FormulaNumber? ratio = FormulaNumber.Apply("divide", delta, absPrevious);
        if (ratio is null)
        {
            return null;
        }

        FormulaNumber? percent = FormulaNumber.Apply("multiply", ratio.Value, new FormulaNumber(100, BigInteger.One));
        return percent?.Format();
    }
}
