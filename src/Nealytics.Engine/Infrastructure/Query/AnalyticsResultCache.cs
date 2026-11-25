namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Nealytics.Engine.Infrastructure.Configuration;

public sealed class AnalyticsResultCache
{
    private readonly bool _enabled;
    private readonly int _maxBytes;
    private readonly int _maxEntryBytes;
    private readonly long _ttlTicks;
    private readonly Func<long> _timestampProvider;
    private readonly object _sync = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _entries = new();
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly Dictionary<string, ulong> _projectEpochs = new(StringComparer.Ordinal);
    private readonly Queue<string> _epochOrder = new();
    private long _currentBytes;
    private ulong _globalEpoch;

    public AnalyticsResultCache(TelemetryEngineOptions options, Func<long>? timestampProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.QueryResultCacheMaxBytes is < 4_096 or > 1_073_741_824)
        {
            throw new InvalidOperationException(
                "TelemetryEngine:QueryResultCacheMaxBytes must be between 4096 and 1073741824.");
        }
        if (options.QueryResultCacheMaxEntryBytes < 512
            || options.QueryResultCacheMaxEntryBytes > 16_777_216
            || options.QueryResultCacheMaxEntryBytes > options.QueryResultCacheMaxBytes)
        {
            throw new InvalidOperationException(
                "TelemetryEngine:QueryResultCacheMaxEntryBytes must be between 512, 16777216, and QueryResultCacheMaxBytes.");
        }
        if (options.QueryResultCacheTtlSeconds is < 1 or > 86_400)
        {
            throw new InvalidOperationException(
                "TelemetryEngine:QueryResultCacheTtlSeconds must be between 1 and 86400.");
        }
        _enabled = options.EnableQueryResultCache;
        _maxBytes = options.QueryResultCacheMaxBytes;
        _maxEntryBytes = options.QueryResultCacheMaxEntryBytes;
        _ttlTicks = options.QueryResultCacheTtlSeconds * Stopwatch.Frequency;
        _timestampProvider = timestampProvider ?? Stopwatch.GetTimestamp;
    }

    public bool Enabled => _enabled;
    public int MaxEntryBytes => _maxEntryBytes;

    internal int EntryCount
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    internal long CurrentBytes
    {
        get
        {
            lock (_sync)
            {
                return _currentBytes;
            }
        }
    }

    public CacheKey ComputeKey(
        string projectKey,
        string? tenantClaim,
        string? tenantSetClaim,
        string? requestedTenant,
        IReadOnlyList<string> readScopes,
        string path,
        IReadOnlyList<KeyValuePair<string, string[]>> sortedQueryParameters)
    {
        ulong globalEpoch;
        ulong epoch;
        lock (_sync)
        {
            globalEpoch = _globalEpoch;
            epoch = _projectEpochs.GetValueOrDefault(projectKey);
        }
        ArrayBufferWriter<byte> writer = new(256);
        Span<byte> globalEpochBytes = writer.GetSpan(8);
        BinaryPrimitives.WriteUInt64LittleEndian(globalEpochBytes, globalEpoch);
        writer.Advance(8);
        WriteLengthPrefixed(writer, projectKey);
        Span<byte> epochBytes = writer.GetSpan(8);
        BinaryPrimitives.WriteUInt64LittleEndian(epochBytes, epoch);
        writer.Advance(8);
        WriteLengthPrefixed(writer, tenantClaim);
        WriteLengthPrefixed(writer, tenantSetClaim);
        WriteLengthPrefixed(writer, requestedTenant);
        WriteCount(writer, readScopes.Count);
        for (int index = 0; index < readScopes.Count; index++)
        {
            WriteLengthPrefixed(writer, readScopes[index]);
        }
        WriteLengthPrefixed(writer, path);
        WriteCount(writer, sortedQueryParameters.Count);
        for (int index = 0; index < sortedQueryParameters.Count; index++)
        {
            KeyValuePair<string, string[]> pair = sortedQueryParameters[index];
            WriteLengthPrefixed(writer, pair.Key);
            WriteCount(writer, pair.Value.Length);
            for (int valueIndex = 0; valueIndex < pair.Value.Length; valueIndex++)
            {
                WriteLengthPrefixed(writer, pair.Value[valueIndex]);
            }
        }
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(writer.WrittenSpan, hash);
        return new CacheKey(
            BinaryPrimitives.ReadUInt64LittleEndian(hash[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[8..16]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[16..24]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[24..32]));
    }

    public bool TryGet(CacheKey key, out ReadOnlyMemory<byte> payload, out string contentType)
    {
        if (!_enabled)
        {
            payload = ReadOnlyMemory<byte>.Empty;
            contentType = string.Empty;
            return false;
        }
        long now = _timestampProvider();
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out LinkedListNode<CacheEntry>? node))
            {
                payload = ReadOnlyMemory<byte>.Empty;
                contentType = string.Empty;
                return false;
            }
            if (now - node.Value.CreatedTicks >= _ttlTicks)
            {
                RemoveNode(node);
                payload = ReadOnlyMemory<byte>.Empty;
                contentType = string.Empty;
                return false;
            }
            _lru.Remove(node);
            _lru.AddFirst(node);
            payload = node.Value.Payload;
            contentType = node.Value.ContentType;
            return true;
        }
    }

    public void Store(CacheKey key, string projectKey, byte[] payload, string contentType)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrEmpty(projectKey);
        if (!_enabled || payload.Length == 0 || payload.Length > _maxEntryBytes)
        {
            return;
        }
        long now = _timestampProvider();
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out LinkedListNode<CacheEntry>? existing))
            {
                RemoveNode(existing);
            }
            while (_currentBytes + payload.Length > _maxBytes && _lru.Last is not null)
            {
                RemoveNode(_lru.Last);
            }
            CacheEntry entry = new(key, projectKey, payload, contentType, now);
            LinkedListNode<CacheEntry> node = new(entry);
            _lru.AddFirst(node);
            _entries[key] = node;
            _currentBytes += payload.Length;
        }
    }

    public void InvalidateProject(string? projectId)
    {
        string projectKey = string.IsNullOrWhiteSpace(projectId) || projectId.Length > 256
            ? "default"
            : projectId;
        lock (_sync)
        {
            if (_projectEpochs.TryGetValue(projectKey, out ulong current))
            {
                _projectEpochs[projectKey] = current + 1;
            }
            else
            {
                if (_projectEpochs.Count >= 4_096 && _epochOrder.TryDequeue(out string? oldest))
                {
                    _projectEpochs.Remove(oldest);
                }
                _projectEpochs[projectKey] = 1;
                _epochOrder.Enqueue(projectKey);
            }
            LinkedListNode<CacheEntry>? node = _lru.First;
            while (node is not null)
            {
                LinkedListNode<CacheEntry>? next = node.Next;
                if (string.Equals(node.Value.ProjectKey, projectKey, StringComparison.Ordinal))
                {
                    RemoveNode(node);
                }
                node = next;
            }
        }
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _globalEpoch++;
            _entries.Clear();
            _lru.Clear();
            _projectEpochs.Clear();
            _epochOrder.Clear();
            _currentBytes = 0;
        }
    }

    private void RemoveNode(LinkedListNode<CacheEntry> node)
    {
        _lru.Remove(node);
        _entries.Remove(node.Value.Key);
        _currentBytes -= node.Value.Payload.Length;
    }

    private static void WriteCount(ArrayBufferWriter<byte> writer, int value)
    {
        Span<byte> target = writer.GetSpan(4);
        BinaryPrimitives.WriteInt32LittleEndian(target, value);
        writer.Advance(4);
    }

    private static void WriteLengthPrefixed(ArrayBufferWriter<byte> writer, string? value)
    {
        if (value is null)
        {
            WriteCount(writer, -1);
            return;
        }
        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        Span<byte> span = writer.GetSpan(4 + maxBytes);
        int written = Encoding.UTF8.GetBytes(value, span[4..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[..4], written);
        writer.Advance(4 + written);
    }

    public readonly record struct CacheKey(ulong P0, ulong P1, ulong P2, ulong P3);

    private sealed record CacheEntry(
        CacheKey Key,
        string ProjectKey,
        byte[] Payload,
        string ContentType,
        long CreatedTicks);
}
