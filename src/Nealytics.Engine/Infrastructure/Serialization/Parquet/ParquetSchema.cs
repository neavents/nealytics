namespace Nealytics.Engine.Infrastructure.Serialization.Parquet;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;

public enum ParquetColumnKind
{
    String = 0,
    Int64 = 1,
    Double = 2,
    Boolean = 3,
    TimestampMillisUtc = 4,
    Int32 = 5,
    Float = 6,
    TimestampMicrosUtc = 7,
    Int96Timestamp = 8,
}

public enum ParquetCompressionKind
{
    Uncompressed = 0,
    Snappy = 1,
    Gzip = 2,
    Zstd = 6,
}

public sealed record ParquetColumnSpec(string Name, ParquetColumnKind Kind, bool Nullable);

public readonly struct ParquetCell
{
    private readonly long _bits;
    private readonly double _double;
    private readonly string? _text;
    private readonly byte _tag;

    private ParquetCell(byte tag, long bits, double dbl, string? text)
    {
        _tag = tag;
        _bits = bits;
        _double = dbl;
        _text = text;
    }

    public static ParquetCell Null => default;
    public static ParquetCell FromString(string? value) => value is null ? Null : new(1, 0, 0, value);
    public static ParquetCell FromInt64(long value) => new(2, value, 0, null);
    public static ParquetCell FromDouble(double value) => new(3, 0, value, null);
    public static ParquetCell FromBoolean(bool value) => new(4, value ? 1 : 0, 0, null);
    public static ParquetCell FromTimestampUtc(DateTime value) =>
        new(5, new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), 0, null);

    public bool IsNull => _tag == 0;
    public string? StringValue => _tag == 1 ? _text : null;
    public long Int64Value => _bits;
    public double DoubleValue => _double;
    public bool BooleanValue => _bits != 0;
    public long TimestampMillis => _bits;
}

internal static class ParquetPhysicalType
{
    public const int Boolean = 0;
    public const int Int32 = 1;
    public const int Int64 = 2;
    public const int Int96 = 3;
    public const int Float = 4;
    public const int Double = 5;
    public const int ByteArray = 6;
    public const int FixedLenByteArray = 7;

    public static int ForKind(ParquetColumnKind kind) => kind switch
    {
        ParquetColumnKind.Boolean => Boolean,
        ParquetColumnKind.Int32 => Int32,
        ParquetColumnKind.Int64 or ParquetColumnKind.TimestampMillisUtc or ParquetColumnKind.TimestampMicrosUtc => Int64,
        ParquetColumnKind.Int96Timestamp => Int96,
        ParquetColumnKind.Float => Float,
        ParquetColumnKind.Double => Double,
        _ => ByteArray,
    };

    public static int? ConvertedTypeForKind(ParquetColumnKind kind) => kind switch
    {
        ParquetColumnKind.String => 0,
        ParquetColumnKind.TimestampMillisUtc => 9,
        ParquetColumnKind.TimestampMicrosUtc => 10,
        _ => null,
    };
}

internal static class ParquetRleCodec
{
    public static void WriteBitWidth1DefinitionLevels(IBufferWriter<byte> writer, ReadOnlySpan<bool> present)
    {
        ArrayBufferWriter<byte> rleBody = new((present.Length / 8) + 8);
        int bitPackCount = (present.Length + 7) / 8;
        ThriftCompactCodec.WriteVarInt32(rleBody, (uint)((bitPackCount << 1) | 1));
        for (int g = 0; g < bitPackCount; g++)
        {
            byte packed = 0;
            int baseIdx = g * 8;
            for (int b = 0; b < 8 && baseIdx + b < present.Length; b++)
            {
                if (present[baseIdx + b])
                {
                    packed |= (byte)(1 << b);
                }
            }
            ThriftCompactCodec.WriteByte(rleBody, packed);
        }
        Span<byte> lenPrefix = writer.GetSpan(4);
        BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, rleBody.WrittenCount);
        writer.Advance(4);
        ReadOnlySpan<byte> bodySpan = rleBody.WrittenSpan;
        Span<byte> dest = writer.GetSpan(bodySpan.Length);
        bodySpan.CopyTo(dest);
        writer.Advance(bodySpan.Length);
    }

    public static int ReadHybrid(ReadOnlySpan<byte> source, int bitWidth, int count, Span<int> destination, bool hasLengthPrefix)
    {
        if (count < 0 || destination.Length < count)
        {
            throw new InvalidDataException("Invalid RLE destination buffer.");
        }
        if (bitWidth is < 0 or > 32)
        {
            throw new InvalidDataException($"Unsupported Parquet RLE bit width {bitWidth}.");
        }
        int offset = 0;
        if (bitWidth == 0)
        {
            destination.Slice(0, count).Clear();
            if (hasLengthPrefix)
            {
                if (source.Length < 4)
                {
                    throw new InvalidDataException("Truncated RLE length prefix.");
                }
                int len = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(0, 4));
                return 4 + Math.Max(0, len);
            }
            return 0;
        }
        int endLimit = source.Length;
        if (hasLengthPrefix)
        {
            if (source.Length < 4)
            {
                throw new InvalidDataException("Truncated RLE length prefix.");
            }
            int byteLen = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(0, 4));
            if (byteLen < 0 || 4 + byteLen > source.Length)
            {
                throw new InvalidDataException("RLE block length exceeds page bounds.");
            }
            offset = 4;
            endLimit = 4 + byteLen;
        }
        int written = 0;
        int byteWidth = (bitWidth + 7) / 8;
        ulong mask = bitWidth == 64 ? ulong.MaxValue : (1ul << bitWidth) - 1ul;
        while (written < count)
        {
            uint header = ReadVarInt(source, ref offset, endLimit);
            if ((header & 1u) == 0u)
            {
                int runLen = (int)(header >> 1);
                if (runLen <= 0 || offset + byteWidth > endLimit)
                {
                    throw new InvalidDataException("Invalid RLE run length.");
                }
                ulong value = 0;
                for (int b = 0; b < byteWidth; b++)
                {
                    value |= (ulong)source[offset++] << (8 * b);
                }
                int intVal = (int)(value & mask);
                int toFill = Math.Min(runLen, count - written);
                destination.Slice(written, toFill).Fill(intVal);
                written += toFill;
            }
            else
            {
                int groups = (int)(header >> 1);
                if (groups <= 0)
                {
                    throw new InvalidDataException("Invalid bit-packed group count.");
                }
                int valuesTotal = groups * 8;
                int bytesNeeded = checked(groups * bitWidth);
                if (offset + bytesNeeded > endLimit)
                {
                    throw new InvalidDataException("Bit-packed run exceeds RLE block bounds.");
                }
                ReadOnlySpan<byte> packed = source.Slice(offset, bytesNeeded);
                offset += bytesNeeded;
                int bitPos = 0;
                for (int i = 0; i < valuesTotal && written < count; i++)
                {
                    ulong val = 0;
                    for (int b = 0; b < bitWidth; b++)
                    {
                        int absoluteBit = bitPos++;
                        int byteIdx = absoluteBit >> 3;
                        int bitIdx = absoluteBit & 7;
                        if ((packed[byteIdx] & (1 << bitIdx)) != 0)
                        {
                            val |= 1ul << b;
                        }
                    }
                    destination[written++] = (int)val;
                }
            }
        }
        return endLimit;
    }

    private static uint ReadVarInt(ReadOnlySpan<byte> source, ref int offset, int limit)
    {
        uint result = 0;
        int shift = 0;
        while (offset < limit && shift < 35)
        {
            byte b = source[offset++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
        }
        throw new InvalidDataException("Truncated RLE varint header.");
    }
}
