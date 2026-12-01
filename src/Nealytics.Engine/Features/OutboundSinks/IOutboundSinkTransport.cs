namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Threading;
using System.Threading.Tasks;

internal enum OutboundTransportStatus
{
    Complete,
    Rejected,
    NeedsReconciliation,
}

internal sealed record OutboundTransportOutcome(
    OutboundTransportStatus Status,
    int StatusCode,
    string? Error)
{
    public static OutboundTransportOutcome Complete() =>
        new(OutboundTransportStatus.Complete, 202, null);

    public static OutboundTransportOutcome Rejected(int statusCode, string error) =>
        new(OutboundTransportStatus.Rejected, statusCode, error);

    public static OutboundTransportOutcome NeedsReconciliation(string error) =>
        new(OutboundTransportStatus.NeedsReconciliation, 409, error);
}

internal interface IOutboundSinkTransport
{
    Task<OutboundTransportOutcome> PublishAsync(
        OutboundSink sink,
        Guid exportId,
        string tenantId,
        OutboundExportArtifact artifact,
        Action onBeforeCommit,
        CancellationToken cancellationToken);
}
