namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed record OutboundCoordinatorResult(int StatusCode, OutboundExportResponse? Export, string? Error)
{
    public static OutboundCoordinatorResult Reject(int statusCode, string error) => new(statusCode, null, error);
}

internal sealed class OutboundExportCoordinator : IDisposable
{
    private readonly OutboundSinkRegistry _registry;
    private readonly OutboundExportStore _store;
    private readonly OutboundSinkLimits _limits;
    private readonly IOutboundDataReader _reader;
    private readonly IOutboundSinkTransport _transport;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public OutboundExportCoordinator(
        OutboundSinkRegistry registry,
        OutboundExportStore store,
        OutboundSinkLimits limits,
        IOutboundDataReader reader,
        IOutboundSinkTransport transport)
    {
        _registry = registry;
        _store = store;
        _limits = limits;
        _reader = reader;
        _transport = transport;
    }

    public OutboundCoordinatorResult Get(Guid exportId, string projectId)
    {
        OutboundExportState? state = _store.Find(exportId);
        return state is null || state.ProjectId != projectId
            ? OutboundCoordinatorResult.Reject(404, "export_not_found")
            : new(200, state.Response(), null);
    }

    public OutboundCoordinatorResult Delete(Guid exportId, string projectId)
    {
        if (!_gate.Wait(0))
        {
            return OutboundCoordinatorResult.Reject(429, "export_busy");
        }
        try
        {
            OutboundExportState? state = _store.Find(exportId);
            if (state is null || state.ProjectId != projectId)
            {
                return OutboundCoordinatorResult.Reject(404, "export_not_found");
            }
            if (state.Status is not ("complete" or "rejected"))
            {
                return OutboundCoordinatorResult.Reject(409, "export_not_terminal");
            }
            _store.Delete(exportId);
            return new(204, null, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public OutboundCoordinatorResult Reconcile(
        Guid exportId, string projectId, OutboundExportReconcileRequest? request)
    {
        if (request is null || request.Action is not ("confirm" or "abort"))
        {
            return OutboundCoordinatorResult.Reject(400, "invalid_export_reconcile_request");
        }
        if (!_gate.Wait(0))
        {
            return OutboundCoordinatorResult.Reject(429, "export_busy");
        }
        try
        {
            OutboundExportState? state = _store.Find(exportId);
            if (state is null || state.ProjectId != projectId)
            {
                return OutboundCoordinatorResult.Reject(404, "export_not_found");
            }
            if (state.Status != "needs_reconciliation")
            {
                return OutboundCoordinatorResult.Reject(409, "export_not_reconcilable");
            }
            DateTime now = DateTime.UtcNow;
            OutboundExportState updated = request.Action == "confirm"
                ? state with { Status = "complete", Error = null, CompletedAtUtc = now }
                : state with { Status = "rejected", Error = "reconciled_abort", CompletedAtUtc = now };
            _store.Save(updated);
            return new(200, updated.Response(), null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OutboundCoordinatorResult> ExecuteAsync(
        string sinkName,
        string projectId,
        OutboundExportCreateRequest? request,
        CancellationToken cancellationToken)
    {
        OutboundSink? sink = _registry.Find(sinkName, projectId);
        if (sink is null)
        {
            return OutboundCoordinatorResult.Reject(404, "sink_not_found");
        }
        if (!IsValidRequest(request))
        {
            return OutboundCoordinatorResult.Reject(400, "invalid_export_request");
        }
        if (!_gate.Wait(0))
        {
            return OutboundCoordinatorResult.Reject(429, "export_busy");
        }
        try
        {
            string requestHash = OutboundExportState.ComputeRequestHash(request!);
            OutboundExportState? existing = _store.Find(request!.ExportId);
            if (existing is not null)
            {
                return HandleExisting(existing, projectId, sink, requestHash);
            }

            DateTime createdAt = DateTime.UtcNow;
            OutboundExportState pending = new(
                1,
                request.ExportId,
                projectId,
                request.TenantId.Trim(),
                sink.Name,
                sink.Provider,
                sink.Format,
                sink.Compression,
                sink.ContractHash,
                requestHash,
                "pending",
                0,
                0,
                string.Empty,
                null,
                createdAt,
                null);
            _store.Save(pending);

            OutboundExportArtifact artifact;
            try
            {
                TabularTable table = await _reader.ReadAsync(projectId, request, _limits.MaxRows, cancellationToken);
                DateTime completedAt = DateTime.UtcNow;
                artifact = await OutboundArtifactBuilder.BuildAsync(
                    request.ExportId,
                    pending.TenantId,
                    sink,
                    table,
                    _limits.MaxPartBytes,
                    completedAt,
                    cancellationToken);
            }
            catch (OutboundExportException exception)
            {
                OutboundExportState rejected = pending with
                {
                    Status = "rejected",
                    Error = exception.Error,
                    CompletedAtUtc = DateTime.UtcNow,
                };
                _store.Save(rejected);
                return new(exception.StatusCode, rejected.Response(), null);
            }

            OutboundExportState writing = pending with
            {
                Status = "writing",
                RowCount = artifact.RowCount,
                PartBytes = artifact.PartBytes,
                PartSha256 = artifact.PartSha256,
            };
            _store.Save(writing);

            try
            {
                void BeforeCommit()
                {
                    writing = writing with { Status = "committing" };
                    _store.Save(writing);
                }

                OutboundTransportOutcome outcome = await _transport.PublishAsync(
                    sink, request.ExportId, pending.TenantId, artifact, BeforeCommit, cancellationToken);

                if (outcome.Status == OutboundTransportStatus.Complete)
                {
                    OutboundExportState complete = writing with
                    {
                        Status = "complete",
                        Error = null,
                        CompletedAtUtc = DateTime.UtcNow,
                    };
                    _store.Save(complete);
                    return new(202, complete.Response(), null);
                }
                if (outcome.Status == OutboundTransportStatus.Rejected)
                {
                    OutboundExportState rejected = writing with
                    {
                        Status = "rejected",
                        Error = outcome.Error,
                        CompletedAtUtc = DateTime.UtcNow,
                    };
                    _store.Save(rejected);
                    return new(outcome.StatusCode, rejected.Response(), null);
                }

                _store.MarkNeedsReconciliation(request.ExportId, outcome.Error ?? "export_uncertain");
                OutboundExportState uncertain = _store.Find(request.ExportId) ?? writing with
                {
                    Status = "needs_reconciliation",
                    Error = outcome.Error ?? "export_uncertain",
                };
                return new(409, uncertain.Response(), null);
            }
            catch (OutboundExportException exception)
            {
                if (exception.StatusCode == 409)
                {
                    _store.MarkNeedsReconciliation(request.ExportId, exception.Error);
                    return new(409, _store.Find(request.ExportId)!.Response(), null);
                }
                OutboundExportState rejected = writing with
                {
                    Status = "rejected",
                    Error = exception.Error,
                    CompletedAtUtc = DateTime.UtcNow,
                };
                _store.Save(rejected);
                return new(exception.StatusCode, rejected.Response(), null);
            }
            catch (Exception)
            {
                _store.MarkNeedsReconciliation(request.ExportId, "export_interrupted");
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static OutboundCoordinatorResult HandleExisting(
        OutboundExportState existing,
        string projectId,
        OutboundSink sink,
        string requestHash)
    {
        if (existing.ProjectId != projectId)
        {
            return OutboundCoordinatorResult.Reject(404, "export_not_found");
        }
        if (existing.SinkName != sink.Name || !existing.MatchesRequest(sink.ContractHash, requestHash))
        {
            return OutboundCoordinatorResult.Reject(409, "export_conflict");
        }
        if (existing.Status == "needs_reconciliation")
        {
            return OutboundCoordinatorResult.Reject(409, "needs_reconciliation");
        }
        if (existing.Status == "complete")
        {
            return new(202, existing.Response(), null);
        }
        return OutboundCoordinatorResult.Reject(409, "export_already_terminated");
    }

    private static bool IsValidRequest(OutboundExportCreateRequest? request) =>
        request is not null
        && request.ExportId != Guid.Empty
        && !string.IsNullOrWhiteSpace(request.TenantId)
        && request.TenantId.Length <= 256
        && request.From < request.To
        && (request.SavedReport is null || request.SavedReport.Length <= 128)
        && (request.EventType is null || request.EventType.Length <= 128)
        && (string.IsNullOrWhiteSpace(request.SavedReport) || string.IsNullOrWhiteSpace(request.EventType));

    public void Dispose() => _gate.Dispose();
}
