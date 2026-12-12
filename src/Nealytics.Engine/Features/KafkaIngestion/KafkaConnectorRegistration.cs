namespace Nealytics.Engine.Features.KafkaIngestion;

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Storage.Wal.Native;

internal static class KafkaConnectorRegistration
{
    private static int _resolverRegistered;
    private static string? _extractedLibrdkafkaPath;

    public static void AddKafkaConnector(this IServiceCollection services, TelemetryEngineOptions options,
        ProjectCatalog projects)
    {
        IReadOnlyList<(string Name, KafkaConnectorOptions Options)> active =
            KafkaSourceRegistry.CollectAndValidateDeclarations(options);
        if (active.Count == 0)
        {
            return;
        }

        EnsureNativeKafkaLoaded();

        bool hasDefault = options.Kafka is { Enabled: true };
        if (hasDefault)
        {
            KafkaConnectorOptions kafka = options.Kafka!;
            KafkaPoisonFence poisonFence = KafkaPoisonFence.Create(kafka);
            services.AddSingleton(poisonFence);
            services.AddSingleton(provider => KafkaConnectorSettings.Create(
                kafka, provider.GetRequiredService<ApiKeyValidator>(), projects, options.EnableQuarantine));
            services.AddSingleton(provider => new KafkaRecordParser(
                provider.GetRequiredService<KafkaConnectorSettings>(), options,
                provider.GetRequiredService<ILoggerFactory>()));
            services.AddSingleton<KafkaSourceHealth>();
            services.AddSingleton<Func<IConsumer<Ignore, byte[]>>>(provider =>
            {
                KafkaConnectorSettings settings = provider.GetRequiredService<KafkaConnectorSettings>();
                KafkaSourceHealth health = provider.GetRequiredService<KafkaSourceHealth>();
                return () => new ConsumerBuilder<Ignore, byte[]>(settings.Consumer)
                    .SetLogHandler((_, _) => { })
                    .SetErrorHandler((_, error) => health.NativeError(error))
                    .SetPartitionsAssignedHandler((_, partitions) => health.Assigned(partitions.Count))
                    .SetPartitionsRevokedHandler((_, _) => health.Revoked())
                    .SetPartitionsLostHandler((_, _) => health.Lost())
                    .Build();
            });
            services.AddHostedService<KafkaConnector>();
        }

        services.AddSingleton(provider =>
        {
            ApiKeyValidator keys = provider.GetRequiredService<ApiKeyValidator>();
            ILoggerFactory logging = provider.GetRequiredService<ILoggerFactory>();
            List<KafkaSourceRuntime> runtimes = new(active.Count);
            if (hasDefault)
            {
                runtimes.Add(new KafkaSourceRuntime(
                    "default",
                    provider.GetRequiredService<KafkaConnectorSettings>(),
                    provider.GetRequiredService<KafkaPoisonFence>(),
                    provider.GetRequiredService<KafkaRecordParser>(),
                    provider.GetRequiredService<KafkaSourceHealth>(),
                    provider.GetRequiredService<Func<IConsumer<Ignore, byte[]>>>()));
            }
            foreach ((string name, KafkaConnectorOptions connectorOptions) in active)
            {
                if (hasDefault && string.Equals(name, "default", StringComparison.Ordinal))
                {
                    continue;
                }
                runtimes.Add(KafkaSourceRegistry.CompileNamedRuntime(
                    name, connectorOptions, options, keys, projects, logging));
            }
            return new KafkaSourceRegistry(runtimes);
        });

        foreach ((string name, KafkaConnectorOptions _) in active)
        {
            if (hasDefault && string.Equals(name, "default", StringComparison.Ordinal))
            {
                continue;
            }
            string namedKey = name;
            services.AddSingleton<IHostedService>(provider => provider
                .GetRequiredService<KafkaSourceRegistry>()
                .GetRequired(namedKey)
                .CreateWorker(
                    provider.GetRequiredService<DurableIngestDispatcher>(),
                    provider.GetRequiredService<IHostApplicationLifetime>(),
                    provider.GetService<QuarantineStore>()));
        }
    }

    private static void EnsureNativeKafkaLoaded()
    {
        if (Library.IsLoaded)
        {
            return;
        }

        string? extractedPath = EmbeddedNativeAssetExtractor.TryExtractEmbeddedLibrary(
            "librdkafka.so",
            "librdkafka.so");
        if (extractedPath is not null)
        {
            _extractedLibrdkafkaPath = extractedPath;
        }
        RegisterLinuxKafkaNativeResolver();
        if (extractedPath is not null)
        {
            Library.Load(extractedPath);
        }
    }

    private static void RegisterLinuxKafkaNativeResolver()
    {
        if (!OperatingSystem.IsLinux() || Interlocked.Exchange(ref _resolverRegistered, 1) != 0)
        {
            return;
        }
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Library).Assembly, ResolveKafkaNativeLibrary);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static IntPtr ResolveKafkaNativeLibrary(
        string libraryName,
        Assembly assembly,
        DllImportSearchPath? searchPath)
    {
        if (string.Equals(libraryName, "libdl", StringComparison.Ordinal))
        {
            if (NativeLibrary.TryLoad("libdl.so.2", assembly, searchPath, out IntPtr dlHandle))
            {
                return dlHandle;
            }
            if (NativeLibrary.TryLoad("libc.so.6", assembly, searchPath, out dlHandle))
            {
                return dlHandle;
            }
            return IntPtr.Zero;
        }
        if ((string.Equals(libraryName, "librdkafka", StringComparison.Ordinal)
                || string.Equals(libraryName, "librdkafka.so", StringComparison.Ordinal))
            && _extractedLibrdkafkaPath is not null
            && NativeLibrary.TryLoad(_extractedLibrdkafkaPath, out IntPtr kafkaHandle))
        {
            return kafkaHandle;
        }
        return IntPtr.Zero;
    }
}
