namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.AnalyticsOutput;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;
using Nealytics.Engine.Infrastructure.Storage;
using Octonica.ClickHouseClient;

internal sealed class ClickHouseOutboundDataReader(
    ClickHouseConnectionFactory connections,
    ProjectCatalog catalog,
    IOptions<TelemetryEngineOptions> options) : IOutboundDataReader
{
    private static readonly ParquetColumnSpec[] RawColumns =
    [
        new("event_id", ParquetColumnKind.String, false),
        new("timestamp", ParquetColumnKind.TimestampMillisUtc, false),
        new("tenant_id", ParquetColumnKind.String, false),
        new("session_id", ParquetColumnKind.String, false),
        new("user_id", ParquetColumnKind.String, true),
        new("event_type", ParquetColumnKind.String, false),
        new("object_id", ParquetColumnKind.String, true),
        new("page_path", ParquetColumnKind.String, false),
        new("country", ParquetColumnKind.String, false),
        new("metadata_json", ParquetColumnKind.String, false),
    ];

    public async Task<TabularTable> ReadAsync(
        string projectId,
        OutboundExportCreateRequest request,
        int maxRows,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.SavedReport))
        {
            return await ReadSavedReportAsync(projectId, request, maxRows, cancellationToken);
        }
        return await ReadRawSliceAsync(projectId, request, maxRows, cancellationToken);
    }

    private async Task<TabularTable> ReadSavedReportAsync(
        string projectId,
        OutboundExportCreateRequest request,
        int maxRows,
        CancellationToken cancellationToken)
    {
        ProjectContext context = catalog.Resolve(projectId)
            ?? throw new OutboundExportException(404, "project_not_found");
        ReadIdentity identity = new()
        {
            Outcome = ReadIdentityOutcome.Ok,
            ProjectId = projectId,
            TenantId = request.TenantId,
        };
        SavedReportRequestResult parsed = SavedReportRequestFactory.Create(
            identity,
            request.SavedReport!,
            request.From.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            request.To.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            null,
            [],
            context.SavedReports,
            context.NamedMetrics,
            context.EventSegments,
            context.Columns,
            context.Measures,
            options.Value.DefaultSessionQueryRangeHours,
            DateTime.UtcNow,
            null,
            null,
            null,
            null,
            context.ActorCohorts,
            null,
            options.Value.AliasEventType);
        if (parsed.Request is null)
        {
            throw new OutboundExportException(parsed.StatusCode, parsed.StatusCode == 404 ? "saved_report_not_found" : "invalid_export_request");
        }
        AnalyticsPlanner planner = new(context.Rollups, context.Dimensions, options);
        GetSavedReportQuery query = new(connections, planner);
        SavedReportResponse response = await query.ExecuteAsync(parsed.Request, cancellationToken);
        TabularTable table = AnalyticsTabularProjections.FromSavedReport(response);
        if (table.Rows.Count > maxRows)
        {
            throw new OutboundExportException(413, "export_row_limit_exceeded");
        }
        return table;
    }

    private async Task<TabularTable> ReadRawSliceAsync(
        string projectId,
        OutboundExportCreateRequest request,
        int maxRows,
        CancellationToken cancellationToken)
    {
        string sql =
            "SELECT toString(event_id), timestamp, tenant_id, session_id, user_id, event_type, object_id, page_path, country, metadata_json "
            + "FROM nealytics_core.global_events FINAL "
            + "WHERE project_id = {p:String} AND tenant_id = {t:String} "
            + "AND timestamp >= {from:DateTime64(3, 'UTC')} AND timestamp < {to:DateTime64(3, 'UTC')} "
            + (string.IsNullOrWhiteSpace(request.EventType) ? string.Empty : "AND event_type = {ev:String} ")
            + "ORDER BY timestamp ASC, event_id ASC LIMIT {lim:Int32}";

        await using PooledClickHouseConnection lease = await connections.AcquireAsync(ClickHouseWorkload.Read, cancellationToken);
        await using ClickHouseCommand command = lease.Connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add(new ClickHouseParameter { ParameterName = "p", Value = projectId });
        command.Parameters.Add(new ClickHouseParameter { ParameterName = "t", Value = request.TenantId });
        command.Parameters.Add(new ClickHouseParameter { ParameterName = "from", Value = request.From.ToUniversalTime() });
        command.Parameters.Add(new ClickHouseParameter { ParameterName = "to", Value = request.To.ToUniversalTime() });
        if (!string.IsNullOrWhiteSpace(request.EventType))
        {
            command.Parameters.Add(new ClickHouseParameter { ParameterName = "ev", Value = request.EventType.Trim() });
        }
        command.Parameters.Add(new ClickHouseParameter { ParameterName = "lim", Value = maxRows + 1 });

        List<IReadOnlyList<ParquetCell>> rows = [];
        await using ClickHouseDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count == maxRows)
            {
                throw new OutboundExportException(413, "export_row_limit_exceeded");
            }
            DateTime ts = reader.GetDateTime(1);
            DateTime utcTs = ts.Kind == DateTimeKind.Utc ? ts : DateTime.SpecifyKind(ts, DateTimeKind.Utc);
            ParquetCell[] cells =
            [
                ParquetCell.FromString(reader.GetString(0)),
                ParquetCell.FromTimestampUtc(utcTs),
                ParquetCell.FromString(reader.GetString(2)),
                ParquetCell.FromString(reader.GetString(3)),
                reader.IsDBNull(4) ? ParquetCell.Null : ParquetCell.FromString(reader.GetString(4)),
                ParquetCell.FromString(reader.GetString(5)),
                reader.IsDBNull(6) ? ParquetCell.Null : ParquetCell.FromString(reader.GetString(6)),
                ParquetCell.FromString(reader.GetString(7)),
                ParquetCell.FromString(reader.GetString(8)),
                ParquetCell.FromString(reader.GetString(9)),
            ];
            rows.Add(cells);
        }
        return new TabularTable(RawColumns, rows);
    }
}
