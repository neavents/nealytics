using System;
using System.Collections.Generic;
using FluentAssertions;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Types;

namespace Nealytics.ClickHouse.Tests;

public sealed class TypeDescriptorAndTimeMathParanoidTests
{
    [Theory]
    [InlineData("Bool", "Bool")]
    [InlineData("Boolean", "Bool")]
    [InlineData("UInt8", "UInt8")]
    [InlineData("UInt16", "UInt16")]
    [InlineData("UInt32", "UInt32")]
    [InlineData("UInt64", "UInt64")]
    [InlineData("Int8", "Int8")]
    [InlineData("Int16", "Int16")]
    [InlineData("Int32", "Int32")]
    [InlineData("Int64", "Int64")]
    [InlineData("Float32", "Float32")]
    [InlineData("Float64", "Float64")]
    [InlineData("String", "String")]
    [InlineData("UUID", "Uuid")]
    [InlineData("Date", "Date")]
    [InlineData("Date32", "Date32")]
    [InlineData("DateTime", "DateTime")]
    [InlineData("Nothing", "Nullable")]
    public void Parse_RecognizesEveryScalarAndSpecialPrimitive(string rawType, string expectedKind)
    {
        ClickHouseTypeDescriptor desc = ClickHouseTypeDescriptor.Parse(rawType);
        desc.Kind.ToString().Should().Be(expectedKind);
        desc.FullTypeName.Should().Be(rawType);
    }

    [Fact]
    public void Parse_ExtractsParametersZonesNamedTuplesSimpleAggAndEscapedEnums()
    {
        ClickHouseTypeDescriptor fs = ClickHouseTypeDescriptor.Parse(" FixedString(64) ");
        fs.Kind.Should().Be(ClickHouseTypeKind.FixedString);
        fs.SizeOrPrecision.Should().Be(64);

        ClickHouseTypeDescriptor dtTz = ClickHouseTypeDescriptor.Parse("DateTime('Europe/Istanbul')");
        dtTz.Kind.Should().Be(ClickHouseTypeKind.DateTime);
        dtTz.TimeZone.Should().Be("Europe/Istanbul");

        ClickHouseTypeDescriptor dtUnquoted = ClickHouseTypeDescriptor.Parse("DateTime(UTC)");
        dtUnquoted.TimeZone.Should().Be("UTC");

        ClickHouseTypeDescriptor dt64Plain = ClickHouseTypeDescriptor.Parse("DateTime64(9)");
        dt64Plain.Kind.Should().Be(ClickHouseTypeKind.DateTime64);
        dt64Plain.SizeOrPrecision.Should().Be(9);
        dt64Plain.TimeZone.Should().BeNull();

        ClickHouseTypeDescriptor dt64Tz = ClickHouseTypeDescriptor.Parse("DateTime64(6, 'UTC')");
        dt64Tz.SizeOrPrecision.Should().Be(6);
        dt64Tz.TimeZone.Should().Be("UTC");

        ClickHouseTypeDescriptor dec32 = ClickHouseTypeDescriptor.Parse("Decimal(9, 2)");
        dec32.Kind.Should().Be(ClickHouseTypeKind.Decimal32);
        dec32.Scale.Should().Be(2);

        ClickHouseTypeDescriptor dec64 = ClickHouseTypeDescriptor.Parse("Decimal(18, 0)");
        dec64.Kind.Should().Be(ClickHouseTypeKind.Decimal64);
        dec64.Scale.Should().Be(0);

        ClickHouseTypeDescriptor dec128 = ClickHouseTypeDescriptor.Parse("Decimal(38, 12)");
        dec128.Kind.Should().Be(ClickHouseTypeKind.Decimal128);
        dec128.Scale.Should().Be(12);

        ClickHouseTypeDescriptor dec32Alias = ClickHouseTypeDescriptor.Parse("Decimal32(4)");
        dec32Alias.Kind.Should().Be(ClickHouseTypeKind.Decimal32);
        dec32Alias.SizeOrPrecision.Should().Be(9);
        dec32Alias.Scale.Should().Be(4);

        ClickHouseTypeDescriptor dec64Alias = ClickHouseTypeDescriptor.Parse("Decimal64(8)");
        dec64Alias.Kind.Should().Be(ClickHouseTypeKind.Decimal64);
        dec64Alias.SizeOrPrecision.Should().Be(18);
        dec64Alias.Scale.Should().Be(8);

        ClickHouseTypeDescriptor dec128Alias = ClickHouseTypeDescriptor.Parse("Decimal128(19)");
        dec128Alias.Kind.Should().Be(ClickHouseTypeKind.Decimal128);
        dec128Alias.SizeOrPrecision.Should().Be(38);
        dec128Alias.Scale.Should().Be(19);

        ClickHouseTypeDescriptor agg = ClickHouseTypeDescriptor.Parse("SimpleAggregateFunction(max, UInt64)");
        agg.Kind.Should().Be(ClickHouseTypeKind.UInt64);

        ClickHouseTypeDescriptor namedTuple = ClickHouseTypeDescriptor.Parse(
            "Tuple(`my key` String, val Decimal(10, 2), LowCardinality(Nullable(Int32)), Tuple(a UInt8, b UUID))");
        namedTuple.Kind.Should().Be(ClickHouseTypeKind.Tuple);
        namedTuple.Children.Should().HaveCount(4);
        namedTuple.Children[0].Kind.Should().Be(ClickHouseTypeKind.String);
        namedTuple.Children[1].Kind.Should().Be(ClickHouseTypeKind.Decimal64);
        namedTuple.Children[2].Kind.Should().Be(ClickHouseTypeKind.LowCardinality);
        namedTuple.Children[3].Kind.Should().Be(ClickHouseTypeKind.Tuple);

        ClickHouseTypeDescriptor e8 = ClickHouseTypeDescriptor.Parse(@"Enum8('a,b' = -128, 'c\\' = 0, 'x\'y' = 127)");
        e8.Kind.Should().Be(ClickHouseTypeKind.Enum8);
        e8.EnumValues.Should().Contain(new KeyValuePair<long, string>(-128, "a,b"));
        e8.EnumValues.Should().Contain(new KeyValuePair<long, string>(0, @"c\\"));
        e8.EnumValues.Should().Contain(new KeyValuePair<long, string>(127, @"x\'y"));

        ClickHouseTypeDescriptor e16 = ClickHouseTypeDescriptor.Parse("Enum16('lo' = -32768, 'hi' = 32767)");
        e16.Kind.Should().Be(ClickHouseTypeKind.Enum16);
        e16.EnumValues.Should().Contain(new KeyValuePair<long, string>(-32768, "lo"));
        e16.EnumValues.Should().Contain(new KeyValuePair<long, string>(32767, "hi"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Nullable(String")]
    [InlineData("Nullable)")]
    [InlineData("FixedString(0)")]
    [InlineData("FixedString(-5)")]
    [InlineData("FixedString(abc)")]
    [InlineData("Tuple()")]
    [InlineData("Tuple(Int32, (String)")]
    [InlineData("Tuple(Int32))")]
    [InlineData("Map(String)")]
    [InlineData("Map(String, Int32, Int32)")]
    [InlineData("SimpleAggregateFunction(sum)")]
    [InlineData("DateTime64()")]
    [InlineData("DateTime64(-1)")]
    [InlineData("DateTime64(10)")]
    [InlineData("DateTime64(3, 'UTC', extra)")]
    [InlineData("Decimal(9)")]
    [InlineData("Decimal(0, 0)")]
    [InlineData("Decimal(39, 0)")]
    [InlineData("Decimal(10, -1)")]
    [InlineData("Decimal(10, 11)")]
    [InlineData("Decimal32(10)")]
    [InlineData("Decimal64(19)")]
    [InlineData("Decimal128(39)")]
    [InlineData("Enum8()")]
    [InlineData("Enum8('a')")]
    [InlineData("Enum8(=1)")]
    [InlineData("Enum8('a'=bad)")]
    [InlineData("Enum8('a'=128)")]
    [InlineData("Enum8('a'=-129)")]
    [InlineData("Enum16('a'=32768)")]
    [InlineData("Enum16('a'=-32769)")]
    [InlineData("Enum8('unterminated = 1)")]
    [InlineData("UnknownCustomType(1)")]
    public void Parse_RejectsMalformedOrOutOfRangeTypeDefinitions(string badType)
    {
        Action act = () => _ = ClickHouseTypeDescriptor.Parse(badType);
        act.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
    }

    [Fact]
    public void ClickHouseTimeMath_CoversPrecisions0Through9PreEpochAndInvalidBounds()
    {
        DateTime baseUtc = new(2026, 7, 15, 8, 9, 10, DateTimeKind.Utc);
        DateTime preEpochUtc = new(1950, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        for (int p = 0; p <= 9; p++)
        {
            long units = ClickHouseTimeMath.UtcToDateTime64(baseUtc, p);
            DateTime back = ClickHouseTimeMath.DateTime64ToUtc(units, p);
            back.Should().Be(baseUtc, $"roundtrip at precision {p}");
            back.Kind.Should().Be(DateTimeKind.Utc);

            long preUnits = ClickHouseTimeMath.UtcToDateTime64(preEpochUtc, p);
            ClickHouseTimeMath.DateTime64ToUtc(preUnits, p).Should().Be(preEpochUtc, $"pre-1970 roundtrip at precision {p}");
        }

        // Precision 7 exact tick (100ns)
        DateTime subTick = baseUtc.AddTicks(1234567);
        long p7 = ClickHouseTimeMath.UtcToDateTime64(subTick, 7);
        ClickHouseTimeMath.DateTime64ToUtc(p7, 7).Should().Be(subTick);

        // Precisions 8 (10ns) and 9 (1ns) truncate cleanly to .NET 100ns tick resolution
        long p8 = ClickHouseTimeMath.UtcToDateTime64(subTick, 8);
        ClickHouseTimeMath.DateTime64ToUtc(p8 + 7, 8).Should().Be(subTick);
        long p9 = ClickHouseTimeMath.UtcToDateTime64(subTick, 9);
        ClickHouseTimeMath.DateTime64ToUtc(p9 + 99, 9).Should().Be(subTick);

        // ScaleTicksPerUnit valid [0..7] vs invalid [-1, 8]
        ClickHouseTimeMath.ScaleTicksPerUnit(0).Should().Be(10_000_000L);
        ClickHouseTimeMath.ScaleTicksPerUnit(3).Should().Be(10_000L);
        ClickHouseTimeMath.ScaleTicksPerUnit(7).Should().Be(1L);

        foreach (int invalidP in new[] { -1, 8, 10 })
        {
            Action scaleAct = () => ClickHouseTimeMath.ScaleTicksPerUnit(invalidP);
            scaleAct.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
        }

        foreach (int invalidDtP in new[] { -1, 10 })
        {
            Action toUtc = () => ClickHouseTimeMath.DateTime64ToUtc(0, invalidDtP);
            toUtc.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
            Action fromUtc = () => ClickHouseTimeMath.UtcToDateTime64(baseUtc, invalidDtP);
            fromUtc.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
        }
    }
}
