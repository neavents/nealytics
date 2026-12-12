namespace Nealytics.Engine.Features.PostgresCdc;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Features.UpsertReferenceTable;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Networking.PostgresWire;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed class PostgresCdcWorker
{
    private readonly CompiledPostgresCdcSource _source;
    private readonly IPostgresCdcSessionFactory _sessionFactory;
    private readonly PostgresCdcCheckpointStore _checkpoints;
    private readonly DurableIngestDispatcher _dispatcher;
    private readonly IReferenceAttributeWriter _referenceWriter;
    private readonly AnalyticsResultCache _cache;
    private readonly TelemetryEngineOptions _options;
    private readonly ILoggerFactory _logging;
    private readonly QuarantineStore? _quarantine;
    private readonly Lock _healthLock = new();
    private string _state = "starting";
    private string? _issue;
    private long _snapshotRows;
    private long _committedTransactions;
    private DateTime _changedAt = DateTime.UtcNow;

    public PostgresCdcWorker(
        CompiledPostgresCdcSource source,
        IPostgresCdcSessionFactory sessionFactory,
        PostgresCdcCheckpointStore checkpoints,
        DurableIngestDispatcher dispatcher,
        IReferenceAttributeWriter referenceWriter,
        AnalyticsResultCache cache,
        TelemetryEngineOptions options,
        ILoggerFactory logging,
        QuarantineStore? quarantine = null)
    {
        _source = source;
        _sessionFactory = sessionFactory;
        _checkpoints = checkpoints;
        _dispatcher = dispatcher;
        _referenceWriter = referenceWriter;
        _cache = cache;
        _options = options;
        _logging = logging;
        _quarantine = quarantine;
    }

    public CompiledPostgresCdcSource Source => _source;

    public PostgresCdcSourceHealthResponse HealthSnapshot()
    {
        PostgresCdcSourceCheckpoint cp = _checkpoints.Get(_source.Name);
        lock (_healthLock)
        {
            return new PostgresCdcSourceHealthResponse(
                _source.Name,
                _source.ProjectId,
                _state,
                new PostgresLsn(cp.ConfirmedFlushLsn).ToString(),
                Interlocked.Read(ref _snapshotRows),
                Interlocked.Read(ref _committedTransactions),
                _issue,
                _changedAt);
        }
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ExecuteSessionAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                SetHealth("unavailable", SanitizeIssue(exception));
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(_source.PollIdleMs), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        SetHealth("stopped", null);
    }

    public async Task ExecuteSessionAsync(CancellationToken cancellationToken)
    {
        await using IPostgresReplicationSession repl = await _sessionFactory.ConnectReplicationAsync(_source, cancellationToken);
        (_, PostgresLsn xlogPos) = await repl.IdentifySystemAsync(cancellationToken);
        PostgresLsn? slotLsn = await repl.EnsureLogicalSlotAsync(_source.SlotName, _source.AutoCreateSlot, cancellationToken);

        PostgresCdcSourceCheckpoint cp = _checkpoints.Get(_source.Name);
        PostgresLsn startLsn = cp.ConfirmedFlushLsn != 0
            ? new PostgresLsn(cp.ConfirmedFlushLsn)
            : slotLsn ?? xlogPos;
        if (cp.ConfirmedFlushLsn == 0 && startLsn.Value != 0)
        {
            _checkpoints.SaveConfirmedFlushLsn(_source.Name, startLsn.Value, DateTime.UtcNow);
        }

        if (_source.SnapshotMode == "initial" && AnySnapshotPending(cp))
        {
            SetHealth("snapshotting", null);
            await RunSnapshotAsync(cancellationToken);
        }

        SetHealth("streaming", null);
        await repl.StartReplicationAsync(_source.SlotName, startLsn, _source.PublicationName, cancellationToken);
        await StreamReplicationLoopAsync(repl, startLsn, cancellationToken);
        await repl.SendCopyDoneAndTerminateAsync(CancellationToken.None);
    }

    internal async Task RunSnapshotAsync(CancellationToken cancellationToken)
    {
        await using IPostgresQuerySession query = await _sessionFactory.ConnectQueryAsync(_source, cancellationToken);
        foreach (CompiledPostgresCdcTableBinding binding in _source.Tables)
        {
            PostgresCdcSourceCheckpoint cp = _checkpoints.Get(_source.Name);
            PostgresCdcTableProgress? progress = cp.Tables.FirstOrDefault(
                t => string.Equals(t.Schema, binding.Schema, StringComparison.Ordinal)
                    && string.Equals(t.Table, binding.Table, StringComparison.Ordinal));
            if (progress?.SnapshotStatus == "complete")
            {
                continue;
            }
            string[]? lastKeys = progress?.LastKeys is { Length: > 0 } ? progress.LastKeys : null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string sql = BuildKeysetSnapshotSql(binding, lastKeys, _source.SnapshotBatchSize);
                PostgresQueryResult page = await query.QueryAsync(sql, _source.SnapshotBatchSize, cancellationToken);
                if (page.Rows.Count == 0)
                {
                    _checkpoints.SaveTableSnapshotProgress(
                        _source.Name, binding.Schema, binding.Table, "complete", lastKeys ?? [], DateTime.UtcNow);
                    break;
                }

                await CommitSnapshotBatchAsync(binding, page.Columns, page.Rows, cancellationToken);
                lastKeys = ExtractKeys(binding, page.Columns, page.Rows[^1]);
                string nextStatus = page.Rows.Count < _source.SnapshotBatchSize ? "complete" : "in_progress";
                _checkpoints.SaveTableSnapshotProgress(
                    _source.Name, binding.Schema, binding.Table, nextStatus, lastKeys, DateTime.UtcNow);
                Interlocked.Add(ref _snapshotRows, page.Rows.Count);
                if (nextStatus == "complete")
                {
                    break;
                }
            }
        }
    }

    private async Task StreamReplicationLoopAsync(
        IPostgresReplicationSession repl,
        PostgresLsn initialLsn,
        CancellationToken cancellationToken)
    {
        PgOutputDecoder decoder = new();
        PostgresLsn confirmedLsn = initialLsn;
        List<(PgOutputChange Change, PostgresLsn Lsn)> pendingTx = [];

        while (!cancellationToken.IsCancellationRequested)
        {
            PostgresReplicationCopyMessage? msg = await repl.ReadCopyMessageAsync(cancellationToken);
            if (msg is null)
            {
                return;
            }
            if (!msg.IsXLogData)
            {
                if (msg.ReplyRequested)
                {
                    await repl.SendStandbyStatusUpdateAsync(
                        confirmedLsn, confirmedLsn, confirmedLsn, DateTime.UtcNow, false, cancellationToken);
                }
                continue;
            }

            PgOutputMessage decoded = decoder.Decode(msg.Payload);
            switch (decoded)
            {
                case PgOutputBegin:
                    pendingTx.Clear();
                    break;
                case PgOutputChange change:
                    if (_source.TableMap.ContainsKey((change.Relation.Schema, change.Relation.Table)))
                    {
                        pendingTx.Add((change, msg.WalEnd));
                    }
                    break;
                case PgOutputCommit commit:
                    await CommitLogicalTransactionAsync(pendingTx, commit.EndLsn, cancellationToken);
                    pendingTx.Clear();
                    PostgresLsn nextLsn = commit.EndLsn.Value != 0 ? commit.EndLsn : msg.WalEnd;
                    if (nextLsn.Value > confirmedLsn.Value)
                    {
                        confirmedLsn = nextLsn;
                    }
                    _checkpoints.SaveConfirmedFlushLsn(_source.Name, confirmedLsn.Value, DateTime.UtcNow);
                    await repl.SendStandbyStatusUpdateAsync(
                        confirmedLsn, confirmedLsn, confirmedLsn, DateTime.UtcNow, false, cancellationToken);
                    Interlocked.Increment(ref _committedTransactions);
                    break;
            }
        }
    }

    private async Task CommitSnapshotBatchAsync(
        CompiledPostgresCdcTableBinding binding,
        string[] columns,
        List<string?[]> rows,
        CancellationToken cancellationToken)
    {
        if (binding.TargetKind == "events")
        {
            foreach (string?[] row in rows)
            {
                Dictionary<string, string?> dict = ToDictionary(columns, row);
                await EmitEventRecordAsync(binding, dict, "snapshot", "0/0", cancellationToken);
            }
            return;
        }

        List<ReferenceAttributeRow> refRows = [];
        foreach (string?[] row in rows)
        {
            Dictionary<string, string?> dict = ToDictionary(columns, row);
            AppendReferenceUpsertRows(binding, dict, refRows, isUpdate: false, oldDict: null);
        }
        if (refRows.Count != 0)
        {
            await _referenceWriter.WriteAsync(_source.ProjectId, refRows, DateTime.UtcNow, cancellationToken);
            _cache.InvalidateProject(_source.ProjectId);
        }
    }

    private async Task CommitLogicalTransactionAsync(
        List<(PgOutputChange Change, PostgresLsn Lsn)> pendingTx,
        PostgresLsn commitLsn,
        CancellationToken cancellationToken)
    {
        if (pendingTx.Count == 0)
        {
            return;
        }
        List<ReferenceAttributeRow> refBatch = [];
        foreach ((PgOutputChange change, PostgresLsn changeLsn) in pendingTx)
        {
            if (!_source.TableMap.TryGetValue((change.Relation.Schema, change.Relation.Table), out CompiledPostgresCdcTableBinding? binding))
            {
                continue;
            }
            if (binding.TargetKind == "events")
            {
                if (change.Operation == "delete" && !binding.IncludeDeletes)
                {
                    continue;
                }
                PgOutputTupleValue[]? sourceTuple = change.Operation == "delete" ? change.OldTuple : change.NewTuple;
                if (sourceTuple is null)
                {
                    continue;
                }
                Dictionary<string, string?> dict = TupleToDictionary(change.Relation, sourceTuple, change.OldTuple);
                await EmitEventRecordAsync(
                    binding, dict, change.Operation, (commitLsn.Value != 0 ? commitLsn : changeLsn).ToString(), cancellationToken);
            }
            else
            {
                BuildReferenceRowsFromChange(binding, change, refBatch);
            }
        }
        if (refBatch.Count != 0)
        {
            await _referenceWriter.WriteAsync(_source.ProjectId, refBatch, DateTime.UtcNow, cancellationToken);
            _cache.InvalidateProject(_source.ProjectId);
        }
    }

    private async Task EmitEventRecordAsync(
        CompiledPostgresCdcTableBinding binding,
        Dictionary<string, string?> row,
        string operation,
        string lsn,
        CancellationToken cancellationToken)
    {
        byte[] jsonBytes = SerializeCdcRow(row, operation, lsn, binding.Schema, binding.Table, binding.TimestampColumn);
        DateTime now = DateTime.UtcNow;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(
                jsonBytes,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            GlobalTelemetryPayload payload = binding.EventMapping!.Read(doc.RootElement, _options.WalMaxRecordBytes);
            IngestGate gate = new(_options, _source.Project.Measures);
            IngestRejection rejection = gate.Check(_source.Policy, payload, now, out _);
            if (rejection != IngestRejection.None)
            {
                throw new InvalidDataException("PostgreSQL CDC record rejected: " + IngestValidation.Tag(rejection));
            }
            DimensionSanitizer dimSanitizer = new(_source.Project.Dimensions, _logging.CreateLogger<DimensionSanitizer>());
            MeasureSanitizer measureSanitizer = new(_source.Project.Measures, _logging.CreateLogger<MeasureSanitizer>());
            dimSanitizer.Sanitize(payload);
            measureSanitizer.Sanitize(payload);
            await _dispatcher.AppendAsync(payload, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or JsonException)
        {
            if (_source.PoisonPolicy != "quarantine" || _quarantine is null)
            {
                throw;
            }
            QuarantineRecordOutcome qOutcome = _quarantine.TryRecord(
                _source.ProjectId,
                "postgres_cdc",
                _source.Name + ":" + binding.Schema + "." + binding.Table,
                0,
                exception.Message,
                jsonBytes,
                null,
                now,
                out _);
            if (qOutcome != QuarantineRecordOutcome.Stored)
            {
                throw new IOException("Quarantine capacity prevented PostgreSQL CDC poison storage.");
            }
        }
    }

    private static void BuildReferenceRowsFromChange(
        CompiledPostgresCdcTableBinding binding,
        PgOutputChange change,
        List<ReferenceAttributeRow> output)
    {
        if (change.Operation == "delete")
        {
            if (binding.DeleteMode != "clear_attributes" || change.OldTuple is null)
            {
                return;
            }
            Dictionary<string, string?> oldDict = TupleToDictionary(change.Relation, change.OldTuple, null);
            string tenantId = ResolveTenantId(binding, oldDict);
            string keyValue = ResolveRequiredColumn(oldDict, binding.KeyColumn);
            if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(keyValue))
            {
                return;
            }
            foreach (string attr in binding.AttributeColumns.Keys)
            {
                output.Add(new ReferenceAttributeRow
                {
                    TenantId = tenantId,
                    TableName = binding.ReferenceTable!.Name,
                    Attribute = attr,
                    KeyValue = keyValue,
                    Value = string.Empty,
                });
            }
            return;
        }

        if (change.NewTuple is null)
        {
            return;
        }
        Dictionary<string, string?> newDict = TupleToDictionary(change.Relation, change.NewTuple, change.OldTuple);
        AppendReferenceUpsertRows(binding, newDict, output, change.Operation == "update", newDict);
    }

    private static void AppendReferenceUpsertRows(
        CompiledPostgresCdcTableBinding binding,
        Dictionary<string, string?> row,
        List<ReferenceAttributeRow> output,
        bool isUpdate,
        Dictionary<string, string?>? oldDict)
    {
        string tenantId = ResolveTenantId(binding, row);
        string keyValue = ResolveRequiredColumn(row, binding.KeyColumn);
        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(keyValue))
        {
            throw new InvalidDataException("PostgreSQL CDC reference_table row is missing TenantId or KeyColumn.");
        }
        foreach (KeyValuePair<string, string> pair in binding.AttributeColumns)
        {
            if (!row.TryGetValue(pair.Value, out string? rawVal))
            {
                if (isUpdate)
                {
                    continue;
                }
                rawVal = string.Empty;
            }
            string sanitized = rawVal ?? string.Empty;
            if (sanitized.Length > ReferenceTableRegistry.MaxValueLength)
            {
                throw new InvalidDataException("PostgreSQL CDC reference_table attribute exceeds maximum length.");
            }
            output.Add(new ReferenceAttributeRow
            {
                TenantId = tenantId,
                TableName = binding.ReferenceTable!.Name,
                Attribute = pair.Key,
                KeyValue = keyValue,
                Value = sanitized,
            });
        }
    }

    private static string ResolveTenantId(CompiledPostgresCdcTableBinding binding, Dictionary<string, string?> row)
    {
        if (!string.IsNullOrEmpty(binding.StaticTenantId))
        {
            return binding.StaticTenantId;
        }
        return ResolveRequiredColumn(row, binding.TenantIdColumn);
    }

    private static string ResolveRequiredColumn(Dictionary<string, string?> row, string column) =>
        row.TryGetValue(column, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : string.Empty;

    private static Dictionary<string, string?> ToDictionary(string[] columns, string?[] values)
    {
        Dictionary<string, string?> dict = new(columns.Length, StringComparer.Ordinal);
        for (int i = 0; i < columns.Length && i < values.Length; i++)
        {
            dict[columns[i]] = values[i];
        }
        return dict;
    }

    private static Dictionary<string, string?> TupleToDictionary(
        PgOutputRelation relation,
        PgOutputTupleValue[] tuple,
        PgOutputTupleValue[]? oldTuple)
    {
        Dictionary<string, string?> dict = new(relation.Columns.Length, StringComparer.Ordinal);
        for (int i = 0; i < relation.Columns.Length && i < tuple.Length; i++)
        {
            PgOutputTupleValue val = tuple[i];
            if (val.Kind == PgOutputTupleValueKind.UnchangedToast)
            {
                if (oldTuple is not null && i < oldTuple.Length && oldTuple[i].Kind != PgOutputTupleValueKind.UnchangedToast)
                {
                    dict[relation.Columns[i].Name] = oldTuple[i].Value;
                }
                continue;
            }
            dict[relation.Columns[i].Name] = val.Value;
        }
        return dict;
    }

    private static byte[] SerializeCdcRow(
        Dictionary<string, string?> row,
        string op,
        string lsn,
        string schema,
        string table,
        string? timestampColumn)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            writer.WriteStartObject();
            foreach (KeyValuePair<string, string?> pair in row)
            {
                if (pair.Value is null)
                {
                    writer.WriteNull(pair.Key);
                }
                else if (timestampColumn is not null
                    && string.Equals(pair.Key, timestampColumn, StringComparison.Ordinal)
                    && TryNormalizeTimestamp(pair.Value, out string normalizedTs))
                {
                    writer.WriteString(pair.Key, normalizedTs);
                }
                else
                {
                    writer.WriteString(pair.Key, pair.Value);
                }
            }
            writer.WriteString("_cdc_op", op);
            writer.WriteString("_cdc_lsn", lsn);
            writer.WriteString("_cdc_schema", schema);
            writer.WriteString("_cdc_table", table);
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static bool TryNormalizeTimestamp(string raw, out string normalized)
    {
        if (DateTime.TryParseExact(raw, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _))
        {
            normalized = raw;
            return false;
        }
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dto))
        {
            normalized = dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
            return true;
        }
        normalized = raw;
        return false;
    }

    internal static string BuildKeysetSnapshotSql(
        CompiledPostgresCdcTableBinding binding,
        string[]? lastKeys,
        int batchSize)
    {
        string cols = binding.SelectColumns.Length == 1 && binding.SelectColumns[0] == "*"
            ? "*"
            : string.Join(", ", binding.SelectColumns.Select(c => $"\"{c}\""));
        string orderBy = string.Join(", ", binding.KeyColumns.Select(k => $"\"{k}\" ASC"));
        StringBuilder sb = new();
        sb.Append("SELECT ").Append(cols)
            .Append(" FROM \"").Append(binding.Schema).Append("\".\"").Append(binding.Table).Append('"');
        if (lastKeys is { Length: > 0 })
        {
            string tupleCols = string.Join(", ", binding.KeyColumns.Select(k => $"\"{k}\""));
            string tupleVals = string.Join(", ", lastKeys.Select(v => $"'{PostgresWireConnection.EscapeSqlLiteral(v)}'"));
            sb.Append(" WHERE (").Append(tupleCols).Append(") > (").Append(tupleVals).Append(')');
        }
        sb.Append(" ORDER BY ").Append(orderBy)
            .Append(" LIMIT ").Append(batchSize.ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static string[] ExtractKeys(CompiledPostgresCdcTableBinding binding, string[] columns, string?[] row)
    {
        string[] result = new string[binding.KeyColumns.Length];
        for (int i = 0; i < binding.KeyColumns.Length; i++)
        {
            int idx = Array.IndexOf(columns, binding.KeyColumns[i]);
            if (idx < 0 || row[idx] is null)
            {
                throw new InvalidDataException($"PostgreSQL snapshot key column '{binding.KeyColumns[i]}' is missing or null.");
            }
            result[i] = row[idx]!;
        }
        return result;
    }

    private bool AnySnapshotPending(PostgresCdcSourceCheckpoint cp)
    {
        foreach (CompiledPostgresCdcTableBinding binding in _source.Tables)
        {
            PostgresCdcTableProgress? p = cp.Tables.FirstOrDefault(
                item => string.Equals(item.Schema, binding.Schema, StringComparison.Ordinal)
                    && string.Equals(item.Table, binding.Table, StringComparison.Ordinal));
            if (p?.SnapshotStatus != "complete")
            {
                return true;
            }
        }
        return false;
    }

    private void SetHealth(string state, string? issue)
    {
        lock (_healthLock)
        {
            _state = state;
            _issue = issue;
            _changedAt = DateTime.UtcNow;
        }
    }

    private static string SanitizeIssue(Exception exception) => exception switch
    {
        System.Security.Authentication.AuthenticationException => "auth_failed",
        EndOfStreamException => "connection_closed",
        InvalidDataException => "protocol_error",
        IOException => "io_error",
        _ => "worker_error",
    };
}
