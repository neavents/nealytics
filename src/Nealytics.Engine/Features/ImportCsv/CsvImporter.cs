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
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed class CsvImporter(
    DurableIngestDispatcher dispatcher, IngestGate gate, DimensionSanitizer dimensions,
    MeasureSanitizer measures, NdjsonImportLimits limits, IHostApplicationLifetime lifetime)
{
    public async Task<CsvImportResponse> IngestAsync(
        PipeReader reader, CsvProjectMapping mapping, IngestionKeyPolicy policy,
        DateTime receivedAt, CancellationToken cancellationToken)
    {
        (int accepted, long offset, string? error, _) = await IngestCoreAsync(
            reader, mapping, policy, null, null, false, true, receivedAt, cancellationToken);
        return new(accepted, offset, error);
    }

    public async Task<(NdjsonImportResponse Receipt, string? CsvHeader)> IngestChunkAsync(
        PipeReader reader, CsvProjectMapping mapping, IngestionKeyPolicy policy,
        string? existingCsvHeader, DateTime receivedAt, CancellationToken cancellationToken)
    {
        FrozenDictionary<string, int>? existingColumns = existingCsvHeader is null
            ? null
            : mapping.BindHeader(JsonSerializer.Deserialize(existingCsvHeader, TelemetryAotContext.Default.StringArray)!);
        (int accepted, long offset, string? error, string? serializedHeader) = await IngestCoreAsync(
            reader, mapping, policy, existingColumns, existingCsvHeader, true,
            existingCsvHeader is null, receivedAt, cancellationToken);
        return (new(accepted, offset, error), serializedHeader);
    }

    private async Task<(int Accepted, long Offset, string? Error, string? SerializedHeader)> IngestCoreAsync(
        PipeReader reader, CsvProjectMapping mapping, IngestionKeyPolicy policy,
        FrozenDictionary<string, int>? columns, string? serializedHeader,
        bool trackHeader, bool allowBom, DateTime receivedAt, CancellationToken cancellationToken)
    {
        int accepted = 0;
        long offset = 0;
        try
        {
            await foreach (CsvRecord record in CsvRecordReader.ReadAsync(
                reader, limits.LineBytes, cancellationToken, allowBom: allowBom))
            {
                if (columns is not null && accepted == limits.Records)
                {
                    return (accepted, offset, "record_limit", serializedHeader);
                }
                if (record.Error is not null)
                {
                    return (accepted, offset, record.Error, serializedHeader);
                }
                if (columns is null)
                {
                    columns = mapping.BindHeader(record.Cells!);
                    if (columns is null)
                    {
                        return (accepted, offset, "invalid_header", null);
                    }
                    if (trackHeader)
                    {
                        string encoded = JsonSerializer.Serialize(record.Cells!, TelemetryAotContext.Default.StringArray);
                        if (encoded.Length > 4_096)
                        {
                            return (accepted, offset, "invalid_header", null);
                        }
                        serializedHeader = encoded;
                    }
                    offset = record.WireBytes;
                    continue;
                }
                if (record.Cells!.Length != columns.Count)
                {
                    return (accepted, offset, "column_count", serializedHeader);
                }
                GlobalTelemetryPayload payload;
                try
                {
                    payload = mapping.Read(columns, record.Cells, limits.LineBytes);
                }
                catch (InvalidDataException)
                {
                    return (accepted, offset, "invalid_mapping", serializedHeader);
                }
                IngestRejection rejection = gate.Check(policy, payload, receivedAt, out _);
                if (rejection != IngestRejection.None)
                {
                    return (accepted, offset, IngestValidation.Tag(rejection), serializedHeader);
                }
                cancellationToken.ThrowIfCancellationRequested();
                dimensions.Sanitize(payload);
                measures.Sanitize(payload);
                await dispatcher.AppendAsync(payload, lifetime.ApplicationStopping);
                accepted++;
                offset += record.WireBytes;
            }
            return (accepted, offset, columns is null ? "header_required" : null, serializedHeader);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (accepted, offset, "body_too_large", serializedHeader);
        }
    }
}
