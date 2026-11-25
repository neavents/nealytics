using Nealytics.Engine.Infrastructure.Storage.Wal.Native;

namespace Nealytics.Engine.Tests.Unit;

public sealed class NativeWalFileTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlushAndTruncateReuseOneCompletionOwner(bool registered)
    {
        using TestContext context = new() { Registered = registered };
        await using NativeWalFile file = new(context);
        Assert.Equal(registered, file.IsFileRegistered);
        byte[] record = [1, 2, 3];
        await file.AppendAsync(record);
        record.AsSpan().Fill(9);
        for (int index = 0; index < 5; index++)
        {
            await file.FlushAsync();
            await file.TruncateAsync();
        }

        Assert.Equal([1, 2, 3], Assert.Single(context.Records));
        Assert.Equal(5, context.FlushCalls);
        Assert.Equal(5, context.TruncateCalls);
        int owner = Assert.Single(context.CompletionThreads.Distinct());
        Assert.NotEqual(Environment.CurrentManagedThreadId, owner);
        Assert.False(context.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchWriteAndFlushUsesStagedCommitWhenSupportedOrFallsBackToAppends(bool supportsStaging)
    {
        using TestContext context = new() { Registered = true, BufferRegistered = supportsStaging, SupportsStaging = supportsStaging };
        await using NativeWalFile file = new(context);
        Assert.Equal(supportsStaging, file.IsBufferRegistered);
        byte[] first = [1, 2];
        byte[] second = [3, 4, 5];
        await file.WriteAndFlushAsync([first, second], 5);

        if (supportsStaging)
        {
            Assert.Equal([1, 2, 3, 4, 5], Assert.Single(context.Records));
            Assert.Equal(1, context.CommitFlushCalls);
            Assert.Equal(0, context.AppendCalls);
            Assert.Equal(0, context.FlushCalls);
        }
        else
        {
            Assert.Equal(2, context.Records.Count);
            Assert.Equal([1, 2], context.Records[0]);
            Assert.Equal([3, 4, 5], context.Records[1]);
            Assert.Equal(2, context.AppendCalls);
            Assert.Equal(1, context.FlushCalls);
            Assert.Equal(0, context.CommitFlushCalls);
        }
    }

    [Fact]
    public async Task FactoryConstructorCreatesPreflightsRunsAndDisposesContextOnTheSameWorkerThread()
    {
        using TestContext context = new() { Registered = true, BufferRegistered = true, SupportsStaging = true };
        NativeWalFile file = new(() =>
        {
            context.RecordCreatorThread();
            return context;
        }, preflight: true);

        await file.WriteAndFlushAsync(["abc"u8.ToArray()], 3);
        await file.DisposeAsync();

        Assert.Equal(1, context.FlushCalls);
        Assert.Equal(1, context.CommitFlushCalls);
        Assert.Equal(1, context.DisposeCalls);
        int owner = Assert.Single(context.AllThreads.Distinct());
        Assert.NotEqual(Environment.CurrentManagedThreadId, owner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FactoryConstructorCleansUpCreatedContextOnPreflightFailure(bool failDispose)
    {
        using TestContext context = new()
        {
            FailingOperation = "flush",
            FailDisposeOnCleanup = failDispose
        };
        if (failDispose)
        {
            AggregateException aggregate = Assert.Throws<AggregateException>(
                () => new NativeWalFile(() => context, preflight: true));
            Assert.Same(context.Failure, aggregate.InnerExceptions[0]);
            Assert.Same(context.DisposeFailure, aggregate.InnerExceptions[1]);
        }
        else
        {
            IOException error = Assert.Throws<IOException>(
                () => new NativeWalFile(() => context, preflight: true));
            Assert.Same(context.Failure, error);
        }
        Assert.Equal(1, context.FlushCalls);
        Assert.Equal(1, context.DisposeCalls);
        Assert.Throws<ArgumentNullException>(() => new NativeWalFile((INativeWalContext)null!));
        Assert.Throws<ArgumentNullException>(() => new NativeWalFile((Func<INativeWalContext>)null!));
        IOException creationFailure = new("creation boom");
        Assert.Same(creationFailure, Assert.Throws<IOException>(() => new NativeWalFile(() => throw creationFailure)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileCannotBeChangedWhileItsCompletionIsOutstanding(bool truncate)
    {
        using TestContext context = new() { Gated = true };
        await using NativeWalFile file = new(context);
        Task operation = (truncate ? file.TruncateAsync() : file.FlushAsync()).AsTask();
        try
        {
            await context.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(operation.IsCompleted);
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => file.AppendAsync(new byte[1]).AsTask());
            Assert.Contains("operation is already in progress", error.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => file.FlushAsync().AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => file.TruncateAsync().AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => file.WriteAndFlushAsync([new byte[1]], 1).AsTask());
        }
        finally
        {
            context.Release.Set();
        }

        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        await file.AppendAsync(new byte[1]);
        Assert.Single(context.Records);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("batch-append")]
    [InlineData("flush")]
    [InlineData("truncate")]
    public async Task StorageFailureIsStickyAndNoLaterOperationReachesTheContext(string operation)
    {
        using TestContext context = new()
        {
            FailingOperation = operation == "batch-append" ? "append" : operation
        };
        await using NativeWalFile file = new(context);
        Task write = operation switch
        {
            "append" => CaptureAppendAsync(file),
            "batch-append" => CaptureWriteAndFlushAsync(file),
            "flush" => file.FlushAsync().AsTask(),
            _ => file.TruncateAsync().AsTask()
        };
        Assert.Same(context.Failure, await Assert.ThrowsAsync<IOException>(() => write));
        await Assert.ThrowsAsync<IOException>(() => file.AppendAsync(new byte[1]).AsTask());
        await Assert.ThrowsAsync<IOException>(() => file.FlushAsync().AsTask());
        await Assert.ThrowsAsync<IOException>(() => file.TruncateAsync().AsTask());
        await Assert.ThrowsAsync<IOException>(() => file.WriteAndFlushAsync([new byte[1]], 1).AsTask());
        Assert.Equal(1, context.AppendCalls + context.FlushCalls + context.TruncateCalls);
    }

    [Fact]
    public async Task DisposalWaitsForInFlightWorkAndClosesTheContextExactlyOnce()
    {
        using TestContext context = new() { Gated = true };
        NativeWalFile file = new(context);
        Task flush = file.FlushAsync().AsTask();
        await context.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task[] disposals = Enumerable.Range(0, 8).Select(_ => file.DisposeAsync().AsTask()).ToArray();
        try
        {
            Assert.All(disposals, disposal => Assert.Same(disposals[0], disposal));
            Assert.False(disposals[0].IsCompleted);
            Assert.False(context.Disposed);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => file.AppendAsync(new byte[1]).AsTask());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => file.FlushAsync().AsTask());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => file.TruncateAsync().AsTask());
        }
        finally
        {
            context.Release.Set();
        }

        await Task.WhenAll(disposals.Append(flush)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(context.Disposed);
        Assert.Equal(1, context.DisposeCalls);
    }

    [Fact]
    public async Task WorkQueuedImmediatelyBeforeDisposalIsNeverLostToACoalescedSignal()
    {
        for (int index = 0; index < 30; index++)
        {
            using TestContext context = new();
            NativeWalFile file = new(context);
            Task flush = file.FlushAsync().AsTask();
            Task disposal = file.DisposeAsync().AsTask();
            await Task.WhenAll(flush, disposal).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, context.FlushCalls);
            Assert.Equal(1, context.DisposeCalls);
        }
    }

    [Fact]
    public async Task IdleDisposalAndRepeatedDisposalHaveOneOutcome()
    {
        using TestContext context = new();
        NativeWalFile file = new(context);
        Task disposal = file.DisposeAsync().AsTask();
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(disposal, file.DisposeAsync().AsTask());
        Assert.Equal(1, context.DisposeCalls);
    }

    [Fact]
    public async Task DisposalFailureRemainsVisibleAndNewWorkIsRefused()
    {
        using TestContext context = new() { FailingOperation = "dispose" };
        NativeWalFile file = new(context);
        Task disposal = file.DisposeAsync().AsTask();
        Assert.Same(context.Failure, await Assert.ThrowsAsync<IOException>(() => disposal));
        Assert.Same(disposal, file.DisposeAsync().AsTask());
        Assert.Equal(1, context.DisposeCalls);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => file.FlushAsync().AsTask());
    }

    [Fact]
    public void ConstructorFailureClosesTheTransferredContext()
    {
        using TestContext context = new() { FailingOperation = "registration" };
        Assert.Same(context.Failure, Assert.Throws<IOException>(() => new NativeWalFile(context)));
        Assert.Equal(1, context.DisposeCalls);
    }

    [Fact]
    public async Task CompletionOwnerRunsOnDedicatedNamedBackgroundThread()
    {
        using TestContext context = new() { CaptureThreadObject = true };
        NativeWalFile file = new(context);
        try
        {
            await file.FlushAsync();
            Thread owner = context.LastThread!;
            Assert.True(owner.IsBackground);
            Assert.Equal("nealytics-wal-io", owner.Name);
            Assert.False(context.Disposed);
        }
        finally
        {
            await file.DisposeAsync();
        }
        Assert.Equal(1, context.DisposeCalls);

        Assert.Throws<ArgumentNullException>(() => file.WriteAndFlushAsync(null!, 0));

        // Verify pending ValueTask continuations run off the dedicated I/O worker thread.
        using TestContext gated = new() { Gated = true };
        await using NativeWalFile asyncContinuationFile = new(gated);
        ValueTask pending = asyncContinuationFile.FlushAsync();
        await gated.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        int continuationThread = 0;
        Task observe = Task.Run(async () =>
        {
            await pending.ConfigureAwait(false);
            continuationThread = Environment.CurrentManagedThreadId;
        });
        gated.Release.Set();
        await observe.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(Assert.Single(gated.CompletionThreads), continuationThread);
    }

    [Fact]
    public void UnsupportedHostsOrInvalidCapacityAreRejectedBeforeLoadingALibrary()
    {
        if (!NativeWalPlatform.IsSupported(OperatingSystem.IsLinux(), System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture))
        {
            Assert.Throws<PlatformNotSupportedException>(() => new LiburingWalContext("unused", 4096, 8));
        }
        else
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new LiburingWalContext("unused", 0, 8));
        }
    }

    private static async Task CaptureAppendAsync(NativeWalFile file)
    {
        await file.AppendAsync(new byte[1]);
    }

    private static async Task CaptureWriteAndFlushAsync(NativeWalFile file)
    {
        await file.WriteAndFlushAsync([new byte[1]], 1);
    }

    private sealed class TestContext : INativeWalContext
    {
        private readonly byte[] _staging = new byte[4096];
        private int _stagedLength;

        public IOException Failure { get; } = new("injected native failure");
        public IOException DisposeFailure { get; } = new("injected dispose failure");
        public string FailingOperation { get; init; } = string.Empty;
        public bool FailDisposeOnCleanup { get; init; }
        public bool Gated { get; init; }
        public bool Registered { get; init; }
        public bool BufferRegistered { get; init; }
        public bool SupportsStaging { get; init; }
        public bool CaptureThreadObject { get; init; }
        public Thread? LastThread { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public List<byte[]> Records { get; } = [];
        public List<int> CompletionThreads { get; } = [];
        public List<int> AllThreads { get; } = [];
        public int AppendCalls { get; private set; }
        public int CommitFlushCalls { get; private set; }
        public int FlushCalls { get; private set; }
        public int TruncateCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public bool Disposed { get; private set; }

        public bool IsFileRegistered
        {
            get
            {
                ThrowIfRequested("registration");
                return Registered;
            }
        }

        public bool IsBufferRegistered => BufferRegistered;

        public void RecordCreatorThread() => AllThreads.Add(Environment.CurrentManagedThreadId);

        public void Append(ReadOnlyMemory<byte> record)
        {
            AppendCalls++;
            ThrowIfRequested("append");
            Records.Add(record.ToArray());
        }

        public bool TryGetStagingBuffer(int requiredBytes, out Span<byte> buffer)
        {
            if (!SupportsStaging)
            {
                buffer = default;
                return false;
            }
            ThrowIfRequested("append");
            _stagedLength = requiredBytes;
            buffer = _staging.AsSpan(0, requiredBytes);
            return true;
        }

        public void CommitFlush(int stagedBytes)
        {
            CommitFlushCalls++;
            Records.Add(_staging.AsSpan(0, stagedBytes).ToArray());
            Complete("flush");
        }

        public void Flush()
        {
            FlushCalls++;
            Complete("flush");
        }

        public void Truncate()
        {
            TruncateCalls++;
            Complete("truncate");
        }

        private void Complete(string operation)
        {
            int threadId = Environment.CurrentManagedThreadId;
            CompletionThreads.Add(threadId);
            AllThreads.Add(threadId);
            if (CaptureThreadObject)
            {
                LastThread = Thread.CurrentThread;
            }
            Entered.TrySetResult();
            if (Gated)
            {
                Assert.True(Release.Wait(TimeSpan.FromSeconds(5)));
            }
            ThrowIfRequested(operation);
        }

        private void ThrowIfRequested(string operation)
        {
            if (FailingOperation == operation)
            {
                throw Failure;
            }
        }

        public void Dispose()
        {
            AllThreads.Add(Environment.CurrentManagedThreadId);
            if (!Disposed)
            {
                Disposed = true;
                DisposeCalls++;
                Release.Dispose();
                ThrowIfRequested("dispose");
                if (FailDisposeOnCleanup)
                {
                    throw DisposeFailure;
                }
            }
        }
    }
}
