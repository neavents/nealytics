using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage.Wal;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class ResourceBracketsTests : IDisposable
{
    private readonly string _tempDir;

    public ResourceBracketsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nealytics-d14-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void EmbeddedYaml_LoadsFiveMonotonicBrackets_WithValidWalLimits()
    {
        ResourceBracketCatalog catalog = ResourceBracketsParser.LoadEmbedded();
        catalog.Ordered.Select(p => p.Name).Should().Equal(["nano", "micro", "small", "medium", "large"]);

        foreach (ResourceBracketProfile profile in catalog.Ordered)
        {
            IConfigurationSection empty = new ConfigurationBuilder().Build().GetSection("TelemetryEngine");
            TelemetryEngineOptions opts = new() { ResourceBracket = profile.Name };
            _ = ResourceBracketApplier.Apply(opts, empty, _tempDir, new HostResourceSnapshot(16_384, 8, "test"));
            _ = new WalLimits(opts);
        }

        catalog.Ordered[0].ConnectionPoolSize.Should().Be(2);
        catalog.Ordered[0].MemoryChannelByteCapacity.Should().Be(2_097_152);
        catalog.Ordered[0].KestrelMaxReadBufferBytes.Should().Be(32_768);
        catalog.Ordered[^1].ConnectionPoolSize.Should().Be(16);
    }

    [Theory]
    [InlineData(134_217_728L, "50000 100000", 16L * 1024 * 1024 * 1024, 16, 128L, 0.5, "nano")]
    [InlineData(134_217_728L, "max 100000", 16L * 1024 * 1024 * 1024, 16, 128L, 16.0, "nano")]
    [InlineData(268_435_456L, "100000 100000", 16L * 1024 * 1024 * 1024, 16, 256L, 1.0, "nano")]
    [InlineData(268_435_456L, "150000 100000", 16L * 1024 * 1024 * 1024, 16, 256L, 1.5, "micro")]
    [InlineData(536_870_912L, "200000 100000", 16L * 1024 * 1024 * 1024, 16, 512L, 2.0, "small")]
    [InlineData(1024L * 1024 * 1024, "400000 100000", 16L * 1024 * 1024 * 1024, 16, 1024L, 4.0, "medium")]
    [InlineData(-1L, null, 16L * 1024 * 1024 * 1024, 16, 16_384L, 16.0, "large")]
    public void HostDetectorAndBracketSelection_UseCgroupV2AndConservativeMinimum(
        long cgroupMemBytes,
        string? cgroupCpuMax,
        long hostBytes,
        int hostCpus,
        long expectedMiB,
        double expectedCpus,
        string expectedBracket)
    {
        HostResourceSnapshot snap = HostResourceDetector.Detect(path =>
        {
            if (path == "/sys/fs/cgroup/memory.max")
            {
                return cgroupMemBytes > 0 ? cgroupMemBytes.ToString() : "max\n";
            }
            if (path == "/sys/fs/cgroup/cpu.max")
            {
                return cgroupCpuMax;
            }
            return null;
        }, hostBytes, hostCpus);

        snap.MemoryMiB.Should().Be(expectedMiB);
        snap.CpuCores.Should().BeApproximately(expectedCpus, 0.001);

        ResourceBracketCatalog catalog = ResourceBracketsParser.LoadEmbedded();
        catalog.SelectForHost(snap).Name.Should().Be(expectedBracket);
    }

    [Fact]
    public void HostDetector_FallsBackToCgroupV1_AndIgnoresSentinel()
    {
        HostResourceSnapshot v1 = HostResourceDetector.Detect(path => path switch
        {
            "/sys/fs/cgroup/memory/memory.limit_in_bytes" => "268435456\n",
            "/sys/fs/cgroup/cpu/cpu.cfs_quota_us" => "150000\n",
            "/sys/fs/cgroup/cpu/cpu.cfs_period_us" => "100000\n",
            _ => null,
        }, 8L * 1024 * 1024 * 1024, 8);

        v1.MemoryMiB.Should().Be(256);
        v1.CpuCores.Should().BeApproximately(1.5, 0.001);
        v1.Source.Should().Be("cgroup-v1/cgroup-v1");

        HostResourceSnapshot sentinel = HostResourceDetector.Detect(path => path switch
        {
            "/sys/fs/cgroup/memory/memory.limit_in_bytes" => (1L << 55).ToString(),
            "/sys/fs/cgroup/cpu/cpu.cfs_quota_us" => "-1",
            "/sys/fs/cgroup/cpu/cpu.cfs_period_us" => "100000",
            _ => throw new UnauthorizedAccessException("denied"),
        }, 4L * 1024 * 1024 * 1024, 4);

        sentinel.MemoryMiB.Should().Be(4096);
        sentinel.CpuCores.Should().Be(4.0);
        sentinel.Source.Should().Be("host/host");

        // Verify host fallback bounds and cgroup upper-bound clamping.
        HostResourceSnapshot fallback = HostResourceDetector.Detect(_ => null, 0, 0);
        fallback.MemoryMiB.Should().Be(512);
        fallback.CpuCores.Should().Be(1.0);

        HostResourceSnapshot clamped = HostResourceDetector.Detect(path => path switch
        {
            "/sys/fs/cgroup/memory.max" => (32L * 1024 * 1024 * 1024).ToString(),
            "/sys/fs/cgroup/cpu.max" => "3200000 100000",
            _ => null,
        }, 512L * 1024 * 1024, 2);
        clamped.MemoryMiB.Should().Be(512);
        clamped.CpuCores.Should().Be(2.0);
    }

    [Fact]
    public void Precedence_ExternalYamlAndExplicitSettingsOverrideWithoutClobbering()
    {
        string overridePath = Path.Combine(_tempDir, "brackets-override.yaml");
        File.WriteAllText(overridePath, """
            brackets:
              nano:
                memory_channel_capacity: 4096
              edge_custom:
                max_memory_mib: 96
                max_cpu_cores: 0.5
                memory_channel_capacity: 1024
                connection_pool_size: 1
                kestrel_max_read_buffer_bytes: 8192
            """);

        IConfigurationSection section = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TelemetryEngine:ResourceBracketsFile"] = overridePath,
                ["TelemetryEngine:ResourceBracket"] = "nano",
                ["TelemetryEngine:ConnectionPoolSize"] = "7",
            })
            .Build()
            .GetSection("TelemetryEngine");

        TelemetryEngineOptions opts = section.Get<TelemetryEngineOptions>()!;
        ResolvedResourceBracket resolved = ResourceBracketApplier.Apply(
            opts, section, _tempDir, new HostResourceSnapshot(16_384, 8, "host/host"));

        resolved.BracketName.Should().Be("nano");
        resolved.AutoSelected.Should().BeFalse();
        opts.MemoryChannelCapacity.Should().Be(4096, "external YAML overlay updated nano capacity");
        opts.DatabaseBatchCommitSize.Should().Be(256, "embedded nano default preserved for omitted fields");
        opts.ConnectionPoolSize.Should().Be(7, "explicit TelemetryEngine:ConnectionPoolSize wins over bracket");

        IConfigurationSection customSection = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TelemetryEngine:ResourceBracketsFile"] = "brackets-override.yaml",
                ["TelemetryEngine:ResourceBracket"] = "edge_custom",
            })
            .Build()
            .GetSection("TelemetryEngine");
        TelemetryEngineOptions customOpts = customSection.Get<TelemetryEngineOptions>()!;
        _ = ResourceBracketApplier.Apply(customOpts, customSection, _tempDir, new HostResourceSnapshot(16_384, 8, "host/host"));
        customOpts.MemoryChannelCapacity.Should().Be(1024);
        customOpts.ConnectionPoolSize.Should().Be(1);
        customOpts.KestrelMaxReadBufferBytes.Should().Be(8192);

        // Verify every single bracket-managed option can be explicitly overridden and merged via YAML overlay cleanly.
        string fullOverridePath = Path.Combine(_tempDir, "full-override.yaml");
        File.WriteAllText(fullOverridePath, """
            brackets:
              nano:
                max_memory_mib: 128
                max_cpu_cores: 0.75
                memory_channel_capacity: 1111
                memory_channel_byte_capacity: 2222
                database_batch_commit_size: 333
                database_batch_byte_capacity: 4444
                connection_pool_size: 5
                unpooled_connection_limit: 6
                max_concurrent_connections: 777
                max_concurrent_ingestion_requests: 8
                ingestion_request_byte_budget: 9999
                wal_max_pending_records: 111
                wal_max_pending_bytes: 22222
                wal_max_record_bytes: 3333
                wal_max_flush_records: 44
                wal_max_flush_bytes: 5555
                wal_file_buffer_bytes: 8192
                wal_max_backlog_bytes: 666666
                delivery_journal_max_records: 777
                delivery_journal_max_bytes: 888888
                query_result_cache_max_bytes: 999999
                kestrel_max_read_buffer_bytes: 49152
                kestrel_max_write_buffer_bytes: 57344
            """);

        Dictionary<string, string?> baselineMap = new()
        {
            ["TelemetryEngine:ResourceBracketsFile"] = fullOverridePath,
            ["TelemetryEngine:ResourceBracket"] = "nano",
        };
        IConfigurationSection mergedSec = new ConfigurationBuilder().AddInMemoryCollection(baselineMap).Build().GetSection("TelemetryEngine");
        TelemetryEngineOptions mergedOpts = mergedSec.Get<TelemetryEngineOptions>()!;
        _ = ResourceBracketApplier.Apply(mergedOpts, mergedSec, _tempDir, new HostResourceSnapshot(16_384, 8, "host/host"));
        mergedOpts.MemoryChannelCapacity.Should().Be(1111);
        mergedOpts.MemoryChannelByteCapacity.Should().Be(2222);
        mergedOpts.DatabaseBatchCommitSize.Should().Be(333);
        mergedOpts.DatabaseBatchByteCapacity.Should().Be(4444);
        mergedOpts.ConnectionPoolSize.Should().Be(5);
        mergedOpts.UnpooledConnectionLimit.Should().Be(6);
        mergedOpts.MaxConcurrentConnections.Should().Be(777);
        mergedOpts.MaxConcurrentIngestionRequests.Should().Be(8);
        mergedOpts.IngestionRequestByteBudget.Should().Be(9999);
        mergedOpts.WalMaxPendingRecords.Should().Be(111);
        mergedOpts.WalMaxPendingBytes.Should().Be(22222);
        mergedOpts.WalMaxRecordBytes.Should().Be(3333);
        mergedOpts.WalMaxFlushRecords.Should().Be(44);
        mergedOpts.WalMaxFlushBytes.Should().Be(5555);
        mergedOpts.WalFileBufferBytes.Should().Be(8192);
        mergedOpts.WalMaxBacklogBytes.Should().Be(666666);
        mergedOpts.DeliveryJournalMaxRecords.Should().Be(777);
        mergedOpts.DeliveryJournalMaxBytes.Should().Be(888888);
        mergedOpts.QueryResultCacheMaxBytes.Should().Be(999999);
        mergedOpts.KestrelMaxReadBufferBytes.Should().Be(49152);
        mergedOpts.KestrelMaxWriteBufferBytes.Should().Be(57344);

        Dictionary<string, string?> explicitAll = new(baselineMap)
        {
            ["TelemetryEngine:MemoryChannelCapacity"] = "9101",
            ["TelemetryEngine:MemoryChannelByteCapacity"] = "9102",
            ["TelemetryEngine:DatabaseBatchCommitSize"] = "9103",
            ["TelemetryEngine:DatabaseBatchByteCapacity"] = "9104",
            ["TelemetryEngine:ConnectionPoolSize"] = "9",
            ["TelemetryEngine:UnpooledConnectionLimit"] = "10",
            ["TelemetryEngine:MaxConcurrentConnections"] = "9105",
            ["TelemetryEngine:MaxConcurrentIngestionRequests"] = "11",
            ["TelemetryEngine:IngestionRequestByteBudget"] = "9106",
            ["TelemetryEngine:WalMaxPendingRecords"] = "9107",
            ["TelemetryEngine:WalMaxPendingBytes"] = "9108",
            ["TelemetryEngine:WalMaxRecordBytes"] = "9109",
            ["TelemetryEngine:WalMaxFlushRecords"] = "91",
            ["TelemetryEngine:WalMaxFlushBytes"] = "9110",
            ["TelemetryEngine:WalFileBufferBytes"] = "16384",
            ["TelemetryEngine:WalMaxBacklogBytes"] = "9111",
            ["TelemetryEngine:DeliveryJournalMaxRecords"] = "9112",
            ["TelemetryEngine:DeliveryJournalMaxBytes"] = "9113",
            ["TelemetryEngine:QueryResultCacheMaxBytes"] = "9114",
            ["TelemetryEngine:KestrelMaxReadBufferBytes"] = "32768",
            ["TelemetryEngine:KestrelMaxWriteBufferBytes"] = "32768",
        };
        IConfigurationSection explicitSec = new ConfigurationBuilder().AddInMemoryCollection(explicitAll).Build().GetSection("TelemetryEngine");
        TelemetryEngineOptions explicitOpts = explicitSec.Get<TelemetryEngineOptions>()!;
        _ = ResourceBracketApplier.Apply(explicitOpts, explicitSec, _tempDir, new HostResourceSnapshot(128, 0.5, "host/host"));
        explicitOpts.MemoryChannelCapacity.Should().Be(9101);
        explicitOpts.MemoryChannelByteCapacity.Should().Be(9102);
        explicitOpts.DatabaseBatchCommitSize.Should().Be(9103);
        explicitOpts.DatabaseBatchByteCapacity.Should().Be(9104);
        explicitOpts.ConnectionPoolSize.Should().Be(9);
        explicitOpts.UnpooledConnectionLimit.Should().Be(10);
        explicitOpts.MaxConcurrentConnections.Should().Be(9105);
        explicitOpts.MaxConcurrentIngestionRequests.Should().Be(11);
        explicitOpts.IngestionRequestByteBudget.Should().Be(9106);
        explicitOpts.WalMaxPendingRecords.Should().Be(9107);
        explicitOpts.WalMaxPendingBytes.Should().Be(9108);
        explicitOpts.WalMaxRecordBytes.Should().Be(9109);
        explicitOpts.WalMaxFlushRecords.Should().Be(91);
        explicitOpts.WalMaxFlushBytes.Should().Be(9110);
        explicitOpts.WalFileBufferBytes.Should().Be(16384);
        explicitOpts.WalMaxBacklogBytes.Should().Be(9111);
        explicitOpts.DeliveryJournalMaxRecords.Should().Be(9112);
        explicitOpts.DeliveryJournalMaxBytes.Should().Be(9113);
        explicitOpts.QueryResultCacheMaxBytes.Should().Be(9114);
        explicitOpts.KestrelMaxReadBufferBytes.Should().Be(32768);
        explicitOpts.KestrelMaxWriteBufferBytes.Should().Be(32768);
    }

    [Theory]
    [InlineData("")]
    [InlineData("other:\n  nano:\n    connection_pool_size: 2")]
    [InlineData("brackets:\n")]
    [InlineData("brackets:\n  not_a_mapping")]
    [InlineData("brackets:\n  nano: 123")]
    [InlineData("brackets:\n  nano:\n    connection_pool_size: 2\nextra:\n  x: 1")]
    [InlineData("brackets:\n  nano:\n    connection_pool_size: 2\n  small:\n  x: 1")]
    [InlineData("brackets:\n  nano:\n    connection_pool_size: 2\n      max_memory_mib: 128")]
    [InlineData("brackets:\n  auto:\n    connection_pool_size: 2")]
    [InlineData("brackets:\n\tnano:\n    connection_pool_size: 2")]
    [InlineData("brackets:\n  nano:\n    unknown_key: 1")]
    [InlineData("brackets:\n  nano:\n    connection_pool_size: 0")]
    [InlineData("brackets:\n  nano:\n    max_memory_mib: -5")]
    [InlineData("brackets:\n  nano:\n    max_cpu_cores: NaN")]
    [InlineData("brackets:\n  nano:\n    connection_pool_size: 2\n  nano:\n    connection_pool_size: 4")]
    [InlineData("brackets:\n  nano:\n    connection_pool_size:")]
    public void YamlParser_RejectsMalformedOrInvalidDocuments(string invalidYaml)
    {
        Action act = () => ResourceBracketsParser.ParseYaml(invalidYaml);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void YamlParser_HandlesCommentsBlankLinesAndQuotedScalars()
    {
        ResourceBracketCatalog parsed = ResourceBracketsParser.ParseYaml("""
            # top comment

            brackets:
              custom: # inline comment
                max_memory_mib: "256"
                max_cpu_cores: '1.5'
                connection_pool_size: 3
            """);

        parsed.TryGet("custom", out ResourceBracketProfile? profile).Should().BeTrue();
        profile!.MaxMemoryMiB.Should().Be(256);
        profile.MaxCpuCores.Should().Be(1.5);
        profile.ConnectionPoolSize.Should().Be(3);
    }

    [Fact]
    public void ApplierAndCli_RejectUnknownBracketMissingFileAndSmallKestrelBuffers()
    {
        IConfigurationSection missingFileSec = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TelemetryEngine:ResourceBracketsFile"] = "does-not-exist.yaml",
            })
            .Build()
            .GetSection("TelemetryEngine");
        Action a1 = () => ResourceBracketApplier.Apply(missingFileSec.Get<TelemetryEngineOptions>()!, missingFileSec, _tempDir);
        a1.Should().Throw<InvalidOperationException>().WithMessage("*does not exist*");

        string giantFile = Path.Combine(_tempDir, "giant.yaml");
        File.WriteAllText(giantFile, new string(' ', 1024 * 1025));
        IConfigurationSection giantSec = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TelemetryEngine:ResourceBracketsFile"] = giantFile,
            })
            .Build()
            .GetSection("TelemetryEngine");
        Action aGiant = () => ResourceBracketApplier.Apply(giantSec.Get<TelemetryEngineOptions>()!, giantSec, _tempDir);
        aGiant.Should().Throw<InvalidOperationException>().WithMessage("*exceeds 1 MiB*");

        IConfigurationSection unknownBracketSec = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TelemetryEngine:ResourceBracket"] = "galactic",
            })
            .Build()
            .GetSection("TelemetryEngine");
        Action a2 = () => ResourceBracketApplier.Apply(unknownBracketSec.Get<TelemetryEngineOptions>()!, unknownBracketSec, _tempDir);
        a2.Should().Throw<InvalidOperationException>().WithMessage("*Unknown*galactic*");

        string schemaPath = Path.Combine(_tempDir, "valid.json");
        File.WriteAllText(schemaPath, JsonSerializer.Serialize(new
        {
            TelemetryEngine = new
            {
                JwtSymmetricKey = "this-is-a-test-jwt-key-at-least-32-bytes-long!!",
                WriteAheadLogDirectory = _tempDir,
                ResourceBracket = "nano",
            }
        }));

        StringWriter stdout = new();
        StringWriter stderr = new();
        bool handled = ConfigurationValidationRunner.TryRun(
            ["--validate-config", "--TelemetryEngine:SchemaFile=" + schemaPath],
            _tempDir, new Dictionary<string, string?>(), stdout, stderr, out int exitCode);
        handled.Should().BeTrue();
        exitCode.Should().Be(0);
        ConfigurationValidationResponse? resp = JsonSerializer.Deserialize(
            stdout.ToString().Trim(), TelemetryAotContext.Default.ConfigurationValidationResponse);
        resp.Should().NotBeNull();
        resp!.ResourceBracket.Should().Be("nano");
        resp.MemoryMiB.Should().BeGreaterThan(0);

        StringWriter badOut = new();
        StringWriter badErr = new();
        ConfigurationValidationRunner.TryRun(
            ["--validate-config", "--TelemetryEngine:SchemaFile=" + schemaPath, "--TelemetryEngine:KestrelMaxReadBufferBytes=512"],
            _tempDir, new Dictionary<string, string?>(), badOut, badErr, out int badExit);
        badExit.Should().Be(1);
    }

    [Fact]
    public async Task SlimHost_AppliesResourceBracketToOptions_AndSupportsGuidRouteConstraint()
    {
        using SlimTestFactory factory = new(_tempDir);
        IOptions<TelemetryEngineOptions> resolved = factory.Services.GetRequiredService<IOptions<TelemetryEngineOptions>>();
        resolved.Value.ResourceBracket.Should().Be("nano");
        resolved.Value.ConnectionPoolSize.Should().Be(2);
        resolved.Value.MemoryChannelCapacity.Should().Be(2048);

        using HttpClient client = factory.CreateClient();
        HttpResponseMessage health = await client.GetAsync("/health");
        health.StatusCode.Should().Be(HttpStatusCode.OK);

        // Verify `:guid` inline route constraint matches after CreateSlimBuilder + GuidRouteConstraint registration.
        HttpResponseMessage job = await client.GetAsync($"/api/v1/telemetry/import/jobs/{Guid.NewGuid()}");
        string body = await job.Content.ReadAsStringAsync();
        job.StatusCode.Should().Be(HttpStatusCode.Unauthorized, body);
    }

    private sealed class SlimTestFactory(string dir) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.UseSetting("TelemetryEngine:WriteAheadLogDirectory", Path.Combine(dir, "wal"));
            builder.UseSetting("TelemetryEngine:JwtSymmetricKey", "this-is-a-test-jwt-key-at-least-32-bytes-long!!");
            builder.UseSetting("TelemetryEngine:ResourceBracket", "nano");
            builder.UseSetting("TelemetryEngine:EnableImportJobs", "true");
            builder.UseSetting("TelemetryEngine:EnableNdjsonImport", "true");
            builder.UseSetting("TelemetryEngine:AllowedProjectKeys", "unit-key-1");
        }
    }
}
