namespace Nealytics.Engine.Infrastructure.Configuration;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Nealytics.Engine.Infrastructure.Query;

public sealed class ActorCohortClauseOptions
{
    public string EventType { get; set; } = string.Empty;
    public int WindowDays { get; set; } = 7;
    public string Aggregation { get; set; } = "count";
    public string Measure { get; set; } = string.Empty;
    public string Operator { get; set; } = ">=";
    public double Threshold { get; set; } = 1;
    public List<string> Filters { get; set; } = [];
}

public sealed class ActorCohortOptions
{
    public string Name { get; set; } = string.Empty;
    public string ActorKey { get; set; } = "user_id";
    public bool StitchIdentity { get; set; } = true;
    public List<ActorCohortClauseOptions> Include { get; set; } = [];
    public List<ActorCohortClauseOptions> Exclude { get; set; } = [];
}

public sealed record ActorCohortClause(
    string EventType,
    int WindowDays,
    string Aggregation,
    string? Measure,
    string Operator,
    double Threshold,
    IReadOnlyList<QueryFilter> Filters);

public sealed record ActorCohort(
    string Name,
    string ActorKey,
    bool StitchIdentity,
    IReadOnlyList<ActorCohortClause> Include,
    IReadOnlyList<ActorCohortClause> Exclude);

public sealed class ActorCohortRegistry
{
    public const int MaxClausesPerCohort = 8;
    public const int MaxFiltersPerClause = 16;
    public const int MaxWindowDays = 90;

    private static readonly Regex NamePattern =
        new("^[a-z][a-z0-9_]{0,40}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly FrozenSet<string> SupportedOperators =
        FrozenSet.ToFrozenSet([">=", ">", "<=", "<", "=", "!="], StringComparer.Ordinal);

    private static readonly FrozenSet<string> SupportedAggregations =
        FrozenSet.ToFrozenSet(["count", "distinct_days", "sum", "avg", "min", "max"], StringComparer.OrdinalIgnoreCase);

    private readonly FrozenDictionary<string, ActorCohort> _byName;

    public ActorCohortRegistry(
        TelemetryEngineOptions options,
        QueryColumns columns,
        MeasureRegistry measures)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(measures);

        if (options.MaxActorCohorts is < 1 or > 128)
        {
            throw new InvalidOperationException("TelemetryEngine:MaxActorCohorts must be between 1 and 128.");
        }

        List<ActorCohortOptions> configured = options.ActorCohorts ?? [];
        if (configured.Count > options.MaxActorCohorts)
        {
            throw new InvalidOperationException("TelemetryEngine:ActorCohorts exceeds MaxActorCohorts.");
        }

        List<ActorCohort> compiled = new(configured.Count);
        HashSet<string> seen = new(StringComparer.Ordinal);

        for (int index = 0; index < configured.Count; index++)
        {
            ActorCohortOptions declaration = configured[index]
                ?? throw Invalid(index, "declaration is null");

            string name = declaration.Name?.Trim() ?? string.Empty;
            if (!NamePattern.IsMatch(name))
            {
                throw Invalid(index, "name must match [a-z][a-z0-9_]{0,40}");
            }

            if (!seen.Add(name))
            {
                throw Invalid(index, "name is duplicated");
            }

            string actorKey = NormalizeActorKey(declaration.ActorKey, index);
            List<ActorCohortClauseOptions> includeOptions = declaration.Include ?? [];
            List<ActorCohortClauseOptions> excludeOptions = declaration.Exclude ?? [];
            int totalClauses = includeOptions.Count + excludeOptions.Count;
            if (totalClauses < 1 || totalClauses > MaxClausesPerCohort)
            {
                throw Invalid(index, $"provide between 1 and {MaxClausesPerCohort} combined include and exclude clauses");
            }

            ActorCohortClause[] includes = CompileClauses(includeOptions, "include", index, columns, measures);
            ActorCohortClause[] excludes = CompileClauses(excludeOptions, "exclude", index, columns, measures);

            compiled.Add(new ActorCohort(
                name,
                actorKey,
                declaration.StitchIdentity,
                Array.AsReadOnly(includes),
                Array.AsReadOnly(excludes)));
        }

        Declared = Array.AsReadOnly(compiled.ToArray());
        _byName = compiled.ToFrozenDictionary(cohort => cohort.Name, StringComparer.Ordinal);
    }

    public IReadOnlyList<ActorCohort> Declared { get; }

    public bool Enabled => Declared.Count > 0;

    public ActorCohort? Find(string? name) =>
        !string.IsNullOrEmpty(name) && _byName.TryGetValue(name, out ActorCohort? cohort) ? cohort : null;

    private static string NormalizeActorKey(string? raw, int index)
    {
        string trimmed = string.IsNullOrWhiteSpace(raw) ? "user_id" : raw.Trim();
        return trimmed switch
        {
            "user_id" or "session_id" or "object_id" => trimmed,
            _ => throw Invalid(index, "actorKey must be one of: user_id, session_id, object_id"),
        };
    }

    private static ActorCohortClause[] CompileClauses(
        List<ActorCohortClauseOptions> clauses,
        string section,
        int cohortIndex,
        QueryColumns columns,
        MeasureRegistry measures)
    {
        ActorCohortClause[] result = new ActorCohortClause[clauses.Count];
        for (int clauseIndex = 0; clauseIndex < clauses.Count; clauseIndex++)
        {
            ActorCohortClauseOptions clause = clauses[clauseIndex]
                ?? throw InvalidClause(cohortIndex, section, clauseIndex, "clause is null");

            string eventType = clause.EventType?.Trim() ?? string.Empty;
            if (eventType.Length is < 1 or > 128 || HasControlCharacter(eventType))
            {
                throw InvalidClause(cohortIndex, section, clauseIndex, "eventType must be 1 to 128 printable characters");
            }

            if (clause.WindowDays is < 1 or > MaxWindowDays)
            {
                throw InvalidClause(cohortIndex, section, clauseIndex, $"windowDays must be between 1 and {MaxWindowDays}");
            }

            string aggregation = clause.Aggregation?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!SupportedAggregations.Contains(aggregation))
            {
                throw InvalidClause(cohortIndex, section, clauseIndex,
                    "aggregation must be one of: count, distinct_days, sum, avg, min, max");
            }

            string op = clause.Operator?.Trim() ?? string.Empty;
            if (!SupportedOperators.Contains(op))
            {
                throw InvalidClause(cohortIndex, section, clauseIndex, "operator must be one of: >=, >, <=, <, =, !=");
            }

            if (!double.IsFinite(clause.Threshold))
            {
                throw InvalidClause(cohortIndex, section, clauseIndex, "threshold must be a finite number");
            }

            List<string> rawFilters = clause.Filters ?? [];
            if (rawFilters.Count > MaxFiltersPerClause)
            {
                throw InvalidClause(cohortIndex, section, clauseIndex, $"provide at most {MaxFiltersPerClause} filters");
            }

            FilterParser.Result parsedFilters = FilterParser.Parse(rawFilters, columns, measures, 256);
            if (parsedFilters.Outcome != FilterParser.Outcome.Ok)
            {
                throw InvalidClause(cohortIndex, section, clauseIndex,
                    FilterRejection.Message(parsedFilters, columns, measures, 256));
            }

            if (parsedFilters.Filters.Any(filter => TenantAttributeRegistry.IsGroupColumn(filter.Column)))
            {
                throw InvalidClause(cohortIndex, section, clauseIndex, "tenant attributes are not event fields");
            }

            string? measureName = string.IsNullOrWhiteSpace(clause.Measure) ? null : clause.Measure.Trim();
            if (aggregation is "count" or "distinct_days")
            {
                if (measureName is not null)
                {
                    throw InvalidClause(cohortIndex, section, clauseIndex,
                        $"measure must be empty when aggregation is '{aggregation}'");
                }

                if (clause.Threshold < 0)
                {
                    throw InvalidClause(cohortIndex, section, clauseIndex,
                        $"threshold must not be negative when aggregation is '{aggregation}'");
                }
            }
            else
            {
                if (measureName is null)
                {
                    throw InvalidClause(cohortIndex, section, clauseIndex,
                        $"measure is required when aggregation is '{aggregation}'");
                }

                Measure? measure = measures.Find(measureName);
                if (measure is null)
                {
                    throw InvalidClause(cohortIndex, section, clauseIndex, "measure is not declared");
                }

                if (!measure.Aggregations.Contains(aggregation))
                {
                    throw InvalidClause(cohortIndex, section, clauseIndex,
                        $"measure '{measure.Name}' does not support aggregation '{aggregation}'");
                }

                if (UnitSafety.Violation(measure, aggregation, null, parsedFilters.Filters) is string unitViolation)
                {
                    throw InvalidClause(cohortIndex, section, clauseIndex, unitViolation);
                }

                measureName = measure.Name;
            }

            result[clauseIndex] = new ActorCohortClause(
                eventType,
                clause.WindowDays,
                aggregation,
                measureName,
                op,
                clause.Threshold,
                Array.AsReadOnly(parsedFilters.Filters.ToArray()));
        }

        return result;
    }

    private static bool HasControlCharacter(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index]))
            {
                return true;
            }
        }

        return false;
    }

    private static InvalidOperationException Invalid(int index, string reason) =>
        new InvalidOperationException($"TelemetryEngine:ActorCohorts[{index}]: {reason}.");

    private static InvalidOperationException InvalidClause(int index, string section, int clauseIndex, string reason) =>
        new InvalidOperationException($"TelemetryEngine:ActorCohorts[{index}].{section}[{clauseIndex}]: {reason}.");
}
