using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Features.GetSchema;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.SourceMapping;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

namespace Nealytics.Engine.Tests.Unit;

[Collection("Project context hosts")]
public sealed class LiveReloadParanoidTests
{
    private const string ValidAdminKeyA = "admin-reload-key-alpha-123456";
    private const string ValidAdminKeyB = "admin-reload-key-bravo-789012";

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", false)]
    [InlineData("too-short-15chr", false)]
    [InlineData(" admin-key-with-space-16", false)]
    [InlineData("admin-key-with-space-16 ", false)]
    [InlineData("admin key inside-16ch", false)]
    [InlineData("admin\tkey-ctrl-16ch", false)]
    [InlineData("admin-key-nonascii-\u0080-16", false)]
    public void ValidateAdminReloadKeyEnforcesLengthAsciiWhitespaceAndCollisionRules(string? candidateKey, bool expectValid)
    {
        var opts = new TelemetryEngineOptions
        {
            AllowedProjectKeys = "allowed-key-123456",
            IngestionKeys = [new() { Key = "scoped-key-123456", Scope = "server", ProjectId = "p" }]
        };
        var validator = new ApiKeyValidator(Options.Create(opts), NullLogger<ApiKeyValidator>.Instance);

        if (expectValid)
        {
            ConfigurationValidationRunner.ValidateAdminReloadKey(candidateKey, validator);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => ConfigurationValidationRunner.ValidateAdminReloadKey(candidateKey, validator));
        }
    }

    [Fact]
    public void ValidateAdminReloadKeyBoundsAndKeyCollisionsWorkStrictly()
    {
        var opts = new TelemetryEngineOptions
        {
            AllowedProjectKeys = "allowed-key-01234567",
            IngestionKeys = [new() { Key = "scoped-key-012345678", Scope = "server", ProjectId = "p" }]
        };
        var validator = new ApiKeyValidator(Options.Create(opts), NullLogger<ApiKeyValidator>.Instance);

        // Exact min (16) and max (256) succeed; 257 and collisions throw.
        ConfigurationValidationRunner.ValidateAdminReloadKey(new string('a', 16), validator);
        ConfigurationValidationRunner.ValidateAdminReloadKey(new string('b', 256), validator);
        Assert.Throws<InvalidOperationException>(() => ConfigurationValidationRunner.ValidateAdminReloadKey(new string('c', 257), validator));
        Assert.Throws<InvalidOperationException>(() => ConfigurationValidationRunner.ValidateAdminReloadKey("allowed-key-01234567", validator));
        Assert.Throws<InvalidOperationException>(() => ConfigurationValidationRunner.ValidateAdminReloadKey("scoped-key-012345678", validator));
    }

    [Fact]
    public void CompatibilityGuardRejectsTopologicalAndDestructiveChangesAndDetectsStorageNeeds()
    {
        TelemetryEngineOptions BaseOptions() => new()
        {
            AdminReloadKey = ValidAdminKeyA,
            Dimensions = [new() { Name = "region", Type = "String" }],
            Measures = [new() { Name = "amount", Type = "Int64", Aggregations = "sum,count" }],
            TenantAttributes = [new() { Name = "cohort" }],
            Rollups = [new() { Name = "r1", Grain = "day", Dimensions = "region", Measures = "amount:sum" }],
            RetentionDays = 90,
            EventTypeRetention = [new() { EventType = "click", Days = 30 }],
            Kafka = new() { Enabled = true, BootstrapServers = "b:9092", Topic = "t", GroupId = "g", ProjectKey = "k", SourceMapping = new() { Fields = new() { ["eventId"] = new() { Path = ["id"] } } } },
            HttpSources = [new() { Name = "h1", ProjectId = "p", Url = "https://example.com/a.ndjson", Headers = new() { ["X-Tok"] = "1" } }],
            GcsSources = [new() { Name = "g1", ProjectId = "p", Bucket = "b", Prefix = "p/", AccessKey = "a", SecretKey = "s" }],
            S3Sources = [new() { Name = "s1", ProjectId = "p", Endpoint = "https://s3.local", Bucket = "b", Region = "us-east-1", Prefix = "p/" }]
        };

        static StorageSchema CompileStorage(TelemetryEngineOptions opts)
        {
            var dims = new DimensionRegistry(opts);
            var meas = new MeasureRegistry(opts, dims);
            var attrs = new TenantAttributeRegistry(opts);
            var rollups = new RollupRegistry(opts, dims, meas, attrs);
            return new StorageSchema(dims, meas, attrs, rollups);
        }

        TelemetryEngineOptions current = BaseOptions();
        StorageSchema currentStorage = CompileStorage(current);

        // Identical candidate -> zero incompatibilities, zero storage reconciliation needed.
        TelemetryEngineOptions same = BaseOptions();
        StorageSchema sameStorage = CompileStorage(same);
        Assert.Empty(ReloadCompatibilityGuard.Check(current, currentStorage, same, sameStorage));
        Assert.False(ReloadCompatibilityGuard.RequiresStorageReconciliation(current, currentStorage, same, sameStorage));

        // Null list tolerance & null string equality
        TelemetryEngineOptions nullStrings = BaseOptions();
        nullStrings.ClusterName = null!;
        Assert.Empty(ReloadCompatibilityGuard.Check(current, currentStorage, nullStrings, sameStorage));

        same.EventTypeRetention = null!;
        same.HttpSources = null!;
        same.GcsSources = null!;
        same.S3Sources = null!;
        Assert.Contains("topology:HttpSources", ReloadCompatibilityGuard.Check(current, currentStorage, same, sameStorage));
        Assert.Contains("topology:GcsSources", ReloadCompatibilityGuard.Check(current, currentStorage, same, sameStorage));
        Assert.Contains("topology:S3Sources", ReloadCompatibilityGuard.Check(current, currentStorage, same, sameStorage));
        Assert.True(ReloadCompatibilityGuard.RequiresStorageReconciliation(current, currentStorage, same, sameStorage));

        TelemetryEngineOptions emptyBase = BaseOptions();
        emptyBase.EventTypeRetention = null!;
        Assert.False(ReloadCompatibilityGuard.RequiresStorageReconciliation(emptyBase, currentStorage, same, sameStorage));

        // Removing AdminReloadKey requires restart
        TelemetryEngineOptions noKey = BaseOptions();
        noKey.AdminReloadKey = "";
        Assert.Contains("topology:AdminReloadKey", ReloadCompatibilityGuard.Check(current, currentStorage, noKey, CompileStorage(noKey)));

        // Topological diffs
        var topoMutations = new Action<TelemetryEngineOptions>[]
        {
            o => o.ClickHouseConnectionString = "Host=other;",
            o => o.ClusterName = "c2",
            o => o.WriteAheadLogDirectory = "/tmp/other-wal",
            o => o.WalIoBackend = "io_uring",
            o => o.WalRingEntries = 16,
            o => o.WalFileBufferBytes = 131_072,
            o => o.WalMaxBacklogBytes = 2_000_000_000L,
            o => o.WalMaxPendingRecords = 8_192,
            o => o.WalMaxPendingBytes = 67_108_864,
            o => o.WalMaxRecordBytes = 8_388_608,
            o => o.WalMaxFlushRecords = 512,
            o => o.WalMaxFlushBytes = 8_388_608,
            o => o.MemoryChannelCapacity = 50_000,
            o => o.MemoryChannelByteCapacity = 33_554_432,
            o => o.DatabaseBatchByteCapacity = 8_388_608,
            o => o.DatabaseBatchCommitSize = 5_000,
            o => o.DeliveryJournalMaxRecords = 50_000,
            o => o.DeliveryJournalMaxBytes = 134_217_728,
            o => o.DeliveryRetryMaxAgeSeconds = 600,
            o => o.EnableAsyncInsert = true,
            o => o.EnableWireCompression = false,
            o => o.IngestionExecutionPath = "custom",
            o => o.MaxConcurrentIngestionRequests = 32,
            o => o.IngestionRequestByteBudget = 33_554_432,
            o => o.MaxRequestBodyBytes = 2_097_152,
            o => o.MaxConcurrentConnections = 10_000,
            o => o.EnableRequestDecompression = false,
            o => o.RateLimitPermitCount = 500,
            o => o.RateLimitWindowSeconds = 5,
            o => o.RateLimitQueueSize = 100,
            o => o.CorsAllowedOrigins = "https://example.org",
            o => o.EnablePrometheusScrape = true,
            o => o.JwtIssuer = "iss2",
            o => o.JwtAudience = "aud2",
            o => o.JwtPublicKeyPem = "pem2",
            o => o.JwtJwksUrl = "https://jwks",
            o => o.JwtJwksRefreshMinutes = 10,
            o => o.JwtSymmetricKey = "sym2",
            o => o.JwtClockSkewSeconds = 60,
            o => o.ReadScopeClaim = "scp",
            o => o.AllowLegacyProjectSchema = true,
            o => o.MaxProjectSchemas = 256,
            o => o.ConnectionPoolSize = 8,
            o => o.UnpooledConnectionLimit = 8,
            o => o.WriteConnectionPoolSize = 2,
            o => o.ProbeConnectionPoolSize = 2,
            o => o.MaintenanceConnectionPoolSize = 2,
            o => o.ConnectionAcquireTimeoutSeconds = 20,
            o => o.ProbeTimeoutSeconds = 5,
            o => o.ConnectionMaxIdleSeconds = 120,
            o => o.EnableCsvImport = true,
            o => o.EnableNdjsonImport = true,
            o => o.ImportMaxConcurrency = 4,
            o => o.EnableImportJobs = true,
            o => o.ImportJobMaxJobs = 128,
            o => o.EnableQuarantine = true,
            o => o.QuarantineMaxRecords = 1024,
            o => o.QuarantineMaxPayloadBytes = 32768,
            o => o.EnableQueryResultCache = true,
            o => o.QueryResultCacheMaxBytes = 33_554_432,
            o => o.QueryResultCacheMaxEntryBytes = 131_072,
            o => o.QueryResultCacheTtlSeconds = 30,
            o => o.MaxConcurrentQueriesPerProject = 128,
            o => o.MaxConcurrentQueriesPerTenant = 16,
            o => o.QueryMaxExecutionSeconds = 10,
            o => o.QueryMaxRowsToRead = 5_000_000,
            o => o.QueryMaxBytesToRead = 50_000_000,
            o => o.BackfillRollups = false,
            o => o.BackfillSessionsPerSlice = 10_000,
            o => o.Kafka!.Enabled = false,
            o => o.Kafka!.BootstrapServers = "b2:9092",
            o => o.Kafka!.Topic = "t2",
            o => o.Kafka!.GroupId = "g2",
            o => o.Kafka!.ProjectKey = "k2",
            o => o.Kafka!.InitialOffset = "earliest",
            o => o.Kafka!.SecurityProtocol = "plaintext",
            o => o.Kafka!.SaslMechanism = "scram-sha-256",
            o => o.Kafka!.SaslUsername = "u2",
            o => o.Kafka!.SaslPassword = "p2",
            o => o.Kafka!.SslCaLocation = "/ca.pem",
            o => o.Kafka!.MaxMessageBytes = 131_072,
            o => o.Kafka!.QueueBufferKiB = 2048,
            o => o.Kafka!.MaxPollIntervalMs = 60_000,
            o => o.Kafka!.PoisonSkipPartition = 0,
            o => o.Kafka!.PoisonSkipOffset = 10,
            o => o.Kafka!.PoisonPolicy = "quarantine",
            o => o.Kafka!.SourceMapping = null,
            o => o.Kafka!.SourceMapping!.Fields["other"] = new() { Default = "x" },
            o => o.Kafka!.SourceMapping!.Fields = new() { ["otherId"] = new() { Path = ["id"] } },
            o => o.Kafka!.SourceMapping!.Fields["eventId"].Default = "d",
            o => o.Kafka!.SourceMapping!.Fields["eventId"].Path = ["other_id"],
            o => o.HttpSources = [],
            o => o.HttpSources[0].Name = "h2",
            o => o.HttpSources[0].ProjectId = "p2",
            o => o.HttpSources[0].Url = "https://example.com/b.ndjson",
            o => o.HttpSources[0].IdentityKey = "id2",
            o => o.HttpSources[0].AllowInsecureHttp = true,
            o => o.HttpSources[0].MaxObjectBytes = 1024,
            o => o.HttpSources[0].RequestTimeoutSeconds = 5,
            o => o.HttpSources[0].Format = "csv",
            o => o.HttpSources[0].Headers = null!,
            o => o.HttpSources[0].Headers = [],
            o => o.HttpSources[0].Headers = new() { ["X-Other"] = "1" },
            o => o.HttpSources[0].Headers["X-Tok"] = "2",
            o => o.GcsSources = [],
            o => o.GcsSources[0].Name = "g2",
            o => o.GcsSources[0].ProjectId = "p2",
            o => o.GcsSources[0].Endpoint = "https://gcs2.local",
            o => o.GcsSources[0].Bucket = "b2",
            o => o.GcsSources[0].Prefix = "q/",
            o => o.GcsSources[0].AccessKey = "a2",
            o => o.GcsSources[0].SecretKey = "s2",
            o => o.GcsSources[0].IdentityKey = "id2",
            o => o.GcsSources[0].AllowInsecureHttp = true,
            o => o.GcsSources[0].MaxObjectBytes = 1024,
            o => o.GcsSources[0].RequestTimeoutSeconds = 5,
            o => o.GcsSources[0].Format = "csv",
            o => o.S3Sources = [],
            o => o.S3Sources[0].Name = "s2",
            o => o.S3Sources[0].ProjectId = "p2",
            o => o.S3Sources[0].Endpoint = "https://s3-2.local",
            o => o.S3Sources[0].Bucket = "b2",
            o => o.S3Sources[0].Region = "eu-west-1",
            o => o.S3Sources[0].Prefix = "q/",
            o => o.S3Sources[0].AccessKey = "a2",
            o => o.S3Sources[0].SecretKey = "s2",
            o => o.S3Sources[0].SessionToken = "st2",
            o => o.S3Sources[0].PathStyle = false,
            o => o.S3Sources[0].AllowInsecureHttp = true,
            o => o.S3Sources[0].MaxObjectBytes = 1024,
            o => o.S3Sources[0].RequestTimeoutSeconds = 5,
            o => o.S3Sources[0].Format = "csv"
        };
        foreach (Action<TelemetryEngineOptions> mutate in topoMutations)
        {
            TelemetryEngineOptions cand = BaseOptions();
            mutate(cand);
            Assert.NotEmpty(ReloadCompatibilityGuard.Check(current, currentStorage, cand, sameStorage));
        }

        // Reference-equal SourceMapping + Dictionary + Null left-list/right-mapping + EventTypeRetention item/days diff checks.
        TelemetryEngineOptions sharedRef = BaseOptions();
        sharedRef.Kafka!.SourceMapping = current.Kafka!.SourceMapping;
        sharedRef.HttpSources[0].Headers = current.HttpSources[0].Headers;
        Assert.Empty(ReloadCompatibilityGuard.Check(current, currentStorage, sharedRef, sameStorage));

        TelemetryEngineOptions nullRightMapping = BaseOptions();
        nullRightMapping.Kafka!.SourceMapping = null;
        Assert.Contains("topology:Kafka", ReloadCompatibilityGuard.Check(current, currentStorage, nullRightMapping, sameStorage));
        Assert.Contains("topology:Kafka", ReloadCompatibilityGuard.Check(nullRightMapping, currentStorage, current, sameStorage));

        TelemetryEngineOptions nullRightHeaders = BaseOptions();
        nullRightHeaders.HttpSources[0].Headers = null!;
        Assert.Contains("topology:HttpSources", ReloadCompatibilityGuard.Check(current, currentStorage, nullRightHeaders, sameStorage));
        Assert.Contains("topology:HttpSources", ReloadCompatibilityGuard.Check(nullRightHeaders, currentStorage, current, sameStorage));

        TelemetryEngineOptions nullSourcesBase = BaseOptions();
        nullSourcesBase.HttpSources = null!;
        nullSourcesBase.GcsSources = null!;
        nullSourcesBase.S3Sources = null!;
        Assert.NotEmpty(ReloadCompatibilityGuard.Check(nullSourcesBase, currentStorage, BaseOptions(), sameStorage));

        TelemetryEngineOptions evtNameDiff = BaseOptions();
        evtNameDiff.EventTypeRetention = [new() { EventType = "other", Days = 30 }];
        Assert.True(ReloadCompatibilityGuard.RequiresStorageReconciliation(current, currentStorage, evtNameDiff, sameStorage));

        // Inactive/null Kafka equivalence
        TelemetryEngineOptions kNull = BaseOptions();
        kNull.Kafka = null;
        TelemetryEngineOptions kDisabled = BaseOptions();
        kDisabled.Kafka!.Enabled = false;
        Assert.DoesNotContain("topology:Kafka", ReloadCompatibilityGuard.Check(kNull, currentStorage, kDisabled, sameStorage));

        // Destructive dimension removal and type change
        TelemetryEngineOptions dimRemoved = BaseOptions();
        dimRemoved.Dimensions = [];
        dimRemoved.Rollups = [];
        Assert.Contains("dimension_removed_or_type_changed:region",
            ReloadCompatibilityGuard.Check(current, currentStorage, dimRemoved, CompileStorage(dimRemoved)));

        TelemetryEngineOptions dimType = BaseOptions();
        dimType.Dimensions = [new() { Name = "region", Type = "LowCardinality" }];
        Assert.Contains("dimension_removed_or_type_changed:region",
            ReloadCompatibilityGuard.Check(current, currentStorage, dimType, CompileStorage(dimType)));

        // Measure removed / type changed
        TelemetryEngineOptions measRemoved = BaseOptions();
        measRemoved.Measures = [];
        measRemoved.Rollups = [];
        Assert.Contains("measure_removed_or_type_changed:amount",
            ReloadCompatibilityGuard.Check(current, currentStorage, measRemoved, CompileStorage(measRemoved)));

        TelemetryEngineOptions measType = BaseOptions();
        measType.Measures = [new() { Name = "amount", Type = "Float64", Aggregations = "sum,count" }];
        Assert.Contains("measure_removed_or_type_changed:amount",
            ReloadCompatibilityGuard.Check(current, currentStorage, measType, CompileStorage(measType)));

        // Tenant attribute removed
        TelemetryEngineOptions attrRemoved = BaseOptions();
        attrRemoved.TenantAttributes = [];
        Assert.Contains("tenant_attribute_removed:cohort",
            ReloadCompatibilityGuard.Check(current, currentStorage, attrRemoved, CompileStorage(attrRemoved)));

        // Rollup removed or DDL modified
        TelemetryEngineOptions rollupRemoved = BaseOptions();
        rollupRemoved.Rollups = [];
        Assert.Contains("rollup_removed_or_modified:r1",
            ReloadCompatibilityGuard.Check(current, currentStorage, rollupRemoved, CompileStorage(rollupRemoved)));

        TelemetryEngineOptions rollupModified = BaseOptions();
        rollupModified.Rollups = [new() { Name = "r1", Grain = "hour", Dimensions = "region", Measures = "amount:sum" }];
        Assert.Contains("rollup_removed_or_modified:r1",
            ReloadCompatibilityGuard.Check(current, currentStorage, rollupModified, CompileStorage(rollupModified)));

        // Additive evolutions succeed and signal storage reconciliation precisely when needed.
        TelemetryEngineOptions addDim = BaseOptions();
        addDim.Dimensions.Add(new() { Name = "channel", Type = "LowCardinality" });
        StorageSchema addDimStorage = CompileStorage(addDim);
        Assert.Empty(ReloadCompatibilityGuard.Check(current, currentStorage, addDim, addDimStorage));
        Assert.True(ReloadCompatibilityGuard.RequiresStorageReconciliation(current, currentStorage, addDim, addDimStorage));

        TelemetryEngineOptions addMeas = BaseOptions();
        addMeas.Measures.Add(new() { Name = "latency", Type = "Int64", Aggregations = "sum" });
        Assert.True(ReloadCompatibilityGuard.RequiresStorageReconciliation(current, currentStorage, addMeas, CompileStorage(addMeas)));

        TelemetryEngineOptions addRollup = BaseOptions();
        addRollup.Rollups.Add(new() { Name = "r2", Grain = "hour", Dimensions = "region", Measures = "amount:sum" });
        Assert.True(ReloadCompatibilityGuard.RequiresStorageReconciliation(current, currentStorage, addRollup, CompileStorage(addRollup)));

        TelemetryEngineOptions chgRetention = BaseOptions();
        chgRetention.RetentionDays = 180;
        Assert.True(ReloadCompatibilityGuard.RequiresStorageReconciliation(current, currentStorage, chgRetention, CompileStorage(chgRetention)));

        TelemetryEngineOptions chgEvtRetention = BaseOptions();
        chgEvtRetention.EventTypeRetention = [new() { EventType = "click", Days = 60 }];
        Assert.True(ReloadCompatibilityGuard.RequiresStorageReconciliation(current, currentStorage, chgEvtRetention, CompileStorage(chgEvtRetention)));

        TelemetryEngineOptions noAttrStart = BaseOptions();
        noAttrStart.TenantAttributes = [];
        Assert.True(ReloadCompatibilityGuard.RequiresStorageReconciliation(noAttrStart, CompileStorage(noAttrStart), current, currentStorage));

        // Retiring existing dim/measure is compatible without storage DDL.
        TelemetryEngineOptions retired = BaseOptions();
        retired.Dimensions[0].Retired = true;
        retired.Measures[0].Retired = true;
        retired.Rollups = [new() { Name = "r1", Grain = "day" }]; // empty rollup wait: let's test retire on non-rollup
        TelemetryEngineOptions cleanBase = BaseOptions();
        cleanBase.Rollups = [];
        cleanBase.Dimensions.Add(new() { Name = "tmp", Type = "String" });
        TelemetryEngineOptions cleanRetired = BaseOptions();
        cleanRetired.Rollups = [];
        cleanRetired.Dimensions.Add(new() { Name = "tmp", Type = "String", Retired = true });
        Assert.Empty(ReloadCompatibilityGuard.Check(cleanBase, CompileStorage(cleanBase), cleanRetired, CompileStorage(cleanRetired)));
        Assert.False(ReloadCompatibilityGuard.RequiresStorageReconciliation(cleanBase, CompileStorage(cleanBase), cleanRetired, CompileStorage(cleanRetired)));
    }

    [Fact]
    public async Task CoordinatorHttpEndpointsHandleAuthFailuresValidationConflictsAndAtomicSwaps()
    {
        // 1. Host WITHOUT AdminReloadKey exposes 404 on /api/v1/telemetry/admin/reload.
        await using (var disabledFactory = new ProjectContextHttpTests.Factory())
        {
            using HttpClient dc = disabledFactory.CreateClient();
            using var res = await dc.PostAsync("/api/v1/telemetry/admin/reload", null);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        // 2. Host WITH AdminReloadKey backed by live mutable JSON file on disk.
        string tempRoot = Path.Combine(Path.GetTempPath(), "nealytics-d9-unit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string schemaPath = Path.Combine(tempRoot, "schema.json");
        string walDir = Path.Combine(tempRoot, "wal");

        TelemetryEngineOptions BuildConfig(string adminKey, bool addBetaMetric = false, bool addChannel = false,
            bool addV2Key = false, bool invalidMetric = false, bool dropRegion = false, bool changeWal = false)
        {
            TelemetryEngineOptions opts = new()
            {
                AdminReloadKey = adminKey,
                JwtSymmetricKey = NoDatabaseWebFactory.JwtKey,
                ReadScopeClaim = "scope",
                ClickHouseConnectionString = "Host=127.0.0.1;Port=9;Database=nealytics_core;User=default;Password=;",
                WriteAheadLogDirectory = walDir,
                MaxRequestBodyBytes = changeWal ? 2_097_152 : 1_048_576,
                EnableCsvImport = true,
                EnableNdjsonImport = true,
                EnableQueryResultCache = true,
                AllowedProjectKeys = string.Empty,
                IngestionKeys =
                [
                    new() { Key = "alpha-key", Scope = "server", ProjectId = "alpha" },
                    new() { Key = "beta-key", Scope = "server", ProjectId = "beta" },
                    ..(addV2Key ? new IngestionKeyOptions[] { new() { Key = "v2-key", Scope = "server", ProjectId = "alpha" } } : [])
                ],
                CsvSourceMappings = new()
                {
                    ["alpha"] = new()
                    {
                        Fields = new()
                        {
                            ["eventId"] = new() { Path = ["id"] },
                            ["timestamp"] = new() { Path = ["ts"] },
                            ["projectId"] = new() { Default = "alpha" },
                            ["tenantId"] = new() { Path = ["tenant"] },
                            ["eventType"] = new() { Path = ["kind"] }
                        }
                    }
                },
                NdjsonSourceMappings = new()
                {
                    ["alpha"] = new()
                    {
                        Fields = new()
                        {
                            ["eventId"] = new() { Path = ["id"] },
                            ["timestamp"] = new() { Path = ["ts"] },
                            ["projectId"] = new() { Default = "alpha" },
                            ["tenantId"] = new() { Path = ["tenant"] },
                            ["eventType"] = new() { Path = ["kind"] }
                        }
                    }
                },
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = "alpha",
                        Dimensions =
                        [
                            ..(dropRegion ? Array.Empty<DimensionOptions>() : new DimensionOptions[] { new() { Name = "region", Type = "String" } }),
                            ..(addChannel ? new DimensionOptions[] { new() { Name = "channel", Type = "LowCardinality" } } : [])
                        ],
                        Measures = [new() { Name = "amount", Type = "Int64", Aggregations = "sum,avg" }],
                        NamedMetrics =
                        [
                            new() { Name = "activity", EventType = "first" },
                            ..(addBetaMetric ? new NamedMetricOptions[] { new() { Name = "v2_metric", EventType = "second" } } : []),
                            ..(invalidMetric ? new NamedMetricOptions[] { new() { Name = "broken_metric", Measure = "missing_measure", Aggregation = "sum" } } : [])
                        ],
                        EventSegments = [new() { Name = "local", Filters = dropRegion ? ["event_type:first"] : ["region:east"] }],
                        SavedReports =
                        [
                            new() { Name = "overview", Fields = [new() { Name = "value", Metric = "activity" }] },
                            ..(addBetaMetric ? new SavedReportOptions[] { new() { Name = "overview_v2", Fields = [new() { Name = "v2", Metric = "v2_metric" }] } } : [])
                        ]
                    },
                    new()
                    {
                        ProjectId = "beta",
                        Dimensions = [new() { Name = "category", Type = "String" }],
                        NamedMetrics = [new() { Name = "activity", EventType = "second" }]
                    }
                ]
            };
            return opts;
        }

        void WriteSchemaFile(TelemetryEngineOptions opts) =>
            File.WriteAllText(schemaPath, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions> { ["TelemetryEngine"] = opts }));

        string? prevSchema = Environment.GetEnvironmentVariable("TelemetryEngine__SchemaFile");
        string? prevWal = Environment.GetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory");
        string? prevKeys = Environment.GetEnvironmentVariable("TelemetryEngine__AllowedProjectKeys");
        string? prevP0Key = Environment.GetEnvironmentVariable("TelemetryEngine__Projects__0__Key");
        string? prevP0Proj = Environment.GetEnvironmentVariable("TelemetryEngine__Projects__0__ProjectId");
        try
        {
            WriteSchemaFile(BuildConfig(ValidAdminKeyA));
            Environment.SetEnvironmentVariable("TelemetryEngine__AllowedProjectKeys", null);
            Environment.SetEnvironmentVariable("TelemetryEngine__Projects__0__Key", null);
            Environment.SetEnvironmentVariable("TelemetryEngine__Projects__0__ProjectId", null);
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", schemaPath);
            Environment.SetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory", walDir);

            await using var factory = new ProjectContextHttpTests.Factory().WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    foreach (ServiceDescriptor d in services.Where(d => d.ServiceType == typeof(IHostedService)
                        && d.ImplementationType == typeof(TelemetryBatchProcessor)).ToArray())
                    {
                        services.Remove(d);
                    }
                }));

            // Replace schema env var to pure schema.json with no ProjectContextHttpTests overrides
            WriteSchemaFile(BuildConfig(ValidAdminKeyA));
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", schemaPath);
            using HttpClient client = factory.CreateClient();

            static string JwtToken(string projectId, string scopes)
            {
                var creds = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(NoDatabaseWebFactory.JwtKey)), SecurityAlgorithms.HmacSha256);
                var token = new JwtSecurityToken(
                    claims: [new Claim("project_id", projectId), new Claim("tenant_id", "t1"), new Claim("scope", scopes)],
                    expires: DateTime.UtcNow.AddHours(1),
                    signingCredentials: creds);
                return new JwtSecurityTokenHandler().WriteToken(token);
            }

            // Initial schema has ConfigRevision == 1.
            using var schemaReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/schema");
            schemaReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", JwtToken("alpha", "schema"));
            var schema1 = await client.SendAsync(schemaReq);
            Assert.Equal(HttpStatusCode.OK, schema1.StatusCode);
            SchemaResponse body1 = (await schema1.Content.ReadFromJsonAsync<SchemaResponse>())!;
            Assert.Equal(1, body1.ConfigRevision);

            // Seed AnalyticsResultCache on /api/v1/schema (note: /schema bypasses cache, so prime /api/v1/analytics/plan!).
            var cache = factory.Services.GetRequiredService<AnalyticsResultCache>();
            var ck = cache.ComputeKey("alpha", "t1", null, null, ["analytics:read"], "/api/v1/metrics/activity", []);
            cache.Store(ck, "alpha", "{\"ok\":1}"u8.ToArray(), "application/json");
            Assert.True(cache.TryGet(ck, out _, out _));

            // Auth checks: missing, empty, same-length wrong, different-length wrong -> 401
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/v1/telemetry/admin/reload", null)).StatusCode);
            using (var r1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
            {
                r1.Headers.Add("X-Admin-Key", "short");
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(r1)).StatusCode);
            }
            using (var r2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
            {
                r2.Headers.Add("X-Admin-Key", new string('x', ValidAdminKeyA.Length));
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(r2)).StatusCode);
            }

            // Invalid JSON -> 422 invalid_configuration ("Configuration JSON is malformed."), cache + revision untouched
            File.WriteAllText(schemaPath, "{broken-json");
            using (var badJson = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
            {
                badJson.Headers.Add("X-Admin-Key", ValidAdminKeyA);
                HttpResponseMessage resBad = await client.SendAsync(badJson);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, resBad.StatusCode);
                Assert.Contains("Configuration JSON is malformed.", await resBad.Content.ReadAsStringAsync());
            }
            Assert.True(cache.TryGet(ck, out _, out _));

            // Semantic invalid metric -> 422 invalid_configuration
            WriteSchemaFile(BuildConfig(ValidAdminKeyA, invalidMetric: true));
            using (var badMetric = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
            {
                badMetric.Headers.Add("X-Admin-Key", ValidAdminKeyA);
                HttpResponseMessage resMetric = await client.SendAsync(badMetric);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, resMetric.StatusCode);
            }

            // Topological WAL change & Destructive dimension drop -> 409 restart_required
            WriteSchemaFile(BuildConfig(ValidAdminKeyA, changeWal: true, dropRegion: true));
            using (var restartReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
            {
                restartReq.Headers.Add("X-Admin-Key", ValidAdminKeyA);
                HttpResponseMessage res409 = await client.SendAsync(restartReq);
                Assert.Equal(HttpStatusCode.Conflict, res409.StatusCode);
                ReloadErrorResponse err409 = (await res409.Content.ReadFromJsonAsync<ReloadErrorResponse>())!;
                Assert.Equal("restart_required", err409.Error);
                Assert.Contains("topology:MaxRequestBodyBytes", err409.Reasons!);
                Assert.Contains("dimension_removed_or_type_changed:region", err409.Reasons!);
            }
            Assert.Equal(1, factory.Services.GetRequiredService<ProjectCatalog>().Revision);

            // Additive promoted dimension on Port=9 ClickHouse -> 503 storage_unavailable, zero state mutation
            WriteSchemaFile(BuildConfig(ValidAdminKeyA, addChannel: true));
            string fpBefore = factory.Services.GetRequiredService<ClickHouseBatchWriter>().SchemaFingerprint;
            using (var chFail = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
            {
                chFail.Headers.Add("X-Admin-Key", ValidAdminKeyA);
                HttpResponseMessage res503 = await client.SendAsync(chFail);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, res503.StatusCode);
            }
            Assert.Equal(fpBefore, factory.Services.GetRequiredService<ClickHouseBatchWriter>().SchemaFingerprint);
            Assert.Equal(1, factory.Services.GetRequiredService<ProjectCatalog>().Revision);

            // Live hot reload WITHOUT ClickHouse DDL (new metric, saved report, new v2-key, rotate AdminReloadKey A -> B) -> 200 OK
            WriteSchemaFile(BuildConfig(ValidAdminKeyB, addBetaMetric: true, addV2Key: true));
            using (var reloadOk = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
            {
                reloadOk.Headers.Add("X-Admin-Key", ValidAdminKeyA);
                HttpResponseMessage resOk = await client.SendAsync(reloadOk);
                Assert.Equal(HttpStatusCode.OK, resOk.StatusCode);
                ReloadConfigurationResponse okBody = (await resOk.Content.ReadFromJsonAsync<ReloadConfigurationResponse>())!;
                Assert.Equal(2, okBody.ConfigRevision);
                Assert.Equal(2, okBody.Projects);
                Assert.False(okBody.StorageReconciled);
            }

            // Old admin key A now fails 401; new admin key B succeeds; cache cleared; schema shows ConfigRevision == 2 + v2_metric!
            Assert.False(cache.TryGet(ck, out _, out _));
            using (var oldKeyRetry = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload"))
            {
                oldKeyRetry.Headers.Add("X-Admin-Key", ValidAdminKeyA);
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(oldKeyRetry)).StatusCode);
            }
            using (var schemaReq2 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/schema"))
            {
                schemaReq2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", JwtToken("alpha", "schema"));
                SchemaResponse body2 = (await (await client.SendAsync(schemaReq2)).Content.ReadFromJsonAsync<SchemaResponse>())!;
                Assert.Equal(2, body2.ConfigRevision);
                Assert.Contains(body2.NamedMetrics, m => m.Name == "v2_metric");
                Assert.Contains(body2.SavedReports, r => r.Name == "overview_v2");
            }
            // New v2-key immediately accepted on /validate!
            using var valRes = await client.PostAsync(
                "/api/v1/telemetry/validate?k=v2-key",
                new StringContent("""{"projectId":"alpha","tenantId":"t1","sessionId":"s","eventType":"second"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, valRes.StatusCode);

            // Concurrent reload + read/validate stress with rotated ValidAdminKeyB
            Task<HttpResponseMessage>[] parallel = Enumerable.Range(0, 20).Select(i =>
            {
                if (i % 5 == 0)
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/telemetry/admin/reload");
                    req.Headers.Add("X-Admin-Key", ValidAdminKeyB);
                    return client.SendAsync(req);
                }
                var sr = new HttpRequestMessage(HttpMethod.Get, "/api/v1/schema");
                sr.Headers.Authorization = new AuthenticationHeaderValue("Bearer", JwtToken("alpha", "schema"));
                return client.SendAsync(sr);
            }).ToArray();
            HttpResponseMessage[] responses = await Task.WhenAll(parallel);
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.True(factory.Services.GetRequiredService<ProjectCatalog>().Revision >= 6);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", prevSchema);
            Environment.SetEnvironmentVariable("TelemetryEngine__WriteAheadLogDirectory", prevWal);
            Environment.SetEnvironmentVariable("TelemetryEngine__AllowedProjectKeys", prevKeys);
            Environment.SetEnvironmentVariable("TelemetryEngine__Projects__0__Key", prevP0Key);
            Environment.SetEnvironmentVariable("TelemetryEngine__Projects__0__ProjectId", prevP0Proj);
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task CoordinatorHandlesStorageSuccessReconciliationExceptionAndSignalServiceLifecycle()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "nealytics-d9-coord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            TelemetryEngineOptions current = new()
            {
                AdminReloadKey = ValidAdminKeyA,
                JwtSymmetricKey = NoDatabaseWebFactory.JwtKey,
                EnableCsvImport = true,
                EnableNdjsonImport = true,
                WriteAheadLogDirectory = Path.Combine(tempRoot, "wal"),
                Dimensions = [new() { Name = "region", Type = "String" }],
                Measures = [new() { Name = "amount", Type = "Int64", Aggregations = "sum" }]
            };
            TelemetryEngineOptions next = new()
            {
                AdminReloadKey = ValidAdminKeyA,
                JwtSymmetricKey = NoDatabaseWebFactory.JwtKey,
                EnableCsvImport = true,
                EnableNdjsonImport = true,
                WriteAheadLogDirectory = Path.Combine(tempRoot, "wal"),
                Dimensions = [new() { Name = "region", Type = "String" }, new() { Name = "channel", Type = "LowCardinality" }],
                Measures = [new() { Name = "amount", Type = "Int64", Aggregations = "sum" }],
                CsvSourceMappings = new()
                {
                    ["default"] = new()
                    {
                        Fields = new()
                        {
                            ["eventId"] = new() { Path = ["id"] },
                            ["timestamp"] = new() { Path = ["ts"] },
                            ["projectId"] = new() { Default = "p" },
                            ["tenantId"] = new() { Path = ["t"] },
                            ["eventType"] = new() { Default = "a" }
                        }
                    }
                },
                NdjsonSourceMappings = new()
                {
                    ["default"] = new()
                    {
                        Fields = new()
                        {
                            ["eventId"] = new() { Path = ["id"] },
                            ["timestamp"] = new() { Path = ["ts"] },
                            ["projectId"] = new() { Default = "p" },
                            ["tenantId"] = new() { Path = ["t"] },
                            ["eventType"] = new() { Default = "a" }
                        }
                    }
                }
            };
            TelemetryEngineOptions candidate = next;

            var baseline = CompileContext(current);
            var catalog = new ProjectCatalog(current, baseline);
            var keys = new ApiKeyValidator(Options.Create(current), NullLogger<ApiKeyValidator>.Instance);
            var cache = new AnalyticsResultCache(current);
            var ndjsonMappings = new NdjsonSourceMappings(current, catalog);
            var csvMappings = new CsvSourceMappings(current, catalog);
            await using var connFactory = new ClickHouseConnectionFactory(Options.Create(current));
            var writer = new ClickHouseBatchWriter(connFactory, baseline.Dimensions, baseline.Measures,
                Options.Create(current), NullLogger<ClickHouseBatchWriter>.Instance);
            await using var wal = new WriteAheadLogger(Options.Create(current));
            var journal = new Nealytics.Engine.Infrastructure.Storage.Delivery.TelemetryDeliveryJournal(Options.Create(current));
            using var journaledWriter = new JournaledTelemetryBatchWriter(writer, journal, wal, Options.Create(current), baseline.Rollups, null, catalog);
            string initialFp = writer.SchemaFingerprint;

            bool throwSchemaError = false;
            bool throwUnexpectedInSignal = false;
            var coordinator = new ConfigurationReloadCoordinator(
                current,
                tempRoot,
                catalog,
                keys,
                cache,
                connFactory,
                writer,
                NullLoggerFactory.Instance,
                ndjsonMappings,
                csvMappings,
                journaledWriter,
                optionsLoader: () =>
                {
                    if (throwUnexpectedInSignal) throw new OutOfMemoryException("simulated");
                    return candidate;
                },
                schemaReconciler: (_, _, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (throwSchemaError) throw new ClickHouseSchemaMigrator.SchemaReconciliationException("type mismatch");
                    return Task.CompletedTask;
                });

            // SchemaReconciliationException -> 422 invalid_configuration without mutating writer/catalog.
            throwSchemaError = true;
            ReloadAttemptResult r422 = await coordinator.ReloadAsync(CancellationToken.None);
            Assert.Equal(422, r422.StatusCode);
            Assert.Equal("invalid_configuration", r422.Error!.Error);
            Assert.Equal("type mismatch", r422.Error.Message);
            Assert.Equal(initialFp, writer.SchemaFingerprint);
            Assert.Equal(1, catalog.Revision);

            // Succeeded reconciliation -> 200 OK, StorageReconciled = true, writer fingerprint & mappings updated!
            throwSchemaError = false;
            ReloadAttemptResult r200 = await coordinator.ReloadAsync(CancellationToken.None);
            Assert.Equal(200, r200.StatusCode);
            Assert.True(r200.Response!.StorageReconciled);
            Assert.Equal(2, r200.Response.ConfigRevision);
            Assert.NotEqual(initialFp, writer.SchemaFingerprint);
            Assert.NotNull(ndjsonMappings.Find("default"));
            Assert.NotNull(csvMappings.Find("default"));

            // Cancellation inside reconciler propagates OperationCanceledException cleanly.
            candidate = new()
            {
                AdminReloadKey = ValidAdminKeyA,
                JwtSymmetricKey = NoDatabaseWebFactory.JwtKey,
                EnableCsvImport = true,
                EnableNdjsonImport = true,
                WriteAheadLogDirectory = Path.Combine(tempRoot, "wal"),
                Dimensions = [new() { Name = "region", Type = "String" }, new() { Name = "channel", Type = "LowCardinality" }, new() { Name = "extra", Type = "String" }],
                Measures = [new() { Name = "amount", Type = "Int64", Aggregations = "sum" }]
            };
            using var inFlightCts = new CancellationTokenSource();
            var cancelCoordinator = new ConfigurationReloadCoordinator(
                current,
                tempRoot,
                new ProjectCatalog(current, baseline),
                new ApiKeyValidator(Options.Create(current), NullLogger<ApiKeyValidator>.Instance),
                cache,
                connFactory,
                writer,
                NullLoggerFactory.Instance,
                optionsLoader: () => candidate,
                schemaReconciler: (_, _, ct) =>
                {
                    inFlightCts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelCoordinator.ReloadAsync(inFlightCts.Token));

            // Signal service Start/Stop + TriggerSignalReloadAsync for ok, rejected, canceled, and unexpected error branches.
            candidate = next;
            var signalService = new ConfigurationReloadSignalService(coordinator, NullLogger<ConfigurationReloadSignalService>.Instance);
            await signalService.StartAsync(CancellationToken.None);
            await signalService.TriggerSignalReloadAsync(CancellationToken.None);
            candidate = new TelemetryEngineOptions { AdminReloadKey = ValidAdminKeyA, JwtSymmetricKey = NoDatabaseWebFactory.JwtKey, WriteAheadLogDirectory = "/other-wal" };
            await signalService.TriggerSignalReloadAsync(CancellationToken.None);
            using (var sigCancel = new CancellationTokenSource())
            {
                sigCancel.Cancel();
                await signalService.TriggerSignalReloadAsync(sigCancel.Token);
            }
            throwUnexpectedInSignal = true;
            await signalService.TriggerSignalReloadAsync(CancellationToken.None);
            await signalService.StopAsync(CancellationToken.None);

            // Direct JournaledTelemetryBatchWriter pending delivery exclusion test.
            var failingWriter = new FailingDeliveryWriter(writer.SchemaFingerprint);
            string jDir = Path.Combine(tempRoot, "wal_pending");
            var jOpts = Options.Create(new TelemetryEngineOptions { WriteAheadLogDirectory = jDir });
            await using var jWal = new WriteAheadLogger(jOpts);
            var jDel = new Nealytics.Engine.Infrastructure.Storage.Delivery.TelemetryDeliveryJournal(jOpts);
            using var jbw = new JournaledTelemetryBatchWriter(failingWriter, jDel, jWal, jOpts, baseline.Rollups, null, catalog);
            var sampleBatch = new[]
            {
                new GlobalTelemetryPayload
                {
                    EventId = Guid.NewGuid(),
                    WalRecordId = Guid.NewGuid(),
                    ProjectId = "p",
                    TenantId = "t",
                    EventType = "e",
                    Timestamp = DateTime.UtcNow
                }
            };
            await Assert.ThrowsAsync<IOException>(() => jbw.WriteAsync(sampleBatch, 1, CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => jbw.ExecuteExclusiveAsync(_ => Task.CompletedTask, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static ProjectContext CompileContext(TelemetryEngineOptions opts)
    {
        var d = new DimensionRegistry(opts);
        var m = new MeasureRegistry(opts, d);
        var t = new TenantAttributeRegistry(opts);
        var c = new ComputedDimensionRegistry(opts, d, m);
        var lc = new QueryColumns(d, t);
        var qc = new QueryColumns(d, t, c);
        var nm = new NamedMetricRegistry(opts, m);
        var es = new EventSegmentRegistry(opts, qc, m);
        var sr = new SavedReportRegistry(opts, nm, es);
        var ro = new RollupRegistry(opts, d, m, t);
        return new ProjectContext(null, d, m, t, c, lc, new AnalyticsColumns(qc), nm, es, sr, ro);
    }

    private sealed class FailingDeliveryWriter(string schemaFingerprint) : IDeliveryBatchWriter
    {
        private readonly Guid _sourceId = Guid.NewGuid();
        public string SchemaFingerprint => schemaFingerprint;
        public Task<Guid> GetSourceIdAsync(CancellationToken cancellationToken) => Task.FromResult(_sourceId);
        public Task WriteDeliveryAsync(Nealytics.Engine.Infrastructure.Storage.Delivery.TelemetryDeliveryUnit unit, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("write boom"));
    }
}
