namespace Nealytics.Engine.Features.ImportParquet;

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

internal sealed record ParquetRowGroupBatch(
    ParquetFileMetadata Metadata,
    int RowGroupIndex,
    long NextByteOffset,
    int SpanBytes,
    string ChunkHash,
    ParquetCell[][] Rows);

internal static class ParquetObjectRangeReader
{
    private const int DefaultTailBytes = 65_536;

    public static async Task<ParquetRowGroupBatch> ReadRowGroupAsync(
        long totalBytes,
        long offset,
        int maxFooterAndChunkBytes,
        Func<long, int, CancellationToken, Task<byte[]>> fetchRange,
        CancellationToken cancellationToken)
    {
        if (totalBytes < 12 || totalBytes > maxFooterAndChunkBytes)
        {
            throw new InvalidDataException("Parquet object size is invalid or exceeds limit.");
        }

        int tailLen = (int)Math.Min(DefaultTailBytes, totalBytes);
        long tailStart = totalBytes - tailLen;
        byte[] tail = await fetchRange(tailStart, tailLen, cancellationToken);
        if (tail.Length != tailLen)
        {
            throw new InvalidDataException("Truncated Parquet object tail response.");
        }

        int footerLen = ParquetFileReader.ParseFooterLengthFromTail(tail.AsSpan(tail.Length - 8, 8), totalBytes);
        if (footerLen > maxFooterAndChunkBytes)
        {
            throw new InvalidDataException("Parquet footer exceeds byte budget.");
        }

        byte[] footerBytes;
        int neededTail = footerLen + 8;
        if (neededTail <= tail.Length)
        {
            footerBytes = tail.AsSpan(tail.Length - neededTail, footerLen).ToArray();
        }
        else
        {
            footerBytes = await fetchRange(totalBytes - neededTail, footerLen, cancellationToken);
            if (footerBytes.Length != footerLen)
            {
                throw new InvalidDataException("Truncated Parquet footer range.");
            }
        }

        if (offset == 0)
        {
            byte[] head = tailStart == 0 && tail.Length >= 4
                ? tail
                : await fetchRange(0, 4, cancellationToken);
            if (head.Length < 4 || !ParquetFileReader.HasParquetMagic(head.AsSpan(0, 4)))
            {
                throw new InvalidDataException("Missing leading PAR1 magic in Parquet object.");
            }
        }

        ParquetFileReader reader = new();
        ParquetFileMetadata metadata = reader.ParseMetadata(footerBytes);
        if (metadata.RowGroups.Count == 0)
        {
            if (offset != 0)
            {
                throw new InvalidDataException("Invalid row-group offset for empty Parquet file.");
            }
            string emptyHash = Convert.ToHexString(SHA256.HashData(footerBytes));
            return new ParquetRowGroupBatch(metadata, 0, totalBytes, checked((int)totalBytes), emptyHash, []);
        }

        long[] starts = new long[metadata.RowGroups.Count];
        starts[0] = 0;
        for (int g = 1; g < metadata.RowGroups.Count; g++)
        {
            starts[g] = RowGroupChunkMinStart(metadata.RowGroups[g]);
        }

        int targetIndex = -1;
        for (int g = 0; g < starts.Length; g++)
        {
            if (starts[g] == offset)
            {
                targetIndex = g;
                break;
            }
        }
        if (targetIndex < 0)
        {
            throw new InvalidDataException($"Offset {offset} does not match any Parquet row-group boundary.");
        }

        ParquetRowGroupMeta rg = metadata.RowGroups[targetIndex];
        long spanEnd = targetIndex + 1 < starts.Length ? starts[targetIndex + 1] : totalBytes;
        int spanBytes = checked((int)(spanEnd - starts[targetIndex]));
        if (spanBytes <= 0 || spanBytes > maxFooterAndChunkBytes)
        {
            throw new InvalidDataException("Parquet row-group span exceeds byte budget.");
        }

        ParquetCell[][] rows = new ParquetCell[checked((int)rg.NumRows)][];
        for (int r = 0; r < rows.Length; r++)
        {
            rows[r] = new ParquetCell[metadata.Columns.Count];
        }

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int c = 0; c < metadata.Columns.Count; c++)
        {
            ParquetSchemaColumn colSchema = metadata.Columns[c];
            ParquetColumnChunkMeta chunkMeta = rg.Columns[c];
            long chunkStart = chunkMeta.DictionaryPageOffset.HasValue
                ? Math.Min(chunkMeta.DictionaryPageOffset.Value, chunkMeta.DataPageOffset)
                : chunkMeta.DataPageOffset;
            int chunkLen = checked((int)chunkMeta.TotalCompressedSize);
            if (chunkLen <= 0 || chunkLen > maxFooterAndChunkBytes)
            {
                throw new InvalidDataException("Parquet column chunk exceeds byte budget.");
            }
            byte[] chunkBytes = await fetchRange(chunkStart, chunkLen, cancellationToken);
            if (chunkBytes.Length != chunkLen)
            {
                throw new InvalidDataException("Truncated Parquet column chunk.");
            }
            hasher.AppendData(chunkBytes);
            ParquetCell[] colCells = reader.ReadColumnChunk(colSchema, chunkMeta.Codec, rows.Length, chunkBytes);
            for (int r = 0; r < rows.Length; r++)
            {
                rows[r][c] = colCells[r];
            }
        }

        string chunkHash = Convert.ToHexString(hasher.GetHashAndReset());
        return new ParquetRowGroupBatch(metadata, targetIndex, spanEnd, spanBytes, chunkHash, rows);
    }

    private static long RowGroupChunkMinStart(ParquetRowGroupMeta rg)
    {
        long min = long.MaxValue;
        for (int c = 0; c < rg.Columns.Count; c++)
        {
            ParquetColumnChunkMeta cm = rg.Columns[c];
            long start = cm.DictionaryPageOffset.HasValue
                ? Math.Min(cm.DictionaryPageOffset.Value, cm.DataPageOffset)
                : cm.DataPageOffset;
            if (start < min)
            {
                min = start;
            }
        }
        return min == long.MaxValue ? throw new InvalidDataException("Parquet row group contains no columns.") : min;
    }
}
