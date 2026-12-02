using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Compression;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;
using Nealytics.Engine.Infrastructure.Storage.Delivery;

namespace Nealytics.Engine.Tests.Unit;

public sealed class MultiVersionClickHouseTests
{
    [Theory]
    [InlineData("22.8.21.38", 22, 8, 21)]
    [InlineData("23.8.16.16-alpine", 23, 8, 16)]
    [InlineData("25.3.14.14", 25, 3, 14)]
    [InlineData("26.11.7.10-cloud", 26, 11, 7)]
    [InlineData("26.11", 26, 11, 0)]
    [InlineData("", 0, 0, 0)]
    [InlineData(null, 0, 0, 0)]
    [InlineData("invalid", 0, 0, 0)]
    public void ServerVersionParse_ParsesValidSuffixesAndHandlesEmptyOrInvalid(
        string? raw, int major, int minor, int patch)
    {
        var parsed = ClickHouseServerVersion.Parse(raw);
        parsed.Should().Be(new ClickHouseServerVersion(major, minor, patch));
    }

    [Fact]
    public void Capabilities_BuildRegularAndReplayInsertSqlAcrossFeatureCombinations()
    {
        var unitId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        string cols = "INSERT INTO nealytics_core.global_events (event_id)";

        var modern = ClickHouseServerCapabilities.ModernDefault;
        modern.SupportsAtomicTokenDeduplication.Should().BeTrue();
        modern.BuildRegularInsertSql(cols, true).Should().Be(cols + " SETTINGS async_insert=1, wait_for_async_insert=1 VALUES");
        modern.BuildRegularInsertSql(cols, false).Should().Be(cols + " VALUES");
        modern.BuildReplayInsertSql(cols, unitId).Should().Contain("deduplicate_blocks_in_dependent_materialized_views=1")
            .And.Contain("insert_deduplication_token='00112233445566778899aabbccddeeff'");

        var noWaitAsync = new ClickHouseServerCapabilities(new ClickHouseServerVersion(22, 8, 1), true, true, true, false, true);
        noWaitAsync.BuildRegularInsertSql(cols, true).Should().Be(cols + " SETTINGS async_insert=1 VALUES");

        var noAsync = new ClickHouseServerCapabilities(new ClickHouseServerVersion(21, 8, 1), false, false, false, false, false);
        noAsync.BuildRegularInsertSql(cols, true).Should().Be(cols + " VALUES");
        string legacySql = noAsync.BuildReplayInsertSql(cols, unitId);
        legacySql.Should().Be(cols + " SETTINGS insert_deduplicate=1, max_insert_block_size=1000000, min_insert_block_size_rows=0, min_insert_block_size_bytes=0 VALUES");

        var tokenWithoutMv = new ClickHouseServerCapabilities(new ClickHouseServerVersion(23, 2, 1), true, false, true, true, true);
        tokenWithoutMv.SupportsAtomicTokenDeduplication.Should().BeFalse();
        string partialSql = tokenWithoutMv.BuildReplayInsertSql(cols, unitId);
        partialSql.Should().Contain("async_insert=0")
            .And.Contain("insert_deduplication_token='00112233445566778899aabbccddeeff'")
            .And.NotContain("deduplicate_blocks_in_dependent_materialized_views");
    }

    [Theory]
    [InlineData(
        "CREATE TABLE nealytics_core.global_events (`event_id` UUID, `timestamp` DateTime64(3, 'UTC')) ENGINE = ReplacingMergeTree ORDER BY event_id TTL toDateTime(timestamp) + toIntervalDay(30) DELETE SETTINGS index_granularity = 8192",
        30)]
    [InlineData(
        "CREATE TABLE nealytics_core.global_events\n(\n  event_id UUID\n)\nENGINE = SharedReplacingMergeTree\nTTL toDateTime(timestamp) + INTERVAL 90 DAY DELETE WHERE event_type = 'order', toDateTime(timestamp) + INTERVAL 365 DAY DELETE\nSETTINGS index_granularity = 8192",
        365)]
    public void SchemaMigrator_ReadRetentionRules_ParsesSingleLineAndMultiLineAsts(string createSql, int expectedDefaultDays)
    {
        var rules = ClickHouseSchemaMigrator.ReadRetentionRules(createSql);
        rules.Should().NotBeNull();
        rules!.Should().Contain((expectedDefaultDays, (string?)null));
        if (createSql.Contains("order", StringComparison.Ordinal))
        {
            rules.Should().Contain((90, "order"));
        }
    }

    [Fact]
    public async Task BatchWriter_LegacyServerWithoutAtomicTokenDeduplication_UsesDeliveryLedgerAndSkipsDuplicateReplay()
    {
        var sourceUuid = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var unitId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var executedQueries = new List<string>();
        var insertedDataBlocks = 0;
        long ledgerCount = 0;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(serverCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    using (NetworkStream ns = client.GetStream())
                    {
                        var reader = new ClickHouseWireReader(ns, 16384);
                        var writer = new ClickHouseWireWriter(4096);
                        try
                        {
                            ulong hello = await reader.ReadVarUIntAsync(serverCts.Token);
                            _ = await reader.ReadStringAsync(serverCts.Token);
                            _ = await reader.ReadVarUIntAsync(serverCts.Token);
                            _ = await reader.ReadVarUIntAsync(serverCts.Token);
                            ulong clientRev = await reader.ReadVarUIntAsync(serverCts.Token);
                            _ = await reader.ReadStringAsync(serverCts.Token);
                            _ = await reader.ReadStringAsync(serverCts.Token);
                            _ = await reader.ReadStringAsync(serverCts.Token);

                            ulong effective = Math.Min(clientRev, 54_459UL);
                            writer.WriteVarUInt(ClickHouseServerPacket.Hello);
                            writer.WriteString("ClickHouse");
                            writer.WriteVarUInt(22);
                            writer.WriteVarUInt(6);
                            writer.WriteVarUInt(54_459UL);
                            writer.WriteString("UTC");
                            writer.WriteString("LegacyMock");
                            writer.WriteVarUInt(1);
                            await writer.FlushRawAsync(ns, serverCts.Token);
                            await ns.FlushAsync(serverCts.Token);

                            _ = await reader.ReadStringAsync(serverCts.Token);

                            while (!serverCts.IsCancellationRequested)
                            {
                                ulong pkt = await reader.ReadVarUIntAsync(serverCts.Token);
                                if (pkt == ClickHouseClientPacket.Ping)
                                {
                                    writer.Reset();
                                    writer.WriteVarUInt(ClickHouseServerPacket.Pong);
                                    await writer.FlushRawAsync(ns, serverCts.Token);
                                    await ns.FlushAsync(serverCts.Token);
                                    continue;
                                }

                                if (pkt != ClickHouseClientPacket.Query)
                                {
                                    break;
                                }

                                string sql = await ReadQueryPacketSqlAsync(reader, effective, serverCts.Token);
                                executedQueries.Add(sql);
                                using ClickHouseBlock reqBlock = await ReadNextClientBlockAsync(reader, effective, serverCts.Token);

                                if (sql.Contains("FROM system.tables", StringComparison.Ordinal))
                                {
                                    await SendSingleValueBlockAsync(ns, writer, "uuid", "UUID", EncodeUuid(sourceUuid), serverCts.Token);
                                    await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                                }
                                else if (sql.Contains("FROM nealytics_core.delivery_ledger", StringComparison.Ordinal))
                                {
                                    byte[] countBytes = BitConverter.GetBytes((ulong)Interlocked.Read(ref ledgerCount));
                                    await SendSingleValueBlockAsync(ns, writer, "count()", "UInt64", countBytes, serverCts.Token);
                                    await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                                }
                                else if (sql.StartsWith("INSERT INTO nealytics_core.global_events", StringComparison.Ordinal))
                                {
                                    await SendGlobalEventsSchemaAsync(ns, writer, serverCts.Token);
                                    using ClickHouseBlock dataBlock = await ReadNextClientBlockAsync(reader, effective, serverCts.Token);
                                    if (dataBlock.RowCount > 0)
                                    {
                                        Interlocked.Increment(ref insertedDataBlocks);
                                    }
                                    using ClickHouseBlock eofBlock = await ReadNextClientBlockAsync(reader, effective, serverCts.Token);
                                    await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                                }
                                else if (sql.StartsWith("INSERT INTO nealytics_core.delivery_ledger", StringComparison.Ordinal))
                                {
                                    Interlocked.Increment(ref ledgerCount);
                                    await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                                }
                                else
                                {
                                    await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                                }
                            }
                        }
                        catch
                        {
                        }
                        finally
                        {
                            writer.Dispose();
                            reader.Dispose();
                        }
                    }
                }, serverCts.Token);
            }
        });

        try
        {
            var options = Options.Create(new TelemetryEngineOptions
            {
                ClickHouseConnectionString = $"Host=127.0.0.1;Port={port};Compress=false;",
                EnableAsyncInsert = false,
                EnableWireCompression = false,
                WriteConnectionPoolSize = 1,
                ConnectionPoolSize = 1,
                ProbeConnectionPoolSize = 1,
                MaintenanceConnectionPoolSize = 1,
            });
            await using var factory = new ClickHouseConnectionFactory(options);
            var dimensions = new DimensionRegistry(options.Value);
            var legacyCaps = new ClickHouseServerCapabilities(new ClickHouseServerVersion(22, 6, 1), false, false, true, true, false);
            var writer = new ClickHouseBatchWriter(
                factory,
                dimensions,
                new MeasureRegistry(options.Value, dimensions),
                options,
                NullLogger<ClickHouseBatchWriter>.Instance,
                (_, _) => Task.FromResult(legacyCaps));

            Guid resolvedSource = await writer.GetSourceIdAsync(CancellationToken.None);
            resolvedSource.Should().Be(sourceUuid);

            var payload = new GlobalTelemetryPayload
            {
                ProjectId = "p1",
                TenantId = "t1",
                EventType = "e",
                SessionId = "s1",
            };
            var unit = new TelemetryDeliveryUnit
            {
                Id = unitId,
                SourceId = sourceUuid,
                Schema = writer.SchemaFingerprint,
                IngestedAt = DateTimeOffset.UtcNow,
                Items = [payload],
            };

            IDeliveryBatchWriter deliveryWriter = writer;
            await deliveryWriter.WriteDeliveryAsync(unit, CancellationToken.None);
            await deliveryWriter.WriteDeliveryAsync(unit, CancellationToken.None);

            insertedDataBlocks.Should().Be(1);
            ledgerCount.Should().Be(1);
            executedQueries.Should().Contain(q => q.Contains("CREATE TABLE IF NOT EXISTS nealytics_core.delivery_ledger", StringComparison.Ordinal));
            executedQueries.Should().Contain(q => q.Contains("FROM system.tables", StringComparison.Ordinal) && !q.Contains("non_replicated_deduplication_window", StringComparison.Ordinal));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Theory]
    [InlineData(25UL, 3UL, false, false, true)]
    [InlineData(22UL, 8UL, true, true, true)]
    [InlineData(22UL, 6UL, true, false, false)]
    public async Task DetectCapabilities_HandlesNormalRestrictionAndZeroServerVersionFallback(
        ulong serverMajor, ulong serverMinor, bool throwOnMergeTreeSettings, bool reportZeroVersionInHello, bool expectedWindow)
    {
        var executed = new List<string>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(serverCts.Token);
            using NetworkStream ns = client.GetStream();
            var reader = new ClickHouseWireReader(ns, 16384);
            var writer = new ClickHouseWireWriter(4096);
            try
            {
                _ = await reader.ReadVarUIntAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);
                _ = await reader.ReadVarUIntAsync(serverCts.Token);
                _ = await reader.ReadVarUIntAsync(serverCts.Token);
                ulong clientRev = await reader.ReadVarUIntAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);

                ulong effective = Math.Min(clientRev, 54_459UL);
                writer.WriteVarUInt(ClickHouseServerPacket.Hello);
                writer.WriteString("MockCH");
                writer.WriteVarUInt(reportZeroVersionInHello ? 0UL : serverMajor);
                writer.WriteVarUInt(reportZeroVersionInHello ? 0UL : serverMinor);
                writer.WriteVarUInt(54_459UL);
                writer.WriteString("UTC");
                writer.WriteString("MockCH");
                writer.WriteVarUInt(0UL);
                await writer.FlushRawAsync(ns, serverCts.Token);
                await ns.FlushAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);

                while (!serverCts.IsCancellationRequested)
                {
                    ulong pkt;
                    try
                    {
                        pkt = await reader.ReadVarUIntAsync(serverCts.Token);
                    }
                    catch
                    {
                        break;
                    }
                    if (pkt != ClickHouseClientPacket.Query) break;
                    string sql = await ReadQueryPacketSqlAsync(reader, effective, serverCts.Token);
                    executed.Add(sql);
                    using ClickHouseBlock reqBlock = await ReadNextClientBlockAsync(reader, effective, serverCts.Token);

                    if (sql == "SELECT version()")
                    {
                        string ver = $"{serverMajor}.{serverMinor}.1.1";
                        var buf = new ClickHouseWireWriter(64);
                        buf.WriteString(ver);
                        await SendSingleValueBlockAsync(ns, writer, "version()", "String", buf.WrittenSpan.ToArray(), serverCts.Token);
                        buf.Dispose();
                        await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                    }
                    else if (sql.Contains("FROM system.settings", StringComparison.Ordinal))
                    {
                        string[] names =
                        [
                            "insert_deduplication_token",
                            "deduplicate_blocks_in_dependent_materialized_views",
                            "async_insert",
                            "wait_for_async_insert",
                        ];
                        writer.Reset();
                        writer.WriteVarUInt(ClickHouseServerPacket.Data);
                        writer.WriteString(string.Empty);
                        ClickHouseBlockEncoder.WriteBlockInfo(writer);
                        writer.WriteVarUInt(1);
                        writer.WriteVarUInt((ulong)names.Length);
                        writer.WriteString("name");
                        writer.WriteString("String");
                        writer.WriteByte(0);
                        foreach (string s in names)
                        {
                            writer.WriteString(s);
                        }
                        await writer.FlushRawAsync(ns, serverCts.Token);
                        await ns.FlushAsync(serverCts.Token);
                        await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                    }
                    else if (sql.Contains("FROM system.merge_tree_settings", StringComparison.Ordinal))
                    {
                        if (throwOnMergeTreeSettings)
                        {
                            writer.Reset();
                            writer.WriteVarUInt(ClickHouseServerPacket.Exception);
                            writer.WriteInt32LE(497);
                            writer.WriteString("ACCESS_DENIED");
                            writer.WriteString("Denied");
                            writer.WriteString(string.Empty);
                            writer.WriteByte(0);
                            await writer.FlushRawAsync(ns, serverCts.Token);
                            await ns.FlushAsync(serverCts.Token);
                        }
                        else
                        {
                            await SendSingleValueBlockAsync(ns, writer, "count()", "UInt64", BitConverter.GetBytes(1UL), serverCts.Token);
                            await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                        }
                    }
                }
            }
            finally
            {
                writer.Dispose();
                reader.Dispose();
            }
        });

        await using var conn = new ClickHouseConnection($"Host=127.0.0.1;Port={port};Compress=false;");
        await conn.OpenAsync();
        ClickHouseServerCapabilities caps = await ClickHouseServerCapabilities.DetectAsync(conn, CancellationToken.None);
        caps.Version.Should().Be(new ClickHouseServerVersion((int)serverMajor, (int)serverMinor, reportZeroVersionInHello ? 1 : 0));
        caps.SupportsNonReplicatedDeduplicationWindow.Should().Be(expectedWindow);
        caps.SupportsInsertDeduplicationToken.Should().BeTrue();
        if (reportZeroVersionInHello)
        {
            executed.Should().Contain("SELECT version()");
        }
        serverCts.Cancel();
        listener.Stop();
        await serverTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchWriter_WriteAsyncWithEnableAsyncInsert_AdaptsWaitSettingToServerCapabilities(bool supportsWaitForAsync)
    {
        string? observedInsertSql = null;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(serverCts.Token);
            using NetworkStream ns = client.GetStream();
            var reader = new ClickHouseWireReader(ns, 16384);
            var writer = new ClickHouseWireWriter(4096);
            try
            {
                _ = await reader.ReadVarUIntAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);
                _ = await reader.ReadVarUIntAsync(serverCts.Token);
                _ = await reader.ReadVarUIntAsync(serverCts.Token);
                ulong clientRev = await reader.ReadVarUIntAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);

                ulong effective = Math.Min(clientRev, 54_459UL);
                writer.WriteVarUInt(ClickHouseServerPacket.Hello);
                writer.WriteString("MockCH");
                writer.WriteVarUInt(25);
                writer.WriteVarUInt(3);
                writer.WriteVarUInt(54_459UL);
                writer.WriteString("UTC");
                writer.WriteString("MockCH");
                writer.WriteVarUInt(0);
                await writer.FlushRawAsync(ns, serverCts.Token);
                await ns.FlushAsync(serverCts.Token);
                _ = await reader.ReadStringAsync(serverCts.Token);

                while (!serverCts.IsCancellationRequested)
                {
                    ulong pkt;
                    try { pkt = await reader.ReadVarUIntAsync(serverCts.Token); }
                    catch { break; }
                    if (pkt == ClickHouseClientPacket.Ping)
                    {
                        writer.Reset();
                        writer.WriteVarUInt(ClickHouseServerPacket.Pong);
                        await writer.FlushRawAsync(ns, serverCts.Token);
                        await ns.FlushAsync(serverCts.Token);
                        continue;
                    }
                    if (pkt != ClickHouseClientPacket.Query) break;

                    string sql = await ReadQueryPacketSqlAsync(reader, effective, serverCts.Token);
                    using ClickHouseBlock reqBlock = await ReadNextClientBlockAsync(reader, effective, serverCts.Token);
                    if (sql.StartsWith("INSERT INTO nealytics_core.global_events", StringComparison.Ordinal))
                    {
                        observedInsertSql = sql;
                        await SendGlobalEventsSchemaAsync(ns, writer, serverCts.Token);
                        using ClickHouseBlock dataBlock = await ReadNextClientBlockAsync(reader, effective, serverCts.Token);
                        using ClickHouseBlock eofBlock = await ReadNextClientBlockAsync(reader, effective, serverCts.Token);
                        await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                    }
                    else if (sql.Contains("FROM system.tables", StringComparison.Ordinal))
                    {
                        await SendSingleValueBlockAsync(ns, writer, "uuid", "UUID", EncodeUuid(Guid.Empty), serverCts.Token);
                        await SendEndOfStreamAsync(ns, writer, serverCts.Token);
                    }
                }
            }
            finally
            {
                writer.Dispose();
                reader.Dispose();
            }
        });

        try
        {
            var options = Options.Create(new TelemetryEngineOptions
            {
                ClickHouseConnectionString = $"Host=127.0.0.1;Port={port};Compress=false;",
                EnableAsyncInsert = true,
                EnableWireCompression = false,
                WriteConnectionPoolSize = 1,
                ConnectionPoolSize = 1,
                ProbeConnectionPoolSize = 1,
                MaintenanceConnectionPoolSize = 1,
            });
            await using var factory = new ClickHouseConnectionFactory(options);
            var dimensions = new DimensionRegistry(options.Value);
            var caps = new ClickHouseServerCapabilities(new ClickHouseServerVersion(25, 3, 0), true, true, true, supportsWaitForAsync, true);
            var writer = new ClickHouseBatchWriter(
                factory, dimensions, new MeasureRegistry(options.Value, dimensions), options,
                NullLogger<ClickHouseBatchWriter>.Instance, (_, _) => Task.FromResult(caps));

            await writer.WriteAsync([new GlobalTelemetryPayload { ProjectId = "p", TenantId = "t", EventType = "e", SessionId = "s" }], 1, CancellationToken.None);
            observedInsertSql.Should().Contain("async_insert=1");
            if (supportsWaitForAsync)
            {
                observedInsertSql.Should().Contain("wait_for_async_insert=1");
            }
            else
            {
                observedInsertSql.Should().NotContain("wait_for_async_insert");
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => writer.GetSourceIdAsync(CancellationToken.None));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    private static async Task<string> ReadQueryPacketSqlAsync(ClickHouseWireReader reader, ulong effective, CancellationToken ct)
    {
        _ = await reader.ReadStringAsync(ct);
        _ = await reader.ReadByteAsync(ct);
        _ = await reader.ReadStringAsync(ct);
        _ = await reader.ReadStringAsync(ct);
        _ = await reader.ReadStringAsync(ct);
        _ = await reader.ReadInt64LEAsync(ct);
        _ = await reader.ReadByteAsync(ct);
        _ = await reader.ReadStringAsync(ct);
        _ = await reader.ReadStringAsync(ct);
        _ = await reader.ReadStringAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        _ = await reader.ReadStringAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        _ = await reader.ReadByteAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        while (true)
        {
            string key = await reader.ReadStringAsync(ct);
            if (key.Length == 0) break;
            _ = await reader.ReadVarUIntAsync(ct);
            _ = await reader.ReadStringAsync(ct);
        }
        _ = await reader.ReadStringAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        _ = await reader.ReadVarUIntAsync(ct);
        string sql = await reader.ReadStringAsync(ct);
        if (effective >= ClickHouseProtocolRevision.WithParameters)
        {
            while (true)
            {
                string key = await reader.ReadStringAsync(ct);
                if (key.Length == 0) break;
                _ = await reader.ReadVarUIntAsync(ct);
                _ = await reader.ReadStringAsync(ct);
            }
        }
        return sql;
    }

    private static async ValueTask<ClickHouseBlock> ReadNextClientBlockAsync(ClickHouseWireReader reader, ulong effective, CancellationToken ct)
    {
        ulong pkt = await reader.ReadVarUIntAsync(ct);
        pkt.Should().Be(ClickHouseClientPacket.Data);
        _ = await reader.ReadStringAsync(ct);
        return await ClickHouseColumnReader.ReadBlockAsync(reader, effective, false, ct);
    }

    private static async Task SendSingleValueBlockAsync(NetworkStream ns, ClickHouseWireWriter writer, string name, string type, byte[] valueBytes, CancellationToken ct)
    {
        writer.Reset();
        writer.WriteVarUInt(ClickHouseServerPacket.Data);
        writer.WriteString(string.Empty);
        ClickHouseBlockEncoder.WriteBlockInfo(writer);
        writer.WriteVarUInt(1);
        writer.WriteVarUInt(1);
        writer.WriteString(name);
        writer.WriteString(type);
        writer.WriteByte(0);
        writer.WriteBytes(valueBytes);
        await writer.FlushRawAsync(ns, ct);
        await ns.FlushAsync(ct);
    }

    private static async Task SendGlobalEventsSchemaAsync(NetworkStream ns, ClickHouseWireWriter writer, CancellationToken ct)
    {
        (string Name, string Type)[] cols =
        [
            ("event_id", "UUID"),
            ("project_id", "LowCardinality(String)"),
            ("tenant_id", "String"),
            ("session_id", "String"),
            ("user_id", "Nullable(String)"),
            ("event_type", "LowCardinality(String)"),
            ("object_id", "Nullable(String)"),
            ("seq", "UInt32"),
            ("traffic_class", "LowCardinality(String)"),
            ("page_path", "String"),
            ("referrer", "LowCardinality(String)"),
            ("ingested_at", "DateTime64(3, 'UTC')"),
            ("device_class", "LowCardinality(String)"),
            ("os", "LowCardinality(String)"),
            ("browser", "LowCardinality(String)"),
            ("country", "LowCardinality(String)"),
            ("metadata_json", "String"),
            ("timestamp", "DateTime64(3, 'UTC')"),
        ];

        writer.Reset();
        writer.WriteVarUInt(ClickHouseServerPacket.Data);
        writer.WriteString(string.Empty);
        ClickHouseBlockEncoder.WriteBlockInfo(writer);
        writer.WriteVarUInt((ulong)cols.Length);
        writer.WriteVarUInt(0);
        foreach ((string colName, string colType) in cols)
        {
            writer.WriteString(colName);
            writer.WriteString(colType);
            writer.WriteByte(0);
        }
        await writer.FlushRawAsync(ns, ct);
        await ns.FlushAsync(ct);
    }

    private static async Task SendEndOfStreamAsync(NetworkStream ns, ClickHouseWireWriter writer, CancellationToken ct)
    {
        writer.Reset();
        writer.WriteVarUInt(ClickHouseServerPacket.EndOfStream);
        await writer.FlushRawAsync(ns, ct);
        await ns.FlushAsync(ct);
    }

    private static byte[] EncodeUuid(Guid g)
    {
        byte[] rfc = new byte[16];
        g.TryWriteBytes(rfc, bigEndian: true, out _);
        byte[] wire = new byte[16];
        Array.Copy(rfc, 0, wire, 0, 16);
        Array.Reverse(wire, 0, 8);
        Array.Reverse(wire, 8, 8);
        return wire;
    }
}
