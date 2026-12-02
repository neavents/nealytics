namespace Nealytics.Engine.Features.UpsertReferenceTable;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Storage;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Types;

public sealed class ClickHouseReferenceAttributeWriter : IReferenceAttributeWriter
{
    internal static readonly string InsertCommand =
        "INSERT INTO " + ReferenceTableRegistry.QualifiedTable
        + " (project_id, tenant_id, table_name, attribute, key_value, value, updated_at) VALUES";

    private readonly ClickHouseConnectionFactory _connectionFactory;

    public ClickHouseReferenceAttributeWriter(ClickHouseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task WriteAsync(
        string projectId,
        IReadOnlyList<ReferenceAttributeRow> rows,
        DateTime updatedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);

        int count = rows.Count;
        string[] projects = new string[count];
        string[] tenants = new string[count];
        string[] tables = new string[count];
        string[] attributes = new string[count];
        string[] keys = new string[count];
        string[] values = new string[count];
        DateTimeOffset[] stamps = new DateTimeOffset[count];
        DateTimeOffset stamp = TelemetryInsertMath.ToClickHouseTimestamp(updatedAt);

        for (int index = 0; index < count; index++)
        {
            ReferenceAttributeRow row = rows[index];
            projects[index] = projectId;
            tenants[index] = row.TenantId;
            tables[index] = row.TableName;
            attributes[index] = row.Attribute;
            keys[index] = row.KeyValue;
            values[index] = row.Value;
            stamps[index] = stamp;
        }

        Dictionary<string, IClickHouseColumnSource> columns = new(7, StringComparer.Ordinal)
        {
            ["project_id"] = ClickHouseColumnSources.String("project_id", projects),
            ["tenant_id"] = ClickHouseColumnSources.String("tenant_id", tenants),
            ["table_name"] = ClickHouseColumnSources.String("table_name", tables),
            ["attribute"] = ClickHouseColumnSources.String("attribute", attributes),
            ["key_value"] = ClickHouseColumnSources.String("key_value", keys),
            ["value"] = ClickHouseColumnSources.String("value", values),
            ["updated_at"] = ClickHouseColumnSources.DateTimeOffset("updated_at", stamps),
        };

        await using PooledClickHouseConnection lease =
            await _connectionFactory.AcquireAsync(ClickHouseWorkload.Maintenance, cancellationToken);

        try
        {
            await using ClickHouseColumnWriter writer =
                await lease.Connection.CreateColumnWriterAsync(InsertCommand, cancellationToken);

            await writer.WriteColumnsAsync(columns, count, cancellationToken);
            await writer.EndWriteAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lease.Discard();
            throw;
        }
    }
}
