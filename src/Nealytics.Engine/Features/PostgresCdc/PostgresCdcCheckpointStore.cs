namespace Nealytics.Engine.Features.PostgresCdc;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage.Wal;

internal sealed class PostgresCdcCheckpointStore : IHostedService, IDisposable
{
    private readonly string _directory;
    private readonly string _statePath;
    private readonly FileStream _lease;
    private readonly Dictionary<string, PostgresCdcSourceCheckpoint> _sources = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private bool _disposed;

    public PostgresCdcCheckpointStore(string walDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walDirectory);
        _directory = Path.Combine(Path.GetFullPath(walDirectory), "postgres-cdc");
        List<string> missing = WalDirectory.FindMissingDirectories(_directory, Directory.Exists);
        Directory.CreateDirectory(_directory);
        _statePath = Path.Combine(_directory, "checkpoints.json");
        _lease = new FileStream(Path.Combine(_directory, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            WalDirectoryDurability.AcquireLease(_lease.SafeFileHandle);
            _lease.Flush(flushToDisk: true);
            WalDirectoryDurability.Synchronize(_directory);
            foreach (string created in missing)
            {
                string? parent = Path.GetDirectoryName(created);
                if (parent is not null)
                {
                    WalDirectoryDurability.Synchronize(parent);
                }
            }
            LoadLocked();
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    public PostgresCdcSourceCheckpoint Get(string sourceName)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sources.TryGetValue(sourceName, out PostgresCdcSourceCheckpoint? found))
            {
                return found;
            }
            return new PostgresCdcSourceCheckpoint(sourceName, 0, [], DateTime.UnixEpoch);
        }
    }

    public void SaveTableSnapshotProgress(
        string sourceName,
        string schema,
        string table,
        string status,
        string[] lastKeys,
        DateTime utcNow)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PostgresCdcSourceCheckpoint current = Get(sourceName);
            List<PostgresCdcTableProgress> nextTables = current.Tables
                .Where(item => !(string.Equals(item.Schema, schema, StringComparison.Ordinal)
                    && string.Equals(item.Table, table, StringComparison.Ordinal)))
                .ToList();
            nextTables.Add(new PostgresCdcTableProgress(schema, table, status, lastKeys));
            PostgresCdcSourceCheckpoint updated = current with { Tables = nextTables, UpdatedAtUtc = utcNow };
            _sources[sourceName] = updated;
            PersistLocked();
        }
    }

    public void SaveConfirmedFlushLsn(string sourceName, ulong lsn, DateTime utcNow)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PostgresCdcSourceCheckpoint current = Get(sourceName);
            PostgresCdcSourceCheckpoint updated = current with { ConfirmedFlushLsn = lsn, UpdatedAtUtc = utcNow };
            _sources[sourceName] = updated;
            PersistLocked();
        }
    }

    private void LoadLocked()
    {
        if (!File.Exists(_statePath))
        {
            return;
        }
        byte[] raw = File.ReadAllBytes(_statePath);
        PostgresCdcCheckpointEnvelope? envelope = null;
        try
        {
            envelope = JsonSerializer.Deserialize(raw, TelemetryAotContext.Default.PostgresCdcCheckpointEnvelope);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("PostgreSQL CDC checkpoint JSON is malformed.", exception);
        }
        if (envelope is null
            || envelope.Version != 1
            || envelope.State is null
            || envelope.State.Version != 1
            || envelope.State.Sources is null
            || string.IsNullOrEmpty(envelope.Checksum))
        {
            throw new InvalidDataException("PostgreSQL CDC checkpoint header is invalid.");
        }
        string expected = ComputeChecksum(envelope.State);
        if (!string.Equals(expected, envelope.Checksum, StringComparison.Ordinal))
        {
            throw new InvalidDataException("PostgreSQL CDC checkpoint checksum verification failed.");
        }
        foreach (PostgresCdcSourceCheckpoint src in envelope.State.Sources)
        {
            if (string.IsNullOrWhiteSpace(src.Name) || src.Tables is null)
            {
                throw new InvalidDataException("PostgreSQL CDC checkpoint entry is invalid.");
            }
            _sources[src.Name] = src;
        }
    }

    private void PersistLocked()
    {
        PostgresCdcCheckpointState state = new(
            1,
            _sources.Values.OrderBy(item => item.Name, StringComparer.Ordinal).ToList());
        PostgresCdcCheckpointEnvelope envelope = new(1, ComputeChecksum(state), state);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            envelope,
            TelemetryAotContext.Default.PostgresCdcCheckpointEnvelope);
        string tempPath = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream fs = new(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
                RandomAccess.FlushToDisk(fs.SafeFileHandle);
            }
            File.Move(tempPath, _statePath, overwrite: true);
            WalDirectoryDurability.Synchronize(_directory);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static string ComputeChecksum(PostgresCdcCheckpointState state)
    {
        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(state, TelemetryAotContext.Default.PostgresCdcCheckpointState);
        return Convert.ToHexStringLower(SHA256.HashData(encoded));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _lease.Dispose();
        }
    }
}
