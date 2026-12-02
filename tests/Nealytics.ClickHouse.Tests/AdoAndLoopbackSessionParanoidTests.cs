using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

namespace Nealytics.ClickHouse.Tests;

public sealed class AdoAndLoopbackSessionParanoidTests
{
    private sealed class CapturingMockServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _serverLoop;
        private readonly CancellationTokenSource _cts = new();

        public CapturingMockServer(Func<Stream, CancellationToken, Task> handler, X509Certificate2? tlsCert = null)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serverLoop = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token);
                        _ = Task.Run(async () =>
                        {
                            using (client)
                            {
                                Stream stream = client.GetStream();
                                SslStream? ssl = null;
                                try
                                {
                                    if (tlsCert is not null)
                                    {
                                        ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                                        await ssl.AuthenticateAsServerAsync(tlsCert, clientCertificateRequired: false, checkCertificateRevocation: false);
                                        stream = ssl;
                                    }
                                    await handler(stream, _cts.Token);
                                }
                                catch
                                {
                                }
                                finally
                                {
                                    if (ssl is not null)
                                    {
                                        await ssl.DisposeAsync();
                                    }
                                }
                            }
                        });
                    }
                }
                catch
                {
                }
            });
        }

        public int Port { get; }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _serverLoop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }

    private static async Task<ulong> ServerHandshakeAsync(
        Stream stream,
        ulong serverRevision,
        bool consumeAddendum,
        CancellationToken ct)
    {
        using ClickHouseWireReader reader = new(stream, 8192);
        using ClickHouseWireWriter writer = new(4096);
        await ReadClientHelloAsync(reader, ct);
        WriteServerHello(writer, serverRevision);
        await writer.FlushRawAsync(stream, ct);
        await stream.FlushAsync(ct);

        ulong effectiveRev = Math.Min(ClickHouseProtocolRevision.ClientRevision, serverRevision);
        if (consumeAddendum && effectiveRev >= ClickHouseProtocolRevision.WithAddendum)
        {
            _ = await reader.ReadStringAsync(ct);
        }
        return effectiveRev;
    }

    private static async Task ReadClientHelloAsync(ClickHouseWireReader reader, CancellationToken ct)
    {
        ulong packetId = await reader.ReadVarUIntAsync(ct);
        packetId.Should().Be(ClickHouseClientPacket.Hello);
        _ = await reader.ReadStringAsync(ct); // client name
        _ = await reader.ReadVarUIntAsync(ct); // major
        _ = await reader.ReadVarUIntAsync(ct); // minor
        _ = await reader.ReadVarUIntAsync(ct); // revision
        _ = await reader.ReadStringAsync(ct); // db
        _ = await reader.ReadStringAsync(ct); // user
        _ = await reader.ReadStringAsync(ct); // password
    }

    private static void WriteServerHello(ClickHouseWireWriter writer, ulong serverRev)
    {
        ulong effective = Math.Min(ClickHouseProtocolRevision.ClientRevision, serverRev);
        writer.WriteVarUInt(ClickHouseServerPacket.Hello);
        writer.WriteString("ClickHouseMock");
        writer.WriteVarUInt(25);
        writer.WriteVarUInt(3);
        writer.WriteVarUInt(serverRev);
        if (effective >= ClickHouseProtocolRevision.WithServerTimezone)
        {
            writer.WriteString("UTC");
        }
        if (effective >= ClickHouseProtocolRevision.WithServerDisplayName)
        {
            writer.WriteString("ClickHouseMock");
        }
        if (effective >= ClickHouseProtocolRevision.WithClientVersionPatch)
        {
            writer.WriteVarUInt(14);
        }
        if (effective >= ClickHouseProtocolRevision.WithPasswordComplexityRules)
        {
            writer.WriteVarUInt(1);
            writer.WriteString(".{8,}");
            writer.WriteString("min 8");
        }
        if (effective >= ClickHouseProtocolRevision.WithNonce)
        {
            writer.WriteInt64LE(123456789L);
        }
    }

    private static async Task ConsumeQueryPacketAsync(
        ClickHouseWireReader reader,
        ulong effectiveRev,
        bool compressed,
        CancellationToken ct)
    {
        ulong pkt = await reader.ReadVarUIntAsync(ct);
        pkt.Should().Be(ClickHouseClientPacket.Query);
        _ = await reader.ReadStringAsync(ct); // queryId

        // ClientInfo
        _ = await reader.ReadByteAsync(ct); // queryKind
        _ = await reader.ReadStringAsync(ct); // initialUser
        _ = await reader.ReadStringAsync(ct); // initialQueryId
        _ = await reader.ReadStringAsync(ct); // initialAddress
        if (effectiveRev >= ClickHouseProtocolRevision.WithInitialQueryStartTime)
        {
            _ = await reader.ReadInt64LEAsync(ct);
        }
        _ = await reader.ReadByteAsync(ct); // interface
        _ = await reader.ReadStringAsync(ct); // osUser
        _ = await reader.ReadStringAsync(ct); // clientHostname
        _ = await reader.ReadStringAsync(ct); // clientName
        _ = await reader.ReadVarUIntAsync(ct); // major
        _ = await reader.ReadVarUIntAsync(ct); // minor
        _ = await reader.ReadVarUIntAsync(ct); // clientRev
        if (effectiveRev >= ClickHouseProtocolRevision.WithQuotaKey)
        {
            _ = await reader.ReadStringAsync(ct);
        }
        if (effectiveRev >= ClickHouseProtocolRevision.WithDistributedDepth)
        {
            _ = await reader.ReadVarUIntAsync(ct);
        }
        _ = await reader.ReadVarUIntAsync(ct); // trace
        if (effectiveRev >= ClickHouseProtocolRevision.WithOpentelemetry)
        {
            _ = await reader.ReadByteAsync(ct);
        }
        if (effectiveRev >= ClickHouseProtocolRevision.WithParallelReplicas)
        {
            _ = await reader.ReadVarUIntAsync(ct);
            _ = await reader.ReadVarUIntAsync(ct);
            _ = await reader.ReadVarUIntAsync(ct);
        }

        // Settings serialized as strings terminated by empty key
        if (effectiveRev >= ClickHouseProtocolRevision.WithSettingsSerializedAsStrings)
        {
            while (true)
            {
                string key = await reader.ReadStringAsync(ct);
                if (key.Length == 0)
                {
                    break;
                }
                _ = await reader.ReadVarUIntAsync(ct);
                _ = await reader.ReadStringAsync(ct);
            }
        }
        else
        {
            _ = await reader.ReadStringAsync(ct);
        }

        if (effectiveRev >= ClickHouseProtocolRevision.WithInterserverSecret)
        {
            _ = await reader.ReadStringAsync(ct);
        }

        _ = await reader.ReadVarUIntAsync(ct); // stage = 2
        _ = await reader.ReadVarUIntAsync(ct); // compression flag
        _ = await reader.ReadStringAsync(ct); // sql

        if (effectiveRev >= ClickHouseProtocolRevision.WithParameters)
        {
            while (true)
            {
                string pKey = await reader.ReadStringAsync(ct);
                if (pKey.Length == 0)
                {
                    break;
                }
                _ = await reader.ReadVarUIntAsync(ct);
                _ = await reader.ReadStringAsync(ct);
            }
        }

        // Empty Data packet following Query
        ulong emptyDataPkt = await reader.ReadVarUIntAsync(ct);
        emptyDataPkt.Should().Be(ClickHouseClientPacket.Data);
        _ = await reader.ReadStringAsync(ct);
        using ClickHouseBlock emptyBlock = await ClickHouseColumnReader.ReadBlockAsync(reader, effectiveRev, compressed, ct);
    }

    [Fact]
    public void ConnectionStringBuilder_ParsesAllAliasesValidatesBoundsAndRoundtripsToString()
    {
        ClickHouseConnectionStringBuilder csb = new(
            "Server=ch1,[2001:db8::1];Port=9441;Initial Catalog=logs;UID=u1;PWD=p1;Compress=true;CompressionMethod=zstd;ZstdCompressionLevel=5;SslMode=verify-full;TlsServerName=sni.local;RootCertificate=/tmp/ca.pem;AllowInvalidServerCertificate=true;Connection Timeout=7;CommandTimeout=25;ReadWriteTimeout=19;BufferSize=32768;QuotaKey=qk");

        csb.Host.Should().Be("ch1,[2001:db8::1]");
        csb.Port.Should().Be(9441);
        csb.Database.Should().Be("logs");
        csb.User.Should().Be("u1");
        csb.Password.Should().Be("p1");
        csb.Compress.Should().BeTrue();
        csb.CompressionMethod.Should().Be(ClickHouseCompressionMethod.Zstd);
        csb.ZstdCompressionLevel.Should().Be(5);
        csb.Tls.Should().BeTrue();
        csb.TlsServerName.Should().Be("sni.local");
        csb.TlsCaFile.Should().Be("/tmp/ca.pem");
        csb.AllowInvalidServerCertificate.Should().BeTrue();
        csb.ConnectTimeout.Should().Be(TimeSpan.FromSeconds(7));
        csb.CommandTimeout.Should().Be(TimeSpan.FromSeconds(25));
        csb.ReadWriteTimeout.Should().Be(TimeSpan.FromSeconds(19));
        csb.BufferSize.Should().Be(32_768);
        csb.QuotaKey.Should().Be("qk");

        IReadOnlyList<ClickHouseEndpoint> eps = csb.ResolveEndpoints();
        eps.Should().Equal(
            new ClickHouseEndpoint("ch1", 9441),
            new ClickHouseEndpoint("2001:db8::1", 9441));

        // Round-trip ToString() losslessly
        ClickHouseConnectionStringBuilder reparsed = new(csb.ConnectionString);
        reparsed.AllowInvalidServerCertificate.Should().BeTrue();
        reparsed.ReadWriteTimeout.Should().Be(TimeSpan.FromSeconds(19));
        reparsed.ZstdCompressionLevel.Should().Be(5);
        reparsed.CompressionMethod.Should().Be(ClickHouseCompressionMethod.Zstd);
        reparsed.TlsCaFile.Should().Be("/tmp/ca.pem");
        reparsed.TlsServerName.Should().Be("sni.local");
        reparsed.QuotaKey.Should().Be("qk");

        // Fallback whitespace defaults on properties & sslmode=disable
        ClickHouseConnectionStringBuilder defaults = new("Data Source= ;Database= ;UserName= ;Password=;SslMode=disable;Compress=false");
        defaults.Host.Should().Be("127.0.0.1");
        defaults.Database.Should().Be("default");
        defaults.User.Should().Be("default");
        defaults.Tls.Should().BeFalse();
        defaults.Port.Should().Be(9000);
        defaults.CompressionMethod.Should().Be(ClickHouseCompressionMethod.None);
        defaults.CompressionMethod = ClickHouseCompressionMethod.Lz4;
        defaults.Compress.Should().BeTrue();

        foreach (string bad in new[]
        {
            "Port=0",
            "Port=abc",
            "Compress=nope",
            "SslMode=strictest",
            "AllowInvalidServerCertificate=notbool",
            "BufferSize=128",
            "BufferSize=abc",
            "ZstdCompressionLevel=0",
            "ZstdCompressionLevel=23",
            "ZstdCompressionLevel=xyz",
            "UnknownKey=123",
            "CommandTimeout=-5",
            "Host=[]",
            "Host=[::1",
            "Host=[::1]extra",
        })
        {
            Action act = () => _ = new ClickHouseConnectionStringBuilder(bad).ResolveEndpoints();
            act.Should().Throw<Exception>($"invalid connection string '{bad}'");
        }
    }

    [Fact]
    public void ParameterAndCollection_ExerciseFullAdoCollectionAndValidationContract()
    {
        ClickHouseParameter p1 = new()
        {
            ParameterName = "a",
            Value = 123,
            ClickHouseDbType = ClickHouseDbType.Int32,
            DbType = DbType.Int32,
            Direction = ParameterDirection.Input,
            IsNullable = true,
            Size = 4,
            SourceColumn = "col_a",
            SourceColumnNullMapping = true,
        };
        p1.ResetDbType();
        p1.DbType.Should().Be(DbType.Object);
        p1.ClickHouseDbType.Should().Be(ClickHouseDbType.String);
        p1.ParameterName = null;
        p1.ParameterName.Should().BeEmpty();
        p1.ParameterName = "a";

        ClickHouseParameterCollection col = new();
        col.SyncRoot.Should().NotBeNull();
        col.Add(p1).Should().BeSameAs(p1);
        ClickHouseParameter p2 = col.AddWithValue("b", ClickHouseDbType.String, "hello");
        p2.ClickHouseDbType.Should().Be(ClickHouseDbType.String);
        col.AddWithValue("c", 99L);
        col.Count.Should().Be(3);

        col.Contains(p2).Should().BeTrue();
        col.Contains("b").Should().BeTrue();
        col.Contains("missing").Should().BeFalse();
        col.Contains("bad_type_obj").Should().BeFalse();
        col.IndexOf(p2).Should().Be(1);
        col.IndexOf(new object()).Should().Be(-1);
        col.IndexOf("missing").Should().Be(-1);

        ClickHouseParameter pInserted = new() { ParameterName = "ins", Value = true };
        col.Insert(1, pInserted);
        col[1].Should().BeSameAs(pInserted);
        col["ins"].Should().BeSameAs(pInserted);

        ClickHouseParameter pReplaced = new() { ParameterName = "rep", Value = 1.5 };
        col["ins"] = pReplaced;
        col["rep"].Should().BeSameAs(pReplaced);

        col.Remove(pReplaced);
        col.Remove("not-a-param");
        col.RemoveAt("missing");
        col.RemoveAt("b");
        col.RemoveAt(0);
        col.Count.Should().Be(1);

        ClickHouseParameter extra = new() { ParameterName = "d", Value = "z" };
        ((IList)col).Add(extra).Should().Be(1);
        col.AddRange(new[] { new ClickHouseParameter { ParameterName = "e", Value = 5 } });
        object[] copy = new object[3];
        col.CopyTo(copy, 0);
        copy[0].Should().NotBeNull();

        int seen = 0;
        foreach (object item in col)
        {
            item.Should().BeOfType<ClickHouseParameter>();
            seen++;
        }
        seen.Should().Be(3);

        Assert.Throws<ArgumentException>(() => ((IList)col).Add("wrong"));
        Assert.Throws<ArgumentException>(() => col.Insert(0, "wrong"));
        Assert.Throws<ArgumentException>(() => col.AddRange(new object[] { "wrong" }));
        Assert.Throws<ArgumentException>(() => col[0] = new FakeDbParam());
        Assert.Throws<KeyNotFoundException>(() => _ = col["nope"]);
        Assert.Throws<KeyNotFoundException>(() => col["nope"] = p1);

        col.Clear();
        col.Count.Should().Be(0);
    }

    private sealed class FakeDbParam : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    [Fact]
    public async Task TlsConnection_AuthenticatesWithCustomCa_AcceptsAllowInvalid_And_RejectsUntrustedCert()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using ECDsa caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest caReq = new("CN=Nealytics Mock Root CA", caKey, HashAlgorithmName.SHA256);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature, true));
        caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
        using X509Certificate2 caCert = caReq.CreateSelfSigned(now.AddDays(-1), now.AddDays(2));

        using ECDsa leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest leafReq = new("CN=127.0.0.1", leafKey, HashAlgorithmName.SHA256);
        SubjectAlternativeNameBuilder san = new();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        leafReq.CertificateExtensions.Add(san.Build());
        leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        using X509Certificate2 signedLeaf = leafReq.Create(caCert, now.AddHours(-1), now.AddDays(1), [1, 2, 3, 4]);
        using X509Certificate2 serverCert = signedLeaf.CopyWithPrivateKey(leafKey);

        string caPemPath = Path.Combine(Path.GetTempPath(), $"nea-ca-{Guid.NewGuid():N}.pem");
        await File.WriteAllTextAsync(caPemPath, caCert.ExportCertificatePem());

        await using CapturingMockServer tlsServer = new(async (stream, ct) =>
        {
            using ClickHouseWireReader reader = new(stream, 8192);
            using ClickHouseWireWriter writer = new(4096);
            await ReadClientHelloAsync(reader, ct);
            WriteServerHello(writer, ClickHouseProtocolRevision.ClientRevision);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);
            _ = await reader.ReadStringAsync(ct); // quota addendum
            ulong ping = await reader.ReadVarUIntAsync(ct);
            ping.Should().Be(ClickHouseClientPacket.Ping);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Pong);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);
        }, serverCert);

        try
        {
            // 1. Trusted via explicit custom CA PEM + SNI localhost
            await using (ClickHouseConnection caConn = new(
                $"Host=127.0.0.1:{tlsServer.Port};Tls=true;TlsServerName=localhost;TlsCaFile={caPemPath};Compress=false;ConnectTimeout=5;"))
            {
                await caConn.OpenAsync();
                (await caConn.TryPingAsync()).Should().BeTrue();
            }

            // 2. Trusted via AllowInvalidServerCertificate=true without CA file
            await using (ClickHouseConnection allowConn = new(
                $"Host=127.0.0.1:{tlsServer.Port};Tls=true;AllowInvalidServerCertificate=true;Compress=false;ConnectTimeout=5;"))
            {
                await allowConn.OpenAsync();
                (await allowConn.TryPingAsync()).Should().BeTrue();
            }

            // 3. Rejected by default when CA is unknown and AllowInvalidServerCertificate is false
            await using ClickHouseConnection rejectConn = new(
                $"Host=127.0.0.1:{tlsServer.Port};Tls=true;Compress=false;ConnectTimeout=5;");
            Func<Task> badOpen = () => rejectConn.OpenAsync();
            await badOpen.Should().ThrowAsync<Exception>();
            rejectConn.State.Should().Be(ConnectionState.Closed);
        }
        finally
        {
            if (File.Exists(caPemPath))
            {
                File.Delete(caPemPath);
            }
        }
    }

    [Fact]
    public async Task ConnectionLifecycle_HandlesLegacyRevHelloExceptionBadPacketTimeoutAndConnectionMethods()
    {
        // Legacy revision 54_423 (< WithAddendum / < WithServerQueryTimeInProgress / < WithTotalBytesInProgress)
        await using CapturingMockServer legacyServer = new(async (stream, ct) =>
        {
            using ClickHouseWireReader reader = new(stream, 8192);
            using ClickHouseWireWriter writer = new(4096);
            await ReadClientHelloAsync(reader, ct);
            WriteServerHello(writer, 54_423UL);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);

            ulong ping = await reader.ReadVarUIntAsync(ct);
            ping.Should().Be(ClickHouseClientPacket.Ping);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Pong);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);
        });

        await using (ClickHouseConnection conn = new($"Host=127.0.0.1:{legacyServer.Port};Compress=false;"))
        {
            conn.ChangeDatabase("alt_db");
            conn.Database.Should().Be("alt_db");
            conn.DataSource.Should().Be($"127.0.0.1:{legacyServer.Port}");
            conn.ServerVersion.Should().BeEmpty();
            conn.NegotiatedRevision.Should().Be(0UL);
            (await conn.TryPingAsync()).Should().BeFalse(); // closed

            conn.Open();
            conn.Open(); // idempotent open
            conn.State.Should().Be(ConnectionState.Open);
            conn.ServerVersion.Should().Be("25.3.14");
            conn.NegotiatedRevision.Should().Be(54_423UL);
            (await conn.TryPingAsync()).Should().BeTrue();
            Assert.Throws<NotSupportedException>(() => conn.BeginTransaction());
            conn.CreateCommand().Should().NotBeNull();
            conn.Close();
            conn.State.Should().Be(ConnectionState.Closed);
        }

        // ServerHello returns nested ClickHouseServerPacket.Exception
        await using CapturingMockServer errorHelloServer = new(async (stream, ct) =>
        {
            using ClickHouseWireReader reader = new(stream, 8192);
            using ClickHouseWireWriter writer = new(4096);
            await ReadClientHelloAsync(reader, ct);
            writer.WriteVarUInt(ClickHouseServerPacket.Exception);
            writer.WriteInt32LE(516);
            writer.WriteString("AUTHENTICATION_FAILED");
            writer.WriteString("Authentication failed");
            writer.WriteString("stack");
            writer.WriteByte(1); // hasNested
            writer.WriteInt32LE(193);
            writer.WriteString("WRONG_PASSWORD");
            writer.WriteString("Wrong password");
            writer.WriteString("inner stack");
            writer.WriteByte(0);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);
        });

        await using (ClickHouseConnection badAuth = new($"Host=127.0.0.1:{errorHelloServer.Port};Compress=false;"))
        {
            ClickHouseServerException ex = await Assert.ThrowsAsync<ClickHouseServerException>(() => badAuth.OpenAsync());
            ex.ServerErrorCode.Should().Be(516);
            ex.ServerErrorName.Should().Be("AUTHENTICATION_FAILED");
            ex.ServerStackTrace.Should().Be("stack");
            ex.Query.Should().BeNull();
        }

        // ServerHello returns bogus packet ID -> ProtocolError
        await using CapturingMockServer bogusHelloServer = new(async (stream, ct) =>
        {
            using ClickHouseWireReader reader = new(stream, 8192);
            using ClickHouseWireWriter writer = new(4096);
            await ReadClientHelloAsync(reader, ct);
            writer.WriteVarUInt(ClickHouseServerPacket.Pong);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);
        });

        await using (ClickHouseConnection badHello = new($"Host=127.0.0.1:{bogusHelloServer.Port};Compress=false;"))
        {
            ClickHouseException ex = await Assert.ThrowsAsync<ClickHouseException>(() => badHello.OpenAsync());
            ex.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
        }
    }

    [Fact]
    public async Task CommandAndDataReader_StreamsInterleavedControlPacketsCompressedDataDrainsEarlyDisposeAndHandlesErrors()
    {
        await using CapturingMockServer server = new(async (stream, ct) =>
        {
            ulong effRev = await ServerHandshakeAsync(stream, ClickHouseProtocolRevision.ClientRevision, consumeAddendum: true, ct);
            using ClickHouseWireReader reader = new(stream, 8192);
            using ClickHouseWireWriter writer = new(8192);

            // Query 1: Compressed select returning Progress, ProfileInfo, TableColumns, uncompressed Log, Totals, Data block 1, Data block 2 (for early drain), EndOfStream
            await ConsumeQueryPacketAsync(reader, effRev, compressed: true, ct);

            // Progress packet (raw)
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Progress);
            writer.WriteVarUInt(1); writer.WriteVarUInt(8); writer.WriteVarUInt(2);
            writer.WriteVarUInt(100); // WithTotalBytesInProgress
            writer.WriteVarUInt(0); writer.WriteVarUInt(0);
            writer.WriteVarUInt(500); // WithServerQueryTimeInProgress

            // ProfileInfo packet (raw)
            writer.WriteVarUInt(ClickHouseServerPacket.ProfileInfo);
            writer.WriteVarUInt(2); writer.WriteVarUInt(1); writer.WriteVarUInt(2);
            writer.WriteByte(0); writer.WriteVarUInt(200); writer.WriteByte(0);

            // TableColumns packet (raw)
            writer.WriteVarUInt(ClickHouseServerPacket.TableColumns);
            writer.WriteString(string.Empty);
            writer.WriteString("id Int32\nflag Bool\ndec Decimal(9, 2)\ndt DateTime64(3, 'UTC')\nu UUID");

            // Uncompressed Log packet even while compression is active!
            writer.WriteVarUInt(ClickHouseServerPacket.Log);
            writer.WriteString(string.Empty);
            ClickHouseBlockEncoder.WriteDataBlock(
                writer,
                [new ClickHouseColumnSchema("msg", "String", ClickHouseTypeDescriptor.Parse("String"))],
                new Dictionary<string, IClickHouseColumnSource>
                {
                    ["msg"] = ClickHouseColumnSources.String("msg", new[] { "server log message" }),
                },
                1,
                effRev);
            await writer.FlushRawAsync(stream, ct);

            // Compressed Data Block 1 (2 rows)
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Data);
            writer.WriteString(string.Empty);
            await writer.FlushRawAsync(stream, ct);
            writer.Reset();
            ClickHouseBlockEncoder.WriteDataBlock(
                writer,
                [
                    new ClickHouseColumnSchema("id", "Int32", ClickHouseTypeDescriptor.Parse("Int32")),
                    new ClickHouseColumnSchema("flag", "Bool", ClickHouseTypeDescriptor.Parse("Bool")),
                    new ClickHouseColumnSchema("dec", "Decimal(9, 2)", ClickHouseTypeDescriptor.Parse("Decimal(9, 2)")),
                    new ClickHouseColumnSchema("dt", "DateTime64(3, 'UTC')", ClickHouseTypeDescriptor.Parse("DateTime64(3, 'UTC')")),
                    new ClickHouseColumnSchema("u", "UUID", ClickHouseTypeDescriptor.Parse("UUID")),
                ],
                new Dictionary<string, IClickHouseColumnSource>
                {
                    ["id"] = ClickHouseColumnSources.Int32("id", new[] { 10, 20 }),
                    ["flag"] = ClickHouseColumnSources.UInt8("flag", new byte[] { 1, 0 }),
                    ["dec"] = ClickHouseColumnSources.NullableDecimal("dec", new decimal?[] { 12.34m, 56.78m }),
                    ["dt"] = ClickHouseColumnSources.DateTime("dt", new[] { DateTime.UnixEpoch, DateTime.UnixEpoch }),
                    ["u"] = ClickHouseColumnSources.Uuid("u", new[] { Guid.Empty, Guid.Empty }),
                },
                2,
                effRev);
            await writer.FlushCompressedAsync(stream, ClickHouseCompressionMethod.Lz4, 1, ct);

            // Compressed Data Block 2 (1 trailing row to be drained by DisposeAsync)
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Data);
            writer.WriteString(string.Empty);
            await writer.FlushRawAsync(stream, ct);
            writer.Reset();
            ClickHouseBlockEncoder.WriteDataBlock(
                writer,
                [
                    new ClickHouseColumnSchema("id", "Int32", ClickHouseTypeDescriptor.Parse("Int32")),
                    new ClickHouseColumnSchema("flag", "Bool", ClickHouseTypeDescriptor.Parse("Bool")),
                    new ClickHouseColumnSchema("dec", "Decimal(9, 2)", ClickHouseTypeDescriptor.Parse("Decimal(9, 2)")),
                    new ClickHouseColumnSchema("dt", "DateTime64(3, 'UTC')", ClickHouseTypeDescriptor.Parse("DateTime64(3, 'UTC')")),
                    new ClickHouseColumnSchema("u", "UUID", ClickHouseTypeDescriptor.Parse("UUID")),
                ],
                new Dictionary<string, IClickHouseColumnSource>
                {
                    ["id"] = ClickHouseColumnSources.Int32("id", new[] { 30 }),
                    ["flag"] = ClickHouseColumnSources.UInt8("flag", new byte[] { 1 }),
                    ["dec"] = ClickHouseColumnSources.NullableDecimal("dec", new decimal?[] { 90.00m }),
                    ["dt"] = ClickHouseColumnSources.DateTime("dt", new[] { DateTime.UnixEpoch }),
                    ["u"] = ClickHouseColumnSources.Uuid("u", new[] { Guid.Empty }),
                },
                1,
                effRev);
            await writer.FlushCompressedAsync(stream, ClickHouseCompressionMethod.Lz4, 1, ct);

            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);

            // Query 2: Empty ExecuteScalar returning EndOfStream immediately (connection reused!)
            await ConsumeQueryPacketAsync(reader, effRev, compressed: true, ct);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);

            // Query 3: ExecuteNonQuery with non-fatal Error 60 keeps connection reusable
            await ConsumeQueryPacketAsync(reader, effRev, compressed: true, ct);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Exception);
            writer.WriteInt32LE(60);
            writer.WriteString("UNKNOWN_TABLE");
            writer.WriteString("Table missing");
            writer.WriteString("trace");
            writer.WriteByte(0);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);

            // Query 4: Fatal Error 26 marks connection broken
            await ConsumeQueryPacketAsync(reader, effRev, compressed: true, ct);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Exception);
            writer.WriteInt32LE(26);
            writer.WriteString("CANNOT_PARSE_TEXT");
            writer.WriteString("Fatal parse");
            writer.WriteString("trace");
            writer.WriteByte(0);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);
        });

        await using ClickHouseConnection conn = new($"Host=127.0.0.1:{server.Port};CompressionMethod=Lz4;");
        conn.DefaultQuerySettings = new Dictionary<string, string> { ["max_threads"] = "1" };
        await conn.OpenAsync();

        // Query 1: verify reader properties, early exit after row 0 drains block 2 cleanly
        using (ClickHouseCommand cmd1 = conn.CreateCommand("SELECT 1"))
        {
            cmd1.Cancel();
            cmd1.Prepare();
            cmd1.CommandType = CommandType.Text;
            cmd1.DesignTimeVisible = false;
            cmd1.UpdatedRowSource = UpdateRowSource.None;
            cmd1.CommandTimeout = 10;

            await using ClickHouseDataReader r = await cmd1.ExecuteReaderAsync();
            r.FieldCount.Should().Be(5);
            r.HasRows.Should().BeTrue();
            r.Depth.Should().Be(0);
            r.RecordsAffected.Should().Be(-1);
            r.IsClosed.Should().BeFalse();
            r.NextResult().Should().BeFalse();
            r.GetName(0).Should().Be("id");
            r.GetDataTypeName(2).Should().Be("Decimal(9, 2)");
            r.GetFieldType(0).Should().Be(typeof(int));
            r.GetFieldType(1).Should().Be(typeof(bool));
            r.GetFieldType(2).Should().Be(typeof(decimal));
            r.GetFieldType(3).Should().Be(typeof(DateTime));
            r.GetFieldType(4).Should().Be(typeof(Guid));
            r.GetOrdinal("dec").Should().Be(2);
            Assert.Throws<IndexOutOfRangeException>(() => r.GetOrdinal("missing"));

            r.Read().Should().BeTrue();
            r.GetInt32(0).Should().Be(10);
            r["dec"].Should().Be(12.34m);
            r[1].Should().Be(true);
            r.GetBoolean(1).Should().BeTrue();
            r.GetDecimal(2).Should().Be(12.34m);
            r.GetDateTime(3).Should().Be(DateTime.UnixEpoch);
            r.GetDateTimeOffset(3).Should().Be(DateTimeOffset.UnixEpoch);
            r.GetGuid(4).Should().Be(Guid.Empty);
            r.GetInt16(0).Should().Be(10);
            r.GetInt64(0).Should().Be(10L);
            r.GetDouble(0).Should().Be(10d);
            r.GetFloat(0).Should().Be(10f);
            r.GetByte(1).Should().Be(1);
            r.GetString(0).Should().Be("10");

            object[] rowVals = new object[5];
            r.GetValues(rowVals).Should().Be(5);
            rowVals[0].Should().Be(10);

            Assert.Throws<NotSupportedException>(() => r.GetChar(0));
            Assert.Throws<NotSupportedException>(() => r.GetBytes(0, 0, null, 0, 0));
            Assert.Throws<NotSupportedException>(() => r.GetChars(0, 0, null, 0, 0));
            r.GetEnumerator().Should().NotBeNull();
        }

        // Query 2: empty ExecuteScalar succeeds because block 2 was drained
        using (DbCommand dbCmd = conn.CreateCommand("SELECT empty"))
        {
            (await dbCmd.ExecuteScalarAsync()).Should().BeNull();
        }

        // Query 3: non-fatal Error 60 preserves ConnectionState.Open
        using (ClickHouseCommand err60 = conn.CreateCommand("SELECT missing"))
        {
            ClickHouseServerException ex = await Assert.ThrowsAsync<ClickHouseServerException>(() => err60.ExecuteNonQueryAsync());
            ex.ServerErrorCode.Should().Be(60);
            conn.State.Should().Be(ConnectionState.Open);
        }

        // Query 4: fatal Error 26 breaks session
        using (ClickHouseCommand err26 = conn.CreateCommand("SELECT fatal"))
        {
            ClickHouseServerException ex = await Assert.ThrowsAsync<ClickHouseServerException>(() => err26.ExecuteNonQueryAsync());
            ex.ServerErrorCode.Should().Be(26);
            conn.State.Should().Be(ConnectionState.Broken);
        }
    }

    [Fact]
    public async Task ColumnWriter_HandlesZstdDictListArrayOverloadsEndIdempotencyAndBrokenOnUnendedDispose()
    {
        List<int> receivedIds = [];
        List<string> receivedNames = [];

        await using CapturingMockServer server = new(async (stream, ct) =>
        {
            ulong effRev = await ServerHandshakeAsync(stream, ClickHouseProtocolRevision.ClientRevision, consumeAddendum: true, ct);
            using ClickHouseWireReader reader = new(stream, 8192);
            using ClickHouseWireWriter writer = new(8192);

            // Insert 1: Zstd writer receiving 2 blocks then empty block -> EndOfStream
            await ConsumeQueryPacketAsync(reader, effRev, compressed: true, ct);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Data);
            writer.WriteString(string.Empty);
            await writer.FlushRawAsync(stream, ct);

            writer.Reset();
            ClickHouseBlockEncoder.WriteBlockInfo(writer);
            writer.WriteVarUInt(2);
            writer.WriteVarUInt(0);
            writer.WriteString("id"); writer.WriteString("Int32"); writer.WriteByte(0);
            writer.WriteString("name"); writer.WriteString("String"); writer.WriteByte(0);
            await writer.FlushCompressedAsync(stream, ClickHouseCompressionMethod.Zstd, 1, ct);
            await stream.FlushAsync(ct);

            while (true)
            {
                ulong pkt = await reader.ReadVarUIntAsync(ct);
                pkt.Should().Be(ClickHouseClientPacket.Data);
                _ = await reader.ReadStringAsync(ct);
                using ClickHouseBlock data = await ClickHouseColumnReader.ReadBlockAsync(reader, effRev, compressed: true, ct);
                if (data.RowCount == 0 && data.Columns.Count == 0)
                {
                    break;
                }
                for (int r = 0; r < data.RowCount; r++)
                {
                    receivedIds.Add((int)data.Columns[0].GetInt64(r));
                    receivedNames.Add(data.Columns[1].GetString(r));
                }
            }

            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);

            // Insert 2: Connection returns EndOfStream immediately without schema block -> ProtocolError on CreateColumnWriterAsync
            await ConsumeQueryPacketAsync(reader, effRev, compressed: true, ct);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);
        });

        await using ClickHouseConnection conn = new($"Host=127.0.0.1:{server.Port};CompressionMethod=Zstd;");
        await conn.OpenAsync();

        await using (ClickHouseColumnWriter writer = await conn.CreateColumnWriterAsync("INSERT INTO t FORMAT Native"))
        {
            await writer.WriteTableAsync(new Dictionary<string, object?>
            {
                ["id"] = new[] { 1, 2 },
                ["name"] = new[] { "a", "b" },
            }, 2);
            await writer.WriteTableAsync(new object?[] { new[] { 3 }, new[] { "c" } }, 1);
            Func<Task> badColCount = () => writer.WriteTableAsync(Array.Empty<object?>(), 0);
            await badColCount.Should().ThrowAsync<ClickHouseException>();
            await writer.WriteTableAsync(new Dictionary<string, object?>(), 0); // rowCount==0 no-op
            await writer.EndWriteAsync();
            await writer.EndWriteAsync(); // idempotent
            await Assert.ThrowsAsync<ClickHouseException>(() => writer.WriteColumnsAsync(new Dictionary<string, IClickHouseColumnSource>(), 1));
        }

        receivedIds.Should().Equal(1, 2, 3);
        receivedNames.Should().Equal("a", "b", "c");

        ClickHouseException noSchemaEx = await Assert.ThrowsAsync<ClickHouseException>(() =>
            conn.CreateColumnWriterAsync("INSERT INTO bad FORMAT Native"));
        noSchemaEx.ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
        conn.State.Should().Be(ConnectionState.Broken);
    }

    [Fact]
    public async Task CommandConnectionWriter_EdgeErrorsSyncMethodsDrainErrorsAndUnendedDisposeCovered()
    {
        // Parameterless ctors & basic guards without socket
        using (ClickHouseConnection emptyConn = new())
        {
            emptyConn.ConnectionString.Should().Contain("Host=127.0.0.1");
            emptyConn.ConnectionString = "Hosts=,,,;SslMode=require;";
            emptyConn.Settings.ResolveEndpoints().Should().Equal(new ClickHouseEndpoint("127.0.0.1", 9440));
            ClickHouseCommand c0 = new();
            c0.CommandText = null;
            c0.CommandText.Should().BeEmpty();
            c0.CommandTimeout.Should().Be(30);
            await Assert.ThrowsAsync<InvalidOperationException>(() => c0.ExecuteReaderAsync());

            ClickHouseCommand cNoSql = new(emptyConn, null!);
            ClickHouseException closedBeforeSql = await Assert.ThrowsAsync<ClickHouseException>(() => cNoSql.ExecuteReaderAsync());
            closedBeforeSql.ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidConnectionState);

            cNoSql.CommandText = "SELECT 1";
            ClickHouseException notOpenEx = await Assert.ThrowsAsync<ClickHouseException>(() => cNoSql.ExecuteReaderAsync());
            notOpenEx.ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidConnectionState);

            await Assert.ThrowsAsync<ArgumentException>(() => emptyConn.CreateColumnWriterAsync("  "));
        }

        // Loopback covering: All-host fail NetworkError + Sync ExecuteNonQuery/ExecuteScalar/Dispose + Early reader DisposeAsync receiving ServerException + Writer unended DisposeAsync breaking connection
        using TcpListener deadProbe = new(IPAddress.Loopback, 0);
        deadProbe.Start();
        int deadPort = ((IPEndPoint)deadProbe.LocalEndpoint).Port;
        deadProbe.Stop();

        await using (ClickHouseConnection failConn = new($"Host=127.0.0.1:{deadPort};ConnectTimeout=1;"))
        {
            ClickHouseException netEx = await Assert.ThrowsAsync<ClickHouseException>(() => failConn.OpenAsync());
            netEx.ErrorCode.Should().Be(ClickHouseErrorCodes.NetworkError);
        }

        await using CapturingMockServer server = new(async (stream, ct) =>
        {
            ulong effRev = await ServerHandshakeAsync(stream, ClickHouseProtocolRevision.ClientRevision, consumeAddendum: true, ct);
            using ClickHouseWireReader reader = new(stream, 8192);
            using ClickHouseWireWriter writer = new(8192);

            // Q1: scalar 1 row via sync ExecuteScalar
            await ConsumeQueryPacketAsync(reader, effRev, compressed: false, ct);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Data);
            writer.WriteString(string.Empty);
            ClickHouseBlockEncoder.WriteDataBlock(
                writer,
                [new ClickHouseColumnSchema("n", "Nullable(Int32)", ClickHouseTypeDescriptor.Parse("Nullable(Int32)"))],
                new Dictionary<string, IClickHouseColumnSource>
                {
                    ["n"] = ClickHouseColumnSources.NullableInt32("n", new int?[] { null }),
                },
                1,
                effRev);
            writer.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);

            // Q2: Schema-only empty block followed by actual row -> reader closes early while server sends trailing Exception(60)
            await ConsumeQueryPacketAsync(reader, effRev, compressed: false, ct);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Data);
            writer.WriteString(string.Empty);
            ClickHouseBlockEncoder.WriteBlockInfo(writer);
            writer.WriteVarUInt(10); writer.WriteVarUInt(0);
            string[] colNames = ["u8", "i8", "u16", "i16", "u32", "u64", "i64", "f32", "f64", "s"];
            string[] colTypes = ["UInt8", "Int8", "UInt16", "Int16", "UInt32", "UInt64", "Int64", "Float32", "Float64", "String"];
            for (int c = 0; c < colNames.Length; c++)
            {
                writer.WriteString(colNames[c]);
                writer.WriteString(colTypes[c]);
                writer.WriteByte(0);
            }

            writer.WriteVarUInt(ClickHouseServerPacket.Data);
            writer.WriteString(string.Empty);
            ClickHouseBlockEncoder.WriteBlockInfo(writer);
            writer.WriteVarUInt(10); writer.WriteVarUInt(1);
            writer.WriteString("u8"); writer.WriteString("UInt8"); writer.WriteByte(0); writer.WriteByte(1);
            writer.WriteString("i8"); writer.WriteString("Int8"); writer.WriteByte(0); writer.WriteByte(2);
            writer.WriteString("u16"); writer.WriteString("UInt16"); writer.WriteByte(0); writer.WriteUInt16LE(3);
            writer.WriteString("i16"); writer.WriteString("Int16"); writer.WriteByte(0);
            Span<byte> i16Buf = writer.GetSpan(2);
            BinaryPrimitives.WriteInt16LittleEndian(i16Buf, -4);
            writer.Advance(2);
            writer.WriteString("u32"); writer.WriteString("UInt32"); writer.WriteByte(0); writer.WriteUInt32LE(5u);
            writer.WriteString("u64"); writer.WriteString("UInt64"); writer.WriteByte(0); writer.WriteUInt64LE(6UL);
            writer.WriteString("i64"); writer.WriteString("Int64"); writer.WriteByte(0); writer.WriteInt64LE(-7L);
            writer.WriteString("f32"); writer.WriteString("Float32"); writer.WriteByte(0); writer.WriteFloatLE(1.5f);
            writer.WriteString("f64"); writer.WriteString("Float64"); writer.WriteByte(0); writer.WriteDoubleLE(2.5d);
            writer.WriteString("s"); writer.WriteString("String"); writer.WriteByte(0); writer.WriteString("hi");

            writer.WriteVarUInt(ClickHouseServerPacket.Exception);
            writer.WriteInt32LE(60);
            writer.WriteString("ERR"); writer.WriteString("drain err"); writer.WriteString("t"); writer.WriteByte(0);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);

            // Q3: CreateColumnWriterAsync skips 0-column empty block before real schema block, then client disposes without EndWriteAsync
            await ConsumeQueryPacketAsync(reader, effRev, compressed: false, ct);
            writer.Reset();
            writer.WriteVarUInt(ClickHouseServerPacket.Data);
            writer.WriteString(string.Empty);
            ClickHouseBlockEncoder.WriteEmptyBlockHeader(writer);
            writer.WriteVarUInt(ClickHouseServerPacket.Data);
            writer.WriteString(string.Empty);
            ClickHouseBlockEncoder.WriteBlockInfo(writer);
            writer.WriteVarUInt(1); writer.WriteVarUInt(0);
            writer.WriteString("x"); writer.WriteString("Int32"); writer.WriteByte(0);
            await writer.FlushRawAsync(stream, ct);
            await stream.FlushAsync(ct);
        });

        using ClickHouseConnection syncConn = new($"Host=127.0.0.1:{server.Port};Compress=false;");
        syncConn.Open();

        // Sync ExecuteScalar returning DBNull -> null + DbCommand base overrides + empty CommandText on open connection
        using (ClickHouseCommand cmdScalar = syncConn.CreateCommand("SELECT NULL"))
        {
            DbCommand dbCmd = cmdScalar;
            dbCmd.Connection.Should().BeSameAs(syncConn);
            dbCmd.Connection = syncConn;
            dbCmd.Parameters.Should().BeSameAs(cmdScalar.Parameters);
            dbCmd.Transaction = null;
            dbCmd.CreateParameter().Should().BeOfType<ClickHouseParameter>();
            ((DbConnection)syncConn).CreateCommand().Should().BeOfType<ClickHouseCommand>();
            cmdScalar.ExecuteScalar().Should().BeNull();
        }

        using (ClickHouseCommand emptyOpen = new(syncConn, "   "))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => emptyOpen.ExecuteReaderAsync());
        }

        // InitializeSchema with empty block -> Read() -> GetFieldType for 10 types + IsDBNull + GetUtf8Span + Close + Dispose
        using (ClickHouseCommand cmdTypes = syncConn.CreateCommand("SELECT all"))
        {
            using DbDataReader reader = cmdTypes.ExecuteReader();
            reader.GetFieldType(0).Should().Be(typeof(byte));
            reader.GetFieldType(1).Should().Be(typeof(sbyte));
            reader.GetFieldType(2).Should().Be(typeof(ushort));
            reader.GetFieldType(3).Should().Be(typeof(short));
            reader.GetFieldType(4).Should().Be(typeof(uint));
            reader.GetFieldType(5).Should().Be(typeof(ulong));
            reader.GetFieldType(6).Should().Be(typeof(long));
            reader.GetFieldType(7).Should().Be(typeof(float));
            reader.GetFieldType(8).Should().Be(typeof(double));
            reader.GetFieldType(9).Should().Be(typeof(string));
            reader.Read().Should().BeTrue();
            reader.IsDBNull(9).Should().BeFalse();
            ((ClickHouseDataReader)reader).GetUtf8Span(9).ToArray().Should().Equal("hi"u8.ToArray());
            reader.Close();
            reader.IsClosed.Should().BeTrue();
            (await reader.ReadAsync()).Should().BeFalse();
        }

        // Unended ClickHouseColumnWriter.DisposeAsync marks connection Broken; calling command throws InvalidConnectionState; OpenAsync recovers!
        await using (ClickHouseColumnWriter unended = await syncConn.CreateColumnWriterAsync("INSERT INTO t FORMAT Native"))
        {
            await unended.WriteColumnsAsync(new Dictionary<string, IClickHouseColumnSource>(), 0);
        }
        syncConn.State.Should().Be(ConnectionState.Broken);
        ClickHouseException brokenEx = await Assert.ThrowsAsync<ClickHouseException>(() =>
            syncConn.CreateCommand("SELECT 1").ExecuteScalarAsync());
        brokenEx.ErrorCode.Should().Be(ClickHouseErrorCodes.InvalidConnectionState);
        await syncConn.OpenAsync();
        syncConn.State.Should().Be(ConnectionState.Open);
        syncConn.CreateCommand("SELECT NULL").ExecuteNonQuery().Should().Be(0);
    }
}
