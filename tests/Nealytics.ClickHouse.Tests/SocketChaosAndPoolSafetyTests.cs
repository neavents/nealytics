using System;
using System.Collections.Generic;
using System.Data;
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

public sealed class SocketChaosAndPoolSafetyTests
{
    public enum FaultKind
    {
        TcpFin,
        TcpRstLinger0,
    }

    public enum FaultPhase
    {
        BeforeHello,
        MidHello,
        AfterHelloBeforeQuery,
        MidSelectProfileInfo,
        BeforeSelectCompressedHeader,
        MidSelectCompressedHeader,
        MidSelectCompressedPayload,
        MidSelectEarlyDisposeDrain,
        BeforeInsertSchema,
        MidInsertSchema,
        BeforeEndWriteAck,
        MidPingPong,
    }

    public static IEnumerable<object[]> SocketFaultCases()
    {
        FaultPhase[] phases = Enum.GetValues<FaultPhase>();
        FaultKind[] kinds = [FaultKind.TcpFin, FaultKind.TcpRstLinger0];
        string[] compressions = ["Compress=false;", "CompressionMethod=Lz4;", "CompressionMethod=Zstd;"];

        foreach (FaultPhase phase in phases)
        {
            foreach (FaultKind kind in kinds)
            {
                foreach (string comp in compressions)
                {
                    yield return [phase, kind, comp];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(SocketFaultCases))]
    public async Task SocketFaultInjection_ThrowsClickHouseExceptionAndRecoversOnReconnect(
        FaultPhase phase,
        FaultKind kind,
        string compressionSetting)
    {
        int connectionAttempt = 0;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        bool compressed = !compressionSetting.Contains("Compress=false", StringComparison.Ordinal);

        Task serverLoop = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch
                {
                    return;
                }

                int attempt = Interlocked.Increment(ref connectionAttempt);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            await HandleFaultOrHealthySessionAsync(client, attempt == 1 ? phase : null, kind, compressed);
                        }
                        catch
                        {
                        }
                    }
                });

                if (attempt >= 2)
                {
                    return;
                }
            }
        });

        try
        {
            await using ClickHouseConnection conn = new(
                $"Host=127.0.0.1;Port={port};{compressionSetting}ConnectTimeout=5;CommandTimeout=5;ReadWriteTimeout=5;");

            Func<Task> action = async () =>
            {
                await conn.OpenAsync();

                if (phase == FaultPhase.MidPingPong)
                {
                    bool pingOk = await conn.TryPingAsync();
                    pingOk.Should().BeFalse();
                    return;
                }

                if (phase is FaultPhase.BeforeInsertSchema or FaultPhase.MidInsertSchema or FaultPhase.BeforeEndWriteAck)
                {
                    await using ClickHouseColumnWriter writer = await conn.CreateColumnWriterAsync("INSERT INTO t (x) VALUES");
                    await writer.WriteTableAsync([new[] { 42 }], 1);
                    await writer.EndWriteAsync();
                    return;
                }

                await using ClickHouseCommand cmd = conn.CreateCommand("SELECT x FROM t");
                await using ClickHouseDataReader reader = await cmd.ExecuteReaderAsync();
                if (phase == FaultPhase.MidSelectEarlyDisposeDrain)
                {
                    (await reader.ReadAsync()).Should().BeTrue();
                    return;
                }
                while (await reader.ReadAsync())
                {
                }
            };

            if (phase is FaultPhase.MidSelectEarlyDisposeDrain or FaultPhase.MidPingPong)
            {
                await action();
                if (phase == FaultPhase.MidSelectEarlyDisposeDrain)
                {
                    conn.State.Should().Be(ConnectionState.Broken);
                    await conn.OpenAsync();
                }
                else
                {
                    await conn.CloseAsync();
                    await conn.OpenAsync();
                }
            }
            else
            {
                Exception ex = (await action.Should().ThrowAsync<Exception>()).Which;
                ex.Should().Match<Exception>(e => e is ClickHouseException || e is IOException || e is SocketException);
                if (phase is not FaultPhase.BeforeHello and not FaultPhase.MidHello)
                {
                    conn.State.Should().Be(ConnectionState.Broken);
                }
                await conn.OpenAsync();
            }

            conn.State.Should().Be(ConnectionState.Open);
            (await conn.TryPingAsync()).Should().BeTrue();
        }
        finally
        {
            listener.Stop();
            try
            {
                await serverLoop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task CancellationAndCommandTimeout_MarkSessionBrokenAndAllowCleanReconnect()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int acceptCount = 0;

        Task serverLoop = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch
                {
                    return;
                }
                int attempt = Interlocked.Increment(ref acceptCount);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            NetworkStream stream = client.GetStream();
                            using ClickHouseWireReader r = new(stream, 8192);
                            using ClickHouseWireWriter w = new(8192);
                            ulong rev = await ServerHandshakeAsync(r, w, stream);

                            if (attempt == 1)
                            {
                                await ReadQueryAsync(r, rev, compressed: false);
                                await Task.Delay(5_000);
                            }
                            else
                            {
                                ulong pkt = await r.ReadVarUIntAsync(CancellationToken.None);
                                pkt.Should().Be(ClickHouseClientPacket.Ping);
                                w.WriteVarUInt(ClickHouseServerPacket.Pong);
                                await w.FlushRawAsync(stream, CancellationToken.None);
                            }
                        }
                        catch
                        {
                        }
                    }
                });
                if (attempt >= 2)
                {
                    return;
                }
            }
        });

        try
        {
            await using ClickHouseConnection conn = new($"Host=127.0.0.1;Port={port};Compress=false;CommandTimeout=1;");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                using CancellationTokenSource preCanceled = new();
                preCanceled.Cancel();
                await conn.OpenAsync(preCanceled.Token);
            });

            await conn.OpenAsync();
            await using (ClickHouseCommand cmd = conn.CreateCommand("SELECT sleep(5)"))
            {
                cmd.CommandTimeout = 1;
                Func<Task> act = async () => await cmd.ExecuteReaderAsync();
                await act.Should().ThrowAsync<OperationCanceledException>();
            }
            conn.State.Should().Be(ConnectionState.Broken);

            await conn.OpenAsync();
            (await conn.TryPingAsync()).Should().BeTrue();
        }
        finally
        {
            listener.Stop();
            try
            {
                await serverLoop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task FiftyTurnPersistentSession_AlternatesFullSelectEarlyDrainExceptionsParamsPingAndBinaryInsertsWithoutDesync()
    {
        const int totalTurns = 50;
        int acceptCount = 0;
        int completedServerTurns = 0;

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            Interlocked.Increment(ref acceptCount);
            await using NetworkStream stream = client.GetStream();
            using ClickHouseWireReader r = new(stream, 16 * 1024);
            using ClickHouseWireWriter w = new(16 * 1024);

            ulong rev = await ServerHandshakeAsync(r, w, stream);

            for (int turn = 0; turn < totalTurns; turn++)
            {
                int kind = turn % 5;
                if (kind == 3)
                {
                    await ReadQueryAsync(r, rev, compressed: true);
                    w.WriteVarUInt(ClickHouseServerPacket.Data);
                    w.WriteString(string.Empty);
                    WriteSingleIntBlock(w, "res", [turn * 100], rev, compressed: true, stream);
                    w.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
                    await w.FlushRawAsync(stream, CancellationToken.None);

                    ulong ping = await r.ReadVarUIntAsync(CancellationToken.None);
                    ping.Should().Be(ClickHouseClientPacket.Ping);
                    w.WriteVarUInt(ClickHouseServerPacket.Pong);
                    await w.FlushRawAsync(stream, CancellationToken.None);
                }
                else if (kind == 2)
                {
                    await ReadQueryAsync(r, rev, compressed: true);
                    w.WriteVarUInt(ClickHouseServerPacket.Exception);
                    w.WriteInt32LE(60);
                    w.WriteString("UNKNOWN_TABLE");
                    w.WriteString($"Missing table on turn {turn}");
                    w.WriteString("mock-stack");
                    w.WriteByte(0);
                    await w.FlushRawAsync(stream, CancellationToken.None);
                }
                else if (kind == 4)
                {
                    await ReadQueryAsync(r, rev, compressed: true);
                    w.WriteVarUInt(ClickHouseServerPacket.Data);
                    w.WriteString(string.Empty);
                    WriteSingleIntBlock(w, "x", [], rev, compressed: true, stream);

                    ulong pkt = await r.ReadVarUIntAsync(CancellationToken.None);
                    pkt.Should().Be(ClickHouseClientPacket.Data);
                    _ = await r.ReadStringAsync(CancellationToken.None);
                    using ClickHouseBlock insertBlock = await ClickHouseColumnReader.ReadBlockAsync(r, rev, true, CancellationToken.None);
                    insertBlock.RowCount.Should().Be(2);
                    insertBlock.Columns[0].GetInt64(1).Should().Be(turn + 1L);

                    ulong endPkt = await r.ReadVarUIntAsync(CancellationToken.None);
                    endPkt.Should().Be(ClickHouseClientPacket.Data);
                    _ = await r.ReadStringAsync(CancellationToken.None);
                    using ClickHouseBlock tailEmpty = await ClickHouseColumnReader.ReadBlockAsync(r, rev, true, CancellationToken.None);
                    tailEmpty.RowCount.Should().Be(0);

                    w.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
                    await w.FlushRawAsync(stream, CancellationToken.None);
                }
                else
                {
                    await ReadQueryAsync(r, rev, compressed: true);
                    int blocksToSend = kind == 1 ? 3 : 2;
                    for (int b = 0; b < blocksToSend; b++)
                    {
                        w.WriteVarUInt(ClickHouseServerPacket.Data);
                        w.WriteString(string.Empty);
                        WriteSingleIntBlock(w, "x", [turn * 10 + b], rev, compressed: true, stream);
                    }
                    w.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
                    await w.FlushRawAsync(stream, CancellationToken.None);
                }
                completedServerTurns++;
            }
        });

        try
        {
            await using ClickHouseConnection conn = new($"Host=127.0.0.1;Port={port};CompressionMethod=Lz4;");
            await conn.OpenAsync();

            for (int turn = 0; turn < totalTurns; turn++)
            {
                int kind = turn % 5;
                if (kind == 0)
                {
                    await using ClickHouseCommand cmd = conn.CreateCommand($"SELECT x FROM t WHERE turn = {turn}");
                    await using ClickHouseDataReader reader = await cmd.ExecuteReaderAsync();
                    List<int> rows = [];
                    while (await reader.ReadAsync())
                    {
                        rows.Add(reader.GetInt32(0));
                    }
                    rows.Should().Equal(turn * 10, turn * 10 + 1);
                }
                else if (kind == 1)
                {
                    await using ClickHouseCommand cmd = conn.CreateCommand($"SELECT x FROM t WHERE turn = {turn}");
                    await using ClickHouseDataReader reader = await cmd.ExecuteReaderAsync();
                    (await reader.ReadAsync()).Should().BeTrue();
                    reader.GetInt32(0).Should().Be(turn * 10);
                }
                else if (kind == 2)
                {
                    await using ClickHouseCommand cmd = conn.CreateCommand($"SELECT missing_{turn}");
                    await Assert.ThrowsAsync<ClickHouseServerException>(() => cmd.ExecuteNonQueryAsync());
                    conn.State.Should().Be(ConnectionState.Open);
                }
                else if (kind == 3)
                {
                    await using ClickHouseCommand cmd = conn.CreateCommand("SELECT {ip:IPv4}, {n:Int128}, {d:Date32}");
                    cmd.Parameters.AddWithValue("ip", IPAddress.Parse("1.2.3.4"));
                    cmd.Parameters.AddWithValue("n", (Int128)turn);
                    cmd.Parameters.AddWithValue("d", new DateOnly(2026, 12, 2));
                    object? scalar = await cmd.ExecuteScalarAsync();
                    Convert.ToInt32(scalar).Should().Be(turn * 100);
                    (await conn.TryPingAsync()).Should().BeTrue();
                }
                else
                {
                    await using ClickHouseColumnWriter writer = await conn.CreateColumnWriterAsync("INSERT INTO t (x) VALUES");
                    await writer.WriteTableAsync([new[] { turn, turn + 1 }], 2);
                    await writer.EndWriteAsync();
                }
            }

            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            acceptCount.Should().Be(1);
            completedServerTurns.Should().Be(totalTurns);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task HandleFaultOrHealthySessionAsync(
        TcpClient client,
        FaultPhase? faultPhase,
        FaultKind kind,
        bool compressed)
    {
        NetworkStream stream = client.GetStream();
        using ClickHouseWireReader r = new(stream, 8192);
        using ClickHouseWireWriter w = new(8192);

        if (faultPhase == FaultPhase.BeforeHello)
        {
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            TriggerFault(client, kind);
            return;
        }

        if (faultPhase == FaultPhase.MidHello)
        {
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            _ = await r.ReadStringAsync(CancellationToken.None);
            w.WriteVarUInt(ClickHouseServerPacket.Hello);
            w.WriteString("ClickHouse");
            await w.FlushRawAsync(stream, CancellationToken.None);
            TriggerFault(client, kind);
            return;
        }

        ulong rev = await ServerHandshakeAsync(r, w, stream);

        if (faultPhase is null)
        {
            ulong pkt = await r.ReadVarUIntAsync(CancellationToken.None);
            if (pkt == ClickHouseClientPacket.Ping)
            {
                w.WriteVarUInt(ClickHouseServerPacket.Pong);
                await w.FlushRawAsync(stream, CancellationToken.None);
            }
            return;
        }

        if (faultPhase == FaultPhase.AfterHelloBeforeQuery)
        {
            TriggerFault(client, kind);
            return;
        }

        if (faultPhase == FaultPhase.MidPingPong)
        {
            _ = await r.ReadVarUIntAsync(CancellationToken.None);
            TriggerFault(client, kind);
            return;
        }

        await ReadQueryAsync(r, rev, compressed);

        switch (faultPhase)
        {
            case FaultPhase.MidSelectProfileInfo:
                w.WriteVarUInt(ClickHouseServerPacket.ProfileInfo);
                w.WriteVarUInt(1);
                await w.FlushRawAsync(stream, CancellationToken.None);
                TriggerFault(client, kind);
                return;
            case FaultPhase.BeforeSelectCompressedHeader:
                w.WriteVarUInt(ClickHouseServerPacket.Data);
                w.WriteString(string.Empty);
                await w.FlushRawAsync(stream, CancellationToken.None);
                TriggerFault(client, kind);
                return;
            case FaultPhase.MidSelectCompressedHeader:
                w.WriteVarUInt(ClickHouseServerPacket.Data);
                w.WriteString(string.Empty);
                w.WriteBytes([1, 2, 3, 4, 5, 6, 7]);
                await w.FlushRawAsync(stream, CancellationToken.None);
                TriggerFault(client, kind);
                return;
            case FaultPhase.MidSelectCompressedPayload:
            {
                w.WriteVarUInt(ClickHouseServerPacket.Data);
                w.WriteString(string.Empty);
                using MemoryStream tmp = new();
                WriteSingleIntBlock(w, "x", [9], rev, compressed, tmp);
                byte[] full = tmp.ToArray();
                w.WriteBytes(full.AsSpan(0, Math.Max(1, full.Length / 2)));
                await w.FlushRawAsync(stream, CancellationToken.None);
                TriggerFault(client, kind);
                return;
            }
            case FaultPhase.MidSelectEarlyDisposeDrain:
                w.WriteVarUInt(ClickHouseServerPacket.Data);
                w.WriteString(string.Empty);
                WriteSingleIntBlock(w, "x", [1], rev, compressed, stream);
                w.WriteVarUInt(ClickHouseServerPacket.Data);
                w.WriteString(string.Empty);
                await w.FlushRawAsync(stream, CancellationToken.None);
                TriggerFault(client, kind);
                return;
            case FaultPhase.BeforeInsertSchema:
                TriggerFault(client, kind);
                return;
            case FaultPhase.MidInsertSchema:
                w.WriteVarUInt(ClickHouseServerPacket.Data);
                w.WriteString(string.Empty);
                w.WriteBytes([1, 0, 1]);
                await w.FlushRawAsync(stream, CancellationToken.None);
                TriggerFault(client, kind);
                return;
            case FaultPhase.BeforeEndWriteAck:
                w.WriteVarUInt(ClickHouseServerPacket.Data);
                w.WriteString(string.Empty);
                WriteSingleIntBlock(w, "x", [], rev, compressed, stream);
                _ = await r.ReadVarUIntAsync(CancellationToken.None);
                _ = await r.ReadStringAsync(CancellationToken.None);
                using (ClickHouseBlock b = await ClickHouseColumnReader.ReadBlockAsync(r, rev, compressed, CancellationToken.None))
                {
                }
                _ = await r.ReadVarUIntAsync(CancellationToken.None);
                _ = await r.ReadStringAsync(CancellationToken.None);
                using (ClickHouseBlock empty = await ClickHouseColumnReader.ReadBlockAsync(r, rev, compressed, CancellationToken.None))
                {
                }
                TriggerFault(client, kind);
                return;
        }
    }

    private static void TriggerFault(TcpClient client, FaultKind kind)
    {
        if (kind == FaultKind.TcpRstLinger0)
        {
            client.LingerState = new LingerOption(true, 0);
        }
        client.Close();
    }

    private static async Task<ulong> ServerHandshakeAsync(ClickHouseWireReader r, ClickHouseWireWriter w, Stream stream)
    {
        _ = await r.ReadVarUIntAsync(CancellationToken.None);
        _ = await r.ReadStringAsync(CancellationToken.None);
        _ = await r.ReadVarUIntAsync(CancellationToken.None);
        _ = await r.ReadVarUIntAsync(CancellationToken.None);
        _ = await r.ReadVarUIntAsync(CancellationToken.None);
        _ = await r.ReadStringAsync(CancellationToken.None);
        _ = await r.ReadStringAsync(CancellationToken.None);
        _ = await r.ReadStringAsync(CancellationToken.None);

        ulong rev = ClickHouseProtocolRevision.WithSparseSerialization;
        w.WriteVarUInt(ClickHouseServerPacket.Hello);
        w.WriteString("ClickHouse");
        w.WriteVarUInt(25);
        w.WriteVarUInt(3);
        w.WriteVarUInt(rev);
        w.WriteString("UTC");
        w.WriteString("mock");
        w.WriteVarUInt(1);
        w.WriteVarUInt(0);
        w.WriteInt64LE(0L);
        await w.FlushRawAsync(stream, CancellationToken.None);
        _ = await r.ReadStringAsync(CancellationToken.None);
        return rev;
    }

    private static async Task ReadQueryAsync(ClickHouseWireReader r, ulong rev, bool compressed)
    {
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
        using ClickHouseBlock emptyIn = await ClickHouseColumnReader.ReadBlockAsync(r, rev, compressed, CancellationToken.None);
    }

    private static void WriteSingleIntBlock(
        ClickHouseWireWriter w,
        string colName,
        int[] values,
        ulong rev,
        bool compressed,
        Stream stream)
    {
        w.FlushRawAsync(stream, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        ClickHouseBlockEncoder.WriteDataBlock(
            w,
            [new(colName, "Int32", ClickHouseTypeDescriptor.Parse("Int32"))],
            new Dictionary<string, IClickHouseColumnSource>
            {
                [colName] = ClickHouseColumnSources.Int32(colName, values),
            },
            values.Length,
            rev);
        if (compressed)
        {
            w.FlushCompressedAsync(stream, ClickHouseCompressionMethod.Lz4, 1, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        else
        {
            w.FlushRawAsync(stream, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
    }
}
