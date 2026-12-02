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

    private sealed record SourceIdentity(Guid Uuid);

    private readonly ClickHouseConnectionFactory _connectionFactory;
    private readonly bool _asyncInsert;
    private readonly ILogger<ClickHouseBatchWriter> _logger;
    private readonly Func<ClickHouseConnection, CancellationToken, Task<ClickHouseServerCapabilities>> _detectCapabilities;
    private WriterSnapshot _snapshot;
    private ClickHouseServerCapabilities? _capabilities;
    private SourceIdentity? _sourceIdentity;
    private bool _ledgerReady;

    public ClickHouseBatchWriter(
        ClickHouseConnectionFactory connectionFactory,
        DimensionRegistry registry,
        MeasureRegistry measures,
        IOptions<TelemetryEngineOptions> options,
        ILogger<ClickHouseBatchWriter> logger)
        : this(connectionFactory, registry, measures, options, logger, ClickHouseServerCapabilities.DetectAsync)
    {
    }

    internal ClickHouseBatchWriter(
        ClickHouseConnectionFactory connectionFactory,
        DimensionRegistry registry,
        MeasureRegistry measures,
        IOptions<TelemetryEngineOptions> options,
        ILogger<ClickHouseBatchWriter> logger,
        Func<ClickHouseConnection, CancellationToken, Task<ClickHouseServerCapabilities>> detectCapabilities)
    {
        _connectionFactory = connectionFactory;
        _asyncInsert = options.Value.EnableAsyncInsert;
        _logger = logger;
        _detectCapabilities = detectCapabilities;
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
            await _connectionFactory.AcquireAsync(ClickHouseWorkload.Write, cancellationToken).ConfigureAwait(false);
        ClickHouseServerCapabilities capabilities = await ResolveCapabilitiesAsync(lease.Connection, cancellationToken).ConfigureAwait(false);
        return await QuerySourceIdentityAsync(lease.Connection, capabilities, cancellationToken).ConfigureAwait(false);
    }

    async Task IDeliveryBatchWriter.WriteDeliveryAsync(TelemetryDeliveryUnit unit, CancellationToken cancellationToken)
    {
        WriterSnapshot snapshot = Volatile.Read(ref _snapshot);
        ClickHouseServerCapabilities? capabilities = Volatile.Read(ref _capabilities);
        if (capabilities is not null && capabilities.SupportsAtomicTokenDeduplication)
        {
            string fastCommand = capabilities.BuildReplayInsertSql(snapshot.InsertColumns, unit.Id);
            await WriteColumnsAsync(unit.Items, unit.Items.Length, snapshot.Layout, fastCommand, unit.IngestedAt, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        using TelemetryColumnBuffers buffers = PrepareColumnBuffers(unit.Items, unit.Items.Length, snapshot.Layout, unit.IngestedAt);
        Dictionary<string, IClickHouseColumnSource> columns = buffers.BuildColumnSources();

        await using PooledClickHouseConnection lease =
            await _connectionFactory.AcquireAsync(ClickHouseWorkload.Write, cancellationToken).ConfigureAwait(false);
        try
        {
            capabilities ??= await ResolveCapabilitiesAsync(lease.Connection, cancellationToken).ConfigureAwait(false);
            if (capabilities.SupportsAtomicTokenDeduplication)
            {
                string command = capabilities.BuildReplayInsertSql(snapshot.InsertColumns, unit.Id);
                await StreamColumnsOnConnectionAsync(
                    lease.Connection, command, columns, unit.Items.Length, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await WriteLegacyLedgerDeliveryAsync(lease.Connection, unit, snapshot, columns, capabilities, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lease.Discard();
            throw;
        }
    }

    public Task WriteAsync(
        IReadOnlyList<GlobalTelemetryPayload> batch, int count, CancellationToken cancellationToken)
    {
        WriterSnapshot snapshot = Volatile.Read(ref _snapshot);
        if (!_asyncInsert)
        {
            return WriteColumnsAsync(batch, count, snapshot.Layout, snapshot.InsertCommand, null, cancellationToken);
        }

        return WriteRegularAsyncInsertAsync(batch, count, snapshot, cancellationToken);
    }

    private async Task WriteRegularAsyncInsertAsync(
        IReadOnlyList<GlobalTelemetryPayload> batch, int count, WriterSnapshot snapshot, CancellationToken cancellationToken)
    {
        using TelemetryColumnBuffers buffers = PrepareColumnBuffers(batch, count, snapshot.Layout, null);
        Dictionary<string, IClickHouseColumnSource> columns = buffers.BuildColumnSources();

        await using PooledClickHouseConnection lease =
            await _connectionFactory.AcquireAsync(ClickHouseWorkload.Write, cancellationToken).ConfigureAwait(false);
        try
        {
            ClickHouseServerCapabilities capabilities =
                await ResolveCapabilitiesAsync(lease.Connection, cancellationToken).ConfigureAwait(false);
            string command = capabilities.BuildRegularInsertSql(snapshot.InsertColumns, enableAsyncInsert: true);
            await StreamColumnsOnConnectionAsync(lease.Connection, command, columns, count, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lease.Discard();
            throw;
        }
    }

    private async Task<ClickHouseServerCapabilities> ResolveCapabilitiesAsync(
        ClickHouseConnection connection, CancellationToken cancellationToken)
    {
        ClickHouseServerCapabilities? cached = Volatile.Read(ref _capabilities);
        if (cached is not null)
        {
            return cached;
        }

        ClickHouseServerCapabilities detected = await _detectCapabilities(connection, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _capabilities, detected);
        return detected;
    }

    private async Task<Guid> QuerySourceIdentityAsync(
        ClickHouseConnection connection, ClickHouseServerCapabilities capabilities, CancellationToken cancellationToken)
    {
        string sql = capabilities.SupportsNonReplicatedDeduplicationWindow
            ? "SELECT uuid FROM system.tables WHERE database = 'nealytics_core' AND name = 'global_events' "
                + "AND ((engine IN ('ReplicatedReplacingMergeTree', 'SharedReplacingMergeTree')) "
                + "OR (engine = 'ReplacingMergeTree' AND toUInt64OrZero(extract(create_table_query, "
                + @"'non_replicated_deduplication_window\s*=\s*([0-9]+)')) >= 100000))"
            : "SELECT uuid FROM system.tables WHERE database = 'nealytics_core' AND name = 'global_events' "
                + "AND engine IN ('ReplicatedReplacingMergeTree', 'SharedReplacingMergeTree', 'ReplacingMergeTree')";

        await using ClickHouseCommand command = connection.CreateCommand(sql);
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (value is Guid identity && identity != Guid.Empty)
        {
            Volatile.Write(ref _sourceIdentity, new SourceIdentity(identity));
            return identity;
        }

        throw new InvalidOperationException(
            "Replay-safe delivery requires a ReplacingMergeTree, ReplicatedReplacingMergeTree, or SharedReplacingMergeTree source with valid deduplication settings.");
    }

    private async Task WriteLegacyLedgerDeliveryAsync(
        ClickHouseConnection connection,
        TelemetryDeliveryUnit unit,
        WriterSnapshot snapshot,
        Dictionary<string, IClickHouseColumnSource> columns,
        ClickHouseServerCapabilities capabilities,
        CancellationToken cancellationToken)
    {
        SourceIdentity? identityBox = Volatile.Read(ref _sourceIdentity);
        Guid sourceUuid = identityBox is not null
            ? identityBox.Uuid
            : await QuerySourceIdentityAsync(connection, capabilities, cancellationToken).ConfigureAwait(false);

        if (!Volatile.Read(ref _ledgerReady))
        {
            await using ClickHouseCommand createCommand = connection.CreateCommand(
                "CREATE TABLE IF NOT EXISTS nealytics_core.delivery_ledger "
                + "(source_uuid UUID, unit_id UUID, committed_at DateTime64(3, 'UTC')) "
                + "ENGINE = ReplacingMergeTree() ORDER BY (source_uuid, unit_id)");
            await createCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _ledgerReady, true);
        }

        await using (ClickHouseCommand checkCommand = connection.CreateCommand(
            "SELECT count() FROM nealytics_core.delivery_ledger "
            + "WHERE source_uuid = {sourceUuid:UUID} AND unit_id = {unitId:UUID}"))
        {
            checkCommand.Parameters.AddWithValue("sourceUuid", sourceUuid);
            checkCommand.Parameters.AddWithValue("unitId", unit.Id);
            object? existing = await checkCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (existing is not null
                && existing != DBNull.Value
                && Convert.ToUInt64(existing, CultureInfo.InvariantCulture) > 0UL)
            {
                return;
            }
        }

        string command = capabilities.BuildReplayInsertSql(snapshot.InsertColumns, unit.Id);
        await StreamColumnsOnConnectionAsync(
            connection, command, columns, unit.Items.Length, cancellationToken)
            .ConfigureAwait(false);

        await using (ClickHouseCommand recordCommand = connection.CreateCommand(
            "INSERT INTO nealytics_core.delivery_ledger (source_uuid, unit_id, committed_at) "
            + "VALUES ({sourceUuid:UUID}, {unitId:UUID}, {committedAt:DateTime64(3, 'UTC')})"))
        {
            recordCommand.Parameters.AddWithValue("sourceUuid", sourceUuid);
            recordCommand.Parameters.AddWithValue("unitId", unit.Id);
            recordCommand.Parameters.AddWithValue("committedAt", unit.IngestedAt.UtcDateTime);
            await recordCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WriteColumnsAsync(
        IReadOnlyList<GlobalTelemetryPayload> batch, int count, TelemetryColumnLayout layout, string command,
        DateTimeOffset? ingestedAt, CancellationToken cancellationToken)
    {
        using TelemetryColumnBuffers buffers = PrepareColumnBuffers(batch, count, layout, ingestedAt);
        Dictionary<string, IClickHouseColumnSource> columns = buffers.BuildColumnSources();

        await using PooledClickHouseConnection lease =
            await _connectionFactory.AcquireAsync(ClickHouseWorkload.Write, cancellationToken).ConfigureAwait(false);

        try
        {
            await StreamColumnsOnConnectionAsync(
                lease.Connection, command, columns, count, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lease.Discard();
            throw;
        }
    }

    private TelemetryColumnBuffers PrepareColumnBuffers(
        IReadOnlyList<GlobalTelemetryPayload> batch,
        int count,
        TelemetryColumnLayout layout,
        DateTimeOffset? ingestedAt)
    {
        TelemetryColumnBuffers buffers = new(count, layout);
        try
        {
            buffers.Fill(batch, ingestedAt);
            ReportRejectedDimensionValues(buffers, count);
            ReportRejectedMeasureValues(buffers, count);
            return buffers;
        }
        catch
        {
            buffers.Dispose();
            throw;
        }
    }

    private static async Task StreamColumnsOnConnectionAsync(
        ClickHouseConnection connection,
        string command,
        Dictionary<string, IClickHouseColumnSource> columns,
        int count,
        CancellationToken cancellationToken)
    {
        await using ClickHouseColumnWriter writer =
            await connection.CreateColumnWriterAsync(command, cancellationToken).ConfigureAwait(false);

        await writer.WriteColumnsAsync(columns, count, cancellationToken).ConfigureAwait(false);
        await writer.EndWriteAsync(cancellationToken).ConfigureAwait(false);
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
