using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.PostgresCdc;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.UpsertReferenceTable;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Networking.PostgresWire;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;

namespace Nealytics.Engine.Tests.Unit;

public sealed class PostgresCdcParanoidTests
{
    private static SourceMappingOptions ValidEventMapping(string projectId = "proj-a") => new()
    {
        Fields = new()
        {
            ["projectId"] = new() { Default = projectId },
            ["eventId"] = new() { Path = ["id"] },
            ["timestamp"] = new() { Path = ["created_at"] },
            ["tenantId"] = new() { Path = ["tenant_id"] },
            ["sessionId"] = new() { Path = ["session_id"] },
            ["eventType"] = new() { Path = ["op_name"] },
        },
    };

    private static PostgresCdcSourceOptions ValidSource(string name = "pg1", string projectId = "proj-a", string key = "srv-a") => new()
    {
        Name = name,
        Enabled = true,
        ProjectId = projectId,
        ProjectKey = key,
        Host = "127.0.0.1",
        Port = 5432,
        Database = "appdb",
        Username = "cdc_user",
        Password = "secret",
        SslMode = "verify-full",
        SlotName = "nealytics_slot",
        PublicationName = "nealytics_pub",
        Tables =
        [
            new()
            {
                Schema = "public",
                Table = "orders_log",
                KeyColumns = ["id"],
                TargetKind = "events",
                SourceMapping = ValidEventMapping(projectId),
            },
        ],
    };

    [Fact]
    public void PostgresLsnPgOutputDecoderAndRegistryEnforceProtocolFencesAndBounds()
    {
        // LSN parsing, formatting, comparisons, and PG epoch conversions.
        PostgresLsn parsed = PostgresLsn.Parse("1/A0B0C0D0");
        Assert.Equal("1/A0B0C0D0", parsed.ToString());
        Assert.True(parsed.CompareTo(PostgresLsn.Zero) > 0);
        DateTime ts = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(ts, PostgresLsn.FromPostgresMicroseconds(PostgresLsn.ToPostgresMicroseconds(ts)));
        foreach (string? badLsn in new[] { null, "", "abc", "0/", "/1", "0/1/2", "-1/0", "0/XYZ" })
        {
            Assert.False(PostgresLsn.TryParse(badLsn, out _));
        }
        Assert.Throws<FormatException>(() => PostgresLsn.Parse("invalid"));

        // PgOutput binary decoder covering Begin, Relation (and >1024 eviction), Insert, Update, Delete, Commit, Skips, and corruption rejections.
        PgOutputDecoder decoder = new();
        Assert.Throws<InvalidDataException>(() => decoder.Decode([]));
        Assert.Throws<InvalidDataException>(() => decoder.Decode([(byte)'?']));
        Assert.Throws<InvalidDataException>(() => decoder.Decode([(byte)'B', 1, 2]));
        Assert.Throws<InvalidDataException>(() => decoder.Decode([(byte)'C', 0, 1]));

        byte[] beginPayload = BuildBegin(0x100UL, ts, 42);
        PgOutputBegin bMsg = Assert.IsType<PgOutputBegin>(decoder.Decode(beginPayload));
        Assert.Equal(42u, bMsg.TransactionId);

        byte[] relPayload = BuildRelation(10, "public", "profiles", 100, ((byte)1, "id", 23u, -1), ((byte)0, "plan", 25u, -1));
        PgOutputRelationMessage rMsg = Assert.IsType<PgOutputRelationMessage>(decoder.Decode(relPayload));
        Assert.Equal(1, decoder.RelationCount);
        Assert.Equal("profiles", rMsg.Relation.Table);

        PgOutputChange ins = Assert.IsType<PgOutputChange>(decoder.Decode(
            BuildInsert(10, [('t', ""), ('t', "pro")])));
        Assert.Equal("insert", ins.Operation);
        Assert.Equal(string.Empty, ins.NewTuple![0].Value);
        Assert.Equal("pro", ins.NewTuple![1].Value);

        PgOutputChange updToast = Assert.IsType<PgOutputChange>(decoder.Decode(
            BuildUpdateWithOld(10, (byte)'K', [('t', "1"), ('n', null)], [('t', "1"), ('u', null)])));
        Assert.Equal("update", updToast.Operation);
        Assert.Equal(PgOutputTupleValueKind.UnchangedToast, updToast.NewTuple![1].Kind);

        PgOutputChange updNoOld = Assert.IsType<PgOutputChange>(decoder.Decode(
            BuildUpdateNoOld(10, [('t', "1"), ('u', null)])));
        Assert.Null(updNoOld.OldTuple);

        PgOutputChange del = Assert.IsType<PgOutputChange>(decoder.Decode(
            BuildDelete(10, (byte)'O', [('t', "1"), ('n', null)])));
        Assert.Equal("delete", del.Operation);
        Assert.Null(del.OldTuple![1].Value);

        PgOutputCommit cMsg = Assert.IsType<PgOutputCommit>(decoder.Decode(BuildCommit(0x120UL, 0x130UL, ts)));
        Assert.Equal(0x130UL, cMsg.EndLsn.Value);

        Assert.IsType<PgOutputSkipped>(decoder.Decode([(byte)'T']));
        Assert.IsType<PgOutputSkipped>(decoder.Decode([(byte)'O']));
        Assert.IsType<PgOutputSkipped>(decoder.Decode([(byte)'Y']));
        Assert.IsType<PgOutputSkipped>(decoder.Decode([(byte)'M']));
        Assert.Throws<InvalidDataException>(() => decoder.Decode(BuildInsert(999, [('t', "1")])));

        // Relation column bound: 1024 accepted, 1025 rejected; cache at exact 1024 retains updates to existing IDs and evicts on new ID.
        PgOutputDecoder exactCapDecoder = new();
        (byte Flags, string Name, uint Oid, int Mod)[] maxCols = Enumerable.Range(0, 1_024)
            .Select(i => ((byte)0, $"c{i}", 25u, -1)).ToArray();
        exactCapDecoder.Decode(BuildRelation(1, "public", "wide_ok", 0, maxCols));
        (byte Flags, string Name, uint Oid, int Mod)[] overCols = Enumerable.Range(0, 1_025)
            .Select(i => ((byte)0, $"c{i}", 25u, -1)).ToArray();
        Assert.Throws<InvalidDataException>(() => exactCapDecoder.Decode(BuildRelation(2, "public", "wide_bad", 0, overCols)));

        for (uint rid = 2; rid <= PgOutputDecoder.MaxCachedRelations; rid++)
        {
            exactCapDecoder.Decode(BuildRelation(rid, "public", $"t_{rid}", 0, ((byte)1, "id", 23u, -1)));
        }
        Assert.Equal(PgOutputDecoder.MaxCachedRelations, exactCapDecoder.RelationCount);
        exactCapDecoder.Decode(BuildRelation(2, "public", "t_2", 0, ((byte)1, "id", 23u, -1)));
        Assert.Equal(PgOutputDecoder.MaxCachedRelations, exactCapDecoder.RelationCount);
        exactCapDecoder.Decode(BuildRelation(999_999, "public", "t_overflow", 0, ((byte)1, "id", 23u, -1)));
        Assert.Equal(1, exactCapDecoder.RelationCount);

        // Invalid UTF-8 bytes in tuple fail-closed.
        using (MemoryStream badUtf8 = new())
        {
            badUtf8.WriteByte((byte)'I');
            byte[] u4 = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(u4, 999_999);
            badUtf8.Write(u4);
            badUtf8.WriteByte((byte)'N');
            badUtf8.Write([0, 1, (byte)'t', 0, 0, 0, 2, 0xFF, 0xFE]);
            Assert.Throws<DecoderFallbackException>(() => exactCapDecoder.Decode(badUtf8.ToArray()));
        }

        // Registry validation: bounds, identifiers (anti-SQL-injection), TLS fences, rollup fence, reference_table checks.
        TelemetryEngineOptions baseOpts = new()
        {
            AdminReloadKey = "reload-secret",
            IngestionKeys =
            [
                new() { Key = "srv-a", Scope = "server", ProjectId = "proj-a" },
                new() { Key = "pub-a", Scope = "public", ProjectId = "proj-a" },
                new() { Key = "srv-b", Scope = "server", ProjectId = "proj-b" },
            ],
            ProjectSchemas =
            [
                new()
                {
                    ProjectId = "proj-a",
                    ReferenceTables =
                    [
                        new() { Name = "profiles", JoinColumn = "user_id", Attributes = [new() { Name = "plan" }] },
                    ],
                },
                new() { ProjectId = "proj-b" },
            ],
        };
        ApiKeyValidator keys = new(Options.Create(baseOpts), LoggerFactory.Create(_ => { }).CreateLogger<ApiKeyValidator>());
        ProjectCatalog catalog = new(baseOpts, ProjectContext.Compile("proj-a", baseOpts));

        TelemetryEngineOptions sixteen = WithCdc(baseOpts, true, Enumerable.Range(1, 16)
            .Select(i => ValidSource($"pg{i}")).ToList());
        Assert.Equal(16, new PostgresCdcSourceRegistry(sixteen, keys, catalog).Count);

        Assert.Throws<InvalidOperationException>(() => new PostgresCdcSourceRegistry(
            WithCdc(baseOpts, false, [ValidSource()]), keys, catalog));
        Assert.Throws<InvalidOperationException>(() => new PostgresCdcSourceRegistry(
            WithCdc(baseOpts, true, Enumerable.Range(1, 17).Select(i => ValidSource($"pg{i}")).ToList()), keys, catalog));

        PostgresCdcSourceOptions refOnlySource = new()
        {
            Name = "pgref",
            ProjectId = "proj-a",
            ProjectKey = "srv-a",
            Host = "127.0.0.1",
            Database = "db",
            Username = "u",
            Password = "p",
            SlotName = "ref_slot",
            PublicationName = "ref_pub",
            Tables =
            [
                new()
                {
                    Schema = "public",
                    Table = "profiles",
                    KeyColumns = ["id"],
                    TargetKind = "reference_table",
                    ReferenceTable = "profiles",
                    StaticTenantId = "tenant-1",
                    AttributeColumns = new() { ["plan"] = "plan_col" },
                },
            ],
        };
        TelemetryEngineOptions refRollup = WithCdc(baseOpts, true, [refOnlySource]);
        refRollup.EnableAnalyticsRollupPlanning = true;
        refRollup.AnalyticsRollupSourceIsAppendOnly = true;
        Assert.Equal(1, new PostgresCdcSourceRegistry(refRollup, keys, catalog).Count);

        TelemetryEngineOptions eventRollup = WithCdc(baseOpts, true, [ValidSource()]);
        eventRollup.EnableAnalyticsRollupPlanning = true;
        eventRollup.AnalyticsRollupSourceIsAppendOnly = true;
        Assert.Throws<InvalidOperationException>(() => new PostgresCdcSourceRegistry(eventRollup, keys, catalog));

        PostgresCdcSourceOptions[] badSources =
        [
            ValidSource("bad/name"),
            ValidSource("pg1", "proj-a", "pub-a"),
            ValidSource("pg1", "proj-a", "srv-b"),
            WithMut(ValidSource(), s => s.Port = 0),
            WithMut(ValidSource(), s => { s.SslMode = "disable"; s.AllowInsecurePlaintext = false; }),
            WithMut(ValidSource(), s => s.SlotName = "slot; DROP TABLE users"),
            WithMut(ValidSource(), s => s.PublicationName = "123bad"),
            WithMut(ValidSource(), s => s.SnapshotBatchSize = 10_001),
            WithMut(ValidSource(), s => s.PollIdleMs = 49),
            WithMut(ValidSource(), s => s.PoisonPolicy = "quarantine"),
            WithMut(ValidSource(), s => s.Tables[0].Table = "tbl\"; --"),
            WithMut(ValidSource(), s => s.Tables[0].KeyColumns = []),
            WithMut(ValidSource(), s => s.Tables = []),
            WithMut(refOnlySource, s => { s.Tables[0].StaticTenantId = ""; s.Tables[0].TenantIdColumn = ""; }),
            WithMut(refOnlySource, s => { s.Tables[0].TenantIdColumn = "ten_col"; }),
            WithMut(refOnlySource, s => s.Tables[0].AttributeColumns = new() { ["undeclared_attr"] = "col" }),
        ];
        foreach (PostgresCdcSourceOptions bad in badSources)
        {
            Assert.Throws<InvalidOperationException>(() => new PostgresCdcSourceRegistry(
                WithCdc(baseOpts, true, [bad]), keys, catalog));
        }

        Assert.Contains("topology:PostgresCdcSources", ReloadCompatibilityGuard.Check(sixteen, catalog.Storage, baseOpts, catalog.Storage));
        Assert.Empty(ReloadCompatibilityGuard.Check(sixteen, catalog.Storage, sixteen, catalog.Storage));
    }

    [Fact]
    public async Task PostgresWireConnectionSupportsVerifyFullCustomCa1ByteFragmentationAndRefusesAllCryptoDowngrades()
    {
        // Generate ephemeral Root CA + leaf cert (SAN 127.0.0.1), Rogue CA + leaf cert, and wrong-SAN leaf cert (10.0.0.99).
        using X509Certificate2 rootCa = CreateRootCa("Nealytics Test Root CA");
        using X509Certificate2 rogueCa = CreateRootCa("Rogue Attacker CA");
        using X509Certificate2 validLeaf = SignLeafCert(rootCa, IPAddress.Loopback);
        using X509Certificate2 rogueLeaf = SignLeafCert(rogueCa, IPAddress.Loopback);
        using X509Certificate2 wrongSanLeaf = SignLeafCert(rootCa, IPAddress.Parse("10.0.0.99"));

        string caPemFile = Path.Combine(Path.GetTempPath(), $"nealytics-e16-ca-{Guid.NewGuid():N}.pem");
        File.WriteAllText(caPemFile, rootCa.ExportCertificatePem());

        X509Certificate2 activeServerCert = validLeaf;
        string serverMode = "scram";
        string saslAttack = "none";
        bool refuseSsl = false;

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));

        Task serverLoop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(cts.Token); }
                catch (OperationCanceledException) { break; }
                _ = Task.Run(async () =>
                {
                    await using NetworkStream net = tcp.GetStream();
                    Stream s = net;
                    byte[] lenBuf = new byte[8];
                    await ReadExactly(s, lenBuf);
                    int len = BinaryPrimitives.ReadInt32BigEndian(lenBuf.AsSpan(0, 4));
                    int code = BinaryPrimitives.ReadInt32BigEndian(lenBuf.AsSpan(4, 4));
                    if (code == 80_877_103)
                    {
                        if (refuseSsl)
                        {
                            await s.WriteAsync(new byte[] { (byte)'N' });
                            return;
                        }
                        await s.WriteAsync(new byte[] { (byte)'S' });
                        SslStream ssl = new(s, false);
                        await ssl.AuthenticateAsServerAsync(activeServerCert);
                        s = ssl;
                        await ReadExactly(s, lenBuf);
                        len = BinaryPrimitives.ReadInt32BigEndian(lenBuf.AsSpan(0, 4));
                    }
                    if (len > 8)
                    {
                        byte[] rest = new byte[len - 8];
                        await ReadExactly(s, rest);
                    }

                    if (serverMode == "scram")
                    {
                        if (saslAttack == "wrong_mech")
                        {
                            await SendDripFrame(s, (byte)'R', [0, 0, 0, 10, .. Encoding.ASCII.GetBytes("SCRAM-SHA-1\0\0")]);
                            return;
                        }
                        await SendDripFrame(s, (byte)'R', [0, 0, 0, 10, .. Encoding.ASCII.GetBytes("SCRAM-SHA-256\0\0")]);
                        (_, byte[] initPayload) = await ReadFrame(s);
                        int nul = Array.IndexOf(initPayload, (byte)0);
                        int cLen = BinaryPrimitives.ReadInt32BigEndian(initPayload.AsSpan(nul + 1, 4));
                        string cFirst = Encoding.UTF8.GetString(initPayload.AsSpan(nul + 5, cLen));
                        string cFirstBare = cFirst[3..];
                        string cNonce = cFirstBare[5..];
                        byte[] salt = Encoding.UTF8.GetBytes("fixedsalt1234567");
                        string sFirst = saslAttack switch
                        {
                            "bad_nonce" => $"r=wrong{cNonce},s={Convert.ToBase64String(salt)},i=4096",
                            "zero_server_nonce" => $"r={cNonce},s={Convert.ToBase64String(salt)},i=4096",
                            "bad_iter" => $"r={cNonce}srv,s={Convert.ToBase64String(salt)},i=0",
                            _ => $"r={cNonce}servernonce,s={Convert.ToBase64String(salt)},i=4096",
                        };
                        await SendDripFrame(s, (byte)'R', [0, 0, 0, 11, .. Encoding.UTF8.GetBytes(sFirst)]);

                        (_, byte[] finalPayload) = await ReadFrame(s);
                        if (saslAttack == "skip_final")
                        {
                            await SendDripFrame(s, (byte)'R', [0, 0, 0, 0]);
                            await SendDripFrame(s, (byte)'Z', [(byte)'I']);
                            return;
                        }
                        string cFinal = Encoding.UTF8.GetString(finalPayload);
                        string cFinalNoProof = cFinal[..cFinal.IndexOf(",p=", StringComparison.Ordinal)];
                        string authMsg = cFirstBare + "," + sFirst + "," + cFinalNoProof;
                        byte[] salted = Rfc2898DeriveBytes.Pbkdf2("pg-pass"u8, salt, 4096, HashAlgorithmName.SHA256, 32);
                        byte[] sKey = HMACSHA256.HashData(salted, "Server Key"u8);
                        byte[] sSig = HMACSHA256.HashData(sKey, Encoding.UTF8.GetBytes(authMsg));
                        if (saslAttack == "corrupt_sig") sSig[0] ^= 0xFF;
                        await SendDripFrame(s, (byte)'R', [0, 0, 0, 12, .. Encoding.UTF8.GetBytes("v=" + Convert.ToBase64String(sSig))]);
                        await SendDripFrame(s, (byte)'R', [0, 0, 0, 0]);
                        await SendDripFrame(s, (byte)'N', [.. Encoding.ASCII.GetBytes("Mnotice\0\0")]);
                        await SendDripFrame(s, (byte)'S', [.. Encoding.ASCII.GetBytes("TimeZone\0UTC\0")]);
                        await SendDripFrame(s, (byte)'Z', [(byte)'I']);

                        (byte qTag, _) = await ReadFrame(s);
                        if (qTag == (byte)'Q')
                        {
                            // Send interleaved ParameterStatus/Notice/RowDesc/DataRow in tiny fragments!
                            await SendDripFrame(s, (byte)'T', BuildRowDesc("col1", "col2"));
                            await SendDripFrame(s, (byte)'D', BuildDataRow("hello", null));
                            await SendDripFrame(s, (byte)'D', BuildDataRow("world", "x"));
                            await SendDripFrame(s, (byte)'C', Encoding.ASCII.GetBytes("SELECT 2\0"));
                            await SendDripFrame(s, (byte)'Z', [(byte)'I']);
                        }
                    }
                    else if (serverMode == "md5")
                    {
                        await SendDripFrame(s, (byte)'R', [0, 0, 0, 5, 1, 2, 3, 4]);
                        (_, byte[] pw) = await ReadFrame(s);
                        Assert.StartsWith("md5", Encoding.ASCII.GetString(pw).TrimEnd('\0'));
                        await SendDripFrame(s, (byte)'R', [0, 0, 0, 0]);
                        await SendDripFrame(s, (byte)'Z', [(byte)'I']);
                    }
                    else if (serverMode == "cleartext")
                    {
                        await SendDripFrame(s, (byte)'R', [0, 0, 0, 3]);
                        (_, byte[] pw) = await ReadFrame(s);
                        Assert.Equal("pg-pass", Encoding.UTF8.GetString(pw).TrimEnd('\0'));
                        await SendDripFrame(s, (byte)'R', [0, 0, 0, 0]);
                        await SendDripFrame(s, (byte)'Z', [(byte)'I']);
                    }
                });
            }
        });

        try
        {
            // 1. SslMode = "verify-full" with matching custom CA PEM + fragmented SCRAM-SHA-256 + Query maxRows check.
            activeServerCert = validLeaf;
            serverMode = "scram";
            saslAttack = "none";
            await using (PostgresWireConnection conn = await PostgresWireConnection.ConnectAsync(
                "127.0.0.1", port, "db", "usr", "pg-pass", "verify-full", caPemFile, false, cts.Token))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => conn.QueryAsync("SELECT 1", 1, cts.Token));
            }
            await using (PostgresWireConnection connOk = await PostgresWireConnection.ConnectAsync(
                "127.0.0.1", port, "db", "usr", "pg-pass", "verify-full", caPemFile, false, cts.Token))
            {
                PostgresQueryResult res = await connOk.QueryAsync("SELECT 2", 10, cts.Token);
                Assert.Equal(["col1", "col2"], res.Columns);
                Assert.Equal(2, res.Rows.Count);
                Assert.Null(res.Rows[0][1]);
            }

            // 2. Rogue CA leaf MUST be rejected by verify-full + custom CA!
            activeServerCert = rogueLeaf;
            await Assert.ThrowsAsync<AuthenticationException>(() =>
                PostgresWireConnection.ConnectAsync("127.0.0.1", port, "db", "usr", "pg-pass", "verify-full", caPemFile, false, cts.Token));

            // 3. Wrong SAN (10.0.0.99 != 127.0.0.1) signed by valid CA MUST STILL be rejected by verify-full!
            activeServerCert = wrongSanLeaf;
            await Assert.ThrowsAsync<AuthenticationException>(() =>
                PostgresWireConnection.ConnectAsync("127.0.0.1", port, "db", "usr", "pg-pass", "verify-full", caPemFile, false, cts.Token));
            activeServerCert = validLeaf;

            // 4. SCRAM attack matrix: wrong_mech, bad_nonce, zero_server_nonce, bad_iter, skip_final, corrupt_sig!
            foreach (string atk in new[] { "wrong_mech", "bad_nonce", "zero_server_nonce", "bad_iter", "skip_final", "corrupt_sig" })
            {
                saslAttack = atk;
                await Assert.ThrowsAnyAsync<AuthenticationException>(() =>
                    PostgresWireConnection.ConnectAsync("127.0.0.1", port, "db", "usr", "pg-pass", "require", null, false, cts.Token));
            }
            saslAttack = "none";

            // 5. Refused SSLRequest fails closed!
            refuseSsl = true;
            await Assert.ThrowsAsync<AuthenticationException>(() =>
                PostgresWireConnection.ConnectAsync("127.0.0.1", port, "db", "usr", "pg-pass", "require", null, false, cts.Token));
            refuseSsl = false;

            // 6. Plaintext MD5 & Cleartext auth paths.
            serverMode = "md5";
            await using (PostgresWireConnection md5Conn = await PostgresWireConnection.ConnectAsync(
                "127.0.0.1", port, "db", "usr", "pg-pass", "disable", null, false, cts.Token))
            {
                Assert.NotNull(md5Conn);
            }
            serverMode = "cleartext";
            await using (PostgresWireConnection clrConn = await PostgresWireConnection.ConnectAsync(
                "127.0.0.1", port, "db", "usr", "pg-pass", "disable", null, false, cts.Token))
            {
                Assert.NotNull(clrConn);
            }
        }
        finally
        {
            cts.Cancel();
            await serverLoop;
            if (File.Exists(caPemFile)) File.Delete(caPemFile);
        }
    }

    [Fact]
    public async Task WorkerCompositeKeysetTransactionsAbortedTxIsolationKeepaliveHoldbackQuarantineReplayAndEndpointIsolation()
    {
        string walDir = Path.Combine(Path.GetTempPath(), "nealytics-e16-worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(walDir);
        try
        {
            // Checkpoint exclusivity + tamper detection.
            using (PostgresCdcCheckpointStore s1 = new(walDir))
            {
                Assert.Throws<IOException>(() => new PostgresCdcCheckpointStore(walDir));
                s1.SaveTableSnapshotProgress("pg1", "public", "t1", "in_progress", ["10"], DateTime.UtcNow);
                s1.SaveConfirmedFlushLsn("pg1", 0x500UL, DateTime.UtcNow);
                Assert.Equal(0x500UL, s1.Get("pg1").ConfirmedFlushLsn);
            }
            string cpFile = Path.Combine(walDir, "postgres-cdc", "checkpoints.json");
            byte[] tamperedCp = Encoding.UTF8.GetBytes(File.ReadAllText(cpFile).Replace("in_progress", "tampered", StringComparison.Ordinal));
            File.WriteAllBytes(cpFile, tamperedCp);
            Assert.Throws<InvalidDataException>(() => new PostgresCdcCheckpointStore(walDir));
            File.Delete(cpFile);

            StubRefWriter refWriter = new();
            StubSessionFactory sessionFactory = new();
            await using CdcWebFactory web = new(walDir, sessionFactory, refWriter);
            using HttpClient client = web.CreateClient();

            PostgresCdcCoordinator coord = web.Services.GetRequiredService<PostgresCdcCoordinator>();
            PostgresCdcWorker worker = coord.FindWorker("pg-a")!;

            // Verify composite tuple keyset SQL generation with single-quote escaping!
            string keysetSql = PostgresCdcWorker.BuildKeysetSnapshotSql(worker.Source.Tables[0], ["o'1", "42"], 2);
            Assert.Contains("WHERE (\"ten_id\", \"seq_id\") > ('o''1', '42') ORDER BY \"ten_id\" ASC, \"seq_id\" ASC LIMIT 2", keysetSql);

            // Session 1:
            // - Snapshot processes multi-page composite keyset + 1 poison event -> Quarantined!
            // - Logical TX1 commits reference update (TOAST 'u' skipped) + event delete -> LSN = 0x200!
            // - Keepalive 'k' arriving BEFORE TX2 commit MUST report 0x200 (NEVER 0x290)!
            // - Logical TX2 begins & sends an Insert, then disconnects BEFORE Commit (aborted/uncommitted TX)!
            sessionFactory.ScriptSessionMode = 1;
            await worker.ExecuteSessionAsync(CancellationToken.None);

            PostgresCdcCheckpointStore hostCp = web.Services.GetRequiredService<PostgresCdcCheckpointStore>();
            Assert.Equal(0x200UL, hostCp.Get("pg-a").ConfirmedFlushLsn);
            Assert.Contains(0x200UL, sessionFactory.ReportedFlushLsns);
            Assert.DoesNotContain(0x290UL, sessionFactory.ReportedFlushLsns);
            Assert.Equal(2, refWriter.Written.Count);
            Assert.Equal("gold", refWriter.Written[0].Value);
            Assert.Equal("platinum", refWriter.Written[1].Value);
            Assert.DoesNotContain(refWriter.Written, r => r.Value == "uncommitted_phantom");

            // Session 2: Simulate downstream failure on TX commit -> LSN stays pinned at 0x200!
            sessionFactory.ScriptSessionMode = 2;
            refWriter.ThrowOnWrite = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ExecuteSessionAsync(CancellationToken.None));
            Assert.Equal(0x200UL, hostCp.Get("pg-a").ConfirmedFlushLsn);
            refWriter.ThrowOnWrite = false;

            // Session 3: Reconnects from 0x200, executes TX cleanly including Delete ('clear_attributes') -> LSN = 0x400!
            sessionFactory.ScriptSessionMode = 3;
            await worker.ExecuteSessionAsync(CancellationToken.None);
            Assert.Equal(0x400UL, hostCp.Get("pg-a").ConfirmedFlushLsn);
            Assert.Contains(refWriter.Written, r => r.Attribute == "tier" && r.Value == string.Empty);

            // Verify "postgres_cdc" quarantine entry exists, lists cleanly with ?sourceKind=postgres_cdc, and attempts replay via QuarantineReplayer!
            QuarantineStore hostQ = web.Services.GetRequiredService<QuarantineStore>();
            QuarantinePageResponse qPage = hostQ.List("proj-a", 10, Guid.Empty, "postgres_cdc");
            Assert.Single(qPage.Items);
            Guid qId = qPage.Items[0].QuarantineId;
            using (HttpRequestMessage replayReq = new(HttpMethod.Post, $"/api/v1/telemetry/quarantine/{qId}/replay"))
            {
                replayReq.Headers.Add("X-Project-Key", "srv-a");
                using HttpResponseMessage replayResp = await client.SendAsync(replayReq);
                // Replayer finds "pg-a:public.ev_src" mapping and validates payload -> 422 because ev_id was intentionally "bad-guid"!
                Assert.Equal(HttpStatusCode.UnprocessableEntity, replayResp.StatusCode);
            }

            // Cross-project & auth endpoint checks.
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/telemetry/sources/postgres")).StatusCode);
            using (HttpRequestMessage pub = new(HttpMethod.Get, "/api/v1/telemetry/sources/postgres"))
            {
                pub.Headers.Add("X-Project-Key", "pub-a");
                Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(pub)).StatusCode);
            }
            using (HttpRequestMessage cross = new(HttpMethod.Get, "/api/v1/telemetry/sources/postgres/pg-a/health"))
            {
                cross.Headers.Add("X-Project-Key", "srv-b");
                Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(cross)).StatusCode);
            }
            using (HttpRequestMessage okList = new(HttpMethod.Get, "/api/v1/telemetry/sources/postgres"))
            {
                okList.Headers.Add("X-Project-Key", "srv-a");
                using HttpResponseMessage resp = await client.SendAsync(okList);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                PostgresCdcSourceListResponse body = JsonSerializer.Deserialize(
                    await resp.Content.ReadAsStringAsync(), TelemetryAotContext.Default.PostgresCdcSourceListResponse)!;
                Assert.Single(body.Sources);
                Assert.Equal("0/400", body.Sources[0].ConfirmedFlushLsn);
            }
        }
        finally
        {
            if (Directory.Exists(walDir)) Directory.Delete(walDir, true);
        }
    }

    [Fact]
    public async Task CoordinatorHostedLoopBacksOffOnFailureRecoversAndStopsCleanly()
    {
        string walDir = Path.Combine(Path.GetTempPath(), "nealytics-e16-loop-" + Guid.NewGuid().ToString("N"));
        try
        {
            StubRefWriter refWriter = new();
            BlockingLoopSessionFactory sessionFactory = new();
            await using CdcLoopWebFactory web = new(walDir, sessionFactory, refWriter);
            PostgresCdcCoordinator coord = web.Services.GetRequiredService<PostgresCdcCoordinator>();
            coord.AutoStartHostedLoop = true;
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            await coord.StartAsync(cts.Token);
            bool reachedBackoffThenWaiting = false;
            DateTime deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline)
            {
                PostgresCdcSourceHealthResponse? snap = coord.Snapshot("pg-a", "proj-a");
                if (snap is not null && Volatile.Read(ref sessionFactory.ConnectAttempts) >= 2 && snap.State == "streaming")
                {
                    reachedBackoffThenWaiting = true;
                    break;
                }
                await Task.Delay(15);
            }
            Assert.True(reachedBackoffThenWaiting);
            await coord.StopAsync(CancellationToken.None);
            Assert.Equal("stopped", coord.Snapshot("pg-a", "proj-a")!.State);
        }
        finally
        {
            if (Directory.Exists(walDir)) Directory.Delete(walDir, true);
        }
    }

    private sealed class BlockingLoopSessionFactory : IPostgresCdcSessionFactory
    {
        public int ConnectAttempts;
        public Task<IPostgresQuerySession> ConnectQueryAsync(CompiledPostgresCdcSource source, CancellationToken cancellationToken) =>
            Task.FromResult<IPostgresQuerySession>(new EmptyQuerySess());

        public Task<IPostgresReplicationSession> ConnectReplicationAsync(CompiledPostgresCdcSource source, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref ConnectAttempts) == 1)
            {
                throw new InvalidOperationException("transient_pg_down");
            }
            return Task.FromResult<IPostgresReplicationSession>(new WaitCancelReplSess());
        }

        private sealed class EmptyQuerySess : IPostgresQuerySession
        {
            public Task<PostgresQueryResult> QueryAsync(string sql, int maxRows, CancellationToken cancellationToken) =>
                Task.FromResult(new PostgresQueryResult(["ten_id", "seq_id", "id", "created_at", "session_id", "op_name"], []));
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class WaitCancelReplSess : IPostgresReplicationSession
        {
            public Task<(string SystemId, PostgresLsn XLogPos)> IdentifySystemAsync(CancellationToken cancellationToken) =>
                Task.FromResult(("sys-loop", new PostgresLsn(0x10UL)));
            public Task<PostgresLsn?> EnsureLogicalSlotAsync(string slotName, bool autoCreateSlot, CancellationToken cancellationToken) =>
                Task.FromResult<PostgresLsn?>(new PostgresLsn(0x10UL));
            public Task StartReplicationAsync(string slotName, PostgresLsn startLsn, string publicationName, CancellationToken cancellationToken) =>
                Task.CompletedTask;
            public async Task<PostgresReplicationCopyMessage?> ReadCopyMessageAsync(CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return null;
            }
            public Task SendStandbyStatusUpdateAsync(PostgresLsn writeLsn, PostgresLsn flushLsn, PostgresLsn applyLsn, DateTime utcNow, bool replyRequested, CancellationToken cancellationToken) =>
                Task.CompletedTask;
            public Task SendCopyDoneAndTerminateAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class CdcLoopWebFactory(
        string walDir,
        BlockingLoopSessionFactory sessionFactory,
        StubRefWriter refWriter) : NoDatabaseWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:WriteAheadLogDirectory", walDir);
            builder.UseSetting("TelemetryEngine:EnablePostgresCdc", "true");
            builder.UseSetting("TelemetryEngine:MaxInsertRetries", "1");
            builder.UseSetting("TelemetryEngine:RetryBackoffCeilingMs", "50");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Key", "srv-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Name", "pg-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:ProjectKey", "srv-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Host", "127.0.0.1");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Database", "db");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Username", "u");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Password", "p");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:SslMode", "require");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:SlotName", "slot_a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:PublicationName", "pub_a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:PollIdleMs", "50");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:Schema", "public");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:Table", "ev_src");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:KeyColumns:0", "ten_id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:TargetKind", "events");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:projectId:Default", "proj-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:eventId:Path:0", "id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:timestamp:Path:0", "created_at");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:tenantId:Path:0", "ten_id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:sessionId:Path:0", "session_id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:eventType:Path:0", "op_name");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPostgresCdcSessionFactory>();
                services.RemoveAll<IReferenceAttributeWriter>();
                services.RemoveAll<PostgresCdcCoordinator>();
                services.AddSingleton<IPostgresCdcSessionFactory>(sessionFactory);
                services.AddSingleton<IReferenceAttributeWriter>(refWriter);
                services.AddSingleton(provider =>
                {
                    return new PostgresCdcCoordinator(
                        provider.GetRequiredService<PostgresCdcSourceRegistry>(),
                        provider.GetRequiredService<IPostgresCdcSessionFactory>(),
                        provider.GetRequiredService<PostgresCdcCheckpointStore>(),
                        provider.GetRequiredService<DurableIngestDispatcher>(),
                        provider.GetRequiredService<IReferenceAttributeWriter>(),
                        provider.GetRequiredService<Infrastructure.Query.AnalyticsResultCache>(),
                        provider.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value,
                        provider.GetRequiredService<ILoggerFactory>(),
                        provider.GetService<QuarantineStore>())
                    {
                        AutoStartHostedLoop = false,
                    };
                });
            });
        }
    }

    private sealed class StubRefWriter : IReferenceAttributeWriter
    {
        public bool ThrowOnWrite { get; set; }
        public List<ReferenceAttributeRow> Written { get; } = [];
        public Task WriteAsync(string projectId, IReadOnlyList<ReferenceAttributeRow> rows, DateTime updatedAt, CancellationToken cancellationToken)
        {
            if (ThrowOnWrite) throw new InvalidOperationException("downstream_clickhouse_failure");
            Written.AddRange(rows);
            return Task.CompletedTask;
        }
    }

    private sealed class StubSessionFactory : IPostgresCdcSessionFactory
    {
        public int ScriptSessionMode { get; set; } = 1;
        public List<ulong> ReportedFlushLsns { get; } = [];

        public Task<IPostgresQuerySession> ConnectQueryAsync(CompiledPostgresCdcSource source, CancellationToken cancellationToken) =>
            Task.FromResult<IPostgresQuerySession>(new QuerySess());

        public Task<IPostgresReplicationSession> ConnectReplicationAsync(CompiledPostgresCdcSource source, CancellationToken cancellationToken) =>
            Task.FromResult<IPostgresReplicationSession>(new ReplSess(this));

        private sealed class QuerySess : IPostgresQuerySession
        {
            public Task<PostgresQueryResult> QueryAsync(string sql, int maxRows, CancellationToken cancellationToken)
            {
                if (sql.Contains("\"ev_src\"", StringComparison.Ordinal))
                {
                    if (!sql.Contains("WHERE", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new PostgresQueryResult(
                            ["ten_id", "seq_id", "id", "created_at", "session_id", "op_name"],
                            [["t1", "1", "bad-guid", "2026-06-01 00:00:00+00", "s1", "view"]]));
                    }
                    return Task.FromResult(new PostgresQueryResult(["ten_id", "seq_id", "id", "created_at", "session_id", "op_name"], []));
                }
                if (!sql.Contains("WHERE", StringComparison.Ordinal))
                {
                    return Task.FromResult(new PostgresQueryResult(
                        ["id", "tenant_id", "tier_col", "bio_col"],
                        [["u1", "t1", "gold", "b1"]]));
                }
                return Task.FromResult(new PostgresQueryResult(["id", "tenant_id", "tier_col", "bio_col"], []));
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class ReplSess(StubSessionFactory owner) : IPostgresReplicationSession
        {
            private int _step;
            private readonly DateTime _t = new(2026, 6, 1, 1, 0, 0, DateTimeKind.Utc);

            public Task<(string SystemId, PostgresLsn XLogPos)> IdentifySystemAsync(CancellationToken cancellationToken) =>
                Task.FromResult(("sys-1", new PostgresLsn(0x100UL)));

            public Task<PostgresLsn?> EnsureLogicalSlotAsync(string slotName, bool autoCreateSlot, CancellationToken cancellationToken) =>
                Task.FromResult<PostgresLsn?>(new PostgresLsn(0x100UL));

            public Task StartReplicationAsync(string slotName, PostgresLsn startLsn, string publicationName, CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public Task<PostgresReplicationCopyMessage?> ReadCopyMessageAsync(CancellationToken cancellationToken)
            {
                _step++;
                if (owner.ScriptSessionMode == 1)
                {
                    return _step switch
                    {
                        1 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x180UL), new PostgresLsn(0x180UL), _t, false, BuildBegin(0x200UL, _t, 1))),
                        2 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x180UL), new PostgresLsn(0x180UL), _t, false,
                            BuildRelation(1, "public", "profiles", 0, ((byte)1, "id", 25u, -1), ((byte)0, "tenant_id", 25u, -1), ((byte)0, "tier_col", 25u, -1)))),
                        // Update with TOAST 'u' on tenant_id recovered from OldTuple + tier_col='platinum' committed at 0x200!
                        3 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x190UL), new PostgresLsn(0x190UL), _t, false,
                            BuildUpdateWithOld(1, (byte)'O', [('t', "u1"), ('t', "t1"), ('t', "gold")], [('t', "u1"), ('u', null), ('t', "platinum")]))),
                        4 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x200UL), new PostgresLsn(0x200UL), _t, false, BuildCommit(0x200UL, 0x200UL, _t))),
                        // Keepalive asking for reply -> must report 0x200!
                        5 => Task.FromResult<PostgresReplicationCopyMessage?>(new(false, PostgresLsn.Zero, new PostgresLsn(0x250UL), _t, true, [])),
                        // Uncommitted Begin + Insert followed by disconnect (null EOF) BEFORE Commit!
                        6 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x280UL), new PostgresLsn(0x290UL), _t, false, BuildBegin(0x290UL, _t, 2))),
                        7 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x290UL), new PostgresLsn(0x290UL), _t, false,
                            BuildInsert(1, [('t', "u99"), ('t', "t1"), ('t', "uncommitted_phantom")]))),
                        _ => Task.FromResult<PostgresReplicationCopyMessage?>(null),
                    };
                }
                if (owner.ScriptSessionMode == 2)
                {
                    return _step switch
                    {
                        1 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x280UL), new PostgresLsn(0x300UL), _t, false, BuildBegin(0x300UL, _t, 3))),
                        2 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x280UL), new PostgresLsn(0x300UL), _t, false,
                            BuildRelation(1, "public", "profiles", 0, ((byte)1, "id", 25u, -1), ((byte)0, "tenant_id", 25u, -1), ((byte)0, "tier_col", 25u, -1)))),
                        3 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x290UL), new PostgresLsn(0x300UL), _t, false,
                            BuildInsert(1, [('t', "u2"), ('t', "t1"), ('t', "silver")]))),
                        4 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x300UL), new PostgresLsn(0x300UL), _t, false, BuildCommit(0x300UL, 0x300UL, _t))),
                        _ => Task.FromResult<PostgresReplicationCopyMessage?>(null),
                    };
                }
                return _step switch
                {
                    1 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x380UL), new PostgresLsn(0x400UL), _t, false, BuildBegin(0x400UL, _t, 4))),
                    2 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x380UL), new PostgresLsn(0x400UL), _t, false,
                        BuildRelation(1, "public", "profiles", 0, ((byte)1, "id", 25u, -1), ((byte)0, "tenant_id", 25u, -1), ((byte)0, "tier_col", 25u, -1)))),
                    3 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x390UL), new PostgresLsn(0x400UL), _t, false,
                        BuildDelete(1, (byte)'K', [('t', "u1"), ('t', "t1"), ('t', "platinum")]))),
                    4 => Task.FromResult<PostgresReplicationCopyMessage?>(new(true, new PostgresLsn(0x400UL), new PostgresLsn(0x400UL), _t, false, BuildCommit(0x400UL, 0x400UL, _t))),
                    _ => Task.FromResult<PostgresReplicationCopyMessage?>(null),
                };
            }

            public Task SendStandbyStatusUpdateAsync(PostgresLsn writeLsn, PostgresLsn flushLsn, PostgresLsn applyLsn, DateTime utcNow, bool replyRequested, CancellationToken cancellationToken)
            {
                owner.ReportedFlushLsns.Add(flushLsn.Value);
                return Task.CompletedTask;
            }

            public Task SendCopyDoneAndTerminateAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class CdcWebFactory(
        string walDir,
        StubSessionFactory sessionFactory,
        StubRefWriter refWriter) : NoDatabaseWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:WriteAheadLogDirectory", walDir);
            builder.UseSetting("TelemetryEngine:EnableQuarantine", "true");
            builder.UseSetting("TelemetryEngine:EnablePostgresCdc", "true");
            builder.UseSetting("TelemetryEngine:MaxInsertRetries", "1");
            builder.UseSetting("TelemetryEngine:RetryBackoffCeilingMs", "50");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ReferenceTables:0:Name", "profiles");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ReferenceTables:0:JoinColumn", "user_id");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:0:ReferenceTables:0:Attributes:0:Name", "tier");
            builder.UseSetting("TelemetryEngine:ProjectSchemas:1:ProjectId", "proj-b");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Key", "srv-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Key", "srv-b");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:Scope", "server");
            builder.UseSetting("TelemetryEngine:IngestionKeys:1:ProjectId", "proj-b");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:Key", "pub-a");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:Scope", "public");
            builder.UseSetting("TelemetryEngine:IngestionKeys:2:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Name", "pg-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:ProjectId", "proj-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:ProjectKey", "srv-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Host", "127.0.0.1");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Database", "db");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Username", "u");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Password", "p");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:SslMode", "require");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:SlotName", "slot_a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:PublicationName", "pub_a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:SnapshotBatchSize", "2");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:PoisonPolicy", "quarantine");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:Schema", "public");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:Table", "ev_src");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:KeyColumns:0", "ten_id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:KeyColumns:1", "seq_id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:TargetKind", "events");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:IncludeDeletes", "true");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:projectId:Default", "proj-a");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:eventId:Path:0", "id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:timestamp:Path:0", "created_at");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:tenantId:Path:0", "ten_id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:sessionId:Path:0", "session_id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:0:SourceMapping:Fields:eventType:Path:0", "op_name");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:1:Schema", "public");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:1:Table", "profiles");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:1:KeyColumns:0", "id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:1:TargetKind", "reference_table");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:1:ReferenceTable", "profiles");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:1:TenantIdColumn", "tenant_id");
            builder.UseSetting("TelemetryEngine:PostgresCdcSources:0:Tables:1:AttributeColumns:tier", "tier_col");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IReferenceAttributeWriter>(refWriter);
                services.AddSingleton<IPostgresCdcSessionFactory>(sessionFactory);
                services.Configure<PostgresCdcOptionsMarker>(_ => { });
            });
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(provider =>
                {
                    PostgresCdcCoordinator coord = new(
                        provider.GetRequiredService<PostgresCdcSourceRegistry>(),
                        provider.GetRequiredService<IPostgresCdcSessionFactory>(),
                        provider.GetRequiredService<PostgresCdcCheckpointStore>(),
                        provider.GetRequiredService<DurableIngestDispatcher>(),
                        provider.GetRequiredService<IReferenceAttributeWriter>(),
                        provider.GetRequiredService<Infrastructure.Query.AnalyticsResultCache>(),
                        provider.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value,
                        provider.GetRequiredService<ILoggerFactory>(),
                        provider.GetService<QuarantineStore>())
                    {
                        AutoStartHostedLoop = false,
                    };
                    return coord;
                });
            });
        }
    }

    private sealed class PostgresCdcOptionsMarker { }

    private static TelemetryEngineOptions WithCdc(TelemetryEngineOptions baseOpts, bool enable, List<PostgresCdcSourceOptions> sources) => new()
    {
        AdminReloadKey = baseOpts.AdminReloadKey,
        IngestionKeys = baseOpts.IngestionKeys,
        ProjectSchemas = baseOpts.ProjectSchemas,
        EnablePostgresCdc = enable,
        PostgresCdcSources = sources,
    };

    private static PostgresCdcSourceOptions WithMut(PostgresCdcSourceOptions src, Action<PostgresCdcSourceOptions> mutate)
    {
        PostgresCdcSourceOptions copy = JsonSerializer.Deserialize<PostgresCdcSourceOptions>(
            JsonSerializer.Serialize(src)) ?? src;
        mutate(copy);
        return copy;
    }

    private static byte[] BuildBegin(ulong lsn, DateTime ts, uint xid)
    {
        byte[] b = new byte[21];
        b[0] = (byte)'B';
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(1, 8), lsn);
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(9, 8), PostgresLsn.ToPostgresMicroseconds(ts));
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(17, 4), xid);
        return b;
    }

    private static byte[] BuildRelation(uint relId, string schema, string table, byte repId, params (byte Flags, string Name, uint Oid, int Mod)[] cols)
    {
        using MemoryStream ms = new();
        ms.WriteByte((byte)'R');
        byte[] u4 = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u4, relId);
        ms.Write(u4);
        ms.Write(Encoding.UTF8.GetBytes(schema + "\0" + table + "\0"));
        ms.WriteByte(repId);
        byte[] u2 = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(u2, (ushort)cols.Length);
        ms.Write(u2);
        foreach ((byte f, string n, uint o, int m) in cols)
        {
            ms.WriteByte(f);
            ms.Write(Encoding.UTF8.GetBytes(n + "\0"));
            BinaryPrimitives.WriteUInt32BigEndian(u4, o);
            ms.Write(u4);
            BinaryPrimitives.WriteInt32BigEndian(u4, m);
            ms.Write(u4);
        }
        return ms.ToArray();
    }

    private static byte[] BuildInsert(uint relId, (char Kind, string? Value)[] cols)
    {
        using MemoryStream ms = new();
        ms.WriteByte((byte)'I');
        byte[] u4 = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u4, relId);
        ms.Write(u4);
        ms.WriteByte((byte)'N');
        WriteTuple(ms, cols);
        return ms.ToArray();
    }

    private static byte[] BuildUpdateWithOld(uint relId, byte oldTag, (char Kind, string? Value)[] oldCols, (char Kind, string? Value)[] newCols)
    {
        using MemoryStream ms = new();
        ms.WriteByte((byte)'U');
        byte[] u4 = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u4, relId);
        ms.Write(u4);
        ms.WriteByte(oldTag);
        WriteTuple(ms, oldCols);
        ms.WriteByte((byte)'N');
        WriteTuple(ms, newCols);
        return ms.ToArray();
    }

    private static byte[] BuildUpdateNoOld(uint relId, (char Kind, string? Value)[] newCols)
    {
        using MemoryStream ms = new();
        ms.WriteByte((byte)'U');
        byte[] u4 = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u4, relId);
        ms.Write(u4);
        ms.WriteByte((byte)'N');
        WriteTuple(ms, newCols);
        return ms.ToArray();
    }

    private static byte[] BuildDelete(uint relId, byte oldTag, (char Kind, string? Value)[] cols)
    {
        using MemoryStream ms = new();
        ms.WriteByte((byte)'D');
        byte[] u4 = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u4, relId);
        ms.Write(u4);
        ms.WriteByte(oldTag);
        WriteTuple(ms, cols);
        return ms.ToArray();
    }

    private static byte[] BuildCommit(ulong cLsn, ulong eLsn, DateTime ts)
    {
        byte[] b = new byte[26];
        b[0] = (byte)'C';
        b[1] = 0;
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(2, 8), cLsn);
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(10, 8), eLsn);
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(18, 8), PostgresLsn.ToPostgresMicroseconds(ts));
        return b;
    }

    private static void WriteTuple(MemoryStream ms, (char Kind, string? Value)[] cols)
    {
        byte[] u2 = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(u2, (ushort)cols.Length);
        ms.Write(u2);
        byte[] u4 = new byte[4];
        foreach ((char k, string? v) in cols)
        {
            ms.WriteByte((byte)k);
            if (k == 't')
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(v ?? string.Empty);
                BinaryPrimitives.WriteInt32BigEndian(u4, utf8.Length);
                ms.Write(u4);
                ms.Write(utf8);
            }
        }
    }

    private static X509Certificate2 CreateRootCa(string cn)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest req = new($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        using X509Certificate2 ca = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(ca.Export(X509ContentType.Pfx), null);
    }

    private static X509Certificate2 SignLeafCert(X509Certificate2 issuer, IPAddress sanIp)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest req = new($"CN={sanIp}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        SubjectAlternativeNameBuilder san = new();
        san.AddIpAddress(sanIp);
        req.CertificateExtensions.Add(san.Build());
        byte[] serial = RandomNumberGenerator.GetBytes(8);
        serial[0] &= 0x7F;
        using X509Certificate2 pub = req.Create(issuer, DateTimeOffset.UtcNow.AddHours(-12), DateTimeOffset.UtcNow.AddDays(29), serial);
        using X509Certificate2 withKey = pub.CopyWithPrivateKey(rsa);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
    }

    private static async Task ReadExactly(Stream s, byte[] buf)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(read));
            if (n == 0) throw new EndOfStreamException();
            read += n;
        }
    }

    private static async Task<(byte Tag, byte[] Payload)> ReadFrame(Stream s)
    {
        byte[] hdr = new byte[5];
        await ReadExactly(s, hdr);
        int len = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(1, 4)) - 4;
        byte[] body = len > 0 ? new byte[len] : [];
        if (len > 0) await ReadExactly(s, body);
        return (hdr[0], body);
    }

    private static async Task SendDripFrame(Stream s, byte tag, byte[] payload)
    {
        byte[] frame = new byte[5 + payload.Length];
        frame[0] = tag;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), 4 + payload.Length);
        payload.CopyTo(frame.AsSpan(5));
        int pos = 0;
        while (pos < frame.Length)
        {
            int chunk = Math.Min(3, frame.Length - pos);
            await s.WriteAsync(frame.AsMemory(pos, chunk));
            await s.FlushAsync();
            pos += chunk;
        }
    }

    private static byte[] BuildRowDesc(params string[] names)
    {
        using MemoryStream ms = new();
        byte[] u2 = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(u2, (ushort)names.Length);
        ms.Write(u2);
        byte[] z18 = new byte[18];
        foreach (string n in names)
        {
            ms.Write(Encoding.UTF8.GetBytes(n + "\0"));
            ms.Write(z18);
        }
        return ms.ToArray();
    }

    private static byte[] BuildDataRow(params string?[] vals)
    {
        using MemoryStream ms = new();
        byte[] u2 = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(u2, (ushort)vals.Length);
        ms.Write(u2);
        byte[] i4 = new byte[4];
        foreach (string? v in vals)
        {
            if (v is null)
            {
                BinaryPrimitives.WriteInt32BigEndian(i4, -1);
                ms.Write(i4);
            }
            else
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(v);
                BinaryPrimitives.WriteInt32BigEndian(i4, utf8.Length);
                ms.Write(i4);
                ms.Write(utf8);
            }
        }
        return ms.ToArray();
    }
}
