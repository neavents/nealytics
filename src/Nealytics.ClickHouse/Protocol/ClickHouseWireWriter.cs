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

internal sealed class ClickHouseWireWriter : IDisposable
{
    private byte[] _buffer;
    private int _position;

    public ClickHouseWireWriter(int initialCapacity = 65_536)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(4_096, initialCapacity));
    }

    public int WrittenCount => _position;

    public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _position);

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _position);

    public void Reset() => _position = 0;

    private void EnsureCapacity(int additionalBytes)
    {
        if (_position + additionalBytes <= _buffer.Length)
        {
            return;
        }

        int targetSize = Math.Max(_buffer.Length * 2, _position + additionalBytes);
        byte[] grown = ArrayPool<byte>.Shared.Rent(targetSize);
        _buffer.AsSpan(0, _position).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = grown;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteByte(byte value)
    {
        EnsureCapacity(1);
        _buffer[_position++] = value;
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return;
        }
        EnsureCapacity(bytes.Length);
        bytes.CopyTo(_buffer.AsSpan(_position));
        _position += bytes.Length;
    }

    public Span<byte> GetSpan(int sizeHint)
    {
        EnsureCapacity(Math.Max(1, sizeHint));
        return _buffer.AsSpan(_position);
    }

    public void Advance(int count) => _position += count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteVarUInt(ulong value)
    {
        EnsureCapacity(10);
        int pos = _position;
        byte[] buf = _buffer;
        while (value >= 0x80UL)
        {
            buf[pos++] = (byte)(value | 0x80UL);
            value >>= 7;
        }
        buf[pos++] = (byte)value;
        _position = pos;
    }

    public void WriteString(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            WriteVarUInt(0);
            return;
        }

        int maxByteCount = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxByteCount < 128)
        {
            EnsureCapacity(1 + maxByteCount);
            int actualBytes = Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_position + 1));
            _buffer[_position] = (byte)actualBytes;
            _position += 1 + actualBytes;
            return;
        }

        int utf8Length = Encoding.UTF8.GetByteCount(value);
        WriteVarUInt((ulong)utf8Length);
        EnsureCapacity(utf8Length);
        int encoded = Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_position));
        _position += encoded;
    }

    public void WriteUtf8String(ReadOnlySpan<byte> utf8Bytes)
    {
        WriteVarUInt((ulong)utf8Bytes.Length);
        WriteBytes(utf8Bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt16LE(ushort value)
    {
        EnsureCapacity(2);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_position, 2), value);
        _position += 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt32LE(int value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt32LE(uint value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt64LE(long value)
    {
        EnsureCapacity(8);
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_position, 8), value);
        _position += 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt64LE(ulong value)
    {
        EnsureCapacity(8);
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_position, 8), value);
        _position += 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteFloatLE(float value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteSingleLittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteDoubleLE(double value)
    {
        EnsureCapacity(8);
        BinaryPrimitives.WriteDoubleLittleEndian(_buffer.AsSpan(_position, 8), value);
        _position += 8;
    }

    public void WriteUuid(Guid value)
    {
        EnsureCapacity(16);
        Span<byte> bigEndian = stackalloc byte[16];
        value.TryWriteBytes(bigEndian, bigEndian: true, out _);
        ulong first = BinaryPrimitives.ReadUInt64BigEndian(bigEndian.Slice(0, 8));
        ulong second = BinaryPrimitives.ReadUInt64BigEndian(bigEndian.Slice(8, 8));
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_position, 8), first);
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_position + 8, 8), second);
        _position += 16;
    }

    public async ValueTask FlushRawAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (_position > 0)
        {
            await stream.WriteAsync(_buffer.AsMemory(0, _position), cancellationToken).ConfigureAwait(false);
            _position = 0;
        }
    }

    public async ValueTask FlushCompressedAsync(
        Stream stream,
        ClickHouseCompressionMethod method,
        int zstdLevel,
        CancellationToken cancellationToken)
    {
        if (_position == 0)
        {
            return;
        }

        const int maxChunk = 786_432;
        int offset = 0;
        while (offset < _position)
        {
            int count = Math.Min(maxChunk, _position - offset);
            await ClickHouseCompressedFrame.WriteFrameAsync(
                stream,
                _buffer.AsMemory(offset, count),
                method,
                zstdLevel,
                cancellationToken).ConfigureAwait(false);
            offset += count;
        }

        _position = 0;
    }

    public void Dispose()
    {
        byte[]? buf = _buffer;
        if (buf is not null && buf.Length > 0)
        {
            _buffer = Array.Empty<byte>();
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
