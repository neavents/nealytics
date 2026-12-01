namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Threading;
using System.Threading.Tasks;

internal sealed class OutboundSinkDispatcher : IOutboundSinkTransport, IDisposable
{
    private readonly S3OutboundTransport _s3;
    private readonly GcsOutboundTransport _gcs;
    private readonly AzureBlobOutboundTransport _azureBlob;
    private readonly KafkaOutboundTransport _kafka;
    private readonly WebhookOutboundTransport _webhook;
    private readonly FilesystemOutboundTransport _filesystem;

    public OutboundSinkDispatcher()
        : this(
            new S3OutboundTransport(),
            new GcsOutboundTransport(),
            new AzureBlobOutboundTransport(),
            new KafkaOutboundTransport(),
            new WebhookOutboundTransport(),
            new FilesystemOutboundTransport())
    {
    }

    internal OutboundSinkDispatcher(
        S3OutboundTransport s3,
        GcsOutboundTransport gcs,
        AzureBlobOutboundTransport azureBlob,
        KafkaOutboundTransport kafka,
        WebhookOutboundTransport webhook,
        FilesystemOutboundTransport filesystem)
    {
        _s3 = s3;
        _gcs = gcs;
        _azureBlob = azureBlob;
        _kafka = kafka;
        _webhook = webhook;
        _filesystem = filesystem;
    }

    public Task<OutboundTransportOutcome> PublishAsync(
        OutboundSink sink,
        Guid exportId,
        string tenantId,
        OutboundExportArtifact artifact,
        Action onBeforeCommit,
        CancellationToken cancellationToken) => sink.Provider switch
        {
            "s3" => _s3.PublishAsync(sink, exportId, tenantId, artifact, onBeforeCommit, cancellationToken),
            "gcs" => _gcs.PublishAsync(sink, exportId, tenantId, artifact, onBeforeCommit, cancellationToken),
            "azure_blob" => _azureBlob.PublishAsync(sink, exportId, tenantId, artifact, onBeforeCommit, cancellationToken),
            "kafka" => _kafka.PublishAsync(sink, exportId, tenantId, artifact, onBeforeCommit, cancellationToken),
            "webhook" => _webhook.PublishAsync(sink, exportId, tenantId, artifact, onBeforeCommit, cancellationToken),
            "filesystem" => _filesystem.PublishAsync(sink, exportId, tenantId, artifact, onBeforeCommit, cancellationToken),
            _ => throw new InvalidOperationException("Unsupported outbound sink provider."),
        };

    public void Dispose()
    {
        _s3.Dispose();
        _gcs.Dispose();
        _azureBlob.Dispose();
        _kafka.Dispose();
        _webhook.Dispose();
    }
}
