namespace Nealytics.Engine.Tests.Unit;

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Xunit;

public sealed class SecurityAndBufferSurfaceClosureTests
{
    [Fact]
    public async Task JwksKeyCache_RefreshesKeysHandlesFailuresAndSurvivesPostDisposeWake()
    {
        using RSA rsa = RSA.Create(2048);
        RsaSecurityKey rsaKey = new(rsa) { KeyId = "k-a13" };
        JsonWebKey jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(rsaKey);
        string jwksJson = $$"""{"keys":[{"kty":"RSA","kid":"{{jwk.Kid}}","use":"sig","n":"{{jwk.N}}","e":"{{jwk.E}}"}]}""";

        int requests = 0;
        bool failFirst = true;
        TaskCompletionSource<bool> secondAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StubHttpHandler handler = new(req =>
        {
            int call = Interlocked.Increment(ref requests);
            if (failFirst && call == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            secondAttempt.TrySetResult(true);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jwksJson, Encoding.UTF8, "application/json"),
            };
        });

        HttpClient client = new(handler);
        JwksKeyCache cache = new(new Uri("https://keys.example.invalid/.well-known/jwks.json"), TimeSpan.FromHours(1), client, NullLogger.Instance);
        cache.Keys.Should().BeEmpty();

        await cache.StartAsync(CancellationToken.None);
        SpinWait.SpinUntil(() => Volatile.Read(ref requests) >= 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        cache.Keys.Should().BeEmpty();

        cache.RequestRefresh();
        (await Task.WhenAny(secondAttempt.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().Be(secondAttempt.Task);
        SpinWait.SpinUntil(() => cache.Keys.Count == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        cache.Keys[0].KeyId.Should().Be("k-a13");

        int countAfterSuccess = Volatile.Read(ref requests);
        cache.RequestRefresh();
        await Task.Delay(50);
        Volatile.Read(ref requests).Should().Be(countAfterSuccess);

        await cache.StopAsync(CancellationToken.None);
        cache.Dispose();
        Action postDispose = () => cache.RequestRefresh();
        postDispose.Should().NotThrow();
    }

    [Fact]
    public async Task LengthLimitedStream_EnforcesByteLimitAcrossSyncAndAsyncReadsAndRejectsUnsupportedOps()
    {
        byte[] data = Encoding.UTF8.GetBytes("0123456789");
        await using MemoryStream exactInner = new(data);
        await using LengthLimitedStream exact = new(exactInner, 10);

        exact.CanRead.Should().BeTrue();
        exact.CanSeek.Should().BeFalse();
        exact.CanWrite.Should().BeFalse();
        exact.Flush();

        Assert.Throws<NotSupportedException>(() => _ = exact.Length);
        Assert.Throws<NotSupportedException>(() => exact.Position = 0);
        Assert.Throws<NotSupportedException>(() => exact.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => exact.SetLength(0));
        Assert.Throws<NotSupportedException>(() => exact.Write(data, 0, 1));

        byte[] buf = new byte[4];
        exact.Read(buf, 0, 4).Should().Be(4);
        exact.Position.Should().Be(4);
        (await exact.ReadAsync(buf.AsMemory(0, 3))).Should().Be(3);
        exact.Position.Should().Be(7);
        (await exact.ReadAsync(buf, 0, 3, CancellationToken.None)).Should().Be(3);
        exact.Position.Should().Be(10);
        (await exact.ReadAsync(buf.AsMemory(0, 1))).Should().Be(0);

        await using MemoryStream overInner = new(data);
        await using LengthLimitedStream over = new(overInner, 9);
        BadHttpRequestException ex = await Assert.ThrowsAsync<BadHttpRequestException>(() =>
            over.ReadAsync(new byte[10], 0, 10, CancellationToken.None));
        ex.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [Fact]
    public void TelemetryColumnBuffers_DoubleDispose_IsIdempotent()
    {
        IOptions<TelemetryEngineOptions> opts = Options.Create(new TelemetryEngineOptions());
        DimensionRegistry dimensions = new(opts);
        MeasureRegistry measures = new(opts, dimensions);
        TelemetryColumnLayout layout = new(dimensions, measures);
        TelemetryColumnBuffers buffers = new(4, layout);
        buffers.Dispose();
        buffers.Dispose();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
