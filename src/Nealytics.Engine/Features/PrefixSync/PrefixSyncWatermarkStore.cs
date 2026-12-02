namespace Nealytics.Engine.Features.PrefixSync;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

internal sealed class PrefixSyncWatermarkStore : IHostedService, IDisposable
{
    public const int DefaultMaxRetainedEntries = 10_000;

    private readonly PrefixSyncWatermarkJournal _journal;
    private readonly int _maxEntries;
    private readonly List<PrefixSyncWatermarkEntry> _ordered;
    private readonly HashSet<(string Provider, string Source, string Project, string Key, string ETag)> _index = [];
    private readonly object _sync = new();
    private bool _disposed;

    public PrefixSyncWatermarkStore(PrefixSyncWatermarkJournal journal, int maxEntries = DefaultMaxRetainedEntries)
    {
        _journal = journal;
        _maxEntries = Math.Max(1, maxEntries);
        try
        {
            _ordered = journal.Load();
            foreach (PrefixSyncWatermarkEntry entry in _ordered)
            {
                _index.Add((entry.Provider, entry.SourceName, entry.ProjectId, entry.Key, entry.ETag));
            }
        }
        catch
        {
            journal.Dispose();
            throw;
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _ordered.Count;
            }
        }
    }

    public bool IsCompleted(string provider, string sourceName, string projectId, string key, string etag)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _index.Contains((provider, sourceName, projectId, key, etag));
        }
    }

    public void MarkCompleted(string provider, string sourceName, string projectId, string key, string etag, DateTime completedAtUtc)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (string Provider, string Source, string Project, string Key, string ETag) identity =
                (provider, sourceName, projectId, key, etag);
            if (_index.Contains(identity))
            {
                return;
            }
            PrefixSyncWatermarkEntry next = new(provider, sourceName, projectId, key, etag, completedAtUtc);
            List<PrefixSyncWatermarkEntry> candidate = [.. _ordered, next];
            while (candidate.Count > _maxEntries)
            {
                candidate.RemoveAt(0);
            }
            _journal.Save(candidate);
            _ordered.Clear();
            _ordered.AddRange(candidate);
            _index.Clear();
            foreach (PrefixSyncWatermarkEntry item in _ordered)
            {
                _index.Add((item.Provider, item.SourceName, item.ProjectId, item.Key, item.ETag));
            }
        }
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
            _journal.Dispose();
        }
    }
}
