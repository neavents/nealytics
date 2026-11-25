using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Reflection;
using Nealytics.Engine.Infrastructure.Storage.Wal.Native;

namespace Nealytics.Engine.Tests.Unit;

public sealed class NativeWalContextTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "nealytics-native-context-" + Guid.NewGuid().ToString("N"));

    public NativeWalContextTests() => Directory.CreateDirectory(_directory);

    private string PathName => Path.Combine(_directory, "file.log");

    [Theory]
    [InlineData(true, Architecture.X64, true)]
    [InlineData(true, Architecture.Arm64, true)]
    [InlineData(true, Architecture.X86, false)]
    [InlineData(false, Architecture.X64, false)]
    [InlineData(false, Architecture.Arm64, false)]
    public void PlatformSelectionIsExplicit(bool linux, Architecture architecture, bool expected)
    {
        Assert.Equal(expected, NativeWalPlatform.IsSupported(linux, architecture));
        if (expected)
        {
            Assert.Same(NativeWalApi.Instance, NativeWalPlatform.ResolveApi(linux, architecture));
        }
        else
        {
            PlatformNotSupportedException error = Assert.Throws<PlatformNotSupportedException>(
                () => NativeWalPlatform.ResolveApi(linux, architecture));
            Assert.Contains("Linux x64 or ARM64", error.Message);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ContextOwnsItsHandleAndPassesOperationsThroughTheNativeBoundary(bool registered, bool bufferRegistered)
    {
        TestApi api = new() { Registered = registered, BufferRegistered = bufferRegistered };
        LiburingWalContext context = new(PathName, 4096, 8, api);
        Assert.Equal(registered, context.IsFileRegistered);
        Assert.Equal(bufferRegistered, context.IsBufferRegistered);
        Assert.Equal(4096U, api.Capacity);
        Assert.Equal(8U, api.Entries);
        Assert.True(api.File >= 0);
        context.Append(new byte[] { 1, 2, 3 });
        Assert.True(context.TryGetStagingBuffer(2, out Span<byte> staging));
        staging[0] = 4;
        staging[1] = 5;
        context.CommitFlush(2);
        context.Flush();
        context.Truncate();
        Assert.Equal([1, 2, 3], api.Record);
        Assert.Equal(1, api.AppendCalls);
        Assert.Equal(1, api.StagingCalls);
        Assert.Equal(1, api.CommitCalls);
        Assert.Equal(1, api.FlushCalls);
        Assert.Equal(1, api.TruncateCalls);
        context.Dispose();
        context.Dispose();
        Assert.Equal(1, api.DestroyCalls);
        Assert.Equal((nint)42, api.DestroyedHandle);
        Assert.Throws<ObjectDisposedException>(() => context.Append(new byte[1]));
        Assert.Throws<ObjectDisposedException>(() => context.TryGetStagingBuffer(1, out _));
        Assert.Throws<ObjectDisposedException>(() => context.CommitFlush(1));
        Assert.Throws<ObjectDisposedException>(() => context.Flush());
        Assert.Throws<ObjectDisposedException>(() => context.Truncate());
        using FileStream exclusive = new(PathName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(-1, 8)]
    [InlineData(4096, 7)]
    [InlineData(4096, 4097)]
    public void InvalidLimitsAreRejectedBeforeNativeAllocationOrFileCreation(int capacity, int entries)
    {
        TestApi api = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => new LiburingWalContext(PathName, capacity, entries, api));
        Assert.False(File.Exists(PathName));
        Assert.Equal(0, api.CreateCalls);
    }

    [Fact]
    public void MissingApisAndIncompatibleAbisAreRefusedBeforeOpeningTheFile()
    {
        Assert.Throws<ArgumentNullException>(() => new LiburingWalContext(PathName, 4096, 8, null!));
        TestApi api = new() { Version = 1 };
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => new LiburingWalContext(PathName, 4096, 8, api));
        Assert.Contains("ABI", error.Message);
        Assert.False(File.Exists(PathName));
        Assert.Equal(0, api.CreateCalls);
    }

    [Theory]
    [InlineData("create-status", false)]
    [InlineData("create-throw", false)]
    [InlineData("registration", true)]
    public void ConstructorFailuresReleaseEveryAcquiredResource(string operation, bool createdHandle)
    {
        TestApi api = new() { FailureOperation = operation };
        IOException error = Assert.ThrowsAny<IOException>(() => new LiburingWalContext(PathName, 4096, 8, api));
        Assert.Equal(createdHandle ? 1 : 0, api.DestroyCalls);
        if (operation != "create-status")
        {
            Assert.Same(api.Failure, error);
        }
        else
        {
            Assert.Equal("Native WAL create failed with errno 28.", error.Message);
            Assert.Equal(28, Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode);
        }
        using FileStream exclusive = new(PathName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AReportedSuccessCannotReturnAnInvalidNativeHandle(int handle)
    {
        TestApi api = new() { CreatedHandle = handle };
        IOException error = Assert.ThrowsAny<IOException>(() => new LiburingWalContext(PathName, 4096, 8, api));
        Assert.Contains("invalid handle", error.Message);
        Assert.Equal(0, api.DestroyCalls);
        using FileStream exclusive = new(PathName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData("append", "append")]
    [InlineData("staging", "append")]
    [InlineData("commit", "flush")]
    [InlineData("flush", "flush")]
    [InlineData("truncate", "truncate")]
    public void NegativeNativeStatusesAreReportedWithTheOperationAndErrno(string call, string expectedOperation)
    {
        TestApi api = new() { FailureOperation = expectedOperation };
        using LiburingWalContext context = new(PathName, 4096, 8, api);
        NativeWalException error = Assert.Throws<NativeWalException>(() =>
        {
            switch (call)
            {
                case "append": context.Append(new byte[1]); break;
                case "staging": context.TryGetStagingBuffer(1, out _); break;
                case "commit": context.CommitFlush(1); break;
                case "flush": context.Flush(); break;
                default: context.Truncate(); break;
            }
        });
        Assert.Equal("Native WAL " + expectedOperation + " failed with errno 28.", error.Message);
        Assert.Equal(28, error.ErrorCode);
        Assert.Equal(expectedOperation, error.Operation);
        Assert.Equal(28, Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode);
    }

    [Fact]
    public void UnresolvedKernelOwnershipIsReportedDuringDisposalAndTheFileHandleIsClosed()
    {
        TestApi api = new() { DestroyStatus = -16 };
        LiburingWalContext context = new(PathName, 4096, 8, api);
        NativeWalException error = Assert.Throws<NativeWalException>(() => context.Dispose());
        Assert.Contains("process restart required", error.Message);
        Assert.Equal(16, Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode);
        Assert.Equal(1, api.DestroyCalls);
        context.Dispose();
        Assert.Equal(1, api.DestroyCalls);
        using FileStream exclusive = new(PathName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-16, false)]
    public void SafeHandleReleaseReportsWhetherTheNativeContextWasFreed(int status, bool expected)
    {
        TestApi api = new() { DestroyStatus = status };
        using NativeWalHandle handle = new(42, api);
        try
        {
            // Exercise the protected SafeHandle contract while keeping the implementation sealed.
            MethodInfo release = typeof(NativeWalHandle).GetMethod("ReleaseHandle", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Equal(expected, release.Invoke(handle, null));
            Assert.Equal(status, handle.CloseStatus);
            Assert.Equal(1, api.DestroyCalls);
            Assert.Equal((nint)42, api.DestroyedHandle);
        }
        finally
        {
            handle.SetHandleAsInvalid();
        }
    }

    [Fact]
    public void StagingBufferReturnsFalseWhenNativePointerIsZeroAndRejectsNegativeInputs()
    {
        TestApi api = new() { NullStagingPointer = true };
        using LiburingWalContext context = new(PathName, 4096, 8, api);
        Assert.Throws<ArgumentOutOfRangeException>(() => context.TryGetStagingBuffer(-1, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => context.CommitFlush(-1));
        Assert.False(context.TryGetStagingBuffer(4, out Span<byte> buffer));
        Assert.Equal(0, buffer.Length);
    }

    public void Dispose() => Directory.Delete(_directory, true);

    private sealed class TestApi : INativeWalApi, IDisposable
    {
        private readonly byte[] _stagingBuffer = new byte[4096];
        private readonly GCHandle _stagingPin;

        public TestApi() => _stagingPin = GCHandle.Alloc(_stagingBuffer, GCHandleType.Pinned);
        public uint Version { get; init; } = 2;
        public int CreatedHandle { get; init; } = 42;
        public bool Registered { get; init; }
        public bool BufferRegistered { get; init; }
        public bool NullStagingPointer { get; init; }
        public string FailureOperation { get; init; } = string.Empty;
        public IOException Failure { get; } = new("injected native API exception");
        public int DestroyStatus { get; init; }
        public int CreateCalls { get; private set; }
        public int DestroyCalls { get; private set; }
        public int AppendCalls { get; private set; }
        public int StagingCalls { get; private set; }
        public int CommitCalls { get; private set; }
        public int FlushCalls { get; private set; }
        public int TruncateCalls { get; private set; }
        public int File { get; private set; }
        public uint Entries { get; private set; }
        public nuint Capacity { get; private set; }
        public nint DestroyedHandle { get; private set; }
        public byte[] Record { get; private set; } = [];

        public uint AbiVersion() => Version;

        public int Create(int file, uint entries, nuint capacity, out nint context)
        {
            CreateCalls++;
            File = file;
            Entries = entries;
            Capacity = capacity;
            context = FailureOperation == "create-status" ? 0 : CreatedHandle;
            if (FailureOperation == "create-throw")
            {
                throw Failure;
            }
            return FailureOperation == "create-status" ? -28 : 0;
        }

        public int Append(NativeWalHandle context, ReadOnlyMemory<byte> record)
        {
            Assert.False(context.IsInvalid);
            AppendCalls++;
            Record = record.ToArray();
            return FailureOperation == "append" ? -28 : 0;
        }

        public int StagingBuffer(NativeWalHandle context, nuint required, out nint buffer)
        {
            Assert.False(context.IsInvalid);
            StagingCalls++;
            buffer = NullStagingPointer ? 0 : _stagingPin.AddrOfPinnedObject();
            return FailureOperation == "append" ? -28 : 0;
        }

        public int Commit(NativeWalHandle context, nuint addedLength)
        {
            Assert.False(context.IsInvalid);
            CommitCalls++;
            return FailureOperation == "flush" ? -28 : 0;
        }

        public int Flush(NativeWalHandle context)
        {
            Assert.False(context.IsInvalid);
            FlushCalls++;
            return FailureOperation == "flush" ? -28 : 0;
        }

        public int Truncate(NativeWalHandle context)
        {
            Assert.False(context.IsInvalid);
            TruncateCalls++;
            return FailureOperation == "truncate" ? -28 : 0;
        }

        public int RegisteredFile(NativeWalHandle context)
        {
            Assert.False(context.IsInvalid);
            if (FailureOperation == "registration")
            {
                throw Failure;
            }
            return Registered ? 1 : 0;
        }

        public int RegisteredBuffer(NativeWalHandle context)
        {
            Assert.False(context.IsInvalid);
            return BufferRegistered ? 1 : 0;
        }

        public int Destroy(nint context)
        {
            DestroyCalls++;
            DestroyedHandle = context;
            return DestroyStatus;
        }

        public void Dispose()
        {
            if (_stagingPin.IsAllocated)
            {
                _stagingPin.Free();
            }
        }
    }
}
