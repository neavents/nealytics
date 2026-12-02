using System.Buffers.Binary;
using System.IO;
using System.Text;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Compression;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

namespace Nealytics.ClickHouse.Tests;

public class CompressionAndProtocolTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(257)]
    [InlineData(4096)]
    public void CityHash102_ChangesOnSingleBitFlip_AcrossAllLengthRegimes(int length)
    {
        byte[] payload = new byte[length];
        for (int i = 0; i < length; i++)
        {
            payload[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        UInt128Hash h1 = CityHash102.Hash128(payload);
        if (length == 0)
        {
            h1.Should().Be(CityHash102.Hash128(ReadOnlySpan<byte>.Empty));
            return;
        }

        byte[] mutated = (byte[])payload.Clone();
        mutated[length / 2] ^= 0x01;
        UInt128Hash h2 = CityHash102.Hash128(mutated);
        h2.Should().NotBe(h1);
    }

    [Theory]
    [InlineData(ClickHouseCompressionMethod.None)]
    [InlineData(ClickHouseCompressionMethod.Lz4)]
    [InlineData(ClickHouseCompressionMethod.Zstd)]
    public async Task CompressedFrame_RoundtripsCompressibleAndIncompressiblePayloads(ClickHouseCompressionMethod method)
    {
        byte[] compressible = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("nealytics_clickhouse_columnar_wire_", 300)));
        byte[] compressed = new byte[ClickHouseCompressedFrame.HeaderBytes + Math.Max(compressible.Length, Lz4BlockCodec.MaxCompressedLength(compressible.Length)) + ZstdBlockCodec.MaxCompressedLength(compressible.Length)];
        int written = ClickHouseCompressedFrame.EncodeFrame(compressible, method, 1, compressed);

        byte expectedMethod = method switch
        {
            ClickHouseCompressionMethod.Lz4 => ClickHouseCompressedFrame.MethodLz4,
            ClickHouseCompressionMethod.Zstd => ClickHouseCompressedFrame.MethodZstd,
            _ => ClickHouseCompressedFrame.MethodNone,
        };
        compressed[16].Should().Be(expectedMethod);

        await using MemoryStream asyncWriteStream = new();
        await ClickHouseCompressedFrame.WriteFrameAsync(asyncWriteStream, ReadOnlyMemory<byte>.Empty, method, 1, CancellationToken.None);
        asyncWriteStream.Length.Should().Be(0);
        await ClickHouseCompressedFrame.WriteFrameAsync(asyncWriteStream, compressible, method, 1, CancellationToken.None);
        asyncWriteStream.Position = 0;
        (byte[] asyncBuf, int asyncLen) = await ClickHouseCompressedFrame.ReadFrameAsync(asyncWriteStream, CancellationToken.None);
        try
        {
            asyncBuf.AsSpan(0, asyncLen).ToArray().Should().Equal(compressible);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(asyncBuf);
        }

        await using MemoryStream ms = new(compressed, 0, written);
        (byte[] buf, int len) = await ClickHouseCompressedFrame.ReadFrameAsync(ms, CancellationToken.None);
        try
        {
            buf.AsSpan(0, len).ToArray().Should().Equal(compressible);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }

        byte[] random = new byte[512];
        new Random(42).NextBytes(random);
        byte[] randomOut = new byte[ClickHouseCompressedFrame.HeaderBytes + ZstdBlockCodec.MaxCompressedLength(random.Length) + Lz4BlockCodec.MaxCompressedLength(random.Length)];
        int rw = ClickHouseCompressedFrame.EncodeFrame(random, method, 1, randomOut);
        randomOut[16].Should().Be(ClickHouseCompressedFrame.MethodNone);
        await using MemoryStream rms = new(randomOut, 0, rw);
        (byte[] rbuf, int rlen) = await ClickHouseCompressedFrame.ReadFrameAsync(rms, CancellationToken.None);
        try
        {
            rbuf.AsSpan(0, rlen).ToArray().Should().Equal(random);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rbuf);
        }
    }

    [Fact]
    public async Task CompressedFrame_RejectsCorruptedChecksumAndUnknownMethod()
    {
        byte[] payload = Encoding.UTF8.GetBytes(new string('A', 200));
        byte[] frame = new byte[ClickHouseCompressedFrame.HeaderBytes + Lz4BlockCodec.MaxCompressedLength(payload.Length)];
        int written = ClickHouseCompressedFrame.EncodeFrame(payload, ClickHouseCompressionMethod.Lz4, 1, frame);

        byte[] badChecksum = frame.AsSpan(0, written).ToArray();
        badChecksum[0] ^= 0xFF;
        await using MemoryStream s1 = new(badChecksum);
        ClickHouseException ex1 = await Assert.ThrowsAsync<ClickHouseException>(() =>
            ClickHouseCompressedFrame.ReadFrameAsync(s1, CancellationToken.None).AsTask());
        ex1.ErrorCode.Should().Be(ClickHouseErrorCodes.CompressionError);

        byte[] badMethod = frame.AsSpan(0, written).ToArray();
        badMethod[16] = 0x7F;
        UInt128Hash h = CityHash102.Hash128(badMethod.AsSpan(16, written - 16));
        BinaryPrimitives.WriteUInt64LittleEndian(badMethod.AsSpan(0, 8), h.Low);
        BinaryPrimitives.WriteUInt64LittleEndian(badMethod.AsSpan(8, 8), h.High);
        await using MemoryStream s2 = new(badMethod);
        ClickHouseException ex2 = await Assert.ThrowsAsync<ClickHouseException>(() =>
            ClickHouseCompressedFrame.ReadFrameAsync(s2, CancellationToken.None).AsTask());
        ex2.ErrorCode.Should().Be(ClickHouseErrorCodes.CompressionError);
    }

    [Fact]
    public async Task Lz4AndZstdCodecs_ThrowOnCorruptInputsAndOversizedOutputs()
    {
        Action act1 = () => Lz4BlockCodec.Decompress([0x01, 0x02], new byte[64]);
        act1.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.CompressionError);

        Action act2 = () => ZstdBlockCodec.Decompress([0x01, 0x02, 0x03, 0x04], new byte[64]);
        act2.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.CompressionError);

        byte[] validCompressed = new byte[ZstdBlockCodec.MaxCompressedLength(128)];
        int cLen = ZstdBlockCodec.Compress(new byte[128], validCompressed, 1);
        Action act3 = () => ZstdBlockCodec.Decompress(validCompressed.AsSpan(0, cLen), new byte[8]);
        act3.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.CompressionError);

        Action act4 = () => ZstdBlockCodec.Compress(new byte[128], new byte[2], 1);
        act4.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.CompressionError);

        Action act5 = () => ZstdBlockCodec.MaxCompressedLength(-1);
        act5.Should().Throw<ArgumentOutOfRangeException>();

        byte[] badHeader = new byte[ClickHouseCompressedFrame.HeaderBytes];
        badHeader[16] = ClickHouseCompressedFrame.MethodNone;
        BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(17, 4), 8);
        await using MemoryStream badLenStream = new(badHeader);
        ClickHouseException badLenEx = await Assert.ThrowsAsync<ClickHouseException>(
            () => ClickHouseCompressedFrame.ReadFrameAsync(badLenStream, CancellationToken.None).AsTask());
        badLenEx.ErrorCode.Should().Be(ClickHouseErrorCodes.CompressionError);

        BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(17, 4), 9);
        BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(21, 4), -1);
        await using MemoryStream badUncompStream = new(badHeader);
        ClickHouseException badUncompEx = await Assert.ThrowsAsync<ClickHouseException>(
            () => ClickHouseCompressedFrame.ReadFrameAsync(badUncompStream, CancellationToken.None).AsTask());
        badUncompEx.ErrorCode.Should().Be(ClickHouseErrorCodes.CompressionError);
    }

    [Fact]
    public void TypeDescriptor_ParsesComplexNestedAndParameterizedTypes()
    {
        ClickHouseTypeDescriptor dt64 = ClickHouseTypeDescriptor.Parse("DateTime64(3, 'UTC')");
        dt64.Kind.Should().Be(ClickHouseTypeKind.DateTime64);
        dt64.SizeOrPrecision.Should().Be(3);
        dt64.TimeZone.Should().Be("UTC");

        ClickHouseTypeDescriptor dec = ClickHouseTypeDescriptor.Parse("Decimal(18, 4)");
        dec.Kind.Should().Be(ClickHouseTypeKind.Decimal64);
        dec.SizeOrPrecision.Should().Be(18);
        dec.Scale.Should().Be(4);

        ClickHouseTypeDescriptor lcNull = ClickHouseTypeDescriptor.Parse("LowCardinality(Nullable(String))");
        lcNull.Kind.Should().Be(ClickHouseTypeKind.LowCardinality);
        lcNull.Children[0].Kind.Should().Be(ClickHouseTypeKind.Nullable);
        lcNull.Children[0].Children[0].Kind.Should().Be(ClickHouseTypeKind.String);

        ClickHouseTypeDescriptor map = ClickHouseTypeDescriptor.Parse("Map(String, Array(Tuple(String, Nullable(Int64))))");
        map.Kind.Should().Be(ClickHouseTypeKind.Map);
        map.Children[1].Kind.Should().Be(ClickHouseTypeKind.Array);
        map.Children[1].Children[0].Kind.Should().Be(ClickHouseTypeKind.Tuple);
        map.Children[1].Children[0].Children[1].Kind.Should().Be(ClickHouseTypeKind.Nullable);

        ClickHouseTypeDescriptor en = ClickHouseTypeDescriptor.Parse("Enum8('one' = 1, 'two' = 2)");
        en.Kind.Should().Be(ClickHouseTypeKind.Enum8);
        en.EnumValues.Should().Contain(new KeyValuePair<long, string>(1, "one"));
        en.EnumValues.Should().Contain(new KeyValuePair<long, string>(2, "two"));

        Action bad = () => ClickHouseTypeDescriptor.Parse("UnsupportedMagicType");
        bad.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
    }

    [Fact]
    public void ParameterFormatter_FormatsAllWireTypesWithCustomSerializationQuotes()
    {
        ClickHouseParameterFormatter.FormatCustomWireValue(null).Should().Be(@"\N");
        ClickHouseParameterFormatter.FormatCustomWireValue(DBNull.Value).Should().Be(@"\N");
        ClickHouseParameterFormatter.FormatCustomWireValue("a'b\\c\nd\re\tf\0g").Should().Be(@"'a\'b\\c\nd\re\tf\0g'");
        ClickHouseParameterFormatter.FormatCustomWireValue(true).Should().Be("'1'");
        ClickHouseParameterFormatter.FormatCustomWireValue(false).Should().Be("'0'");
        ClickHouseParameterFormatter.FormatCustomWireValue(50).Should().Be("'50'");
        ClickHouseParameterFormatter.FormatCustomWireValue(3.5m).Should().Be("'3.5'");
        ClickHouseParameterFormatter.FormatCustomWireValue(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"))
            .Should().Be("'00112233-4455-6677-8899-aabbccddeeff'");
        ClickHouseParameterFormatter.FormatCustomWireValue(new DateTime(2026, 10, 22, 0, 0, 0, DateTimeKind.Utc))
            .Should().Be("'2026-10-22 00:00:00'");
        ClickHouseParameterFormatter.FormatCustomWireValue(new DateTime(2026, 10, 22, 12, 30, 5, 250, DateTimeKind.Utc))
            .Should().Be("'2026-10-22 12:30:05.25'");
        DateTime localTime = TimeZoneInfo.ConvertTimeFromUtc(new DateTime(2026, 10, 22, 0, 0, 0, DateTimeKind.Utc), TimeZoneInfo.Local);
        ClickHouseParameterFormatter.FormatCustomWireValue(localTime).Should().Be("'2026-10-22 00:00:00'");
        ClickHouseParameterFormatter.FormatCustomWireValue(new byte[] { 0x0A, 0xFF })
            .Should().Be(@"'\x0A\xFF'");

        Action nan = () => ClickHouseParameterFormatter.FormatCustomWireValue(double.NaN);
        nan.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.QueryParameterError);
        Action fNan = () => ClickHouseParameterFormatter.FormatCustomWireValue(float.PositiveInfinity);
        fNan.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.QueryParameterError);
        Action unsupported = () => ClickHouseParameterFormatter.FormatCustomWireValue(new object());
        unsupported.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.QueryParameterError);
    }

    [Fact]
    public void SqlParameters_AliasesBuiltInCollisionsOutsideStringsAndSupportsLegacyRevisionFallback()
    {
        ClickHouseSqlParameters.PrepareSql("SELECT 1", null, ClickHouseProtocolRevision.ClientRevision, out bool wireEmpty).Should().Be("SELECT 1");
        wireEmpty.Should().BeTrue();
        ClickHouseParameterCollection empty = new();
        ClickHouseSqlParameters.PrepareSql("SELECT 1", empty.Items, ClickHouseProtocolRevision.ClientRevision, out _).Should().Be("SELECT 1");

        ClickHouseParameterCollection list = new();
        list.AddWithValue("limit", 50);
        list.AddWithValue("from", new DateTime(2026, 10, 22, 0, 0, 0, DateTimeKind.Utc));
        list.AddWithValue("s", "hi");
        list.AddWithValue("nil", null);

        string sql = "SELECT '{limit:Int32}', \"col {limit:Int32}\", `limit`, {s:String}, {nil:Nullable(String)} /* {limit:Int32} */ FROM t WHERE ts >= {from:DateTime64(3, 'UTC')} LIMIT {limit:Int32} -- {from:DateTime}\n";

        string modern = ClickHouseSqlParameters.PrepareSql(sql, list.Items, ClickHouseProtocolRevision.ClientRevision, out bool wire);
        wire.Should().BeTrue();
        modern.Should().Be("SELECT '{limit:Int32}', \"col {limit:Int32}\", `limit`, {__np_s:String}, {__np_nil:Nullable(String)} /* {limit:Int32} */ FROM t WHERE ts >= {__np_from:DateTime64(3, 'UTC')} LIMIT {__np_limit:Int32} -- {from:DateTime}\n");

        string legacy = ClickHouseSqlParameters.PrepareSql(sql, list.Items, 54_448UL, out bool wireLegacy);
        wireLegacy.Should().BeFalse();
        legacy.Should().Be("SELECT '{limit:Int32}', \"col {limit:Int32}\", `limit`, 'hi', CAST(NULL AS Nullable(String)) /* {limit:Int32} */ FROM t WHERE ts >= CAST('2026-10-22 00:00:00' AS DateTime64(3, 'UTC')) LIMIT CAST('50' AS Int32) -- {from:DateTime}\n");

        ClickHouseParameterCollection badLegacy = new();
        badLegacy.AddWithValue("bad", new object());
        Action actBad = () => ClickHouseSqlParameters.PrepareSql("SELECT {bad:String}", badLegacy.Items, 54_448UL, out _);
        actBad.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.QueryParameterError);
    }
}
