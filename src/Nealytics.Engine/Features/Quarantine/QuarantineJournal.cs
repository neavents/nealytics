namespace Nealytics.Engine.Features.Quarantine;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage.Wal;

internal sealed class QuarantineJournal : IDisposable
{
    private readonly string _directory;
    private readonly FileStream _lease;
    private readonly Func<string, FileMode, FileStream> _open;
    private readonly Action<string> _synchronize;
    private readonly Action<string, string> _publish;
    private readonly Action<string> _unlink;

    public QuarantineJournal(string directory)
        : this(directory, Open, WalDirectoryDurability.Synchronize, (source, target) => File.Move(source, target, true), File.Delete)
    {
    }

    internal QuarantineJournal(
        string directory,
        Func<string, FileMode, FileStream> open,
        Action<string> synchronize,
        Action<string, string> publish,
        Action<string>? unlink = null)
    {
        _directory = Path.Combine(Path.GetFullPath(directory), "quarantine");
        _open = open;
        _synchronize = synchronize;
        _publish = publish;
        _unlink = unlink ?? File.Delete;
        List<string> missing = WalDirectory.FindMissingDirectories(_directory, Directory.Exists);
        Directory.CreateDirectory(_directory);
        _lease = open(Path.Combine(_directory, ".lock"), FileMode.OpenOrCreate);
        try
        {
            WalDirectoryDurability.AcquireLease(_lease.SafeFileHandle);
            _lease.Flush(flushToDisk: true);
            synchronize(_directory);
            foreach (string created in missing)
            {
                string? parent = Path.GetDirectoryName(created);
                if (parent is not null)
                {
                    synchronize(parent);
                }
            }
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    public IEnumerable<QuarantineEntry> Load(QuarantineLimits limits)
    {
        EnsureOwned();
        int temporary = 0;
        foreach (string path in Directory.EnumerateFiles(_directory, "*.tmp"))
        {
            if (++temporary > limits.MaxRecords || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _))
            {
                throw new InvalidDataException("Quarantine temporary files exceed their recovery boundary.");
            }
            File.Delete(path);
        }
        int count = 0;
        foreach (string path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            if (++count > limits.MaxRecords)
            {
                throw new InvalidDataException("Quarantine backlog exceeds QuarantineMaxRecords; inspect before restart.");
            }
            QuarantineEntry entry = Read(path);
            entry.Validate(limits);
            if (Path.GetFileNameWithoutExtension(path) != entry.Id.ToString("N"))
            {
                throw new InvalidDataException("Quarantine entry identity does not match its file.");
            }
            yield return entry;
        }
    }

    public void Save(QuarantineEntry entry)
    {
        EnsureOwned();
        string payload = JsonSerializer.Serialize(entry, TelemetryAotContext.Default.QuarantineEntry);
        byte[] framed = Frame(Encoding.UTF8.GetBytes(payload));
        string name = entry.Id.ToString("N");
        string temporary = Path.Combine(_directory, name + ".tmp");
        string target = Path.Combine(_directory, name + ".json");
        using (FileStream stream = _open(temporary, FileMode.Create))
        {
            stream.Write(framed);
            stream.Flush(flushToDisk: true);
        }
        _publish(temporary, target);
        _synchronize(_directory);
    }

    public void Delete(Guid id)
    {
        EnsureOwned();
        string target = Path.Combine(_directory, id.ToString("N") + ".json");
        _unlink(target);
        _synchronize(_directory);
    }

    public void Dispose() => _lease.Dispose();

    private void EnsureOwned() => ObjectDisposedException.ThrowIf(_lease.SafeFileHandle.IsClosed, this);

    private static byte[] Frame(byte[] payload)
    {
        byte[] buffer = new byte[65 + payload.Length];
        string digest = Convert.ToHexString(SHA256.HashData(payload));
        Encoding.ASCII.GetBytes(digest, buffer.AsSpan(0, 64));
        buffer[64] = (byte)'\n';
        Buffer.BlockCopy(payload, 0, buffer, 65, payload.Length);
        return buffer;
    }

    private static QuarantineEntry Read(string path)
    {
        byte[] content = File.ReadAllBytes(path);
        if (content.Length <= 65 || content[64] != (byte)'\n')
        {
            throw new InvalidDataException("Quarantine manifest framing is invalid.");
        }
        string expected = Encoding.ASCII.GetString(content, 0, 64);
        ReadOnlySpan<byte> json = content.AsSpan(65);
        string actual = Convert.ToHexString(SHA256.HashData(json));
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Quarantine manifest checksum mismatch.");
        }
        return JsonSerializer.Deserialize(json, TelemetryAotContext.Default.QuarantineEntry)
            ?? throw new InvalidDataException("Quarantine manifest is empty.");
    }

    private static FileStream Open(string path, FileMode mode) =>
        new(path, mode, FileAccess.ReadWrite, mode == FileMode.Create ? FileShare.None : FileShare.Read);
}
