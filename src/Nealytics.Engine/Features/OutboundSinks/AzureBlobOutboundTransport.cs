namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Networking;

internal sealed class AzureBlobOutboundTransport(
    HttpMessageHandler? handler = null,
    Func<DateTimeOffset>? clock = null) : IOutboundSinkTransport, IDisposable
{
    private readonly HttpClient _http = new(handler ?? ObjectSourceTransport.CreateHandler())
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    public async Task<OutboundTransportOutcome> PublishAsync(
        OutboundSink sink,
        Guid exportId,
        string tenantId,
        OutboundExportArtifact artifact,
        Action onBeforeCommit,
        CancellationToken cancellationToken)
    {
        byte[] accountKey = sink.SecretBytesCopy();
        try
        {
            string prefix = string.IsNullOrEmpty(sink.Prefix) || sink.Prefix.EndsWith('/')
                ? sink.Prefix
                : sink.Prefix + "/";
            string folder = prefix + exportId.ToString("N") + "/";
            string partPath = folder + "part-00000." + artifact.FileExtension;
            string manifestPath = folder + "_SUCCESS.json";

            OutboundTransportOutcome partOutcome = await UploadBlockBlobAsync(
                sink, accountKey, partPath, artifact.PartData, artifact.ContentType, cancellationToken);
            if (partOutcome.Status != OutboundTransportStatus.Complete)
            {
                return partOutcome;
            }

            onBeforeCommit();

            OutboundTransportOutcome manifestOutcome = await UploadBlockBlobAsync(
                sink, accountKey, manifestPath, artifact.SuccessManifestBytes, "application/json", cancellationToken);
            if (manifestOutcome.Status != OutboundTransportStatus.Complete)
            {
                return OutboundTransportOutcome.NeedsReconciliation(manifestOutcome.Error ?? "azure_commit_uncertain");
            }
            return OutboundTransportOutcome.Complete();
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(accountKey);
        }
    }

    private async Task<OutboundTransportOutcome> UploadBlockBlobAsync(
        OutboundSink sink,
        byte[] accountKey,
        string blobName,
        byte[] payload,
        string contentType,
        CancellationToken cancellationToken)
    {
        string blockId = Convert.ToBase64String(Encoding.ASCII.GetBytes("00000000"));
        Uri stageUri = BuildUri(sink, blobName, "comp=block&blockid=" + Uri.EscapeDataString(blockId));
        OutboundTransportOutcome stageOutcome = await SendAsync(
            sink, accountKey, stageUri, payload, "application/octet-stream", addIfNoneMatch: false, cancellationToken);
        if (stageOutcome.Status != OutboundTransportStatus.Complete)
        {
            return stageOutcome;
        }

        string blockListXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><BlockList><Latest>"
            + SecurityElement.Escape(blockId)
            + "</Latest></BlockList>";
        byte[] xmlBytes = Encoding.UTF8.GetBytes(blockListXml);
        Uri commitUri = BuildUri(sink, blobName, "comp=blocklist");
        return await SendAsync(
            sink, accountKey, commitUri, xmlBytes, "application/xml", addIfNoneMatch: true, contentType, cancellationToken);
    }

    private Task<OutboundTransportOutcome> SendAsync(
        OutboundSink sink,
        byte[] accountKey,
        Uri uri,
        byte[] body,
        string contentType,
        bool addIfNoneMatch,
        CancellationToken cancellationToken) =>
        SendAsync(sink, accountKey, uri, body, contentType, addIfNoneMatch, blobContentType: null, cancellationToken);

    private async Task<OutboundTransportOutcome> SendAsync(
        OutboundSink sink,
        byte[] accountKey,
        Uri uri,
        byte[] body,
        string contentType,
        bool addIfNoneMatch,
        string? blobContentType,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Put, uri);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        request.Content.Headers.ContentLength = body.Length;
        if (blobContentType is not null)
        {
            request.Headers.TryAddWithoutValidation("x-ms-blob-content-type", blobContentType);
        }
        if (addIfNoneMatch)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        }
        AzureSharedKeySigner.Sign(request, sink.AccountName, accountKey, _now());

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(sink.Timeout);
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(request, deadline.Token);
            if (response.IsSuccessStatusCode
                || response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
            {
                return OutboundTransportOutcome.Complete();
            }
            if ((int)response.StatusCode >= 500)
            {
                return OutboundTransportOutcome.NeedsReconciliation("azure_server_error");
            }
            return OutboundTransportOutcome.Rejected(502, "azure_remote_rejected");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return OutboundTransportOutcome.NeedsReconciliation("azure_timeout");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return OutboundTransportOutcome.NeedsReconciliation("azure_transport_error");
        }
    }

    private static Uri BuildUri(OutboundSink sink, string blobName, string query)
    {
        Uri baseEndpoint = sink.EndpointUri!;
        string host = baseEndpoint.HostNameType == UriHostNameType.IPv6 ? baseEndpoint.Host : baseEndpoint.IdnHost;
        string authority = host + ":" + baseEndpoint.Port.ToString(CultureInfo.InvariantCulture);
        string path = "/" + ObjectPathEncoding.Encode(sink.Container, preserveSlash: false)
            + "/" + ObjectPathEncoding.Encode(blobName, preserveSlash: true);
        return new Uri(
            baseEndpoint.Scheme + "://" + authority + path + "?" + query,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
    }

    public void Dispose() => _http.Dispose();
}
