namespace Nealytics.Engine.Infrastructure.Storage;

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Storage.Wal;

public sealed partial class WriteAheadLogger : IAsyncDisposable
{
    private readonly string _logFilePath;
    private readonly WalDirectory _directory;
    private readonly string[] _recoveryPaths;
    private readonly IWalFile _file;
    private readonly WalLimits _limits;
    private readonly WalAdmission _admission;
    private readonly WalBacklogBudget _backlog;
    private long _persistedBytes;
    private long _persistedRecords;
    private long _sealedRecords;
    private int _hasSealedSegment;
    private readonly EncoderPool _recordEncoders;
    private readonly EncoderPool _batchEncoders;
    private readonly ArrayPool<byte> _recordPool;
    private readonly WalOperationGate _operations = new WalOperationGate();
    private readonly WalFlushStatistics _statistics = new WalFlushStatistics();
    private readonly WalSynchronization _synchronization;
    private readonly object _disposeSync = new object();
    private readonly Channel<PendingAppend> _pending;
    private readonly Task _flushLoop;
    private Task? _disposeTask;
    private long _uncommittedRecords;

    public WriteAheadLogger(IOptions<TelemetryEngineOptions> options)
        : this(options, file: null)
    {
    }

    public WriteAheadLogger(IOptions<TelemetryEngineOptions> options, ILogger<WriteAheadLogger> logger)
        : this(options)
    {
        try
        {
            LogFileSelection(logger, Selection.Backend, Selection.RegisteredFile, Selection.FallbackReason);
        }
        catch
        {
            DisposeAsync().GetAwaiter().GetResult();
            throw;
        }
    }

    internal WriteAheadLogger(
        IOptions<TelemetryEngineOptions> options,
        IWalFile? file,
        ArrayPool<byte>? recordPool = null,
        ArrayPool<byte>? serializationPool = null,
        WalSynchronization? synchronization = null,
        WalFileFactory? fileFactory = null,
        Action<string>? directorySynchronize = null,
        Func<string, WalDirectory.SegmentSize>? measureRecovery = null)
    {
        TelemetryEngineOptions engineOptions = options.Value;
        _limits = new WalLimits(engineOptions);
        WalFileFactory factory = fileFactory ?? new WalFileFactory(engineOptions);
        string directory = engineOptions.WriteAheadLogDirectory;
        _synchronization = synchronization ?? new WalSynchronization();
        _admission = new WalAdmission(_limits.PendingRecords, _limits.PendingBytes);
        int maxRetainedEncoders = Math.Min(Environment.ProcessorCount * 2, 32);
        _recordEncoders = new EncoderPool(_limits.RecordBytes, serializationPool, reserveForEncoding: true, maxRetainedEncoders);
        _batchEncoders = new EncoderPool(_limits.FlushBytes, serializationPool, reserveForEncoding: false, maxRetainedEncoders);
        _recordPool = recordPool ?? ArrayPool<byte>.Shared;
        IWalFile? ownedFile = file;
        WalDirectory? ownedDirectory = null;
        try
        {
            ownedDirectory = new WalDirectory(directory, directorySynchronize);
            _directory = ownedDirectory;
            _directory.SealActive();
            _recoveryPaths = _directory.RecoveryPaths();
            long recoveredBytes = 0;
            Func<string, WalDirectory.SegmentSize> measure = measureRecovery ?? WalDirectory.Measure;
            foreach (string path in _recoveryPaths)
            {
                WalDirectory.SegmentSize size = measure(path);
                recoveredBytes = checked(recoveredBytes + size.Bytes);
                if (size.Bytes > 0)
                {
                    _hasSealedSegment = 1;
                }
                _sealedRecords = checked(_sealedRecords + size.Records);
            }
            long byteCapacity = Math.Min(engineOptions.WalMaxBacklogBytes, engineOptions.DeliveryJournalMaxBytes / 2);
            long recordCapacity = Math.Min(engineOptions.DeliveryJournalMaxRecords, engineOptions.DeliveryJournalMaxBytes / 2048);
            _backlog = new WalBacklogBudget(byteCapacity, recoveredBytes, recordCapacity, _sealedRecords);
            _logFilePath = _directory.ActivePath;
            Selection = file is null
                ? factory.Create(_logFilePath, _limits)
                : new WalFileSelection(file, "injected", string.Empty, false);
            ownedFile = Selection.File;
            _file = ownedFile;
            _directory.Synchronize();
            _pending = Channel.CreateBounded<PendingAppend>(_limits.CreateChannelOptions());
            _flushLoop = Task.Run(RunFlushLoopAsync);
        }
        catch (Exception startupFailure)
        {
            try
            {
                if (ownedFile is not null)
                {
                    ownedFile.DisposeAsync().GetAwaiter().GetResult();
                }
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("WAL startup and file cleanup both failed.", startupFailure, cleanupFailure);
            }
            finally
            {
                using (ownedDirectory)
                using (_synchronization)
                using (_batchEncoders)
                {
                    _recordEncoders.Dispose();
                }
            }
            throw;
        }
    }

    internal WalFileSelection Selection { get; }

    [LoggerMessage(EventId = 9010, Level = LogLevel.Information,
        Message = "WAL file backend {Backend}; registered file {RegisteredFile}; startup fallback {FallbackReason}")]
    private static partial void LogFileSelection(ILogger logger, string backend, bool registeredFile, string fallbackReason);

    internal int PendingRecordCount => _admission.PendingRecords;
    internal int PendingByteCount => _admission.PendingBytes;

    public long RetainedWalBytes => _backlog.Bytes;

    public long UncommittedRecordCount => Interlocked.Read(ref _uncommittedRecords);

    internal long FlushGroupCount => _statistics.GroupCount;
    internal long FlushedRecordCount => _statistics.RecordCount;
    internal double AverageGroupSize => _statistics.AverageGroupSize;
    internal double AverageFlushMilliseconds => _statistics.AverageFlushMilliseconds;

    public async Task AcknowledgeCommitAsync(int committedCount)
    {
        if (committedCount <= 0)
        {
            return;
        }

        _operations.Enter();
        try
        {
            await _synchronization.File.WaitAsync();
            try
            {
                _operations.ThrowIfFailed();
                long remaining = Math.Max(0, Interlocked.Read(ref _uncommittedRecords) - committedCount);
                if (remaining == 0)
                {
                    await _file.TruncateAsync();
                    _backlog.Release(_persistedBytes, _persistedRecords);
                    _persistedBytes = 0;
                    _persistedRecords = 0;
                }
                Interlocked.Exchange(ref _uncommittedRecords, remaining);
            }
            catch (Exception error)
            {
                throw SignalFailure(error);
            }
            finally
            {
                _synchronization.File.Release();
            }
        }
        finally
        {
            _operations.Exit();
        }
    }

    internal async Task CheckpointDeliveryAsync(Action clearDelivery, bool requireEmptyActive = true)
    {
        _operations.Enter();
        try
        {
            await _synchronization.File.WaitAsync();
            try
            {
                _operations.ThrowIfFailed();
                if ((!requireEmptyActive || UncommittedRecordCount == 0) && !HasSealedSegment)
                {
                    clearDelivery();
                }
            }
            catch (Exception error)
            {
                throw SignalFailure(error);
            }
            finally
            {
                _synchronization.File.Release();
            }
        }
        finally
        {
            _operations.Exit();
        }
    }

    public async Task TruncateAsync()
    {
        _operations.Enter();
        try
        {
            await _synchronization.File.WaitAsync();
            try
            {
                _operations.ThrowIfFailed();
                await _file.TruncateAsync();
                _backlog.Release(_persistedBytes, _persistedRecords);
                _persistedBytes = 0;
                _persistedRecords = 0;
                Interlocked.Exchange(ref _uncommittedRecords, 0);
            }
            catch (Exception error)
            {
                throw SignalFailure(error);
            }
            finally
            {
                _synchronization.File.Release();
            }
        }
        finally
        {
            _operations.Exit();
        }
    }

    private Exception SignalFailure(Exception error)
    {
        Exception failure = _operations.Fail(error);
        _pending.Writer.TryComplete(failure);
        _admission.Close(failure);
        return failure;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Task idle = _operations.Stop();
        _admission.Close(new ObjectDisposedException(nameof(WriteAheadLogger)));
        _pending.Writer.TryComplete();
        try
        {
            await Task.WhenAll(_flushLoop, idle);
            await _file.DisposeAsync();
        }
        finally
        {
            using (_directory)
            using (_synchronization)
            using (_batchEncoders)
            {
                _recordEncoders.Dispose();
            }
        }
    }

    private sealed class EncoderPool : IDisposable
    {
        private const int MaxRetainedBufferBytes = 65_536;
        private readonly ConcurrentQueue<WalRecordBuffer> _items = new ConcurrentQueue<WalRecordBuffer>();
        private readonly int _limit;
        private readonly ArrayPool<byte>? _pool;
        private readonly bool _reserveForEncoding;
        private readonly int _maxRetained;
        private int _count;

        public EncoderPool(int limit, ArrayPool<byte>? pool, bool reserveForEncoding, int maxRetained)
        {
            _limit = limit;
            _pool = pool;
            _reserveForEncoding = reserveForEncoding;
            _maxRetained = maxRetained;
        }

        public WalRecordBuffer Rent()
        {
            if (_items.TryDequeue(out WalRecordBuffer? buffer))
            {
                Interlocked.Decrement(ref _count);
                buffer.Reset();
                return buffer;
            }
            return new WalRecordBuffer(_limit, _pool, _reserveForEncoding);
        }

        public void Return(WalRecordBuffer buffer)
        {
            if (buffer.Capacity > MaxRetainedBufferBytes)
            {
                buffer.Dispose();
                return;
            }
            if (Interlocked.Increment(ref _count) <= _maxRetained)
            {
                buffer.Reset();
                _items.Enqueue(buffer);
                return;
            }
            Interlocked.Decrement(ref _count);
            buffer.Dispose();
        }

        public void Dispose()
        {
            while (_items.TryDequeue(out WalRecordBuffer? buffer))
            {
                buffer.Dispose();
            }
            _count = 0;
        }
    }
}
