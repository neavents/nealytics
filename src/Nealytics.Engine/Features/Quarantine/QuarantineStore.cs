namespace Nealytics.Engine.Features.Quarantine;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

internal enum QuarantineClaimOutcome
{
    Claimed,
    NotFound,
    Busy,
}

internal enum QuarantineDeleteOutcome
{
    Deleted,
    NotFound,
    Busy,
}

internal sealed class QuarantineStore : IHostedService, IDisposable
{
    private readonly QuarantineJournal _journal;
    private readonly QuarantineLimits _limits;
    private readonly Dictionary<Guid, QuarantineEntry> _entries = [];
    private readonly HashSet<Guid> _activeReplays = [];
    private readonly object _sync = new();
    private bool _faulted;
    private bool _disposed;

    public QuarantineStore(QuarantineJournal journal, QuarantineLimits limits)
    {
        _journal = journal;
        _limits = limits;
        try
        {
            foreach (QuarantineEntry entry in journal.Load(limits))
            {
                _entries.Add(entry.Id, entry);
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
                EnsureReady();
                return _entries.Count;
            }
        }
    }

    public QuarantineLimits Limits => _limits;

    public QuarantineRecordOutcome TryRecord(
        string projectId,
        string sourceKind,
        string sourceName,
        long position,
        string error,
        byte[] rawPayload,
        string? csvHeader,
        DateTime createdAt,
        out Guid entryId)
    {
        ArgumentNullException.ThrowIfNull(rawPayload);
        if (rawPayload.Length > _limits.MaxPayloadBytes)
        {
            entryId = Guid.Empty;
            return QuarantineRecordOutcome.PayloadTooLarge;
        }
        QuarantineEntry entry = new(
            Guid.NewGuid(),
            projectId,
            sourceKind,
            sourceName,
            position,
            BoundError(error),
            Convert.ToBase64String(rawPayload),
            csvHeader,
            createdAt);
        entry.Validate(_limits);
        lock (_sync)
        {
            if (_disposed || _faulted)
            {
                entryId = Guid.Empty;
                return QuarantineRecordOutcome.Faulted;
            }
            if (_entries.Count >= _limits.MaxRecords)
            {
                entryId = Guid.Empty;
                return QuarantineRecordOutcome.Full;
            }
            try
            {
                _journal.Save(entry);
            }
            catch (IOException)
            {
                _faulted = true;
                entryId = Guid.Empty;
                return QuarantineRecordOutcome.Faulted;
            }
            _entries.Add(entry.Id, entry);
            entryId = entry.Id;
            return QuarantineRecordOutcome.Stored;
        }
    }

    public QuarantinePageResponse List(string projectId, int limit, Guid after, string? sourceKind)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        lock (_sync)
        {
            EnsureReady();
            IEnumerable<QuarantineEntry> query = _entries.Values
                .Where(entry => entry.ProjectId == projectId && entry.Id.CompareTo(after) > 0);
            if (!string.IsNullOrEmpty(sourceKind))
            {
                query = query.Where(entry => entry.SourceKind == sourceKind);
            }
            QuarantineEntry[] candidates = query.OrderBy(entry => entry.Id).Take(limit + 1).ToArray();
            QuarantineItemResponse[] items = new QuarantineItemResponse[Math.Min(limit, candidates.Length)];
            for (int index = 0; index < items.Length; index++)
            {
                items[index] = candidates[index].ToItem();
            }
            return new(items, candidates.Length > limit ? items[^1].QuarantineId : null);
        }
    }

    public QuarantineEntry? Find(Guid id, string projectId)
    {
        lock (_sync)
        {
            EnsureReady();
            return _entries.TryGetValue(id, out QuarantineEntry? entry) && entry.ProjectId == projectId
                ? entry : null;
        }
    }

    public QuarantineClaimOutcome TryBeginReplay(Guid id, string projectId, out QuarantineEntry? entry)
    {
        lock (_sync)
        {
            EnsureReady();
            if (!_entries.TryGetValue(id, out QuarantineEntry? found) || found.ProjectId != projectId)
            {
                entry = null;
                return QuarantineClaimOutcome.NotFound;
            }
            if (!_activeReplays.Add(id))
            {
                entry = null;
                return QuarantineClaimOutcome.Busy;
            }
            entry = found;
            return QuarantineClaimOutcome.Claimed;
        }
    }

    public void CompleteReplay(Guid id, string projectId)
    {
        lock (_sync)
        {
            _activeReplays.Remove(id);
            EnsureReady();
            if (!_entries.TryGetValue(id, out QuarantineEntry? entry) || entry.ProjectId != projectId)
            {
                return;
            }
            try
            {
                _journal.Delete(id);
            }
            catch (IOException)
            {
                _faulted = true;
                throw;
            }
            _entries.Remove(id);
        }
    }

    public void ReleaseReplay(Guid id)
    {
        lock (_sync)
        {
            _activeReplays.Remove(id);
        }
    }

    public QuarantineDeleteOutcome TryDelete(Guid id, string projectId)
    {
        lock (_sync)
        {
            EnsureReady();
            if (!_entries.TryGetValue(id, out QuarantineEntry? entry) || entry.ProjectId != projectId)
            {
                return QuarantineDeleteOutcome.NotFound;
            }
            if (_activeReplays.Contains(id))
            {
                return QuarantineDeleteOutcome.Busy;
            }
            try
            {
                _journal.Delete(id);
            }
            catch (IOException)
            {
                _faulted = true;
                throw;
            }
            _entries.Remove(id);
            return QuarantineDeleteOutcome.Deleted;
        }
    }

    public bool Delete(Guid id, string projectId) =>
        TryDelete(id, projectId) == QuarantineDeleteOutcome.Deleted;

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

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted)
        {
            throw new IOException("Quarantine storage is unavailable until process recovery.");
        }
    }

    private static string BoundError(string error)
    {
        string trimmed = string.IsNullOrWhiteSpace(error) ? "invalid_record" : error.Trim();
        return trimmed.Length > 256 ? trimmed[..256] : trimmed;
    }
}
