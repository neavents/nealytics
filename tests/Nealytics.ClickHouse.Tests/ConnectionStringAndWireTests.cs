using System.IO;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;

namespace Nealytics.ClickHouse.Tests;

public class ConnectionStringAndWireTests
{
    [Fact]
    public void ConnectionStringBuilder_ParsesMultiHostTlsZstdAndAliases()
    {
        ClickHouseConnectionStringBuilder csb = new(
            "Hosts=ch-a.internal,[::1]:9441,ch-b.internal:9442;Database=analytics;User ID=svc;Password=pw;CompressionMethod=Zstd;ZstdCompressionLevel=3;Tls=true;TlsServerName=cluster.example.com;ConnectTimeout=5;CommandTimeout=45;ReadWriteTimeout=15;BufferSize=131072;QuotaKey=q1");

        csb.Database.Should().Be("analytics");
        csb.User.Should().Be("svc");
        csb.Password.Should().Be("pw");
        csb.CompressionMethod.Should().Be(ClickHouseCompressionMethod.Zstd);
        csb.ZstdCompressionLevel.Should().Be(3);
        csb.Tls.Should().BeTrue();
        csb.Port.Should().Be(9440);
        csb.TlsServerName.Should().Be("cluster.example.com");
        csb.ConnectTimeout.Should().Be(TimeSpan.FromSeconds(5));
        csb.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));
        csb.ReadWriteTimeout.Should().Be(TimeSpan.FromSeconds(15));
        csb.BufferSize.Should().Be(131072);
        csb.QuotaKey.Should().Be("q1");

        IReadOnlyList<ClickHouseEndpoint> endpoints = csb.ResolveEndpoints();
        endpoints.Should().Equal(
            new ClickHouseEndpoint("ch-a.internal", 9440),
            new ClickHouseEndpoint("::1", 9441),
            new ClickHouseEndpoint("ch-b.internal", 9442));
    }

    [Theory]
    [InlineData("invalid_segment_without_equals")]
    [InlineData("Port=99999")]
    [InlineData("CompressionMethod=Brotli")]
    [InlineData("Tls=maybe")]
    [InlineData("ConnectTimeout=0")]
    [InlineData("Host=bad:port")]
    public void ConnectionStringBuilder_RejectsInvalidSettings(string cs)
    {
        Action act = () => _ = new ClickHouseConnectionStringBuilder(cs).ResolveEndpoints();
        act.Should().Throw<Exception>();
    }

    [Fact]
    public async Task OpenAsync_FailsOverAcrossMultipleEndpoints_OnMockClickHouseServer()
    {
        using TcpListener closedProbe = new(IPAddress.Loopback, 0);
        closedProbe.Start();
        int deadPort = ((IPEndPoint)closedProbe.LocalEndpoint).Port;
        closedProbe.Stop();

        using TcpListener healthy = new(IPAddress.Loopback, 0);
        healthy.Start();
        int healthyPort = ((IPEndPoint)healthy.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await healthy.AcceptTcpClientAsync();
            using NetworkStream ns = client.GetStream();

            ClickHouseWireReader reader = new(ns, 4096);
            _ = await reader.ReadVarUIntAsync(CancellationToken.None); // Hello
            _ = await reader.ReadStringAsync(CancellationToken.None); // name
            _ = await reader.ReadVarUIntAsync(CancellationToken.None); // major
            _ = await reader.ReadVarUIntAsync(CancellationToken.None); // minor
            _ = await reader.ReadVarUIntAsync(CancellationToken.None); // rev
            _ = await reader.ReadStringAsync(CancellationToken.None); // db
            _ = await reader.ReadStringAsync(CancellationToken.None); // user
            _ = await reader.ReadStringAsync(CancellationToken.None); // pw

            ClickHouseWireWriter writer = new(512);
            writer.WriteVarUInt(ClickHouseServerPacket.Hello);
            writer.WriteString("MockCH");
            writer.WriteVarUInt(25);
            writer.WriteVarUInt(3);
            writer.WriteVarUInt(54469);
            writer.WriteString("UTC");
            writer.WriteString("MockCH");
            writer.WriteVarUInt(14);
            writer.WriteVarUInt(0); // password complexity rules (capped at client rev 54459)
            writer.WriteInt64LE(0); // nonce
            await writer.FlushRawAsync(ns, CancellationToken.None);
            await ns.FlushAsync(CancellationToken.None);

            _ = await reader.ReadStringAsync(CancellationToken.None); // quota addendum
            ulong ping = await reader.ReadVarUIntAsync(CancellationToken.None);
            ping.Should().Be(ClickHouseClientPacket.Ping);

            writer.WriteVarUInt(ClickHouseServerPacket.Pong);
            await writer.FlushRawAsync(ns, CancellationToken.None);
            await ns.FlushAsync(CancellationToken.None);
        });

        await using ClickHouseConnection conn = new(
            $"Host=127.0.0.1:{deadPort},127.0.0.1:{healthyPort};Database=default;User=default;Compress=false;ConnectTimeout=2;");
        await conn.OpenAsync();
        bool pingOk = await conn.TryPingAsync();
        pingOk.Should().BeTrue();
        await serverTask;
    }
}
