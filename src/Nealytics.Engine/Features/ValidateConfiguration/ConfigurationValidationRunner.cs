namespace Nealytics.Engine.Features.ValidateConfiguration;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Features.GcsImport;
using Nealytics.Engine.Features.HttpImport;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ImportParquet;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.KafkaIngestion;
using Nealytics.Engine.Features.OutboundSinks;
using Nealytics.Engine.Features.PostgresCdc;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Features.S3Import;
using Nealytics.Engine.Features.SourceMapping;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;
using Nealytics.Engine.Infrastructure.Storage.Wal;

public static class ConfigurationValidationRunner
{
    public static bool TryRun(string[] args, TextWriter standardOutput, TextWriter standardError, out int exitCode) =>
        TryRun(args, AppContext.BaseDirectory, null, standardOutput, standardError, out exitCode);

    internal static bool TryRun(string[] args, string basePath,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        TextWriter standardOutput, TextWriter standardError, out int exitCode)
    {
        if (!Array.Exists(args, arg => arg == "--validate-config"))
        {
            exitCode = 0;
            return false;
        }
        string[] remainingArgs = Array.FindAll(args, arg => arg != "--validate-config");
        try
        {
            TelemetryEngineOptions options = LoadOptions(basePath, environmentOverrides, remainingArgs, out ResolvedResourceBracket resolvedBracket);
            ValidateOptions(options);
            ConfigurationValidationResponse response = new(
                true,
                options.ProjectSchemas.Count,
                options.Kafka?.Enabled == true,
                options.EnableImportJobs,
                ResourceBracket: resolvedBracket.BracketName,
                MemoryMiB: resolvedBracket.Host.MemoryMiB,
                CpuCores: resolvedBracket.Host.CpuCores);
            standardOutput.WriteLine(JsonSerializer.Serialize(
                response, TelemetryAotContext.Default.ConfigurationValidationResponse));
            exitCode = 0;
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or FormatException or IOException or InvalidDataException)
        {
            string message = DescribeFailure(error);
            ConfigurationValidationResponse failure = new(false, 0, false, false, message);
            standardError.WriteLine(JsonSerializer.Serialize(
                failure, TelemetryAotContext.Default.ConfigurationValidationResponse));
            exitCode = 1;
            return true;
        }
    }

    private static string DescribeFailure(Exception error)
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

    internal static TelemetryEngineOptions LoadOptions(string basePath,
        IReadOnlyDictionary<string, string?>? environmentOverrides, string[] remainingArgs) =>
        LoadOptions(basePath, environmentOverrides, remainingArgs, out _);

    internal static TelemetryEngineOptions LoadOptions(string basePath,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        string[] remainingArgs,
        out ResolvedResourceBracket resolvedBracket)
    {
        ConfigurationManager configuration = new();
        configuration.SetBasePath(basePath);
        AddBaseSources(configuration, environmentOverrides, remainingArgs);
        string? schemaFile = configuration["TelemetryEngine:SchemaFile"];
        if (!string.IsNullOrWhiteSpace(schemaFile))
        {
            string resolved = Path.IsPathRooted(schemaFile)
                ? schemaFile : Path.GetFullPath(Path.Combine(basePath, schemaFile));
            if (!File.Exists(resolved))
            {
                throw new InvalidOperationException("Configured TelemetryEngine:SchemaFile does not exist.");
            }
            configuration.AddJsonFile(resolved, optional: false, reloadOnChange: false);
            AddEnvironmentAndArgs(configuration, environmentOverrides, remainingArgs);
        }
        IConfigurationSection section = configuration.GetSection("TelemetryEngine");
        TelemetryEngineOptions options = section.Get<TelemetryEngineOptions>() ?? new TelemetryEngineOptions();
        resolvedBracket = ResourceBracketApplier.Apply(options, section, basePath);
        return options;
    }

    private static void AddBaseSources(ConfigurationManager configuration,
        IReadOnlyDictionary<string, string?>? environmentOverrides, string[] remainingArgs)
    {
        configuration.AddJsonFile("appsettings.json", optional: true, reloadOnChange: false);
        string? environment = environmentOverrides is not null
            ? environmentOverrides.GetValueOrDefault("ASPNETCORE_ENVIRONMENT")
            : Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        if (!string.IsNullOrWhiteSpace(environment))
        {
            configuration.AddJsonFile($"appsettings.{environment}.json", optional: true, reloadOnChange: false);
        }
        AddEnvironmentAndArgs(configuration, environmentOverrides, remainingArgs);
    }

    private static void AddEnvironmentAndArgs(IConfigurationBuilder builder,
        IReadOnlyDictionary<string, string?>? environmentOverrides, string[] remainingArgs)
    {
        if (environmentOverrides is not null)
        {
            builder.AddInMemoryCollection(environmentOverrides);
        }
        else
        {
            builder.AddEnvironmentVariables();
        }
        if (remainingArgs.Length != 0)
        {
            builder.AddCommandLine(remainingArgs);
        }
    }

    internal static void ValidateOptions(TelemetryEngineOptions options)
    {
        if (options.RateLimitPermitCount < 1 || options.RateLimitWindowSeconds < 1 || options.RateLimitQueueSize < 0)
        {
            throw new InvalidOperationException("Rate limit settings must be positive with a non-negative queue size.");
        }
        if (string.IsNullOrWhiteSpace(options.WriteAheadLogDirectory))
        {
            throw new InvalidOperationException("TelemetryEngine:WriteAheadLogDirectory must not be empty.");
        }
        using PartitionedRateLimiter<HttpContext> admission = IngestionRequestAdmission.Create(options);
        _ = ReadTokenKeys.From(options);
        ApiKeyValidator keys = new(Options.Create(options), NullLogger<ApiKeyValidator>.Instance);
        ValidateAdminReloadKey(options.AdminReloadKey, keys);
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
        ProjectContext baseline = new(null, dimensions, measures, tenantAttributes, computed,
            legacyColumns, new AnalyticsColumns(queryColumns), metrics, segments, reports, rollups, cohorts, references);
        ProjectCatalog projects = new(options, baseline);
        _ = new WalLimits(options);
        _ = new WalFileFactory(options);
        _ = new TenantQueryGate(options);
        _ = new AnalyticsResultCache(options);
        if (options.McpMaxRequestBytes is < 4_096 or > 262_144)
        {
            throw new InvalidOperationException(
                "TelemetryEngine:McpMaxRequestBytes must be between 4096 and 262144.");
        }
        if (options.KestrelMaxReadBufferBytes < 1_024 || options.KestrelMaxWriteBufferBytes < 1_024)
        {
            throw new InvalidOperationException(
                "TelemetryEngine:KestrelMaxReadBufferBytes and KestrelMaxWriteBufferBytes must be at least 1024.");
        }
        if (options.EnableQuarantine)
        {
            _ = QuarantineLimits.Create(options);
        }
        ClickHouseConnectionFactory database = new(Options.Create(options));
        try
        {
            ValidateImportsAndConnectors(options, keys, projects);
        }
        finally
        {
            database.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    internal static void ValidateAdminReloadKey(string? configured, ApiKeyValidator keys)
    {
        if (string.IsNullOrEmpty(configured))
        {
            return;
        }
        string trimmed = configured.Trim();
        if (trimmed.Length != configured.Length || trimmed.Length is < 16 or > 256)
        {
            throw new InvalidOperationException(
                "TelemetryEngine:AdminReloadKey must be 16 to 256 characters with no leading or trailing whitespace.");
        }
        for (int index = 0; index < trimmed.Length; index++)
        {
            char character = trimmed[index];
            if (character is < '\x21' or > '\x7E')
            {
                throw new InvalidOperationException(
                    "TelemetryEngine:AdminReloadKey must contain printable non-whitespace ASCII characters only.");
            }
        }
        if (keys.IsValid(trimmed))
        {
            throw new InvalidOperationException(
                "TelemetryEngine:AdminReloadKey must not collide with any configured ingestion key.");
        }
    }

    private static void ValidateImportsAndConnectors(
        TelemetryEngineOptions options, ApiKeyValidator keys, ProjectCatalog projects)
    {
        if (options.EnableNdjsonImport || options.EnableCsvImport || options.EnableParquetImport)
        {
            _ = NdjsonImportLimits.Create(options);
        }
        if (options.EnableNdjsonImport)
        {
            _ = new NdjsonSourceMappings(options, projects);
        }
        if (options.EnableCsvImport)
        {
            _ = new CsvSourceMappings(options, projects);
        }
        if (options.EnableParquetImport)
        {
            _ = new ParquetSourceMappings(options, projects);
        }
        ImportJobLimits.ValidateDecompressionOptions(options);
        if (options.EnableImportJobs)
        {
            ImportJobLimits jobLimits = ImportJobLimits.Create(options);
            _ = new ImportJobContracts(options, projects, jobLimits);
        }
        using HttpSources httpSources = new(options, projects);
        using GcsSources gcsSources = new(options, projects);
        _ = new S3Sources(options, projects);
        using OutboundSinkRegistry outboundSinks = new(options, projects);
        _ = new PostgresCdcSourceRegistry(options, keys, projects);
        KafkaSourceRegistry.ValidateAll(options, keys, projects);
    }
}
