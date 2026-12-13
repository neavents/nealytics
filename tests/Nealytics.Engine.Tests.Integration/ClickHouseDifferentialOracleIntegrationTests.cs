using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class ClickHouseDifferentialOracleIntegrationTests
{
    private static async Task<List<JsonDocument>> QueryHttpJsonOracleAsync(string sql, CancellationToken ct)
    {
        ClickHouseConnectionStringBuilder cs = new(ClickHouseTestSupport.ConnectionString);
        string httpPort = Environment.GetEnvironmentVariable("NEALYTICS_TEST_CLICKHOUSE_HTTP_PORT") ?? "8123";
        string baseUrl = $"http://{cs.Host}:{httpPort}/";

        using HttpClient http = new();
        using HttpRequestMessage req = new(HttpMethod.Post, baseUrl)
        {
            Content = new StringContent(sql + " FORMAT JSONEachRow", Encoding.UTF8, "text/plain"),
        };
        if (!string.IsNullOrEmpty(cs.User))
        {
            string creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{cs.User}:{cs.Password}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
        }

        using HttpResponseMessage resp = await http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        resp.IsSuccessStatusCode.Should().BeTrue($"ClickHouse HTTP query failed ({resp.StatusCode}): {body}");

        List<JsonDocument> docs = [];
        foreach (string line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            docs.Add(JsonDocument.Parse(line));
        }
        return docs;
    }

    private static string ReadScalarText(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();

    private static async Task ExecuteNonQueryAsync(ClickHouseConnection conn, string sql)
    {
        await using ClickHouseCommand cmd = conn.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    [Theory]
    [InlineData("Compress=false;")]
    [InlineData("CompressionMethod=Lz4;")]
    [InlineData("CompressionMethod=Zstd;ZstdCompressionLevel=3;")]
    public async Task BinaryInsert1000AdversarialRows_MatchesIndependentHttpJsonOracleAndServerCityHash(string compressionSetting)
    {
        const int rowCount = 1000;
        string db = "ch_oracle_" + Guid.NewGuid().ToString("N")[..10];
        string cs = ClickHouseTestSupport.ConnectionString.TrimEnd(';') + ";" + compressionSetting;
        await ClickHouseTestSupport.ExecuteAsync($"CREATE DATABASE IF NOT EXISTS {db}");

        try
        {
            await using ClickHouseConnection conn = new(cs);
            await conn.OpenAsync();

            await ExecuteNonQueryAsync(conn,
                $"CREATE TABLE {db}.oracle_all_types ("
                + "id UInt32, "
                + "b Bool, "
                + "u8 UInt8, "
                + "i8 Int8, "
                + "u16 UInt16, "
                + "i16 Int16, "
                + "u32 UInt32, "
                + "i32 Int32, "
                + "u64 UInt64, "
                + "i64 Int64, "
                + "i128 Int128, "
                + "u128 UInt128, "
                + "f32 Float32, "
                + "f64 Float64, "
                + "d32 Decimal32(4), "
                + "d64 Decimal64(6), "
                + "d128 Decimal128(10), "
                + "uid UUID, "
                + "ip4 IPv4, "
                + "ip6 IPv6, "
                + "dt Date, "
                + "dt32 Date32, "
                + "ts DateTime('UTC'), "
                + "ts64_3 DateTime64(3, 'UTC'), "
                + "ts64_6 DateTime64(6, 'UTC'), "
                + "ts64_9 DateTime64(9, 'UTC'), "
                + "s String, "
                + "fs FixedString(12), "
                + "e8 Enum8('neg' = -5, 'zero' = 0, 'pos' = 7), "
                + "e16 Enum16('alpha' = -1000, 'beta' = 0, 'gamma' = 2000), "
                + "lc LowCardinality(String), "
                + "nlc LowCardinality(Nullable(String)), "
                + "ni64 Nullable(Int64), "
                + "nip6 Nullable(IPv6), "
                + "arr_i64 Array(Int64), "
                + "arr_lc Array(LowCardinality(String)), "
                + "mp Map(LowCardinality(String), Int64), "
                + "tup Tuple(IPv4, Int128, String)"
                + ") ENGINE = MergeTree ORDER BY id");

            uint[] idCol = new uint[rowCount];
            bool[] bCol = new bool[rowCount];
            byte[] u8Col = new byte[rowCount];
            sbyte[] i8Col = new sbyte[rowCount];
            ushort[] u16Col = new ushort[rowCount];
            short[] i16Col = new short[rowCount];
            uint[] u32Col = new uint[rowCount];
            int[] i32Col = new int[rowCount];
            ulong[] u64Col = new ulong[rowCount];
            long[] i64Col = new long[rowCount];
            Int128[] i128Col = new Int128[rowCount];
            UInt128[] u128Col = new UInt128[rowCount];
            float[] f32Col = new float[rowCount];
            double[] f64Col = new double[rowCount];
            decimal[] d32Col = new decimal[rowCount];
            decimal[] d64Col = new decimal[rowCount];
            decimal[] d128Col = new decimal[rowCount];
            Guid[] uidCol = new Guid[rowCount];
            IPAddress?[] ip4Col = new IPAddress?[rowCount];
            IPAddress?[] ip6Col = new IPAddress?[rowCount];
            DateOnly[] dtCol = new DateOnly[rowCount];
            DateOnly[] dt32Col = new DateOnly[rowCount];
            DateTime[] tsCol = new DateTime[rowCount];
            DateTimeOffset[] ts3Col = new DateTimeOffset[rowCount];
            DateTimeOffset[] ts6Col = new DateTimeOffset[rowCount];
            DateTimeOffset[] ts9Col = new DateTimeOffset[rowCount];
            string[] sCol = new string[rowCount];
            string[] fsCol = new string[rowCount];
            string[] e8Col = new string[rowCount];
            string[] e16Col = new string[rowCount];
            string[] lcCol = new string[rowCount];
            string?[] nlcCol = new string?[rowCount];
            long?[] ni64Col = new long?[rowCount];
            IPAddress?[] nip6Col = new IPAddress?[rowCount];
            long[][] arrI64Col = new long[rowCount][];
            string[][] arrLcCol = new string[rowCount][];
            Dictionary<string, long>[] mpCol = new Dictionary<string, long>[rowCount];
            IPAddress?[] tupIp4Col = new IPAddress?[rowCount];
            Int128[] tupI128Col = new Int128[rowCount];
            string[] tupStrCol = new string[rowCount];

            Random rng = new(20261202);
            string[] e8Labels = ["neg", "zero", "pos"];
            string[] e16Labels = ["alpha", "beta", "gamma"];

            for (int r = 0; r < rowCount; r++)
            {
                idCol[r] = (uint)r;
                if (r == 0)
                {
                    bCol[r] = false;
                    u8Col[r] = 0;
                    i8Col[r] = sbyte.MinValue;
                    u16Col[r] = 0;
                    i16Col[r] = short.MinValue;
                    u32Col[r] = 0u;
                    i32Col[r] = int.MinValue;
                    u64Col[r] = 0UL;
                    i64Col[r] = long.MinValue;
                    i128Col[r] = Int128.MinValue;
                    u128Col[r] = UInt128.Zero;
                    f32Col[r] = -1.5f;
                    f64Col[r] = -1234.5678d;
                    d32Col[r] = -99999.9999m;
                    d64Col[r] = -9876543210.123456m;
                    d128Col[r] = -12345678901234567.8901234567m;
                    uidCol[r] = Guid.Empty;
                    ip4Col[r] = IPAddress.Any;
                    ip6Col[r] = IPAddress.IPv6Any;
                    dtCol[r] = new DateOnly(1970, 1, 1);
                    dt32Col[r] = new DateOnly(1900, 1, 1);
                    tsCol[r] = ClickHouseTimeMath.UnixEpochUtc;
                    ts3Col[r] = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    ts6Col[r] = ts3Col[r];
                    ts9Col[r] = ts3Col[r];
                    sCol[r] = string.Empty;
                    fsCol[r] = string.Empty;
                    e8Col[r] = "neg";
                    e16Col[r] = "alpha";
                    lcCol[r] = string.Empty;
                    nlcCol[r] = null;
                    ni64Col[r] = null;
                    nip6Col[r] = null;
                    arrI64Col[r] = Array.Empty<long>();
                    arrLcCol[r] = Array.Empty<string>();
                    mpCol[r] = new();
                    tupIp4Col[r] = IPAddress.Any;
                    tupI128Col[r] = 0;
                    tupStrCol[r] = string.Empty;
                }
                else if (r == 1)
                {
                    bCol[r] = true;
                    u8Col[r] = byte.MaxValue;
                    i8Col[r] = sbyte.MaxValue;
                    u16Col[r] = ushort.MaxValue;
                    i16Col[r] = short.MaxValue;
                    u32Col[r] = uint.MaxValue;
                    i32Col[r] = int.MaxValue;
                    u64Col[r] = ulong.MaxValue;
                    i64Col[r] = long.MaxValue;
                    i128Col[r] = Int128.MaxValue;
                    u128Col[r] = UInt128.MaxValue;
                    f32Col[r] = 3.25f;
                    f64Col[r] = 987654.3210123d;
                    d32Col[r] = 99999.9999m;
                    d64Col[r] = 9876543210.123456m;
                    d128Col[r] = 12345678901234567.8901234567m;
                    uidCol[r] = Guid.Parse("ffffffff-ffff-4fff-8fff-ffffffffffff");
                    ip4Col[r] = IPAddress.Broadcast;
                    ip6Col[r] = IPAddress.Parse("ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff");
                    dtCol[r] = new DateOnly(2149, 6, 6);
                    dt32Col[r] = new DateOnly(2299, 12, 31);
                    tsCol[r] = new DateTime(2038, 1, 19, 3, 14, 7, DateTimeKind.Utc);
                    ts3Col[r] = new DateTimeOffset(2026, 12, 2, 23, 59, 59, 999, TimeSpan.Zero);
                    ts6Col[r] = ts3Col[r].AddTicks(9990);
                    ts9Col[r] = ts6Col[r].AddTicks(9);
                    sCol[r] = "max-row-\U0001F680-quote'\\-newline\n-tab\t-end";
                    fsCol[r] = "fixed-max-12";
                    e8Col[r] = "pos";
                    e16Col[r] = "gamma";
                    lcCol[r] = "lc-max";
                    nlcCol[r] = "nlc-max";
                    ni64Col[r] = long.MaxValue;
                    nip6Col[r] = IPAddress.Parse("2001:4860:4860::8888");
                    arrI64Col[r] = [long.MinValue, 0L, long.MaxValue];
                    arrLcCol[r] = ["one", "two", "three"];
                    mpCol[r] = new() { ["k_max"] = long.MaxValue, ["k_zero"] = 0L };
                    tupIp4Col[r] = IPAddress.Parse("1.2.3.4");
                    tupI128Col[r] = Int128.MaxValue;
                    tupStrCol[r] = "tuple-max";
                }
                else
                {
                    bCol[r] = (r & 1) == 0;
                    u8Col[r] = (byte)rng.Next(0, 256);
                    i8Col[r] = (sbyte)rng.Next(-128, 128);
                    u16Col[r] = (ushort)rng.Next(0, 65536);
                    i16Col[r] = (short)rng.Next(short.MinValue, short.MaxValue + 1);
                    u32Col[r] = (uint)rng.NextInt64(0, (long)uint.MaxValue + 1);
                    i32Col[r] = unchecked((int)u32Col[r]);
                    u64Col[r] = ((ulong)(uint)rng.Next() << 32) | (uint)rng.Next();
                    i64Col[r] = unchecked((long)u64Col[r]);
                    i128Col[r] = new Int128((ulong)rng.NextInt64(), (ulong)rng.NextInt64());
                    u128Col[r] = new UInt128((ulong)rng.NextInt64(), (ulong)rng.NextInt64());
                    f32Col[r] = (rng.Next(-5000, 5000)) / 8.0f;
                    f64Col[r] = (rng.Next(-500000, 500000)) / 16.0d;
                    d32Col[r] = Math.Round((decimal)rng.Next(-50000, 50000) + rng.Next(0, 10000) / 10000m, 4);
                    d64Col[r] = Math.Round((decimal)rng.Next(-500000, 500000) + rng.Next(0, 1000000) / 1000000m, 6);
                    d128Col[r] = Math.Round((decimal)i64Col[r] / 10000m, 10);
                    uidCol[r] = Guid.Parse($"00112233-4455-6677-8899-{r:X12}");
                    ip4Col[r] = IPAddress.Parse($"10.{(r >> 8) & 0xFF}.{r & 0xFF}.{(r * 7) & 0xFF}");
                    ip6Col[r] = IPAddress.Parse($"2001:db8:{r:x}::{(r * 13) & 0xFFFF:x}");
                    dtCol[r] = new DateOnly(1970, 1, 1).AddDays(r * 29);
                    dt32Col[r] = new DateOnly(1900, 1, 1).AddDays(r * 100);
                    tsCol[r] = ClickHouseTimeMath.UnixEpochUtc.AddSeconds(1_700_000_000L + r * 61);
                    ts3Col[r] = new DateTimeOffset(tsCol[r].AddMilliseconds(r % 1000), TimeSpan.Zero);
                    ts6Col[r] = new DateTimeOffset(ts3Col[r].UtcDateTime.AddTicks((r % 999) * 10L), TimeSpan.Zero);
                    ts9Col[r] = new DateTimeOffset(ts6Col[r].UtcDateTime.AddTicks(r % 10), TimeSpan.Zero);
                    sCol[r] = $"row-{r}-{(r % 4 == 0 ? "utf8-\u00e9-\U0001F30D" : "ascii")}";
                    fsCol[r] = $"fs-{r:D5}";
                    e8Col[r] = e8Labels[r % e8Labels.Length];
                    e16Col[r] = e16Labels[r % e16Labels.Length];
                    lcCol[r] = $"tenant-{r % 11}";
                    nlcCol[r] = r % 5 == 0 ? null : $"nlc-{r % 7}";
                    ni64Col[r] = r % 3 == 0 ? null : r * -101L;
                    nip6Col[r] = r % 4 == 0 ? null : IPAddress.Parse($"fd00::{r:x}");
                    arrI64Col[r] = r % 6 == 0 ? Array.Empty<long>() : new[] { r * 10L, -r };
                    arrLcCol[r] = r % 7 == 0 ? Array.Empty<string>() : new[] { $"a-{r % 5}", $"b-{r % 3}" };
                    mpCol[r] = r % 5 == 0 ? new() : new() { [$"k{r % 6}"] = r * 17L };
                    tupIp4Col[r] = ip4Col[r];
                    tupI128Col[r] = (Int128)r * 1_000_000_000_000L - 5;
                    tupStrCol[r] = $"t-{r}";
                }
            }

            await using (ClickHouseColumnWriter writer = await conn.CreateColumnWriterAsync(
                $"INSERT INTO {db}.oracle_all_types VALUES", CancellationToken.None))
            {
                Dictionary<string, IClickHouseColumnSource> sources = new()
                {
                    ["id"] = ClickHouseColumnSources.UInt32("id", idCol),
                    ["b"] = ClickHouseColumnSources.Boolean("b", bCol),
                    ["u8"] = ClickHouseColumnSources.UInt8("u8", u8Col),
                    ["i8"] = ClickHouseColumnSources.Int8("i8", i8Col),
                    ["u16"] = ClickHouseColumnSources.UInt16("u16", u16Col),
                    ["i16"] = ClickHouseColumnSources.Int16("i16", i16Col),
                    ["u32"] = ClickHouseColumnSources.UInt32("u32", u32Col),
                    ["i32"] = ClickHouseColumnSources.Int32("i32", i32Col),
                    ["u64"] = ClickHouseColumnSources.UInt64("u64", u64Col),
                    ["i64"] = ClickHouseColumnSources.Int64("i64", i64Col),
                    ["i128"] = ClickHouseColumnSources.Int128("i128", i128Col),
                    ["u128"] = ClickHouseColumnSources.UInt128("u128", u128Col),
                    ["f32"] = ClickHouseColumnSources.Float32("f32", f32Col),
                    ["f64"] = ClickHouseColumnSources.Float64("f64", f64Col),
                    ["d32"] = ClickHouseColumnSources.Decimal("d32", d32Col),
                    ["d64"] = ClickHouseColumnSources.Decimal("d64", d64Col),
                    ["d128"] = ClickHouseColumnSources.Decimal("d128", d128Col),
                    ["uid"] = ClickHouseColumnSources.Uuid("uid", uidCol),
                    ["ip4"] = ClickHouseColumnSources.IpAddress("ip4", ip4Col),
                    ["ip6"] = ClickHouseColumnSources.IpAddress("ip6", ip6Col),
                    ["dt"] = ClickHouseColumnSources.DateOnly("dt", dtCol),
                    ["dt32"] = ClickHouseColumnSources.DateOnly("dt32", dt32Col),
                    ["ts"] = ClickHouseColumnSources.DateTime("ts", tsCol),
                    ["ts64_3"] = ClickHouseColumnSources.DateTimeOffset("ts64_3", ts3Col),
                    ["ts64_6"] = ClickHouseColumnSources.DateTimeOffset("ts64_6", ts6Col),
                    ["ts64_9"] = ClickHouseColumnSources.DateTimeOffset("ts64_9", ts9Col),
                    ["s"] = ClickHouseColumnSources.String("s", sCol),
                    ["fs"] = ClickHouseColumnSources.String("fs", fsCol),
                    ["e8"] = ClickHouseColumnSources.String("e8", e8Col),
                    ["e16"] = ClickHouseColumnSources.String("e16", e16Col),
                    ["lc"] = ClickHouseColumnSources.String("lc", lcCol),
                    ["nlc"] = ClickHouseColumnSources.NullableString("nlc", nlcCol),
                    ["ni64"] = ClickHouseColumnSources.NullableInt64("ni64", ni64Col),
                    ["nip6"] = ClickHouseColumnSources.IpAddress("nip6", nip6Col),
                    ["arr_i64"] = ClickHouseColumnSources.Array("arr_i64", arrI64Col, ClickHouseColumnSources.Int64),
                    ["arr_lc"] = ClickHouseColumnSources.Array("arr_lc", arrLcCol, ClickHouseColumnSources.String),
                    ["mp"] = ClickHouseColumnSources.Map("mp", mpCol, ClickHouseColumnSources.String, ClickHouseColumnSources.Int64),
                    ["tup"] = ClickHouseColumnSources.Tuple(
                        "tup",
                        ClickHouseColumnSources.IpAddress("f0", tupIp4Col),
                        ClickHouseColumnSources.Int128("f1", tupI128Col),
                        ClickHouseColumnSources.String("f2", tupStrCol)),
                };

                await writer.WriteColumnsAsync(sources, rowCount, CancellationToken.None);
                await writer.EndWriteAsync(CancellationToken.None);
            }

            List<JsonDocument> aggDocs = await QueryHttpJsonOracleAsync(
                $"SELECT count() AS cnt, groupBitXor(cityHash64(id, b, u8, i8, u16, i16, u32, i32, u64, i64, i128, u128, d32, d64, d128, uid, ip4, ip6, dt, dt32, ts, ts64_3, ts64_6, ts64_9, s, fs, e8, e16, lc)) AS hash FROM {db}.oracle_all_types",
                CancellationToken.None);
            try
            {
                aggDocs.Should().HaveCount(1);
                aggDocs[0].RootElement.GetProperty("cnt").Should().NotBeNull();
                ReadScalarText(aggDocs[0].RootElement.GetProperty("cnt")).Should().Be("1000");
                ulong.Parse(ReadScalarText(aggDocs[0].RootElement.GetProperty("hash")), CultureInfo.InvariantCulture).Should().NotBe(0UL);
            }
            finally
            {
                foreach (JsonDocument d in aggDocs) d.Dispose();
            }

            List<JsonDocument> httpRows = await QueryHttpJsonOracleAsync(
                $"SELECT * FROM {db}.oracle_all_types ORDER BY id",
                CancellationToken.None);
            try
            {
                httpRows.Should().HaveCount(rowCount);
                for (int r = 0; r < rowCount; r++)
                {
                    JsonElement j = httpRows[r].RootElement;
                    j.GetProperty("id").GetUInt32().Should().Be(idCol[r]);
                    j.GetProperty("b").GetBoolean().Should().Be(bCol[r]);
                    j.GetProperty("u8").GetByte().Should().Be(u8Col[r]);
                    j.GetProperty("i8").GetSByte().Should().Be(i8Col[r]);
                    j.GetProperty("u16").GetUInt16().Should().Be(u16Col[r]);
                    j.GetProperty("i16").GetInt16().Should().Be(i16Col[r]);
                    j.GetProperty("u32").GetUInt32().Should().Be(u32Col[r]);
                    j.GetProperty("i32").GetInt32().Should().Be(i32Col[r]);
                    ulong.Parse(ReadScalarText(j.GetProperty("u64")), CultureInfo.InvariantCulture).Should().Be(u64Col[r]);
                    long.Parse(ReadScalarText(j.GetProperty("i64")), CultureInfo.InvariantCulture).Should().Be(i64Col[r]);
                    Int128.Parse(ReadScalarText(j.GetProperty("i128")), CultureInfo.InvariantCulture).Should().Be(i128Col[r]);
                    UInt128.Parse(ReadScalarText(j.GetProperty("u128")), CultureInfo.InvariantCulture).Should().Be(u128Col[r]);
                    j.GetProperty("f32").GetSingle().Should().Be(f32Col[r]);
                    j.GetProperty("f64").GetDouble().Should().Be(f64Col[r]);
                    decimal.Parse(ReadScalarText(j.GetProperty("d32")), CultureInfo.InvariantCulture).Should().Be(d32Col[r]);
                    decimal.Parse(ReadScalarText(j.GetProperty("d64")), CultureInfo.InvariantCulture).Should().Be(d64Col[r]);
                    decimal.Parse(ReadScalarText(j.GetProperty("d128")), CultureInfo.InvariantCulture).Should().Be(d128Col[r]);
                    Guid.Parse(j.GetProperty("uid").GetString()!).Should().Be(uidCol[r]);
                    IPAddress.Parse(j.GetProperty("ip4").GetString()!).Should().Be(ip4Col[r]);
                    IPAddress.Parse(j.GetProperty("ip6").GetString()!).Should().Be(ip6Col[r]);
                    DateOnly.Parse(j.GetProperty("dt").GetString()!, CultureInfo.InvariantCulture).Should().Be(dtCol[r]);
                    DateOnly.Parse(j.GetProperty("dt32").GetString()!, CultureInfo.InvariantCulture).Should().Be(dt32Col[r]);
                    j.GetProperty("s").GetString().Should().Be(sCol[r]);
                    j.GetProperty("fs").GetString()!.TrimEnd('\0').Should().Be(fsCol[r]);
                    j.GetProperty("e8").GetString().Should().Be(e8Col[r]);
                    j.GetProperty("e16").GetString().Should().Be(e16Col[r]);
                    j.GetProperty("lc").GetString().Should().Be(lcCol[r]);

                    if (nlcCol[r] is null) j.GetProperty("nlc").ValueKind.Should().Be(JsonValueKind.Null);
                    else j.GetProperty("nlc").GetString().Should().Be(nlcCol[r]);

                    if (ni64Col[r] is null) j.GetProperty("ni64").ValueKind.Should().Be(JsonValueKind.Null);
                    else long.Parse(ReadScalarText(j.GetProperty("ni64")), CultureInfo.InvariantCulture).Should().Be(ni64Col[r]!.Value);

                    if (nip6Col[r] is null) j.GetProperty("nip6").ValueKind.Should().Be(JsonValueKind.Null);
                    else IPAddress.Parse(j.GetProperty("nip6").GetString()!).Should().Be(nip6Col[r]);
                }
            }
            finally
            {
                foreach (JsonDocument d in httpRows) d.Dispose();
            }

            await using ClickHouseCommand readCmd = conn.CreateCommand($"SELECT * FROM {db}.oracle_all_types ORDER BY id");
            await using ClickHouseDataReader reader = await readCmd.ExecuteReaderAsync();
            int readIndex = 0;
            while (await reader.ReadAsync())
            {
                int r = readIndex;
                reader.GetFieldValue<uint>(0).Should().Be(idCol[r]);
                reader.GetBoolean(1).Should().Be(bCol[r]);
                reader.GetByte(2).Should().Be(u8Col[r]);
                reader.GetFieldValue<sbyte>(3).Should().Be(i8Col[r]);
                reader.GetFieldValue<ushort>(4).Should().Be(u16Col[r]);
                reader.GetInt16(5).Should().Be(i16Col[r]);
                reader.GetFieldValue<uint>(6).Should().Be(u32Col[r]);
                reader.GetInt32(7).Should().Be(i32Col[r]);
                reader.GetFieldValue<ulong>(8).Should().Be(u64Col[r]);
                reader.GetInt64(9).Should().Be(i64Col[r]);
                reader.GetInt128(10).Should().Be(i128Col[r]);
                reader.GetUInt128(11).Should().Be(u128Col[r]);
                reader.GetFloat(12).Should().Be(f32Col[r]);
                reader.GetDouble(13).Should().Be(f64Col[r]);
                reader.GetDecimal(14).Should().Be(d32Col[r]);
                reader.GetDecimal(15).Should().Be(d64Col[r]);
                reader.GetDecimal(16).Should().Be(d128Col[r]);
                reader.GetGuid(17).Should().Be(uidCol[r]);
                reader.GetIpAddress(18).Should().Be(ip4Col[r]);
                reader.GetIpAddress(19).Should().Be(ip6Col[r]);
                reader.GetDateOnly(20).Should().Be(dtCol[r]);
                reader.GetDateOnly(21).Should().Be(dt32Col[r]);
                reader.GetDateTime(22).Should().Be(tsCol[r]);
                reader.GetDateTimeOffset(23).Should().Be(ts3Col[r]);
                reader.GetDateTimeOffset(24).Should().Be(ts6Col[r]);
                reader.GetDateTimeOffset(25).Should().Be(ts9Col[r]);
                reader.GetString(26).Should().Be(sCol[r]);
                reader.GetString(27).Should().Be(fsCol[r]);
                reader.GetString(28).Should().Be(e8Col[r]);
                reader.GetString(29).Should().Be(e16Col[r]);
                reader.GetString(30).Should().Be(lcCol[r]);

                if (nlcCol[r] is null) reader.IsDBNull(31).Should().BeTrue();
                else reader.GetString(31).Should().Be(nlcCol[r]);

                if (ni64Col[r] is null) reader.IsDBNull(32).Should().BeTrue();
                else reader.GetInt64(32).Should().Be(ni64Col[r]!.Value);

                if (nip6Col[r] is null) reader.IsDBNull(33).Should().BeTrue();
                else reader.GetIpAddress(33).Should().Be(nip6Col[r]);

                reader.GetFieldValue<long[]>(34).Should().Equal(arrI64Col[r]);
                object[] lcArr = (object[])reader.GetValue(35);
                lcArr.Should().Equal(arrLcCol[r]);

                object[] mpPairs = (object[])reader.GetValue(36);
                mpPairs.Length.Should().Be(mpCol[r].Count);

                object[] tup = (object[])reader.GetValue(37);
                tup[0].Should().Be(tupIp4Col[r]);
                tup[1].Should().Be(tupI128Col[r]);
                tup[2].Should().Be(tupStrCol[r]);

                readIndex++;
            }
            readIndex.Should().Be(rowCount);
        }
        finally
        {
            await ClickHouseTestSupport.ExecuteAsync($"DROP DATABASE IF EXISTS {db}");
        }
    }

    [Fact]
    public async Task LiveSparseExtendedTypes_IPv4_IPv6_Int128_UInt128_Date32_Enum8_RoundtripSparseSerialization()
    {
        string db = "ch_oracle_sp_" + Guid.NewGuid().ToString("N")[..10];
        await ClickHouseTestSupport.ExecuteAsync($"CREATE DATABASE IF NOT EXISTS {db}");

        try
        {
            await using ClickHouseConnection conn = new(ClickHouseTestSupport.ConnectionString);
            await conn.OpenAsync();

            await ExecuteNonQueryAsync(conn,
                $"CREATE TABLE {db}.sparse_oss ("
                + "id UInt64, "
                + "ip4 IPv4, "
                + "ip6 IPv6, "
                + "i128 Int128, "
                + "u128 UInt128, "
                + "d32 Date32, "
                + "e8 Enum8('zero' = 0, 'rare' = 42), "
                + "tup Tuple(IPv4, UInt128, String)"
                + ") ENGINE = MergeTree ORDER BY id "
                + "SETTINGS ratio_of_defaults_for_sparse_serialization = 0.001, min_bytes_for_wide_part = 0, min_rows_for_wide_part = 0");

            await ExecuteNonQueryAsync(conn,
                $"INSERT INTO {db}.sparse_oss SELECT "
                + "number, "
                + "if(number = 77, toIPv4('10.20.30.40'), toIPv4('0.0.0.0')), "
                + "if(number = 88, toIPv6('2001:db8::99'), toIPv6('::')), "
                + "if(number = 99, toInt128('-12345678901234567890123456789'), toInt128(0)), "
                + "if(number = 111, toUInt128('98765432109876543210987654321'), toUInt128(0)), "
                + "if(number = 222, toDate32('1905-06-07'), toDate32(0)), "
                + "if(number = 333, 'rare', 'zero'), "
                + "tuple(if(number = 444, toIPv4('8.8.8.8'), toIPv4('0.0.0.0')), if(number = 445, toUInt128(777), toUInt128(0)), if(number = 446, 'hit', '')) "
                + "FROM numbers(5000)");

            await using (ClickHouseCommand kindCmd = conn.CreateCommand(
                $"SELECT serialization_kind FROM system.parts_columns WHERE database = '{db}' AND table = 'sparse_oss' AND active AND column = 'ip4' LIMIT 1"))
            {
                (await kindCmd.ExecuteScalarAsync() as string).Should().Be("Sparse");
            }

            await using ClickHouseCommand readCmd = conn.CreateCommand(
                $"SELECT id, ip4, ip6, i128, u128, d32, e8, tup FROM {db}.sparse_oss ORDER BY id");
            await using ClickHouseDataReader reader = await readCmd.ExecuteReaderAsync();

            int rows = 0;
            while (await reader.ReadAsync())
            {
                ulong id = reader.GetFieldValue<ulong>(0);
                reader.GetIpAddress(1).Should().Be(id == 77 ? IPAddress.Parse("10.20.30.40") : IPAddress.Any);
                reader.GetIpAddress(2).Should().Be(id == 88 ? IPAddress.Parse("2001:db8::99") : IPAddress.IPv6Any);
                reader.GetInt128(3).Should().Be(id == 99 ? Int128.Parse("-12345678901234567890123456789", CultureInfo.InvariantCulture) : 0);
                reader.GetUInt128(4).Should().Be(id == 111 ? UInt128.Parse("98765432109876543210987654321", CultureInfo.InvariantCulture) : UInt128.Zero);
                reader.GetDateOnly(5).Should().Be(id == 222 ? new DateOnly(1905, 6, 7) : new DateOnly(1970, 1, 1));
                reader.GetString(6).Should().Be(id == 333 ? "rare" : "zero");

                object[] tup = (object[])reader.GetValue(7);
                tup[0].Should().Be(id == 444 ? IPAddress.Parse("8.8.8.8") : IPAddress.Any);
                tup[1].Should().Be(id == 445 ? (UInt128)777 : UInt128.Zero);
                tup[2].Should().Be(id == 446 ? "hit" : string.Empty);
                rows++;
            }
            rows.Should().Be(5000);
        }
        finally
        {
            await ClickHouseTestSupport.ExecuteAsync($"DROP DATABASE IF EXISTS {db}");
        }
    }

    [Fact]
    public async Task LiveQueryParameters_IPv4_IPv6_Int128_UInt128_DateOnly_RoundtripOnLiveClickHouse()
    {
        await using ClickHouseConnection conn = new(ClickHouseTestSupport.ConnectionString);
        await conn.OpenAsync();

        await using ClickHouseCommand cmd = conn.CreateCommand(
            "SELECT {p4:IPv4}, {p6:IPv6}, {pi:Int128}, {pu:UInt128}, {pd:Date32}");
        cmd.Parameters.AddWithValue("p4", IPAddress.Parse("192.168.42.9"));
        cmd.Parameters.AddWithValue("p6", IPAddress.Parse("2001:db8::cafe"));
        cmd.Parameters.AddWithValue("pi", Int128.MinValue + 5);
        cmd.Parameters.AddWithValue("pu", UInt128.MaxValue - 5);
        cmd.Parameters.AddWithValue("pd", new DateOnly(1918, 11, 11));

        await using ClickHouseDataReader reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetIpAddress(0).Should().Be(IPAddress.Parse("192.168.42.9"));
        reader.GetIpAddress(1).Should().Be(IPAddress.Parse("2001:db8::cafe"));
        reader.GetInt128(2).Should().Be(Int128.MinValue + 5);
        reader.GetUInt128(3).Should().Be(UInt128.MaxValue - 5);
        reader.GetDateOnly(4).Should().Be(new DateOnly(1918, 11, 11));
    }
}
