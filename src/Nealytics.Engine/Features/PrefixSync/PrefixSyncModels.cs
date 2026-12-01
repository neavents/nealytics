namespace Nealytics.Engine.Features.PrefixSync;

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

public sealed record PrefixSyncWatermarkEntry(
    string Provider,
    string SourceName,
    string ProjectId,
    string Key,
    string ETag,
    DateTime CompletedAtUtc);

public sealed record PrefixSyncState(int Version, List<PrefixSyncWatermarkEntry> Entries);

public sealed record PrefixSyncEnvelope(int Version, string Checksum, PrefixSyncState State);

public sealed record PrefixSyncSourceStatus(
    string Provider,
    string SourceName,
    string ProjectId,
    int IntervalSeconds,
    long ImportedObjects,
    long ImportedChunks,
    DateTime? LastPollAtUtc,
    string? LastKey,
    string? LastError);

public sealed record PrefixSyncStatusListResponse(PrefixSyncSourceStatus[] Sources);

internal static class PrefixSyncIdentity
{
    public static Guid DeterministicGuid(string scope, string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(scope + "\n" + value));
        Span<byte> raw = hash.AsSpan(0, 16);
        raw[6] = (byte)((raw[6] & 0x0F) | 0x50);
        raw[8] = (byte)((raw[8] & 0x3F) | 0x80);
        return new Guid(raw);
    }

    public static string NormalizeETag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }
        string trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            return trimmed;
        }
        return "\"" + trimmed + "\"";
    }
}
