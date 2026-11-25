namespace Nealytics.Engine.Features.GetSavedReport;

using System;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Storage;

public sealed class GetSavedReportQuery
{
    private readonly MetricAggregateReader _reader;
    private readonly AnalyticsPlanner _planner;

    public GetSavedReportQuery(ClickHouseConnectionFactory connections, AnalyticsPlanner planner)
    {
        _reader = new MetricAggregateReader(connections);
        _planner = planner;
    }

    internal static (string Sql, IReadOnlyList<KeyValuePair<string, object?>> Parameters) BuildQuery(SavedReportRequest request)
    {
        List<KeyValuePair<string, object?>> parameters = ScopeClause.Parameters(request.Scope);
        StringBuilder sql = new StringBuilder(512);
        bool firstWith = true;
        for (int index = 0; index < request.Definition.GroupReferenceJoinColumns.Count; index++)
        {
            if (request.Definition.GroupReferenceJoinColumns[index] is null)
            {
                continue;
            }
            ReferenceLookupSql.AddGroupParameter(parameters, request.Definition.GroupBy[index], index);
            sql.Append(firstWith ? "WITH " : ", ");
            sql.Append(ReferenceLookupSql.Prelude(request.Definition.GroupBy[index], request.Scope.TenantId, request.Scope.TenantSet, index));
            firstWith = false;
        }
        if (!firstWith)
        {
            sql.Append(' ');
        }
        sql.Append("SELECT ");
        MetricProjection projection = new MetricProjection(request.Definition.Fields.Select(field => field.Definition));
        ReportShapeSql.AppendKeys(sql, request.Definition);
        MetricProjectionSql.Append(sql, projection.Components, parameters, conditional: true);
        sql.Append(" FROM nealytics_core.global_events");
        ScopeClause.AppendRaw(sql, request.Scope, exclusiveEnd: true);
        ReportShapeSql.AppendGrouping(sql, request.Definition);
        return (sql.ToString(), parameters);
    }

    public async Task<SavedReportResponse> ExecuteAsync(SavedReportRequest request, CancellationToken cancellationToken)
    {
        MetricProjection projection = new MetricProjection(request.Definition.Fields.Select(field => field.Definition));
        SavedReport definition = request.Definition;
        AnalyticsPlan plan = _planner.Select(projection.Components, request.Scope, definition, request.Execution);
        (string sql, IReadOnlyList<KeyValuePair<string, object?>> parameters) = plan.Rollup is null
            ? BuildQuery(request) : AnalyticsPlanSql.Build(plan, projection.Components, request.Scope, definition);
        IReadOnlyList<MetricAggregateRow> selected = await _reader.ReadRowsAsync(
            sql, parameters, projection.Components, definition.GroupBy.Count, definition.Interval is not null,
            definition.Limit, cancellationToken);

        IReadOnlyList<MetricAggregateRow>? previousRows = null;
        if (request.Compare != ComparisonKind.None
            && request.PreviousFrom is DateTime prevFrom
            && request.PreviousTo is DateTime prevTo)
        {
            QueryScope prevScope = request.Scope with { From = prevFrom, To = prevTo };
            AnalyticsPlan prevPlan = _planner.Select(projection.Components, prevScope, definition, request.Execution);
            (string prevSql, IReadOnlyList<KeyValuePair<string, object?>> prevParameters) = prevPlan.Rollup is null
                ? BuildQuery(request with { Scope = prevScope })
                : AnalyticsPlanSql.Build(prevPlan, projection.Components, prevScope, definition);
            previousRows = await _reader.ReadRowsAsync(
                prevSql, prevParameters, projection.Components, definition.GroupBy.Count, definition.Interval is not null,
                definition.Limit, cancellationToken);
        }

        Dictionary<string, MetricAggregateRow>? previousIndex = previousRows is not null && definition.IsGrouped
            ? BuildPreviousIndex(previousRows, request.PreviousFrom!.Value)
            : null;

        SavedReportRow[] rows = definition.IsGrouped ? new SavedReportRow[selected.Count] : Array.Empty<SavedReportRow>();
        for (int index = 0; index < rows.Length; index++)
        {
            MetricAggregateRow row = selected[index];
            SavedReportGroup[] groups = new SavedReportGroup[definition.GroupBy.Count];
            for (int group = 0; group < groups.Length; group++)
            {
                groups[group] = new SavedReportGroup { Name = definition.GroupBy[group], Value = row.Groups[group] };
            }

            IReadOnlyDictionary<string, string?>? prevRowValues = null;
            if (previousIndex is not null
                && previousIndex.TryGetValue(RowKey(row.Bucket, row.Groups, request.Scope.From), out MetricAggregateRow? matched))
            {
                prevRowValues = matched.Values;
            }

            rows[index] = new SavedReportRow
            {
                Bucket = row.Bucket,
                Groups = Array.AsReadOnly(groups),
                Fields = Values(definition, row.Values, prevRowValues)
            };
        }

        IReadOnlyDictionary<string, string?>? scalarPrevValues =
            !definition.IsGrouped && previousRows is { Count: > 0 } ? previousRows[0].Values : null;

        return new SavedReportResponse
        {
            Name = definition.Name,
            Version = definition.Version,
            From = request.Scope.From,
            To = request.Scope.To,
            Segment = definition.Segment,
            Shape = definition.Interval is not null ? "timeseries" : definition.IsGrouped ? "table" : "scalar",
            Fields = definition.IsGrouped ? Array.Empty<SavedReportValue>() : Values(definition, selected[0].Values, scalarPrevValues),
            Rows = Array.AsReadOnly(rows),
            Source = plan.Source,
            Accuracy = AnalyticsExecution.Accuracy(definition.Fields.Select(field => field.Definition)),
            Compare = ComparisonWindow.Wire(request.Compare),
            PreviousFrom = request.PreviousFrom,
            PreviousTo = request.PreviousTo
        };
    }

    private static Dictionary<string, MetricAggregateRow> BuildPreviousIndex(
        IReadOnlyList<MetricAggregateRow> rows, DateTime prevFrom)
    {
        Dictionary<string, MetricAggregateRow> map = new(rows.Count, StringComparer.Ordinal);
        foreach (MetricAggregateRow row in rows)
        {
            map.TryAdd(RowKey(row.Bucket, row.Groups, prevFrom), row);
        }
        return map;
    }

    private static string RowKey(DateTime? bucket, IReadOnlyList<string?> groups, DateTime windowFrom)
    {
        StringBuilder key = new();
        if (bucket is DateTime b)
        {
            long offsetTicks = b.Ticks - windowFrom.Ticks;
            key.Append(offsetTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        foreach (string? group in groups)
        {
            key.Append('\0');
            if (group is null)
            {
                key.Append('\x01');
            }
            else
            {
                key.Append(group);
            }
        }
        return key.ToString();
    }

    private static IReadOnlyList<SavedReportValue> Values(
        SavedReport definition,
        IReadOnlyDictionary<string, string?> components,
        IReadOnlyDictionary<string, string?>? previousComponents)
    {
        SavedReportValue[] values = new SavedReportValue[definition.Fields.Count];
        for (int index = 0; index < values.Length; index++)
        {
            SavedReportField field = definition.Fields[index];
            string? currentValue = MetricProjection.Evaluate(field.Definition, components);
            string? previousValue = previousComponents is null
                ? null
                : MetricProjection.Evaluate(field.Definition, previousComponents);
            (string? delta, string? deltaPercent) = previousComponents is null
                ? (null, null)
                : ComparisonWindow.ComputeDelta(currentValue, previousValue);
            values[index] = new SavedReportValue
            {
                Name = field.Name,
                Metric = field.Metric,
                Value = currentValue,
                Unit = field.Definition.Unit,
                PreviousValue = previousValue,
                Delta = delta,
                DeltaPercent = deltaPercent
            };
        }
        return Array.AsReadOnly(values);
    }
}
