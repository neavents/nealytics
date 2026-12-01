namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

internal sealed class OutboundExportStore : IHostedService, IDisposable
{
    private readonly OutboundExportJournal _journal;
    private readonly int _capacity;
    private readonly Dictionary<Guid, OutboundExportState> _exports = [];
    private readonly object _sync = new();
    private bool _faulted;
    private bool _disposed;

    public OutboundExportStore(OutboundExportJournal journal, int capacity)
    {
        _journal = journal;
        _capacity = capacity;
        try
        {
            foreach (OutboundExportState state in journal.Load(capacity))
            {
                _exports.Add(state.Id, state);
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
                return _exports.Count;
            }
        }
    }

    public OutboundExportState? Find(Guid id)
    {
        lock (_sync)
        {
            EnsureReady();
            return _exports.GetValueOrDefault(id);
        }
    }

    public OutboundExportPageResponse List(string projectId, int limit, Guid after)
    {
        lock (_sync)
        {
            EnsureReady();
            IOrderedEnumerable<OutboundExportState> ordered = _exports.Values
                .Where(item => item.ProjectId == projectId && (after == Guid.Empty || item.Id.CompareTo(after) > 0))
                .OrderBy(item => item.Id);
            OutboundExportState[] selected = ordered.Take(limit + 1).ToArray();
            bool hasMore = selected.Length > limit;
            OutboundExportResponse[] items = (hasMore ? selected[..limit] : selected)
                .Select(item => item.Response())
                .ToArray();
            return new(items, hasMore ? items[^1].ExportId : null);
        }
    }

    public void Save(OutboundExportState state)
    {
        lock (_sync)
        {
            EnsureReady();
            if (!_exports.ContainsKey(state.Id) && _exports.Count >= _capacity)
            {
                throw new OutboundExportException(409, "export_capacity");
            }
            try
            {
                _journal.Save(state);
            }
            catch (IOException)
            {
                _faulted = true;
                throw;
            }
            _exports[state.Id] = state;
        }
    }

    public void Delete(Guid id)
    {
        lock (_sync)
        {
            EnsureReady();
            try
            {
                _journal.Delete(id);
            }
            catch (IOException)
            {
                _faulted = true;
                throw;
            }
            _exports.Remove(id);
        }
    }

    public void MarkNeedsReconciliation(Guid id, string error)
    {
        lock (_sync)
        {
            if (_disposed || _faulted || !_exports.TryGetValue(id, out OutboundExportState? current))
            {
                return;
            }
            OutboundExportState next = current with { Status = "needs_reconciliation", Error = error };
            try
            {
                _journal.Save(next);
                _exports[id] = next;
            }
            catch
            {
                _faulted = true;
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

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted)
        {
            throw new IOException("Outbound export storage is unavailable until process recovery.");
        }
    }
}
