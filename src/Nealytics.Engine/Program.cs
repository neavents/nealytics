using Microsoft.Extensions.Options;
using System.Collections.Generic;
using OpenTelemetry.Resources;
using OpenTelemetry.Exporter;
using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Constraints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Features.ConfigDiffAndFixtures;
using Nealytics.Engine.Features.HealthCheckCli;
using Nealytics.Engine.Features.KafkaIngestion;
using Nealytics.Engine.Features.McpServer;
using Nealytics.Engine.Features.OpenApiAndSdk;
using Nealytics.Engine.Features.OutboundSinks;
using Nealytics.Engine.Features.PostgresCdc;
using Nealytics.Engine.Features.PrefixSync;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Features.ReloadConfiguration;
using Nealytics.Engine.Features.GetActiveUsers;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetDistribution;
using Nealytics.Engine.Features.GetPivot;
using Nealytics.Engine.Features.GetFunnel;
using Nealytics.Engine.Features.GetSchema;
using Nealytics.Engine.Features.ValidateTelemetry;
using Nealytics.Engine.Features.GetEventTimeSeries;
using Nealytics.Engine.Features.ImportParquet;
using Nealytics.Engine.Features.UpsertReferenceTable;
using Nealytics.Engine.Features.GetNamedMetric;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Features.GetAnalyticsPlan;
using Nealytics.Engine.Features.GetProjectTimeline;
using Nealytics.Engine.Features.GetRetention;
using Nealytics.Engine.Features.GetSessionAnalytics;
using Nealytics.Engine.Features.GetTopEvents;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.S3Import;
using Nealytics.Engine.Features.HttpImport;
using Nealytics.Engine.Features.GcsImport;
using Nealytics.Engine.Features.SourceMapping;
using Nealytics.Engine.Features.ValidateConfiguration;
using Nealytics.Engine.Features.UpsertTenantAttributes;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Diagnostics;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;
using Nealytics.Engine.Infrastructure.Storage.Delivery;
using Nealytics.ClickHouse;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Serilog.Formatting.Json;
using Serilog.Sinks.OpenTelemetry;

if (Nealytics.Engine.Features.ValidateConfiguration.ConfigurationValidationRunner.TryRun(
    args, Console.Out, Console.Error, out int validationExitCode))
{
    Environment.ExitCode = validationExitCode;
    return;
}

if (OpenApiAndSdkCliRunner.TryRun(
    args, Console.Out, Console.Error, out int openApiCliExitCode))
{
    Environment.ExitCode = openApiCliExitCode;
    return;
}

if (ConfigDiffAndFixturesCliRunner.TryRun(
    args, Console.Out, Console.Error, out int diffFixturesExitCode))
{
    Environment.ExitCode = diffFixturesExitCode;
    return;
}

if (HealthCheckCliRunner.TryRun(
    args, Console.Out, Console.Error, out int healthCheckExitCode))
{
    Environment.ExitCode = healthCheckExitCode;
    return;
}

WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseKestrelHttpsConfiguration();
builder.Services.Configure<RouteOptions>(options =>
    options.SetParameterPolicy<GuidRouteConstraint>("guid"));

string? schemaFile = builder.Configuration["TelemetryEngine:SchemaFile"];

if (!string.IsNullOrWhiteSpace(schemaFile))
{
    builder.Configuration.AddJsonFile(schemaFile, optional: true, reloadOnChange: false);
    builder.Configuration.AddEnvironmentVariables();
}

IConfigurationSection configSection = builder.Configuration.GetSection("TelemetryEngine");
builder.Services.Configure<TelemetryEngineOptions>(configSection);
builder.Services.PostConfigure<TelemetryEngineOptions>(opts =>
    ResourceBracketApplier.Apply(opts, builder.Configuration.GetSection("TelemetryEngine"), AppContext.BaseDirectory));
TelemetryEngineOptions engineOpts = configSection.Get<TelemetryEngineOptions>() ?? new TelemetryEngineOptions();
ResolvedResourceBracket resolvedBracket = ResourceBracketApplier.Apply(
    engineOpts, configSection, AppContext.BaseDirectory);

ReadTokenKeys readTokenKeys = ReadTokenKeys.From(engineOpts);

DimensionRegistry dimensionRegistry = new(engineOpts);
builder.Services.AddSingleton(dimensionRegistry);

MeasureRegistry measureRegistry = new(engineOpts, dimensionRegistry);
builder.Services.AddSingleton(measureRegistry);

TenantAttributeRegistry tenantAttributeRegistry = new(engineOpts);
builder.Services.AddSingleton(tenantAttributeRegistry);

ComputedDimensionRegistry computedDimensionRegistry = new(engineOpts, dimensionRegistry, measureRegistry);
builder.Services.AddSingleton(computedDimensionRegistry);
ReferenceTableRegistry referenceTableRegistry = new(engineOpts, dimensionRegistry);
builder.Services.AddSingleton(referenceTableRegistry);
QueryColumns legacyColumns = new(dimensionRegistry, tenantAttributeRegistry, null, referenceTableRegistry);
builder.Services.AddSingleton(legacyColumns);
QueryColumns queryColumns = new(dimensionRegistry, tenantAttributeRegistry, computedDimensionRegistry, referenceTableRegistry);
builder.Services.AddSingleton(new AnalyticsColumns(queryColumns));

NamedMetricRegistry namedMetricRegistry = new(engineOpts, measureRegistry, queryColumns);
builder.Services.AddSingleton(namedMetricRegistry);

EventSegmentRegistry eventSegmentRegistry = new(engineOpts, queryColumns, measureRegistry);
builder.Services.AddSingleton(eventSegmentRegistry);

ActorCohortRegistry actorCohortRegistry = new(engineOpts, queryColumns, measureRegistry);
builder.Services.AddSingleton(actorCohortRegistry);

SavedReportRegistry savedReportRegistry = new(engineOpts, namedMetricRegistry, eventSegmentRegistry, actorCohortRegistry);
builder.Services.AddSingleton(savedReportRegistry);

RollupRegistry rollupRegistry = new(engineOpts, dimensionRegistry, measureRegistry, tenantAttributeRegistry);
builder.Services.AddSingleton(rollupRegistry);

ProjectContext defaultProject = new(null, dimensionRegistry, measureRegistry, tenantAttributeRegistry,
    computedDimensionRegistry, legacyColumns, new AnalyticsColumns(queryColumns), namedMetricRegistry,
    eventSegmentRegistry, savedReportRegistry, rollupRegistry, actorCohortRegistry, referenceTableRegistry);
ProjectCatalog projectCatalog = new(engineOpts, defaultProject);
builder.Services.AddSingleton(projectCatalog);
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ProjectRequestContext>();
bool liveProjectScope = projectCatalog.Enabled || !string.IsNullOrWhiteSpace(engineOpts.AdminReloadKey);
if (liveProjectScope)
{
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.Dimensions);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.Measures);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.TenantAttributes);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.ComputedDimensions);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.Columns);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.Analytics);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.NamedMetrics);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.EventSegments);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.SavedReports);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.Rollups);
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.ActorCohorts
        ?? throw new InvalidOperationException("Project actor cohorts are not compiled."));
    builder.Services.AddScoped(services => services.GetRequiredService<ProjectRequestContext>().Current.ReferenceTables
        ?? throw new InvalidOperationException("Project reference tables are not compiled."));
}


builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.Limits.MaxRequestBodySize = engineOpts.MaxRequestBodyBytes;
    if (engineOpts.KestrelMaxReadBufferBytes > 0)
    {
        serverOptions.Limits.MaxRequestBufferSize = engineOpts.KestrelMaxReadBufferBytes;
        if (engineOpts.KestrelMaxReadBufferBytes < serverOptions.Limits.MaxRequestHeadersTotalSize)
        {
            serverOptions.Limits.MaxRequestHeadersTotalSize = (int)engineOpts.KestrelMaxReadBufferBytes;
        }
    }
    if (engineOpts.KestrelMaxWriteBufferBytes > 0)
    {
        serverOptions.Limits.MaxResponseBufferSize = engineOpts.KestrelMaxWriteBufferBytes;
    }
    if (engineOpts.MaxConcurrentConnections > 0)
    {
        serverOptions.Limits.MaxConcurrentConnections = engineOpts.MaxConcurrentConnections;
        serverOptions.Limits.MaxConcurrentUpgradedConnections = engineOpts.MaxConcurrentConnections;
    }
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, TelemetryAotContext.Default);
});

string? nealyticsOtlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");

static LogEventLevel NealyticsLevel(string? configured, LogEventLevel fallback) => configured switch
{
    "Trace" => LogEventLevel.Verbose,
    "Debug" => LogEventLevel.Debug,
    "Information" => LogEventLevel.Information,
    "Warning" => LogEventLevel.Warning,
    "Error" => LogEventLevel.Error,
    "Critical" => LogEventLevel.Fatal,
    "None" => LogEventLevel.Fatal,
    _ => fallback,
};

LoggerConfiguration nealyticsLogConfig = new LoggerConfiguration()
    .MinimumLevel.Is(NealyticsLevel(
        builder.Configuration["Logging:LogLevel:Default"], LogEventLevel.Information))
    .MinimumLevel.Override("Microsoft.AspNetCore", NealyticsLevel(
        builder.Configuration["Logging:LogLevel:Microsoft.AspNetCore"], LogEventLevel.Warning))
    .Enrich.FromLogContext()
    .WriteTo.Console(new JsonFormatter());

if (!string.IsNullOrWhiteSpace(nealyticsOtlpEndpoint))
{
    nealyticsLogConfig = nealyticsLogConfig.WriteTo.OpenTelemetry(otlp =>
    {
        otlp.Endpoint = nealyticsOtlpEndpoint;

        otlp.Protocol =
            Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_PROTOCOL")?.Trim().ToLowerInvariant() switch
            {
                "grpc" => OtlpProtocol.Grpc,
                "http/protobuf" => OtlpProtocol.HttpProtobuf,
                _ => nealyticsOtlpEndpoint.Contains(":4317", StringComparison.Ordinal)
                    ? OtlpProtocol.Grpc
                    : OtlpProtocol.HttpProtobuf,
            };

        otlp.ResourceAttributes = new Dictionary<string, object>
        {
            ["service.name"] = "Nealytics.Engine",
            ["deployment.environment"] = builder.Environment.EnvironmentName,
        };
    });
}

Log.Logger = nealyticsLogConfig.CreateLogger();

Log.Logger.Information(
    "Selected resource bracket {Bracket} ({SelectionMode}) for {MemoryMiB} MiB RAM and {CpuCores} CPU cores ({Source})",
    resolvedBracket.BracketName,
    resolvedBracket.AutoSelected ? "auto" : "explicit",
    resolvedBracket.Host.MemoryMiB,
    resolvedBracket.Host.CpuCores,
    resolvedBracket.Host.Source);

builder.Host.UseSerilog(Log.Logger, dispose: true);

builder.Services.AddCors(cors =>
{
    cors.AddPolicy("beacon", policy =>
    {
        if (string.IsNullOrWhiteSpace(engineOpts.CorsAllowedOrigins))
        {
            Log.Logger.Warning(
                "TelemetryEngine:CorsAllowedOrigins is not set, so the beacon endpoint accepts a "
                + "cross-origin POST from anywhere. Set it to the origins that serve your pages.");

            policy.AllowAnyOrigin();
        }
        else
        {
            string[] origins = engineOpts.CorsAllowedOrigins
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            policy.WithOrigins(origins);
        }

        policy.WithMethods("POST")
            .WithHeaders("Content-Type")
            .SetPreflightMaxAge(TimeSpan.FromHours(24));
    });
});

JwksKeyCache? jwksKeyCache = readTokenKeys.CreateJwksCache(
    engineOpts, new SerilogLoggerFactory(Log.Logger).CreateLogger(nameof(JwksKeyCache)));

if (jwksKeyCache is not null)
{
    builder.Services.AddHostedService(_ => jwksKeyCache);
}

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options => readTokenKeys.Configure(options, engineOpts));
builder.Services.AddAuthorization();

if (engineOpts.EnableRequestDecompression)
{
    builder.Services.AddRequestDecompression();
    builder.Services.PostConfigure<Microsoft.AspNetCore.RequestDecompression.RequestDecompressionOptions>(
        Nealytics.Engine.Infrastructure.Networking.GuardedRequestDecompression.WrapProviders);
}

builder.Services.AddRateLimiter();
builder.Services.AddOptions<RateLimiterOptions>().Configure<IOptions<TelemetryEngineOptions>>((limiter, configured) =>
{
    TelemetryEngineOptions capacityOptions = configured.Value;
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.GlobalLimiter = IngestionRequestAdmission.Create(capacityOptions);
    limiter.AddFixedWindowLimiter("ingestion", window =>
    {
        window.PermitLimit = capacityOptions.RateLimitPermitCount;
        window.Window = TimeSpan.FromSeconds(capacityOptions.RateLimitWindowSeconds);
        window.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
        window.QueueLimit = capacityOptions.RateLimitQueueSize;
    });
});

if (engineOpts.EnableNdjsonImport || engineOpts.EnableCsvImport || engineOpts.EnableParquetImport || engineOpts.EnableQuarantine)
{
    NdjsonImportLimits importLimits = NdjsonImportLimits.Create(engineOpts);
    builder.Services.AddSingleton(importLimits);
    builder.Services.Configure<RateLimiterOptions>(options =>
        options.AddConcurrencyLimiter("ndjson-import", limiter =>
        {
            limiter.PermitLimit = importLimits.Concurrency;
            limiter.QueueLimit = 0;
        }));
}

if (engineOpts.EnableNdjsonImport)
{
    builder.Services.AddSingleton(new NdjsonSourceMappings(engineOpts, projectCatalog));
    builder.Services.AddScoped<NdjsonImporter>();
}
if (engineOpts.EnableCsvImport)
{
    builder.Services.AddSingleton(new CsvSourceMappings(engineOpts, projectCatalog));
    builder.Services.AddScoped<CsvImporter>();
}
if (engineOpts.EnableParquetImport)
{
    builder.Services.AddSingleton(new ParquetSourceMappings(engineOpts, projectCatalog));
    builder.Services.AddScoped<ParquetImporter>();
}
if (engineOpts.EnableQuarantine)
{
    QuarantineLimits quarantineLimits = QuarantineLimits.Create(engineOpts);
    builder.Services.AddSingleton(quarantineLimits);
    builder.Services.AddSingleton(services => new QuarantineStore(new QuarantineJournal(
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value.WriteAheadLogDirectory), quarantineLimits));
    builder.Services.AddHostedService(services => services.GetRequiredService<QuarantineStore>());
    builder.Services.AddSingleton(services => new QuarantineReplayer(
        services.GetRequiredService<QuarantineStore>(),
        projectCatalog,
        services.GetRequiredService<DurableIngestDispatcher>(),
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value,
        services.GetRequiredService<IHostApplicationLifetime>(),
        services.GetRequiredService<ILoggerFactory>(),
        services.GetService<NdjsonSourceMappings>(),
        services.GetService<CsvSourceMappings>(),
        services.GetService<KafkaConnectorSettings>(),
        services.GetService<ParquetSourceMappings>(),
        services.GetService<PostgresCdcSourceRegistry>()));
}

builder.Services.AddSingleton<ClickHouseConnectionFactory>();
ImportJobLimits.ValidateDecompressionOptions(engineOpts);
if (engineOpts.EnableImportJobs)
{
    ImportJobLimits jobLimits = ImportJobLimits.Create(engineOpts);
    builder.Services.AddSingleton(jobLimits);
    builder.Services.AddSingleton(new ImportJobContracts(engineOpts, projectCatalog, jobLimits));
    builder.Services.AddSingleton(services => new ImportJobStore(new ImportJobJournal(
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value.WriteAheadLogDirectory), jobLimits.Jobs));
    builder.Services.AddHostedService(services => services.GetRequiredService<ImportJobStore>());
    builder.Services.AddSingleton<ImportJobCoordinator>();
}
using HttpSources httpSources = new(engineOpts, projectCatalog);
if (httpSources.Count != 0)
{
    builder.Services.AddSingleton(httpSources);
    builder.Services.AddSingleton<HttpObjectClient>();
    builder.Services.AddSingleton<HttpImportCoordinator>();
}

using GcsSources gcsSources = new(engineOpts, projectCatalog);
if (gcsSources.Count != 0)
{
    builder.Services.AddSingleton(gcsSources);
    builder.Services.AddSingleton<GcsObjectClient>();
    builder.Services.AddSingleton<GcsImportCoordinator>();
}

builder.Services.AddSingleton<WriteAheadLogger>();
S3Sources s3Sources = new(engineOpts, projectCatalog);
if (s3Sources.Count != 0)
{
    builder.Services.AddSingleton(s3Sources);
    builder.Services.AddSingleton<S3ObjectClient>();
    builder.Services.AddSingleton<S3ImportCoordinator>();
}
bool hasPrefixAutoSync = engineOpts.EnableImportJobs
    && (s3Sources.All.Any(source => source.AutoSyncIntervalSeconds > 0)
        || gcsSources.All.Any(source => source.AutoSyncIntervalSeconds > 0));
if (hasPrefixAutoSync)
{
    builder.Services.AddSingleton(services => new PrefixSyncWatermarkStore(new PrefixSyncWatermarkJournal(
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value.WriteAheadLogDirectory)));
    builder.Services.AddHostedService(services => services.GetRequiredService<PrefixSyncWatermarkStore>());
    builder.Services.AddSingleton(services => new PrefixSyncCoordinator(
        services,
        services.GetRequiredService<PrefixSyncWatermarkStore>(),
        services.GetRequiredService<ImportJobStore>(),
        services.GetRequiredService<ImportJobContracts>(),
        services.GetRequiredService<NdjsonImportLimits>(),
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>(),
        services.GetService<S3Sources>(),
        services.GetService<GcsSources>()));
    builder.Services.AddHostedService<PrefixSyncHostedService>();
}
using OutboundSinkRegistry outboundSinks = new(engineOpts, projectCatalog);
if (engineOpts.EnableOutboundSinks)
{
    OutboundSinkLimits outboundLimits = OutboundSinkLimits.Create(engineOpts);
    builder.Services.AddSingleton(outboundLimits);
    builder.Services.AddSingleton(outboundSinks);
    builder.Services.AddSingleton(services => new OutboundExportStore(
        new OutboundExportJournal(services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value.WriteAheadLogDirectory),
        outboundLimits.MaxJobs));
    builder.Services.AddHostedService(services => services.GetRequiredService<OutboundExportStore>());
    builder.Services.AddSingleton<IOutboundDataReader, ClickHouseOutboundDataReader>();
    builder.Services.AddSingleton<IOutboundSinkTransport, OutboundSinkDispatcher>();
    builder.Services.AddSingleton<OutboundExportCoordinator>();
}
if (!engineOpts.EnablePostgresCdc && (engineOpts.PostgresCdcSources?.Count ?? 0) != 0)
{
    throw new InvalidOperationException("PostgresCdcSources requires EnablePostgresCdc to be enabled.");
}
if (engineOpts.EnablePostgresCdc)
{
    builder.Services.AddSingleton(services => new PostgresCdcSourceRegistry(
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value,
        services.GetRequiredService<ApiKeyValidator>(),
        projectCatalog));
    builder.Services.AddSingleton(services => new PostgresCdcCheckpointStore(
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value.WriteAheadLogDirectory));
    builder.Services.AddHostedService(services => services.GetRequiredService<PostgresCdcCheckpointStore>());
    builder.Services.AddSingleton<IPostgresCdcSessionFactory, WirePostgresCdcSessionFactory>();
    builder.Services.AddSingleton(services => new PostgresCdcCoordinator(
        services.GetRequiredService<PostgresCdcSourceRegistry>(),
        services.GetRequiredService<IPostgresCdcSessionFactory>(),
        services.GetRequiredService<PostgresCdcCheckpointStore>(),
        services.GetRequiredService<DurableIngestDispatcher>(),
        services.GetRequiredService<IReferenceAttributeWriter>(),
        services.GetRequiredService<AnalyticsResultCache>(),
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value,
        services.GetRequiredService<ILoggerFactory>(),
        services.GetService<QuarantineStore>()));
    builder.Services.AddHostedService(services => services.GetRequiredService<PostgresCdcCoordinator>());
}
builder.Services.AddSingleton<TelemetryChannelBroker>();
builder.Services.AddSingleton<ApiKeyValidator>();
builder.Services.AddSingleton<ITenantAttributeWriter, ClickHouseTenantAttributeWriter>();
builder.Services.AddSingleton<IReferenceAttributeWriter, ClickHouseReferenceAttributeWriter>();
if (liveProjectScope)
{
    builder.Services.AddScoped<IngestGate>();
    builder.Services.AddScoped<DimensionSanitizer>();
    builder.Services.AddScoped<MeasureSanitizer>();
    builder.Services.AddScoped<BeaconBatchIngestor>();
}
else
{
    builder.Services.AddSingleton<IngestGate>();
    builder.Services.AddSingleton<DimensionSanitizer>();
    builder.Services.AddSingleton<MeasureSanitizer>();
    builder.Services.AddSingleton<BeaconBatchIngestor>();
}
builder.Services.AddSingleton<IngestionRequestReader>();
builder.Services.AddSingleton<DurableIngestDispatcher>();
if (projectCatalog.Enabled)
{
    StorageSchema storage = projectCatalog.Storage;
    builder.Services.AddHostedService(services => new ClickHouseSchemaMigrator(
        services.GetRequiredService<ClickHouseConnectionFactory>(), storage.Dimensions, storage.Measures, storage.Rollups,
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>(), services.GetRequiredService<ILogger<ClickHouseSchemaMigrator>>(),
        storage.TenantAttributes, storage.ReferenceTables));
    builder.Services.AddSingleton(services => new ClickHouseBatchWriter(
        services.GetRequiredService<ClickHouseConnectionFactory>(), storage.Dimensions, storage.Measures,
        services.GetRequiredService<IOptions<TelemetryEngineOptions>>(), services.GetRequiredService<ILogger<ClickHouseBatchWriter>>()));
}
else
{
    builder.Services.AddHostedService<ClickHouseSchemaMigrator>();
    builder.Services.AddSingleton<ClickHouseBatchWriter>();
}
builder.Services.AddSingleton<IDeliveryBatchWriter>(services => services.GetRequiredService<ClickHouseBatchWriter>());
builder.Services.AddSingleton<TelemetryDeliveryJournal>();
builder.Services.AddSingleton<JournaledTelemetryBatchWriter>(services => new JournaledTelemetryBatchWriter(
    services.GetRequiredService<IDeliveryBatchWriter>(), services.GetRequiredService<TelemetryDeliveryJournal>(),
    services.GetRequiredService<WriteAheadLogger>(), services.GetRequiredService<IOptions<TelemetryEngineOptions>>(),
    projectCatalog.Enabled ? projectCatalog.Storage.Rollups : rollupRegistry, null, projectCatalog));
builder.Services.AddSingleton<ITelemetryBatchWriter>(services => services.GetRequiredService<JournaledTelemetryBatchWriter>());
builder.Services.AddHostedService<TelemetryBatchProcessor>();

builder.Services.AddKafkaConnector(engineOpts, projectCatalog);

builder.Services.AddScoped<GetProjectTimelineQuery>();
builder.Services.AddScoped<GetSessionAnalyticsQuery>();
builder.Services.AddScoped<GetEventTimeSeriesQuery>();
builder.Services.AddScoped<GetNamedMetricQuery>();
builder.Services.AddScoped<GetSavedReportQuery>();
builder.Services.AddScoped<AnalyticsPlanner>();
builder.Services.AddScoped<GetActiveUsersQuery>();
builder.Services.AddScoped<GetTopEventsQuery>();
builder.Services.AddScoped<GetBreakdownQuery>();
builder.Services.AddScoped<GetFunnelQuery>();
builder.Services.AddScoped<GetPivotQuery>();
builder.Services.AddScoped<GetDistributionQuery>();
builder.Services.AddScoped<GetRetentionQuery>();
builder.Services.AddSingleton<GetEventTypesQuery>();
builder.Services.AddSingleton(services => new TenantQueryGate(
    services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value));
builder.Services.AddSingleton(services => new AnalyticsResultCache(
    services.GetRequiredService<IOptions<TelemetryEngineOptions>>().Value));
if (liveProjectScope)
{
    builder.Services.AddScoped<GetColumnPopulationQuery>();
}
else
{
    builder.Services.AddSingleton<GetColumnPopulationQuery>();
}
if (!string.IsNullOrEmpty(engineOpts.AdminReloadKey))
{
    builder.Services.AddSingleton(services =>
    {
        ApiKeyValidator keys = services.GetRequiredService<ApiKeyValidator>();
        ConfigurationValidationRunner.ValidateAdminReloadKey(engineOpts.AdminReloadKey, keys);
        return new ConfigurationReloadCoordinator(
            engineOpts,
            builder.Environment.ContentRootPath,
            projectCatalog,
            keys,
            services.GetRequiredService<AnalyticsResultCache>(),
            services.GetRequiredService<ClickHouseConnectionFactory>(),
            services.GetRequiredService<ClickHouseBatchWriter>(),
            services.GetRequiredService<ILoggerFactory>(),
            services.GetService<NdjsonSourceMappings>(),
            services.GetService<CsvSourceMappings>(),
            services.GetRequiredService<JournaledTelemetryBatchWriter>(),
            parquetMappings: services.GetService<ParquetSourceMappings>());
    });
    builder.Services.AddHostedService<ConfigurationReloadSignalService>();
}

static void ConfigureOtlp(OtlpExporterOptions options)
{
    string? endpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
    if (!string.IsNullOrWhiteSpace(endpoint))
    {
        options.Endpoint = new Uri(endpoint);
    }

    options.Protocol =
        Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_PROTOCOL")?.Trim().ToLowerInvariant() == "grpc"
            ? OtlpExportProtocol.Grpc
            : OtlpExportProtocol.HttpProtobuf;
}

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource
        .AddService(
            serviceName: "Nealytics.Engine",
            serviceVersion: "1.0",
            serviceInstanceId: Environment.MachineName)
        .AddAttributes([
            new KeyValuePair<string, object>(
                "deployment.environment",
                builder.Environment.EnvironmentName),
        ]))
    .WithTracing(tracing => tracing
        .AddSource(TelemetryDiagnostics.Source.Name)
        .AddAspNetCoreInstrumentation()
        .AddOtlpExporter(ConfigureOtlp))
    .WithMetrics(metrics =>
    {
        metrics
            .AddMeter(TelemetryDiagnostics.EngineMeter.Name)
            .AddAspNetCoreInstrumentation()
            .AddOtlpExporter(ConfigureOtlp);

        if (engineOpts.EnablePrometheusScrape)
        {
            metrics.AddPrometheusExporter();
        }
    });

WebApplication app = builder.Build();

app.Use(async (HttpContext context, RequestDelegate next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["X-XSS-Protection"] = "0";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    await next(context);
});

if (engineOpts.EnableRequestDecompression)
{
    app.UseRequestDecompression();
}

app.UseCors();
app.UseMiddleware<StorageUnavailableMiddleware>();
app.UseRateLimiter();
app.UseAuthentication();
app.UseProjectSchemas();
app.UseAuthorization();
app.UseMiddleware<AnalyticsQueryGovernanceMiddleware>();

if (engineOpts.EnableCsvImport)
{
    app.MapCsvImport();
}
if (engineOpts.EnableParquetImport)
{
    app.MapParquetImport();
}
if (engineOpts.Kafka?.Enabled == true || (engineOpts.KafkaSources?.Any(source => source is { Enabled: true }) ?? false))
{
    app.MapKafkaSourceHealth();
}
if (httpSources.Count != 0)
{
    app.MapHttpImport();
}
if (gcsSources.Count != 0)
{
    app.MapGcsImport();
}
app.MapTelemetryIngestion();
app.MapBeaconIngestion();
if (engineOpts.EnableNdjsonImport)
{
    app.MapNdjsonImport();
}
if (engineOpts.EnableImportJobs)
{
    app.MapImportJobs();
    app.MapPrefixSync();
}
if (engineOpts.EnableQuarantine)
{
    app.MapQuarantine();
}
if (!string.IsNullOrEmpty(engineOpts.AdminReloadKey))
{
    app.Services.GetRequiredService<ConfigurationReloadCoordinator>();
    app.MapConfigurationReload();
}
if (s3Sources.Count != 0)
{
    app.MapS3Import();
}
if (engineOpts.EnableOutboundSinks)
{
    app.MapOutboundSinks();
}
if (engineOpts.EnablePostgresCdc)
{
    app.Services.GetRequiredService<PostgresCdcSourceRegistry>();
    app.MapPostgresCdc();
}
app.MapGetProjectTimeline();
app.MapGetSessionAnalytics();
app.MapGetEventTimeSeries();
app.MapGetNamedMetric();
app.MapGetSavedReport();
app.MapGetAnalyticsPlan();
app.MapGetActiveUsers();
app.MapGetTopEvents();
app.MapGetBreakdown();
app.MapGetSchema();
app.MapOpenApiSpec();
if (engineOpts.EnableMcpServer)
{
    McpToolDispatcher.ValidateOptions(engineOpts);
    app.MapMcpServer();
}
app.MapGetFunnel();
app.MapGetPivot();
app.MapGetDistribution();
app.MapGetRetention();
app.MapUpsertTenantAttributes();
app.MapUpsertReferenceTable();
app.MapValidateTelemetry();
if (engineOpts.EnablePrometheusScrape)
{
    app.MapPrometheusScrapingEndpoint();
}

app.MapGet("/health", () => Results.Ok());

app.MapGet("/ready", async (HttpContext context, ClickHouseConnectionFactory connectionFactory) =>
{
    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    timeout.CancelAfter(connectionFactory.ProbeTimeout);
    try
    {
        await using PooledClickHouseConnection lease =
            await connectionFactory.AcquireAsync(ClickHouseWorkload.Probe, timeout.Token);
        await using ClickHouseCommand cmd = lease.Connection.CreateCommand();
        cmd.CommandText = "SELECT 1";
        await cmd.ExecuteScalarAsync(timeout.Token);
        return Results.Ok();
    }
    catch (Exception)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});

app.Run();
