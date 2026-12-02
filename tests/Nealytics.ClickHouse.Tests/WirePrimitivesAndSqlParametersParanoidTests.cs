using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;

namespace Nealytics.ClickHouse.Tests;

public sealed class WirePrimitivesAndSqlParametersParanoidTests
{
    private sealed class ChunkedReadStream(byte[] data, int maxChunkSize) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            int take = Math.Min(maxChunkSize, Math.Min(buffer.Length, data.Length - _pos));
            data.AsSpan(_pos, take).CopyTo(buffer.Span);
            _pos += take;
            return ValueTask.FromResult(take);
        }
    }

    [Fact]
    public async Task WireWriterAndReader_RoundtripAllPrimitivesAcrossBufferGrowthAndChunkedReads()
    {
        byte[] longAscii = Encoding.UTF8.GetBytes(new string('x', 200));
        string largeUnicodeString = string.Concat(Enumerable.Repeat("ğüşiöç_🚀_", 9000)); // > 100 KB

        using ClickHouseWireWriter writer = new(4096);
        writer.WriteByte(0xAB);
        writer.WriteVarUInt(0UL);
        writer.WriteVarUInt(127UL);
        writer.WriteVarUInt(128UL);
        writer.WriteVarUInt(16_383UL);
        writer.WriteVarUInt(16_384UL);
        writer.WriteVarUInt(ulong.MaxValue);
        writer.WriteUInt16LE(ushort.MaxValue);
        writer.WriteInt32LE(int.MinValue);
        writer.WriteUInt32LE(uint.MaxValue);
        writer.WriteInt64LE(long.MinValue);
        writer.WriteUInt64LE(ulong.MaxValue);
        writer.WriteFloatLE(-123.5f);
        writer.WriteDoubleLE(987654321.125d);
        writer.WriteString(null);
        writer.WriteString(string.Empty);
        writer.WriteString("hello-short");
        writer.WriteString("ğüşiöç-fast-path");
        writer.WriteString(largeUnicodeString);
        writer.WriteUtf8String(longAscii);
        Span<byte> reserved = writer.GetSpan(3);
        reserved[0] = 1;
        reserved[1] = 2;
        reserved[2] = 3;
        writer.Advance(3);

        writer.WrittenCount.Should().BeGreaterThan(100_000);
        writer.WrittenMemory.Length.Should().Be(writer.WrittenCount);
        writer.WrittenSpan.Length.Should().Be(writer.WrittenCount);

        byte[] wireBytes = writer.WrittenSpan.ToArray();
        writer.Reset();
        writer.WrittenCount.Should().Be(0);
        writer.WriteBytes(ReadOnlySpan<byte>.Empty);
        writer.WrittenCount.Should().Be(0);

        // Force tiny 17-byte reads so EnsureBytesAsync, ReadInt32LEAsync, ReadInt64LEAsync, ReadStringAsync slow paths all trigger
        await using ChunkedReadStream slowStream = new(wireBytes, 17);
        using ClickHouseWireReader reader = new(slowStream, 4096);

        (await reader.ReadByteAsync(CancellationToken.None)).Should().Be(0xAB);
        (await reader.ReadVarUIntAsync(CancellationToken.None)).Should().Be(0UL);
        (await reader.ReadVarUIntAsync(CancellationToken.None)).Should().Be(127UL);
        (await reader.ReadVarUIntAsync(CancellationToken.None)).Should().Be(128UL);
        (await reader.ReadVarUIntAsync(CancellationToken.None)).Should().Be(16_383UL);
        (await reader.ReadVarUIntAsync(CancellationToken.None)).Should().Be(16_384UL);
        (await reader.ReadVarUIntAsync(CancellationToken.None)).Should().Be(ulong.MaxValue);

        byte[] u16 = new byte[2];
        await reader.ReadBytesAsync(u16, CancellationToken.None);
        System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(u16).Should().Be(ushort.MaxValue);

        (await reader.ReadInt32LEAsync(CancellationToken.None)).Should().Be(int.MinValue);
        byte[] u32 = new byte[4];
        await reader.ReadBytesAsync(u32, CancellationToken.None);
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(u32).Should().Be(uint.MaxValue);

        (await reader.ReadInt64LEAsync(CancellationToken.None)).Should().Be(long.MinValue);
        byte[] u64 = new byte[8];
        await reader.ReadBytesAsync(u64, CancellationToken.None);
        System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(u64).Should().Be(ulong.MaxValue);

        byte[] floats = new byte[12];
        await reader.ReadBytesAsync(floats, CancellationToken.None);
        System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(floats.AsSpan(0, 4)).Should().Be(-123.5f);
        System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(floats.AsSpan(4, 8)).Should().Be(987654321.125d);

        (await reader.ReadStringAsync(CancellationToken.None)).Should().BeEmpty();
        (await reader.ReadStringAsync(CancellationToken.None)).Should().BeEmpty();
        (await reader.ReadStringAsync(CancellationToken.None)).Should().Be("hello-short");
        (await reader.ReadStringAsync(CancellationToken.None)).Should().Be("ğüşiöç-fast-path");
        (await reader.ReadStringAsync(CancellationToken.None)).Should().Be(largeUnicodeString);
        (await reader.ReadStringAsync(CancellationToken.None)).Should().Be(Encoding.UTF8.GetString(longAscii));

        byte[] tail = new byte[3];
        await reader.ReadBytesAsync(tail, CancellationToken.None);
        tail.Should().Equal([1, 2, 3]);

        reader.Dispose();
        writer.Dispose();
    }

    [Fact]
    public async Task WireWriterAndReader_FlushCompressedAsync_SplitsFramesBeyond768KiBAndReadsAcrossBoundaries()
    {
        byte[] pattern = new byte[900_000];
        for (int i = 0; i < pattern.Length; i++)
        {
            pattern[i] = (byte)((i * 7 + (i >> 8)) & 0xFF);
        }

        using ClickHouseWireWriter writer = new(4096);
        writer.WriteBytes(pattern);
        writer.WriteString("after-multi-frame");

        await using MemoryStream wire = new();
        // Calling FlushCompressedAsync when empty is a no-op
        ClickHouseWireWriter emptyWriter = new(4096);
        await emptyWriter.FlushCompressedAsync(wire, ClickHouseCompressionMethod.Lz4, 1, CancellationToken.None);
        wire.Length.Should().Be(0);
        emptyWriter.Dispose();

        await writer.FlushCompressedAsync(wire, ClickHouseCompressionMethod.Zstd, 1, CancellationToken.None);
        writer.WrittenCount.Should().Be(0);
        wire.Position = 0;

        // Read back with tiny 4096 initial buffer from ClickHouseWireReader in compressed mode
        using ClickHouseWireReader reader = new(wire, 4096);
        reader.EnterCompressedBlock();

        byte[] readBack = new byte[pattern.Length];
        await reader.ReadBytesAsync(readBack, CancellationToken.None);
        readBack.Should().Equal(pattern);
        (await reader.ReadStringAsync(CancellationToken.None)).Should().Be("after-multi-frame");
        reader.ExitCompressedBlock();
    }

    [Fact]
    public async Task WireReader_RejectsMalformedVarUIntStringLengthAndPrematureEof()
    {
        // 10 continuation bytes overflows 70-bit VarUInt loop
        await using (MemoryStream ms = new(Enumerable.Repeat((byte)0x80, 10).ToArray()))
        using (ClickHouseWireReader reader = new(ms, 4096))
        {
            ClickHouseException ex = await Assert.ThrowsAsync<ClickHouseException>(() => reader.ReadVarUIntAsync(CancellationToken.None).AsTask());
            ex.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
        }

        // String length > int.MaxValue (0x80000000 in VarUInt)
        byte[] hugeStrLen = [0x80, 0x80, 0x80, 0x80, 0x08];
        await using (MemoryStream ms = new(hugeStrLen))
        using (ClickHouseWireReader reader = new(ms, 4096))
        {
            ClickHouseException ex = await Assert.ThrowsAsync<ClickHouseException>(() => reader.ReadStringLengthAsync(CancellationToken.None).AsTask());
            ex.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
        }

        // Truncated string body on stream
        await using (MemoryStream ms = new([10, (byte)'a', (byte)'b']))
        using (ClickHouseWireReader reader = new(ms, 4096))
        {
            ClickHouseException ex = await Assert.ThrowsAsync<ClickHouseException>(() => reader.ReadStringAsync(CancellationToken.None).AsTask());
            ex.ErrorCode.Should().Be(ClickHouseErrorCodes.ConnectionClosed);
        }

        // Truncated Int32 / Int64
        await using (MemoryStream ms = new([1, 2]))
        using (ClickHouseWireReader reader = new(ms, 4096))
        {
            ClickHouseException ex32 = await Assert.ThrowsAsync<ClickHouseException>(() => reader.ReadInt32LEAsync(CancellationToken.None).AsTask());
            ex32.ErrorCode.Should().Be(ClickHouseErrorCodes.ConnectionClosed);
        }

        await using (MemoryStream ms = new([1, 2, 3, 4]))
        using (ClickHouseWireReader reader = new(ms, 4096))
        {
            ClickHouseException ex64 = await Assert.ThrowsAsync<ClickHouseException>(() => reader.ReadInt64LEAsync(CancellationToken.None).AsTask());
            ex64.ErrorCode.Should().Be(ClickHouseErrorCodes.ConnectionClosed);
        }
    }

    [Fact]
    public void ParameterFormatter_CoversEverySupportedPrimitiveAndRejectsInvalidValues()
    {
        ClickHouseParameterFormatter.FormatCustomWireValue((byte)255).Should().Be("'255'");
        ClickHouseParameterFormatter.FormatCustomWireValue((sbyte)-128).Should().Be("'-128'");
        ClickHouseParameterFormatter.FormatCustomWireValue((ushort)65535).Should().Be("'65535'");
        ClickHouseParameterFormatter.FormatCustomWireValue((short)-32768).Should().Be("'-32768'");
        ClickHouseParameterFormatter.FormatCustomWireValue(4_000_000_000u).Should().Be("'4000000000'");
        ClickHouseParameterFormatter.FormatCustomWireValue(-2_000_000_000).Should().Be("'-2000000000'");
        ClickHouseParameterFormatter.FormatCustomWireValue(18_000_000_000_000_000_000UL).Should().Be("'18000000000000000000'");
        ClickHouseParameterFormatter.FormatCustomWireValue(-9_000_000_000_000_000_000L).Should().Be("'-9000000000000000000'");
        ClickHouseParameterFormatter.FormatCustomWireValue(1.25f).Should().Be("'1.25'");
        ClickHouseParameterFormatter.FormatCustomWireValue(-0.0625d).Should().Be("'-0.0625'");
        ClickHouseParameterFormatter.FormatCustomWireValue(123456.7890m).Should().Be("'123456.7890'");
        ClickHouseParameterFormatter.FormatCustomWireValue(new DateTimeOffset(2026, 6, 15, 14, 0, 0, TimeSpan.FromHours(2)))
            .Should().Be("'2026-06-15 12:00:00'");
        ClickHouseParameterFormatter.FormatCustomWireValue(Array.Empty<byte>()).Should().Be("''");
        ClickHouseParameterFormatter.FormatCustomWireValue(IPAddress.Loopback).Should().Be("'127.0.0.1'");

        foreach (object bad in new object[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, float.NaN, float.NegativeInfinity, new Uri("https://example.com") })
        {
            Action act = () => ClickHouseParameterFormatter.FormatCustomWireValue(bad);
            act.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.QueryParameterError);
        }
    }

    [Fact]
    public void SqlParameters_HandlesEscapesCommentsNestedBracesWhitespaceAndPrefixIdempotency()
    {
        ClickHouseSqlParameters.GetWireParameterName("limit").Should().Be("__np_limit");
        ClickHouseSqlParameters.GetWireParameterName("__np_limit").Should().Be("__np_limit");

        ClickHouseParameterCollection p = new();
        p.AddWithValue("settings", "x");
        p.AddWithValue("_p1", 42);
        p.AddWithValue("d", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        string sql = """
            SELECT 'it\'s ''fine'' {settings:String}', "quoted \" {settings:String}", `col`` {settings:String}`,
            { settings : Enum8('}' = 1, 'a\'b' = 2) }, {_p1:Int32}, {unknown:String}, {123bad:Int32}, {unclosed:Int32,
            {} /* {settings:String} unterminated comment edge */ -- {settings:String}
            """;

        string modern = ClickHouseSqlParameters.PrepareSql(sql, p.Items, ClickHouseProtocolRevision.ClientRevision, out bool wireModern);
        wireModern.Should().BeTrue();
        modern.Should().Contain("{ __np_settings : Enum8('}' = 1, 'a\\'b' = 2) }");
        modern.Should().Contain("{__np__p1:Int32}");
        modern.Should().Contain("'it\\'s ''fine'' {settings:String}'");
        modern.Should().Contain("\"quoted \\\" {settings:String}\"");
        modern.Should().Contain("`col`` {settings:String}`");
        modern.Should().Contain("{unknown:String}");
        modern.Should().Contain("{123bad:Int32}");

        string legacy = ClickHouseSqlParameters.PrepareSql(
            "WHERE k = { settings : String } AND ts >= {d:DateTime64(3, 'UTC')} /* EOF {unterminated */",
            p.Items,
            54_440UL,
            out bool wireLegacy);
        wireLegacy.Should().BeFalse();
        legacy.Should().Contain("WHERE k = 'x' AND ts >= CAST('2026-01-02 03:04:05' AS DateTime64(3, 'UTC')) /* EOF {unterminated */");

        // Unmatched brace / no parameter match / unclosed comment at EOF / colonless brace / EOF escape in quote
        string untouched = ClickHouseSqlParameters.PrepareSql("SELECT 1 FROM t WHERE a = 'x'", p.Items, ClickHouseProtocolRevision.ClientRevision, out _);
        untouched.Should().Be("SELECT 1 FROM t WHERE a = 'x'");

        string noBraces = ClickHouseSqlParameters.PrepareSql("SELECT 1", p.Items, ClickHouseProtocolRevision.ClientRevision, out _);
        noBraces.Should().Be("SELECT 1");

        string edgeSql = "SELECT { settings }, {unclosed, 'dangling\\";
        ClickHouseSqlParameters.PrepareSql(edgeSql, p.Items, ClickHouseProtocolRevision.ClientRevision, out _).Should().Be(edgeSql);
    }
}
