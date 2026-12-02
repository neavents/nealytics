using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Compression;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

namespace Nealytics.ClickHouse.Tests;

public sealed class SparseColumnWireTests
{
    private const ulong EndOfGranuleFlag = 1UL << 62;

    [Fact]
    public async Task SparseAllScalarFixedNumericAndBoolTypes_DecodeDefaultsAndValuesAccurately()
    {
        await using MemoryStream ms = new();
        {
            ClickHouseWireWriter writer = new(4096);
            WriteBlockHeader(writer, 11, 11);

            byte[] boolPayload = [1];
            WriteSparseColumn(writer, "b", "Bool", [0x01], [5, EndOfGranuleFlag | 5], boolPayload);

            byte[] u8Payload = [200];
            WriteSparseColumn(writer, "u8", "UInt8", [0x01], [2, EndOfGranuleFlag | 8], u8Payload);

            byte[] i8Payload = [unchecked((byte)(sbyte)-42)];
            WriteSparseColumn(writer, "i8", "Int8", [0x01], [3, EndOfGranuleFlag | 7], i8Payload);

            byte[] u16Payload = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(u16Payload, 51234);
            WriteSparseColumn(writer, "u16", "UInt16", [0x01], [1, EndOfGranuleFlag | 9], u16Payload);

            byte[] i16Payload = new byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(i16Payload, -12345);
            WriteSparseColumn(writer, "i16", "Int16", [0x01], [4, EndOfGranuleFlag | 6], i16Payload);

            byte[] u32Payload = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(u32Payload, 3_000_000_123u);
            WriteSparseColumn(writer, "u32", "UInt32", [0x01], [6, EndOfGranuleFlag | 4], u32Payload);

            byte[] i32Payload = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(i32Payload, -987_654_321);
            WriteSparseColumn(writer, "i32", "Int32", [0x01], [7, EndOfGranuleFlag | 3], i32Payload);

            byte[] u64Payload = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(u64Payload, 12_345_678_901_234_567UL);
            WriteSparseColumn(writer, "u64", "UInt64", [0x01], [8, EndOfGranuleFlag | 2], u64Payload);

            byte[] i64Payload = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(i64Payload, -9_876_543_210_987_654L);
            WriteSparseColumn(writer, "i64", "Int64", [0x01], [9, EndOfGranuleFlag | 1], i64Payload);

            byte[] f32Payload = new byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(f32Payload, 3.25f);
            WriteSparseColumn(writer, "f32", "Float32", [0x01], [0, EndOfGranuleFlag | 10], f32Payload);

            byte[] f64Payload = new byte[8];
            BinaryPrimitives.WriteDoubleLittleEndian(f64Payload, -123.625d);
            WriteSparseColumn(writer, "f64", "Float64", [0x01], [10, EndOfGranuleFlag | 0], f64Payload);

            await writer.FlushRawAsync(ms, CancellationToken.None);
            writer.Dispose();
        }

        ms.Position = 0;
        using ClickHouseWireReader reader = new(ms, 4096);
        using ClickHouseBlock block = await ClickHouseColumnReader.ReadBlockAsync(
            reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        block.RowCount.Should().Be(11);

        IClickHouseColumn cBool = block.Columns[0];
        cBool.GetBoolean(5).Should().BeTrue();
        cBool.GetValue(5).Should().Be(true);
        cBool.GetBoolean(0).Should().BeFalse();
        cBool.GetValue(0).Should().Be(false);
        cBool.GetInt64(0).Should().Be(0L);
        cBool.GetUInt64(0).Should().Be(0UL);

        block.Columns[1].GetValue(2).Should().Be((byte)200);
        block.Columns[1].GetValue(0).Should().Be((byte)0);

        block.Columns[2].GetValue(3).Should().Be((sbyte)-42);
        block.Columns[2].GetValue(1).Should().Be((sbyte)0);

        block.Columns[3].GetValue(1).Should().Be((ushort)51234);
        block.Columns[3].GetValue(0).Should().Be((ushort)0);

        block.Columns[4].GetValue(4).Should().Be((short)-12345);
        block.Columns[4].GetValue(0).Should().Be((short)0);

        block.Columns[5].GetValue(6).Should().Be(3_000_000_123u);
        block.Columns[5].GetValue(0).Should().Be(0u);

        block.Columns[6].GetValue(7).Should().Be(-987_654_321);
        block.Columns[6].GetValue(0).Should().Be(0);

        block.Columns[7].GetUInt64(8).Should().Be(12_345_678_901_234_567UL);
        block.Columns[7].GetUInt64(0).Should().Be(0UL);
        block.Columns[7].GetValue(0).Should().Be(0UL);

        block.Columns[8].GetInt64(9).Should().Be(-9_876_543_210_987_654L);
        block.Columns[8].GetInt64(0).Should().Be(0L);
        block.Columns[8].GetValue(0).Should().Be(0L);

        block.Columns[9].GetValue(0).Should().Be(3.25f);
        block.Columns[9].GetDouble(1).Should().Be(0d);
        block.Columns[9].GetValue(1).Should().Be(0f);

        block.Columns[10].GetDouble(10).Should().Be(-123.625d);
        block.Columns[10].GetDouble(0).Should().Be(0d);
        block.Columns[10].GetValue(0).Should().Be(0d);
    }

    [Fact]
    public async Task SparseDecimalsDatesUuidStringsAndEnums_DecodeDefaultsAndValuesAccurately()
    {
        Guid sampleUuid = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        await using MemoryStream ms = new();
        {
            ClickHouseWireWriter writer = new(4096);
            WriteBlockHeader(writer, 6, 11);

            byte[] dec32 = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(dec32, 1234);
            WriteSparseColumn(writer, "d32", "Decimal(9, 2)", [0x01], [1, EndOfGranuleFlag | 4], dec32);

            byte[] dec64 = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(dec64, 987654);
            WriteSparseColumn(writer, "d64", "Decimal(18, 4)", [0x01], [2, EndOfGranuleFlag | 3], dec64);

            byte[] dec128 = new byte[16];
            BinaryPrimitives.WriteInt128LittleEndian(dec128, (Int128)42_000_000);
            WriteSparseColumn(writer, "d128", "Decimal(38, 6)", [0x01], [3, EndOfGranuleFlag | 2], dec128);

            byte[] uuidPayload = EncodeClickHouseUuid(sampleUuid);
            WriteSparseColumn(writer, "uid", "UUID", [0x01], [4, EndOfGranuleFlag | 1], uuidPayload);

            byte[] dtPayload = new byte[2 + 4 + 4 + 8];
            byte[] dateBytes = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(dateBytes, 10);
            WriteSparseColumn(writer, "d", "Date", [0x01], [0, EndOfGranuleFlag | 5], dateBytes);

            byte[] date32Bytes = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(date32Bytes, 5);
            WriteSparseColumn(writer, "d32d", "Date32", [0x01], [1, EndOfGranuleFlag | 4], date32Bytes);

            byte[] dateTimeBytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(dateTimeBytes, 60);
            WriteSparseColumn(writer, "dt", "DateTime", [0x01], [2, EndOfGranuleFlag | 3], dateTimeBytes);

            byte[] dt64Bytes = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(dt64Bytes, 1500);
            WriteSparseColumn(writer, "dt64", "DateTime64(3, 'UTC')", [0x01], [3, EndOfGranuleFlag | 2], dt64Bytes);

            ClickHouseWireWriter strPayload = new(64);
            strPayload.WriteString("alpha");
            WriteSparseColumn(writer, "s", "String", [0x01], [4, EndOfGranuleFlag | 1], strPayload.WrittenSpan);
            strPayload.Dispose();

            byte[] fsPayload = Encoding.UTF8.GetBytes("hi\0\0\0\0\0\0");
            WriteSparseColumn(writer, "fs", "FixedString(8)", [0x01], [5, EndOfGranuleFlag | 0], fsPayload);

            byte[] enumPayload = [7, 9];
            WriteSparseColumn(writer, "en", "Enum8('first' = 7, 'second' = 9)", [0x01], [1, 1, EndOfGranuleFlag | 2], enumPayload);

            await writer.FlushRawAsync(ms, CancellationToken.None);
            writer.Dispose();
        }

        ms.Position = 0;
        using ClickHouseWireReader reader = new(ms, 4096);
        using ClickHouseBlock block = await ClickHouseColumnReader.ReadBlockAsync(
            reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        block.Columns[0].GetDecimal(1).Should().Be(12.34m);
        block.Columns[0].GetDecimal(0).Should().Be(0m);
        block.Columns[1].GetDecimal(2).Should().Be(98.7654m);
        block.Columns[1].GetDecimal(0).Should().Be(0m);
        block.Columns[2].GetDecimal(3).Should().Be(42.000000m);
        block.Columns[2].GetDecimal(0).Should().Be(0m);

        block.Columns[3].GetGuid(4).Should().Be(sampleUuid);
        block.Columns[3].GetGuid(0).Should().Be(Guid.Empty);

        block.Columns[4].GetDateTime(0).Should().Be(ClickHouseTimeMath.UnixEpochUtc.AddDays(10));
        block.Columns[4].GetDateTime(1).Should().Be(ClickHouseTimeMath.UnixEpochUtc);
        block.Columns[5].GetDateTime(1).Should().Be(ClickHouseTimeMath.UnixEpochUtc.AddDays(5));
        block.Columns[5].GetDateTime(0).Should().Be(ClickHouseTimeMath.UnixEpochUtc);
        block.Columns[6].GetDateTime(2).Should().Be(ClickHouseTimeMath.UnixEpochUtc.AddSeconds(60));
        block.Columns[6].GetDateTime(0).Should().Be(ClickHouseTimeMath.UnixEpochUtc);
        block.Columns[7].GetDateTime(3).Should().Be(ClickHouseTimeMath.DateTime64ToUtc(1500, 3));
        block.Columns[7].GetDateTimeOffset(0).Should().Be(new DateTimeOffset(ClickHouseTimeMath.UnixEpochUtc, TimeSpan.Zero));

        block.Columns[8].GetString(4).Should().Be("alpha");
        block.Columns[8].GetString(0).Should().BeEmpty();
        block.Columns[8].GetUtf8Span(0).Length.Should().Be(0);

        block.Columns[9].GetString(5).Should().Be("hi");
        block.Columns[9].GetString(0).Should().BeEmpty();
        block.Columns[9].GetUtf8Span(0).Length.Should().Be(0);

        IClickHouseColumn enumCol = block.Columns[10];
        enumCol.GetInt64(0).Should().Be(7);
        enumCol.GetString(0).Should().Be("first");
        enumCol.GetValue(0).Should().Be("first");
        enumCol.GetString(1).Should().Be("first");
        enumCol.GetInt64(3).Should().Be(9);
        enumCol.GetString(3).Should().Be("second");
    }

    [Fact]
    public async Task SparseNullableLowCardinalityArrayMapAndTupleVariants_DecodeAccurately()
    {
        await using MemoryStream ms = new();
        {
            ClickHouseWireWriter writer = new(8192);
            WriteBlockHeader(writer, 6, 9);

            ClickHouseWireWriter nullStr = new(64);
            nullStr.WriteByte(0);
            nullStr.WriteByte(1);
            nullStr.WriteString("present");
            nullStr.WriteString(string.Empty);
            WriteSparseColumn(writer, "ns", "Nullable(String)", [0x01], [2, 1, EndOfGranuleFlag | 1], nullStr.WrittenSpan);
            nullStr.Dispose();

            byte[] nullInt = new byte[1 + 8];
            nullInt[0] = 0;
            BinaryPrimitives.WriteInt64LittleEndian(nullInt.AsSpan(1), 777);
            WriteSparseColumn(writer, "ni", "Nullable(Int64)", [0x01], [3, EndOfGranuleFlag | 2], nullInt);

            ClickHouseWireWriter lcWriter = new(128);
            lcWriter.WriteInt64LE(512);
            lcWriter.WriteInt64LE(2);
            lcWriter.WriteString(string.Empty);
            lcWriter.WriteString("rare");
            lcWriter.WriteInt64LE(1);
            lcWriter.WriteByte(1);
            WriteSparseColumn(writer, "lc", "LowCardinality(String)", [0x01], [4, EndOfGranuleFlag | 1], lcWriter.WrittenSpan, prefixBytes: BitConverter.GetBytes(1L));
            lcWriter.Dispose();

            ClickHouseWireWriter lcNullWriter = new(128);
            lcNullWriter.WriteInt64LE(512);
            lcNullWriter.WriteInt64LE(2);
            lcNullWriter.WriteString(string.Empty);
            lcNullWriter.WriteString("tag");
            lcNullWriter.WriteInt64LE(1);
            lcNullWriter.WriteByte(1);
            WriteSparseColumn(writer, "lcn", "LowCardinality(Nullable(String))", [0x01], [1, EndOfGranuleFlag | 4], lcNullWriter.WrittenSpan, prefixBytes: BitConverter.GetBytes(1L));
            lcNullWriter.Dispose();

            ClickHouseWireWriter arrWriter = new(64);
            arrWriter.WriteInt64LE(2);
            arrWriter.WriteInt64LE(10);
            arrWriter.WriteInt64LE(20);
            WriteSparseColumn(writer, "arr", "Array(UInt64)", [0x01], [2, EndOfGranuleFlag | 3], arrWriter.WrittenSpan);
            arrWriter.Dispose();

            ClickHouseWireWriter mapWriter = new(64);
            mapWriter.WriteInt64LE(1);
            mapWriter.WriteString("k");
            mapWriter.WriteInt64LE(55);
            WriteSparseColumn(writer, "mp", "Map(String, Int64)", [0x01], [3, EndOfGranuleFlag | 2], mapWriter.WrittenSpan);
            mapWriter.Dispose();

            ClickHouseWireWriter tupMixedWriter = new(128);
            tupMixedWriter.WriteInt64LE(42);
            for (int r = 0; r < 6; r++)
            {
                tupMixedWriter.WriteString(r == 1 ? "mid" : string.Empty);
            }
            WriteSparseColumn(writer, "tupMixed", "Tuple(UInt64, String)", [0x00, 0x01, 0x00], null, tupMixedWriter.WrittenSpan, customKindsEncoded: true, customSparseChildOffsets: [2, EndOfGranuleFlag | 3]);
            tupMixedWriter.Dispose();

            ClickHouseWireWriter nestedTup = new(128);
            WriteSparseEncodedStream(nestedTup, [1, EndOfGranuleFlag | 4], BitConverter.GetBytes(99UL));
            ClickHouseWireWriter strOnly = new(32);
            strOnly.WriteString("nest");
            WriteSparseEncodedStream(nestedTup, [3, EndOfGranuleFlag | 2], strOnly.WrittenSpan);
            strOnly.Dispose();
            WriteSparseEncodedStream(nestedTup, [4, EndOfGranuleFlag | 1], BitConverter.GetBytes(-5L));
            WriteSparseColumn(writer, "ntup", "Tuple(Tuple(UInt64, String), Int64)", [0x00, 0x00, 0x01, 0x01, 0x01], null, nestedTup.WrittenSpan, customKindsEncoded: true);
            nestedTup.Dispose();

            ClickHouseWireWriter outerTup = new(64);
            outerTup.WriteInt64LE(88);
            outerTup.WriteString("outer");
            WriteSparseColumn(writer, "otup", "Tuple(UInt64, String)", [0x01, 0x00, 0x00], [5, EndOfGranuleFlag | 0], outerTup.WrittenSpan);
            outerTup.Dispose();

            await writer.FlushRawAsync(ms, CancellationToken.None);
            writer.Dispose();
        }

        ms.Position = 0;
        using ClickHouseWireReader reader = new(ms, 8192);
        using ClickHouseBlock block = await ClickHouseColumnReader.ReadBlockAsync(
            reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        IClickHouseColumn ns = block.Columns[0];
        ns.IsNull(0).Should().BeTrue();
        ns.GetValue(0).Should().Be(DBNull.Value);
        ns.IsNull(2).Should().BeFalse();
        ns.GetString(2).Should().Be("present");
        ns.IsNull(4).Should().BeTrue();

        IClickHouseColumn ni = block.Columns[1];
        ni.IsNull(1).Should().BeTrue();
        ni.GetValue(1).Should().Be(DBNull.Value);
        ni.GetInt64(3).Should().Be(777);

        IClickHouseColumn lc = block.Columns[2];
        lc.IsNull(0).Should().BeFalse();
        lc.GetString(0).Should().BeEmpty();
        lc.GetString(4).Should().Be("rare");

        IClickHouseColumn lcn = block.Columns[3];
        lcn.IsNull(0).Should().BeTrue();
        lcn.GetValue(0).Should().Be(DBNull.Value);
        lcn.IsNull(1).Should().BeFalse();
        lcn.GetString(1).Should().Be("tag");

        IClickHouseColumn arr = block.Columns[4];
        arr.GetValue(0).Should().BeEquivalentTo(Array.Empty<ulong>());
        arr.GetValue(2).Should().BeEquivalentTo(new ulong[] { 10, 20 });

        IClickHouseColumn mp = block.Columns[5];
        mp.GetValue(0).Should().BeOfType<object[]>().Which.Should().BeEmpty();
        object[] mapVal = (object[])mp.GetValue(3);
        mapVal.Should().HaveCount(1);
        ((object[])mapVal[0]).Should().Equal("k", 55L);

        IClickHouseColumn tupMixed = block.Columns[6];
        ((object[])tupMixed.GetValue(0)).Should().Equal(0UL, string.Empty);
        ((object[])tupMixed.GetValue(1)).Should().Equal(0UL, "mid");
        ((object[])tupMixed.GetValue(2)).Should().Equal(42UL, string.Empty);

        IClickHouseColumn ntup = block.Columns[7];
        object[] nt1 = (object[])ntup.GetValue(1);
        ((object[])nt1[0]).Should().Equal(99UL, string.Empty);
        nt1[1].Should().Be(0L);
        object[] nt4 = (object[])ntup.GetValue(4);
        ((object[])nt4[0]).Should().Equal(0UL, string.Empty);
        nt4[1].Should().Be(-5L);

        IClickHouseColumn otup = block.Columns[8];
        ((object[])otup.GetValue(0)).Should().Equal(0UL, string.Empty);
        otup.GetString(0).Should().Be("(0, )");
        ((object[])otup.GetValue(5)).Should().Equal(88UL, "outer");
    }

    [Theory]
    [InlineData(ClickHouseCompressionMethod.None)]
    [InlineData(ClickHouseCompressionMethod.Lz4)]
    [InlineData(ClickHouseCompressionMethod.Zstd)]
    public async Task SparseBlock_RoundtripsAcrossCompressionModesWithZeroRowHeaderAndDenseMix(ClickHouseCompressionMethod method)
    {
        await using MemoryStream wireStream = new();
        {
            ClickHouseWireWriter headerWriter = new(1024);
            WriteBlockHeader(headerWriter, 0, 2);
            headerWriter.WriteString("id");
            headerWriter.WriteString("UInt64");
            headerWriter.WriteByte(0);
            headerWriter.WriteString("val");
            headerWriter.WriteString("UInt64");
            headerWriter.WriteByte(1);
            headerWriter.WriteByte(1);

            if (method == ClickHouseCompressionMethod.None)
            {
                await headerWriter.FlushRawAsync(wireStream, CancellationToken.None);
            }
            else
            {
                await headerWriter.FlushCompressedAsync(wireStream, method, 1, CancellationToken.None);
            }
            headerWriter.Dispose();

            ClickHouseWireWriter dataWriter = new(4096);
            WriteBlockHeader(dataWriter, 10, 2);

            dataWriter.WriteString("id");
            dataWriter.WriteString("UInt64");
            dataWriter.WriteByte(0);
            for (ulong r = 0; r < 10; r++)
            {
                dataWriter.WriteInt64LE((long)r);
            }

            dataWriter.WriteString("val");
            dataWriter.WriteString("UInt64");
            dataWriter.WriteByte(1);
            dataWriter.WriteByte(1);
            WriteSparseEncodedStream(dataWriter, [0, 0, 7, EndOfGranuleFlag | 0], [11, 0, 0, 0, 0, 0, 0, 0, 22, 0, 0, 0, 0, 0, 0, 0, 99, 0, 0, 0, 0, 0, 0, 0]);

            if (method == ClickHouseCompressionMethod.None)
            {
                await dataWriter.FlushRawAsync(wireStream, CancellationToken.None);
            }
            else
            {
                await dataWriter.FlushCompressedAsync(wireStream, method, 1, CancellationToken.None);
            }
            dataWriter.Dispose();
        }

        wireStream.Position = 0;
        bool compressed = method != ClickHouseCompressionMethod.None;
        using ClickHouseWireReader reader = new(wireStream, 4096);

        using ClickHouseBlock emptyHeader = await ClickHouseColumnReader.ReadBlockAsync(
            reader, ClickHouseProtocolRevision.ClientRevision, compressed, CancellationToken.None);
        emptyHeader.RowCount.Should().Be(0);
        emptyHeader.Schemas.Should().HaveCount(2);

        using ClickHouseBlock data = await ClickHouseColumnReader.ReadBlockAsync(
            reader, ClickHouseProtocolRevision.ClientRevision, compressed, CancellationToken.None);
        data.RowCount.Should().Be(10);
        data.Columns[1].GetUInt64(0).Should().Be(11UL);
        data.Columns[1].GetUInt64(1).Should().Be(22UL);
        data.Columns[1].GetUInt64(2).Should().Be(0UL);
        data.Columns[1].GetUInt64(9).Should().Be(99UL);
    }

    [Fact]
    public async Task SparseLargeColumn_AllDefaultsFirstLastDenseAndRandomCursorAccessWorkDeterministically()
    {
        await using MemoryStream allZeroStream = new();
        {
            ClickHouseWireWriter w = new(256);
            WriteBlockHeader(w, 500, 1);
            WriteSparseColumn(w, "z", "UInt64", [0x01], [EndOfGranuleFlag | 500], ReadOnlySpan<byte>.Empty);
            await w.FlushRawAsync(allZeroStream, CancellationToken.None);
            w.Dispose();
        }
        allZeroStream.Position = 0;
        using (ClickHouseWireReader zeroReader = new(allZeroStream, 256))
        using (ClickHouseBlock zeroBlock = await ClickHouseColumnReader.ReadBlockAsync(zeroReader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None))
        {
            for (int r = 0; r < 500; r += 37)
            {
                zeroBlock.Columns[0].GetUInt64(r).Should().Be(0UL);
            }
            zeroBlock.Columns[0].GetUInt64(499).Should().Be(0UL);
        }

        const int totalRows = 100_000;
        Dictionary<int, ulong> expected = new()
        {
            [0] = 1,
            [1] = 2,
            [50_002] = 3,
            [50_003] = 4,
            [99_999] = 5,
        };
        ulong[] runs = [0, 0, 50_000, 0, 49_995, EndOfGranuleFlag | 0];
        byte[] payload = new byte[5 * 8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(0, 8), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(8, 8), 2);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(16, 8), 3);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(24, 8), 4);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(32, 8), 5);

        await using MemoryStream largeStream = new();
        {
            ClickHouseWireWriter w = new(1024);
            WriteBlockHeader(w, totalRows, 1);
            WriteSparseColumn(w, "big", "UInt64", [0x01], runs, payload);
            await w.FlushRawAsync(largeStream, CancellationToken.None);
            w.Dispose();
        }

        largeStream.Position = 0;
        using ClickHouseWireReader largeReader = new(largeStream, 4096);
        using ClickHouseBlock largeBlock = await ClickHouseColumnReader.ReadBlockAsync(largeReader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);
        IClickHouseColumn big = largeBlock.Columns[0];

        for (int r = 0; r < totalRows; r++)
        {
            ulong exp = expected.GetValueOrDefault(r, 0UL);
            big.GetUInt64(r).Should().Be(exp);
        }

        for (int r = totalRows - 1; r >= 0; r -= 997)
        {
            big.GetUInt64(r).Should().Be(expected.GetValueOrDefault(r, 0UL));
        }

        Random rng = new(42);
        for (int i = 0; i < 2000; i++)
        {
            int idx = i < 5 ? i : rng.Next(totalRows);
            big.GetUInt64(idx).Should().Be(expected.GetValueOrDefault(idx, 0UL));
        }
        big.GetUInt64(50_002).Should().Be(3UL);
        big.GetUInt64(50_003).Should().Be(4UL);
        big.GetUInt64(99_999).Should().Be(5UL);
    }

    [Fact]
    public async Task SparseAllDenseBlock_ZeroRunsForEveryRow_DecodesCleanly()
    {
        const int rows = 80;
        ulong[] runs = new ulong[rows + 1];
        byte[] payload = new byte[rows * 8];
        for (int i = 0; i < rows; i++)
        {
            runs[i] = 0;
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(i * 8, 8), (ulong)(i + 10));
        }
        runs[rows] = EndOfGranuleFlag | 0;

        await using MemoryStream ms = new();
        {
            ClickHouseWireWriter w = new(2048);
            WriteBlockHeader(w, rows, 1);
            WriteSparseColumn(w, "dense", "UInt64", [0x01], runs, payload);
            await w.FlushRawAsync(ms, CancellationToken.None);
            w.Dispose();
        }

        ms.Position = 0;
        using ClickHouseWireReader reader = new(ms, 2048);
        using ClickHouseBlock block = await ClickHouseColumnReader.ReadBlockAsync(reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);
        for (int i = 0; i < rows; i++)
        {
            block.Columns[0].GetUInt64(i).Should().Be((ulong)(i + 10));
        }
    }

    [Theory]
    [InlineData(0x02)]
    [InlineData(0x7F)]
    public async Task UnsupportedCustomSerializationKind_ThrowsProtocolError(byte badKind)
    {
        await using MemoryStream ms = new();
        {
            ClickHouseWireWriter w = new(256);
            WriteBlockHeader(w, 2, 1);
            w.WriteString("x");
            w.WriteString("UInt64");
            w.WriteByte(1);
            w.WriteByte(badKind);
            await w.FlushRawAsync(ms, CancellationToken.None);
            w.Dispose();
        }

        ms.Position = 0;
        using ClickHouseWireReader reader = new(ms, 256);
        ClickHouseException ex = await Assert.ThrowsAsync<ClickHouseException>(() =>
            ClickHouseColumnReader.ReadBlockAsync(reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None).AsTask());
        ex.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
    }

    [Theory]
    [InlineData(5, 10UL, false)]
    [InlineData(5, 2UL, true)]
    [InlineData(5, 5UL, false)]
    public async Task MalformedSparseOffsets_ThrowsProtocolError(int rowCount, ulong groupValue, bool withEndFlag)
    {
        await using MemoryStream ms = new();
        {
            ClickHouseWireWriter w = new(256);
            WriteBlockHeader(w, rowCount, 1);
            ulong encoded = withEndFlag ? (EndOfGranuleFlag | groupValue) : groupValue;
            WriteSparseColumn(w, "x", "UInt64", [0x01], [encoded], ReadOnlySpan<byte>.Empty);
            await w.FlushRawAsync(ms, CancellationToken.None);
            w.Dispose();
        }

        ms.Position = 0;
        using ClickHouseWireReader reader = new(ms, 256);
        ClickHouseException ex = await Assert.ThrowsAsync<ClickHouseException>(() =>
            ClickHouseColumnReader.ReadBlockAsync(reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None).AsTask());
        ex.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
    }

    [Fact]
    public async Task SparseColumnGuards_RejectOutOfRangeRowsAndInvalidTypedGetters()
    {
        await using MemoryStream ms = new();
        {
            ClickHouseWireWriter w = new(512);
            WriteBlockHeader(w, 4, 3);
            WriteSparseColumn(w, "u", "UInt64", [0x01], [EndOfGranuleFlag | 4], ReadOnlySpan<byte>.Empty);
            WriteSparseColumn(w, "id", "UUID", [0x01], [EndOfGranuleFlag | 4], ReadOnlySpan<byte>.Empty);
            WriteSparseColumn(w, "s", "String", [0x01], [EndOfGranuleFlag | 4], ReadOnlySpan<byte>.Empty);
            await w.FlushRawAsync(ms, CancellationToken.None);
            w.Dispose();
        }

        ms.Position = 0;
        using ClickHouseWireReader reader = new(ms, 512);
        using ClickHouseBlock block = await ClickHouseColumnReader.ReadBlockAsync(reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        IClickHouseColumn uCol = block.Columns[0];
        IClickHouseColumn idCol = block.Columns[1];
        IClickHouseColumn sCol = block.Columns[2];

        Action neg = () => uCol.GetUInt64(-1);
        Action over = () => uCol.GetUInt64(4);
        neg.Should().Throw<ArgumentOutOfRangeException>();
        over.Should().Throw<ArgumentOutOfRangeException>();

        Action uAsGuid = () => uCol.GetGuid(0);
        Action uAsDate = () => uCol.GetDateTime(0);
        Action uAsSpan = () => uCol.GetUtf8Span(0);
        Action idAsInt64 = () => idCol.GetInt64(0);
        Action idAsUInt64 = () => idCol.GetUInt64(0);
        Action idAsDouble = () => idCol.GetDouble(0);
        Action idAsDecimal = () => idCol.GetDecimal(0);
        Action idAsBool = () => idCol.GetBoolean(0);
        Action sAsInt64 = () => sCol.GetInt64(0);

        uAsGuid.Should().Throw<InvalidCastException>();
        uAsDate.Should().Throw<InvalidCastException>();
        uAsSpan.Should().Throw<InvalidCastException>();
        idAsInt64.Should().Throw<InvalidCastException>();
        idAsUInt64.Should().Throw<InvalidCastException>();
        idAsDouble.Should().Throw<InvalidCastException>();
        idAsDecimal.Should().Throw<InvalidCastException>();
        idAsBool.Should().Throw<InvalidCastException>();
        sAsInt64.Should().Throw<FormatException>();

        uCol.GetDecimal(0).Should().Be(0m);
        uCol.GetDouble(0).Should().Be(0d);
        uCol.GetString(0).Should().Be("0");

        uCol.Dispose();
        uCol.Dispose();
    }

    [Fact]
    public async Task SparseEnumsZeroKeyEnum16AndAllArrayDefaultElementTypes_DecodeAccurately()
    {
        await using MemoryStream ms = new();
        {
            ClickHouseWireWriter w = new(4096);
            WriteBlockHeader(w, 4, 9);

            WriteSparseColumn(w, "ez", "Enum8('zero' = 0, 'one' = 1)", [0x01], [2, EndOfGranuleFlag | 1], [1]);

            byte[] e16Payload = new byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(e16Payload, 2000);
            WriteSparseColumn(w, "e16", "Enum16('a' = 1000, 'b' = 2000)", [0x01], [3, EndOfGranuleFlag | 0], e16Payload);

            ClickHouseWireWriter arrStr = new(32);
            arrStr.WriteInt64LE(1);
            arrStr.WriteString("x");
            WriteSparseColumn(w, "as", "Array(String)", [0x01], [0, EndOfGranuleFlag | 3], arrStr.WrittenSpan);
            arrStr.Dispose();

            WriteSparseColumn(w, "af64", "Array(Float64)", [0x01], [EndOfGranuleFlag | 4], ReadOnlySpan<byte>.Empty);
            WriteSparseColumn(w, "af32", "Array(Float32)", [0x01], [EndOfGranuleFlag | 4], ReadOnlySpan<byte>.Empty);
            WriteSparseColumn(w, "ai64", "Array(Int64)", [0x01], [EndOfGranuleFlag | 4], ReadOnlySpan<byte>.Empty);
            WriteSparseColumn(w, "ai32", "Array(Int32)", [0x01], [EndOfGranuleFlag | 4], ReadOnlySpan<byte>.Empty);
            WriteSparseColumn(w, "au32", "Array(UInt32)", [0x01], [EndOfGranuleFlag | 4], ReadOnlySpan<byte>.Empty);
            WriteSparseColumn(w, "auid", "Array(UUID)", [0x01], [EndOfGranuleFlag | 4], ReadOnlySpan<byte>.Empty);

            await w.FlushRawAsync(ms, CancellationToken.None);
            w.Dispose();
        }

        ms.Position = 0;
        using ClickHouseWireReader reader = new(ms, 4096);
        using ClickHouseBlock block = await ClickHouseColumnReader.ReadBlockAsync(reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        block.Columns[0].GetInt64(0).Should().Be(0L);
        block.Columns[0].GetString(0).Should().Be("zero");
        block.Columns[0].GetInt64(2).Should().Be(1L);
        block.Columns[0].GetString(2).Should().Be("one");

        block.Columns[1].GetInt64(0).Should().Be(1000L);
        block.Columns[1].GetString(0).Should().Be("a");
        block.Columns[1].GetValue(0).Should().Be("a");
        block.Columns[1].GetInt64(3).Should().Be(2000L);
        block.Columns[1].GetString(3).Should().Be("b");

        block.Columns[2].GetValue(0).Should().BeEquivalentTo(new[] { "x" });
        block.Columns[2].GetValue(1).Should().BeOfType<string[]>().Which.Should().BeEmpty();
        block.Columns[3].GetValue(0).Should().BeOfType<double[]>().Which.Should().BeEmpty();
        block.Columns[4].GetValue(0).Should().BeOfType<float[]>().Which.Should().BeEmpty();
        block.Columns[5].GetValue(0).Should().BeOfType<long[]>().Which.Should().BeEmpty();
        block.Columns[6].GetValue(0).Should().BeOfType<int[]>().Which.Should().BeEmpty();
        block.Columns[7].GetValue(0).Should().BeOfType<uint[]>().Which.Should().BeEmpty();
        block.Columns[8].GetValue(0).Should().BeOfType<object[]>().Which.Should().BeEmpty();
    }

    [Theory]
    [InlineData(54_459UL, 5)]
    [InlineData(54_460UL, 6)]
    [InlineData(54_463UL, 7)]
    [InlineData(54_465UL, 7)]
    public async Task ProgressPacketSkipsExactVarUIntCountAcrossRevisions_OnMockTcpServer(ulong serverRev, int expectedProgressVarints)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            using NetworkStream ns = client.GetStream();
            ClickHouseWireReader reader = new(ns, 4096);
            ClickHouseWireWriter writer = new(1024);

            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            ulong clientRev = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);

            ulong effective = Math.Min(clientRev, serverRev);
            writer.WriteVarUInt(ClickHouseServerPacket.Hello);
            writer.WriteString("MockCH");
            writer.WriteVarUInt(25);
            writer.WriteVarUInt(3);
            writer.WriteVarUInt(serverRev);
            writer.WriteString("UTC");
            writer.WriteString("MockCH");
            writer.WriteVarUInt(1);
            if (effective >= ClickHouseProtocolRevision.WithPasswordComplexityRules)
            {
                writer.WriteVarUInt(0);
            }
            if (effective >= ClickHouseProtocolRevision.WithNonce)
            {
                writer.WriteInt64LE(0);
            }
            await writer.FlushRawAsync(ns, CancellationToken.None);
            await ns.FlushAsync(CancellationToken.None);

            _ = await reader.ReadStringAsync(CancellationToken.None);

            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadByteAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadInt64LEAsync(CancellationToken.None);
            _ = await reader.ReadByteAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadByteAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            while (true)
            {
                string key = await reader.ReadStringAsync(CancellationToken.None);
                if (key.Length == 0) break;
                _ = await reader.ReadVarUIntAsync(CancellationToken.None);
                _ = await reader.ReadStringAsync(CancellationToken.None);
            }
            _ = await reader.ReadStringAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            while (true)
            {
                string key = await reader.ReadStringAsync(CancellationToken.None);
                if (key.Length == 0) break;
                _ = await reader.ReadVarUIntAsync(CancellationToken.None);
                _ = await reader.ReadStringAsync(CancellationToken.None);
            }
            _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            _ = await reader.ReadStringAsync(CancellationToken.None);
            using ClickHouseBlock emptyRequestBlock = await ClickHouseColumnReader.ReadBlockAsync(reader, effective, false, CancellationToken.None);

            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Progress);
            for (int v = 0; v < expectedProgressVarints; v++)
            {
                writer.WriteVarUInt((ulong)(v + 1));
            }
            writer.WriteVarUInt(ClickHouseServerPacket.Data);
            writer.WriteString(string.Empty);
            WriteBlockHeader(writer, 1, 1);
            writer.WriteString("v");
            writer.WriteString("UInt64");
            writer.WriteByte(0);
            writer.WriteInt64LE(42);
            writer.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
            await writer.FlushRawAsync(ns, CancellationToken.None);
            await ns.FlushAsync(CancellationToken.None);
            writer.Dispose();
        });

        await using ClickHouseConnection conn = new($"Host=127.0.0.1;Port={port};Compress=false;");
        await conn.OpenAsync();
        conn.ServerVersion.Should().Be("25.3.1");
        conn.NegotiatedRevision.Should().Be(Math.Min(ClickHouseProtocolRevision.ClientRevision, serverRev));
        await using ClickHouseCommand cmd = conn.CreateCommand("SELECT 42");
        object? scalar = await cmd.ExecuteScalarAsync();
        Convert.ToUInt64(scalar).Should().Be(42UL);
        await serverTask;
    }

    private static void WriteBlockHeader(ClickHouseWireWriter writer, int rowCount, int columnCount)
    {
        ClickHouseBlockEncoder.WriteBlockInfo(writer);
        writer.WriteVarUInt((ulong)columnCount);
        writer.WriteVarUInt((ulong)rowCount);
    }

    private static void WriteSparseColumn(
        ClickHouseWireWriter writer,
        string name,
        string type,
        ReadOnlySpan<byte> customKinds,
        ulong[]? offsetRuns,
        ReadOnlySpan<byte> payload,
        bool customKindsEncoded = true,
        ulong[]? customSparseChildOffsets = null,
        ReadOnlySpan<byte> prefixBytes = default)
    {
        writer.WriteString(name);
        writer.WriteString(type);
        if (customKindsEncoded)
        {
            writer.WriteByte(1);
            writer.WriteBytes(customKinds);
        }
        else
        {
            writer.WriteByte(0);
        }

        if (prefixBytes.Length > 0)
        {
            writer.WriteBytes(prefixBytes);
        }

        if (offsetRuns is not null)
        {
            WriteSparseEncodedStream(writer, offsetRuns, payload);
        }
        else if (customSparseChildOffsets is not null)
        {
            WriteSparseEncodedStream(writer, customSparseChildOffsets, payload);
        }
        else
        {
            writer.WriteBytes(payload);
        }
    }

    private static void WriteSparseEncodedStream(ClickHouseWireWriter writer, ulong[] runs, ReadOnlySpan<byte> payload)
    {
        for (int i = 0; i < runs.Length; i++)
        {
            writer.WriteVarUInt(runs[i]);
        }
        if (payload.Length > 0)
        {
            writer.WriteBytes(payload);
        }
    }

    private static byte[] EncodeClickHouseUuid(Guid guid)
    {
        byte[] rfc = new byte[16];
        guid.TryWriteBytes(rfc, bigEndian: true, out _);
        byte[] wire = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(wire.AsSpan(0, 8), BinaryPrimitives.ReadUInt64BigEndian(rfc.AsSpan(0, 8)));
        BinaryPrimitives.WriteUInt64LittleEndian(wire.AsSpan(8, 8), BinaryPrimitives.ReadUInt64BigEndian(rfc.AsSpan(8, 8)));
        return wire;
    }
}
