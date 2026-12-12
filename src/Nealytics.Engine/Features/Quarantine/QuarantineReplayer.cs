namespace Nealytics.Engine.Features.Quarantine;

using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ImportParquet;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.KafkaIngestion;
using Nealytics.Engine.Features.PostgresCdc;
using Nealytics.Engine.Features.SourceMapping;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed class QuarantineReplayer(
    QuarantineStore store,
    ProjectCatalog catalog,
    DurableIngestDispatcher dispatcher,
    TelemetryEngineOptions options,
    IHostApplicationLifetime lifetime,
    ILoggerFactory logging,
    NdjsonSourceMappings? ndjsonMappings = null,
    CsvSourceMappings? csvMappings = null,
    KafkaConnectorSettings? kafkaSettings = null,
    ParquetSourceMappings? parquetMappings = null,
    PostgresCdcSourceRegistry? postgresCdcRegistry = null)
{
    public async Task<ReplayResult> ReplayAsync(
        Guid quarantineId, IngestionKeyPolicy policy, CancellationToken cancellationToken)
    {
        QuarantineClaimOutcome claim = store.TryBeginReplay(quarantineId, policy.PinnedProject!, out QuarantineEntry? entry);
        if (claim == QuarantineClaimOutcome.NotFound)
        {
            return ReplayResult.Fail(404, "quarantine_not_found");
        }
        if (claim == QuarantineClaimOutcome.Busy)
        {
            return ReplayResult.Fail(409, "quarantine_busy");
        }
        bool completed = false;
        try
        {
            ProjectContext? context = catalog.Resolve(policy.PinnedProject!);
            if (context is null)
            {
                return ReplayResult.Fail(404, "project_not_found");
            }
            byte[] rawBytes = Convert.FromBase64String(entry!.PayloadBase64);
            GlobalTelemetryPayload? payload;
            string? parseError;
            if (entry.SourceKind == "csv")
            {
                CsvProjectMapping? csvMapping = csvMappings?.Find(policy.PinnedProject!);
                if (csvMapping is null)
                {
                    return ReplayResult.Fail(404, "csv_mapping_not_found");
                }
                (payload, parseError) = await ParseCsvRecordAsync(
                    rawBytes, entry.CsvHeader!, csvMapping, cancellationToken);
            }
            else if (entry.SourceKind == "parquet")
            {
                ParquetProjectMapping? pqMapping = parquetMappings?.Find(policy.PinnedProject!);
                if (pqMapping is null)
                {
                    return ReplayResult.Fail(404, "parquet_mapping_not_found");
                }
                (payload, parseError) = ParseJsonRecord(rawBytes, pqMapping);
            }
            else if (entry.SourceKind == "postgres_cdc")
            {
                SourceRecordMapping? pgMapping = postgresCdcRegistry?.FindEventMappingForQuarantine(
                    policy.PinnedProject!, entry.SourceName);
                if (pgMapping is null)
                {
                    return ReplayResult.Fail(404, "postgres_cdc_mapping_not_found");
                }
                (payload, parseError) = ParseJsonRecord(rawBytes, pgMapping);
            }
            else
            {
                SourceRecordMapping? mapping = entry.SourceKind == "kafka"
                    ? kafkaSettings?.SourceMapping
                    : ndjsonMappings?.Find(policy.PinnedProject!);
                (payload, parseError) = ParseJsonRecord(rawBytes, mapping);
            }
            if (payload is null)
            {
                return ReplayResult.Fail(422, parseError!);
            }
            IngestGate gate = new(options, context.Measures);
            IngestRejection rejection = gate.Check(policy, payload, DateTime.UtcNow, out _);
            if (rejection != IngestRejection.None)
            {
                return ReplayResult.Fail(422, IngestValidation.Tag(rejection));
            }
            DimensionSanitizer dimensions = new(context.Dimensions, logging.CreateLogger<DimensionSanitizer>());
            MeasureSanitizer measures = new(context.Measures, logging.CreateLogger<MeasureSanitizer>());
            dimensions.Sanitize(payload);
            measures.Sanitize(payload);
            await dispatcher.AppendAsync(payload, lifetime.ApplicationStopping);
            store.CompleteReplay(quarantineId, policy.PinnedProject!);
            completed = true;
            return ReplayResult.Ok(quarantineId, payload.EventId);
        }
        finally
        {
            if (!completed)
            {
                store.ReleaseReplay(quarantineId);
            }
        }
    }

    private async Task<(GlobalTelemetryPayload? Payload, string? Error)> ParseCsvRecordAsync(
        byte[] rawBytes, string headerJson, CsvProjectMapping mapping, CancellationToken cancellationToken)
    {
        string[] header = JsonSerializer.Deserialize(headerJson, TelemetryAotContext.Default.StringArray)!;
        FrozenDictionary<string, int>? columns = mapping.BindHeader(header);
        if (columns is null)
        {
            return (null, "invalid_header");
        }
        PipeReader reader = PipeReader.Create(new ReadOnlySequence<byte>(rawBytes));
        await foreach (CsvRecord record in CsvRecordReader.ReadAsync(
            reader, options.ImportMaxLineBytes, cancellationToken, allowBom: false))
        {
            if (record.Error is not null)
            {
                return (null, record.Error);
            }
            if (record.Cells!.Length != columns.Count)
            {
                return (null, "column_count");
            }
            try
            {
                return (mapping.Read(columns, record.Cells, options.ImportMaxLineBytes), null);
            }
            catch (InvalidDataException)
            {
                return (null, "invalid_mapping");
            }
        }
        return (null, "invalid_csv");
    }

    private (GlobalTelemetryPayload? Payload, string? Error) ParseJsonRecord(
        byte[] rawBytes, SourceRecordMapping? mapping)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(
                rawBytes,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (mapping is not null)
            {
                return (mapping.Read(root, options.ImportMaxLineBytes), null);
            }
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, "invalid_record");
            }
            if (!root.TryGetProperty("eventId", out JsonElement identity)
                || identity.ValueKind != JsonValueKind.String
                || !identity.TryGetGuid(out Guid eventId)
                || eventId == Guid.Empty)
            {
                return (null, "explicit_event_id_required");
            }
            if (!root.TryGetProperty("timestamp", out JsonElement time)
                || time.ValueKind != JsonValueKind.String
                || !time.TryGetDateTime(out DateTime timestamp)
                || timestamp.Kind != DateTimeKind.Utc)
            {
                return (null, "explicit_utc_timestamp_required");
            }
            if (timestamp.Year is < 1900 or > 2299)
            {
                return (null, "timestamp_out_of_range");
            }
            return (root.Deserialize(TelemetryRequestJson.Payload)!, null);
        }
        catch (JsonException)
        {
            return (null, "invalid_json");
        }
        catch (InvalidDataException)
        {
            return (null, "invalid_mapping");
        }
    }

    private (GlobalTelemetryPayload? Payload, string? Error) ParseJsonRecord(
        byte[] rawBytes, ParquetProjectMapping mapping)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(
                rawBytes,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, "invalid_record");
            }
            List<string> colNames = [];
            List<string> cellValues = [];
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                colNames.Add(prop.Name);
                cellValues.Add(prop.Value.ValueKind == JsonValueKind.Null
                    ? string.Empty
                    : prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText());
            }
            FrozenDictionary<string, int>? bound = mapping.BindColumns(colNames);
            if (bound is null)
            {
                return (null, "invalid_header");
            }
            return (mapping.ReadFromCells(bound, cellValues, options.ImportMaxLineBytes), null);
        }
        catch (JsonException)
        {
            return (null, "invalid_json");
        }
        catch (InvalidDataException)
        {
            return (null, "invalid_mapping");
        }
    }

    internal sealed record ReplayResult(
        int StatusCode,
        Guid QuarantineId,
        Guid EventId,
        string? Error)
    {
        public static ReplayResult Ok(Guid quarantineId, Guid eventId) =>
            new(202, quarantineId, eventId, null);

        public static ReplayResult Fail(int statusCode, string error) =>
            new(statusCode, Guid.Empty, Guid.Empty, error);
    }
}
