namespace Nealytics.Engine.Infrastructure.Serialization.Parquet;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;

internal static class ThriftCompactCodec
{
    public const byte Stop = 0x00;
    public const byte BoolTrue = 0x01;
    public const byte BoolFalse = 0x02;
    public const byte I8 = 0x03;
    public const byte I16 = 0x04;
    public const byte I32 = 0x05;
    public const byte I64 = 0x06;
    public const byte DoubleType = 0x07;
    public const byte Binary = 0x08;
    public const byte List = 0x09;
    public const byte Set = 0x0A;
    public const byte Map = 0x0B;
    public const byte Struct = 0x0C;

    private const int MaxDepth = 16;
    private const int MaxContainerLength = 1_000_000;
    private const int MaxBinaryBytes = 64 * 1024 * 1024;

    public static void WriteFieldHeader(IBufferWriter<byte> writer, ref int lastFieldId, int fieldId, byte type)
    {
        int delta = fieldId - lastFieldId;
        if (delta is > 0 and <= 15)
        {
            WriteByte(writer, (byte)((delta << 4) | (type & 0x0F)));
        }
        else
        {
            WriteByte(writer, (byte)(type & 0x0F));
            WriteVarInt32(writer, EncodeZigZag32(fieldId));
        }
        lastFieldId = fieldId;
    }

    public static void WriteStop(IBufferWriter<byte> writer) => WriteByte(writer, Stop);

    public static void WriteI32Field(IBufferWriter<byte> writer, ref int lastFieldId, int fieldId, int value)
    {
        WriteFieldHeader(writer, ref lastFieldId, fieldId, I32);
        WriteVarInt32(writer, EncodeZigZag32(value));
    }

    public static void WriteI64Field(IBufferWriter<byte> writer, ref int lastFieldId, int fieldId, long value)
    {
        WriteFieldHeader(writer, ref lastFieldId, fieldId, I64);
        WriteVarInt64(writer, EncodeZigZag64(value));
    }

    public static void WriteStringField(IBufferWriter<byte> writer, ref int lastFieldId, int fieldId, string value)
    {
        WriteFieldHeader(writer, ref lastFieldId, fieldId, Binary);
        WriteString(writer, value);
    }

    public static void WriteBinaryField(IBufferWriter<byte> writer, ref int lastFieldId, int fieldId, ReadOnlySpan<byte> bytes)
    {
        WriteFieldHeader(writer, ref lastFieldId, fieldId, Binary);
        WriteBinary(writer, bytes);
    }

    public static void WriteListHeader(IBufferWriter<byte> writer, byte elementType, int count)
    {
        if (count < 15)
        {
            WriteByte(writer, (byte)((count << 4) | (elementType & 0x0F)));
        }
        else
        {
            WriteByte(writer, (byte)(0xF0 | (elementType & 0x0F)));
            WriteVarInt32(writer, (uint)count);
        }
    }

    public static void WriteString(IBufferWriter<byte> writer, string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        WriteVarInt32(writer, (uint)byteCount);
        if (byteCount == 0)
        {
            return;
        }
        Span<byte> span = writer.GetSpan(byteCount);
        Encoding.UTF8.GetBytes(value, span);
        writer.Advance(byteCount);
    }

    public static void WriteBinary(IBufferWriter<byte> writer, ReadOnlySpan<byte> bytes)
    {
        WriteVarInt32(writer, (uint)bytes.Length);
        if (bytes.IsEmpty)
        {
            return;
        }
        Span<byte> span = writer.GetSpan(bytes.Length);
        bytes.CopyTo(span);
        writer.Advance(bytes.Length);
    }

    public static void WriteVarInt32(IBufferWriter<byte> writer, uint value)
    {
        Span<byte> buf = writer.GetSpan(5);
        int written = 0;
        while ((value & ~0x7Fu) != 0)
        {
            buf[written++] = (byte)((value & 0x7Fu) | 0x80u);
            value >>= 7;
        }
        buf[written++] = (byte)value;
        writer.Advance(written);
    }

    public static void WriteVarInt64(IBufferWriter<byte> writer, ulong value)
    {
        Span<byte> buf = writer.GetSpan(10);
        int written = 0;
        while ((value & ~0x7Ful) != 0)
        {
            buf[written++] = (byte)((value & 0x7Ful) | 0x80ul);
            value >>= 7;
        }
        buf[written++] = (byte)value;
        writer.Advance(written);
    }

    public static void WriteByte(IBufferWriter<byte> writer, byte value)
    {
        Span<byte> span = writer.GetSpan(1);
        span[0] = value;
        writer.Advance(1);
    }

    public static uint EncodeZigZag32(int value) => (uint)((value << 1) ^ (value >> 31));

    public static ulong EncodeZigZag64(long value) => (ulong)((value << 1) ^ (value >> 63));

    public static int DecodeZigZag32(uint value) => (int)((value >> 1) ^ (uint)-(int)(value & 1u));

    public static long DecodeZigZag64(ulong value) => (long)((value >> 1) ^ (ulong)-(long)(value & 1ul));

    public sealed class Reader
    {
        private readonly ReadOnlyMemory<byte> _buffer;
        private int _offset;

        public Reader(ReadOnlyMemory<byte> buffer)
        {
            _buffer = buffer;
        }

        public int Position => _offset;

        public int Remaining => _buffer.Length - _offset;

        public byte ReadByte()
        {
            if (_offset >= _buffer.Length)
            {
                throw new InvalidDataException("Unexpected end of Thrift payload.");
            }
            return _buffer.Span[_offset++];
        }

        public bool ReadFieldHeader(ref int lastFieldId, out int fieldId, out byte fieldType)
        {
            byte header = ReadByte();
            if (header == Stop)
            {
                fieldId = 0;
                fieldType = Stop;
                return false;
            }
            int delta = (header >> 4) & 0x0F;
            fieldType = (byte)(header & 0x0F);
            if (delta == 0)
            {
                fieldId = ReadI32ZigZag();
            }
            else
            {
                fieldId = lastFieldId + delta;
            }
            lastFieldId = fieldId;
            return true;
        }

        public uint ReadVarInt32()
        {
            uint result = 0;
            int shift = 0;
            while (shift < 35)
            {
                byte b = ReadByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return result;
                }
                shift += 7;
            }
            throw new InvalidDataException("Malformed Thrift 32-bit varint.");
        }

        public ulong ReadVarInt64()
        {
            ulong result = 0;
            int shift = 0;
            while (shift < 70)
            {
                byte b = ReadByte();
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return result;
                }
                shift += 7;
            }
            throw new InvalidDataException("Malformed Thrift 64-bit varint.");
        }

        public int ReadI32ZigZag() => DecodeZigZag32(ReadVarInt32());

        public long ReadI64ZigZag() => DecodeZigZag64(ReadVarInt64());

        public double ReadDouble()
        {
            if (Remaining < 8)
            {
                throw new InvalidDataException("Unexpected end of Thrift double.");
            }
            long bits = BinaryPrimitives.ReadInt64LittleEndian(_buffer.Span.Slice(_offset, 8));
            _offset += 8;
            return BitConverter.Int64BitsToDouble(bits);
        }

        public ReadOnlySpan<byte> ReadBinarySpan()
        {
            uint rawLen = ReadVarInt32();
            if (rawLen > MaxBinaryBytes)
            {
                throw new InvalidDataException("Thrift binary field exceeds safety limit.");
            }
            int len = (int)rawLen;
            if (Remaining < len)
            {
                throw new InvalidDataException("Unexpected end of Thrift binary field.");
            }
            ReadOnlySpan<byte> slice = _buffer.Span.Slice(_offset, len);
            _offset += len;
            return slice;
        }

        public string ReadString() => Encoding.UTF8.GetString(ReadBinarySpan());

        public (byte ElementType, int Count) ReadListHeader()
        {
            byte sizeAndType = ReadByte();
            int size = (sizeAndType >> 4) & 0x0F;
            byte elementType = (byte)(sizeAndType & 0x0F);
            if (size == 15)
            {
                uint rawCount = ReadVarInt32();
                if (rawCount > MaxContainerLength)
                {
                    throw new InvalidDataException("Thrift list exceeds maximum container length.");
                }
                size = (int)rawCount;
            }
            return (elementType, size);
        }

        public void SkipField(byte fieldType, int depth = 0)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidDataException("Thrift structure exceeds maximum nesting depth.");
            }
            switch (fieldType)
            {
                case BoolTrue:
                case BoolFalse:
                    return;
                case I8:
                    ReadByte();
                    return;
                case I16:
                case I32:
                    ReadVarInt32();
                    return;
                case I64:
                    ReadVarInt64();
                    return;
                case DoubleType:
                    ReadDouble();
                    return;
                case Binary:
                    ReadBinarySpan();
                    return;
                case Struct:
                {
                    int saved = 0;
                    while (ReadFieldHeader(ref saved, out _, out byte nestedType))
                    {
                        SkipField(nestedType, depth + 1);
                    }
                    return;
                }
                case List:
                case Set:
                {
                    (byte elemType, int count) = ReadListHeader();
                    for (int i = 0; i < count; i++)
                    {
                        SkipListElement(elemType, depth + 1);
                    }
                    return;
                }
                case Map:
                {
                    uint rawCount = ReadVarInt32();
                    if (rawCount == 0)
                    {
                        return;
                    }
                    if (rawCount > MaxContainerLength)
                    {
                        throw new InvalidDataException("Thrift map exceeds maximum container length.");
                    }
                    byte types = ReadByte();
                    byte keyType = (byte)((types >> 4) & 0x0F);
                    byte valType = (byte)(types & 0x0F);
                    for (int i = 0; i < (int)rawCount; i++)
                    {
                        SkipListElement(keyType, depth + 1);
                        SkipListElement(valType, depth + 1);
                    }
                    return;
                }
                default:
                    throw new InvalidDataException($"Unsupported Thrift compact field type {fieldType}.");
            }
        }

        private void SkipListElement(byte elementType, int depth)
        {
            if (elementType is BoolTrue or BoolFalse)
            {
                ReadByte();
                return;
            }
            SkipField(elementType, depth);
        }
    }
}
