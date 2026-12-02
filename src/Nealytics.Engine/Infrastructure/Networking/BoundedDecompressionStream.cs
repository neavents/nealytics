namespace Nealytics.Engine.Infrastructure.Networking;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using ZstdSharp;

internal sealed class DecompressionLimitException(string message) : Exception(message);

internal sealed class BoundedDecompressionStream : Stream
{
    public const int RatioGraceBytes = 65_536;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private readonly CountingReadStream _counting;
    private readonly Stream _decoder;
    private readonly long _maxDecompressedBytes;
    private readonly int _maxDecompressionRatio;
    private long _decompressedBytesRead;
    private uint _crc32State = 0xFFFF_FFFFu;
    private bool _disposed;

    public BoundedDecompressionStream(
        Stream compressedSource,
        string compression,
        long maxDecompressedBytes,
        int maxDecompressionRatio)
    {
        ArgumentNullException.ThrowIfNull(compressedSource);
        if (maxDecompressedBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDecompressedBytes));
        }
        if (maxDecompressionRatio < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDecompressionRatio));
        }
        _counting = new CountingReadStream(compressedSource);
        _maxDecompressedBytes = maxDecompressedBytes;
        _maxDecompressionRatio = maxDecompressionRatio;
        try
        {
            _decoder = compression switch
            {
                "gzip" => new GZipStream(_counting, CompressionMode.Decompress, leaveOpen: false),
                "zstd" => new DecompressionStream(_counting),
                _ => throw new ArgumentOutOfRangeException(nameof(compression)),
            };
        }
        catch (Exception exception) when (exception is not ArgumentOutOfRangeException)
        {
            _counting.Dispose();
            throw new InvalidDataException("invalid_compressed_stream", exception);
        }
    }

    public long CompressedBytesRead => _counting.BytesRead;
    public long DecompressedBytesRead => _decompressedBytesRead;
    public uint DecompressedCrc32 => _crc32State ^ 0xFFFF_FFFFu;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => _decompressedBytesRead;
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            int read = _decoder.Read(buffer, offset, count);
            EnforceBudget(buffer.AsSpan(offset, read));
            return read;
        }
        catch (ZstdException exception)
        {
            throw new InvalidDataException("invalid_compressed_stream", exception);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            int read = await _decoder.ReadAsync(buffer, cancellationToken);
            EnforceBudget(buffer.Span.Slice(0, read));
            return read;
        }
        catch (ZstdException exception)
        {
            throw new InvalidDataException("invalid_compressed_stream", exception);
        }
    }

    private void EnforceBudget(ReadOnlySpan<byte> decompressed)
    {
        if (decompressed.IsEmpty)
        {
            return;
        }
        _decompressedBytesRead += decompressed.Length;
        if (_decompressedBytesRead > _maxDecompressedBytes)
        {
            throw new DecompressionLimitException("decompression_limit_exceeded");
        }
        long consumedCompressed = Math.Max(1L, _counting.BytesRead);
        if (_decompressedBytesRead > RatioGraceBytes
            && _decompressedBytesRead > consumedCompressed * _maxDecompressionRatio)
        {
            throw new DecompressionLimitException("decompression_limit_exceeded");
        }
        uint crc = _crc32State;
        for (int i = 0; i < decompressed.Length; i++)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ decompressed[i]) & 0xFF];
        }
        _crc32State = crc;
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? (0xEDB8_8320u ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _decoder.Dispose();
            _counting.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            await _decoder.DisposeAsync();
            await _counting.DisposeAsync();
        }
        await base.DisposeAsync();
    }

    private sealed class CountingReadStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => BytesRead;
            set => throw new NotSupportedException();
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            if (read > 0)
            {
                BytesRead += read;
            }
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken);
            if (read > 0)
            {
                BytesRead += read;
            }
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

internal static class CompressedStreamPump
{
    private const int CopyBufferBytes = 16_384;
    private const long PauseThreshold = 65_536;
    private const long ResumeThreshold = 32_768;

    public static async Task<T> RunAsync<T>(
        ReadOnlyMemory<byte> compressedBytes,
        string compression,
        long maxDecompressedBytes,
        int maxDecompressionRatio,
        Func<PipeReader, Task<T>> consumer,
        CancellationToken cancellationToken)
    {
        if (compression == "gzip" && compressedBytes.Length < 20)
        {
            throw new InvalidDataException("invalid_compressed_stream");
        }
        if (compression == "zstd" && compressedBytes.Length < 9)
        {
            throw new InvalidDataException("invalid_compressed_stream");
        }

        Pipe pipe = new(new PipeOptions(
            pauseWriterThreshold: PauseThreshold,
            resumeWriterThreshold: ResumeThreshold,
            useSynchronizationContext: false));
        Task<T> consumerTask = consumer(pipe.Reader);
        Exception? pumpFailure = null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            using MemoryStream compressedStream = new(compressedBytes.ToArray(), writable: false);
            await using BoundedDecompressionStream decompressor = new(
                compressedStream, compression, maxDecompressedBytes, maxDecompressionRatio);
            bool reachedEof = false;
            while (true)
            {
                int read = await decompressor.ReadAsync(buffer.AsMemory(0, CopyBufferBytes), cancellationToken);
                if (read == 0)
                {
                    reachedEof = true;
                    break;
                }
                Memory<byte> destination = pipe.Writer.GetMemory(read);
                buffer.AsSpan(0, read).CopyTo(destination.Span);
                pipe.Writer.Advance(read);
                FlushResult flush = await pipe.Writer.FlushAsync(cancellationToken);
                if (flush.IsCompleted)
                {
                    break;
                }
            }
            if (reachedEof && compression == "gzip")
            {
                ValidateGzipTrailer(compressedBytes.Span, decompressor.DecompressedBytesRead, decompressor.DecompressedCrc32);
            }
            await pipe.Writer.CompleteAsync();
        }
        catch (DecompressionLimitException exception)
        {
            pumpFailure = exception;
            await pipe.Writer.CompleteAsync(exception);
        }
        catch (InvalidDataException exception)
        {
            InvalidDataException normalized = new("invalid_compressed_stream", exception);
            pumpFailure = normalized;
            await pipe.Writer.CompleteAsync(normalized);
        }
        catch (Exception exception)
        {
            pumpFailure = exception;
            await pipe.Writer.CompleteAsync(exception);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (pumpFailure is not null)
        {
            try
            {
                _ = await consumerTask;
            }
            catch
            {
            }
            if (pumpFailure is DecompressionLimitException || pumpFailure is OperationCanceledException)
            {
                throw pumpFailure;
            }
            throw new InvalidDataException("invalid_compressed_stream", pumpFailure);
        }
        return await consumerTask;
    }

    private static void ValidateGzipTrailer(ReadOnlySpan<byte> compressed, long decompressedBytes, uint computedCrc)
    {
        if (compressed.Length < 20 || compressed[0] != 0x1F || compressed[1] != 0x8B || compressed[2] != 0x08)
        {
            throw new InvalidDataException("invalid_compressed_stream");
        }
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(compressed.Slice(compressed.Length - 8, 4));
        uint expectedSize = BinaryPrimitives.ReadUInt32LittleEndian(compressed.Slice(compressed.Length - 4, 4));
        if (expectedSize > (uint)decompressedBytes)
        {
            throw new InvalidDataException("invalid_compressed_stream");
        }
        ReadOnlySpan<byte> gzipSignature = [0x1F, 0x8B, 0x08];
        if (compressed.Length <= 10 || compressed.Slice(10).IndexOf(gzipSignature) < 0)
        {
            if (expectedSize != (uint)decompressedBytes || expectedCrc != computedCrc)
            {
                throw new InvalidDataException("invalid_compressed_stream");
            }
        }
    }
}
