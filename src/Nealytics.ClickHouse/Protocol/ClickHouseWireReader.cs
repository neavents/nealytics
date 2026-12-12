namespace Nealytics.ClickHouse.Protocol;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse.Compression;
using Nealytics.ClickHouse.Exceptions;

internal sealed class ClickHouseWireReader : IDisposable
{
    private readonly Stream _stream;
    private byte[] _rawBuffer;
    private int _rawPos;
    private int _rawLen;

    private bool _compressedMode;
    private byte[]? _frameBuffer;
    private int _framePos;
    private int _frameLen;

    public ClickHouseWireReader(Stream stream, int bufferSize = 65_536)
    {
        _stream = stream;
        _rawBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(4_096, bufferSize));
    }

    public void EnterCompressedBlock()
    {
        _compressedMode = true;
    }

    public void ExitCompressedBlock()
    {
        _compressedMode = false;
        if (_frameBuffer is not null)
        {
            ArrayPool<byte>.Shared.Return(_frameBuffer);
            _frameBuffer = null;
        }
        _framePos = 0;
        _frameLen = 0;
    }

    public async ValueTask<byte> ReadByteAsync(CancellationToken cancellationToken)
    {
        if (TryGetAvailableSpan(1, out Span<byte> buf, out int pos))
        {
            byte b = buf[pos];
            AdvanceActive(1);
            return b;
        }

        await EnsureBytesAsync(1, cancellationToken).ConfigureAwait(false);
        byte val = ActiveBuffer()[ActivePos()];
        AdvanceActive(1);
        return val;
    }

    public async ValueTask<ulong> ReadVarUIntAsync(CancellationToken cancellationToken)
    {
        ulong result = 0;
        int shift = 0;
        for (int i = 0; i < 10; i++)
        {
            byte b = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
        }

        throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, "Malformed LEB128 VarUInt on wire.");
    }

    public async ValueTask<int> ReadStringLengthAsync(CancellationToken cancellationToken)
    {
        ulong rawLen = await ReadVarUIntAsync(cancellationToken).ConfigureAwait(false);
        if (rawLen > int.MaxValue)
        {
            throw new ClickHouseException(ClickHouseErrorCodes.ProtocolError, $"ClickHouse string length {rawLen} exceeds Int32 range.");
        }
        return (int)rawLen;
    }

    public async ValueTask<string> ReadStringAsync(CancellationToken cancellationToken)
    {
        int len = await ReadStringLengthAsync(cancellationToken).ConfigureAwait(false);
        if (len == 0)
        {
            return string.Empty;
        }

        if (TryGetAvailableSpan(len, out Span<byte> buf, out int pos))
        {
            string fast = Encoding.UTF8.GetString(buf.Slice(pos, len));
            AdvanceActive(len);
            return fast;
        }

        byte[] scratch = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            await ReadBytesAsync(scratch.AsMemory(0, len), cancellationToken).ConfigureAwait(false);
            return Encoding.UTF8.GetString(scratch.AsSpan(0, len));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public async ValueTask ReadBytesAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < destination.Length)
        {
            if (ActiveAvailable() == 0)
            {
                await FillAsync(cancellationToken).ConfigureAwait(false);
            }

            int toCopy = Math.Min(destination.Length - offset, ActiveAvailable());
            ActiveBuffer().AsSpan(ActivePos(), toCopy).CopyTo(destination.Span.Slice(offset));
            AdvanceActive(toCopy);
            offset += toCopy;
        }
    }

    public async ValueTask<int> ReadInt32LEAsync(CancellationToken cancellationToken)
    {
        if (TryGetAvailableSpan(4, out Span<byte> buf, out int pos))
        {
            int fast = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(pos, 4));
            AdvanceActive(4);
            return fast;
        }

        byte[] tmp = ArrayPool<byte>.Shared.Rent(4);
        try
        {
            await ReadBytesAsync(tmp.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
            return BinaryPrimitives.ReadInt32LittleEndian(tmp.AsSpan(0, 4));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    public async ValueTask<long> ReadInt64LEAsync(CancellationToken cancellationToken)
    {
        if (TryGetAvailableSpan(8, out Span<byte> buf, out int pos))
        {
            long fast = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(pos, 8));
            AdvanceActive(8);
            return fast;
        }

        byte[] tmp = ArrayPool<byte>.Shared.Rent(8);
        try
        {
            await ReadBytesAsync(tmp.AsMemory(0, 8), cancellationToken).ConfigureAwait(false);
            return BinaryPrimitives.ReadInt64LittleEndian(tmp.AsSpan(0, 8));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetAvailableSpan(int needed, out Span<byte> buffer, out int pos)
    {
        if (_compressedMode)
        {
            if (_frameBuffer is not null && _frameLen - _framePos >= needed)
            {
                buffer = _frameBuffer;
                pos = _framePos;
                return true;
            }
            buffer = default;
            pos = 0;
            return false;
        }

        if (_rawLen - _rawPos >= needed)
        {
            buffer = _rawBuffer;
            pos = _rawPos;
            return true;
        }
        buffer = default;
        pos = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte[] ActiveBuffer() => _compressedMode ? _frameBuffer! : _rawBuffer;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ActivePos() => _compressedMode ? _framePos : _rawPos;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ActiveAvailable() => _compressedMode
        ? (_frameBuffer is null ? 0 : _frameLen - _framePos)
        : (_rawLen - _rawPos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AdvanceActive(int count)
    {
        if (_compressedMode)
        {
            _framePos += count;
        }
        else
        {
            _rawPos += count;
        }
    }

    private async ValueTask EnsureBytesAsync(int needed, CancellationToken cancellationToken)
    {
        while (ActiveAvailable() < needed)
        {
            await FillAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask FillAsync(CancellationToken cancellationToken)
    {
        if (!_compressedMode)
        {
            int read = await _stream.ReadAsync(_rawBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.ConnectionClosed,
                    "ClickHouse server closed the connection unexpectedly.");
            }
            _rawPos = 0;
            _rawLen = read;
            return;
        }

        if (_frameBuffer is not null)
        {
            ArrayPool<byte>.Shared.Return(_frameBuffer);
            _frameBuffer = null;
        }
        _framePos = 0;
        _frameLen = 0;

        RawBufferedStream rawReader = new(_stream, _rawBuffer, _rawPos, _rawLen);
        (byte[] Buffer, int Length) decoded = await ClickHouseCompressedFrame.ReadFrameAsync(rawReader, cancellationToken).ConfigureAwait(false);
        _rawPos = rawReader.RawPos;
        _rawLen = rawReader.RawLen;
        _frameBuffer = decoded.Buffer;
        _frameLen = decoded.Length;
    }

    public void Dispose()
    {
        ExitCompressedBlock();
        byte[]? buf = _rawBuffer;
        if (buf is not null && buf.Length > 0)
        {
            _rawBuffer = Array.Empty<byte>();
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private sealed class RawBufferedStream : Stream
    {
        private readonly Stream _inner;
        private readonly byte[] _buf;
        private int _pos;
        private int _len;

        public RawBufferedStream(Stream inner, byte[] buf, int pos, int len)
        {
            _inner = inner;
            _buf = buf;
            _pos = pos;
            _len = len;
        }

        public int RawPos => _pos;
        public int RawLen => _len;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos < _len)
            {
                int avail = Math.Min(buffer.Length, _len - _pos);
                _buf.AsSpan(_pos, avail).CopyTo(buffer.Span);
                _pos += avail;
                return avail;
            }
            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }
}
