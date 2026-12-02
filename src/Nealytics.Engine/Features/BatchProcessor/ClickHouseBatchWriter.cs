namespace Nealytics.Engine.Features.BatchProcessor;

using System;
using System.Collections.Generic;
using System.Text;
using System.Globalization;
using Nealytics.Engine.Infrastructure.Storage.Delivery;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Diagnostics;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Types;

public sealed partial class ClickHouseBatchWriter : ITelemetryBatchWriter, IDeliveryBatchWriter
{
    private sealed record WriterSnapshot(
        TelemetryColumnLayout Layout,
        string InsertColumns,
        string InsertCommand,
        string SchemaFingerprint);

    private readonly ClickHouseConnectionFactory _connectionFactory;
    private readonly bool _asyncInsert;
    private readonly ILogger<ClickHouseBatchWriter> _logger;
    private WriterSnapshot _snapshot;

    public ClickHouseBatchWriter(
        ClickHouseConnectionFactory connectionFactory,
        DimensionRegistry registry,
        MeasureRegistry measures,
        IOptions<TelemetryEngineOptions> options,
        ILogger<ClickHouseBatchWriter> logger)
    {
        _connectionFactory = connectionFactory;
        _asyncInsert = options.Value.EnableAsyncInsert;
        _logger = logger;
        _snapshot = BuildSnapshot(registry, measures, _asyncInsert);
    }

    private static WriterSnapshot BuildSnapshot(
        DimensionRegistry registry, MeasureRegistry measures, bool asyncInsert)
    {
        TelemetryColumnLayout layout = new(registry, measures);
        string columns = BuildInsertColumns(layout);
        string insert = asyncInsert ? columns + " SETTINGS async_insert=1, wait_for_async_insert=1 VALUES" : columns + " VALUES";
        return new WriterSnapshot(layout, columns, insert, TelemetryDeliverySchema.Fingerprint(layout));
    }

    [LoggerMessage(EventId = 9101, Level = LogLevel.Warning,
        Message = "Dimension '{Dimension}' rejected {RejectedCount} value(s) in a batch of {BatchCount}: "
            + "they did not parse as the declared type {DeclaredType}. Those cells were written NULL.")]
    private static partial void LogDimensionValuesRejected(
        ILogger logger, string dimension, int rejectedCount, int batchCount, string declaredType);

    [LoggerMessage(EventId = 9102, Level = LogLevel.Warning,
        Message = "Measure '{Measure}' rejected {RejectedCount} value(s) in a batch of {BatchCount}: "
            + "they did not parse as the declared type {DeclaredType}, or fell outside its declared "
            + "bounds. Those cells were written NULL.")]
    private static partial void LogMeasureValuesRejected(
        ILogger logger, string measure, int rejectedCount, int batchCount, string declaredType);

    internal static string BuildInsertColumns(TelemetryColumnLayout layout)
    {
        StringBuilder builder = new(256);
        builder.Append("INSERT INTO nealytics_core.global_events (");

        for (int i = 0; i < layout.ColumnNames.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(layout.ColumnNames[i]);
        }

        builder.Append(')');
        return builder.ToString();
    }

    internal static string BuildInsertCommand(TelemetryColumnLayout layout, bool asyncInsert)
    {
        string columns = BuildInsertColumns(layout);

        if (asyncInsert)
        {
            return columns + " SETTINGS async_insert=1, wait_for_async_insert=1 VALUES";
        }

        return columns + " VALUES";
    }

    public string SchemaFingerprint => System.Threading.Volatile.Read(ref _snapshot).SchemaFingerprint;

    internal void ReplaceStorage(DimensionRegistry dimensions, MeasureRegistry measures)
    {
        System.Threading.Volatile.Write(ref _snapshot, BuildSnapshot(dimensions, measures, _asyncInsert));
    }

    public async Task<Guid> GetSourceIdAsync(CancellationToken cancellationToken)
    {
        await using PooledClickHouseConnection lease =
            await _connectionFactory.AcquireAsync(ClickHouseWorkload.Write, cancellationToken);
        await using ClickHouseCommand command = lease.Connection.CreateCommand(
            "SELECT uuid FROM system.tables WHERE database = 'nealytics_core' AND name = 'global_events' "
            + "AND ((engine IN ('ReplicatedReplacingMergeTree', 'SharedReplacingMergeTree')) "
            + "OR (engine = 'ReplacingMergeTree' AND toUInt64OrZero(extract(create_table_query, "
            + "'non_replicated_deduplication_window = ([0-9]+)')) >= 100000))");
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid identity && identity != Guid.Empty
            ? identity
            : throw new InvalidOperationException("Replay-safe delivery requires a ReplacingMergeTree, ReplicatedReplacingMergeTree, or SharedReplacingMergeTree source with valid deduplication settings.");
    }

    async Task IDeliveryBatchWriter.WriteDeliveryAsync(TelemetryDeliveryUnit unit, CancellationToken cancellationToken)
    {
        WriterSnapshot snapshot = System.Threading.Volatile.Read(ref _snapshot);
        string command = snapshot.InsertColumns
            + " SETTINGS async_insert=0, insert_deduplicate=1, deduplicate_blocks_in_dependent_materialized_views=1, "
            + "max_insert_block_size=1000000, min_insert_block_size_rows=0, min_insert_block_size_bytes=0, "
            + "insert_deduplication_token='" + unit.Id.ToString("N", CultureInfo.InvariantCulture) + "' VALUES";
        await WriteColumnsAsync(unit.Items, unit.Items.Length, snapshot.Layout, command, unit.IngestedAt, cancellationToken);
    }

    public Task WriteAsync(
        IReadOnlyList<GlobalTelemetryPayload> batch, int count, CancellationToken cancellationToken)
    {
        WriterSnapshot snapshot = System.Threading.Volatile.Read(ref _snapshot);
        return WriteColumnsAsync(batch, count, snapshot.Layout, snapshot.InsertCommand, null, cancellationToken);
    }

    private async Task WriteColumnsAsync(
        IReadOnlyList<GlobalTelemetryPayload> batch, int count, TelemetryColumnLayout layout, string command,
        DateTimeOffset? ingestedAt, CancellationToken cancellationToken)
    {
        using TelemetryColumnBuffers buffers = new(count, layout);

        buffers.Fill(batch, ingestedAt);
        ReportRejectedDimensionValues(buffers, count);
        ReportRejectedMeasureValues(buffers, count);
        Dictionary<string, IClickHouseColumnSource> columns = buffers.BuildColumnSources();

        await using PooledClickHouseConnection lease =
            await _connectionFactory.AcquireAsync(ClickHouseWorkload.Write, cancellationToken);

        try
        {
            await using ClickHouseColumnWriter writer =
                await lease.Connection.CreateColumnWriterAsync(command, cancellationToken);

            await writer.WriteColumnsAsync(columns, count, cancellationToken);
            await writer.EndWriteAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lease.Discard();
            throw;
        }
    }

    private void ReportRejectedDimensionValues(TelemetryColumnBuffers buffers, int count)
    {
        IReadOnlyList<DimensionColumnBuffer> dimensionBuffers = buffers.DimensionBuffers;

        for (int i = 0; i < dimensionBuffers.Count; i++)
        {
            DimensionColumnBuffer buffer = dimensionBuffers[i];
            if (buffer.RejectedValueCount == 0)
            {
                continue;
            }

            LogDimensionValuesRejected(
                _logger,
                buffer.Dimension.Name,
                buffer.RejectedValueCount,
                count,
                buffer.Dimension.ConfiguredType);

            TelemetryDiagnostics.DimensionValuesRejected.Add(
                buffer.RejectedValueCount,
                new KeyValuePair<string, object?>("dimension", buffer.Dimension.Name));
        }
    }

    private void ReportRejectedMeasureValues(TelemetryColumnBuffers buffers, int count)
    {
        IReadOnlyList<MeasureColumnBuffer> measureBuffers = buffers.MeasureBuffers;

        for (int i = 0; i < measureBuffers.Count; i++)
        {
            MeasureColumnBuffer buffer = measureBuffers[i];
            if (buffer.RejectedValueCount == 0)
            {
                continue;
            }

            LogMeasureValuesRejected(
                _logger,
                buffer.Measure.Name,
                buffer.RejectedValueCount,
                count,
                buffer.Measure.ConfiguredType);

            TelemetryDiagnostics.MeasureValuesRejected.Add(
                buffer.RejectedValueCount,
                new KeyValuePair<string, object?>("measure", buffer.Measure.Name));
        }
    }
}
