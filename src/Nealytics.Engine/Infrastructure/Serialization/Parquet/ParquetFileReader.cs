namespace Nealytics.Engine.Infrastructure.Serialization.Parquet;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using ZstdSharp;

public sealed record ParquetSchemaColumn(
    string Name,
    ParquetColumnKind Kind,
    int PhysicalType,
    bool Nullable,
    int FixedByteLength);

public sealed record ParquetColumnChunkMeta(
    int PhysicalType,
    string PathName,
    ParquetCompressionKind Codec,
    long NumValues,
    long TotalCompressedSize,
    long DataPageOffset,
    long? DictionaryPageOffset);

public sealed record ParquetRowGroupMeta(
    long NumRows,
    IReadOnlyList<ParquetColumnChunkMeta> Columns);

public sealed record ParquetFileMetadata(
    IReadOnlyList<ParquetSchemaColumn> Columns,
    long NumRows,
    IReadOnlyList<ParquetRowGroupMeta> RowGroups,
    string? CreatedBy);

public sealed class ParquetFileReader
{
    public const int DefaultMaxFooterBytes = 8 * 1024 * 1024;
    public const int DefaultMaxPageUncompressedBytes = 32 * 1024 * 1024;
    private const int MaxColumns = 256;
    private const int MaxRowGroups = 10_000;

    private readonly int _maxFooterBytes;
    private readonly int _maxPageUncompressedBytes;

    public ParquetFileReader(
        int maxFooterBytes = DefaultMaxFooterBytes,
        int maxPageUncompressedBytes = DefaultMaxPageUncompressedBytes)
    {
        _maxFooterBytes = maxFooterBytes;
        _maxPageUncompressedBytes = maxPageUncompressedBytes;
    }

    public static bool HasParquetMagic(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4 && bytes[0] == (byte)'P' && bytes[1] == (byte)'A' && bytes[2] == (byte)'R' && bytes[3] == (byte)'1';

    public static int ParseFooterLengthFromTail(ReadOnlySpan<byte> lastEightBytes, long totalFileLength)
    {
        if (lastEightBytes.Length != 8 || !HasParquetMagic(lastEightBytes.Slice(4, 4)))
        {
            throw new InvalidDataException("Missing trailing PAR1 magic in Parquet footer.");
        }
        int footerLength = BinaryPrimitives.ReadInt32LittleEndian(lastEightBytes.Slice(0, 4));
        if (footerLength <= 0 || footerLength > DefaultMaxFooterBytes || footerLength + 12L > totalFileLength)
        {
            throw new InvalidDataException("Invalid Parquet footer byte length.");
        }
        return footerLength;
    }

    public ParquetFileMetadata ParseMetadata(ReadOnlyMemory<byte> footerBytes)
    {
        if (footerBytes.Length == 0 || footerBytes.Length > _maxFooterBytes)
        {
            throw new InvalidDataException("Parquet footer exceeds size limits.");
        }
        ThriftCompactCodec.Reader reader = new(footerBytes);
        List<ParquetSchemaColumn> columns = [];
        List<ParquetRowGroupMeta> rowGroups = [];
        long numRows = -1;
        string? createdBy = null;
        int last = 0;
        while (reader.ReadFieldHeader(ref last, out int fieldId, out byte fieldType))
        {
            switch (fieldId)
            {
                case 1 when fieldType == ThriftCompactCodec.I32:
                    _ = reader.ReadI32ZigZag();
                    break;
                case 2 when fieldType == ThriftCompactCodec.List:
                    ParseSchemaList(reader, columns);
                    break;
                case 3 when fieldType == ThriftCompactCodec.I64:
                    numRows = reader.ReadI64ZigZag();
                    break;
                case 4 when fieldType == ThriftCompactCodec.List:
                    ParseRowGroupList(reader, rowGroups);
                    break;
                case 6 when fieldType == ThriftCompactCodec.Binary:
                    createdBy = reader.ReadString();
                    break;
                default:
                    reader.SkipField(fieldType);
                    break;
            }
        }
        if (columns.Count == 0 || numRows < 0)
        {
            throw new InvalidDataException("Parquet metadata is missing schema or row count.");
        }
        for (int g = 0; g < rowGroups.Count; g++)
        {
            if (rowGroups[g].Columns.Count != columns.Count)
            {
                throw new InvalidDataException("Parquet row group column count does not match schema.");
            }
        }
        return new ParquetFileMetadata(columns, numRows, rowGroups, createdBy);
    }

    public ParquetCell[][] ReadAllRows(ReadOnlyMemory<byte> fileBytes)
    {
        if (fileBytes.Length < 12 || !HasParquetMagic(fileBytes.Span.Slice(0, 4)))
        {
            throw new InvalidDataException("Missing leading PAR1 magic.");
        }
        int footerLen = ParseFooterLengthFromTail(fileBytes.Span.Slice(fileBytes.Length - 8, 8), fileBytes.Length);
        ReadOnlyMemory<byte> footerMem = fileBytes.Slice(fileBytes.Length - 8 - footerLen, footerLen);
        ParquetFileMetadata meta = ParseMetadata(footerMem);
        if (meta.NumRows > 2_000_000)
        {
            throw new InvalidDataException("Parquet file row count exceeds in-memory limit.");
        }
        ParquetCell[][] rows = new ParquetCell[meta.NumRows][];
        for (int r = 0; r < rows.Length; r++)
        {
            rows[r] = new ParquetCell[meta.Columns.Count];
        }
        int rowOffset = 0;
        for (int g = 0; g < meta.RowGroups.Count; g++)
        {
            ParquetRowGroupMeta rg = meta.RowGroups[g];
            int rgRows = checked((int)rg.NumRows);
            for (int c = 0; c < meta.Columns.Count; c++)
            {
                ParquetSchemaColumn colSchema = meta.Columns[c];
                ParquetColumnChunkMeta chunkMeta = rg.Columns[c];
                long chunkStart = chunkMeta.DictionaryPageOffset.HasValue
                    ? Math.Min(chunkMeta.DictionaryPageOffset.Value, chunkMeta.DataPageOffset)
                    : chunkMeta.DataPageOffset;
                long chunkEnd = checked(chunkStart + chunkMeta.TotalCompressedSize);
                if (chunkStart < 4 || chunkEnd > fileBytes.Length - 8 - footerLen)
                {
                    throw new InvalidDataException("Parquet column chunk offset falls outside file bounds.");
                }
                ReadOnlyMemory<byte> chunkBytes = fileBytes.Slice((int)chunkStart, (int)chunkMeta.TotalCompressedSize);
                ParquetCell[] colCells = ReadColumnChunk(colSchema, chunkMeta.Codec, rgRows, chunkBytes);
                for (int r = 0; r < rgRows; r++)
                {
                    rows[rowOffset + r][c] = colCells[r];
                }
            }
            rowOffset += rgRows;
        }
        return rows;
    }

    public ParquetCell[][] ReadRowGroup(
        ParquetFileMetadata metadata,
        int rowGroupIndex,
        Func<long, int, ReadOnlyMemory<byte>> readRange)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(readRange);
        ParquetRowGroupMeta rg = metadata.RowGroups[rowGroupIndex];
        int rgRows = checked((int)rg.NumRows);
        ParquetCell[][] rows = new ParquetCell[rgRows][];
        for (int r = 0; r < rgRows; r++)
        {
            rows[r] = new ParquetCell[metadata.Columns.Count];
        }
        for (int c = 0; c < metadata.Columns.Count; c++)
        {
            ParquetSchemaColumn colSchema = metadata.Columns[c];
            ParquetColumnChunkMeta chunkMeta = rg.Columns[c];
            long start = chunkMeta.DictionaryPageOffset.HasValue
                ? Math.Min(chunkMeta.DictionaryPageOffset.Value, chunkMeta.DataPageOffset)
                : chunkMeta.DataPageOffset;
            int len = checked((int)chunkMeta.TotalCompressedSize);
            if (len < 0 || len > _maxPageUncompressedBytes * 2)
            {
                throw new InvalidDataException("Parquet column chunk exceeds streaming bounds.");
            }
            ReadOnlyMemory<byte> chunkBytes = readRange(start, len);
            if (chunkBytes.Length != len)
            {
                throw new InvalidDataException("Truncated Parquet column chunk range read.");
            }
            ParquetCell[] colCells = ReadColumnChunk(colSchema, chunkMeta.Codec, rgRows, chunkBytes);
            for (int r = 0; r < rgRows; r++)
            {
                rows[r][c] = colCells[r];
            }
        }
        return rows;
    }

    public ParquetCell[] ReadColumnChunk(
        ParquetSchemaColumn column,
        ParquetCompressionKind codec,
        int rowCount,
        ReadOnlyMemory<byte> chunkBytes)
    {
        ParquetCell[] output = new ParquetCell[rowCount];
        ParquetCell[]? dictionary = null;
        int outRow = 0;
        int offset = 0;
        while (offset < chunkBytes.Length && outRow < rowCount)
        {
            ThriftCompactCodec.Reader hdrReader = new(chunkBytes.Slice(offset));
            int pageType = -1;
            int uncompressedSize = -1;
            int compressedSize = -1;
            int numValues = -1;
            int encoding = 0;
            int defLevelByteLen = 0;
            int repLevelByteLen = 0;
            bool isCompressedV2 = true;
            int last = 0;
            while (hdrReader.ReadFieldHeader(ref last, out int fId, out byte fType))
            {
                switch (fId)
                {
                    case 1 when fType == ThriftCompactCodec.I32:
                        pageType = hdrReader.ReadI32ZigZag();
                        break;
                    case 2 when fType == ThriftCompactCodec.I32:
                        uncompressedSize = hdrReader.ReadI32ZigZag();
                        break;
                    case 3 when fType == ThriftCompactCodec.I32:
                        compressedSize = hdrReader.ReadI32ZigZag();
                        break;
                    case 5 when fType == ThriftCompactCodec.Struct:
                        ParseDataPageV1Header(hdrReader, ref numValues, ref encoding);
                        break;
                    case 7 when fType == ThriftCompactCodec.Struct:
                        ParseDictionaryPageHeader(hdrReader, ref numValues, ref encoding);
                        break;
                    case 8 when fType == ThriftCompactCodec.Struct:
                        ParseDataPageV2Header(hdrReader, ref numValues, ref encoding, ref defLevelByteLen, ref repLevelByteLen, ref isCompressedV2);
                        break;
                    default:
                        hdrReader.SkipField(fType);
                        break;
                }
            }
            offset += hdrReader.Position;
            if (compressedSize < 0 || uncompressedSize < 0 || uncompressedSize > _maxPageUncompressedBytes
                || offset + compressedSize > chunkBytes.Length)
            {
                throw new InvalidDataException("Invalid Parquet page sizes.");
            }
            ReadOnlySpan<byte> pageSpan = chunkBytes.Span.Slice(offset, compressedSize);
            offset += compressedSize;

            if (pageType == 2)
            {
                byte[] dictRaw = DecompressPage(pageSpan, codec, uncompressedSize);
                dictionary = DecodePlainValues(column, numValues, dictRaw);
                continue;
            }
            if (pageType != 0 && pageType != 3)
            {
                continue;
            }
            if (numValues < 0 || outRow + numValues > rowCount)
            {
                throw new InvalidDataException("Parquet data page value count exceeds row group size.");
            }

            if (pageType == 3)
            {
                int levelsLen = checked(repLevelByteLen + defLevelByteLen);
                if (levelsLen > pageSpan.Length)
                {
                    throw new InvalidDataException("DataPageV2 level bytes exceed page size.");
                }
                int[] defs = new int[numValues];
                if (column.Nullable && defLevelByteLen > 0)
                {
                    ParquetRleCodec.ReadHybrid(pageSpan.Slice(repLevelByteLen, defLevelByteLen), 1, numValues, defs, hasLengthPrefix: false);
                }
                else
                {
                    Array.Fill(defs, 1);
                }
                ReadOnlySpan<byte> valueCompressed = pageSpan.Slice(levelsLen);
                int valueUncompressedLen = Math.Max(0, uncompressedSize - levelsLen);
                byte[] valueRaw = isCompressedV2 && codec != ParquetCompressionKind.Uncompressed
                    ? DecompressPage(valueCompressed, codec, valueUncompressedLen)
                    : valueCompressed.ToArray();
                DecodePageIntoOutput(column, encoding, dictionary, defs, numValues, valueRaw, output, ref outRow);
            }
            else
            {
                byte[] pageRaw = DecompressPage(pageSpan, codec, uncompressedSize);
                ReadOnlySpan<byte> span = pageRaw;
                int cursor = 0;
                int[] defs = new int[numValues];
                if (column.Nullable)
                {
                    cursor = ParquetRleCodec.ReadHybrid(span, 1, numValues, defs, hasLengthPrefix: true);
                }
                else
                {
                    Array.Fill(defs, 1);
                }
                DecodePageIntoOutput(column, encoding, dictionary, defs, numValues, span.Slice(cursor), output, ref outRow);
            }
        }
        if (outRow != rowCount)
        {
            throw new InvalidDataException($"Parquet column '{column.Name}' yielded {outRow} rows, expected {rowCount}.");
        }
        return output;
    }

    private static void DecodePageIntoOutput(
        ParquetSchemaColumn column,
        int encoding,
        ParquetCell[]? dictionary,
        int[] defs,
        int numValues,
        ReadOnlySpan<byte> payload,
        ParquetCell[] output,
        ref int outRow)
    {
        int nonNullCount = 0;
        for (int i = 0; i < numValues; i++)
        {
            if (defs[i] == 1)
            {
                nonNullCount++;
            }
        }
        if (encoding is 2 or 8)
        {
            if (dictionary is null)
            {
                throw new InvalidDataException("Parquet dictionary-encoded page without dictionary page.");
            }
            int[] indices = new int[nonNullCount];
            if (nonNullCount > 0)
            {
                if (payload.Length < 1)
                {
                    throw new InvalidDataException("Empty dictionary index buffer.");
                }
                int bitWidth = payload[0];
                ParquetRleCodec.ReadHybrid(payload.Slice(1), bitWidth, nonNullCount, indices, hasLengthPrefix: false);
            }
            int idxCursor = 0;
            for (int i = 0; i < numValues; i++)
            {
                if (defs[i] == 0)
                {
                    output[outRow++] = ParquetCell.Null;
                }
                else
                {
                    int dictIndex = indices[idxCursor++];
                    if ((uint)dictIndex >= (uint)dictionary.Length)
                    {
                        throw new InvalidDataException("Parquet dictionary index out of bounds.");
                    }
                    output[outRow++] = dictionary[dictIndex];
                }
            }
            return;
        }
        if (encoding != 0)
        {
            throw new InvalidDataException($"Unsupported Parquet page encoding {encoding}.");
        }
        ParquetCell[] values = DecodePlainValues(column, nonNullCount, payload);
        int valCursor = 0;
        for (int i = 0; i < numValues; i++)
        {
            output[outRow++] = defs[i] == 0 ? ParquetCell.Null : values[valCursor++];
        }
    }

    private static ParquetCell[] DecodePlainValues(ParquetSchemaColumn column, int count, ReadOnlySpan<byte> payload)
    {
        ParquetCell[] values = new ParquetCell[count];
        int offset = 0;
        if (column.PhysicalType == ParquetPhysicalType.Boolean)
        {
            for (int i = 0; i < count; i++)
            {
                int byteIdx = i >> 3;
                int bitIdx = i & 7;
                if (byteIdx >= payload.Length)
                {
                    throw new InvalidDataException("Truncated Parquet boolean values.");
                }
                values[i] = ParquetCell.FromBoolean((payload[byteIdx] & (1 << bitIdx)) != 0);
            }
            return values;
        }
        for (int i = 0; i < count; i++)
        {
            switch (column.PhysicalType)
            {
                case ParquetPhysicalType.Int32:
                    if (offset + 4 > payload.Length) throw new InvalidDataException("Truncated INT32 value.");
                    values[i] = ParquetCell.FromInt64(BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4)));
                    offset += 4;
                    break;
                case ParquetPhysicalType.Int64:
                    if (offset + 8 > payload.Length) throw new InvalidDataException("Truncated INT64 value.");
                    long v64 = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(offset, 8));
                    offset += 8;
                    if (column.Kind == ParquetColumnKind.TimestampMillisUtc)
                    {
                        values[i] = ParquetCell.FromTimestampUtc(DateTimeOffset.FromUnixTimeMilliseconds(v64).UtcDateTime);
                    }
                    else if (column.Kind == ParquetColumnKind.TimestampMicrosUtc)
                    {
                        values[i] = ParquetCell.FromTimestampUtc(DateTimeOffset.FromUnixTimeMilliseconds(v64 / 1000).UtcDateTime);
                    }
                    else
                    {
                        values[i] = ParquetCell.FromInt64(v64);
                    }
                    break;
                case ParquetPhysicalType.Int96:
                    if (offset + 12 > payload.Length) throw new InvalidDataException("Truncated INT96 value.");
                    long nanosOfDay = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(offset, 8));
                    int julianDay = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset + 8, 4));
                    offset += 12;
                    long unixDays = (long)julianDay - 2_440_588L;
                    DateTime ts = DateTime.UnixEpoch.AddDays(unixDays).AddTicks(nanosOfDay / 100L);
                    values[i] = ParquetCell.FromTimestampUtc(ts);
                    break;
                case ParquetPhysicalType.Float:
                    if (offset + 4 > payload.Length) throw new InvalidDataException("Truncated FLOAT value.");
                    int fBits = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
                    values[i] = ParquetCell.FromDouble(BitConverter.Int32BitsToSingle(fBits));
                    offset += 4;
                    break;
                case ParquetPhysicalType.Double:
                    if (offset + 8 > payload.Length) throw new InvalidDataException("Truncated DOUBLE value.");
                    long dBits = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(offset, 8));
                    values[i] = ParquetCell.FromDouble(BitConverter.Int64BitsToDouble(dBits));
                    offset += 8;
                    break;
                case ParquetPhysicalType.ByteArray:
                    if (offset + 4 > payload.Length) throw new InvalidDataException("Truncated BYTE_ARRAY length.");
                    int bLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
                    offset += 4;
                    if (bLen < 0 || offset + bLen > payload.Length) throw new InvalidDataException("Invalid BYTE_ARRAY length.");
                    values[i] = ParquetCell.FromString(Encoding.UTF8.GetString(payload.Slice(offset, bLen)));
                    offset += bLen;
                    break;
                case ParquetPhysicalType.FixedLenByteArray:
                    int fLen = column.FixedByteLength;
                    if (fLen <= 0 || offset + fLen > payload.Length) throw new InvalidDataException("Invalid FIXED_LEN_BYTE_ARRAY.");
                    values[i] = ParquetCell.FromString(Convert.ToHexString(payload.Slice(offset, fLen)));
                    offset += fLen;
                    break;
                default:
                    throw new InvalidDataException($"Unsupported Parquet physical type {column.PhysicalType}.");
            }
        }
        return values;
    }

    private static byte[] DecompressPage(ReadOnlySpan<byte> compressed, ParquetCompressionKind codec, int expectedUncompressed)
    {
        switch (codec)
        {
            case ParquetCompressionKind.Uncompressed:
                if (compressed.Length != expectedUncompressed)
                {
                    throw new InvalidDataException("Uncompressed Parquet page length mismatch.");
                }
                return compressed.ToArray();
            case ParquetCompressionKind.Snappy:
            {
                byte[] output = new byte[expectedUncompressed];
                int actual = SnappyBlockCodec.Decompress(compressed, output);
                if (actual != expectedUncompressed)
                {
                    throw new InvalidDataException("Snappy Parquet page length mismatch.");
                }
                return output;
            }
            case ParquetCompressionKind.Gzip:
            {
                using MemoryStream src = new(compressed.ToArray());
                using GZipStream gz = new(src, CompressionMode.Decompress);
                return ReadExactBounded(gz, expectedUncompressed);
            }
            case ParquetCompressionKind.Zstd:
            {
                byte[] output = new byte[expectedUncompressed];
                using Decompressor decompressor = new();
                int actual = decompressor.Unwrap(compressed, output);
                if (actual != expectedUncompressed)
                {
                    throw new InvalidDataException("Zstd Parquet page length mismatch.");
                }
                return output;
            }
            default:
                throw new InvalidDataException($"Unsupported Parquet page codec {codec}.");
        }
    }

    private static byte[] ReadExactBounded(Stream stream, int expectedLength)
    {
        byte[] result = new byte[expectedLength];
        int total = 0;
        while (total < expectedLength)
        {
            int n = stream.Read(result, total, expectedLength - total);
            if (n == 0)
            {
                throw new InvalidDataException("Truncated compressed Parquet page.");
            }
            total += n;
        }
        int extra = stream.ReadByte();
        if (extra != -1)
        {
            throw new InvalidDataException("Decompressed Parquet page exceeded declared header length.");
        }
        return result;
    }

    private static void ParseSchemaList(ThriftCompactCodec.Reader reader, List<ParquetSchemaColumn> output)
    {
        (byte elemType, int count) = reader.ReadListHeader();
        if (elemType != ThriftCompactCodec.Struct || count <= 0 || count > MaxColumns + 1)
        {
            throw new InvalidDataException("Invalid Parquet schema element list.");
        }
        bool skippedRoot = false;
        for (int i = 0; i < count; i++)
        {
            int physType = -1;
            int typeLen = 0;
            int repetition = 0;
            string name = string.Empty;
            int? numChildren = null;
            int? converted = null;
            bool logicalMillis = false;
            bool logicalMicros = false;
            int last = 0;
            while (reader.ReadFieldHeader(ref last, out int fId, out byte fType))
            {
                switch (fId)
                {
                    case 1 when fType == ThriftCompactCodec.I32:
                        physType = reader.ReadI32ZigZag();
                        break;
                    case 2 when fType == ThriftCompactCodec.I32:
                        typeLen = reader.ReadI32ZigZag();
                        break;
                    case 3 when fType == ThriftCompactCodec.I32:
                        repetition = reader.ReadI32ZigZag();
                        break;
                    case 4 when fType == ThriftCompactCodec.Binary:
                        name = reader.ReadString();
                        break;
                    case 5 when fType == ThriftCompactCodec.I32:
                        numChildren = reader.ReadI32ZigZag();
                        break;
                    case 6 when fType == ThriftCompactCodec.I32:
                        converted = reader.ReadI32ZigZag();
                        break;
                    case 10 when fType == ThriftCompactCodec.Struct:
                        ParseLogicalTimestamp(reader, ref logicalMillis, ref logicalMicros);
                        break;
                    default:
                        reader.SkipField(fType);
                        break;
                }
            }
            if (!skippedRoot && numChildren.HasValue && physType < 0)
            {
                skippedRoot = true;
                continue;
            }
            if (numChildren.HasValue && numChildren.Value > 0)
            {
                throw new InvalidDataException("Nested Parquet group columns are unsupported.");
            }
            ParquetColumnKind kind = ResolveColumnKind(physType, converted, logicalMillis, logicalMicros);
            output.Add(new ParquetSchemaColumn(name, kind, physType, repetition != 0, typeLen));
        }
    }

    private static void ParseLogicalTimestamp(ThriftCompactCodec.Reader reader, ref bool millis, ref bool micros)
    {
        int last = 0;
        while (reader.ReadFieldHeader(ref last, out int fId, out byte fType))
        {
            if (fId == 5 && fType == ThriftCompactCodec.Struct)
            {
                int tsLast = 0;
                while (reader.ReadFieldHeader(ref tsLast, out int tsId, out byte tsType))
                {
                    if (tsId == 2 && tsType == ThriftCompactCodec.Struct)
                    {
                        int uLast = 0;
                        while (reader.ReadFieldHeader(ref uLast, out int uId, out byte uType))
                        {
                            if (uId == 1) millis = true;
                            else if (uId == 2) micros = true;
                            reader.SkipField(uType);
                        }
                    }
                    else
                    {
                        reader.SkipField(tsType);
                    }
                }
            }
            else
            {
                reader.SkipField(fType);
            }
        }
    }

    private static ParquetColumnKind ResolveColumnKind(int physType, int? converted, bool logicalMillis, bool logicalMicros) =>
        physType switch
        {
            ParquetPhysicalType.Boolean => ParquetColumnKind.Boolean,
            ParquetPhysicalType.Int32 => ParquetColumnKind.Int32,
            ParquetPhysicalType.Int64 when converted == 9 || logicalMillis => ParquetColumnKind.TimestampMillisUtc,
            ParquetPhysicalType.Int64 when converted == 10 || logicalMicros => ParquetColumnKind.TimestampMicrosUtc,
            ParquetPhysicalType.Int64 => ParquetColumnKind.Int64,
            ParquetPhysicalType.Int96 => ParquetColumnKind.Int96Timestamp,
            ParquetPhysicalType.Float => ParquetColumnKind.Float,
            ParquetPhysicalType.Double => ParquetColumnKind.Double,
            _ => ParquetColumnKind.String,
        };

    private static void ParseRowGroupList(ThriftCompactCodec.Reader reader, List<ParquetRowGroupMeta> output)
    {
        (byte elemType, int count) = reader.ReadListHeader();
        if (elemType != ThriftCompactCodec.Struct || count < 0 || count > MaxRowGroups)
        {
            throw new InvalidDataException("Invalid Parquet row group list.");
        }
        for (int g = 0; g < count; g++)
        {
            List<ParquetColumnChunkMeta> cols = [];
            long numRows = 0;
            int last = 0;
            while (reader.ReadFieldHeader(ref last, out int fId, out byte fType))
            {
                switch (fId)
                {
                    case 1 when fType == ThriftCompactCodec.List:
                        ParseColumnChunks(reader, cols);
                        break;
                    case 3 when fType == ThriftCompactCodec.I64:
                        numRows = reader.ReadI64ZigZag();
                        break;
                    default:
                        reader.SkipField(fType);
                        break;
                }
            }
            output.Add(new ParquetRowGroupMeta(numRows, cols));
        }
    }

    private static void ParseColumnChunks(ThriftCompactCodec.Reader reader, List<ParquetColumnChunkMeta> output)
    {
        (byte elemType, int count) = reader.ReadListHeader();
        if (elemType != ThriftCompactCodec.Struct || count < 0 || count > MaxColumns)
        {
            throw new InvalidDataException("Invalid Parquet column chunk list.");
        }
        for (int c = 0; c < count; c++)
        {
            ParquetColumnChunkMeta? meta = null;
            int last = 0;
            while (reader.ReadFieldHeader(ref last, out int fId, out byte fType))
            {
                if (fId == 3 && fType == ThriftCompactCodec.Struct)
                {
                    meta = ParseColumnMetaData(reader);
                }
                else
                {
                    reader.SkipField(fType);
                }
            }
            if (meta is null)
            {
                throw new InvalidDataException("Column chunk missing metadata.");
            }
            output.Add(meta);
        }
    }

    private static ParquetColumnChunkMeta ParseColumnMetaData(ThriftCompactCodec.Reader reader)
    {
        int physType = -1;
        string pathName = string.Empty;
        ParquetCompressionKind codec = ParquetCompressionKind.Uncompressed;
        long numValues = 0;
        long totalCompressed = 0;
        long dataPageOffset = 0;
        long? dictPageOffset = null;
        int last = 0;
        while (reader.ReadFieldHeader(ref last, out int fId, out byte fType))
        {
            switch (fId)
            {
                case 1 when fType == ThriftCompactCodec.I32:
                    physType = reader.ReadI32ZigZag();
                    break;
                case 3 when fType == ThriftCompactCodec.List:
                {
                    (byte pathType, int pathCount) = reader.ReadListHeader();
                    for (int p = 0; p < pathCount; p++)
                    {
                        string part = pathType == ThriftCompactCodec.Binary ? reader.ReadString() : string.Empty;
                        if (p == pathCount - 1)
                        {
                            pathName = part;
                        }
                    }
                    break;
                }
                case 4 when fType == ThriftCompactCodec.I32:
                    codec = (ParquetCompressionKind)reader.ReadI32ZigZag();
                    break;
                case 5 when fType == ThriftCompactCodec.I64:
                    numValues = reader.ReadI64ZigZag();
                    break;
                case 7 when fType == ThriftCompactCodec.I64:
                    totalCompressed = reader.ReadI64ZigZag();
                    break;
                case 9 when fType == ThriftCompactCodec.I64:
                    dataPageOffset = reader.ReadI64ZigZag();
                    break;
                case 11 when fType == ThriftCompactCodec.I64:
                    dictPageOffset = reader.ReadI64ZigZag();
                    break;
                default:
                    reader.SkipField(fType);
                    break;
            }
        }
        return new ParquetColumnChunkMeta(physType, pathName, codec, numValues, totalCompressed, dataPageOffset, dictPageOffset);
    }

    private static void ParseDataPageV1Header(ThriftCompactCodec.Reader reader, ref int numValues, ref int encoding)
    {
        int last = 0;
        while (reader.ReadFieldHeader(ref last, out int fId, out byte fType))
        {
            if (fId == 1 && fType == ThriftCompactCodec.I32) numValues = reader.ReadI32ZigZag();
            else if (fId == 2 && fType == ThriftCompactCodec.I32) encoding = reader.ReadI32ZigZag();
            else reader.SkipField(fType);
        }
    }

    private static void ParseDictionaryPageHeader(ThriftCompactCodec.Reader reader, ref int numValues, ref int encoding)
    {
        int last = 0;
        while (reader.ReadFieldHeader(ref last, out int fId, out byte fType))
        {
            if (fId == 1 && fType == ThriftCompactCodec.I32) numValues = reader.ReadI32ZigZag();
            else if (fId == 2 && fType == ThriftCompactCodec.I32) encoding = reader.ReadI32ZigZag();
            else reader.SkipField(fType);
        }
    }

    private static void ParseDataPageV2Header(
        ThriftCompactCodec.Reader reader,
        ref int numValues,
        ref int encoding,
        ref int defLen,
        ref int repLen,
        ref bool isCompressed)
    {
        int last = 0;
        while (reader.ReadFieldHeader(ref last, out int fId, out byte fType))
        {
            switch (fId)
            {
                case 1 when fType == ThriftCompactCodec.I32:
                    numValues = reader.ReadI32ZigZag();
                    break;
                case 4 when fType == ThriftCompactCodec.I32:
                    encoding = reader.ReadI32ZigZag();
                    break;
                case 5 when fType == ThriftCompactCodec.I32:
                    defLen = reader.ReadI32ZigZag();
                    break;
                case 6 when fType == ThriftCompactCodec.I32:
                    repLen = reader.ReadI32ZigZag();
                    break;
                case 7 when fType is ThriftCompactCodec.BoolTrue or ThriftCompactCodec.BoolFalse:
                    isCompressed = fType == ThriftCompactCodec.BoolTrue;
                    break;
                default:
                    reader.SkipField(fType);
                    break;
            }
        }
    }
}
