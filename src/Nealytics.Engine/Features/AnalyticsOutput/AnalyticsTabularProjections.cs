namespace Nealytics.Engine.Features.AnalyticsOutput;

using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Nealytics.Engine.Features.GetActiveUsers;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetDistribution;
using Nealytics.Engine.Features.GetEventTimeSeries;
using Nealytics.Engine.Features.GetFunnel;
using Nealytics.Engine.Features.GetNamedMetric;
using Nealytics.Engine.Features.GetPivot;
using Nealytics.Engine.Features.GetRetention;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Features.GetTopEvents;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

public static class AnalyticsTabularProjections
{
    public static bool TryResolveFormat(
        HttpContext context,
        out AnalyticsOutputFormatKind format,
        out IResult? failure)
    {
        if (AnalyticsOutputNegotiation.TryResolve(context.Request, out format, out int statusCode, out string? error))
        {
            failure = null;
            return true;
        }
        failure = statusCode == StatusCodes.Status406NotAcceptable
            ? Results.StatusCode(StatusCodes.Status406NotAcceptable)
            : Results.BadRequest(error);
        return false;
    }

    public static IResult Respond<TResponse>(
        AnalyticsOutputFormatKind format,
        TResponse response,
        Func<TResponse, TabularTable> projector) =>
        format == AnalyticsOutputFormatKind.Json
            ? Results.Ok(response)
            : new TabularHttpResult(format, projector(response));

    public static TabularTable FromTimeSeries(EventTimeSeriesResponse response)
    {
        bool hasSeries = false;
        for (int i = 0; i < response.Points.Count; i++)
        {
            if (response.Points[i].Series is not null)
            {
                hasSeries = true;
                break;
            }
        }
        List<ParquetColumnSpec> cols =
        [
            new("timestamp", ParquetColumnKind.TimestampMillisUtc, false),
        ];
        if (hasSeries)
        {
            cols.Add(new("series", ParquetColumnKind.String, true));
        }
        cols.Add(new("count", ParquetColumnKind.Int64, false));

        bool hasCompare = response.Compare is not null;
        if (hasCompare)
        {
            cols.Add(new("previous_count", ParquetColumnKind.Int64, true));
            cols.Add(new("delta_count", ParquetColumnKind.Int64, true));
        }

        IReadOnlyList<EventTimeSeriesPoint>? prevPoints = response.PreviousPoints;
        List<IReadOnlyList<ParquetCell>> rows = new(response.Points.Count);
        for (int i = 0; i < response.Points.Count; i++)
        {
            EventTimeSeriesPoint pt = response.Points[i];
            List<ParquetCell> row = new(cols.Count)
            {
                ParquetCell.FromTimestampUtc(pt.Bucket),
            };
            if (hasSeries)
            {
                row.Add(ParquetCell.FromString(pt.Series));
            }
            row.Add(ParquetCell.FromInt64(pt.Count));
            if (hasCompare)
            {
                if (prevPoints is not null && i < prevPoints.Count)
                {
                    long prevVal = prevPoints[i].Count;
                    row.Add(ParquetCell.FromInt64(prevVal));
                    row.Add(ParquetCell.FromInt64(pt.Count - prevVal));
                }
                else
                {
                    row.Add(ParquetCell.Null);
                    row.Add(ParquetCell.Null);
                }
            }
            rows.Add(row);
        }
        return new TabularTable(cols, rows);
    }

    public static TabularTable FromBreakdown(BreakdownResponse response)
    {
        ParquetColumnSpec[] cols =
        [
            new("key", ParquetColumnKind.String, false),
            new("value", ParquetColumnKind.Double, false),
            new("share", ParquetColumnKind.Double, false),
        ];
        List<IReadOnlyList<ParquetCell>> rows = new(response.Rows.Count);
        for (int i = 0; i < response.Rows.Count; i++)
        {
            BreakdownRow item = response.Rows[i];
            rows.Add(
            [
                ParquetCell.FromString(item.Key),
                ParquetCell.FromDouble(item.Value),
                ParquetCell.FromDouble(item.Share),
            ]);
        }
        return new TabularTable(cols, rows);
    }

    public static TabularTable FromPivot(PivotResponse response)
    {
        List<ParquetColumnSpec> cols = new(1 + response.Metrics.Count)
        {
            new("key", ParquetColumnKind.String, false),
        };
        HashSet<string> used = new(StringComparer.Ordinal) { "key" };
        for (int m = 0; m < response.Metrics.Count; m++)
        {
            PivotMetricDescriptor desc = response.Metrics[m];
            string baseName = string.IsNullOrEmpty(desc.EventType)
                ? desc.Spec
                : $"{desc.Spec}_{desc.EventType}";
            string name = baseName;
            int suffix = 1;
            while (!used.Add(name))
            {
                name = $"{baseName}_{suffix++}";
            }
            cols.Add(new(name, ParquetColumnKind.Double, false));
        }
        List<IReadOnlyList<ParquetCell>> rows = new(response.Rows.Count);
        for (int r = 0; r < response.Rows.Count; r++)
        {
            PivotRow src = response.Rows[r];
            ParquetCell[] row = new ParquetCell[cols.Count];
            row[0] = ParquetCell.FromString(src.Key);
            for (int m = 0; m < response.Metrics.Count; m++)
            {
                double v = m < src.Values.Length ? src.Values[m] : 0.0;
                row[1 + m] = ParquetCell.FromDouble(v);
            }
            rows.Add(row);
        }
        return new TabularTable(cols, rows);
    }

    public static TabularTable FromSavedReport(SavedReportResponse response)
    {
        bool hasCompare = response.Compare is not null;
        if (response.Rows.Count == 0)
        {
            List<ParquetColumnSpec> cols = [];
            List<ParquetCell> row = [];
            for (int i = 0; i < response.Fields.Count; i++)
            {
                SavedReportValue f = response.Fields[i];
                cols.Add(new(f.Name, ParquetColumnKind.String, true));
                row.Add(ParquetCell.FromString(f.Value));
                if (hasCompare)
                {
                    cols.Add(new(f.Name + "_previous", ParquetColumnKind.String, true));
                    cols.Add(new(f.Name + "_delta", ParquetColumnKind.String, true));
                    cols.Add(new(f.Name + "_delta_percent", ParquetColumnKind.String, true));
                    row.Add(ParquetCell.FromString(f.PreviousValue));
                    row.Add(ParquetCell.FromString(f.Delta));
                    row.Add(ParquetCell.FromString(f.DeltaPercent));
                }
            }
            if (cols.Count == 0)
            {
                cols.Add(new("name", ParquetColumnKind.String, false));
                row.Add(ParquetCell.FromString(response.Name));
            }
            return new TabularTable(cols, [row]);
        }

        SavedReportRow first = response.Rows[0];
        bool hasBucket = first.Bucket.HasValue;
        List<ParquetColumnSpec> tableCols = [];
        if (hasBucket)
        {
            tableCols.Add(new("bucket", ParquetColumnKind.TimestampMillisUtc, true));
        }
        for (int g = 0; g < first.Groups.Count; g++)
        {
            tableCols.Add(new(first.Groups[g].Name, ParquetColumnKind.String, true));
        }
        for (int f = 0; f < first.Fields.Count; f++)
        {
            string fName = first.Fields[f].Name;
            tableCols.Add(new(fName, ParquetColumnKind.String, true));
            if (hasCompare)
            {
                tableCols.Add(new(fName + "_previous", ParquetColumnKind.String, true));
                tableCols.Add(new(fName + "_delta", ParquetColumnKind.String, true));
                tableCols.Add(new(fName + "_delta_percent", ParquetColumnKind.String, true));
            }
        }
        List<IReadOnlyList<ParquetCell>> rows = new(response.Rows.Count);
        for (int r = 0; r < response.Rows.Count; r++)
        {
            SavedReportRow src = response.Rows[r];
            List<ParquetCell> row = new(tableCols.Count);
            if (hasBucket)
            {
                row.Add(src.Bucket.HasValue ? ParquetCell.FromTimestampUtc(src.Bucket.Value) : ParquetCell.Null);
            }
            for (int g = 0; g < first.Groups.Count; g++)
            {
                row.Add(g < src.Groups.Count ? ParquetCell.FromString(src.Groups[g].Value) : ParquetCell.Null);
            }
            for (int f = 0; f < first.Fields.Count; f++)
            {
                SavedReportValue? val = f < src.Fields.Count ? src.Fields[f] : null;
                row.Add(ParquetCell.FromString(val?.Value));
                if (hasCompare)
                {
                    row.Add(ParquetCell.FromString(val?.PreviousValue));
                    row.Add(ParquetCell.FromString(val?.Delta));
                    row.Add(ParquetCell.FromString(val?.DeltaPercent));
                }
            }
            rows.Add(row);
        }
        return new TabularTable(tableCols, rows);
    }

    public static TabularTable FromNamedMetric(NamedMetricResponse response)
    {
        List<ParquetColumnSpec> cols =
        [
            new("name", ParquetColumnKind.String, false),
            new("version", ParquetColumnKind.Int64, false),
            new("from", ParquetColumnKind.TimestampMillisUtc, false),
            new("to", ParquetColumnKind.TimestampMillisUtc, false),
            new("value", ParquetColumnKind.String, true),
            new("unit", ParquetColumnKind.String, true),
            new("source", ParquetColumnKind.String, false),
            new("accuracy", ParquetColumnKind.String, false),
        ];
        List<ParquetCell> row =
        [
            ParquetCell.FromString(response.Name),
            ParquetCell.FromInt64(response.Version),
            ParquetCell.FromTimestampUtc(response.From),
            ParquetCell.FromTimestampUtc(response.To),
            ParquetCell.FromString(response.Value),
            ParquetCell.FromString(response.Unit),
            ParquetCell.FromString(response.Source),
            ParquetCell.FromString(response.Accuracy),
        ];
        if (response.Compare is not null)
        {
            cols.Add(new("previous_value", ParquetColumnKind.String, true));
            cols.Add(new("delta", ParquetColumnKind.String, true));
            cols.Add(new("delta_percent", ParquetColumnKind.String, true));
            row.Add(ParquetCell.FromString(response.PreviousValue));
            row.Add(ParquetCell.FromString(response.Delta));
            row.Add(ParquetCell.FromString(response.DeltaPercent));
        }
        return new TabularTable(cols, [row]);
    }

    public static TabularTable FromTopEvents(TopEventsResponse response)
    {
        ParquetColumnSpec[] cols =
        [
            new("value", ParquetColumnKind.String, false),
            new("count", ParquetColumnKind.Int64, false),
        ];
        List<IReadOnlyList<ParquetCell>> rows = new(response.Items.Count);
        for (int i = 0; i < response.Items.Count; i++)
        {
            TopEventItem item = response.Items[i];
            rows.Add([ParquetCell.FromString(item.Key), ParquetCell.FromInt64(item.Count)]);
        }
        return new TabularTable(cols, rows);
    }

    public static TabularTable FromActiveUsers(ActiveUsersResponse response)
    {
        ParquetColumnSpec[] cols =
        [
            new("timestamp", ParquetColumnKind.TimestampMillisUtc, false),
            new("count", ParquetColumnKind.Int64, false),
        ];
        List<IReadOnlyList<ParquetCell>> rows = new(response.Points.Count);
        for (int i = 0; i < response.Points.Count; i++)
        {
            ActiveUsersPoint pt = response.Points[i];
            rows.Add([ParquetCell.FromTimestampUtc(pt.Bucket), ParquetCell.FromInt64(pt.ActiveCount)]);
        }
        return new TabularTable(cols, rows);
    }

    public static TabularTable FromFunnel(FunnelResponse response)
    {
        bool hasSegments = response.Segments.Count > 0;
        List<ParquetColumnSpec> cols = [];
        if (hasSegments)
        {
            cols.Add(new("segment", ParquetColumnKind.String, false));
        }
        cols.Add(new("step", ParquetColumnKind.Int64, false));
        cols.Add(new("event_type", ParquetColumnKind.String, false));
        cols.Add(new("count", ParquetColumnKind.Int64, false));
        cols.Add(new("conversion", ParquetColumnKind.Double, false));
        cols.Add(new("step_conversion", ParquetColumnKind.Double, false));

        List<IReadOnlyList<ParquetCell>> rows = [];
        if (hasSegments)
        {
            for (int s = 0; s < response.Segments.Count; s++)
            {
                FunnelSegment seg = response.Segments[s];
                for (int i = 0; i < seg.Steps.Count; i++)
                {
                    FunnelStepResult step = seg.Steps[i];
                    rows.Add(
                    [
                        ParquetCell.FromString(seg.Key),
                        ParquetCell.FromInt64(step.Step),
                        ParquetCell.FromString(step.Label),
                        ParquetCell.FromInt64(step.Count),
                        ParquetCell.FromDouble(step.Conversion),
                        ParquetCell.FromDouble(step.StepConversion),
                    ]);
                }
            }
        }
        else
        {
            for (int i = 0; i < response.Steps.Count; i++)
            {
                FunnelStepResult step = response.Steps[i];
                rows.Add(
                [
                    ParquetCell.FromInt64(step.Step),
                    ParquetCell.FromString(step.Label),
                    ParquetCell.FromInt64(step.Count),
                    ParquetCell.FromDouble(step.Conversion),
                    ParquetCell.FromDouble(step.StepConversion),
                ]);
            }
        }
        return new TabularTable(cols, rows);
    }

    public static TabularTable FromRetention(RetentionResponse response)
    {
        ParquetColumnSpec[] cols =
        [
            new("cohort_start", ParquetColumnKind.TimestampMillisUtc, false),
            new("cohort_size", ParquetColumnKind.Int64, false),
            new("period_offset", ParquetColumnKind.Int64, false),
            new("retained", ParquetColumnKind.Int64, false),
            new("rate", ParquetColumnKind.Double, false),
        ];
        List<IReadOnlyList<ParquetCell>> rows = [];
        for (int c = 0; c < response.Cohorts.Count; c++)
        {
            RetentionCohort cohort = response.Cohorts[c];
            int offsets = Math.Max(cohort.Returning.Length, cohort.Rates.Length);
            for (int p = 0; p < offsets; p++)
            {
                long returning = p < cohort.Returning.Length ? cohort.Returning[p] : 0;
                double rate = p < cohort.Rates.Length ? cohort.Rates[p] : 0.0;
                rows.Add(
                [
                    ParquetCell.FromTimestampUtc(cohort.Cohort),
                    ParquetCell.FromInt64(cohort.Size),
                    ParquetCell.FromInt64(p),
                    ParquetCell.FromInt64(returning),
                    ParquetCell.FromDouble(rate),
                ]);
            }
        }
        return new TabularTable(cols, rows);
    }

    public static TabularTable FromDistribution(DistributionResponse response)
    {
        ParquetColumnSpec[] cols =
        [
            new("quantile", ParquetColumnKind.Double, false),
            new("value", ParquetColumnKind.Double, false),
            new("count", ParquetColumnKind.Int64, false),
            new("min", ParquetColumnKind.Double, false),
            new("max", ParquetColumnKind.Double, false),
            new("avg", ParquetColumnKind.Double, false),
        ];
        List<IReadOnlyList<ParquetCell>> rows = new(response.Quantiles.Count);
        for (int i = 0; i < response.Quantiles.Count; i++)
        {
            DistributionQuantile q = response.Quantiles[i];
            rows.Add(
            [
                ParquetCell.FromDouble(q.Q),
                ParquetCell.FromDouble(q.Value),
                ParquetCell.FromInt64(response.Count),
                ParquetCell.FromDouble(response.Min),
                ParquetCell.FromDouble(response.Max),
                ParquetCell.FromDouble(response.Avg),
            ]);
        }
        return new TabularTable(cols, rows);
    }
}
