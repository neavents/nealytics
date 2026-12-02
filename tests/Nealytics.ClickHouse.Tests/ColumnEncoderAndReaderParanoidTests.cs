using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

namespace Nealytics.ClickHouse.Tests;

public sealed class ColumnEncoderAndReaderParanoidTests
{
    private static async Task<ClickHouseBlock> RoundtripBlockAsync(
        IReadOnlyList<ClickHouseColumnSchema> schemas,
        IReadOnlyDictionary<string, IClickHouseColumnSource> sources,
        int rowCount,
        ulong revision = ClickHouseProtocolRevision.ClientRevision)
    {
        using ClickHouseWireWriter writer = new(8192);
        ClickHouseBlockEncoder.WriteDataBlock(writer, schemas, sources, rowCount, revision);

        await using MemoryStream ms = new(writer.WrittenSpan.ToArray());
        using ClickHouseWireReader reader = new(ms, 8192);
        return await ClickHouseColumnReader.ReadBlockAsync(reader, revision, false, CancellationToken.None);
    }

    private static ClickHouseColumnSchema Schema(string name, string rawType) =>
        new(name, rawType, ClickHouseTypeDescriptor.Parse(rawType));

    [Fact]
    public async Task WriteAndRead_AllNonNullableColumnSourcesAndNarrowingPaths_RoundtripAccurately()
    {
        Guid g0 = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        Guid g1 = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");
        DateTime utc0 = new(2026, 3, 1, 10, 20, 30, DateTimeKind.Utc);
        DateTime utc1 = new(2026, 4, 2, 11, 22, 33, DateTimeKind.Utc);
        DateTimeOffset dto0 = new(utc0.AddTicks(123_0000), TimeSpan.Zero);
        DateTimeOffset dto1 = new(utc1.AddTicks(456_0000), TimeSpan.Zero);

        ClickHouseColumnSchema[] schemas =
        [
            Schema("c_uuid", "UUID"),
            Schema("c_str", "String"),
            Schema("c_fixed", "FixedString(6)"),
            Schema("c_fixed_big", "FixedString(300)"),
            Schema("c_lc", "LowCardinality(String)"),
            Schema("c_lc_null", "LowCardinality(Nullable(String))"),
            Schema("c_u8", "UInt8"),
            Schema("c_u16_widen", "UInt16"),
            Schema("c_u32", "UInt32"),
            Schema("c_i32", "Int32"),
            Schema("c_i64", "Int64"),
            Schema("c_u64", "UInt64"),
            Schema("c_f32", "Float32"),
            Schema("c_f64", "Float64"),
            Schema("c_dt", "DateTime"),
            Schema("c_dt64", "DateTime64(3, 'UTC')"),
            Schema("c_dto_s", "DateTime"),
            Schema("c_nu_u8", "Nullable(UUID)"),
        ];

        Dictionary<string, IClickHouseColumnSource> sources = new()
        {
            ["c_uuid"] = ClickHouseColumnSources.Uuid("c_uuid", new[] { g0, g1 }),
            ["c_str"] = ClickHouseColumnSources.String("c_str", new[] { "alpha", "ğüş" }),
            ["c_fixed"] = ClickHouseColumnSources.String("c_fixed", new[] { "ok", "ğüş" }), // "ğüş" = 6 UTF-8 bytes exact fit!
            ["c_fixed_big"] = ClickHouseColumnSources.String("c_fixed_big", new[] { "long", new string('z', 300) }),
            ["c_lc"] = ClickHouseColumnSources.String("c_lc", new[] { "hit", "hit" }),
            ["c_lc_null"] = ClickHouseColumnSources.NullableString("c_lc_null", new string?[] { null, "val" }),
            ["c_u8"] = ClickHouseColumnSources.UInt8("c_u8", new byte[] { 1, 255 }),
            ["c_u16_widen"] = ClickHouseColumnSources.UInt8("c_u16_widen", new byte[] { 10, 200 }),
            ["c_u32"] = ClickHouseColumnSources.UInt32("c_u32", new uint[] { 100u, 3_000_000_000u }),
            ["c_i32"] = ClickHouseColumnSources.Int32("c_i32", new[] { -50, 999 }),
            ["c_i64"] = ClickHouseColumnSources.Int64("c_i64", new[] { -10L, 20L }),
            ["c_u64"] = ClickHouseColumnSources.UInt64("c_u64", new[] { 1UL, 2UL }),
            ["c_f32"] = ClickHouseColumnSources.Float32("c_f32", new[] { 1.5f, -2.5f }),
            ["c_f64"] = ClickHouseColumnSources.Float64("c_f64", new[] { 10.25d, -20.5d }),
            ["c_dt"] = ClickHouseColumnSources.DateTime("c_dt", new[] { utc0, utc1 }),
            ["c_dt64"] = ClickHouseColumnSources.DateTime("c_dt64", new[] { utc0, utc1 }),
            ["c_dto_s"] = ClickHouseColumnSources.DateTimeOffset("c_dto_s", new[] { dto0, dto1 }),
            ["c_nu_u8"] = ClickHouseColumnSources.Uuid("c_nu_u8", new[] { g1, g0 }),
        };

        using ClickHouseBlock block = await RoundtripBlockAsync(schemas, sources, 2);
        block.RowCount.Should().Be(2);
        block.Columns[0].GetGuid(0).Should().Be(g0);
        block.Columns[0].GetGuid(1).Should().Be(g1);
        block.Columns[1].GetString(1).Should().Be("ğüş");
        block.Columns[2].GetString(0).Should().Be("ok");
        block.Columns[2].GetString(1).Should().Be("ğüş");
        block.Columns[2].GetUtf8Span(1).ToArray().Should().Equal(Encoding.UTF8.GetBytes("ğüş"));
        block.Columns[3].GetString(1).Should().HaveLength(300);
        block.Columns[4].GetString(0).Should().Be("hit");
        block.Columns[4].GetString(1).Should().Be("hit");
        block.Columns[5].IsNull(0).Should().BeTrue();
        block.Columns[5].GetValue(0).Should().Be(DBNull.Value);
        block.Columns[5].GetString(1).Should().Be("val");
        block.Columns[6].GetUInt64(1).Should().Be(255UL);
        block.Columns[7].GetUInt64(1).Should().Be(200UL);
        block.Columns[8].GetUInt64(1).Should().Be(3_000_000_000UL);
        block.Columns[9].GetInt64(0).Should().Be(-50L);
        block.Columns[10].GetInt64(1).Should().Be(20L);
        block.Columns[11].GetUInt64(1).Should().Be(2UL);
        block.Columns[12].GetDouble(0).Should().Be(1.5d);
        block.Columns[13].GetDouble(1).Should().Be(-20.5d);
        block.Columns[14].GetDateTime(0).Should().Be(utc0);
        block.Columns[15].GetDateTime(1).Should().Be(utc1);
        block.Columns[16].GetDateTimeOffset(0).Should().Be(new DateTimeOffset(utc0, TimeSpan.Zero));
        block.Columns[17].IsNull(0).Should().BeFalse();
        block.Columns[17].GetGuid(0).Should().Be(g1);
    }

    [Fact]
    public async Task WriteAndRead_All11NullableColumnSources_And_NullableStringVariants_RoundtripAccurately()
    {
        DateTimeOffset dto = new(2026, 8, 9, 12, 0, 0, TimeSpan.Zero);

        ClickHouseColumnSchema[] schemas =
        [
            Schema("nu8", "Nullable(UInt8)"),
            Schema("nu16", "Nullable(UInt16)"),
            Schema("nu32", "Nullable(UInt32)"),
            Schema("nu64", "Nullable(UInt64)"),
            Schema("ni16", "Nullable(Int16)"),
            Schema("ni32", "Nullable(Int32)"),
            Schema("ni64", "Nullable(Int64)"),
            Schema("nf32", "Nullable(Float32)"),
            Schema("nf64", "Nullable(Float64)"),
            Schema("ndec32", "Nullable(Decimal(9, 2))"),
            Schema("ndec64", "Nullable(Decimal(18, 4))"),
            Schema("ndec128", "Nullable(Decimal(38, 6))"),
            Schema("ndto64", "Nullable(DateTime64(3, 'UTC'))"),
            Schema("ndto32", "Nullable(DateTime)"),
            Schema("ns_fix", "FixedString(5)"),
            Schema("ns_nfix", "Nullable(FixedString(5))"),
            Schema("ns_lc", "LowCardinality(String)"),
            Schema("ns_nstr", "Nullable(String)"),
            Schema("ns_str", "String"),
        ];

        Dictionary<string, IClickHouseColumnSource> sources = new()
        {
            ["nu8"] = ClickHouseColumnSources.NullableUInt8("nu8", new byte?[] { null, 200 }),
            ["nu16"] = ClickHouseColumnSources.NullableUInt16("nu16", new ushort?[] { 65000, null }),
            ["nu32"] = ClickHouseColumnSources.NullableUInt32("nu32", new uint?[] { null, 3_000_000_001u }),
            ["nu64"] = ClickHouseColumnSources.NullableUInt64("nu64", new ulong?[] { 9_000_000_000_000UL, null }),
            ["ni16"] = ClickHouseColumnSources.NullableInt16("ni16", new short?[] { -30000, null }),
            ["ni32"] = ClickHouseColumnSources.NullableInt32("ni32", new int?[] { null, -2_000_000_000 }),
            ["ni64"] = ClickHouseColumnSources.NullableInt64("ni64", new long?[] { -9_000_000_000_000L, null }),
            ["nf32"] = ClickHouseColumnSources.NullableFloat32("nf32", new float?[] { null, 3.25f }),
            ["nf64"] = ClickHouseColumnSources.NullableFloat64("nf64", new double?[] { -99.125d, null }),
            ["ndec32"] = ClickHouseColumnSources.NullableDecimal("ndec32", new decimal?[] { -12.345m, null }),
            ["ndec64"] = ClickHouseColumnSources.NullableDecimal("ndec64", new decimal?[] { null, 123456.78m }),
            ["ndec128"] = ClickHouseColumnSources.NullableDecimal("ndec128", new decimal?[] { -9876543210123.456789m, null }),
            ["ndto64"] = ClickHouseColumnSources.NullableDateTimeOffset("ndto64", new DateTimeOffset?[] { dto, null }),
            ["ndto32"] = ClickHouseColumnSources.NullableDateTimeOffset("ndto32", new DateTimeOffset?[] { null, dto }),
            ["ns_fix"] = ClickHouseColumnSources.NullableString("ns_fix", new string?[] { null, "hello" }),
            ["ns_nfix"] = ClickHouseColumnSources.NullableString("ns_nfix", new string?[] { "hi", null }),
            ["ns_lc"] = ClickHouseColumnSources.NullableString("ns_lc", new string?[] { null, "val" }),
            ["ns_nstr"] = ClickHouseColumnSources.NullableString("ns_nstr", new string?[] { null, "text" }),
            ["ns_str"] = ClickHouseColumnSources.NullableString("ns_str", new string?[] { null, "plain" }),
        };

        using ClickHouseBlock block = await RoundtripBlockAsync(schemas, sources, 2);
        block.Columns[0].IsNull(0).Should().BeTrue();
        block.Columns[0].GetUInt64(1).Should().Be(200UL);
        block.Columns[1].GetUInt64(0).Should().Be(65000UL);
        block.Columns[2].GetUInt64(1).Should().Be(3_000_000_001UL);
        block.Columns[3].GetUInt64(0).Should().Be(9_000_000_000_000UL);
        block.Columns[4].GetInt64(0).Should().Be(-30000L);
        block.Columns[5].GetInt64(1).Should().Be(-2_000_000_000L);
        block.Columns[6].GetInt64(0).Should().Be(-9_000_000_000_000L);
        block.Columns[7].GetDouble(1).Should().Be(3.25d);
        block.Columns[8].GetDouble(0).Should().Be(-99.125d);
        block.Columns[9].GetDecimal(0).Should().Be(-12.34m);
        block.Columns[10].GetDecimal(1).Should().Be(123456.78m);
        block.Columns[11].GetDecimal(0).Should().Be(-9876543210123.456789m);
        block.Columns[12].GetDateTimeOffset(0).Should().Be(dto);
        block.Columns[12].IsNull(1).Should().BeTrue();
        block.Columns[13].IsNull(0).Should().BeTrue();
        block.Columns[13].GetDateTimeOffset(1).Should().Be(dto);
        block.Columns[14].GetString(0).Should().BeEmpty();
        block.Columns[14].GetString(1).Should().Be("hello");
        block.Columns[15].GetString(0).Should().Be("hi");
        block.Columns[15].IsNull(1).Should().BeTrue();
        block.Columns[16].GetString(0).Should().BeEmpty();
        block.Columns[16].GetString(1).Should().Be("val");
        block.Columns[17].IsNull(0).Should().BeTrue();
        block.Columns[17].GetString(1).Should().Be("text");
        block.Columns[18].GetString(0).Should().BeEmpty();
        block.Columns[18].GetString(1).Should().Be("plain");
    }

    [Fact]
    public async Task Write_LowCardinalityWidthTransition_And_ArraySegment_And_NarrowingAndFixedStringOverflow()
    {
        // > 256 unique strings forces widthCode = 1 (UInt16 index dictionary)
        string[] manyStrings = new string[300];
        for (int i = 0; i < manyStrings.Length; i++)
        {
            manyStrings[i] = $"dict_{i:D3}";
        }
        manyStrings[299] = manyStrings[0]; // reuse cached last or lookup

        using ClickHouseBlock lcBlock = await RoundtripBlockAsync(
            [Schema("lc", "LowCardinality(String)"), Schema("lcn", "LowCardinality(Nullable(String))")],
            new Dictionary<string, IClickHouseColumnSource>
            {
                ["lc"] = ClickHouseColumnSources.String("lc", manyStrings),
                ["lcn"] = ClickHouseColumnSources.String("lcn", manyStrings),
            },
            300);
        lcBlock.Columns[0].GetString(150).Should().Be("dict_150");
        lcBlock.Columns[0].GetString(299).Should().Be("dict_000");
        lcBlock.Columns[1].GetString(200).Should().Be("dict_200");

        // Nullable-source feeding NON-nullable column when no nulls present succeeds, vs throws InvalidValue when null present
        using ClickHouseBlock nonNullOk = await RoundtripBlockAsync(
            [Schema("x", "Int32")],
            new Dictionary<string, IClickHouseColumnSource>
            {
                ["x"] = ClickHouseColumnSources.NullableInt32("x", new int?[] { 7, 8 }),
            },
            2);
        nonNullOk.Columns[0].GetInt64(1).Should().Be(8L);

        // Multi-byte UTF-8 FixedString overflow rejected before wire corruption
        using ClickHouseWireWriter w = new(1024);
        ClickHouseException utf8Overflow = Assert.Throws<ClickHouseException>(() =>
            ClickHouseBlockEncoder.WriteDataBlock(
                w,
                [Schema("fs", "FixedString(4)")],
                new Dictionary<string, IClickHouseColumnSource>
                {
                    ["fs"] = ClickHouseColumnSources.String("fs", new[] { "ğüş" }), // 3 chars, 6 UTF-8 bytes > 4
                },
                1,
                ClickHouseProtocolRevision.ClientRevision));
        utf8Overflow.ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        // WrapRawValue ArraySegment offset slicing + missing column + rowCount mismatch + null source
        int[] raw = [99, 10, 20, 88];
        IClickHouseColumnSource segSrc = ClickHouseBlockEncoder.WrapRawValue("seg", new ArraySegment<int>(raw, 1, 2), 2);
        using ClickHouseBlock segBlock = await RoundtripBlockAsync(
            [Schema("seg", "Int32")],
            new Dictionary<string, IClickHouseColumnSource> { ["seg"] = segSrc },
            2);
        segBlock.Columns[0].GetInt64(0).Should().Be(10L);
        segBlock.Columns[0].GetInt64(1).Should().Be(20L);

        Assert.Throws<ClickHouseException>(() =>
            ClickHouseBlockEncoder.WrapRawValue("bad", null, 1)).ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);

        Assert.Throws<ClickHouseException>(() =>
            ClickHouseBlockEncoder.WriteDataBlock(
                w, [Schema("missing", "Int32")], new Dictionary<string, IClickHouseColumnSource>(), 1, ClickHouseProtocolRevision.ClientRevision))
            .ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);

        Assert.Throws<ClickHouseException>(() =>
            ClickHouseBlockEncoder.WriteDataBlock(
                w, [Schema("short", "Int32")],
                new Dictionary<string, IClickHouseColumnSource> { ["short"] = ClickHouseColumnSources.Int32("short", new[] { 1 }) },
                2,
                ClickHouseProtocolRevision.ClientRevision))
            .ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidValue);
    }

    [Fact]
    public void Write_TypeMismatchAndNullInNonNullableAndNarrowing_CoverAllColumnSourceErrorPaths()
    {
        (string TargetType, IClickHouseColumnSource Source, int ExpectedCode)[] cases =
        [
            ("Int32", ClickHouseColumnSources.Uuid("c", new[] { Guid.Empty }), ClickHouseErrorCodes.TypeMismatch),
            ("Int32", ClickHouseColumnSources.String("c", new[] { "x" }), ClickHouseErrorCodes.TypeMismatch),
            ("Int32", ClickHouseColumnSources.NullableString("c", new string?[] { "x" }), ClickHouseErrorCodes.TypeMismatch),
            ("String", ClickHouseColumnSources.UInt8("c", new byte[] { 1 }), ClickHouseErrorCodes.TypeMismatch),
            ("String", ClickHouseColumnSources.UInt32("c", new uint[] { 1u }), ClickHouseErrorCodes.TypeMismatch),
            ("String", ClickHouseColumnSources.Int32("c", new[] { 1 }), ClickHouseErrorCodes.TypeMismatch),
            ("String", ClickHouseColumnSources.Int64("c", new[] { 1L }), ClickHouseErrorCodes.TypeMismatch),
            ("String", ClickHouseColumnSources.UInt64("c", new[] { 1UL }), ClickHouseErrorCodes.TypeMismatch),
            ("String", ClickHouseColumnSources.Float32("c", new[] { 1f }), ClickHouseErrorCodes.TypeMismatch),
            ("String", ClickHouseColumnSources.Float64("c", new[] { 1d }), ClickHouseErrorCodes.TypeMismatch),
            ("String", ClickHouseColumnSources.DateTime("c", new[] { DateTime.UtcNow }), ClickHouseErrorCodes.TypeMismatch),
            ("String", ClickHouseColumnSources.DateTimeOffset("c", new[] { DateTimeOffset.UtcNow }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableUInt8("c", new byte?[] { 1 }), ClickHouseErrorCodes.TypeMismatch),
            ("UInt8", ClickHouseColumnSources.NullableUInt8("c", new byte?[] { null }), ClickHouseErrorCodes.InvalidValue),
            ("Nullable(String)", ClickHouseColumnSources.NullableUInt16("c", new ushort?[] { 1 }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableUInt32("c", new uint?[] { 1u }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableUInt64("c", new ulong?[] { 1UL }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableInt16("c", new short?[] { 1 }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableInt32("c", new int?[] { 1 }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableInt64("c", new long?[] { 1L }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableFloat32("c", new float?[] { 1f }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableFloat64("c", new double?[] { 1d }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableDecimal("c", new decimal?[] { 1m }), ClickHouseErrorCodes.TypeMismatch),
            ("Nullable(String)", ClickHouseColumnSources.NullableDateTimeOffset("c", new DateTimeOffset?[] { DateTimeOffset.UtcNow }), ClickHouseErrorCodes.TypeMismatch),
        ];

        using ClickHouseWireWriter w = new(1024);
        foreach ((string targetType, IClickHouseColumnSource source, int expectedCode) in cases)
        {
            w.Reset();
            ClickHouseException ex = Assert.Throws<ClickHouseException>(() =>
                ClickHouseBlockEncoder.WriteDataBlock(
                    w,
                    [Schema("c", targetType)],
                    new Dictionary<string, IClickHouseColumnSource> { ["c"] = source },
                    1,
                    ClickHouseProtocolRevision.ClientRevision));
            ex.ErrorCode.Should().Be(expectedCode, $"writing {source.GetType().Name} into {targetType}");
        }
    }

    [Fact]
    public async Task ColumnReader_ReadsDenseArraysMapsTuplesNumericLowCardinality_And_RejectsCorruptStreams()
    {
        // Build block containing dense LowCardinality(Int64) width 1/2/3, Array(Float64), Array(Float32), Array(Int64), Array(UInt64), Array(Int32), Array(UInt32), Array(String), empty Array(Int32), Map, Tuple, Date, Date32
        using ClickHouseWireWriter w = new(8192);
        ClickHouseBlockEncoder.WriteBlockInfo(w);
        w.WriteVarUInt(12); // cols
        w.WriteVarUInt(2);  // rows

        // 0: LowCardinality(Int64) with widthCode=2 (UInt32 indices) -> non-string dictionary cache path
        w.WriteString("lc_i64"); w.WriteString("LowCardinality(Int64)"); w.WriteByte(0);
        w.WriteInt64LE(1L); // prefix
        w.WriteInt64LE(512L | 2L); // width=4 bytes
        w.WriteInt64LE(2L); // dictSize=2
        w.WriteInt64LE(100L); w.WriteInt64LE(-200L);
        w.WriteInt64LE(2L); // indexCount=2
        w.WriteUInt32LE(1u); w.WriteUInt32LE(0u);

        // 1: Array(Float64)
        w.WriteString("af64"); w.WriteString("Array(Float64)"); w.WriteByte(0);
        w.WriteUInt64LE(1); w.WriteUInt64LE(2);
        w.WriteDoubleLE(1.5d); w.WriteDoubleLE(2.5d);

        // 2: Array(Float32)
        w.WriteString("af32"); w.WriteString("Array(Float32)"); w.WriteByte(0);
        w.WriteUInt64LE(1); w.WriteUInt64LE(1);
        w.WriteFloatLE(3.5f);

        // 3: Array(Int64)
        w.WriteString("ai64"); w.WriteString("Array(Int64)"); w.WriteByte(0);
        w.WriteUInt64LE(1); w.WriteUInt64LE(2);
        w.WriteInt64LE(-10); w.WriteInt64LE(20);

        // 4: Array(UInt64)
        w.WriteString("au64"); w.WriteString("Array(UInt64)"); w.WriteByte(0);
        w.WriteUInt64LE(0); w.WriteUInt64LE(1);
        w.WriteUInt64LE(99);

        // 5: Array(Int32) empty elements (totalElements = 0)
        w.WriteString("ai32_empty"); w.WriteString("Array(Int32)"); w.WriteByte(0);
        w.WriteUInt64LE(0); w.WriteUInt64LE(0);

        // 6: Array(UInt32)
        w.WriteString("au32"); w.WriteString("Array(UInt32)"); w.WriteByte(0);
        w.WriteUInt64LE(1); w.WriteUInt64LE(2);
        w.WriteUInt32LE(7u); w.WriteUInt32LE(8u);

        // 7: Array(String)
        w.WriteString("astr"); w.WriteString("Array(String)"); w.WriteByte(0);
        w.WriteUInt64LE(1); w.WriteUInt64LE(2);
        w.WriteString("one"); w.WriteString("two");

        // 8: Map(String, Int32)
        w.WriteString("mp"); w.WriteString("Map(String, Int32)"); w.WriteByte(0);
        w.WriteUInt64LE(1); w.WriteUInt64LE(2);
        w.WriteString("k1"); w.WriteString("k2");
        w.WriteInt32LE(11); w.WriteInt32LE(22);

        // 9: Tuple(String, Int32)
        w.WriteString("tup"); w.WriteString("Tuple(String, Int32)"); w.WriteByte(0);
        w.WriteString("t0"); w.WriteString("t1");
        w.WriteInt32LE(101); w.WriteInt32LE(102);

        // 10: Date + Date32
        w.WriteString("dt"); w.WriteString("Date"); w.WriteByte(0);
        w.WriteUInt16LE(10); w.WriteUInt16LE(20);

        // 11: String carrying parseable scalars + Bool
        w.WriteString("str_parse"); w.WriteString("String"); w.WriteByte(0);
        w.WriteString("42"); w.WriteString("true");

        await using MemoryStream ms = new(w.WrittenSpan.ToArray());
        using ClickHouseWireReader r = new(ms, 8192);
        using ClickHouseBlock b = await ClickHouseColumnReader.ReadBlockAsync(
            r, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

        b.Columns[0].GetInt64(0).Should().Be(-200L);
        b.Columns[0].GetUInt64(1).Should().Be(100UL);
        b.Columns[0].GetDouble(1).Should().Be(100d);
        b.Columns[0].GetDecimal(0).Should().Be(-200m);
        b.Columns[0].GetString(0).Should().Be("-200");
        b.Columns[1].GetValue(0).Should().BeEquivalentTo(new[] { 1.5d });
        b.Columns[2].GetValue(0).Should().BeEquivalentTo(new[] { 3.5f });
        b.Columns[3].GetValue(1).Should().BeEquivalentTo(new[] { 20L });
        b.Columns[4].GetValue(1).Should().BeEquivalentTo(new[] { 99UL });
        b.Columns[5].GetValue(0).Should().BeEquivalentTo(Array.Empty<int>());
        b.Columns[6].GetValue(1).Should().BeEquivalentTo(new[] { 8u });
        b.Columns[7].GetValue(1).Should().BeEquivalentTo(new[] { "two" });
        b.Columns[8].GetValue(0).Should().BeOfType<object[]>();
        b.Columns[9].GetString(0).Should().Be("(t0, 101)");
        b.Columns[10].GetDateTime(0).Should().Be(ClickHouseTimeMath.UnixEpochUtc.AddDays(10));
        b.Columns[11].GetInt64(0).Should().Be(42L);
        b.Columns[11].GetDecimal(0).Should().Be(42m);
        b.Columns[11].GetBoolean(1).Should().BeTrue();
        Assert.Throws<InvalidCastException>(() => b.Columns[9].GetInt64(0));
        Assert.Throws<InvalidCastException>(() => b.Columns[1].GetDouble(0));

        // Corrupt wire cases: invalid BlockInfo field, unknown serialization kind, LC out-of-range index, non-monotonic Array offsets
        await AssertCorruptBlock(cw =>
        {
            cw.WriteVarUInt(99); // unknown BlockInfo field
        });

        await AssertCorruptBlock(cw =>
        {
            ClickHouseBlockEncoder.WriteBlockInfo(cw);
            cw.WriteVarUInt(1); cw.WriteVarUInt(1);
            cw.WriteString("c"); cw.WriteString("Int32"); cw.WriteByte(1); cw.WriteByte(0x05); // unknown kind
        });

        await AssertCorruptBlock(cw =>
        {
            ClickHouseBlockEncoder.WriteBlockInfo(cw);
            cw.WriteVarUInt(1); cw.WriteVarUInt(1);
            cw.WriteString("c"); cw.WriteString("LowCardinality(String)"); cw.WriteByte(0);
            cw.WriteInt64LE(1L);
            cw.WriteInt64LE(512L | 0L);
            cw.WriteInt64LE(1L); // dictSize=1
            cw.WriteString("only");
            cw.WriteInt64LE(1L); // indexCount=1
            cw.WriteByte(5); // index 5 >= dictSize 1 -> ProtocolError
        });

        await AssertCorruptBlock(cw =>
        {
            ClickHouseBlockEncoder.WriteBlockInfo(cw);
            cw.WriteVarUInt(1); cw.WriteVarUInt(2);
            cw.WriteString("a"); cw.WriteString("Array(Int32)"); cw.WriteByte(0);
            cw.WriteUInt64LE(5); cw.WriteUInt64LE(2); // decreasing offsets -> ProtocolError
        });

        await AssertCorruptBlock(cw =>
        {
            ClickHouseBlockEncoder.WriteBlockInfo(cw);
            cw.WriteVarUInt(1); cw.WriteVarUInt(1);
            cw.WriteString("c"); cw.WriteString("LowCardinality(String)"); cw.WriteByte(0);
            cw.WriteInt64LE(1L);
            cw.WriteInt64LE(512L | 0L);
            cw.WriteInt64LE(-1L); // negative dictSize -> ProtocolError
        });

        await AssertCorruptBlock(cw =>
        {
            ClickHouseBlockEncoder.WriteBlockInfo(cw);
            cw.WriteVarUInt(1); cw.WriteVarUInt(1);
            cw.WriteString("c"); cw.WriteString("LowCardinality(String)"); cw.WriteByte(0);
            cw.WriteInt64LE(1L);
            cw.WriteInt64LE(512L | 0L);
            cw.WriteInt64LE(1L);
            cw.WriteString("a");
            cw.WriteInt64LE(99L); // indexCount != rowCount -> ProtocolError
        });

        await AssertCorruptBlock(cw =>
        {
            ClickHouseBlockEncoder.WriteBlockInfo(cw);
            cw.WriteVarUInt(1); cw.WriteVarUInt(1);
            cw.WriteString("c"); cw.WriteString("LowCardinality(String)"); cw.WriteByte(0);
            cw.WriteInt64LE(1L);
            cw.WriteInt64LE(512L | 7L); // unsupported widthCode -> ProtocolError
            cw.WriteInt64LE(1L);
            cw.WriteString("a");
            cw.WriteInt64LE(1L);
        });
    }

    private static async Task AssertCorruptBlock(Action<ClickHouseWireWriter> build)
    {
        using ClickHouseWireWriter cw = new(1024);
        build(cw);
        await using MemoryStream ms = new(cw.WrittenSpan.ToArray());
        using ClickHouseWireReader reader = new(ms, 1024);
        ClickHouseException ex = await Assert.ThrowsAsync<ClickHouseException>(() =>
            ClickHouseColumnReader.ReadBlockAsync(reader, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None).AsTask());
        ex.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
    }

    [Fact]
    public async Task WrapRawValue_SupportsEveryArrayAndArraySegmentType_And_GuardsArrayCovariance()
    {
        DateTime dt = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTimeOffset dto = new(dt, TimeSpan.Zero);
        Guid g = Guid.NewGuid();

        ClickHouseColumnSchema[] schemas =
        [
            Schema("c_guid", "UUID"),
            Schema("c_str", "Nullable(String)"),
            Schema("c_u32", "UInt32"),
            Schema("c_i32", "Int32"),
            Schema("c_i64", "Int64"),
            Schema("c_u64", "UInt64"),
            Schema("c_f64", "Float64"),
            Schema("c_f32", "Float32"),
            Schema("c_u8", "UInt8"),
            Schema("c_nu8", "Nullable(UInt8)"),
            Schema("c_nu16", "Nullable(UInt16)"),
            Schema("c_nu32", "Nullable(UInt32)"),
            Schema("c_nu64", "Nullable(UInt64)"),
            Schema("c_ni16", "Nullable(Int16)"),
            Schema("c_ni32", "Nullable(Int32)"),
            Schema("c_ni64", "Nullable(Int64)"),
            Schema("c_nf32", "Nullable(Float32)"),
            Schema("c_nf64", "Nullable(Float64)"),
            Schema("c_ndec", "Nullable(Decimal(9, 2))"),
            Schema("c_dto", "DateTime"),
            Schema("c_ndto", "Nullable(DateTime64(3, 'UTC'))"),
            Schema("c_dt", "DateTime"),
            Schema("c_custom", "Int32"),
        ];

        Dictionary<string, object?> rawArrays = new()
        {
            ["c_guid"] = new[] { g },
            ["c_str"] = new string?[] { null },
            ["c_u32"] = new uint[] { 10u },
            ["c_i32"] = new int[] { -10 },
            ["c_i64"] = new long[] { -20L },
            ["c_u64"] = new ulong[] { 20UL },
            ["c_f64"] = new double[] { 1.25d },
            ["c_f32"] = new float[] { 2.5f },
            ["c_u8"] = new byte[] { 7 },
            ["c_nu8"] = new byte?[] { 8 },
            ["c_nu16"] = new ushort?[] { 9 },
            ["c_nu32"] = new uint?[] { 11u },
            ["c_nu64"] = new ulong?[] { 12UL },
            ["c_ni16"] = new short?[] { -5 },
            ["c_ni32"] = new int?[] { -6 },
            ["c_ni64"] = new long?[] { -7L },
            ["c_nf32"] = new float?[] { 3.5f },
            ["c_nf64"] = new double?[] { 4.5d },
            ["c_ndec"] = new decimal?[] { 12.34m },
            ["c_dto"] = new[] { dto },
            ["c_ndto"] = new DateTimeOffset?[] { dto },
            ["c_dt"] = new[] { dt },
            ["c_custom"] = ClickHouseColumnSources.Int32("c_custom", new[] { 99 }),
        };

        Dictionary<string, IClickHouseColumnSource> wrappedArrays = new();
        foreach (KeyValuePair<string, object?> kv in rawArrays)
        {
            wrappedArrays[kv.Key] = ClickHouseBlockEncoder.WrapRawValue(kv.Key, kv.Value, 1);
        }

        using ClickHouseBlock arrBlock = await RoundtripBlockAsync(schemas, wrappedArrays, 1);
        arrBlock.Columns[2].GetUInt64(0).Should().Be(10UL);
        arrBlock.Columns[3].GetInt64(0).Should().Be(-10L);
        arrBlock.Columns[4].GetInt64(0).Should().Be(-20L);
        arrBlock.Columns[5].GetUInt64(0).Should().Be(20UL);
        arrBlock.Columns[22].GetInt64(0).Should().Be(99L);

        Dictionary<string, object?> rawSegments = new()
        {
            ["c_guid"] = new ArraySegment<Guid>([g]),
            ["c_str"] = new ArraySegment<string?>([null]),
            ["c_u32"] = new ArraySegment<uint>([10u]),
            ["c_i32"] = new ArraySegment<int>([-10]),
            ["c_i64"] = new ArraySegment<long>([-20L]),
            ["c_u64"] = new ArraySegment<ulong>([20UL]),
            ["c_f64"] = new ArraySegment<double>([1.25d]),
            ["c_f32"] = new ArraySegment<float>([2.5f]),
            ["c_u8"] = new ArraySegment<byte>([7]),
            ["c_nu8"] = new ArraySegment<byte?>([8]),
            ["c_nu16"] = new ArraySegment<ushort?>([9]),
            ["c_nu32"] = new ArraySegment<uint?>([11u]),
            ["c_nu64"] = new ArraySegment<ulong?>([12UL]),
            ["c_ni16"] = new ArraySegment<short?>([-5]),
            ["c_ni32"] = new ArraySegment<int?>([-6]),
            ["c_ni64"] = new ArraySegment<long?>([-7L]),
            ["c_nf32"] = new ArraySegment<float?>([3.5f]),
            ["c_nf64"] = new ArraySegment<double?>([4.5d]),
            ["c_ndec"] = new ArraySegment<decimal?>([12.34m]),
            ["c_dto"] = new ArraySegment<DateTimeOffset>([dto]),
            ["c_ndto"] = new ArraySegment<DateTimeOffset?>([dto]),
            ["c_dt"] = new ArraySegment<DateTime>([dt]),
            ["c_custom"] = ClickHouseColumnSources.Int32("c_custom", new[] { 77 }),
        };

        Dictionary<string, IClickHouseColumnSource> wrappedSegments = new();
        foreach (KeyValuePair<string, object?> kv in rawSegments)
        {
            wrappedSegments[kv.Key] = ClickHouseBlockEncoder.WrapRawValue(kv.Key, kv.Value, 1);
        }

        using ClickHouseBlock segBlock = await RoundtripBlockAsync(schemas, wrappedSegments, 1);
        segBlock.Columns[22].GetInt64(0).Should().Be(77L);

        ClickHouseBlockEncoder.WrapRawValue("sb", new sbyte[] { -1 }, 1).GetType().Name.Should().Contain("Int8");
        Assert.Throws<ClickHouseException>(() => ClickHouseBlockEncoder.WrapRawValue("unsupported", new Version[] { new(1, 0) }, 1))
            .ErrorCode.Should().Be(ClickHouseErrorCodes.TypeMismatch);
        ClickHouseBlockEncoder.WrapRawValue("ul", new ulong[] { 1UL }, 1).GetType().Name.Should().Contain("UInt64");
        ClickHouseBlockEncoder.WrapRawValue("i", new int[] { -1 }, 1).GetType().Name.Should().Contain("Int32");
    }

    [Fact]
    public async Task FixedStringArrayTupleNestedPrefixesAndSparseInvalidCasts_CoverAllReaderBranches()
    {
        using (ClickHouseWireWriter w = new(4096))
        {
            ClickHouseBlockEncoder.WriteDataBlock(
                w,
                [Schema("a", "Int32")],
                new Dictionary<string, IClickHouseColumnSource>
                {
                    ["a"] = ClickHouseColumnSources.Int32("a", Array.Empty<int>()),
                },
                rowCount: 0,
                protocolRevision: 54_450UL);
            await using MemoryStream ms = new(w.WrittenSpan.ToArray());
            using ClickHouseWireReader r = new(ms, 4096);
            using ClickHouseBlock b0 = await ClickHouseColumnReader.ReadBlockAsync(r, 54_450UL, false, CancellationToken.None);
            b0.RowCount.Should().Be(0);
            b0.Schemas.Should().HaveCount(1);
            b0.Columns.Should().BeEmpty();
        }

        using (ClickHouseWireWriter w = new(8192))
        {
            ClickHouseBlockEncoder.WriteBlockInfo(w);
            w.WriteVarUInt(13);
            w.WriteVarUInt(2);

            w.WriteString("i8"); w.WriteString("Int8"); w.WriteByte(0);
            w.WriteByte(42); w.WriteByte(unchecked((byte)(sbyte)-1));

            w.WriteString("u16"); w.WriteString("UInt16"); w.WriteByte(0);
            w.WriteUInt16LE(500); w.WriteUInt16LE(600);

            w.WriteString("i16"); w.WriteString("Int16"); w.WriteByte(0);
            Span<byte> s16 = w.GetSpan(4);
            BinaryPrimitives.WriteInt16LittleEndian(s16, -300);
            BinaryPrimitives.WriteInt16LittleEndian(s16.Slice(2), 300);
            w.Advance(4);

            w.WriteString("i32"); w.WriteString("Int32"); w.WriteByte(0);
            w.WriteInt32LE(123); w.WriteInt32LE(456);

            w.WriteString("u32"); w.WriteString("UInt32"); w.WriteByte(0);
            w.WriteUInt32LE(111u); w.WriteUInt32LE(222u);

            w.WriteString("i64"); w.WriteString("Int64"); w.WriteByte(0);
            w.WriteInt64LE(1000L); w.WriteInt64LE(2000L);

            w.WriteString("u64"); w.WriteString("UInt64"); w.WriteByte(0);
            w.WriteUInt64LE(3000UL); w.WriteUInt64LE(4000UL);

            w.WriteString("f32"); w.WriteString("Float32"); w.WriteByte(0);
            w.WriteFloatLE(2.5f); w.WriteFloatLE(3.5f);

            w.WriteString("f64"); w.WriteString("Float64"); w.WriteByte(0);
            w.WriteDoubleLE(4.25d); w.WriteDoubleLE(5.25d);

            w.WriteString("d32"); w.WriteString("Date32"); w.WriteByte(0);
            w.WriteInt32LE(-1); w.WriteInt32LE(1);

            w.WriteString("big_s"); w.WriteString("String"); w.WriteByte(0);
            w.WriteString("2026-01-01T00:00:00Z"); w.WriteString(new string('Q', 400));

            w.WriteString("t_lc"); w.WriteString("Tuple(LowCardinality(String), Int32)"); w.WriteByte(0);
            w.WriteInt64LE(1L);
            w.WriteInt64LE(512L | 0L); w.WriteInt64LE(2L); w.WriteString(string.Empty); w.WriteString("k");
            w.WriteInt64LE(2L); w.WriteByte(1); w.WriteByte(1);
            w.WriteInt32LE(1); w.WriteInt32LE(2);

            w.WriteString("sp_i32"); w.WriteString("Int32"); w.WriteByte(1); w.WriteByte(0x01);
            w.WriteVarUInt((1UL << 62) | 2UL);

            await using MemoryStream ms = new(w.WrittenSpan.ToArray());
            using ClickHouseWireReader r = new(ms, 8192);
            using ClickHouseBlock blk = await ClickHouseColumnReader.ReadBlockAsync(r, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None);

            blk.Columns[0].GetUInt64(0).Should().Be(42UL);
            blk.Columns[0].GetDouble(0).Should().Be(42d);
            blk.Columns[1].GetDouble(0).Should().Be(500d);
            blk.Columns[1].GetUInt64(0).Should().Be(500UL);
            blk.Columns[2].GetDouble(0).Should().Be(-300d);
            blk.Columns[3].GetDouble(0).Should().Be(123d);
            blk.Columns[4].GetDouble(0).Should().Be(111d);
            blk.Columns[5].GetDouble(0).Should().Be(1000d);
            blk.Columns[6].GetDouble(0).Should().Be(3000d);
            blk.Columns[7].GetDecimal(0).Should().Be(2.5m);
            blk.Columns[7].GetInt64(0).Should().Be(2L);
            blk.Columns[8].GetDecimal(0).Should().Be(4.25m);
            blk.Columns[8].GetInt64(0).Should().Be(4L);
            blk.Columns[9].GetDateTime(0).Should().Be(ClickHouseTimeMath.UnixEpochUtc.AddDays(-1));
            blk.Columns[10].GetDateTime(0).ToUniversalTime().Should().Be(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            blk.Columns[10].GetDateTimeOffset(0).ToUniversalTime().Should().Be(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            blk.Columns[10].GetUtf8Span(0).ToArray().Should().Equal(Encoding.UTF8.GetBytes("2026-01-01T00:00:00Z"));
            blk.Columns[10].GetString(1).Should().HaveLength(400);
            ((object[])blk.Columns[11].GetValue(0))[0].Should().Be("k");
            blk.Columns[12].GetInt64(0).Should().Be(0L);
            Assert.Throws<ArgumentOutOfRangeException>(() => blk.Columns[12].GetInt64(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => blk.Columns[12].GetInt64(2));
            Assert.Throws<InvalidCastException>(() => blk.Columns[12].GetGuid(0));
            Assert.Throws<InvalidCastException>(() => blk.Columns[12].GetDateTime(0));
            Assert.Throws<InvalidCastException>(() => blk.Columns[12].GetUtf8Span(0));

            Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetGuid(0));
            Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetDateTime(0));
            Assert.Throws<InvalidCastException>(() => blk.Columns[0].GetUtf8Span(0));
            Assert.Throws<InvalidCastException>(() => blk.Columns[9].GetInt64(0));
            Assert.Throws<InvalidCastException>(() => blk.Columns[9].GetUInt64(0));
        }

        using (ClickHouseWireWriter w = new(4096))
        {
            ClickHouseBlockEncoder.WriteBlockInfo(w);
            w.WriteVarUInt(2);
            w.WriteVarUInt(1);
            w.WriteString("ok_col"); w.WriteString("Array(LowCardinality(String))"); w.WriteByte(0);
            w.WriteInt64LE(1L);
            w.WriteUInt64LE(1);
            w.WriteInt64LE(512L | 0L); w.WriteInt64LE(1L); w.WriteString("x");
            w.WriteInt64LE(1L); w.WriteByte(0);
            w.WriteString("trunc"); w.WriteString("Int64"); w.WriteByte(0);
            w.WriteByte(1);

            await using MemoryStream ms = new(w.WrittenSpan.ToArray());
            using ClickHouseWireReader r = new(ms, 4096);
            await Assert.ThrowsAsync<ClickHouseException>(() =>
                ClickHouseColumnReader.ReadBlockAsync(r, ClickHouseProtocolRevision.ClientRevision, false, CancellationToken.None).AsTask());
        }
    }
}
