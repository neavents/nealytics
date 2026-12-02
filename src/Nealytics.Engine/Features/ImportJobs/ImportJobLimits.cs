namespace Nealytics.Engine.Features.ImportJobs;

using System;
using Nealytics.Engine.Infrastructure.Configuration;

internal sealed record ImportJobLimits(
    int Jobs,
    int ChunkBytes,
    int MaxCompressedBytes = 16_777_216,
    long MaxDecompressedBytes = 67_108_864,
    int MaxDecompressionRatio = 32)
{
    public static ImportJobLimits Create(TelemetryEngineOptions options)
    {
        if ((!options.EnableNdjsonImport && !options.EnableCsvImport && !options.EnableParquetImport)
            || options.ImportJobMaxJobs is < 1 or > 4_096
            || options.MaxRequestBodyBytes < 1)
        {
            throw new InvalidOperationException("Import jobs require NDJSON, CSV, or Parquet import, 1–4096 jobs and a positive body limit.");
        }
        ValidateDecompressionOptions(options);
        return new(
            options.ImportJobMaxJobs,
            Math.Min(options.MaxRequestBodyBytes, 1_048_576),
            options.ImportMaxCompressedBytes,
            options.ImportMaxDecompressedBytes,
            options.ImportMaxDecompressionRatio);
    }

    public static void ValidateDecompressionOptions(TelemetryEngineOptions options)
    {
        if (options.ImportMaxCompressedBytes is < 1_024 or > 67_108_864
            || options.ImportMaxDecompressedBytes < options.ImportMaxCompressedBytes
            || options.ImportMaxDecompressedBytes > 268_435_456L
            || options.ImportMaxDecompressionRatio is < 2 or > 256)
        {
            throw new InvalidOperationException(
                "Import decompression limits require 1024–67108864 compressed bytes, decompressed bytes >= compressed up to 268435456, and 2–256 ratio.");
        }
    }
}
