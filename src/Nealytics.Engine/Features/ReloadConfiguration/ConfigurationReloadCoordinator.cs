namespace Nealytics.Engine.Features.ReloadConfiguration;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ImportParquet;
using Nealytics.Engine.Features.SourceMapping;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Storage;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

internal sealed record ReloadAttemptResult(
    int StatusCode,
    ReloadConfigurationResponse? Response,
    ReloadErrorResponse? Error);

internal sealed partial class ConfigurationReloadCoordinator : IDisposable
{
    private readonly ProjectCatalog _catalog;
    private readonly ApiKeyValidator _keys;
    private readonly AnalyticsResultCache _cache;
    private readonly ClickHouseConnectionFactory _connectionFactory;
    private readonly ClickHouseBatchWriter _batchWriter;
    private readonly ILoggerFactory _loggerFactory;
    private readonly NdjsonSourceMappings? _ndjsonMappings;
    private readonly CsvSourceMappings? _csvMappings;
    private readonly ParquetSourceMappings? _parquetMappings;
    private readonly JournaledTelemetryBatchWriter? _journaledWriter;
    private readonly Func<TelemetryEngineOptions> _optionsLoader;
    private readonly Func<TelemetryEngineOptions, StorageSchema, CancellationToken, Task> _schemaReconciler;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private TelemetryEngineOptions _activeOptions;

    public ConfigurationReloadCoordinator(
        TelemetryEngineOptions initialOptions,
        string contentRootPath,
        ProjectCatalog catalog,
        ApiKeyValidator keys,
        AnalyticsResultCache cache,
        ClickHouseConnectionFactory connectionFactory,
        ClickHouseBatchWriter batchWriter,
        ILoggerFactory loggerFactory,
        NdjsonSourceMappings? ndjsonMappings = null,
        CsvSourceMappings? csvMappings = null,
        JournaledTelemetryBatchWriter? journaledWriter = null,
        Func<TelemetryEngineOptions>? optionsLoader = null,
        Func<TelemetryEngineOptions, StorageSchema, CancellationToken, Task>? schemaReconciler = null,
        ParquetSourceMappings? parquetMappings = null)
    {
        ArgumentNullException.ThrowIfNull(initialOptions);
        ArgumentException.ThrowIfNullOrEmpty(contentRootPath);
        _activeOptions = initialOptions;
        _catalog = catalog;
        _keys = keys;
        _cache = cache;
        _connectionFactory = connectionFactory;
        _batchWriter = batchWriter;
        _loggerFactory = loggerFactory;
        _ndjsonMappings = ndjsonMappings;
        _csvMappings = csvMappings;
        _parquetMappings = parquetMappings;
        _journaledWriter = journaledWriter;
        _optionsLoader = optionsLoader ?? (() => ConfigurationValidationRunner.LoadOptions(contentRootPath, null, []));
        _schemaReconciler = schemaReconciler ?? ReconcileClickHouseAsync;
    }

    public bool Authorize(string? presentedKey)
    {
        TelemetryEngineOptions active = Volatile.Read(ref _activeOptions);
        string expected = active.AdminReloadKey;
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(presentedKey))
        {
            return false;
        }
        byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        byte[] actualHash = SHA256.HashData(Encoding.UTF8.GetBytes(presentedKey));
        return CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);
    }

    public async Task<ReloadAttemptResult> ReloadAsync(CancellationToken cancellationToken)
    {
        await _reloadLock.WaitAsync(cancellationToken);
        try
        {
            return await ReloadCoreAsync(cancellationToken);
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private async Task<ReloadAttemptResult> ReloadCoreAsync(CancellationToken cancellationToken)
    {
        TelemetryEngineOptions candidate;
        ApiKeyValidator nextKeys;
        ProjectCatalog nextCatalog;
        NdjsonSourceMappings? nextNdjson = null;
        CsvSourceMappings? nextCsv = null;
        ParquetSourceMappings? nextParquet = null;

        try
        {
            candidate = _optionsLoader();
            ConfigurationValidationRunner.ValidateOptions(candidate);
            nextKeys = new ApiKeyValidator(Options.Create(candidate), _loggerFactory.CreateLogger<ApiKeyValidator>());
            ProjectContext baseline = CompileBaseline(candidate);
            nextCatalog = new ProjectCatalog(candidate, baseline);
            if (_ndjsonMappings is not null && candidate.EnableNdjsonImport)
            {
                nextNdjson = new NdjsonSourceMappings(candidate, nextCatalog);
            }
            if (_csvMappings is not null && candidate.EnableCsvImport)
            {
                nextCsv = new CsvSourceMappings(candidate, nextCatalog);
            }
            if (_parquetMappings is not null && candidate.EnableParquetImport)
            {
                nextParquet = new ParquetSourceMappings(candidate, nextCatalog);
            }
        }
        catch (Exception error)
        {
            return new ReloadAttemptResult(
                422,
                null,
                new ReloadErrorResponse("invalid_configuration", DescribeValidationFailure(error)));
        }

        TelemetryEngineOptions active = Volatile.Read(ref _activeOptions);
        IReadOnlyList<string> incompatible = ReloadCompatibilityGuard.Check(
            active,
            _catalog.Storage,
            candidate,
            nextCatalog.Storage);

        if (incompatible.Count > 0)
        {
            return new ReloadAttemptResult(
                409,
                null,
                new ReloadErrorResponse(
                    "restart_required",
                    "Candidate configuration contains changes that require a process restart.",
                    incompatible));
        }

        bool storageReconciled = ReloadCompatibilityGuard.RequiresStorageReconciliation(
            active,
            _catalog.Storage,
            candidate,
            nextCatalog.Storage);

        if (storageReconciled)
        {
            try
            {
                if (_journaledWriter is not null)
                {
                    await _journaledWriter.ExecuteExclusiveAsync(
                        ct => ApplyStorageUpdateAsync(candidate, nextCatalog.Storage, ct),
                        cancellationToken);
                }
                else
                {
                    await ApplyStorageUpdateAsync(candidate, nextCatalog.Storage, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ClickHouseSchemaMigrator.SchemaReconciliationException error)
            {
                return new ReloadAttemptResult(
                    422,
                    null,
                    new ReloadErrorResponse("invalid_configuration", error.Message));
            }
            catch (Exception error)
            {
                return new ReloadAttemptResult(
                    503,
                    null,
                    new ReloadErrorResponse("storage_unavailable", error.Message));
            }
        }

        if (nextNdjson is not null)
        {
            _ndjsonMappings!.ReplaceFrom(nextNdjson);
        }
        if (nextCsv is not null)
        {
            _csvMappings!.ReplaceFrom(nextCsv);
        }
        if (nextParquet is not null)
        {
            _parquetMappings!.ReplaceFrom(nextParquet);
        }
        _keys.ReplaceFrom(nextKeys);
        long revision = _catalog.ReplaceFrom(nextCatalog);
        Volatile.Write(ref _activeOptions, candidate);
        _cache.ClearAll();

        return new ReloadAttemptResult(
            200,
            new ReloadConfigurationResponse(revision, nextCatalog.Declared.Count, storageReconciled, "reloaded"),
            null);
    }

    private async Task ApplyStorageUpdateAsync(
        TelemetryEngineOptions candidate,
        StorageSchema nextStorage,
        CancellationToken cancellationToken)
    {
        await _schemaReconciler(candidate, nextStorage, cancellationToken);
        _batchWriter.ReplaceStorage(nextStorage.Dimensions, nextStorage.Measures);
    }

    private Task ReconcileClickHouseAsync(
        TelemetryEngineOptions candidate,
        StorageSchema nextStorage,
        CancellationToken cancellationToken)
    {
        ClickHouseSchemaMigrator migrator = new(
            _connectionFactory,
            nextStorage.Dimensions,
            nextStorage.Measures,
            nextStorage.Rollups,
            Options.Create(candidate),
            _loggerFactory.CreateLogger<ClickHouseSchemaMigrator>(),
            nextStorage.TenantAttributes,
            nextStorage.ReferenceTables);
        return migrator.ReconcileAsync(cancellationToken);
    }

    private static ProjectContext CompileBaseline(TelemetryEngineOptions options)
    {
        DimensionRegistry dimensions = new(options);
        MeasureRegistry measures = new(options, dimensions);
        TenantAttributeRegistry tenantAttributes = new(options);
        ComputedDimensionRegistry computed = new(options, dimensions, measures);
        ReferenceTableRegistry references = new(options, dimensions);
        QueryColumns legacyColumns = new(dimensions, tenantAttributes, null, references);
        QueryColumns queryColumns = new(dimensions, tenantAttributes, computed, references);
        NamedMetricRegistry metrics = new(options, measures, queryColumns);
        EventSegmentRegistry segments = new(options, queryColumns, measures);
        ActorCohortRegistry cohorts = new(options, queryColumns, measures);
        SavedReportRegistry reports = new(options, metrics, segments, cohorts);
        RollupRegistry rollups = new(options, dimensions, measures, tenantAttributes);
        return new ProjectContext(
            null,
            dimensions,
            measures,
            tenantAttributes,
            computed,
            legacyColumns,
            new AnalyticsColumns(queryColumns),
            metrics,
            segments,
            reports,
            rollups,
            cohorts,
            references);
    }

    private static string DescribeValidationFailure(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is JsonException)
            {
                return "Configuration JSON is malformed.";
            }
        }
        return error.Message;
    }

    public void Dispose() => _reloadLock.Dispose();
}

internal sealed partial class ConfigurationReloadSignalService(
    ConfigurationReloadCoordinator coordinator,
    ILogger<ConfigurationReloadSignalService> logger) : BackgroundService
{
    [LoggerMessage(EventId = 8901, Level = LogLevel.Information,
        Message = "Live configuration reload via SIGHUP completed at revision {Revision} (storageReconciled={StorageReconciled}).")]
    private static partial void LogSignalReloadSucceeded(ILogger logger, long revision, bool storageReconciled);

    [LoggerMessage(EventId = 8902, Level = LogLevel.Warning,
        Message = "Live configuration reload via SIGHUP rejected with status {StatusCode} ({Error}): {Message}")]
    private static partial void LogSignalReloadRejected(ILogger logger, int statusCode, string error, string message);

    [LoggerMessage(EventId = 8903, Level = LogLevel.Error,
        Message = "Live configuration reload via SIGHUP failed unexpectedly.")]
    private static partial void LogSignalReloadFailed(ILogger logger, Exception exception);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PosixSignalRegistration? registration = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
            {
                context.Cancel = true;
                _ = TriggerSignalReloadAsync(stoppingToken);
            });

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task TriggerSignalReloadAsync(CancellationToken cancellationToken)
    {
        try
        {
            ReloadAttemptResult outcome = await coordinator.ReloadAsync(cancellationToken);
            if (outcome.Response is not null)
            {
                LogSignalReloadSucceeded(logger, outcome.Response.ConfigRevision, outcome.Response.StorageReconciled);
            }
            else if (outcome.Error is not null)
            {
                LogSignalReloadRejected(logger, outcome.StatusCode, outcome.Error.Error, outcome.Error.Message);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogSignalReloadFailed(logger, ex);
        }
    }
}
