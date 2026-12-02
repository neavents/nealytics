namespace Nealytics.ClickHouse.Compression;

using System;
using System.Buffers.Binary;
using Nealytics.ClickHouse.Exceptions;

internal static class Lz4BlockCodec
{
    private const int HashLog = 12;
    private const int HashTableSize = 1 << HashLog;
    private const int MinMatch = 4;
    private const int LastLiterals = 5;
    private const int MfLimit = 12;
    private const int SkipTrigger = 6;

    public static int MaxCompressedLength(int inputLength)
    {
        if (inputLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputLength));
        }

        return inputLength + (inputLength / 255) + 16;
    }

    public static int Compress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        int[] hashTable = System.Buffers.ArrayPool<int>.Shared.Rent(HashTableSize);
        try
        {
            Array.Fill(hashTable, -1, 0, HashTableSize);
            return CompressCore(source, destination, hashTable);
        }
        finally
        {
            System.Buffers.ArrayPool<int>.Shared.Return(hashTable);
        }
    }

    internal static int Compress(ReadOnlySpan<byte> source, Span<byte> destination, Span<int> hashTable)
    {
        if (hashTable.Length < HashTableSize)
        {
            throw new ArgumentException($"Hash table requires at least {HashTableSize} entries.", nameof(hashTable));
        }

        hashTable.Slice(0, HashTableSize).Fill(-1);
        return CompressCore(source, destination, hashTable);
    }

    private static int CompressCore(ReadOnlySpan<byte> source, Span<byte> destination, Span<int> hashTable)
    {
        int srcLen = source.Length;
        if (srcLen == 0)
        {
            return 0;
        }

        if (destination.Length < MaxCompressedLength(srcLen))
        {
            throw new ArgumentException("Destination buffer is smaller than MaxCompressedLength.", nameof(destination));
        }

        if (srcLen < MfLimit)
        {
            return WriteLiteralsOnly(source, destination);
        }

        int srcLimit = srcLen - LastLiterals;
        int mfLimit = srcLen - MfLimit;
        int ip = 1;
        int anchor = 0;
        int op = 0;

        hashTable[Hash(source, 0)] = 0;

        while (true)
        {
            int forwardIp = ip;
            int step = 1;
            int searchMatchNb = 1 << SkipTrigger;
            int matchPos;

            while (true)
            {
                ip = forwardIp;
                forwardIp += step;
                step = searchMatchNb++ >> SkipTrigger;

                if (forwardIp > mfLimit)
                {
                    int tailLen = srcLen - anchor;
                    return op + WriteLiteralsOnly(source.Slice(anchor, tailLen), destination.Slice(op));
                }

                int h = Hash(source, ip);
                matchPos = hashTable[h];
                hashTable[h] = ip;

                int distance = ip - matchPos;
                if (matchPos >= 0
                    && distance > 0
                    && distance <= 65_535
                    && BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(matchPos, 4))
                        == BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(ip, 4)))
                {
                    break;
                }
            }

            while (ip > anchor && matchPos > 0 && source[ip - 1] == source[matchPos - 1])
            {
                ip--;
                matchPos--;
            }

            int litLen = ip - anchor;
            int offset = ip - matchPos;
            int tokenIndex = op++;
            byte litToken = litLen >= 15 ? (byte)0xF0 : (byte)(litLen << 4);
            if (litLen >= 15)
            {
                op += WriteExtendedLength(litLen - 15, destination.Slice(op));
            }

            source.Slice(anchor, litLen).CopyTo(destination.Slice(op));
            op += litLen;

            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(op, 2), (ushort)offset);
            op += 2;

            ip += MinMatch;
            matchPos += MinMatch;
            int matchStart = ip;
            while (ip < srcLimit && source[ip] == source[matchPos])
            {
                ip++;
                matchPos++;
            }

            int matchLen = ip - matchStart;
            if (matchLen >= 15)
            {
                destination[tokenIndex] = (byte)(litToken | 0x0F);
                op += WriteExtendedLength(matchLen - 15, destination.Slice(op));
            }
            else
            {
                destination[tokenIndex] = (byte)(litToken | matchLen);
            }

            anchor = ip;
            if (ip >= mfLimit)
            {
                break;
            }

            hashTable[Hash(source, ip - 2)] = ip - 2;
            int nextHash = Hash(source, ip);
            matchPos = hashTable[nextHash];
            hashTable[nextHash] = ip;

            if (matchPos >= 0
                && (ip - matchPos) <= 65_535
                && BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(matchPos, 4))
                    == BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(ip, 4)))
            {
                int secondToken = op++;
                destination[secondToken] = 0;
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(op, 2), (ushort)(ip - matchPos));
                op += 2;

                ip += MinMatch;
                matchPos += MinMatch;
                int extraStart = ip;
                while (ip < srcLimit && source[ip] == source[matchPos])
                {
                    ip++;
                    matchPos++;
                }

                int extraLen = ip - extraStart;
                if (extraLen >= 15)
                {
                    destination[secondToken] = 0x0F;
                    op += WriteExtendedLength(extraLen - 15, destination.Slice(op));
                }
                else
                {
                    destination[secondToken] = (byte)extraLen;
                }

                anchor = ip;
                if (ip >= mfLimit)
                {
                    break;
                }

                hashTable[Hash(source, ip - 2)] = ip - 2;
            }
            else
            {
                ip++;
            }
        }

        int finalLiterals = srcLen - anchor;
        return op + WriteLiteralsOnly(source.Slice(anchor, finalLiterals), destination.Slice(op));
    }

    public static int Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        int ip = 0;
        int op = 0;
        int srcLen = source.Length;
        int dstLen = destination.Length;

        if (srcLen == 0)
        {
            if (dstLen != 0)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.CompressionError, "Truncated LZ4 block payload.");
            }
            return 0;
        }

        while (true)
        {
            if (ip >= srcLen)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.CompressionError, "Unexpected end of LZ4 block.");
            }

            byte token = source[ip++];
            int literalLength = token >> 4;
            if (literalLength == 15)
            {
                literalLength += ReadExtendedLength(source, ref ip);
            }

            if (literalLength < 0 || ip + literalLength > srcLen || op + literalLength > dstLen)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.CompressionError, "Invalid LZ4 literal length.");
            }

            source.Slice(ip, literalLength).CopyTo(destination.Slice(op));
            ip += literalLength;
            op += literalLength;

            if (ip == srcLen)
            {
                break;
            }

            if (ip + 2 > srcLen)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.CompressionError, "Truncated LZ4 match offset.");
            }

            int offset = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(ip, 2));
            ip += 2;
            if (offset == 0 || offset > op)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.CompressionError, "Invalid LZ4 back-reference offset.");
            }

            int matchLength = token & 0x0F;
            if (matchLength == 15)
            {
                matchLength += ReadExtendedLength(source, ref ip);
            }
            matchLength += MinMatch;

            if (matchLength < MinMatch || op + matchLength > dstLen)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.CompressionError, "Invalid LZ4 match length.");
            }

            int matchPos = op - offset;
            if (offset >= matchLength)
            {
                destination.Slice(matchPos, matchLength).CopyTo(destination.Slice(op));
                op += matchLength;
            }
            else
            {
                for (int i = 0; i < matchLength; i++)
                {
                    destination[op + i] = destination[matchPos + i];
                }
                op += matchLength;
            }
        }

        return op;
    }

    private static int WriteLiteralsOnly(ReadOnlySpan<byte> literals, Span<byte> destination)
    {
        int len = literals.Length;
        int op = 0;
        if (len >= 15)
        {
            destination[op++] = 0xF0;
            op += WriteExtendedLength(len - 15, destination.Slice(op));
        }
        else
        {
            destination[op++] = (byte)(len << 4);
        }

        literals.CopyTo(destination.Slice(op));
        return op + len;
    }

    private static int WriteExtendedLength(int remaining, Span<byte> destination)
    {
        int written = 0;
        while (remaining >= 255)
        {
            destination[written++] = 255;
            remaining -= 255;
        }
        destination[written++] = (byte)remaining;
        return written;
    }

    private static int ReadExtendedLength(ReadOnlySpan<byte> source, ref int ip)
    {
        int total = 0;
        while (true)
        {
            if (ip >= source.Length)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.CompressionError, "Truncated LZ4 extended length.");
            }

            byte next = source[ip++];
            total += next;
            if (total > 268_435_456)
            {
                throw new ClickHouseException(ClickHouseErrorCodes.CompressionError, "Excessive LZ4 extended length.");
            }
            if (next != 255)
            {
                return total;
            }
        }
    }

    private static int Hash(ReadOnlySpan<byte> data, int index)
    {
        uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(index, 4));
        return (int)((sequence * 2_654_435_761U) >> (32 - HashLog));
    }
}
