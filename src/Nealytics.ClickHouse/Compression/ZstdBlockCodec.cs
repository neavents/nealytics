namespace Nealytics.ClickHouse.Compression;

using System;
using Nealytics.ClickHouse.Exceptions;
using ZstdSharp;

internal static class ZstdBlockCodec
{
    public static int MaxCompressedLength(int inputLength)
    {
        if (inputLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputLength));
        }

        return Compressor.GetCompressBound(inputLength);
    }

    public static int Compress(ReadOnlySpan<byte> source, Span<byte> destination, int level = 1)
    {
        using Compressor compressor = new(level);
        if (!compressor.TryWrap(source, destination, out int bytesWritten))
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.CompressionError,
                "Destination buffer too small for ZSTD compressed block.");
        }

        return bytesWritten;
    }

    public static int Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        using Decompressor decompressor = new();
        try
        {
            if (!decompressor.TryUnwrap(source, destination, out int bytesWritten))
            {
                throw new ClickHouseException(
                    ClickHouseErrorCodes.CompressionError,
                    "ZSTD decompressed block exceeded expected length.");
            }

            return bytesWritten;
        }
        catch (ZstdException ex)
        {
            throw new ClickHouseException(
                ClickHouseErrorCodes.CompressionError,
                $"ZSTD decompression failed: {ex.Message}",
                ex);
        }
    }
}
