namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Networking;

internal sealed class WebhookOutboundTransport(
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
        DateTimeOffset now = _now();
        string unixSeconds = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] prefix = Encoding.UTF8.GetBytes(unixSeconds + ".");
        byte[] signedInput = new byte[prefix.Length + artifact.PartData.Length];
        prefix.CopyTo(signedInput, 0);
        artifact.PartData.CopyTo(signedInput, prefix.Length);

        byte[] secret = sink.SecretBytesCopy();
        string signatureHex;
        try
        {
            signatureHex = Convert.ToHexStringLower(HMACSHA256.HashData(secret, signedInput));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }

        string digestBase64 = Convert.ToBase64String(Convert.FromHexString(artifact.PartSha256));

        using HttpRequestMessage request = new(HttpMethod.Post, sink.EndpointUri!);
        request.Content = new ByteArrayContent(artifact.PartData);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(artifact.ContentType);
        request.Content.Headers.ContentLength = artifact.PartData.Length;
        request.Headers.TryAddWithoutValidation("Idempotency-Key", exportId.ToString("D"));
        request.Headers.TryAddWithoutValidation("X-Nealytics-Export-Id", exportId.ToString("D"));
        request.Headers.TryAddWithoutValidation("X-Nealytics-Timestamp", unixSeconds);
        request.Headers.TryAddWithoutValidation("X-Nealytics-Signature-256", "sha256=" + signatureHex);
        request.Headers.TryAddWithoutValidation("Content-Digest", "sha-256=:" + digestBase64 + ":");
        foreach (KeyValuePair<string, string> pair in sink.Headers)
        {
            request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        }

        onBeforeCommit();

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(sink.Timeout);
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(request, deadline.Token);
            if (response.IsSuccessStatusCode)
            {
                return OutboundTransportOutcome.Complete();
            }
            int code = (int)response.StatusCode;
            if (code is >= 300 and < 400)
            {
                return OutboundTransportOutcome.Rejected(502, "webhook_redirect_rejected");
            }
            if (code is >= 400 and < 500)
            {
                return OutboundTransportOutcome.Rejected(502, "webhook_rejected");
            }
            return OutboundTransportOutcome.NeedsReconciliation("webhook_remote_uncertain");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return OutboundTransportOutcome.NeedsReconciliation("webhook_timeout");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return OutboundTransportOutcome.NeedsReconciliation("webhook_transport_uncertain");
        }
    }

    public void Dispose() => _http.Dispose();
}
