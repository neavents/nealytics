namespace Nealytics.ClickHouse.Compression;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.ClickHouse.Exceptions;

internal static class ClickHouseCompressedFrame
{
    public const byte MethodNone = 0x02;
    public const byte MethodLz4 = 0x82;
    public const byte MethodZstd = 0x90;
    public const int HeaderBytes = 25;
    public const int MaxUncompressedBlockBytes = 268_435_456;

    public static async ValueTask WriteFrameAsync(
        Stream stream,
        ReadOnlyMemory<byte> uncompressed,
        ClickHouseCompressionMethod method,
        int zstdLevel,
        CancellationToken cancellationToken)
    {
        if (uncompressed.Length == 0)
        {
            return;
        }

        int maxOut = method switch
        {
            ClickHouseCompressionMethod.Lz4 => Lz4BlockCodec.MaxCompressedLength(uncompressed.Length),
            ClickHouseCompressionMethod.Zstd => ZstdBlockCodec.MaxCompressedLength(uncompressed.Length),
            _ => uncompressed.Length,
        };

        byte[] frame = ArrayPool<byte>.Shared.Rent(HeaderBytes + maxOut);
        try
        {
            int frameLen = EncodeFrame(uncompressed.Span, method, zstdLevel, frame);
            await stream.WriteAsync(frame.AsMemory(0, frameLen), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    public static int EncodeFrame(
        ReadOnlySpan<byte> uncompressed,
        ClickHouseCompressionMethod method,
        int zstdLevel,
        Span<byte> destination)
    {
        int payloadOffset = HeaderBytes;
        int compressedLen;
        byte methodCode;

        if (method == ClickHouseCompressionMethod.Lz4)
        {
            int candidateLen = Lz4BlockCodec.Compress(uncompressed, destination.Slice(payloadOffset));
            if (candidateLen < uncompressed.Length)
            {
                compressedLen = candidateLen;
                methodCode = MethodLz4;
            }
            else
            {
                uncompressed.CopyTo(destination.Slice(payloadOffset));
                compressedLen = uncompressed.Length;
                methodCode = MethodNone;
            }
        }
        else if (method == ClickHouseCompressionMethod.Zstd)
        {
            int candidateLen = ZstdBlockCodec.Compress(uncompressed, destination.Slice(payloadOffset), zstdLevel);
            if (candidateLen < uncompressed.Length)
            {
                compressedLen = candidateLen;
                methodCode = MethodZstd;
            }
            else
            {
                uncompressed.CopyTo(destination.Slice(payloadOffset));
                compressedLen = uncompressed.Length;
                methodCode = MethodNone;
            }
        }
        else
        {
            uncompressed.CopyTo(destination.Slice(payloadOffset));
            compressedLen = uncompressed.Length;
            methodCode = MethodNone;
        }

        int bodyLength = 9 + compressedLen;
        destination[16] = methodCode;
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(17, 4), bodyLength);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(21, 4), uncompressed.Length);

        UInt128Hash checksum = CityHash102.Hash128(destination.Slice(16, bodyLength));
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(0, 8), checksum.Low);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(8, 8), checksum.High);

        return 16 + bodyLength;
    }

    public static async ValueTask<(byte[] Buffer, int Length)> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        byte[] header = ArrayPool<byte>.Shared.Rent(HeaderBytes);
        byte[]? wireBuffer = null;
        byte[]? outputBuffer = null;

        try
        {
            await ReadExactAsync(stream, header.AsMemory(0, HeaderBytes), cancellationToken).ConfigureAwait(false);

            ulong expectedLow = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(0, 8));
            ulong expectedHigh = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8, 8));
            byte methodCode = header[16];
            int compressedSizePlus9 = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(17, 4));
            int uncompressedSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(21, 4));

            if (compressedSizePlus9 < 9 || compressedSizePlus9 > MaxUncompressedBlockBytes)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.CompressionError,
                    $"Invalid compressed block size {compressedSizePlus9}.");
            }

            if (uncompressedSize < 0 || uncompressedSize > MaxUncompressedBlockBytes)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.CompressionError,
                    $"Invalid uncompressed block size {uncompressedSize}.");
            }

            int payloadSize = compressedSizePlus9 - 9;
            wireBuffer = ArrayPool<byte>.Shared.Rent(compressedSizePlus9);
            header.AsSpan(16, 9).CopyTo(wireBuffer);
            if (payloadSize > 0)
            {
                await ReadExactAsync(stream, wireBuffer.AsMemory(9, payloadSize), cancellationToken).ConfigureAwait(false);
            }

            UInt128Hash actual = CityHash102.Hash128(wireBuffer.AsSpan(0, compressedSizePlus9));
            if (actual.Low != expectedLow || actual.High != expectedHigh)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.CompressionError,
                    "ClickHouse compressed frame CityHash128 checksum mismatch.");
            }

            outputBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, uncompressedSize));
            if (uncompressedSize == 0)
            {
                byte[] emptyResult = outputBuffer;
                outputBuffer = null;
                return (emptyResult, 0);
            }

            ReadOnlySpan<byte> payload = wireBuffer.AsSpan(9, payloadSize);
            Span<byte> dst = outputBuffer.AsSpan(0, uncompressedSize);

            int decodedBytes = methodCode switch
            {
                MethodNone => CopyUncompressed(payload, dst),
                MethodLz4 => Lz4BlockCodec.Decompress(payload, dst),
                MethodZstd => ZstdBlockCodec.Decompress(payload, dst),
                _ => throw new ClickHouseException(
                    ClickHouseErrorCodes.CompressionError,
                    $"Unsupported ClickHouse compression method 0x{methodCode:X2}."),
            };

            if (decodedBytes != uncompressedSize)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.CompressionError,
                    $"Decompressed size {decodedBytes} did not match header {uncompressedSize}.");
            }

            byte[] result = outputBuffer;
            outputBuffer = null;
            return (result, uncompressedSize);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
            if (wireBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(wireBuffer);
            }
            if (outputBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(outputBuffer);
            }
        }
    }

    private static int CopyUncompressed(ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        if (payload.Length != destination.Length)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.CompressionError,
                $"Uncompressed frame length {payload.Length} != {destination.Length}.");
        }

        payload.CopyTo(destination);
        return payload.Length;
    }

    internal static async ValueTask ReadExactAsync(
        Stream stream,
        Memory<byte> target,
        CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < target.Length)
        {
            int read = await stream.ReadAsync(target.Slice(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.ConnectionClosed,
                    "ClickHouse server closed the TCP connection unexpectedly.");
            }
            offset += read;
        }
    }
}
