namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Networking;

internal sealed class S3OutboundTransport(HttpMessageHandler? handler = null, Func<DateTimeOffset>? clock = null)
    : IOutboundSinkTransport, IDisposable
{
    private readonly TwoPhaseSignedObjectPut _put = new(handler, clock);

    public Task<OutboundTransportOutcome> PublishAsync(
        OutboundSink sink,
        Guid exportId,
        string tenantId,
        OutboundExportArtifact artifact,
        Action onBeforeCommit,
        CancellationToken cancellationToken) =>
        _put.PublishAsync(sink, exportId, artifact, onBeforeCommit, isGcs: false, cancellationToken);

    public void Dispose() => _put.Dispose();
}

internal sealed class GcsOutboundTransport(HttpMessageHandler? handler = null, Func<DateTimeOffset>? clock = null)
    : IOutboundSinkTransport, IDisposable
{
    private readonly TwoPhaseSignedObjectPut _put = new(handler, clock);

    public Task<OutboundTransportOutcome> PublishAsync(
        OutboundSink sink,
        Guid exportId,
        string tenantId,
        OutboundExportArtifact artifact,
        Action onBeforeCommit,
        CancellationToken cancellationToken) =>
        _put.PublishAsync(sink, exportId, artifact, onBeforeCommit, isGcs: true, cancellationToken);

    public void Dispose() => _put.Dispose();
}

internal sealed class TwoPhaseSignedObjectPut(
    HttpMessageHandler? handler = null,
    Func<DateTimeOffset>? clock = null) : IDisposable
{
    private readonly HttpClient _http = new(handler ?? ObjectSourceTransport.CreateHandler())
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    public async Task<OutboundTransportOutcome> PublishAsync(
        OutboundSink sink,
        Guid exportId,
        OutboundExportArtifact artifact,
        Action onBeforeCommit,
        bool isGcs,
        CancellationToken cancellationToken)
    {
        string prefix = NormalizePrefix(sink.Prefix);
        string exportFolder = prefix + exportId.ToString("N") + "/";
        string partKey = exportFolder + "part-00000." + artifact.FileExtension;
        string manifestKey = exportFolder + "_SUCCESS.json";
        string region = isGcs ? "auto" : sink.Region;
        string partHash = artifact.PartSha256;
        string manifestHash = Convert.ToHexStringLower(SHA256.HashData(artifact.SuccessManifestBytes));

        OutboundTransportOutcome partOutcome = await PutObjectAsync(
            sink, partKey, artifact.PartData, artifact.ContentType, partHash, region, isGcs, cancellationToken);
        if (partOutcome.Status != OutboundTransportStatus.Complete)
        {
            return partOutcome;
        }

        onBeforeCommit();

        OutboundTransportOutcome commitOutcome = await PutObjectAsync(
            sink, manifestKey, artifact.SuccessManifestBytes, "application/json", manifestHash, region, isGcs, cancellationToken);
        if (commitOutcome.Status != OutboundTransportStatus.Complete)
        {
            return OutboundTransportOutcome.NeedsReconciliation(commitOutcome.Error ?? "manifest_commit_uncertain");
        }
        return OutboundTransportOutcome.Complete();
    }

    private async Task<OutboundTransportOutcome> PutObjectAsync(
        OutboundSink sink,
        string key,
        byte[] payload,
        string contentType,
        string sha256Lower,
        string region,
        bool isGcs,
        CancellationToken cancellationToken)
    {
        Uri address = BuildUri(sink, key, isGcs);
        using HttpRequestMessage request = new(HttpMethod.Put, address);
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        request.Content.Headers.ContentLength = payload.Length;
        if (isGcs)
        {
            request.Headers.TryAddWithoutValidation("x-goog-if-generation-match", "0");
        }
        else
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        }
        AwsV4RequestSigner.SignPayload(
            request,
            sha256Lower,
            sink.AccessKey,
            sink.SecretKey,
            region,
            isGcs ? string.Empty : sink.SessionToken,
            _now());

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(sink.Timeout);
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(request, deadline.Token);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                return OutboundTransportOutcome.Complete();
            }
            if ((int)response.StatusCode >= 500)
            {
                return OutboundTransportOutcome.NeedsReconciliation("remote_server_error");
            }
            return OutboundTransportOutcome.Rejected(502, "sink_remote_rejected");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return OutboundTransportOutcome.NeedsReconciliation("sink_timeout");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return OutboundTransportOutcome.NeedsReconciliation("sink_transport_error");
        }
    }

    private static Uri BuildUri(OutboundSink sink, string key, bool isGcs)
    {
        Uri baseEndpoint = sink.EndpointUri!;
        string host = baseEndpoint.HostNameType == UriHostNameType.IPv6 ? baseEndpoint.Host : baseEndpoint.IdnHost;
        bool usePath = isGcs || sink.PathStyle;
        string authority = (usePath ? string.Empty : sink.Bucket + ".") + host
            + ":" + baseEndpoint.Port.ToString(CultureInfo.InvariantCulture);
        string path = "/" + (usePath ? sink.Bucket + "/" : string.Empty) + ObjectPathEncoding.Encode(key, preserveSlash: true);
        return new Uri(
            baseEndpoint.Scheme + "://" + authority + path,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
    }

    private static string NormalizePrefix(string prefix) =>
        string.IsNullOrEmpty(prefix) || prefix.EndsWith('/') ? prefix : prefix + "/";

    public void Dispose() => _http.Dispose();
}
