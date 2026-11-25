namespace Nealytics.Engine.Features.ImportCsv;

using System;
using System.Collections.Frozen;
using System.IO;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed class CsvImporter(
    DurableIngestDispatcher dispatcher, IngestGate gate, DimensionSanitizer dimensions,
    MeasureSanitizer measures, NdjsonImportLimits limits, IHostApplicationLifetime lifetime,
    QuarantineStore? quarantine = null)
{
    public Task<CsvImportResponse> IngestAsync(
        PipeReader reader, CsvProjectMapping mapping, IngestionKeyPolicy policy,
        DateTime receivedAt, CancellationToken cancellationToken) =>
        IngestAsync(reader, mapping, policy, receivedAt, cancellationToken, quarantineOnError: false);

    public async Task<CsvImportResponse> IngestAsync(
        PipeReader reader, CsvProjectMapping mapping, IngestionKeyPolicy policy,
        DateTime receivedAt, CancellationToken cancellationToken, bool quarantineOnError)
    {
        (int accepted, long offset, string? error, _, int quarantined) = await IngestCoreAsync(
            reader, mapping, policy, null, null, false, true, quarantineOnError, receivedAt, cancellationToken);
        return new(accepted, offset, error, quarantined);
    }

    public async Task<(NdjsonImportResponse Receipt, string? CsvHeader)> IngestChunkAsync(
        PipeReader reader, CsvProjectMapping mapping, IngestionKeyPolicy policy,
        string? existingCsvHeader, DateTime receivedAt, CancellationToken cancellationToken)
    {
        FrozenDictionary<string, int>? existingColumns = existingCsvHeader is null
            ? null
            : mapping.BindHeader(JsonSerializer.Deserialize(existingCsvHeader, TelemetryAotContext.Default.StringArray)!);
        (int accepted, long offset, string? error, string? serializedHeader, _) = await IngestCoreAsync(
            reader, mapping, policy, existingColumns, existingCsvHeader, true,
            existingCsvHeader is null, false, receivedAt, cancellationToken);
        return (new(accepted, offset, error), serializedHeader);
    }

    private async Task<(int Accepted, long Offset, string? Error, string? SerializedHeader, int Quarantined)> IngestCoreAsync(
        PipeReader reader, CsvProjectMapping mapping, IngestionKeyPolicy policy,
        FrozenDictionary<string, int>? columns, string? serializedHeader,
        bool trackHeader, bool allowBom, bool quarantineOnError, DateTime receivedAt, CancellationToken cancellationToken)
    {
        int accepted = 0;
        int quarantined = 0;
        long offset = 0;
        long recordNumber = 0;
        string? capturedHeader = null;
        try
        {
            await foreach (CsvRecord record in CsvRecordReader.ReadAsync(
                reader, limits.LineBytes, cancellationToken, allowBom: allowBom, retainRawBytes: quarantineOnError))
            {
                if (columns is not null && accepted == limits.Records)
                {
                    return (accepted, offset, "record_limit", serializedHeader, quarantined);
                }
                if (columns is null)
                {
                    if (record.Error is not null)
                    {
                        return (accepted, offset, record.Error, serializedHeader, quarantined);
                    }
                    columns = mapping.BindHeader(record.Cells!);
                    if (columns is null)
                    {
                        return (accepted, offset, "invalid_header", null, quarantined);
                    }
                    if (trackHeader || quarantineOnError)
                    {
                        string encoded = JsonSerializer.Serialize(record.Cells!, TelemetryAotContext.Default.StringArray);
                        if (encoded.Length > 4_096)
                        {
                            return (accepted, offset, "invalid_header", null, quarantined);
                        }
                        capturedHeader = encoded;
                        if (trackHeader)
                        {
                            serializedHeader = encoded;
                        }
                    }
                    offset = record.WireBytes;
                    continue;
                }
                recordNumber++;
                string? rowError = record.Error;
                GlobalTelemetryPayload? payload = null;
                if (rowError is null && record.Cells!.Length != columns.Count)
                {
                    rowError = "column_count";
                }
                if (rowError is null)
                {
                    try
                    {
                        payload = mapping.Read(columns, record.Cells!, limits.LineBytes);
                    }
                    catch (InvalidDataException)
                    {
                        rowError = "invalid_mapping";
                    }
                }
                if (rowError is null)
                {
                    IngestRejection rejection = gate.Check(policy, payload, receivedAt, out _);
                    if (rejection != IngestRejection.None)
                    {
                        rowError = IngestValidation.Tag(rejection);
                    }
                }
                if (rowError is not null)
                {
                    if (!quarantineOnError || record.RawBytes is null)
                    {
                        return (accepted, offset, rowError, serializedHeader, quarantined);
                    }
                    QuarantineRecordOutcome outcome = quarantine!.TryRecord(
                        policy.PinnedProject!, "csv", "upload", recordNumber,
                        rowError, record.RawBytes, capturedHeader, receivedAt, out _);
                    if (outcome != QuarantineRecordOutcome.Stored)
                    {
                        return (accepted, offset, QuarantineError(outcome), serializedHeader, quarantined);
                    }
                    quarantined++;
                    offset += record.RawWireBytes;
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                dimensions.Sanitize(payload!);
                measures.Sanitize(payload!);
                await dispatcher.AppendAsync(payload!, lifetime.ApplicationStopping);
                accepted++;
                offset += record.WireBytes;
            }
            return (accepted, offset, columns is null ? "header_required" : null, serializedHeader, quarantined);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (accepted, offset, "body_too_large", serializedHeader, quarantined);
        }
    }

    private static string QuarantineError(QuarantineRecordOutcome outcome) => outcome switch
    {
        QuarantineRecordOutcome.Full => "quarantine_full",
        QuarantineRecordOutcome.PayloadTooLarge => "quarantine_payload_too_large",
        _ => "quarantine_unavailable"
    };
}
