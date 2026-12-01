namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage.Wal;

internal sealed class OutboundExportJournal : IDisposable
{
    private const int ManifestBytes = 16_384;
    private const int PayloadBytes = 16_000;
    private readonly string _directory;
    private readonly FileStream _lease;

    public OutboundExportJournal(string directory)
    {
        _directory = Path.Combine(Path.GetFullPath(directory), "outbound-exports");
        List<string> missing = WalDirectory.FindMissingDirectories(_directory, Directory.Exists);
        Directory.CreateDirectory(_directory);
        _lease = Open(Path.Combine(_directory, ".lock"), FileMode.OpenOrCreate);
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

    public IEnumerable<OutboundExportState> Load(int limit)
    {
        EnsureOwned();
        int temporary = 0;
        foreach (string path in Directory.EnumerateFiles(_directory, "*.tmp"))
        {
            if (++temporary > limit || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _))
            {
                throw new InvalidDataException("Outbound export temporary files exceed recovery limits.");
            }
            File.Delete(path);
        }

        int count = 0;
        List<OutboundExportState> loaded = [];
        foreach (string path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            if (++count > limit)
            {
                throw new InvalidDataException("Outbound export manifests exceed OutboundSinkMaxJobs.");
            }
            OutboundExportState state = Read(path);
            state.Validate();
            if (Path.GetFileNameWithoutExtension(path) != state.Id.ToString("N"))
            {
                throw new InvalidDataException("Outbound export filename does not match manifest identity.");
            }
            if (state.Status is "pending" or "writing" or "committing")
            {
                state = state with { Status = "needs_reconciliation", Error = "interrupted_while_active" };
                Save(state);
            }
            loaded.Add(state);
        }
        return loaded;
    }

    public void Save(OutboundExportState state)
    {
        EnsureOwned();
        state.Validate();
        using WalRecordBuffer buffer = new(PayloadBytes);
        using (Utf8JsonWriter writer = new(buffer))
        {
            JsonSerializer.Serialize(writer, state, TelemetryAotContext.Default.OutboundExportState);
        }
        byte[] checksum = Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(buffer.WrittenMemory.Span)) + "\n");
        string temporary = Path.Combine(_directory, state.Id.ToString("N") + ".tmp");
        using (FileStream target = Open(temporary, FileMode.CreateNew))
        {
            target.Write(checksum);
            target.Write(buffer.WrittenMemory.Span);
            target.Flush(flushToDisk: true);
        }
        File.Move(temporary, Path.Combine(_directory, state.Id.ToString("N") + ".json"), overwrite: true);
        WalDirectoryDurability.Synchronize(_directory);
    }

    public void Delete(Guid id)
    {
        EnsureOwned();
        string path = Path.Combine(_directory, id.ToString("N") + ".json");
        if (!File.Exists(path))
        {
            throw new IOException("Outbound export manifest is missing.");
        }
        File.Delete(path);
        WalDirectoryDurability.Synchronize(_directory);
    }

    private static OutboundExportState Read(string path)
    {
        using FileStream source = Open(path, FileMode.Open);
        long length = source.Length;
        if (length is < 66 or > ManifestBytes)
        {
            throw new InvalidDataException("Outbound export manifest length is out of bounds.");
        }
        byte[] bytes = new byte[(int)length];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1 || bytes[64] != (byte)'\n'
            || Encoding.ASCII.GetString(bytes, 0, 64) != Convert.ToHexString(SHA256.HashData(bytes.AsSpan(65))))
        {
            throw new InvalidDataException("Outbound export manifest checksum mismatch.");
        }
        try
        {
            return JsonSerializer.Deserialize(bytes.AsSpan(65), TelemetryAotContext.Default.OutboundExportState)
                ?? throw new InvalidDataException("Outbound export manifest is empty.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Outbound export manifest is not valid JSON.");
        }
    }

    private static FileStream Open(string path, FileMode mode) => new(path, mode,
        mode == FileMode.Open ? FileAccess.Read : FileAccess.ReadWrite, FileShare.None);

    private void EnsureOwned() => ObjectDisposedException.ThrowIf(!_lease.CanRead, this);

    public void Dispose() => _lease.Dispose();
}
