namespace Nealytics.Engine.Infrastructure.Serialization.Parquet;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;

internal static class SnappyBlockCodec
{
    private const int HashLog = 12;
    private const int HashSize = 1 << HashLog;
    private const uint HashMultiplier = 0x1e35a7bdu;

    public static byte[] Compress(ReadOnlySpan<byte> input)
    {
        int maxLen = MaxCompressedLength(input.Length);
        byte[] output = new byte[maxLen];
        int written = CompressCore(input, output);
        byte[] sized = new byte[written];
        Buffer.BlockCopy(output, 0, sized, 0, written);
        return sized;
    }

    public static int MaxCompressedLength(int sourceLength) =>
        32 + sourceLength + (sourceLength / 6);

    public static int Compress(ReadOnlySpan<byte> input, Span<byte> destination)
    {
        if (destination.Length < MaxCompressedLength(input.Length))
        {
            throw new ArgumentException("Snappy destination buffer is smaller than MaxCompressedLength.", nameof(destination));
        }
        return CompressCore(input, destination);
    }

    public static int Decompress(ReadOnlySpan<byte> input, Span<byte> destination)
    {
        if (!TryReadVarInt32(input, out int expectedLength, out int pos))
        {
            throw new InvalidDataException("Truncated Snappy length preamble.");
        }
        if (expectedLength < 0 || expectedLength > destination.Length)
        {
            throw new InvalidDataException($"Snappy uncompressed length {expectedLength} exceeds buffer limit {destination.Length}.");
        }
        int outPos = 0;
        while (pos < input.Length)
        {
            byte tag = input[pos++];
            int kind = tag & 0x03;
            if (kind == 0)
            {
                int litLenMinusOne = (tag >> 2) & 0x3F;
                int litLen;
                if (litLenMinusOne < 60)
                {
                    litLen = litLenMinusOne + 1;
                }
                else
                {
                    int extraBytes = litLenMinusOne - 59;
                    if (pos + extraBytes > input.Length)
                    {
                        throw new InvalidDataException("Truncated Snappy literal length.");
                    }
                    uint acc = 0;
                    for (int i = 0; i < extraBytes; i++)
                    {
                        acc |= (uint)input[pos++] << (8 * i);
                    }
                    litLen = checked((int)acc + 1);
                }
                if (litLen <= 0 || pos + litLen > input.Length || outPos + litLen > expectedLength)
                {
                    throw new InvalidDataException("Snappy literal exceeds input or declared output bounds.");
                }
                input.Slice(pos, litLen).CopyTo(destination.Slice(outPos, litLen));
                pos += litLen;
                outPos += litLen;
            }
            else if (kind == 1)
            {
                if (pos >= input.Length)
                {
                    throw new InvalidDataException("Truncated Snappy 1-byte copy offset.");
                }
                int len = ((tag >> 2) & 0x07) + 4;
                int offset = ((tag & 0xE0) << 3) | input[pos++];
                CopyMatch(destination, expectedLength, ref outPos, offset, len);
            }
            else if (kind == 2)
            {
                if (pos + 2 > input.Length)
                {
                    throw new InvalidDataException("Truncated Snappy 2-byte copy offset.");
                }
                int len = ((tag >> 2) & 0x3F) + 1;
                int offset = BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(pos, 2));
                pos += 2;
                CopyMatch(destination, expectedLength, ref outPos, offset, len);
            }
            else
            {
                if (pos + 4 > input.Length)
                {
                    throw new InvalidDataException("Truncated Snappy 4-byte copy offset.");
                }
                int len = ((tag >> 2) & 0x3F) + 1;
                uint rawOffset = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(pos, 4));
                pos += 4;
                if (rawOffset > (uint)outPos || rawOffset == 0)
                {
                    throw new InvalidDataException("Invalid Snappy 4-byte copy offset.");
                }
                CopyMatch(destination, expectedLength, ref outPos, (int)rawOffset, len);
            }
        }
        if (outPos != expectedLength)
        {
            throw new InvalidDataException($"Snappy decoded {outPos} bytes, expected {expectedLength}.");
        }
        return outPos;
    }

    public static int ReadUncompressedLength(ReadOnlySpan<byte> input)
    {
        if (!TryReadVarInt32(input, out int len, out _) || len < 0)
        {
            throw new InvalidDataException("Invalid Snappy uncompressed length header.");
        }
        return len;
    }

    private static int CompressCore(ReadOnlySpan<byte> input, Span<byte> destination)
    {
        int outPos = WriteVarInt32(destination, (uint)input.Length);
        if (input.Length == 0)
        {
            return outPos;
        }
        if (input.Length < 15)
        {
            return EmitLiteral(input, destination, outPos);
        }
        int[] table = ArrayPool<int>.Shared.Rent(HashSize);
        Array.Fill(table, -1, 0, HashSize);
        try
        {
            int ip = 0;
            int nextEmit = 0;
            int ipLimit = input.Length - 15;
            while (ip <= ipLimit)
            {
                if (ip == 0)
                {
                    ip = 1;
                }
                uint hash = Hash4(BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(ip, 4)));
                int candidate = table[hash];
                table[hash] = ip;
                if (candidate >= 0
                    && ip - candidate < 65_535
                    && BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(candidate, 4))
                        == BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(ip, 4)))
                {
                    if (ip > nextEmit)
                    {
                        outPos = EmitLiteral(input.Slice(nextEmit, ip - nextEmit), destination, outPos);
                    }
                    int matchLen = 4;
                    int maxMatch = input.Length - ip;
                    while (matchLen < maxMatch && input[candidate + matchLen] == input[ip + matchLen])
                    {
                        matchLen++;
                    }
                    int offset = ip - candidate;
                    outPos = EmitCopy(destination, outPos, offset, matchLen);
                    ip += matchLen;
                    nextEmit = ip;
                    if (ip > ipLimit)
                    {
                        break;
                    }
                    uint prevHash = Hash4(BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(ip - 1, 4)));
                    table[prevHash] = ip - 1;
                    continue;
                }
                ip++;
            }
            if (nextEmit < input.Length)
            {
                outPos = EmitLiteral(input.Slice(nextEmit), destination, outPos);
            }
            return outPos;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(table, clearArray: false);
        }
    }

    private static uint Hash4(uint bytes) =>
        (bytes * HashMultiplier) >> (32 - HashLog);

    private static int EmitLiteral(ReadOnlySpan<byte> literal, Span<byte> destination, int outPos)
    {
        int n = literal.Length - 1;
        if (n < 60)
        {
            destination[outPos++] = (byte)(n << 2);
        }
        else if (n < 256)
        {
            destination[outPos++] = 60 << 2;
            destination[outPos++] = (byte)n;
        }
        else if (n < 65_536)
        {
            destination[outPos++] = 61 << 2;
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(outPos, 2), (ushort)n);
            outPos += 2;
        }
        else if (n < 16_777_216)
        {
            destination[outPos++] = 62 << 2;
            destination[outPos++] = (byte)n;
            destination[outPos++] = (byte)(n >> 8);
            destination[outPos++] = (byte)(n >> 16);
        }
        else
        {
            destination[outPos++] = 63 << 2;
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(outPos, 4), n);
            outPos += 4;
        }
        literal.CopyTo(destination.Slice(outPos, literal.Length));
        return outPos + literal.Length;
    }

    private static int EmitCopy(Span<byte> destination, int outPos, int offset, int length)
    {
        while (length >= 68)
        {
            outPos = EmitCopyLessThan64(destination, outPos, offset, 64);
            length -= 64;
        }
        if (length > 64)
        {
            outPos = EmitCopyLessThan64(destination, outPos, offset, 60);
            length -= 60;
        }
        return EmitCopyLessThan64(destination, outPos, offset, length);
    }

    private static int EmitCopyLessThan64(Span<byte> destination, int outPos, int offset, int length)
    {
        if (length <= 11 && offset < 2048)
        {
            destination[outPos++] = (byte)(1 | ((length - 4) << 2) | ((offset >> 8) << 5));
            destination[outPos++] = (byte)offset;
            return outPos;
        }
        destination[outPos++] = (byte)(2 | ((length - 1) << 2));
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(outPos, 2), (ushort)offset);
        return outPos + 2;
    }

    private static void CopyMatch(Span<byte> destination, int expectedLength, ref int outPos, int offset, int length)
    {
        if (offset <= 0 || offset > outPos || outPos + length > expectedLength)
        {
            throw new InvalidDataException("Invalid Snappy copy range.");
        }
        int end = outPos + length;
        if (offset >= length)
        {
            destination.Slice(outPos - offset, length).CopyTo(destination.Slice(outPos, length));
            outPos = end;
            return;
        }
        while (outPos < end)
        {
            destination[outPos] = destination[outPos - offset];
            outPos++;
        }
    }

    private static int WriteVarInt32(Span<byte> destination, uint value)
    {
        int pos = 0;
        while ((value & ~0x7Fu) != 0)
        {
            destination[pos++] = (byte)((value & 0x7Fu) | 0x80u);
            value >>= 7;
        }
        destination[pos++] = (byte)value;
        return pos;
    }

    private static bool TryReadVarInt32(ReadOnlySpan<byte> input, out int value, out int consumed)
    {
        uint result = 0;
        int shift = 0;
        consumed = 0;
        while (consumed < input.Length && shift < 35)
        {
            byte b = input[consumed++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                if (result > int.MaxValue)
                {
                    value = 0;
                    return false;
                }
                value = (int)result;
                return true;
            }
            shift += 7;
        }
        value = 0;
        return false;
    }
}
