using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Types;
using Nealytics.Engine.Infrastructure.Storage;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class NealyticsClickHouseClientIntegrationTests
{
    [Theory]
    [InlineData("Compress=false;")]
    [InlineData("CompressionMethod=Lz4;")]
    [InlineData("CompressionMethod=Zstd;ZstdCompressionLevel=1;")]
    public async Task AllCompressionModes_RoundtripColumnarInsertParameterizedReadAndErrorReuse(string compressionSetting)
    {
        string cs = ClickHouseTestSupport.ConnectionString.TrimEnd(';') + ";" + compressionSetting;
        string db = "ch_wire_" + Guid.NewGuid().ToString("N")[..8];
        string table = $"{db}.wire_test";

        await ClickHouseTestSupport.ExecuteAsync($"CREATE DATABASE IF NOT EXISTS {db}");
        await ClickHouseTestSupport.ExecuteAsync(
            $"CREATE TABLE {table} ("
            + "id UUID, "
            + "label LowCardinality(String), "
            + "opt LowCardinality(Nullable(String)), "
            + "cnt UInt32, "
            + "amount Decimal(18, 2), "
            + "ts DateTime64(3, 'UTC')"
            + ") ENGINE = Memory");

        try
        {
            await using ClickHouseConnection conn = new(cs);
            await conn.OpenAsync();

            Guid id1 = Guid.NewGuid();
            Guid id2 = Guid.NewGuid();
            DateTimeOffset ts1 = new(2026, 10, 22, 10, 0, 0, TimeSpan.Zero);
            DateTimeOffset ts2 = new(2026, 10, 22, 10, 5, 0, 250, TimeSpan.Zero);

            Dictionary<string, IClickHouseColumnSource> cols = new(StringComparer.Ordinal)
            {
                ["id"] = ClickHouseColumnSources.Uuid("id", new[] { id1, id2 }),
                ["label"] = ClickHouseColumnSources.String("label", new[] { "alpha", "beta" }),
                ["opt"] = ClickHouseColumnSources.NullableString("opt", new string?[] { "present", null }),
                ["cnt"] = ClickHouseColumnSources.UInt32("cnt", new uint[] { 10, 20 }),
                ["amount"] = ClickHouseColumnSources.NullableDecimal("amount", new decimal?[] { 12.34m, null }),
                ["ts"] = ClickHouseColumnSources.DateTimeOffset("ts", new[] { ts1, ts2 }),
            };

            // Nullable(Decimal) vs non-nullable column: insert into Memory table with non-nullable Decimal works when non-null:
            cols["amount"] = ClickHouseColumnSources.NullableDecimal("amount", new decimal?[] { 12.34m, 56.78m });

            await using (ClickHouseColumnWriter writer = await conn.CreateColumnWriterAsync(
                $"INSERT INTO {table} (id, label, opt, cnt, amount, ts) VALUES", CancellationToken.None))
            {
                await writer.WriteColumnsAsync(cols, 2, CancellationToken.None);
                await writer.EndWriteAsync(CancellationToken.None);
            }

            await using ClickHouseCommand readCmd = conn.CreateCommand(
                $"SELECT id, label, opt, cnt, amount, ts FROM {table} WHERE ts >= {{from:DateTime64(3, 'UTC')}} ORDER BY cnt ASC LIMIT {{limit:Int32}} OFFSET {{offset:Int32}}");
            readCmd.Parameters.AddWithValue("from", ts1.UtcDateTime);
            readCmd.Parameters.AddWithValue("limit", 1);
            readCmd.Parameters.AddWithValue("offset", 1);

            await using ClickHouseDataReader reader = await readCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(id2, reader.GetGuid(0));
            Assert.Equal("beta", reader.GetString(1));
            Assert.True(reader.IsDBNull(2));
            Assert.Equal(20U, Convert.ToUInt32(reader.GetValue(3)));
            Assert.Equal(56.78m, reader.GetDecimal(4));
            Assert.False(await reader.ReadAsync());

            await Assert.ThrowsAsync<ClickHouseServerException>(async () =>
            {
                await using ClickHouseCommand badCmd = conn.CreateCommand("SELECT * FROM nealytics_core.nonexistent_xyz_table");
                _ = await badCmd.ExecuteScalarAsync();
            });

            Assert.True(await conn.TryPingAsync());
        }
        finally
        {
            await ClickHouseTestSupport.ExecuteAsync($"DROP DATABASE IF EXISTS {db}");
        }
    }

    [Fact]
    public async Task ComplexReadTypes_ArrayTupleMapFixedStringEnum_DecodeAccurately()
    {
        await using ClickHouseConnection conn = new(ClickHouseTestSupport.ConnectionString);
        await conn.OpenAsync();
        await using ClickHouseCommand cmd = conn.CreateCommand(
            "SELECT ['x', 'y'], (42, 'pair'), map('k', 99), toFixedString('hi', 4), CAST('b', 'Enum8(\\'a\\' = 1, \\'b\\' = 2)')");
        await using ClickHouseDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(new object[] { "x", "y" }, (object?[])reader.GetValue(0));
        object?[] tuple = (object?[])reader.GetValue(1);
        Assert.Equal((byte)42, Convert.ToByte(tuple[0]));
        Assert.Equal("pair", tuple[1]);
        object?[] mapPairs = (object?[])reader.GetValue(2);
        object?[] firstEntry = (object?[])mapPairs[0]!;
        Assert.Equal("k", firstEntry[0]);
        Assert.Equal(99, Convert.ToInt32(firstEntry[1]));
        Assert.Equal("hi", reader.GetString(3).TrimEnd('\0'));
        Assert.Equal("b", reader.GetString(4));
    }

    [Fact]
    public async Task MultiEndpointFailover_ConnectsToHealthyClickHouseServerAfterRefusedEndpoint()
    {
        using TcpListener closedProbe = new(IPAddress.Loopback, 0);
        closedProbe.Start();
        int deadPort = ((IPEndPoint)closedProbe.LocalEndpoint).Port;
        closedProbe.Stop();

        ClickHouseConnectionStringBuilder parsed = new(ClickHouseTestSupport.ConnectionString);
        parsed.Host = $"127.0.0.1:{deadPort},{parsed.Host}:{parsed.Port}";
        await using ClickHouseConnection conn = new(parsed.ConnectionString);
        await conn.OpenAsync();
        await using ClickHouseCommand cmd = conn.CreateCommand("SELECT 1");
        Assert.Equal((byte)1, Convert.ToByte(await cmd.ExecuteScalarAsync()));
    }

    [Theory]
    [InlineData(115, true)]
    [InlineData(452, true)]
    [InlineData(48, true)]
    [InlineData(60, false)]
    [InlineData(57, false)]
    public void ClusterAndCloudNonReplicatedSettingErrorCodes_AreToleratedOnlyWhenExpected(int code, bool expected)
    {
        ClickHouseServerException ex = new(code, "ERR", "msg", string.Empty, "ALTER TABLE ...");
        ClickHouseSchemaMigrator.IsUnsupportedNonReplicatedSetting(ex).Should().Be(expected);
    }
}
