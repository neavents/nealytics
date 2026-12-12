namespace Nealytics.Engine.Features.ImportNdjson;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Features.SourceMapping;

internal sealed record NdjsonRecord(
    GlobalTelemetryPayload? Payload, long WireBytes, string? Error,
    byte[]? RawBytes = null, long RawWireBytes = 0);

internal static class NdjsonRecordReader
{
    internal static async IAsyncEnumerable<NdjsonRecord> ReadAsync(
        PipeReader reader, int lineLimit, [EnumeratorCancellation] CancellationToken cancellationToken,
        ArrayPool<byte>? bufferPool = null, SourceRecordMapping? mapping = null, bool retainRawBytes = false)
    {
        ArrayPool<byte> pool = bufferPool ?? ArrayPool<byte>.Shared;
        byte[]? partial = null;
        int partialLength = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadResult result = await reader.ReadAsync(cancellationToken);
                if (result.IsCanceled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                ReadOnlySequence<byte> buffer = result.Buffer;
                if (buffer.IsEmpty && result.IsCompleted && partialLength == 0)
                {
                    yield break;
                }
                SequencePosition? newline = buffer.PositionOf((byte)'\n');
                ReadOnlySequence<byte> line = newline is null ? buffer : buffer.Slice(0, newline.Value);
                if (line.Length > lineLimit - partialLength)
                {
                    reader.AdvanceTo(buffer.End);
                    yield return new(null, 0, "line_too_large");
                    yield break;
                }
                if (newline is null && !result.IsCompleted)
                {
                    if (!line.IsEmpty)
                    {
                        partial ??= pool.Rent(lineLimit);
                        line.CopyTo(partial.AsSpan(partialLength));
                        partialLength += (int)line.Length;
                    }
                    reader.AdvanceTo(buffer.End);
                    continue;
                }
                long bytes = partialLength + line.Length + (newline is null ? 0 : 1);
                if (partialLength != 0 && !line.IsEmpty)
                {
                    line.CopyTo(partial!.AsSpan(partialLength));
                }
                ReadOnlySequence<byte> recordBytes = partialLength == 0
                    ? line
                    : new ReadOnlySequence<byte>(partial.AsMemory(0, partialLength + (int)line.Length));
                NdjsonRecord record = Parse(recordBytes, bytes, mapping, lineLimit, retainRawBytes);
                partialLength = 0;
                reader.AdvanceTo(newline is null ? buffer.End : buffer.GetPosition(1, newline.Value));
                yield return record;
                if (record.Error is not null && !retainRawBytes)
                {
                    yield break;
                }
            }
        }
        finally
        {
            try
            {
                await reader.CompleteAsync();
            }
            finally
            {
                if (partial is not null)
                {
                    pool.Return(partial, clearArray: true);
                }
            }
        }
    }

    private static NdjsonRecord Parse(
        ReadOnlySequence<byte> line, long bytes, SourceRecordMapping? mapping, int lineLimit, bool retainRawBytes)
    {
        byte[]? raw = retainRawBytes ? line.ToArray() : null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(
                line,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (mapping is not null)
            {
                return new(mapping.Read(root, lineLimit), bytes, null, raw, bytes);
            }
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Failure("invalid_record", raw, bytes);
            }
            if (!root.TryGetProperty("eventId", out JsonElement identity) || identity.ValueKind != JsonValueKind.String
                || !identity.TryGetGuid(out Guid eventId) || eventId == Guid.Empty)
            {
                return Failure("explicit_event_id_required", raw, bytes);
            }
            if (!root.TryGetProperty("timestamp", out JsonElement time) || time.ValueKind != JsonValueKind.String
                || !time.TryGetDateTime(out DateTime timestamp) || timestamp.Kind != DateTimeKind.Utc)
            {
                return Failure("explicit_utc_timestamp_required", raw, bytes);
            }
            if (timestamp.Year is < 1900 or > 2299)
            {
                return Failure("timestamp_out_of_range", raw, bytes);
            }
            GlobalTelemetryPayload? payload = root.Deserialize(TelemetryRequestJson.Payload);
            return new(payload, bytes, null, raw, bytes);
        }
        catch (JsonException)
        {
            return Failure("invalid_json", raw, bytes);
        }
        catch (InvalidDataException)
        {
            return Failure("invalid_mapping", raw, bytes);
        }
    }

    private static NdjsonRecord Failure(string error, byte[]? raw, long bytes) =>
        new(null, 0, error, raw, bytes);
}
