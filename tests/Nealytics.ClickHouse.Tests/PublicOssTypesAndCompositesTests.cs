using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

namespace Nealytics.ClickHouse.Tests;

public sealed class PublicOssTypesAndCompositesTests
{
    private static ClickHouseColumnSchema Schema(string name, string rawType) =>
        new(name, rawType, ClickHouseTypeDescriptor.Parse(rawType));

    private static async Task<ClickHouseBlock> RoundtripBlockAsync(
        IReadOnlyList<ClickHouseColumnSchema> schemas,
        IReadOnlyDictionary<string, IClickHouseColumnSource> sources,
        int rowCount,
        ulong revision = ClickHouseProtocolRevision.ClientRevision)
    {
        using ClickHouseWireWriter writer = new(16 * 1024);
        ClickHouseBlockEncoder.WriteDataBlock(writer, schemas, sources, rowCount, revision);
        await using MemoryStream ms = new(writer.WrittenSpan.ToArray());
        using ClickHouseWireReader reader = new(ms, 16 * 1024);
        return await ClickHouseColumnReader.ReadBlockAsync(reader, revision, false, CancellationToken.None);
    }

    [Fact]
    public async Task IPv4AndIPv6_WireEncodingDecodingMappedAndRejections_AreExact()
    {
        IPAddress v4Sample = IPAddress.Parse("1.2.3.4");
        IPAddress v4Zero = IPAddress.Any;
        IPAddress v4Max = IPAddress.Broadcast;
        IPAddress v4Mapped = IPAddress.Parse("::ffff:10.20.30.40");
        IPAddress v6Sample = IPAddress.Parse("2001:db8::1");
        IPAddress v6Loop = IPAddress.IPv6Loopback;
        IPAddress v4Promoted = IPAddress.Parse("192.168.1.9");

        using ClickHouseWireWriter wireCheck = new(256);
        ClickHouseBlockEncoder.WriteDataBlock(
            wireCheck,
            [Schema("ip4", "IPv4"), Schema("ip6", "IPv6")],
            new Dictionary<string, IClickHouseColumnSource>
            {
                ["ip4"] = ClickHouseColumnSources.IpAddress("ip4", new IPAddress?[] { v4Sample, v4Zero, v4Max, v4Mapped }),
                ["ip6"] = ClickHouseColumnSources.IpAddress("ip6", new IPAddress?[] { v6Sample, v6Loop, IPAddress.IPv6Any, v4Promoted }),
            },
            4,
            ClickHouseProtocolRevision.ClientRevision);

        await using MemoryStream ms = new(wireCheck.WrittenSpan.ToArray());
        using ClickHouseWireReader reader = new(ms, 256);
        using ClickHouseBlock block = await ClickHouseColumnReader.ReadBlockAsync(reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        block.Columns[0].GetIpAddress(0).Should().Be(v4Sample);
        block.Columns[0].GetValue(0).Should().Be(v4Sample);
        block.Columns[0].GetString(0).Should().Be("1.2.3.4");
        block.Columns[0].GetIpAddress(1).Should().Be(v4Zero);
        block.Columns[0].GetIpAddress(2).Should().Be(v4Max);
        block.Columns[0].GetIpAddress(3).Should().Be(IPAddress.Parse("10.20.30.40"));

        block.Columns[1].GetIpAddress(0).Should().Be(v6Sample);
        block.Columns[1].GetIpAddress(1).Should().Be(v6Loop);
        block.Columns[1].GetIpAddress(2).Should().Be(IPAddress.IPv6Any);
        block.Columns[1].GetIpAddress(3).Should().Be(v4Promoted.MapToIPv6());

        byte[] exactV4Bytes = new byte[4];
        using (ClickHouseWireWriter singleV4 = new(64))
        {
            ClickHouseColumnSources.IpAddress("ip4", new IPAddress?[] { IPAddress.Parse("1.2.3.4") })
                .WriteData(singleV4, ClickHouseTypeDescriptor.Parse("IPv4"), 1);
            exactV4Bytes = singleV4.WrittenSpan.ToArray();
        }
        exactV4Bytes.Should().Equal(0x04, 0x03, 0x02, 0x01);

        Assert.Throws<ClickHouseException>(() =>
        {
            using ClickHouseWireWriter w = new(64);
            ClickHouseColumnSources.IpAddress("ip4", new IPAddress?[] { v6Sample })
                .WriteData(w, ClickHouseTypeDescriptor.Parse("IPv4"), 1);
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<ClickHouseException>(() =>
        {
            using ClickHouseWireWriter w = new(64);
            ClickHouseColumnSources.IpAddress("ip4", new IPAddress?[] { null })
                .WriteData(w, ClickHouseTypeDescriptor.Parse("IPv4"), 1);
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<InvalidCastException>(() => block.Columns[0].GetInt64(0));
        Assert.Throws<InvalidCastException>(() => block.Columns[0].GetDateOnly(0));
    }

    [Fact]
    public async Task Int128AndUInt128_BoundariesNullableAndOverflowChecks_AreExact()
    {
        Int128 bigNeg = Int128.MinValue;
        Int128 bigPos = Int128.MaxValue;
        UInt128 uMax = UInt128.MaxValue;
        UInt128 aboveSignedMax = (UInt128)Int128.MaxValue + 1;

        IReadOnlyList<ClickHouseColumnSchema> schemas =
        [
            Schema("i128", "Int128"),
            Schema("u128", "UInt128"),
            Schema("ni128", "Nullable(Int128)"),
            Schema("nu128", "Nullable(UInt128)"),
        ];

        Dictionary<string, IClickHouseColumnSource> sources = new()
        {
            ["i128"] = ClickHouseColumnSources.Int128("i128", new Int128[] { bigNeg, -1, 42, bigPos }),
            ["u128"] = ClickHouseColumnSources.UInt128("u128", new UInt128[] { UInt128.Zero, 7, aboveSignedMax, uMax }),
            ["ni128"] = ClickHouseColumnSources.NullableInt128("ni128", new Int128?[] { null, bigNeg, 0, bigPos }),
            ["nu128"] = ClickHouseColumnSources.NullableUInt128("nu128", new UInt128?[] { 9, null, aboveSignedMax, uMax }),
        };

        using ClickHouseBlock block = await RoundtripBlockAsync(schemas, sources, 4);

        block.Columns[0].GetInt128(0).Should().Be(bigNeg);
        block.Columns[0].GetInt128(1).Should().Be(-1);
        block.Columns[0].GetInt64(2).Should().Be(42L);
        block.Columns[0].GetInt128(3).Should().Be(bigPos);
        block.Columns[0].GetValue(3).Should().Be(bigPos);

        block.Columns[1].GetUInt128(0).Should().Be(UInt128.Zero);
        block.Columns[1].GetUInt64(1).Should().Be(7UL);
        block.Columns[1].GetUInt128(2).Should().Be(aboveSignedMax);
        block.Columns[1].GetUInt128(3).Should().Be(uMax);
        block.Columns[1].GetValue(3).Should().Be(uMax);

        block.Columns[2].IsNull(0).Should().BeTrue();
        block.Columns[2].GetInt128(1).Should().Be(bigNeg);
        block.Columns[3].IsNull(1).Should().BeTrue();
        block.Columns[3].GetUInt128(3).Should().Be(uMax);

        Assert.Throws<OverflowException>(() => block.Columns[0].GetInt64(0));
        Assert.Throws<OverflowException>(() => block.Columns[0].GetUInt128(1));
        Assert.Throws<OverflowException>(() => block.Columns[1].GetInt128(2));
        Assert.Throws<OverflowException>(() => block.Columns[1].GetUInt64(3));
    }

    [Fact]
    public async Task DateAndDate32_DateOnlyDateTimeAndRangeBoundaries_WorkAndRejectOutOfRange()
    {
        DateOnly dMin = new(1970, 1, 1);
        DateOnly dMax = new(2149, 6, 6);
        DateOnly d32Min = new(1900, 1, 1);
        DateOnly d32Max = new(2299, 12, 31);

        IReadOnlyList<ClickHouseColumnSchema> schemas =
        [
            Schema("d", "Date"),
            Schema("nd", "Nullable(Date)"),
            Schema("d32", "Date32"),
            Schema("nd32", "Nullable(Date32)"),
            Schema("d_dt", "Date"),
            Schema("d32_dto", "Nullable(Date32)"),
        ];

        Dictionary<string, IClickHouseColumnSource> sources = new()
        {
            ["d"] = ClickHouseColumnSources.DateOnly("d", new[] { dMin, new DateOnly(2026, 12, 2), dMax }),
            ["nd"] = ClickHouseColumnSources.NullableDateOnly("nd", new DateOnly?[] { null, dMin, dMax }),
            ["d32"] = ClickHouseColumnSources.DateOnly("d32", new[] { d32Min, dMin, d32Max }),
            ["nd32"] = ClickHouseColumnSources.NullableDateOnly("nd32", new DateOnly?[] { d32Min, null, d32Max }),
            ["d_dt"] = ClickHouseColumnSources.DateTime("d_dt", new[] { DateTime.UnixEpoch, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc) }),
            ["d32_dto"] = ClickHouseColumnSources.NullableDateTimeOffset("d32_dto", new DateTimeOffset?[] { new(1920, 5, 6, 0, 0, 0, TimeSpan.Zero), null, new(2250, 7, 8, 0, 0, 0, TimeSpan.Zero) }),
        };

        using ClickHouseBlock block = await RoundtripBlockAsync(schemas, sources, 3);

        block.Columns[0].GetDateOnly(0).Should().Be(dMin);
        block.Columns[0].GetDateOnly(1).Should().Be(new DateOnly(2026, 12, 2));
        block.Columns[0].GetDateOnly(2).Should().Be(dMax);
        block.Columns[1].IsNull(0).Should().BeTrue();
        block.Columns[1].GetDateOnly(2).Should().Be(dMax);

        block.Columns[2].GetDateOnly(0).Should().Be(d32Min);
        block.Columns[2].GetDateOnly(1).Should().Be(dMin);
        block.Columns[2].GetDateOnly(2).Should().Be(d32Max);
        block.Columns[3].IsNull(1).Should().BeTrue();
        block.Columns[3].GetDateOnly(0).Should().Be(d32Min);
        block.Columns[3].GetDateOnly(2).Should().Be(d32Max);
        block.Columns[4].GetDateOnly(1).Should().Be(new DateOnly(2026, 1, 2));
        block.Columns[5].GetDateOnly(0).Should().Be(new DateOnly(1920, 5, 6));
        block.Columns[5].IsNull(1).Should().BeTrue();
        block.Columns[5].GetDateOnly(2).Should().Be(new DateOnly(2250, 7, 8));

        Assert.Throws<ClickHouseException>(() =>
        {
            using ClickHouseWireWriter w = new(64);
            ClickHouseColumnSources.DateOnly("d", new[] { new DateOnly(1969, 12, 31) })
                .WriteData(w, ClickHouseTypeDescriptor.Parse("Date"), 1);
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<ClickHouseException>(() =>
        {
            using ClickHouseWireWriter w = new(64);
            ClickHouseColumnSources.DateOnly("d", new[] { new DateOnly(2149, 6, 7) })
                .WriteData(w, ClickHouseTypeDescriptor.Parse("Date"), 1);
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<ClickHouseException>(() =>
        {
            using ClickHouseWireWriter w = new(64);
            ClickHouseColumnSources.DateOnly("d32", new[] { new DateOnly(1899, 12, 31) })
                .WriteData(w, ClickHouseTypeDescriptor.Parse("Date32"), 1);
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<ClickHouseException>(() =>
        {
            using ClickHouseWireWriter w = new(64);
            ClickHouseColumnSources.DateOnly("d32", new[] { new DateOnly(2300, 1, 1) })
                .WriteData(w, ClickHouseTypeDescriptor.Parse("Date32"), 1);
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);
    }

    [Fact]
    public async Task BoolInt8UInt16Int16DecimalNullableGuidDateTimeAndEnums_RoundtripAndValidate()
    {
        Guid g1 = Guid.NewGuid();
        DateTime dt1 = new(2026, 12, 2, 10, 20, 30, 500, DateTimeKind.Utc);
        const string e8Type = "Enum8('neg' = -5, 'zero' = 0, 'pos' = 7)";
        const string e16Type = "Enum16('low' = -1000, 'mid' = 0, 'high' = 2000)";

        IReadOnlyList<ClickHouseColumnSchema> schemas =
        [
            Schema("b", "Bool"),
            Schema("nb", "Nullable(Bool)"),
            Schema("i8", "Int8"),
            Schema("ni8", "Nullable(Int8)"),
            Schema("u16", "UInt16"),
            Schema("i16", "Int16"),
            Schema("dec", "Decimal(18, 4)"),
            Schema("nguid", "Nullable(UUID)"),
            Schema("ndt", "Nullable(DateTime64(3, 'UTC'))"),
            Schema("e8_str", e8Type),
            Schema("e8_num", e8Type),
            Schema("e16_str", e16Type),
            Schema("e16_num", e16Type),
            Schema("ne8", $"Nullable({e8Type})"),
        ];

        Dictionary<string, object?> raw = new()
        {
            ["b"] = new[] { true, false },
            ["nb"] = new bool?[] { null, true },
            ["i8"] = new sbyte[] { sbyte.MinValue, sbyte.MaxValue },
            ["ni8"] = new sbyte?[] { -5, null },
            ["u16"] = new ushort[] { 0, ushort.MaxValue },
            ["i16"] = new short[] { short.MinValue, short.MaxValue },
            ["dec"] = new decimal[] { -123.4500m, 999999.1234m },
            ["nguid"] = new Guid?[] { null, g1 },
            ["ndt"] = new DateTime?[] { dt1, null },
            ["e8_str"] = ClickHouseColumnSources.String("e8_str", new[] { "neg", "pos" }),
            ["e8_num"] = new sbyte[] { 0, -5 },
            ["e16_str"] = ClickHouseColumnSources.String("e16_str", new[] { "low", "high" }),
            ["e16_num"] = new short[] { 2000, -1000 },
            ["ne8"] = new string?[] { null, "pos" },
        };

        Dictionary<string, IClickHouseColumnSource> sources = new();
        foreach (KeyValuePair<string, object?> kv in raw)
        {
            sources[kv.Key] = ClickHouseBlockEncoder.WrapRawValue(kv.Key, kv.Value, 2);
        }

        using ClickHouseBlock block = await RoundtripBlockAsync(schemas, sources, 2);

        block.Columns[0].GetBoolean(0).Should().BeTrue();
        block.Columns[0].GetBoolean(1).Should().BeFalse();
        block.Columns[1].IsNull(0).Should().BeTrue();
        block.Columns[1].GetBoolean(1).Should().BeTrue();
        block.Columns[2].GetInt64(0).Should().Be(sbyte.MinValue);
        block.Columns[2].GetInt64(1).Should().Be(sbyte.MaxValue);
        block.Columns[3].GetInt64(0).Should().Be(-5);
        block.Columns[3].IsNull(1).Should().BeTrue();
        block.Columns[4].GetUInt64(1).Should().Be(ushort.MaxValue);
        block.Columns[5].GetInt64(0).Should().Be(short.MinValue);
        block.Columns[6].GetDecimal(0).Should().Be(-123.45m);
        block.Columns[6].GetDecimal(1).Should().Be(999999.1234m);
        block.Columns[7].IsNull(0).Should().BeTrue();
        block.Columns[7].GetGuid(1).Should().Be(g1);
        block.Columns[8].GetDateTime(0).Should().Be(dt1);
        block.Columns[8].IsNull(1).Should().BeTrue();
        block.Columns[9].GetString(0).Should().Be("neg");
        block.Columns[9].GetString(1).Should().Be("pos");
        block.Columns[10].GetString(0).Should().Be("zero");
        block.Columns[10].GetInt64(1).Should().Be(-5);
        block.Columns[11].GetString(0).Should().Be("low");
        block.Columns[11].GetString(1).Should().Be("high");
        block.Columns[12].GetString(0).Should().Be("high");
        block.Columns[12].GetInt64(1).Should().Be(-1000);
        block.Columns[13].IsNull(0).Should().BeTrue();
        block.Columns[13].GetString(1).Should().Be("pos");

        Assert.Throws<ClickHouseException>(() =>
        {
            using ClickHouseWireWriter w = new(64);
            ClickHouseColumnSources.String("e8", new[] { "unknown-label" })
                .WriteData(w, ClickHouseTypeDescriptor.Parse(e8Type), 1);
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<ClickHouseException>(() =>
        {
            using ClickHouseWireWriter w = new(64);
            ClickHouseColumnSources.Int8("e8", new sbyte[] { 99 })
                .WriteData(w, ClickHouseTypeDescriptor.Parse(e8Type), 1);
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<ClickHouseException>(() =>
        {
            using ClickHouseWireWriter w = new(64);
            ClickHouseColumnSources.Int16("e16", new short[] { 404 })
                .WriteData(w, ClickHouseTypeDescriptor.Parse(e16Type), 1);
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);
    }

    [Fact]
    public async Task Composites_ArraysNestedArraysMapsWithLowCardinalityAndTuples_RoundtripZeroReflection()
    {
        IReadOnlyList<ClickHouseColumnSchema> schemas =
        [
            Schema("arr_i64", "Array(Int64)"),
            Schema("arr_lc_empty", "Array(LowCardinality(String))"),
            Schema("arr_nested", "Array(Array(Int32))"),
            Schema("map_str_i64", "Map(String, Int64)"),
            Schema("map_lc_lc_empty", "Map(LowCardinality(String), LowCardinality(String))"),
            Schema("map_lc_lc_pop", "Map(LowCardinality(String), LowCardinality(String))"),
            Schema("tup", "Tuple(IPv4, UInt128, Array(String), Map(LowCardinality(String), Int64))"),
        ];

        Dictionary<string, IClickHouseColumnSource> sources = new()
        {
            ["arr_i64"] = ClickHouseBlockEncoder.WrapRawValue(
                "arr_i64",
                new[] { new[] { 10L, -20L }, Array.Empty<long>() },
                2),
            ["arr_lc_empty"] = ClickHouseColumnSources.Array(
                "arr_lc_empty",
                new string[]?[] { Array.Empty<string>(), null },
                ClickHouseColumnSources.String),
            ["arr_nested"] = ClickHouseColumnSources.ArrayFromOffsets(
                "arr_nested",
                new ulong[] { 2, 3 },
                ClickHouseColumnSources.Array(
                    "arr_nested",
                    new int[]?[] { new[] { 1, 2 }, Array.Empty<int>(), new[] { 9 } },
                    ClickHouseColumnSources.Int32)),
            ["map_str_i64"] = ClickHouseBlockEncoder.WrapRawValue(
                "map_str_i64",
                new Dictionary<string, long>[]
                {
                    new() { ["alpha"] = 100L, ["beta"] = -50L },
                    new(),
                },
                2),
            ["map_lc_lc_empty"] = ClickHouseColumnSources.Map(
                "map_lc_lc_empty",
                new IReadOnlyDictionary<string, string>?[] { null, new Dictionary<string, string>() },
                ClickHouseColumnSources.String,
                ClickHouseColumnSources.String),
            ["map_lc_lc_pop"] = ClickHouseColumnSources.Map(
                "map_lc_lc_pop",
                new IReadOnlyDictionary<string, string>?[]
                {
                    new Dictionary<string, string> { ["k1"] = "v1" },
                    new Dictionary<string, string> { ["k2"] = "v2", ["k1"] = "v1" },
                },
                ClickHouseColumnSources.String,
                ClickHouseColumnSources.String),
            ["tup"] = ClickHouseColumnSources.Tuple(
                "tup",
                ClickHouseColumnSources.IpAddress("f0", new IPAddress?[] { IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2") }),
                ClickHouseColumnSources.UInt128("f1", new[] { (UInt128)1, UInt128.MaxValue }),
                ClickHouseColumnSources.Array("f2", new string[]?[] { new[] { "x" }, Array.Empty<string>() }, ClickHouseColumnSources.String),
                ClickHouseColumnSources.Map("f3", new Dictionary<string, long>[] { new() { ["m"] = 7L }, new() }, ClickHouseColumnSources.String, ClickHouseColumnSources.Int64)),
        };

        using ClickHouseBlock block = await RoundtripBlockAsync(schemas, sources, 2);

        block.Columns[0].GetValue(0).Should().BeEquivalentTo(new[] { 10L, -20L });
        block.Columns[0].GetValue(1).Should().BeEquivalentTo(Array.Empty<long>());

        block.Columns[1].GetValue(0).Should().BeOfType<object[]>().Which.Should().BeEmpty();
        block.Columns[1].GetValue(1).Should().BeOfType<object[]>().Which.Should().BeEmpty();

        object[] nestedRow0 = (object[])block.Columns[2].GetValue(0);
        nestedRow0.Should().HaveCount(2);
        nestedRow0[0].Should().BeEquivalentTo(new[] { 1, 2 });
        nestedRow0[1].Should().BeEquivalentTo(Array.Empty<int>());

        object[] mapRow0 = (object[])block.Columns[3].GetValue(0);
        mapRow0.Should().HaveCount(2);
        ((object[])mapRow0[0]).Should().Equal("alpha", 100L);
        ((object[])mapRow0[1]).Should().Equal("beta", -50L);

        ((object[])block.Columns[4].GetValue(0)).Should().BeEmpty();
        ((object[])block.Columns[4].GetValue(1)).Should().BeEmpty();

        object[] popRow1 = (object[])block.Columns[5].GetValue(1);
        popRow1.Should().HaveCount(2);
        ((object[])popRow1[0]).Should().Equal("k2", "v2");
        ((object[])popRow1[1]).Should().Equal("k1", "v1");

        object[] tupRow1 = (object[])block.Columns[6].GetValue(1);
        tupRow1[0].Should().Be(IPAddress.Parse("10.0.0.2"));
        tupRow1[1].Should().Be(UInt128.MaxValue);
        ((string[])tupRow1[2]).Should().BeEmpty();
        ((object[])tupRow1[3]).Should().BeEmpty();
    }

    [Fact]
    public void WrapRawValue_DistinguishesAllCovariantPrimitiveArrays()
    {
        ClickHouseBlockEncoder.WrapRawValue("b", new byte[] { 1 }, 1).GetType().Name.Should().Contain("UInt8");
        ClickHouseBlockEncoder.WrapRawValue("sb", new sbyte[] { -1 }, 1).GetType().Name.Should().Contain("Int8");
        ClickHouseBlockEncoder.WrapRawValue("u16", new ushort[] { 1 }, 1).GetType().Name.Should().Contain("UInt16");
        ClickHouseBlockEncoder.WrapRawValue("i16", new short[] { -1 }, 1).GetType().Name.Should().Contain("Int16");
        ClickHouseBlockEncoder.WrapRawValue("u32", new uint[] { 1u }, 1).GetType().Name.Should().Contain("UInt32");
        ClickHouseBlockEncoder.WrapRawValue("i32", new int[] { -1 }, 1).GetType().Name.Should().Contain("Int32");
        ClickHouseBlockEncoder.WrapRawValue("u64", new ulong[] { 1UL }, 1).GetType().Name.Should().Contain("UInt64");
        ClickHouseBlockEncoder.WrapRawValue("i64", new long[] { -1L }, 1).GetType().Name.Should().Contain("Int64");
        ClickHouseBlockEncoder.WrapRawValue("u128", new UInt128[] { 1 }, 1).GetType().Name.Should().Contain("UInt128");
        ClickHouseBlockEncoder.WrapRawValue("i128", new Int128[] { -1 }, 1).GetType().Name.Should().Contain("Int128");
        ClickHouseBlockEncoder.WrapRawValue("bool", new bool[] { true }, 1).GetType().Name.Should().Contain("Boolean");
        ClickHouseBlockEncoder.WrapRawValue("dec", new decimal[] { 1.23m }, 1).GetType().Name.Should().Contain("Decimal");
        ClickHouseBlockEncoder.WrapRawValue("donly", new DateOnly[] { new(2026, 12, 2) }, 1).GetType().Name.Should().Contain("DateOnly");
        ClickHouseBlockEncoder.WrapRawValue("ip", new IPAddress[] { IPAddress.Loopback }, 1).GetType().Name.Should().Contain("IpAddress");
    }

    [Fact]
    public void ParameterFormatterAndSqlParameters_SupportExtendedOssTypesAcrossRevisions()
    {
        IPAddress v4 = IPAddress.Parse("10.20.30.40");
        IPAddress v6 = IPAddress.Parse("2001:db8::abcd");
        Int128 i128 = Int128.MinValue;
        UInt128 u128 = UInt128.MaxValue;
        DateOnly d = new(2026, 12, 2);

        ClickHouseParameterFormatter.FormatCustomWireValue(v4).Should().Be("'10.20.30.40'");
        ClickHouseParameterFormatter.FormatCustomWireValue(v6).Should().Be("'2001:db8::abcd'");
        ClickHouseParameterFormatter.FormatCustomWireValue(i128).Should().Be($"'{i128}'");
        ClickHouseParameterFormatter.FormatCustomWireValue(u128).Should().Be($"'{u128}'");
        ClickHouseParameterFormatter.FormatCustomWireValue(d).Should().Be("'2026-12-02'");

        ClickHouseParameterCollection p = new();
        p.AddWithValue("ip4", v4);
        p.AddWithValue("ip6", v6);
        p.AddWithValue("i128", i128);
        p.AddWithValue("u128", u128);
        p.AddWithValue("d", d);

        string sql = "SELECT {ip4:IPv4}, {ip6:IPv6}, {i128:Int128}, {u128:UInt128}, {d:Date32}";
        string rewritten = ClickHouseSqlParameters.PrepareSql(sql, p.Items, ClickHouseProtocolRevision.WithParameters - 1, out bool useWire);
        useWire.Should().BeFalse();
        rewritten.Should().Be($"SELECT CAST('10.20.30.40' AS IPv4), CAST('2001:db8::abcd' AS IPv6), CAST('{i128}' AS Int128), CAST('{u128}' AS UInt128), CAST('2026-12-02' AS Date32)");
    }

    [Fact]
    public async Task DataReader_TypedAccessorsAndGetFieldTypeAndGetFieldValue_WorkOverLoopback()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            await using NetworkStream stream = client.GetStream();
            using ClickHouseWireReader r = new(stream, 8192);
            using ClickHouseWireWriter w = new(8192);

            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);

            ulong serverRev = ClickHouseProtocolRevision.WithSparseSerialization;
            w.WriteVarUInt(ClickHouseServerPacket.Hello);
            w.WriteString("ClickHouse");
            w.WriteVarUInt(25);
            w.WriteVarUInt(3);
            w.WriteVarUInt(serverRev);
            w.WriteString("UTC");
            w.WriteString("mock");
            w.WriteVarUInt(1);
            w.WriteVarUInt(0);
            w.WriteInt64LE(0L);
            await w.FlushRawAsync(stream, CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);

            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadByteAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadInt64LEAsync(CancellationToken.None);
            _ = await r.ReadByteAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadByteAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            while ((await r.ReadStringAsync(CancellationToken.None)).Length > 0)
            {
                _ = await r.ReadVarUIntAsync(CancellationToken.None);
                _ = await r.ReadStringAsync(CancellationToken.None);
            }
            _ = await r.ReadStringAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            while ((await r.ReadStringAsync(CancellationToken.None)).Length > 0)
            {
                _ = await r.ReadVarUIntAsync(CancellationToken.None);
                _ = await r.ReadStringAsync(CancellationToken.None);
            }
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            using ClickHouseBlock emptyIn = await ClickHouseColumnReader.ReadBlockAsync(r, serverRev, false, CancellationToken.None);

            w.WriteVarUInt(1);
            w.WriteString(string.Empty);
            ClickHouseBlockEncoder.WriteDataBlock(
                w,
                [
                    Schema("ip4", "IPv4"),
                    Schema("ip6", "IPv6"),
                    Schema("i128", "Int128"),
                    Schema("u128", "UInt128"),
                    Schema("d", "Date"),
                    Schema("d32", "Date32"),
                    Schema("arr", "Array(IPv4)"),
                ],
                new Dictionary<string, IClickHouseColumnSource>
                {
                    ["ip4"] = ClickHouseColumnSources.IpAddress("ip4", new IPAddress?[] { IPAddress.Parse("8.8.8.8") }),
                    ["ip6"] = ClickHouseColumnSources.IpAddress("ip6", new IPAddress?[] { IPAddress.Parse("2001:4860:4860::8888") }),
                    ["i128"] = ClickHouseColumnSources.Int128("i128", new[] { (Int128)(-1234567890123456789) }),
                    ["u128"] = ClickHouseColumnSources.UInt128("u128", new[] { (UInt128)9876543210987654321UL }),
                    ["d"] = ClickHouseColumnSources.DateOnly("d", new[] { new DateOnly(2026, 12, 2) }),
                    ["d32"] = ClickHouseColumnSources.DateOnly("d32", new[] { new DateOnly(1910, 4, 5) }),
                    ["arr"] = ClickHouseColumnSources.Array("arr", new IPAddress[]?[] { new[] { IPAddress.Loopback } }, (n, m) => ClickHouseColumnSources.IpAddress(n, m.ToArray())),
                },
                1,
                ClickHouseProtocolRevision.ClientRevision);

            w.WriteVarUInt(5);
            await w.FlushRawAsync(stream, CancellationToken.None);
        });

        try
        {
            await using ClickHouseConnection conn = new($"Host=127.0.0.1;Port={port};Compress=false;");
            await conn.OpenAsync();
            await using ClickHouseCommand cmd = conn.CreateCommand("SELECT 1");
            await using ClickHouseDataReader reader = await cmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();

            reader.GetFieldType(0).Should().Be(typeof(IPAddress));
            reader.GetFieldType(1).Should().Be(typeof(IPAddress));
            reader.GetFieldType(2).Should().Be(typeof(Int128));
            reader.GetFieldType(3).Should().Be(typeof(UInt128));
            reader.GetFieldType(4).Should().Be(typeof(DateTime));
            reader.GetFieldType(5).Should().Be(typeof(DateTime));
            reader.GetFieldType(6).Should().Be(typeof(object[]));

            reader.GetIpAddress(0).Should().Be(IPAddress.Parse("8.8.8.8"));
            reader.GetFieldValue<IPAddress>(1).Should().Be(IPAddress.Parse("2001:4860:4860::8888"));
            reader.GetInt128(2).Should().Be(-1234567890123456789);
            reader.GetFieldValue<UInt128>(3).Should().Be(9876543210987654321UL);
            reader.GetDateOnly(4).Should().Be(new DateOnly(2026, 12, 2));
            reader.GetFieldValue<DateOnly>(5).Should().Be(new DateOnly(1910, 4, 5));
            reader.GetFieldValue<IPAddress[]>(6).Should().Equal(IPAddress.Loopback);
            reader.GetFieldValue<DateTimeOffset>(4).UtcDateTime.Should().Be(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));
        }
        finally
        {
            listener.Stop();
            try
            {
                await serverTask;
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    [Fact]
    public void ExtendedSourcesAndComposites_ErrorAndBoundaryPaths_ThrowExpectedClickHouseExceptions()
    {
        ClickHouseTypeDescriptor strType = ClickHouseTypeDescriptor.Parse("String");
        using ClickHouseWireWriter w = new(256);

        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Boolean("b", new[] { true }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.NullableBoolean("nb", new bool?[] { false }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Int8("i8", new sbyte[] { 1 }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.NullableInt8("ni8", new sbyte?[] { 1 }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.UInt16("u16", new ushort[] { 1 }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Int16("i16", new short[] { 1 }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.NullableGuid("ng", new Guid?[] { Guid.Empty }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.DateOnly("d", new[] { new DateOnly(2026, 1, 1) }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.NullableDateOnly("nd", new DateOnly?[] { null }).WriteData(w, ClickHouseTypeDescriptor.Parse("Date"), 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.NullableDateTime("ndt", new DateTime?[] { DateTime.UnixEpoch }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.IpAddress("ip", new IPAddress?[] { IPAddress.Loopback }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Int128("i128", new Int128[] { 1 }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.NullableInt128("ni128", new Int128?[] { 1 }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.UInt128("u128", new UInt128[] { 1 }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.NullableUInt128("nu128", new UInt128?[] { 1 }).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);

        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Array("a", new int[]?[] { new[] { 1 } }, ClickHouseColumnSources.Int32).WritePrefix(w, strType)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Array("a", new int[]?[] { new[] { 1 } }, ClickHouseColumnSources.Int32).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.ArrayFromOffsets("a", new ulong[] { 2, 1 }, ClickHouseColumnSources.Int32("a", new[] { 1, 2 })).WriteData(w, ClickHouseTypeDescriptor.Parse("Array(Int32)"), 2)).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.ArrayFromOffsets("a", new ulong[] { 5 }, ClickHouseColumnSources.Int32("a", new[] { 1 })).WriteData(w, ClickHouseTypeDescriptor.Parse("Array(Int32)"), 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Map("m", new Dictionary<string, long>[] { new() { ["a"] = 1 } }, ClickHouseColumnSources.String, ClickHouseColumnSources.Int64).WritePrefix(w, strType)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Map("m", new Dictionary<string, long>[] { new() { ["a"] = 1 } }, ClickHouseColumnSources.String, ClickHouseColumnSources.Int64).WriteData(w, strType, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.MapFromOffsets("m", new ulong[] { 2, 1 }, ClickHouseColumnSources.String("k", new[] { "a", "b" }), ClickHouseColumnSources.Int64("v", new[] { 1L, 2L })).WriteData(w, ClickHouseTypeDescriptor.Parse("Map(String, Int64)"), 2)).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Tuple("t")).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Tuple("t", ClickHouseColumnSources.Int32("a", new[] { 1 }), ClickHouseColumnSources.Int32("b", new[] { 1, 2 }))).ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Tuple("t", ClickHouseColumnSources.Int32("a", new[] { 1 })).WritePrefix(w, strType)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Tuple("t", ClickHouseColumnSources.Int32("a", new[] { 1 })).WriteData(w, ClickHouseTypeDescriptor.Parse("Tuple(Int32, Int32)"), 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);

        ClickHouseDbType[] allTypes = Enum.GetValues<ClickHouseDbType>();
        allTypes.Should().Contain([ClickHouseDbType.IPv4, ClickHouseDbType.IPv6, ClickHouseDbType.Int128, ClickHouseDbType.UInt128, ClickHouseDbType.Date32, ClickHouseDbType.Enum8, ClickHouseDbType.Enum16, ClickHouseDbType.Array, ClickHouseDbType.Map, ClickHouseDbType.Tuple]);
    }

    [Fact]
    public async Task SparseExtendedTypes_DefaultsAndNonDefaults_DecodeCorrectly()
    {
        await using MemoryStream ms = new();
        using (ClickHouseWireWriter w = new(4096))
        {
            ClickHouseBlockEncoder.WriteBlockInfo(w);
            w.WriteVarUInt(5);
            w.WriteVarUInt(4);

            WriteSparseCol(w, "ip4", "IPv4", [0x01], [2, (1UL << 62) | 1], [4, 3, 2, 1]);
            byte[] v6 = IPAddress.Parse("2001:db8::1").GetAddressBytes();
            WriteSparseCol(w, "ip6", "IPv6", [0x01], [(1UL << 62) | 4], ReadOnlySpan<byte>.Empty);
            byte[] i128 = new byte[16];
            BinaryPrimitives.WriteInt128LittleEndian(i128, -999999999999999999);
            WriteSparseCol(w, "i128", "Int128", [0x01], [1, (1UL << 62) | 2], i128);
            WriteSparseCol(w, "u128", "UInt128", [0x01], [(1UL << 62) | 4], ReadOnlySpan<byte>.Empty);
            byte[] d32 = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(d32, -365);
            WriteSparseCol(w, "d32", "Date32", [0x01], [0, (1UL << 62) | 3], d32);

            await w.FlushRawAsync(ms, CancellationToken.None);
        }

        ms.Position = 0;
        using ClickHouseWireReader r = new(ms, 4096);
        using ClickHouseBlock b = await ClickHouseColumnReader.ReadBlockAsync(r, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        b.Columns[0].GetIpAddress(0).Should().Be(IPAddress.Any);
        b.Columns[0].GetIpAddress(2).Should().Be(IPAddress.Parse("1.2.3.4"));
        b.Columns[0].GetValue(1).Should().Be(IPAddress.Any);

        b.Columns[1].GetIpAddress(3).Should().Be(IPAddress.IPv6Any);
        b.Columns[1].GetValue(0).Should().Be(IPAddress.IPv6Any);

        b.Columns[2].GetInt128(0).Should().Be(0);
        b.Columns[2].GetInt128(1).Should().Be(-999999999999999999);
        b.Columns[2].GetValue(2).Should().Be((Int128)0);

        b.Columns[3].GetUInt128(0).Should().Be(UInt128.Zero);
        b.Columns[3].GetValue(0).Should().Be(UInt128.Zero);

        b.Columns[4].GetDateOnly(0).Should().Be(new DateOnly(1969, 1, 1));
        b.Columns[4].GetDateOnly(1).Should().Be(new DateOnly(1970, 1, 1));
        Assert.Throws<InvalidCastException>(() => b.Columns[0].GetDateOnly(0));
        Assert.Throws<InvalidCastException>(() => b.Columns[4].GetIpAddress(0));
        Assert.Throws<InvalidCastException>(() => b.Columns[0].GetInt128(0));
        Assert.Throws<InvalidCastException>(() => b.Columns[0].GetUInt128(0));
    }

    [Fact]
    public async Task CoverageSweep_ArraySegmentsWideningDateVariantsArrayElementTypesAndStringParsers()
    {
        DateOnly dOnly = new(2026, 6, 15);
        DateTime dUtc = new(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        DateTimeOffset dto = new(dUtc, TimeSpan.Zero);

        object?[] segmentInputs =
        [
            new ArraySegment<Guid?>([Guid.Empty]),
            new ArraySegment<bool>([true]),
            new ArraySegment<bool?>([false]),
            new ArraySegment<sbyte>([-1]),
            new ArraySegment<sbyte?>([-2]),
            new ArraySegment<ushort>([3]),
            new ArraySegment<short>([-4]),
            new ArraySegment<Int128>([-5]),
            new ArraySegment<Int128?>([-6]),
            new ArraySegment<UInt128>([7]),
            new ArraySegment<UInt128?>([8]),
            new ArraySegment<decimal>([9.5m]),
            new ArraySegment<DateOnly>([dOnly]),
            new ArraySegment<DateOnly?>([dOnly]),
            new ArraySegment<DateTime?>([dUtc]),
            new ArraySegment<IPAddress?>([IPAddress.Loopback]),
            new[] { new[] { 1 } },
            new[] { new[] { 1UL } },
            new[] { new[] { 1.5d } },
            new[] { new[] { 2.5f } },
            new[] { new[] { "x" } },
            new[] { new[] { Guid.Empty } },
            new[] { new Dictionary<string, string> { ["k"] = "v" } },
            new[] { new Dictionary<string, double> { ["k"] = 1.5d } },
        ];
        for (int i = 0; i < segmentInputs.Length; i++)
        {
            ClickHouseBlockEncoder.WrapRawValue($"c{i}", segmentInputs[i], 1).Should().NotBeNull();
        }

        IReadOnlyList<ClickHouseColumnSchema> schemas =
        [
            Schema("i8_i16", "Int16"),
            Schema("i8_i32", "Int32"),
            Schema("i8_i64", "Int64"),
            Schema("u16_d", "Date"),
            Schema("u16_u32", "UInt32"),
            Schema("u16_u64", "UInt64"),
            Schema("u16_i32", "Int32"),
            Schema("u16_i64", "Int64"),
            Schema("i16_i32", "Int32"),
            Schema("i16_i64", "Int64"),
            Schema("i32_d32", "Date32"),
            Schema("i32_e8", "Enum8('ok' = 1)"),
            Schema("i32_e16", "Enum16('ok' = 200)"),
            Schema("do_dt", "DateTime"),
            Schema("do_dt64", "DateTime64(3)"),
            Schema("ndo_d", "Nullable(Date)"),
            Schema("ndo_d32", "Nullable(Date32)"),
            Schema("ndo_dt", "Nullable(DateTime)"),
            Schema("ndo_dt64", "Nullable(DateTime64(3))"),
            Schema("ndt_d", "Nullable(Date)"),
            Schema("ndt_d32", "Nullable(Date32)"),
            Schema("ndt_dt", "Nullable(DateTime)"),
            Schema("ndt_dt64", "Nullable(DateTime64(3))"),
            Schema("ndto_d", "Nullable(Date)"),
            Schema("dto_d", "Date"),
            Schema("dt_d32", "Date32"),
            Schema("s_parse", "String"),
            Schema("ab", "Array(Bool)"),
            Schema("au8", "Array(UInt8)"),
            Schema("ai8", "Array(Int8)"),
            Schema("au16", "Array(UInt16)"),
            Schema("ai16", "Array(Int16)"),
            Schema("ag", "Array(UUID)"),
            Schema("ai128", "Array(Int128)"),
            Schema("au128", "Array(UInt128)"),
        ];

        Dictionary<string, IClickHouseColumnSource> sources = new()
        {
            ["i8_i16"] = ClickHouseColumnSources.Int8("i8_i16", new sbyte[] { -5 }),
            ["i8_i32"] = ClickHouseColumnSources.Int8("i8_i32", new sbyte[] { -5 }),
            ["i8_i64"] = ClickHouseColumnSources.Int8("i8_i64", new sbyte[] { -5 }),
            ["u16_d"] = ClickHouseColumnSources.UInt16("u16_d", new ushort[] { 10 }),
            ["u16_u32"] = ClickHouseColumnSources.UInt16("u16_u32", new ushort[] { 10 }),
            ["u16_u64"] = ClickHouseColumnSources.UInt16("u16_u64", new ushort[] { 10 }),
            ["u16_i32"] = ClickHouseColumnSources.UInt16("u16_i32", new ushort[] { 10 }),
            ["u16_i64"] = ClickHouseColumnSources.UInt16("u16_i64", new ushort[] { 10 }),
            ["i16_i32"] = ClickHouseColumnSources.Int16("i16_i32", new short[] { -10 }),
            ["i16_i64"] = ClickHouseColumnSources.Int16("i16_i64", new short[] { -10 }),
            ["i32_d32"] = ClickHouseColumnSources.Int32("i32_d32", new[] { 0 }),
            ["i32_e8"] = ClickHouseColumnSources.Int32("i32_e8", new[] { 1 }),
            ["i32_e16"] = ClickHouseColumnSources.Int32("i32_e16", new[] { 200 }),
            ["do_dt"] = ClickHouseColumnSources.DateOnly("do_dt", new[] { dOnly }),
            ["do_dt64"] = ClickHouseColumnSources.DateOnly("do_dt64", new[] { dOnly }),
            ["ndo_d"] = ClickHouseColumnSources.NullableDateOnly("ndo_d", new DateOnly?[] { dOnly }),
            ["ndo_d32"] = ClickHouseColumnSources.NullableDateOnly("ndo_d32", new DateOnly?[] { null }),
            ["ndo_dt"] = ClickHouseColumnSources.NullableDateOnly("ndo_dt", new DateOnly?[] { dOnly }),
            ["ndo_dt64"] = ClickHouseColumnSources.NullableDateOnly("ndo_dt64", new DateOnly?[] { dOnly }),
            ["ndt_d"] = ClickHouseColumnSources.NullableDateTime("ndt_d", new DateTime?[] { dUtc }),
            ["ndt_d32"] = ClickHouseColumnSources.NullableDateTime("ndt_d32", new DateTime?[] { null }),
            ["ndt_dt"] = ClickHouseColumnSources.NullableDateTime("ndt_dt", new DateTime?[] { dUtc }),
            ["ndt_dt64"] = ClickHouseColumnSources.NullableDateTime("ndt_dt64", new DateTime?[] { dUtc }),
            ["ndto_d"] = ClickHouseColumnSources.NullableDateTimeOffset("ndto_d", new DateTimeOffset?[] { dto }),
            ["dto_d"] = ClickHouseColumnSources.DateTimeOffset("dto_d", new[] { dto }),
            ["dt_d32"] = ClickHouseColumnSources.DateTime("dt_d32", new[] { dUtc }),
            ["s_parse"] = ClickHouseColumnSources.String("s_parse", new[] { "127.0.0.1" }),
            ["ab"] = ClickHouseColumnSources.Array("ab", new[] { new[] { true } }, ClickHouseColumnSources.Boolean),
            ["au8"] = ClickHouseColumnSources.Array("au8", new[] { new byte[] { 1 } }, ClickHouseColumnSources.UInt8),
            ["ai8"] = ClickHouseColumnSources.Array("ai8", new[] { new sbyte[] { -1 } }, ClickHouseColumnSources.Int8),
            ["au16"] = ClickHouseColumnSources.Array("au16", new[] { new ushort[] { 2 } }, ClickHouseColumnSources.UInt16),
            ["ai16"] = ClickHouseColumnSources.Array("ai16", new[] { new short[] { -2 } }, ClickHouseColumnSources.Int16),
            ["ag"] = ClickHouseColumnSources.Array("ag", new[] { new[] { Guid.Empty } }, ClickHouseColumnSources.Uuid),
            ["ai128"] = ClickHouseColumnSources.Array("ai128", new[] { new Int128[] { -3 } }, ClickHouseColumnSources.Int128),
            ["au128"] = ClickHouseColumnSources.Array("au128", new[] { new UInt128[] { 3 } }, ClickHouseColumnSources.UInt128),
        };

        using ClickHouseBlock b = await RoundtripBlockAsync(schemas, sources, 1);
        b.Columns[0].GetInt128(0).Should().Be(-5);
        b.Columns[3].GetDateOnly(0).Should().Be(new DateOnly(1970, 1, 11));
        b.Columns[4].GetUInt128(0).Should().Be(10);
        b.Columns[11].GetString(0).Should().Be("ok");
        b.Columns[12].GetString(0).Should().Be("ok");
        b.Columns[13].GetDateOnly(0).Should().Be(dOnly);
        b.Columns[14].GetDateOnly(0).Should().Be(dOnly);
        b.Columns[26].GetIpAddress(0).Should().Be(IPAddress.Loopback);
        b.Columns[27].GetValue(0).Should().BeEquivalentTo(new[] { true });
        b.Columns[28].GetValue(0).Should().BeEquivalentTo(new byte[] { 1 });
        b.Columns[29].GetValue(0).Should().BeEquivalentTo(new sbyte[] { -1 });
        b.Columns[30].GetValue(0).Should().BeEquivalentTo(new ushort[] { 2 });
        b.Columns[31].GetValue(0).Should().BeEquivalentTo(new short[] { -2 });
        b.Columns[32].GetValue(0).Should().BeEquivalentTo(new[] { Guid.Empty });
        b.Columns[33].GetValue(0).Should().BeEquivalentTo(new Int128[] { -3 });
        b.Columns[34].GetValue(0).Should().BeEquivalentTo(new UInt128[] { 3 });

        using ClickHouseWireWriter w2 = new(256);
        ClickHouseColumnSources.NullableString("s", new string?[] { null }).WriteData(w2, ClickHouseTypeDescriptor.Parse("Nullable(Enum8('a' = 0))"), 1);
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.NullableString("s", new string?[] { null }).WriteData(w2, ClickHouseTypeDescriptor.Parse("Enum8('a' = 0)"), 1));
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.String("s", new[] { "missing" }).WriteData(w2, ClickHouseTypeDescriptor.Parse("Enum16('a' = 0)"), 1));
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.Int32("d32", new[] { int.MaxValue }).WriteData(w2, ClickHouseTypeDescriptor.Parse("Date32"), 1));
        Assert.Throws<ClickHouseException>(() => ClickHouseColumnSources.IpAddress("ip", new IPAddress?[] { new([1, 2, 3, 4]) }).WriteData(w2, ClickHouseTypeDescriptor.Parse("Int32"), 1));

        using ClickHouseBlock bStr = await RoundtripBlockAsync(
            [Schema("s_vals", "String")],
            new Dictionary<string, IClickHouseColumnSource>
            {
                ["s_vals"] = ClickHouseColumnSources.String("s_vals", new[] { "2026-12-02", "12345" }),
            },
            2);
        bStr.Columns[0].GetDateOnly(0).Should().Be(new DateOnly(2026, 12, 2));
        bStr.Columns[0].GetInt128(1).Should().Be(12345);
        bStr.Columns[0].GetUInt128(1).Should().Be(12345);
    }

    private static void WriteSparseCol(
        ClickHouseWireWriter w,
        string name,
        string rawType,
        byte[] customTree,
        ulong[] offsets,
        ReadOnlySpan<byte> payload)
    {
        w.WriteString(name);
        w.WriteString(rawType);
        w.WriteByte(1);
        w.WriteBytes(customTree);
        foreach (ulong off in offsets)
        {
            w.WriteVarUInt(off);
        }
        if (!payload.IsEmpty)
        {
            w.WriteBytes(payload);
        }
    }
}
