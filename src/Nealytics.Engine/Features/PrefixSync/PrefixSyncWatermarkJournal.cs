namespace Nealytics.Engine.Features.PrefixSync;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage.Wal;

internal sealed class PrefixSyncWatermarkJournal : IDisposable
{
    private readonly string _directory;
    private readonly string _statePath;
    private readonly FileStream _lease;

    public PrefixSyncWatermarkJournal(string walDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walDirectory);
        _directory = Path.Combine(Path.GetFullPath(walDirectory), "prefix-sync");
        List<string> missing = WalDirectory.FindMissingDirectories(_directory, Directory.Exists);
        Directory.CreateDirectory(_directory);
        _statePath = Path.Combine(_directory, "watermarks.json");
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
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    public List<PrefixSyncWatermarkEntry> Load()
    {
        EnsureOwned();
        if (!File.Exists(_statePath))
        {
            return [];
        }
        byte[] raw = File.ReadAllBytes(_statePath);
        PrefixSyncEnvelope? envelope = null;
        try
        {
            envelope = JsonSerializer.Deserialize(raw, TelemetryAotContext.Default.PrefixSyncEnvelope);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Prefix sync watermark journal JSON is malformed.", exception);
        }
        if (envelope is null
            || envelope.Version != 1
            || envelope.State is null
            || envelope.State.Version != 1
            || envelope.State.Entries is null
            || string.IsNullOrEmpty(envelope.Checksum))
        {
            throw new InvalidDataException("Prefix sync watermark journal header is invalid.");
        }
        string expected = ComputeStateChecksum(envelope.State);
        if (!string.Equals(expected, envelope.Checksum, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Prefix sync watermark journal failed checksum verification.");
        }
        foreach (PrefixSyncWatermarkEntry entry in envelope.State.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Provider)
                || string.IsNullOrWhiteSpace(entry.SourceName)
                || string.IsNullOrWhiteSpace(entry.ProjectId)
                || string.IsNullOrWhiteSpace(entry.Key)
                || string.IsNullOrWhiteSpace(entry.ETag))
            {
                throw new InvalidDataException("Prefix sync watermark entry contains empty identity fields.");
            }
        }
        return [.. envelope.State.Entries];
    }

    public void Save(IReadOnlyList<PrefixSyncWatermarkEntry> entries)
    {
        EnsureOwned();
        PrefixSyncState state = new(1, [.. entries]);
        PrefixSyncEnvelope envelope = new(1, ComputeStateChecksum(state), state);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, TelemetryAotContext.Default.PrefixSyncEnvelope);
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

    private static string ComputeStateChecksum(PrefixSyncState state)
    {
        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(state, TelemetryAotContext.Default.PrefixSyncState);
        return Convert.ToHexStringLower(SHA256.HashData(encoded));
    }

    private void EnsureOwned() => ObjectDisposedException.ThrowIf(!_lease.CanRead, this);

    public void Dispose() => _lease.Dispose();
}
