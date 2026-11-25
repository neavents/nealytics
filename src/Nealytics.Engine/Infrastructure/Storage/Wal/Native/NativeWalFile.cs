namespace Nealytics.Engine.Infrastructure.Storage.Wal.Native;

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

internal sealed class NativeWalFile : IBatchWalFile, IValueTaskSource
{
    private enum WorkKind
    {
        None = 0,
        Flush = 1,
        CommitFlush = 2,
        Truncate = 3
    }

    private readonly object _sync = new object();
    private readonly TaskCompletionSource _exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    private INativeWalContext _context = null!;
    private ManualResetValueTaskSourceCore<byte> _completion;
    private WorkKind _work;
    private int _stagedBytes;
    private ExceptionDispatchInfo? _failure;
    private ExceptionDispatchInfo? _disposeFailure;
    private Task? _disposal;
    private bool _stopping;

    public NativeWalFile(INativeWalContext context)
        : this(PassExistingContext(context), preflight: false)
    {
    }

    public NativeWalFile(Func<INativeWalContext> createContext, bool preflight = true)
    {
        ArgumentNullException.ThrowIfNull(createContext);
        _completion.RunContinuationsAsynchronously = true;
        using ManualResetEventSlim ready = new ManualResetEventSlim(false);
        ExceptionDispatchInfo? startupFailure = null;

        Thread worker = new Thread(() =>
        {
            INativeWalContext? created = null;
            try
            {
                created = createContext();
                IsFileRegistered = created.IsFileRegistered;
                IsBufferRegistered = created.IsBufferRegistered;
                if (preflight)
                {
                    created.Flush();
                }
                _context = created;
            }
            catch (Exception error)
            {
                try
                {
                    created?.Dispose();
                }
                catch (Exception cleanupError)
                {
                    error = new AggregateException(error, cleanupError);
                }
                startupFailure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                ready.Set();
            }

            if (startupFailure is null)
            {
                RunCompletionLoop();
            }
        })
        {
            IsBackground = true,
            Name = "nealytics-wal-io"
        };

        worker.Start();
        ready.Wait();
        startupFailure?.Throw();
    }

    private static Func<INativeWalContext> PassExistingContext(INativeWalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return () => context;
    }

    public bool IsFileRegistered { get; private set; }

    public bool IsBufferRegistered { get; private set; }

    public ValueTask AppendAsync(ReadOnlyMemory<byte> record)
    {
        lock (_sync)
        {
            EnsureAvailable();
            try
            {
                _context.Append(record);
            }
            catch (Exception error)
            {
                _failure = ExceptionDispatchInfo.Capture(error);
                throw;
            }
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask WriteAndFlushAsync(IReadOnlyList<ReadOnlyMemory<byte>> segments, int totalBytes)
    {
        ArgumentNullException.ThrowIfNull(segments);
        lock (_sync)
        {
            EnsureAvailable();
            try
            {
                if (_context.TryGetStagingBuffer(totalBytes, out Span<byte> destination))
                {
                    int offset = 0;
                    for (int index = 0; index < segments.Count; index++)
                    {
                        ReadOnlySpan<byte> source = segments[index].Span;
                        source.CopyTo(destination.Slice(offset, source.Length));
                        offset += source.Length;
                    }
                    return QueueWorkLocked(WorkKind.CommitFlush, offset);
                }
                for (int index = 0; index < segments.Count; index++)
                {
                    _context.Append(segments[index]);
                }
                return QueueWorkLocked(WorkKind.Flush, 0);
            }
            catch (Exception error)
            {
                _failure = ExceptionDispatchInfo.Capture(error);
                throw;
            }
        }
    }

    public ValueTask FlushAsync()
    {
        lock (_sync)
        {
            EnsureAvailable();
            return QueueWorkLocked(WorkKind.Flush, 0);
        }
    }

    public ValueTask TruncateAsync()
    {
        lock (_sync)
        {
            EnsureAvailable();
            return QueueWorkLocked(WorkKind.Truncate, 0);
        }
    }

    private ValueTask QueueWorkLocked(WorkKind kind, int stagedBytes)
    {
        _completion.Reset();
        _work = kind;
        _stagedBytes = stagedBytes;
        short token = _completion.Version;
        Monitor.Pulse(_sync);
        return new ValueTask(this, token);
    }

    private void EnsureAvailable()
    {
        ObjectDisposedException.ThrowIf(_stopping, this);
        _failure?.Throw();
        if (_work != WorkKind.None)
        {
            throw new InvalidOperationException("A native WAL file operation is already in progress.");
        }
    }

    private void RunCompletionLoop()
    {
        try
        {
            while (true)
            {
                WorkKind work;
                int stagedBytes;
                lock (_sync)
                {
                    while (_work == WorkKind.None && !_stopping)
                    {
                        Monitor.Wait(_sync);
                    }
                    work = _work;
                    stagedBytes = _stagedBytes;
                }

                if (work == WorkKind.None)
                {
                    return;
                }

                CompleteWork(work, stagedBytes);
            }
        }
        finally
        {
            try
            {
                _context.Dispose();
            }
            catch (Exception error)
            {
                _disposeFailure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                _exited.TrySetResult();
            }
        }
    }

    private void CompleteWork(WorkKind work, int stagedBytes)
    {
        Exception? failure = null;
        try
        {
            switch (work)
            {
                case WorkKind.CommitFlush:
                    _context.CommitFlush(stagedBytes);
                    break;
                case WorkKind.Truncate:
                    _context.Truncate();
                    break;
                default:
                    _context.Flush();
                    break;
            }
        }
        catch (Exception error)
        {
            failure = error;
        }

        lock (_sync)
        {
            _work = WorkKind.None;
            _stagedBytes = 0;
            if (failure is not null)
            {
                _failure = ExceptionDispatchInfo.Capture(failure);
            }
        }

        if (failure is null)
        {
            _completion.SetResult(default);
        }
        else
        {
            _completion.SetException(failure);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposal is null)
            {
                _stopping = true;
                Monitor.Pulse(_sync);
                _disposal = DisposeCoreAsync();
            }
            return new ValueTask(_disposal);
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _exited.Task;
        _disposeFailure?.Throw();
    }

    void IValueTaskSource.GetResult(short token) => _completion.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _completion.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _completion.OnCompleted(continuation, state, token, flags);
}
