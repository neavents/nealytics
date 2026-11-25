namespace Nealytics.Engine.Features.ImportNdjson;

using System;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Features.SourceMapping;
using Nealytics.Engine.Infrastructure.Security;

internal sealed class NdjsonImporter
{
    private readonly DurableIngestDispatcher _dispatcher;
    private readonly IngestGate _gate;
    private readonly DimensionSanitizer _dimensions;
    private readonly MeasureSanitizer _measures;
    private readonly NdjsonImportLimits _limits;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly NdjsonSourceMappings? _mappings;
    private readonly QuarantineStore? _quarantine;

    public NdjsonImporter(
        DurableIngestDispatcher dispatcher, IngestGate gate, DimensionSanitizer dimensions,
        MeasureSanitizer measures, NdjsonImportLimits limits, IHostApplicationLifetime lifetime,
        NdjsonSourceMappings? mappings = null, QuarantineStore? quarantine = null)
    {
        _dispatcher = dispatcher;
        _gate = gate;
        _dimensions = dimensions;
        _measures = measures;
        _limits = limits;
        _lifetime = lifetime;
        _mappings = mappings;
        _quarantine = quarantine;
    }

    internal Task<NdjsonImportResponse> IngestAsync(
        PipeReader reader, IngestionKeyPolicy policy, DateTime receivedAt, CancellationToken cancellationToken) =>
        IngestAsync(reader, policy, receivedAt, cancellationToken, quarantineOnError: false);

    internal async Task<NdjsonImportResponse> IngestAsync(
        PipeReader reader, IngestionKeyPolicy policy, DateTime receivedAt, CancellationToken cancellationToken,
        bool quarantineOnError)
    {
        int accepted = 0;
        int quarantined = 0;
        long offset = 0;
        long lineNumber = 0;
        try
        {
            await foreach (NdjsonRecord record in NdjsonRecordReader.ReadAsync(reader, _limits.LineBytes, cancellationToken,
                mapping: _mappings?.Find(policy.PinnedProject!), retainRawBytes: quarantineOnError))
            {
                lineNumber++;
                if (accepted == _limits.Records)
                {
                    return new(accepted, offset, "record_limit", quarantined);
                }
                string? error = record.Error;
                if (error == "line_too_large")
                {
                    return new(accepted, offset, error, quarantined);
                }
                if (error is null)
                {
                    IngestRejection rejection = _gate.Check(policy, record.Payload, receivedAt, out _);
                    if (rejection != IngestRejection.None)
                    {
                        error = IngestValidation.Tag(rejection);
                    }
                }
                if (error is not null)
                {
                    if (!quarantineOnError)
                    {
                        return new(accepted, offset, error, quarantined);
                    }
                    QuarantineRecordOutcome outcome = _quarantine!.TryRecord(
                        policy.PinnedProject!, "ndjson", "upload", lineNumber,
                        error, record.RawBytes!, null, receivedAt, out _);
                    if (outcome != QuarantineRecordOutcome.Stored)
                    {
                        return new(accepted, offset, QuarantineError(outcome), quarantined);
                    }
                    quarantined++;
                    offset += record.RawWireBytes;
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                _dimensions.Sanitize(record.Payload!);
                _measures.Sanitize(record.Payload!);
                await _dispatcher.AppendAsync(record.Payload!, _lifetime.ApplicationStopping);
                accepted++;
                offset += record.WireBytes;
            }
            return new(accepted, offset, null, quarantined);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return new(accepted, offset, "body_too_large", quarantined);
        }
    }

    private static string QuarantineError(QuarantineRecordOutcome outcome) => outcome switch
    {
        QuarantineRecordOutcome.Full => "quarantine_full",
        QuarantineRecordOutcome.PayloadTooLarge => "quarantine_payload_too_large",
        _ => "quarantine_unavailable"
    };
}
