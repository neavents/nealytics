namespace Nealytics.Engine.Infrastructure.Serialization.Parquet;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ZstdSharp;

public sealed class ParquetStreamWriter : IAsyncDisposable
{
    private static ReadOnlySpan<byte> Magic => "PAR1"u8;

    private readonly Stream _stream;
    private readonly IReadOnlyList<ParquetColumnSpec> _columns;
    private readonly ParquetCompressionKind _compression;
    private readonly int _maxRowsPerGroup;
    private readonly List<ParquetCell>[] _buffers;
    private readonly List<(long TotalByteSize, long NumRows, List<(int Type, string Name, long FileOffset, long NumValues, long Uncompressed, long Compressed, long DataPageOffset)> Chunks)> _rowGroups = [];
    private int _bufferedRows;
    private long _totalRows;
    private long _position;
    private bool _headerWritten;
    private bool _completed;

    public ParquetStreamWriter(
        Stream stream,
        IReadOnlyList<ParquetColumnSpec> columns,
        ParquetCompressionKind compression = ParquetCompressionKind.Snappy,
        int maxRowsPerGroup = 10_000)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0 || columns.Count > 256)
        {
            throw new ArgumentOutOfRangeException(nameof(columns), "Parquet table must declare between 1 and 256 columns.");
        }
        if (maxRowsPerGroup < 1 || maxRowsPerGroup > 1_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRowsPerGroup));
        }
        _stream = stream;
        _columns = columns;
        _compression = compression;
        _maxRowsPerGroup = maxRowsPerGroup;
        _buffers = new List<ParquetCell>[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            _buffers[i] = new List<ParquetCell>(Math.Min(maxRowsPerGroup, 256));
        }
    }

    public async ValueTask WriteRowAsync(IReadOnlyList<ParquetCell> row, CancellationToken cancellationToken)
    {
        if (_completed)
        {
            throw new InvalidOperationException("Parquet writer is already completed.");
        }
        if (row.Count != _columns.Count)
        {
            throw new ArgumentException($"Expected {_columns.Count} columns in row, got {row.Count}.", nameof(row));
        }
        await EnsureHeaderAsync(cancellationToken).ConfigureAwait(false);
        for (int i = 0; i < _columns.Count; i++)
        {
            _buffers[i].Add(row[i]);
        }
        _bufferedRows++;
        _totalRows++;
        if (_bufferedRows >= _maxRowsPerGroup)
        {
            await FlushRowGroupAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask CompleteAsync(CancellationToken cancellationToken)
    {
        if (_completed)
        {
            return;
        }
        await EnsureHeaderAsync(cancellationToken).ConfigureAwait(false);
        if (_bufferedRows > 0)
        {
            await FlushRowGroupAsync(cancellationToken).ConfigureAwait(false);
        }
        ArrayBufferWriter<byte> footer = new(1024);
        WriteFileMetaData(footer);
        await WriteBufferAsync(footer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        byte[] tail = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(tail.AsSpan(0, 4), footer.WrittenCount);
        Magic.CopyTo(tail.AsSpan(4, 4));
        await WriteBufferAsync(tail, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        _completed = true;
    }

    public ValueTask DisposeAsync()
    {
        for (int i = 0; i < _buffers.Length; i++)
        {
            _buffers[i].Clear();
        }
        return ValueTask.CompletedTask;
    }

    private async ValueTask EnsureHeaderAsync(CancellationToken cancellationToken)
    {
        if (_headerWritten)
        {
            return;
        }
        byte[] magic = Magic.ToArray();
        await _stream.WriteAsync(magic, cancellationToken).ConfigureAwait(false);
        _position += magic.Length;
        _headerWritten = true;
    }

    private async ValueTask FlushRowGroupAsync(CancellationToken cancellationToken)
    {
        int rowCount = _bufferedRows;
        long groupBytes = 0;
        List<(int Type, string Name, long FileOffset, long NumValues, long Uncompressed, long Compressed, long DataPageOffset)> chunks = new(_columns.Count);
        bool[] present = ArrayPool<bool>.Shared.Rent(rowCount);
        try
        {
            for (int colIdx = 0; colIdx < _columns.Count; colIdx++)
            {
                ParquetColumnSpec col = _columns[colIdx];
                List<ParquetCell> cells = _buffers[colIdx];
                ArrayBufferWriter<byte> rawPage = new(Math.Max(64, rowCount * 8));
                if (col.Nullable)
                {
                    for (int r = 0; r < rowCount; r++)
                    {
                        present[r] = !cells[r].IsNull;
                    }
                    ParquetRleCodec.WriteBitWidth1DefinitionLevels(rawPage, present.AsSpan(0, rowCount));
                }
                EncodeValues(rawPage, col.Kind, col.Nullable, cells);
                byte[] compressedPayload = CompressPayload(rawPage.WrittenSpan, _compression);
                ArrayBufferWriter<byte> pageHeader = new(64);
                WriteDataPageHeader(pageHeader, rowCount, rawPage.WrittenCount, compressedPayload.Length);

                long dataPageOffset = _position;
                long totalHeaderAndPayload = pageHeader.WrittenCount + compressedPayload.Length;
                await WriteBufferAsync(pageHeader.WrittenMemory, cancellationToken).ConfigureAwait(false);
                await WriteBufferAsync(compressedPayload, cancellationToken).ConfigureAwait(false);

                int physType = ParquetPhysicalType.ForKind(col.Kind);
                long headerPlusPageUncompressed = pageHeader.WrittenCount + rawPage.WrittenCount;
                chunks.Add((physType, col.Name, dataPageOffset, rowCount, headerPlusPageUncompressed, totalHeaderAndPayload, dataPageOffset));
                groupBytes += headerPlusPageUncompressed;
                cells.Clear();
            }
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(present, clearArray: false);
        }
        _rowGroups.Add((groupBytes, rowCount, chunks));
        _bufferedRows = 0;
    }

    private static void EncodeValues(
        ArrayBufferWriter<byte> writer,
        ParquetColumnKind kind,
        bool nullable,
        List<ParquetCell> cells)
    {
        if (kind == ParquetColumnKind.Boolean)
        {
            byte current = 0;
            int bitPos = 0;
            for (int i = 0; i < cells.Count; i++)
            {
                if (nullable && cells[i].IsNull)
                {
                    continue;
                }
                if (cells[i].BooleanValue)
                {
                    current |= (byte)(1 << bitPos);
                }
                bitPos++;
                if (bitPos == 8)
                {
                    ThriftCompactCodec.WriteByte(writer, current);
                    current = 0;
                    bitPos = 0;
                }
            }
            if (bitPos > 0)
            {
                ThriftCompactCodec.WriteByte(writer, current);
            }
            return;
        }
        for (int i = 0; i < cells.Count; i++)
        {
            ParquetCell cell = cells[i];
            if (nullable && cell.IsNull)
            {
                continue;
            }
            switch (kind)
            {
                case ParquetColumnKind.String:
                {
                    string text = cell.StringValue ?? string.Empty;
                    int byteLen = Encoding.UTF8.GetByteCount(text);
                    Span<byte> span = writer.GetSpan(4 + byteLen);
                    BinaryPrimitives.WriteInt32LittleEndian(span.Slice(0, 4), byteLen);
                    if (byteLen > 0)
                    {
                        Encoding.UTF8.GetBytes(text, span.Slice(4, byteLen));
                    }
                    writer.Advance(4 + byteLen);
                    break;
                }
                case ParquetColumnKind.Int64:
                case ParquetColumnKind.TimestampMillisUtc:
                {
                    Span<byte> span = writer.GetSpan(8);
                    BinaryPrimitives.WriteInt64LittleEndian(span, kind == ParquetColumnKind.Int64 ? cell.Int64Value : cell.TimestampMillis);
                    writer.Advance(8);
                    break;
                }
                case ParquetColumnKind.Double:
                {
                    Span<byte> span = writer.GetSpan(8);
                    BinaryPrimitives.WriteInt64LittleEndian(span, BitConverter.DoubleToInt64Bits(cell.DoubleValue));
                    writer.Advance(8);
                    break;
                }
                case ParquetColumnKind.Int32:
                {
                    Span<byte> span = writer.GetSpan(4);
                    BinaryPrimitives.WriteInt32LittleEndian(span, (int)cell.Int64Value);
                    writer.Advance(4);
                    break;
                }
                case ParquetColumnKind.Float:
                {
                    Span<byte> span = writer.GetSpan(4);
                    BinaryPrimitives.WriteInt32LittleEndian(span, BitConverter.SingleToInt32Bits((float)cell.DoubleValue));
                    writer.Advance(4);
                    break;
                }
                default:
                    throw new InvalidOperationException($"Unsupported Parquet writer column kind {kind}.");
            }
        }
    }

    private static byte[] CompressPayload(ReadOnlySpan<byte> raw, ParquetCompressionKind compression)
    {
        switch (compression)
        {
            case ParquetCompressionKind.Uncompressed:
                return raw.ToArray();
            case ParquetCompressionKind.Snappy:
                return SnappyBlockCodec.Compress(raw);
            case ParquetCompressionKind.Gzip:
            {
                using MemoryStream ms = new();
                using (GZipStream gz = new(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    gz.Write(raw);
                }
                return ms.ToArray();
            }
            case ParquetCompressionKind.Zstd:
            {
                using Compressor compressor = new(3);
                return compressor.Wrap(raw).ToArray();
            }
            default:
                throw new InvalidOperationException($"Unsupported Parquet compression {compression}.");
        }
    }

    private static void WriteDataPageHeader(IBufferWriter<byte> writer, int numValues, int uncompressedSize, int compressedSize)
    {
        int last = 0;
        ThriftCompactCodec.WriteI32Field(writer, ref last, 1, 0);
        ThriftCompactCodec.WriteI32Field(writer, ref last, 2, uncompressedSize);
        ThriftCompactCodec.WriteI32Field(writer, ref last, 3, compressedSize);
        ThriftCompactCodec.WriteFieldHeader(writer, ref last, 5, ThriftCompactCodec.Struct);
        int inner = 0;
        ThriftCompactCodec.WriteI32Field(writer, ref inner, 1, numValues);
        ThriftCompactCodec.WriteI32Field(writer, ref inner, 2, 0);
        ThriftCompactCodec.WriteI32Field(writer, ref inner, 3, 3);
        ThriftCompactCodec.WriteI32Field(writer, ref inner, 4, 3);
        ThriftCompactCodec.WriteStop(writer);
        ThriftCompactCodec.WriteStop(writer);
    }

    private void WriteFileMetaData(IBufferWriter<byte> writer)
    {
        int last = 0;
        ThriftCompactCodec.WriteI32Field(writer, ref last, 1, 1);

        ThriftCompactCodec.WriteFieldHeader(writer, ref last, 2, ThriftCompactCodec.List);
        ThriftCompactCodec.WriteListHeader(writer, ThriftCompactCodec.Struct, _columns.Count + 1);

        int rootLast = 0;
        ThriftCompactCodec.WriteStringField(writer, ref rootLast, 4, "nealytics_schema");
        ThriftCompactCodec.WriteI32Field(writer, ref rootLast, 5, _columns.Count);
        ThriftCompactCodec.WriteStop(writer);

        for (int i = 0; i < _columns.Count; i++)
        {
            ParquetColumnSpec col = _columns[i];
            int elemLast = 0;
            ThriftCompactCodec.WriteI32Field(writer, ref elemLast, 1, ParquetPhysicalType.ForKind(col.Kind));
            ThriftCompactCodec.WriteI32Field(writer, ref elemLast, 3, col.Nullable ? 1 : 0);
            ThriftCompactCodec.WriteStringField(writer, ref elemLast, 4, col.Name);
            int? converted = ParquetPhysicalType.ConvertedTypeForKind(col.Kind);
            if (converted.HasValue)
            {
                ThriftCompactCodec.WriteI32Field(writer, ref elemLast, 6, converted.Value);
            }
            ThriftCompactCodec.WriteStop(writer);
        }

        ThriftCompactCodec.WriteI64Field(writer, ref last, 3, _totalRows);

        ThriftCompactCodec.WriteFieldHeader(writer, ref last, 4, ThriftCompactCodec.List);
        ThriftCompactCodec.WriteListHeader(writer, ThriftCompactCodec.Struct, _rowGroups.Count);
        for (int g = 0; g < _rowGroups.Count; g++)
        {
            (long totalByteSize, long numRows, List<(int Type, string Name, long FileOffset, long NumValues, long Uncompressed, long Compressed, long DataPageOffset)> chunks) = _rowGroups[g];
            int rgLast = 0;
            ThriftCompactCodec.WriteFieldHeader(writer, ref rgLast, 1, ThriftCompactCodec.List);
            ThriftCompactCodec.WriteListHeader(writer, ThriftCompactCodec.Struct, chunks.Count);
            for (int c = 0; c < chunks.Count; c++)
            {
                (int type, string name, long fileOffset, long numValues, long uncompressed, long compressed, long dataPageOffset) = chunks[c];
                int ccLast = 0;
                ThriftCompactCodec.WriteI64Field(writer, ref ccLast, 2, fileOffset);
                ThriftCompactCodec.WriteFieldHeader(writer, ref ccLast, 3, ThriftCompactCodec.Struct);
                int cmLast = 0;
                ThriftCompactCodec.WriteI32Field(writer, ref cmLast, 1, type);
                ThriftCompactCodec.WriteFieldHeader(writer, ref cmLast, 2, ThriftCompactCodec.List);
                ThriftCompactCodec.WriteListHeader(writer, ThriftCompactCodec.I32, 2);
                ThriftCompactCodec.WriteVarInt32(writer, ThriftCompactCodec.EncodeZigZag32(0));
                ThriftCompactCodec.WriteVarInt32(writer, ThriftCompactCodec.EncodeZigZag32(3));
                ThriftCompactCodec.WriteFieldHeader(writer, ref cmLast, 3, ThriftCompactCodec.List);
                ThriftCompactCodec.WriteListHeader(writer, ThriftCompactCodec.Binary, 1);
                ThriftCompactCodec.WriteString(writer, name);
                ThriftCompactCodec.WriteI32Field(writer, ref cmLast, 4, (int)_compression);
                ThriftCompactCodec.WriteI64Field(writer, ref cmLast, 5, numValues);
                ThriftCompactCodec.WriteI64Field(writer, ref cmLast, 6, uncompressed);
                ThriftCompactCodec.WriteI64Field(writer, ref cmLast, 7, compressed);
                ThriftCompactCodec.WriteI64Field(writer, ref cmLast, 9, dataPageOffset);
                ThriftCompactCodec.WriteStop(writer);
                ThriftCompactCodec.WriteStop(writer);
            }
            ThriftCompactCodec.WriteI64Field(writer, ref rgLast, 2, totalByteSize);
            ThriftCompactCodec.WriteI64Field(writer, ref rgLast, 3, numRows);
            ThriftCompactCodec.WriteStop(writer);
        }

        ThriftCompactCodec.WriteStringField(writer, ref last, 6, "Nealytics.Engine");
        ThriftCompactCodec.WriteStop(writer);
    }

    private async ValueTask WriteBufferAsync(ReadOnlyMemory<byte> memory, CancellationToken cancellationToken)
    {
        if (memory.IsEmpty)
        {
            return;
        }
        await _stream.WriteAsync(memory, cancellationToken).ConfigureAwait(false);
        _position += memory.Length;
    }
}
