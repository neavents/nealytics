namespace Nealytics.Engine.Infrastructure.Serialization;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

public sealed class TabularTable
{
    public TabularTable(IReadOnlyList<ParquetColumnSpec> columns, IReadOnlyList<IReadOnlyList<ParquetCell>> rows)
    {
        Columns = columns;
        Rows = rows;
    }

    public IReadOnlyList<ParquetColumnSpec> Columns { get; }
    public IReadOnlyList<IReadOnlyList<ParquetCell>> Rows { get; }
}

public sealed class TabularHttpResult : IResult
{
    private readonly AnalyticsOutputFormatKind _format;
    private readonly TabularTable _table;

    public TabularHttpResult(AnalyticsOutputFormatKind format, TabularTable table)
    {
        _format = format;
        _table = table;
    }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = AnalyticsOutputNegotiation.ContentTypeFor(_format);
        await TabularOutputWriter.WriteAsync(
            httpContext.Response.Body,
            _format,
            _table,
            httpContext.RequestAborted).ConfigureAwait(false);
    }
}

public static class TabularOutputWriter
{
    public static Task WriteAsync(
        Stream stream,
        AnalyticsOutputFormatKind format,
        TabularTable table,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(table);
        return format switch
        {
            AnalyticsOutputFormatKind.Csv => WriteCsvAsync(stream, table, cancellationToken),
            AnalyticsOutputFormatKind.Ndjson => WriteNdjsonAsync(stream, table, cancellationToken),
            AnalyticsOutputFormatKind.Parquet => WriteParquetAsync(stream, table, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "TabularOutputWriter handles csv, ndjson, and parquet."),
        };
    }

    private static async Task WriteCsvAsync(Stream stream, TabularTable table, CancellationToken cancellationToken)
    {
        ArrayBufferWriter<byte> buffer = new(4096);
        for (int c = 0; c < table.Columns.Count; c++)
        {
            if (c > 0)
            {
                WriteAsciiByte(buffer, (byte)',');
            }
            WriteCsvField(buffer, table.Columns[c].Name);
        }
        WriteAsciiByte(buffer, (byte)'\n');

        for (int r = 0; r < table.Rows.Count; r++)
        {
            IReadOnlyList<ParquetCell> row = table.Rows[r];
            for (int c = 0; c < table.Columns.Count; c++)
            {
                if (c > 0)
                {
                    WriteAsciiByte(buffer, (byte)',');
                }
                WriteCsvCell(buffer, table.Columns[c].Kind, row[c]);
            }
            WriteAsciiByte(buffer, (byte)'\n');
            if (buffer.WrittenCount >= 16_384)
            {
                await stream.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
                buffer.Clear();
            }
        }
        if (buffer.WrittenCount > 0)
        {
            await stream.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteNdjsonAsync(Stream stream, TabularTable table, CancellationToken cancellationToken)
    {
        ArrayBufferWriter<byte> buffer = new(4096);
        using Utf8JsonWriter json = new(buffer);
        for (int r = 0; r < table.Rows.Count; r++)
        {
            IReadOnlyList<ParquetCell> row = table.Rows[r];
            json.WriteStartObject();
            for (int c = 0; c < table.Columns.Count; c++)
            {
                ParquetColumnSpec col = table.Columns[c];
                ParquetCell cell = row[c];
                if (cell.IsNull)
                {
                    json.WriteNull(col.Name);
                    continue;
                }
                switch (col.Kind)
                {
                    case ParquetColumnKind.String:
                        json.WriteString(col.Name, cell.StringValue ?? string.Empty);
                        break;
                    case ParquetColumnKind.Int64:
                    case ParquetColumnKind.Int32:
                        json.WriteNumber(col.Name, cell.Int64Value);
                        break;
                    case ParquetColumnKind.Double:
                    case ParquetColumnKind.Float:
                        if (double.IsFinite(cell.DoubleValue))
                        {
                            json.WriteNumber(col.Name, cell.DoubleValue);
                        }
                        else
                        {
                            json.WriteNull(col.Name);
                        }
                        break;
                    case ParquetColumnKind.Boolean:
                        json.WriteBoolean(col.Name, cell.BooleanValue);
                        break;
                    case ParquetColumnKind.TimestampMillisUtc:
                    case ParquetColumnKind.TimestampMicrosUtc:
                    case ParquetColumnKind.Int96Timestamp:
                        json.WriteString(
                            col.Name,
                            DateTimeOffset.FromUnixTimeMilliseconds(cell.TimestampMillis).UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                        break;
                }
            }
            json.WriteEndObject();
            json.Flush();
            json.Reset();
            WriteAsciiByte(buffer, (byte)'\n');
            if (buffer.WrittenCount >= 16_384)
            {
                await stream.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
                buffer.Clear();
            }
        }
        if (buffer.WrittenCount > 0)
        {
            await stream.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteParquetAsync(Stream stream, TabularTable table, CancellationToken cancellationToken)
    {
        await using ParquetStreamWriter writer = new(stream, table.Columns, ParquetCompressionKind.Snappy);
        for (int r = 0; r < table.Rows.Count; r++)
        {
            await writer.WriteRowAsync(table.Rows[r], cancellationToken).ConfigureAwait(false);
        }
        await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void WriteCsvCell(ArrayBufferWriter<byte> buffer, ParquetColumnKind kind, ParquetCell cell)
    {
        if (cell.IsNull)
        {
            return;
        }
        string formatted = kind switch
        {
            ParquetColumnKind.String => cell.StringValue ?? string.Empty,
            ParquetColumnKind.Int64 or ParquetColumnKind.Int32 => cell.Int64Value.ToString(CultureInfo.InvariantCulture),
            ParquetColumnKind.Double or ParquetColumnKind.Float => cell.DoubleValue.ToString("R", CultureInfo.InvariantCulture),
            ParquetColumnKind.Boolean => cell.BooleanValue ? "true" : "false",
            ParquetColumnKind.TimestampMillisUtc or ParquetColumnKind.TimestampMicrosUtc or ParquetColumnKind.Int96Timestamp =>
                DateTimeOffset.FromUnixTimeMilliseconds(cell.TimestampMillis).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            _ => string.Empty,
        };
        WriteCsvField(buffer, formatted);
    }

    private static void WriteCsvField(ArrayBufferWriter<byte> buffer, string text)
    {
        bool needsQuote = text.IndexOfAny([',', '"', '\r', '\n']) >= 0;
        if (!needsQuote)
        {
            WriteUtf8(buffer, text);
            return;
        }
        WriteAsciiByte(buffer, (byte)'"');
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '"')
            {
                WriteAsciiByte(buffer, (byte)'"');
            }
            int charBytes = Encoding.UTF8.GetByteCount(text.AsSpan(i, 1));
            Span<byte> dest = buffer.GetSpan(charBytes);
            Encoding.UTF8.GetBytes(text.AsSpan(i, 1), dest);
            buffer.Advance(charBytes);
        }
        WriteAsciiByte(buffer, (byte)'"');
    }

    private static void WriteUtf8(ArrayBufferWriter<byte> buffer, string text)
    {
        if (text.Length == 0)
        {
            return;
        }
        int len = Encoding.UTF8.GetByteCount(text);
        Span<byte> span = buffer.GetSpan(len);
        Encoding.UTF8.GetBytes(text, span);
        buffer.Advance(len);
    }

    private static void WriteAsciiByte(ArrayBufferWriter<byte> buffer, byte b)
    {
        Span<byte> span = buffer.GetSpan(1);
        span[0] = b;
        buffer.Advance(1);
    }
}
