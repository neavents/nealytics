namespace Nealytics.Engine.Infrastructure.Storage;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.ClickHouse;

public enum ClickHouseWorkload
{
    Read,
    Write,
    Probe,
    Maintenance
}

public sealed record ClickHouseWorkloadMetadata(ClickHouseWorkload Workload);

public sealed class ClickHouseConnectionFactory : IAsyncDisposable
{
    private readonly ClickHouseConnectionPool[] _pools;

    public ClickHouseConnectionFactory(IOptions<TelemetryEngineOptions> options)
        : this(options, null, null)
    {
    }

    internal ClickHouseConnectionFactory(
        IOptions<TelemetryEngineOptions> options,
        Func<ClickHouseConnection, CancellationToken, Task>? openAsync,
        Func<ClickHouseConnection, ValueTask>? disposeConnectionAsync)
    {
        TelemetryEngineOptions configuration = options.Value;
        ArgumentOutOfRangeException.ThrowIfNegative(configuration.ConnectionPoolSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(configuration.UnpooledConnectionLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(configuration.WriteConnectionPoolSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(configuration.ProbeConnectionPoolSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(configuration.MaintenanceConnectionPoolSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(configuration.ConnectionAcquireTimeoutSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(configuration.ProbeTimeoutSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(configuration.ConnectionAcquireTimeoutSeconds, 4_294_967);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(configuration.ProbeTimeoutSeconds, 4_294_967);
        ArgumentOutOfRangeException.ThrowIfNegative(configuration.QueryMaxExecutionSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(configuration.QueryMaxExecutionSeconds, 3_600);
        ArgumentOutOfRangeException.ThrowIfNegative(configuration.QueryMaxRowsToRead);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(configuration.QueryMaxRowsToRead, 1_000_000_000_000L);
        ArgumentOutOfRangeException.ThrowIfNegative(configuration.QueryMaxBytesToRead);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(configuration.QueryMaxBytesToRead, 1_099_511_627_776L);
        ClickHouseConnectionStringBuilder builder = new ClickHouseConnectionStringBuilder(configuration.ClickHouseConnectionString)
        {
            Compress = configuration.EnableWireCompression
        };
        string connectionString = builder.ToString();
        string? readSettingsSql = BuildReadSettingsSql(
            configuration.QueryMaxExecutionSeconds,
            configuration.QueryMaxRowsToRead,
            configuration.QueryMaxBytesToRead);
        ReadSettingsSql = readSettingsSql;
        IReadOnlyDictionary<string, string>? readSettings = BuildReadSettingsMap(
            configuration.QueryMaxExecutionSeconds,
            configuration.QueryMaxRowsToRead,
            configuration.QueryMaxBytesToRead);
        Func<ClickHouseConnection, CancellationToken, Task>? readOpenAsync = openAsync is null && readSettings is not null
            ? (connection, cancellationToken) => OpenReadConnectionAsync(connection, readSettings, cancellationToken)
            : openAsync;
        TimeSpan timeout = TimeSpan.FromSeconds(configuration.ConnectionAcquireTimeoutSeconds);
        TimeSpan maxIdle = configuration.ConnectionMaxIdleSeconds > 0
            ? TimeSpan.FromSeconds(configuration.ConnectionMaxIdleSeconds) : Timeout.InfiniteTimeSpan;
        int reads = configuration.ConnectionPoolSize == 0
            ? configuration.UnpooledConnectionLimit : configuration.ConnectionPoolSize;
        _pools =
        [
            new ClickHouseConnectionPool(connectionString, reads, configuration.ConnectionPoolSize,
                timeout, maxIdle, readOpenAsync, disposeConnectionAsync),
            new ClickHouseConnectionPool(connectionString, configuration.WriteConnectionPoolSize,
                configuration.WriteConnectionPoolSize, timeout, maxIdle, openAsync, disposeConnectionAsync),
            new ClickHouseConnectionPool(connectionString, configuration.ProbeConnectionPoolSize,
                configuration.ProbeConnectionPoolSize, timeout, maxIdle, openAsync, disposeConnectionAsync),
            new ClickHouseConnectionPool(connectionString, configuration.MaintenanceConnectionPoolSize,
                configuration.MaintenanceConnectionPoolSize, timeout, maxIdle, openAsync, disposeConnectionAsync)
        ];
        ProbeTimeout = TimeSpan.FromSeconds(configuration.ProbeTimeoutSeconds);
        MaximumConcurrentConnections = (long)reads + configuration.WriteConnectionPoolSize
            + configuration.ProbeConnectionPoolSize + configuration.MaintenanceConnectionPoolSize;
    }

    public long MaximumConcurrentConnections { get; }
    internal TimeSpan ProbeTimeout { get; }
    internal string? ReadSettingsSql { get; }

    internal bool IsStale(long idleSinceTicks, long nowTicks) => _pools[0].IsStale(idleSinceTicks, nowTicks);

    public Task<PooledClickHouseConnection> AcquireAsync(CancellationToken cancellationToken) =>
        AcquireAsync(ClickHouseWorkload.Read, cancellationToken);

    public Task<PooledClickHouseConnection> AcquireAsync(ClickHouseWorkload workload, CancellationToken cancellationToken) =>
        Pool(workload).AcquireAsync(cancellationToken);

    public int EvictIdle() => EvictIdle(ClickHouseWorkload.Read);

    public int EvictIdle(ClickHouseWorkload workload) => Pool(workload).EvictIdle();

    public async ValueTask DisposeAsync()
    {
        Task[] shutdowns = new Task[_pools.Length];
        for (int index = 0; index < _pools.Length; index++)
        {
            shutdowns[index] = _pools[index].DisposeAsync().AsTask();
        }
        await Task.WhenAll(shutdowns);
    }

    private ClickHouseConnectionPool Pool(ClickHouseWorkload workload)
    {
        ArgumentOutOfRangeException.ThrowIfNegative((int)workload);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((int)workload, _pools.Length);
        return _pools[(int)workload];
    }

    internal static string? BuildReadSettingsSql(
        int maxExecutionSeconds, long maxRowsToRead, long maxBytesToRead)
    {
        if (maxExecutionSeconds == 0 && maxRowsToRead == 0 && maxBytesToRead == 0)
        {
            return null;
        }
        List<string> settings = new(4);
        if (maxExecutionSeconds > 0)
        {
            settings.Add("max_execution_time = " + maxExecutionSeconds.ToString(CultureInfo.InvariantCulture));
        }
        if (maxRowsToRead > 0)
        {
            settings.Add("max_rows_to_read = " + maxRowsToRead.ToString(CultureInfo.InvariantCulture));
        }
        if (maxBytesToRead > 0)
        {
            settings.Add("max_bytes_to_read = " + maxBytesToRead.ToString(CultureInfo.InvariantCulture));
        }
        if (maxRowsToRead > 0 || maxBytesToRead > 0)
        {
            settings.Add("read_overflow_mode = 'throw'");
        }
        return "SET " + string.Join(", ", settings);
    }

    internal static IReadOnlyDictionary<string, string>? BuildReadSettingsMap(
        int maxExecutionSeconds, long maxRowsToRead, long maxBytesToRead)
    {
        if (maxExecutionSeconds == 0 && maxRowsToRead == 0 && maxBytesToRead == 0)
        {
            return null;
        }
        Dictionary<string, string> settings = new(4, StringComparer.Ordinal);
        if (maxExecutionSeconds > 0)
        {
            settings["max_execution_time"] = maxExecutionSeconds.ToString(CultureInfo.InvariantCulture);
        }
        if (maxRowsToRead > 0)
        {
            settings["max_rows_to_read"] = maxRowsToRead.ToString(CultureInfo.InvariantCulture);
        }
        if (maxBytesToRead > 0)
        {
            settings["max_bytes_to_read"] = maxBytesToRead.ToString(CultureInfo.InvariantCulture);
        }
        if (maxRowsToRead > 0 || maxBytesToRead > 0)
        {
            settings["read_overflow_mode"] = "throw";
        }
        return settings;
    }

    private static Task OpenReadConnectionAsync(
        ClickHouseConnection connection, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
    {
        connection.DefaultQuerySettings = settings;
        return connection.OpenAsync(cancellationToken);
    }
}
