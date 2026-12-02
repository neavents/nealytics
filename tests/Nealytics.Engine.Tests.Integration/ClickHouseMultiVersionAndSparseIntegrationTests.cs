using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Protocol;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;
using Nealytics.Engine.Infrastructure.Storage.Delivery;
using Testcontainers.ClickHouse;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class ClickHouseMultiVersionAndSparseIntegrationTests
{
    [Theory]
    [InlineData("Compress=false;")]
    [InlineData("CompressionMethod=Lz4;")]
    [InlineData("CompressionMethod=Zstd;ZstdCompressionLevel=1;")]
    public async Task LiveSparseMergeTreeColumns_RoundtripAcrossCompressionModes(string compression)
    {
        string cs = ClickHouseTestSupport.ConnectionString.TrimEnd(';') + ";" + compression;
        string db = "ch_sp_" + Guid.NewGuid().ToString("N")[..10];
        await ClickHouseTestSupport.ExecuteAsync($"CREATE DATABASE IF NOT EXISTS {db}");

        try
        {
            await using ClickHouseConnection conn = new(cs);
            await conn.OpenAsync();
            conn.NegotiatedRevision.Should().Be(ClickHouseProtocolRevision.WithSparseSerialization);

            await ExecuteAsync(conn,
                $"CREATE TABLE {db}.sparse_events ("
                + "id UInt64, "
                + "all_zero UInt64, "
                + "u64 UInt64, "
                + "i64 Int64, "
                + "f64 Float64, "
                + "dec Decimal(18, 4), "
                + "uid UUID, "
                + "dt DateTime64(3, 'UTC'), "
                + "str String, "
                + "fs FixedString(8), "
                + "lc LowCardinality(String), "
                + "tup Tuple(UInt64, String), "
                + "ntup Tuple(Tuple(UInt64, String), Int64)"
                + ") ENGINE = MergeTree ORDER BY id "
                + "SETTINGS ratio_of_defaults_for_sparse_serialization = 0.001, min_bytes_for_wide_part = 0, min_rows_for_wide_part = 0");

            await ExecuteAsync(conn,
                $"INSERT INTO {db}.sparse_events SELECT "
                + "number, "
                + "0, "
                + "if(number IN (7, 4999), number * 10, 0), "
                + "if(number = 42, -999, 0), "
                + "if(number = 100, 12.5, 0), "
                + "if(number = 200, toDecimal64(54.3210, 4), toDecimal64(0, 4)), "
                + "if(number = 300, toUUID('00112233-4455-6677-8899-aabbccddeeff'), toUUID('00000000-0000-0000-0000-000000000000')), "
                + "if(number = 400, toDateTime64('2026-10-22 10:00:00.250', 3, 'UTC'), toDateTime64(0, 3, 'UTC')), "
                + "if(number = 500, 'rare-tag', ''), "
                + "if(number = 600, 'fixed1', ''), "
                + "if(number = 700, 'lc-tag', ''), "
                + "tuple(if(number = 800, 77, 0), if(number = 801, 't-str', '')), "
                + "tuple(tuple(if(number = 900, 88, 0), if(number = 901, 'inner', '')), if(number = 902, -33, 0)) "
                + "FROM numbers(5000)");

            await using (ClickHouseCommand kindCmd = conn.CreateCommand(
                $"SELECT serialization_kind FROM system.parts_columns WHERE database = '{db}' AND table = 'sparse_events' AND active AND column = 'u64' LIMIT 1"))
            {
                object? kind = await kindCmd.ExecuteScalarAsync();
                (kind as string).Should().Be("Sparse");
            }

            await using ClickHouseCommand readCmd = conn.CreateCommand(
                $"SELECT id, all_zero, u64, i64, f64, dec, uid, dt, str, fs, lc, tup, ntup FROM {db}.sparse_events ORDER BY id");
            await using DbDataReader reader = await readCmd.ExecuteReaderAsync();

            int count = 0;
            while (await reader.ReadAsync())
            {
                ulong id = reader.GetFieldValue<ulong>(0);
                reader.GetFieldValue<ulong>(1).Should().Be(0UL);
                reader.GetFieldValue<ulong>(2).Should().Be(id is 7 or 4999 ? id * 10UL : 0UL);
                reader.GetInt64(3).Should().Be(id == 42 ? -999L : 0L);
                reader.GetDouble(4).Should().Be(id == 100 ? 12.5d : 0d);
                reader.GetDecimal(5).Should().Be(id == 200 ? 54.3210m : 0m);
                reader.GetGuid(6).Should().Be(id == 300 ? Guid.Parse("00112233-4455-6677-8899-aabbccddeeff") : Guid.Empty);
                if (id == 400)
                {
                    reader.GetDateTime(7).Should().Be(new DateTime(2026, 10, 22, 10, 0, 0, 250, DateTimeKind.Utc));
                }
                else
                {
                    reader.GetDateTime(7).Should().Be(new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                }
                reader.GetString(8).Should().Be(id == 500 ? "rare-tag" : string.Empty);
                reader.GetString(9).Should().Be(id == 600 ? "fixed1" : string.Empty);
                reader.GetString(10).Should().Be(id == 700 ? "lc-tag" : string.Empty);

                object[] tup = (object[])reader.GetValue(11);
                tup[0].Should().Be(id == 800 ? 77UL : 0UL);
                tup[1].Should().Be(id == 801 ? "t-str" : string.Empty);

                object[] ntup = (object[])reader.GetValue(12);
                object[] inner = (object[])ntup[0];
                inner[0].Should().Be(id == 900 ? 88UL : 0UL);
                inner[1].Should().Be(id == 901 ? "inner" : string.Empty);
                ntup[1].Should().Be(id == 902 ? -33L : 0L);

                count++;
            }

            count.Should().Be(5000);
        }
        finally
        {
            await ClickHouseTestSupport.ExecuteAsync($"DROP DATABASE IF EXISTS {db} SYNC");
        }
    }

    [Theory]
    [InlineData("clickhouse/clickhouse-server:23.8-alpine", 23)]
    [InlineData("clickhouse/clickhouse-server:26.11-alpine", 26)]
    public async Task EngineMigrationsReplayDeduplicationRollupsAndSparseWire_WorkIdenticallyAcrossClickHouseVersions(
        string image, int expectedMajor)
    {
        string walDir = Path.Combine(Path.GetTempPath(), "nealytics-mv-" + Guid.NewGuid().ToString("N"));
        await using ClickHouseContainer server = new ClickHouseBuilder(image)
            .WithDatabase("nealytics_core")
            .WithUsername("mvtest")
            .WithPassword("mvtest-only-password")
            .WithLabel("nealytics.scope", "b8-multiversion")
            .WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig!.Memory = 2_147_483_648;
                parameters.HostConfig.NanoCPUs = 2_000_000_000;
            })
            .Build();

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(180));
        await server.StartAsync(timeout.Token);

        try
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "clickhouse-init.sql")))
            {
                dir = dir.Parent;
            }
            dir.Should().NotBeNull();
            string initSql = await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "clickhouse-init.sql"), timeout.Token);
            var initExec = await server.ExecScriptAsync(initSql, timeout.Token);
            initExec.ExitCode.Should().Be(0, initExec.Stderr);

            string connectionString = new ClickHouseConnectionStringBuilder
            {
                Host = server.Hostname,
                Port = server.GetMappedPublicPort(9000),
                Database = "nealytics_core",
                User = "mvtest",
                Password = "mvtest-only-password",
                CompressionMethod = ClickHouseCompressionMethod.Zstd,
                ZstdCompressionLevel = 1,
            }.ToString();

            var options = Options.Create(new TelemetryEngineOptions
            {
                WriteAheadLogDirectory = walDir,
                ClickHouseConnectionString = connectionString,
                EnableAsyncInsert = false,
                BackfillRollups = true,
                RetentionDays = 45,
                EventTypeRetention =
                [
                    new EventTypeRetentionOptions { EventType = "mv_qual", Days = 14 }
                ],
                Dimensions =
                [
                    new DimensionOptions { Name = "d_region", Type = "LowCardinality" },
                    new DimensionOptions { Name = "d_note", Type = "String" },
                ],
                Measures =
                [
                    new MeasureOptions { Name = "m_amount", Type = "Decimal", Aggregations = "sum" },
                ],
                Rollups =
                [
                    new RollupOptions
                    {
                        Name = "mv_qual",
                        Grain = "day",
                        EventTypes = "mv_qual",
                        Dimensions = "d_region",
                        Measures = "m_amount:sum",
                    }
                ],
            });

            await using var conn = new ClickHouseConnection(connectionString);
            await conn.OpenAsync(timeout.Token);
            ClickHouseServerCapabilities caps = await ClickHouseServerCapabilities.DetectAsync(conn, timeout.Token);
            caps.Version.Major.Should().Be(expectedMajor);
            caps.SupportsAtomicTokenDeduplication.Should().BeTrue();
            caps.SupportsNonReplicatedDeduplicationWindow.Should().BeTrue();

            await using var factory = new ClickHouseConnectionFactory(options);
            var dimensions = new DimensionRegistry(options.Value);
            var measures = new MeasureRegistry(options.Value, dimensions);
            var rollups = new RollupRegistry(options.Value, dimensions, measures);
            var migrator = new ClickHouseSchemaMigrator(
                factory, dimensions, measures, rollups, options, NullLogger<ClickHouseSchemaMigrator>.Instance);
            await migrator.StartAsync(timeout.Token);

            Rollup rollup = Assert.Single(rollups.Declared);
            rollups.IsRoutable(rollup).Should().BeTrue();

            var writer = new ClickHouseBatchWriter(
                factory, dimensions, measures, options, NullLogger<ClickHouseBatchWriter>.Instance);
            var ambiguous = new AmbiguousCommitWriter(writer);

            GlobalTelemetryPayload[] batch =
            [
                new GlobalTelemetryPayload
                {
                    ProjectId = "p-mv", TenantId = "t1", EventType = "mv_qual", SessionId = "s1",
                    Dimensions = new Dictionary<string, string> { ["d_region"] = "eu-west" },
                    Measures = new Dictionary<string, string> { ["m_amount"] = "10.50" },
                },
                new GlobalTelemetryPayload
                {
                    ProjectId = "p-mv", TenantId = "t1", EventType = "mv_qual", SessionId = "s2",
                    Dimensions = new Dictionary<string, string> { ["d_region"] = "eu-west" },
                    Measures = new Dictionary<string, string> { ["m_amount"] = "10.50" },
                },
                new GlobalTelemetryPayload
                {
                    ProjectId = "p-mv", TenantId = "t1", EventType = "mv_qual", SessionId = "s3",
                    Dimensions = new Dictionary<string, string> { ["d_region"] = "eu-west" },
                    Measures = new Dictionary<string, string> { ["m_amount"] = "10.50" },
                },
                new GlobalTelemetryPayload
                {
                    ProjectId = "p-mv", TenantId = "t1", EventType = "mv_qual", SessionId = "s4",
                    Dimensions = new Dictionary<string, string> { ["d_region"] = "eu-west" },
                    Measures = new Dictionary<string, string> { ["m_amount"] = "10.50" },
                },
            ];

            await using (WriteAheadLogger wal = new(options))
            {
                foreach (GlobalTelemetryPayload item in batch)
                {
                    await wal.AppendAsync(item, timeout.Token);
                }
                var journaled = new JournaledTelemetryBatchWriter(ambiguous, new TelemetryDeliveryJournal(options), wal, options, rollups);
                await Assert.ThrowsAsync<IOException>(() => journaled.WriteAsync(batch, 4, timeout.Token));
            }

            await using (WriteAheadLogger wal = new(options))
            {
                var recovered = await wal.ReplayUncommittedAsync();
                var journaled = new JournaledTelemetryBatchWriter(writer, new TelemetryDeliveryJournal(options), wal, options, rollups);
                await journaled.WriteAsync(recovered, recovered.Count, timeout.Token);
                await journaled.CheckpointAsync();
            }

            await using (var cntCmd = conn.CreateCommand("SELECT count() FROM nealytics_core.global_events WHERE project_id = 'p-mv'"))
            {
                Convert.ToUInt64(await cntCmd.ExecuteScalarAsync(timeout.Token)).Should().Be(4UL);
            }

            string mergeExpr = rollup.MergeExpression("m_amount", "sum", null)!;
            await using (var sumCmd = conn.CreateCommand($"SELECT {mergeExpr} FROM nealytics_core.{rollup.TableName} WHERE project_id = 'p-mv'"))
            {
                Convert.ToDecimal(await sumCmd.ExecuteScalarAsync(timeout.Token)).Should().Be(42.00m);
            }

            await ExecuteAsync(conn,
                "CREATE TABLE nealytics_core.sparse_mv_test (id UInt64, u UInt64, st String) ENGINE = MergeTree ORDER BY id "
                + "SETTINGS ratio_of_defaults_for_sparse_serialization = 0.001, min_bytes_for_wide_part = 0, min_rows_for_wide_part = 0");
            await ExecuteAsync(conn,
                "INSERT INTO nealytics_core.sparse_mv_test SELECT number, if(number = 42, 777, 0), if(number = 999, 'hit', '') FROM numbers(2000)");
            await using (var kindCmd = conn.CreateCommand(
                "SELECT serialization_kind FROM system.parts_columns WHERE database = 'nealytics_core' AND table = 'sparse_mv_test' AND active AND column = 'u' LIMIT 1"))
            {
                (await kindCmd.ExecuteScalarAsync(timeout.Token) as string).Should().Be("Sparse");
            }
            await using (var sparseRead = conn.CreateCommand("SELECT id, u, st FROM nealytics_core.sparse_mv_test ORDER BY id"))
            await using (DbDataReader r = await sparseRead.ExecuteReaderAsync(timeout.Token))
            {
                int seen = 0;
                while (await r.ReadAsync(timeout.Token))
                {
                    ulong id = r.GetFieldValue<ulong>(0);
                    r.GetFieldValue<ulong>(1).Should().Be(id == 42 ? 777UL : 0UL);
                    r.GetString(2).Should().Be(id == 999 ? "hit" : string.Empty);
                    seen++;
                }
                seen.Should().Be(2000);
            }
        }
        finally
        {
            if (Directory.Exists(walDir))
            {
                Directory.Delete(walDir, true);
            }
        }
    }

    private static async Task ExecuteAsync(ClickHouseConnection conn, string sql)
    {
        await using ClickHouseCommand cmd = conn.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class AmbiguousCommitWriter(IDeliveryBatchWriter inner) : IDeliveryBatchWriter
    {
        public string SchemaFingerprint => inner.SchemaFingerprint;
        public Task<Guid> GetSourceIdAsync(CancellationToken cancellationToken) => inner.GetSourceIdAsync(cancellationToken);

        public async Task WriteDeliveryAsync(TelemetryDeliveryUnit unit, CancellationToken cancellationToken)
        {
            await inner.WriteDeliveryAsync(unit, cancellationToken);
            throw new IOException("simulated post-commit disconnect");
        }
    }
}
