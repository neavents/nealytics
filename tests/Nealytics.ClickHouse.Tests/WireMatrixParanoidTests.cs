using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

namespace Nealytics.ClickHouse.Tests;

public sealed class WireMatrixParanoidTests
{
    private static ClickHouseColumnSchema Schema(string name, string rawType) =>
        new(name, rawType, ClickHouseTypeDescriptor.Parse(rawType));

    [Theory]
    [InlineData("none", false)]
    [InlineData("disable", false)]
    [InlineData("require", true)]
    [InlineData("verifyca", true)]
    [InlineData("verifyfull", true)]
    [InlineData("verify-full", true)]
    public void ConnectionStringBuilder_ParsesEverySslModeVariant(string sslMode, bool expectedTls)
    {
        ClickHouseConnectionStringBuilder csb = new($"Host=ch;SslMode={sslMode};");
        csb.Tls.Should().Be(expectedTls);
        csb.Port.Should().Be(expectedTls ? 9440 : 9000);
    }

    [Theory]
    [InlineData("none", ClickHouseCompressionMethod.None)]
    [InlineData("off", ClickHouseCompressionMethod.None)]
    [InlineData("false", ClickHouseCompressionMethod.None)]
    [InlineData("lz4", ClickHouseCompressionMethod.Lz4)]
    [InlineData("true", ClickHouseCompressionMethod.Lz4)]
    [InlineData("zstd", ClickHouseCompressionMethod.Zstd)]
    public void ConnectionStringBuilder_ParsesEveryCompressionAlias(string raw, ClickHouseCompressionMethod expected)
    {
        ClickHouseConnectionStringBuilder csb = new($"Host=ch;CompressionMethod={raw};");
        csb.CompressionMethod.Should().Be(expected);
        csb.Compress.Should().Be(expected != ClickHouseCompressionMethod.None);
    }

    [Theory]
    [InlineData("limit")]
    [InlineData("offset")]
    [InlineData("max_threads")]
    [InlineData("max_execution_time")]
    [InlineData("max_rows_to_read")]
    [InlineData("max_bytes_to_read")]
    [InlineData("async_insert")]
    [InlineData("wait_for_async_insert")]
    [InlineData("insert_deduplication_token")]
    [InlineData("format")]
    [InlineData("database")]
    [InlineData("user")]
    [InlineData("settings")]
    [InlineData("readonly")]
    [InlineData("output_format_parquet_compression_method")]
    public void SqlParameters_AliasesEveryClickHouseSettingCollision(string reservedSettingName)
    {
        ClickHouseParameterCollection p = new();
        p.AddWithValue(reservedSettingName, 123);
        string sql = $"SELECT * FROM t WHERE x = {{{reservedSettingName}:Int32}}";
        string prepared = ClickHouseSqlParameters.PrepareSql(sql, p.Items, ClickHouseProtocolRevision.ClientRevision, out bool wire);
        wire.Should().BeTrue();
        prepared.Should().Be($"SELECT * FROM t WHERE x = {{__np_{reservedSettingName}:Int32}}");
    }

    [Theory]
    [InlineData(ClickHouseDbType.String)]
    [InlineData(ClickHouseDbType.FixedString)]
    [InlineData(ClickHouseDbType.UInt8)]
    [InlineData(ClickHouseDbType.UInt16)]
    [InlineData(ClickHouseDbType.UInt32)]
    [InlineData(ClickHouseDbType.UInt64)]
    [InlineData(ClickHouseDbType.Int8)]
    [InlineData(ClickHouseDbType.Int16)]
    [InlineData(ClickHouseDbType.Int32)]
    [InlineData(ClickHouseDbType.Int64)]
    [InlineData(ClickHouseDbType.Float32)]
    [InlineData(ClickHouseDbType.Float64)]
    [InlineData(ClickHouseDbType.Decimal)]
    [InlineData(ClickHouseDbType.Boolean)]
    [InlineData(ClickHouseDbType.Guid)]
    [InlineData(ClickHouseDbType.Date)]
    [InlineData(ClickHouseDbType.DateTime)]
    [InlineData(ClickHouseDbType.DateTime2)]
    public void ClickHouseParameter_PreservesAllClickHouseDbTypesUntilReset(ClickHouseDbType dbType)
    {
        ClickHouseParameter param = new() { ParameterName = "p", ClickHouseDbType = dbType };
        param.ClickHouseDbType.Should().Be(dbType);
        param.ResetDbType();
        param.ClickHouseDbType.Should().Be(ClickHouseDbType.String);
    }

    [Theory]
    [InlineData("UInt8", (byte)0)]
    [InlineData("UInt8", (byte)255)]
    [InlineData("UInt16", (byte)42)]
    [InlineData("UInt32", (byte)42)]
    [InlineData("UInt64", (byte)42)]
    [InlineData("Bool", (byte)1)]
    [InlineData("Nullable(UInt8)", (byte)9)]
    [InlineData("Nullable(UInt16)", (byte)9)]
    [InlineData("Nullable(UInt32)", (byte)9)]
    [InlineData("Nullable(UInt64)", (byte)9)]
    public async Task UInt8ColumnSource_WritesIntoAllCompatibleTargetTypes(string targetType, byte value)
    {
        using ClickHouseBlock block = await WriteAndReadSingleColumnAsync(
            targetType,
            ClickHouseColumnSources.UInt8("c", new[] { value }));
        block.Columns[0].GetUInt64(0).Should().Be(value);
    }

    [Theory]
    [InlineData("UInt32", 123u)]
    [InlineData("UInt64", 123u)]
    [InlineData("Int64", 123u)]
    [InlineData("Nullable(UInt32)", 123u)]
    [InlineData("Nullable(UInt64)", 123u)]
    [InlineData("Nullable(Int64)", 123u)]
    public async Task UInt32ColumnSource_WritesIntoAllCompatibleTargetTypes(string targetType, uint value)
    {
        using ClickHouseBlock block = await WriteAndReadSingleColumnAsync(
            targetType,
            ClickHouseColumnSources.UInt32("c", new[] { value }));
        block.Columns[0].GetUInt64(0).Should().Be(value);
    }

    [Theory]
    [InlineData("Int32", -77)]
    [InlineData("Int64", -77)]
    [InlineData("Nullable(Int32)", -77)]
    [InlineData("Nullable(Int64)", -77)]
    public async Task Int32ColumnSource_WritesIntoAllCompatibleTargetTypes(string targetType, int value)
    {
        using ClickHouseBlock block = await WriteAndReadSingleColumnAsync(
            targetType,
            ClickHouseColumnSources.Int32("c", new[] { value }));
        block.Columns[0].GetInt64(0).Should().Be(value);
    }

    [Theory]
    [InlineData("Int64", -500L)]
    [InlineData("Int32", -500L)]
    [InlineData("Nullable(Int64)", -500L)]
    [InlineData("Nullable(Int32)", -500L)]
    public async Task Int64ColumnSource_WritesIntoInt64AndNarrowInt32(string targetType, long value)
    {
        using ClickHouseBlock block = await WriteAndReadSingleColumnAsync(
            targetType,
            ClickHouseColumnSources.Int64("c", new[] { value }));
        block.Columns[0].GetInt64(0).Should().Be(value);
    }

    [Theory]
    [InlineData("UInt64", 200UL)]
    [InlineData("UInt32", 200UL)]
    [InlineData("UInt16", 200UL)]
    [InlineData("UInt8", 200UL)]
    [InlineData("Nullable(UInt64)", 200UL)]
    [InlineData("Nullable(UInt8)", 200UL)]
    public async Task UInt64ColumnSource_WritesIntoAllUnsignedWidths(string targetType, ulong value)
    {
        using ClickHouseBlock block = await WriteAndReadSingleColumnAsync(
            targetType,
            ClickHouseColumnSources.UInt64("c", new[] { value }));
        block.Columns[0].GetUInt64(0).Should().Be(value);
    }

    [Theory]
    [InlineData("Int32", (long)int.MaxValue + 1L)]
    [InlineData("Int32", (long)int.MinValue - 1L)]
    public void Int64ColumnSource_OverflowOnNarrowing_ThrowsOverflowException(string targetType, long overflowing)
    {
        using ClickHouseWireWriter w = new(256);
        Assert.Throws<OverflowException>(() => ClickHouseBlockEncoder.WriteDataBlock(
            w,
            [Schema("c", targetType)],
            new Dictionary<string, IClickHouseColumnSource>
            {
                ["c"] = ClickHouseColumnSources.Int64("c", new[] { overflowing }),
            },
            1,
            ClickHouseProtocolRevision.ClientRevision));
    }

    [Theory]
    [InlineData("UInt32", (ulong)uint.MaxValue + 1UL)]
    [InlineData("UInt16", (ulong)ushort.MaxValue + 1UL)]
    [InlineData("UInt8", (ulong)byte.MaxValue + 1UL)]
    public void UInt64ColumnSource_OverflowOnNarrowing_ThrowsOverflowException(string targetType, ulong overflowing)
    {
        using ClickHouseWireWriter w = new(256);
        Assert.Throws<OverflowException>(() => ClickHouseBlockEncoder.WriteDataBlock(
            w,
            [Schema("c", targetType)],
            new Dictionary<string, IClickHouseColumnSource>
            {
                ["c"] = ClickHouseColumnSources.UInt64("c", new[] { overflowing }),
            },
            1,
            ClickHouseProtocolRevision.ClientRevision));
    }

    [Theory]
    [InlineData("Float32", 3.25f)]
    [InlineData("Float64", 3.25f)]
    [InlineData("Nullable(Float32)", 3.25f)]
    [InlineData("Nullable(Float64)", 3.25f)]
    public async Task Float32ColumnSource_WritesIntoFloat32AndFloat64(string targetType, float value)
    {
        using ClickHouseBlock block = await WriteAndReadSingleColumnAsync(
            targetType,
            ClickHouseColumnSources.Float32("c", new[] { value }));
        block.Columns[0].GetDouble(0).Should().Be(value);
    }

    [Theory]
    [InlineData("Float64", -7.5d)]
    [InlineData("Float32", -7.5d)]
    [InlineData("Nullable(Float64)", -7.5d)]
    [InlineData("Nullable(Float32)", -7.5d)]
    public async Task Float64ColumnSource_WritesIntoFloat64AndFloat32(string targetType, double value)
    {
        using ClickHouseBlock block = await WriteAndReadSingleColumnAsync(
            targetType,
            ClickHouseColumnSources.Float64("c", new[] { value }));
        block.Columns[0].GetDouble(0).Should().Be(value);
    }

    [Theory]
    [InlineData("Int8")]
    [InlineData("UInt16")]
    [InlineData("Int16")]
    [InlineData("Int32")]
    [InlineData("Int64")]
    [InlineData("Float32")]
    [InlineData("Float64")]
    public void NonNullablePrimitiveIntoNullableSourceWithNull_ThrowsInvalidValue(string targetType)
    {
        IClickHouseColumnSource src = targetType switch
        {
            "Int8" => ClickHouseColumnSources.NullableUInt8("c", new byte?[] { null }),
            "UInt16" => ClickHouseColumnSources.NullableUInt16("c", new ushort?[] { null }),
            "Int16" => ClickHouseColumnSources.NullableInt16("c", new short?[] { null }),
            "Int32" => ClickHouseColumnSources.NullableInt32("c", new int?[] { null }),
            "Int64" => ClickHouseColumnSources.NullableInt64("c", new long?[] { null }),
            "Float32" => ClickHouseColumnSources.NullableFloat32("c", new float?[] { null }),
            "Float64" => ClickHouseColumnSources.NullableFloat64("c", new double?[] { null }),
            _ => throw new InvalidOperationException(),
        };

        using ClickHouseWireWriter w = new(256);
        string actualTarget = targetType == "Int8" ? "UInt8" : targetType;
        Assert.Throws<ClickHouseException>(() => ClickHouseBlockEncoder.WriteDataBlock(
            w,
            [Schema("c", actualTarget)],
            new Dictionary<string, IClickHouseColumnSource> { ["c"] = src },
            1,
            ClickHouseProtocolRevision.ClientRevision)).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);
    }

    [Theory]
    [InlineData(54_058UL)]
    [InlineData(54_372UL)]
    [InlineData(54_401UL)]
    [InlineData(54_449UL)]
    [InlineData(54_453UL)]
    [InlineData(54_454UL)]
    [InlineData(54_458UL)]
    [InlineData(54_459UL)]
    [InlineData(54_460UL)]
    [InlineData(54_461UL)]
    [InlineData(54_462UL)]
    [InlineData(54_463UL)]
    [InlineData(54_465UL)]
    public async Task WireBlockRoundtrip_SucceedsAcrossEveryHistoricalProtocolRevision(ulong revision)
    {
        using ClickHouseBlock block = await WriteAndReadSingleColumnAsync(
            "Int64",
            ClickHouseColumnSources.Int64("c", new[] { -42L, 99L }),
            2,
            revision);
        block.RowCount.Should().Be(2);
        block.Columns[0].GetInt64(0).Should().Be(-42L);
        block.Columns[0].GetInt64(1).Should().Be(99L);
    }

    [Theory]
    [InlineData("String")]
    [InlineData("Nullable(String)")]
    public async Task StringAndNullableTimeSources_WriteNullableTargets(string targetType)
    {
        using ClickHouseBlock strBlock = await WriteAndReadSingleColumnAsync(
            targetType,
            ClickHouseColumnSources.String("c", new[] { "hello", "" }),
            2);
        strBlock.Columns[0].GetString(0).Should().Be("hello");

        DateTime dt = new(2026, 9, 1, 12, 30, 0, DateTimeKind.Utc);
        string dtType = targetType == "String" ? "Nullable(DateTime)" : "Nullable(DateTime64(3, 'UTC'))";
        using ClickHouseBlock dtBlock = await WriteAndReadSingleColumnAsync(
            dtType,
            ClickHouseColumnSources.DateTime("c", new[] { dt }));
        dtBlock.Columns[0].GetDateTime(0).Should().Be(dt);

        using ClickHouseBlock dtoBlock = await WriteAndReadSingleColumnAsync(
            dtType,
            ClickHouseColumnSources.DateTimeOffset("c", new[] { new DateTimeOffset(dt, TimeSpan.Zero) }));
        dtoBlock.Columns[0].GetDateTime(0).Should().Be(dt);
    }

    [Theory]
    [InlineData("Decimal(9, 0)", 42)]
    [InlineData("Decimal(9, 2)", -12.34)]
    [InlineData("Decimal(18, 4)", 987654.3210)]
    [InlineData("Decimal(18, 8)", -0.00012345)]
    [InlineData("Decimal(38, 12)", 123456.123456789012)]
    public async Task DecimalRoundtrip_PreservesScaleAndNegativeSignsAcrossAllWidths(string decimalType, double inputAsDouble)
    {
        decimal val = Convert.ToDecimal(inputAsDouble);
        using ClickHouseBlock block = await WriteAndReadSingleColumnAsync(
            decimalType,
            ClickHouseColumnSources.NullableDecimal("c", new decimal?[] { val }));
        block.Columns[0].GetDecimal(0).Should().Be(val);
        block.Columns[0].GetDouble(0).Should().BeApproximately((double)val, 1e-6);
    }

    [Theory]
    [InlineData("Array(Int32)")]
    [InlineData("Array(DateTime64(3, 'UTC'))")]
    public async Task ArrayColumn_SupportsInt32TypedArrayAndObjectArrayFallbackAndRejectsInvalidScalarCasts(string arrayType)
    {
        using ClickHouseWireWriter w = new(1024);
        ClickHouseBlockEncoder.WriteBlockInfo(w);
        w.WriteVarUInt(1);
        w.WriteVarUInt(1);
        w.WriteString("arr"); w.WriteString(arrayType); w.WriteByte(0);
        w.WriteUInt64LE(1);
        if (arrayType == "Array(Int32)")
        {
            w.WriteInt32LE(42);
        }
        else
        {
            w.WriteInt64LE(1_700_000_000_000L);
        }

        await using MemoryStream ms = new(w.WrittenSpan.ToArray());
        using ClickHouseWireReader r = new(ms, 1024);
        using ClickHouseBlock blk = await ClickHouseColumnReader.ReadBlockAsync(
            r, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        blk.Columns[0].GetString(0).Should().NotBeNullOrEmpty();
        Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetUtf8Span(0));
        Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetInt64(0));
        Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetUInt64(0));
        Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetGuid(0));
        Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetDateTime(0));
        Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetDateTimeOffset(0));
        Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetDecimal(0));
        Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetBoolean(0));
    }

    [Theory]
    [InlineData("Bool")]
    [InlineData("String")]
    [InlineData("UUID")]
    [InlineData("DateTime")]
    [InlineData("Array(Int32)")]
    [InlineData("Tuple(String, Int32)")]
    public async Task SparseAllDefaultColumn_EnforcesTypeSpecificCastErrorsAcrossMethods(string sparseType)
    {
        using ClickHouseWireWriter w = new(512);
        ClickHouseBlockEncoder.WriteBlockInfo(w);
        w.WriteVarUInt(1);
        w.WriteVarUInt(2);
        w.WriteString("sp"); w.WriteString(sparseType); w.WriteByte(1);
        if (sparseType.StartsWith("Tuple(", StringComparison.Ordinal))
        {
            w.WriteByte(0x01); w.WriteByte(0x00); w.WriteByte(0x00);
        }
        else
        {
            w.WriteByte(0x01);
        }
        w.WriteVarUInt((1UL << 62) | 2UL);

        await using MemoryStream ms = new(w.WrittenSpan.ToArray());
        using ClickHouseWireReader r = new(ms, 512);
        using ClickHouseBlock blk = await ClickHouseColumnReader.ReadBlockAsync(
            r, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        IClickHouseColumn col = blk.Columns[0];
        col.GetValue(0).Should().NotBeNull();
        if (sparseType is not ("Array(Int32)" or "Tuple(String, Int32)"))
        {
            col.GetString(0).Should().NotBeNull();
        }
        if (sparseType != "UUID")
        {
            Assert.Throws<InvalidCastException>(() => col.GetGuid(0));
        }
        if (sparseType != "DateTime")
        {
            Assert.Throws<InvalidCastException>(() => col.GetDateTime(0));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task SparseDateTime64_AllPrecisions0Through7_RoundtripAccurately(int precision)
    {
        DateTime dt1 = new(2026, 11, 2, 14, 15, 16, DateTimeKind.Utc);
        long raw = ClickHouseTimeMath.UtcToDateTime64(dt1, precision);
        byte[] payload = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(payload, raw);

        using ClickHouseWireWriter w = new(512);
        ClickHouseBlockEncoder.WriteBlockInfo(w);
        w.WriteVarUInt(1);
        w.WriteVarUInt(2);
        w.WriteString("dt"); w.WriteString($"DateTime64({precision}, 'UTC')"); w.WriteByte(1);
        w.WriteByte(0x01);
        w.WriteVarUInt(1UL);
        w.WriteVarUInt(1UL << 62);
        w.WriteBytes(payload);

        await using MemoryStream ms = new(w.WrittenSpan.ToArray());
        using ClickHouseWireReader r = new(ms, 512);
        using ClickHouseBlock blk = await ClickHouseColumnReader.ReadBlockAsync(
            r, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        blk.Columns[0].GetDateTime(0).Should().Be(ClickHouseTimeMath.UnixEpochUtc);
        blk.Columns[0].GetDateTime(1).Should().Be(dt1);
    }

    [Theory]
    [InlineData("Tuple(Int32, String)", "GetUInt64")]
    [InlineData("Tuple(Int32, String)", "GetDouble")]
    [InlineData("Tuple(Int32, String)", "GetGuid")]
    [InlineData("Tuple(Int32, String)", "GetDateTime")]
    [InlineData("Tuple(Int32, String)", "GetDateTimeOffset")]
    [InlineData("Tuple(Int32, String)", "GetDecimal")]
    [InlineData("Tuple(Int32, String)", "GetBoolean")]
    [InlineData("Tuple(Int32, String)", "GetUtf8Span")]
    public async Task TupleColumn_ThrowsInvalidCastOnEveryScalarGetter(string tupleType, string getter)
    {
        using ClickHouseWireWriter w = new(512);
        ClickHouseBlockEncoder.WriteBlockInfo(w);
        w.WriteVarUInt(1);
        w.WriteVarUInt(1);
        w.WriteString("t"); w.WriteString(tupleType); w.WriteByte(0);
        w.WriteInt32LE(5);
        w.WriteString("hi");

        await using MemoryStream ms = new(w.WrittenSpan.ToArray());
        using ClickHouseWireReader r = new(ms, 512);
        using ClickHouseBlock blk = await ClickHouseColumnReader.ReadBlockAsync(
            r, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        Action act = getter switch
        {
            "GetUInt64" => () => _ = blk.Columns[0].GetUInt64(0),
            "GetDouble" => () => _ = blk.Columns[0].GetDouble(0),
            "GetGuid" => () => _ = blk.Columns[0].GetGuid(0),
            "GetDateTime" => () => _ = blk.Columns[0].GetDateTime(0),
            "GetDateTimeOffset" => () => _ = blk.Columns[0].GetDateTimeOffset(0),
            "GetDecimal" => () => _ = blk.Columns[0].GetDecimal(0),
            "GetBoolean" => () => _ = blk.Columns[0].GetBoolean(0),
            "GetUtf8Span" => () => _ = blk.Columns[0].GetUtf8Span(0),
            _ => throw new InvalidOperationException(),
        };
        act.Should().Throw<InvalidCastException>();
    }

    [Theory]
    [InlineData("Enum8('a' = 1, 'b' = 2)", 1, "a")]
    [InlineData("Enum16('lo' = -10, 'hi' = 300)", -10, "lo")]
    public async Task SparseEnum_DefaultKeyUsesFirstDeclaredKeyWhenZeroAbsent(string enumType, long expectedKey, string expectedLabel)
    {
        using ClickHouseWireWriter w = new(512);
        ClickHouseBlockEncoder.WriteBlockInfo(w);
        w.WriteVarUInt(1);
        w.WriteVarUInt(2);
        w.WriteString("e"); w.WriteString(enumType); w.WriteByte(1);
        w.WriteByte(0x01);
        w.WriteVarUInt((1UL << 62) | 2UL);

        await using MemoryStream ms = new(w.WrittenSpan.ToArray());
        using ClickHouseWireReader r = new(ms, 512);
        using ClickHouseBlock blk = await ClickHouseColumnReader.ReadBlockAsync(
            r, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        blk.Columns[0].GetInt64(0).Should().Be(expectedKey);
        blk.Columns[0].GetString(0).Should().Be(expectedLabel);
        blk.Columns[0].GetValue(0).Should().Be(expectedLabel);
        blk.Columns[0].GetDecimal(0).Should().Be(0m);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(192)]
    [InlineData(256)]
    [InlineData(513)]
    public void Lz4BlockCodec_RoundtripsBoundaryLengthsDeterministic(int length)
    {
        byte[] src = new byte[length];
        for (int i = 0; i < length; i++)
        {
            src[i] = (byte)(i % 7);
        }
        byte[] dst = new byte[Nealytics.ClickHouse.Compression.Lz4BlockCodec.MaxCompressedLength(length)];
        int written = Nealytics.ClickHouse.Compression.Lz4BlockCodec.Compress(src, dst);
        byte[] dec = new byte[length];
        Nealytics.ClickHouse.Compression.Lz4BlockCodec.Decompress(dst.AsSpan(0, written), dec).Should().Be(length);
        dec.Should().Equal(src);
    }

    private static async Task<ClickHouseBlock> WriteAndReadSingleColumnAsync(
        string rawType,
        IClickHouseColumnSource source,
        int rowCount = 1,
        ulong revision = ClickHouseProtocolRevision.ClientRevision)
    {
        using ClickHouseWireWriter writer = new(1024);
        ClickHouseBlockEncoder.WriteDataBlock(
            writer,
            [Schema("c", rawType)],
            new Dictionary<string, IClickHouseColumnSource> { ["c"] = source },
            rowCount,
            revision);

        await using MemoryStream ms = new(writer.WrittenSpan.ToArray());
        using ClickHouseWireReader reader = new(ms, 1024);
        return await ClickHouseColumnReader.ReadBlockAsync(reader, revision, false, CancellationToken.None);
    }
}
