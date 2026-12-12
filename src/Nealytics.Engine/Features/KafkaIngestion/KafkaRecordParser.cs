namespace Nealytics.Engine.Features.KafkaIngestion;

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed class KafkaRecordParser
{
    private readonly KafkaConnectorSettings _settings;
    private readonly IngestGate _gate;
    private readonly DimensionSanitizer _dimensions;
    private readonly MeasureSanitizer _measures;

    public KafkaRecordParser(KafkaConnectorSettings settings, TelemetryEngineOptions options,
        ILoggerFactory logging)
    {
        _settings = settings;
        _gate = new IngestGate(options, settings.Context.Measures);
        _dimensions = new DimensionSanitizer(settings.Context.Dimensions, logging.CreateLogger<DimensionSanitizer>());
        _measures = new MeasureSanitizer(settings.Context.Measures, logging.CreateLogger<MeasureSanitizer>());
    }

    public GlobalTelemetryPayload Parse(byte[]? value, DateTime receivedAt)
    {
        if (value is null || value.Length == 0 || value.Length > _settings.MaxMessageBytes)
        {
            throw new InvalidDataException("Kafka record is empty, a tombstone or exceeds MaxMessageBytes.");
        }
        GlobalTelemetryPayload payload = ReadPayload(value);
        IngestRejection rejection = _gate.Check(_settings.Policy, payload, receivedAt, out _);
        if (rejection != IngestRejection.None)
        {
            throw new InvalidDataException("Kafka record rejected by ingestion policy: " + IngestValidation.Tag(rejection));
        }
        _dimensions.Sanitize(payload);
        _measures.Sanitize(payload);
        return payload;
    }

    private GlobalTelemetryPayload ReadPayload(byte[] value)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(
                value,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (_settings.SourceMapping is not null)
            {
                return _settings.SourceMapping.Read(root, _settings.MaxMessageBytes);
            }
            return ParseCanonical(root);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Kafka record is not a valid telemetry JSON object.");
        }
    }

    private static GlobalTelemetryPayload ParseCanonical(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !HasValidIdentity(root) || !HasValidUtcTimestamp(root))
        {
            throw new InvalidDataException(
                "Kafka record requires an explicit nonzero eventId and UTC timestamp in the storage calendar.");
        }
        return root.Deserialize(TelemetryRequestJson.Payload)!;
    }

    private static bool HasValidIdentity(JsonElement root)
    {
        if (!root.TryGetProperty("eventId", out JsonElement identity))
        {
            return false;
        }
        if (identity.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        return identity.TryGetGuid(out Guid eventId) && eventId != Guid.Empty;
    }

    private static bool HasValidUtcTimestamp(JsonElement root)
    {
        if (!root.TryGetProperty("timestamp", out JsonElement time))
        {
            return false;
        }
        if (time.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        if (!time.TryGetDateTime(out DateTime timestamp) || timestamp.Year is < 1900 or > 2299)
        {
            return false;
        }
        ReadOnlySpan<byte> rawTime = JsonMarshal.GetRawUtf8Value(time);
        return rawTime[^2] == (byte)'Z';
    }
}
