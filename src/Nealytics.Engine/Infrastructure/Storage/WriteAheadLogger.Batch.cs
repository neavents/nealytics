namespace Nealytics.Engine.Infrastructure.Storage;

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage.Wal;

public sealed partial class WriteAheadLogger
{
    internal async Task<WalBatchAppendResult> AppendBatchAsync(
        IReadOnlyList<GlobalTelemetryPayload> payloads, CancellationToken cancellationToken, int startIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(payloads);
        ArgumentOutOfRangeException.ThrowIfNegative(startIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(startIndex, payloads.Count);
        cancellationToken.ThrowIfCancellationRequested();
        _operations.Enter();
        try
        {
            if (startIndex == payloads.Count)
            {
                return new WalBatchAppendResult(0, null);
            }
            _operations.ThrowIfFailed();
            PendingAppend? pending = null;
            WalBatchAppendResult result;
            WalRecordBuffer batchBuffer = _batchEncoders.Rent();
            try
            {
                result = EncodeBatch(payloads, startIndex, batchBuffer);
                if (result.Count > 0)
                {
                    pending = await EnqueueEncodedAsync(batchBuffer.WrittenMemory, result.Count, cancellationToken);
                }
            }
            finally
            {
                _batchEncoders.Return(batchBuffer);
            }
            if (pending is not null)
            {
                await pending.Completion.Task;
            }
            return result;
        }
        finally
        {
            _operations.Exit();
        }
    }

    private WalBatchAppendResult EncodeBatch(
        IReadOnlyList<GlobalTelemetryPayload> payloads, int startIndex, WalRecordBuffer batchBuffer)
    {
        int count = 0;
        ExceptionDispatchInfo? failure = null;
        WalRecordBuffer recordBuffer = _recordEncoders.Rent();
        try
        {
            while (count < payloads.Count - startIndex && count < _limits.FlushRecords)
            {
                GlobalTelemetryPayload payload = payloads[startIndex + count];
                ArgumentNullException.ThrowIfNull(payload);
                payload.WalRecordId = Guid.NewGuid();
                recordBuffer.Reset();
                WalRecordEncoding.Serialize(payload, recordBuffer);
                ReadOnlyMemory<byte> record = recordBuffer.WrittenMemory;
                if (record.Length > _limits.FlushBytes - batchBuffer.WrittenMemory.Length)
                {
                    break;
                }
                record.CopyTo(batchBuffer.GetMemory(record.Length));
                batchBuffer.Advance(record.Length);
                count++;
            }
        }
        catch (Exception error)
        {
            failure = ExceptionDispatchInfo.Capture(error);
        }
        finally
        {
            _recordEncoders.Return(recordBuffer);
        }
        return new WalBatchAppendResult(count, failure);
    }
}
