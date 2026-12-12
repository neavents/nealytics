namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

public sealed class AnalyticsQueryGovernanceMiddleware
{
    private const string BusyBody =
        "{\"type\":\"query_concurrency_exceeded\",\"title\":\"Concurrent analytics query limit exceeded for project or tenant.\",\"status\":429}";

    private const string BudgetBody =
        "{\"type\":\"query_budget_exceeded\",\"title\":\"Query exceeded configured row or byte scan budget.\",\"status\":422}";

    private static readonly PathString AnalyticsPrefix = new("/api/v1/analytics");
    private static readonly PathString SchemaPath = new("/api/v1/analytics/schema");
    private static readonly PathString PlanPath = new("/api/v1/analytics/plan");

    private readonly RequestDelegate _next;
    private readonly TenantQueryGate _gate;
    private readonly AnalyticsResultCache _cache;
    private readonly string _readScopeClaim;

    public AnalyticsQueryGovernanceMiddleware(
        RequestDelegate next,
        TenantQueryGate gate,
        AnalyticsResultCache cache,
        IOptions<TelemetryEngineOptions> options)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        _next = next;
        _gate = gate;
        _cache = cache;
        _readScopeClaim = options.Value.ReadScopeClaim;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!IsAnalyticsRead(context))
        {
            await _next(context);
            return;
        }
        string projectKey = BoundProjectKey(context.User.FindFirst(ReadClaims.ProjectClaim)?.Value);
        string? tenantKey = ResolveTenantGateKey(context.User, context.Request.Query[ReadClaims.TenantParameter].ToString());
        if (!_gate.TryEnter(projectKey, tenantKey, out TenantQueryGate.Lease lease))
        {
            await WriteProblemAsync(context, StatusCodes.Status429TooManyRequests, BusyBody, "1");
            return;
        }
        using (lease)
        {
            try
            {
                await ExecuteWithGovernanceAsync(context, projectKey);
            }
            catch (Exception exception) when (!context.Response.HasStarted
                                              && !context.RequestAborted.IsCancellationRequested
                                              && ClickHouseQueryBudgetFault.IsBudgetExceeded(exception))
            {
                await WriteProblemAsync(context, StatusCodes.Status422UnprocessableEntity, BudgetBody, null);
            }
        }
    }

    private async Task ExecuteWithGovernanceAsync(HttpContext context, string projectKey)
    {
        if (!_cache.Enabled || !IsCacheableEndpoint(context))
        {
            await _next(context);
            return;
        }
        if (ClientBypassesCache(context.Request))
        {
            context.Response.Headers["X-Nealytics-Cache"] = "BYPASS";
            await _next(context);
            return;
        }
        AnalyticsResultCache.CacheKey cacheKey = BuildCacheKey(context, projectKey, _readScopeClaim);
        if (_cache.TryGet(cacheKey, out ReadOnlyMemory<byte> cachedPayload, out string cachedContentType))
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = cachedContentType;
            context.Response.Headers["X-Nealytics-Cache"] = "HIT";
            await context.Response.Body.WriteAsync(cachedPayload, context.RequestAborted);
            return;
        }
        Stream originalBody = context.Response.Body;
        using BoundedResponseCaptureStream capture = new(originalBody, _cache.MaxEntryBytes, context.Response.Headers);
        context.Response.Body = capture;
        try
        {
            await _next(context);
            await capture.CommitAsync(
                context.Response.StatusCode == StatusCodes.Status200OK,
                payload => _cache.Store(
                    cacheKey,
                    projectKey,
                    payload,
                    context.Response.ContentType ?? "application/json; charset=utf-8"),
                context.RequestAborted);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    internal static AnalyticsResultCache.CacheKey BuildCacheKey(
        HttpContext context, AnalyticsResultCache cache, string projectKey, string readScopeClaim) =>
        BuildCacheKeyCore(context, cache, projectKey, readScopeClaim);

    private AnalyticsResultCache.CacheKey BuildCacheKey(HttpContext context, string projectKey, string readScopeClaim) =>
        BuildCacheKeyCore(context, _cache, projectKey, readScopeClaim);

    private static AnalyticsResultCache.CacheKey BuildCacheKeyCore(
        HttpContext context, AnalyticsResultCache cache, string projectKey, string readScopeClaim)
    {
        string? tenantClaim = context.User.FindFirst(ReadClaims.TenantClaim)?.Value;
        string? tenantSetClaim = context.User.FindFirst(ReadClaims.TenantSetClaim)?.Value;
        string? requestedTenant = context.Request.Query[ReadClaims.TenantParameter].ToString();
        string[] readScopes = ExtractReadScopes(context.User, readScopeClaim);
        List<KeyValuePair<string, string[]>> sortedParams = new(context.Request.Query.Count);
        foreach (KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> pair in context.Request.Query)
        {
            string[] values = new string[pair.Value.Count];
            for (int index = 0; index < values.Length; index++)
            {
                values[index] = pair.Value[index]!;
            }
            sortedParams.Add(new KeyValuePair<string, string[]>(pair.Key, values));
        }
        sortedParams.Add(new KeyValuePair<string, string[]>(
            "\u0000accept_format",
            [AnalyticsOutputNegotiation.CacheToken(context.Request)]));
        sortedParams.Sort(static (left, right) => string.CompareOrdinal(left.Key, right.Key));
        return cache.ComputeKey(
            projectKey,
            tenantClaim,
            tenantSetClaim,
            requestedTenant,
            readScopes,
            context.Request.Path.Value!,
            sortedParams);
    }

    private static string[] ExtractReadScopes(ClaimsPrincipal user, string readScopeClaim)
    {
        if (string.IsNullOrEmpty(readScopeClaim))
        {
            return Array.Empty<string>();
        }
        List<string> scopes = [];
        foreach (Claim claim in user.FindAll(readScopeClaim))
        {
            foreach (string token in claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                scopes.Add(token);
            }
        }
        scopes.Sort(StringComparer.Ordinal);
        return scopes.ToArray();
    }

    private static bool IsAnalyticsRead(HttpContext context) =>
        context.Request.Path.StartsWithSegments(AnalyticsPrefix, StringComparison.OrdinalIgnoreCase)
        && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method));

    internal static bool IsCacheableEndpoint(HttpContext context) =>
        HttpMethods.IsGet(context.Request.Method)
        && !context.Request.Path.Equals(SchemaPath, StringComparison.OrdinalIgnoreCase)
        && !context.Request.Path.Equals(PlanPath, StringComparison.OrdinalIgnoreCase)
        && !(context.Request.Path.Value?.EndsWith("/explain", StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool ClientBypassesCache(HttpRequest request)
    {
        string header = request.Headers.CacheControl.ToString();
        return header.Contains("no-cache", StringComparison.OrdinalIgnoreCase)
            || header.Contains("no-store", StringComparison.OrdinalIgnoreCase);
    }

    private static string BoundProjectKey(string? projectId) =>
        string.IsNullOrWhiteSpace(projectId) || projectId.Length > ReadClaims.MaxFieldLength
            ? "default"
            : projectId;

    private static string? ResolveTenantGateKey(ClaimsPrincipal user, string requestedTenant)
    {
        string? tenantId = user.FindFirst(ReadClaims.TenantClaim)?.Value;
        if (!string.IsNullOrEmpty(tenantId) && tenantId.Length <= ReadClaims.MaxFieldLength)
        {
            return tenantId;
        }
        if (!string.IsNullOrEmpty(requestedTenant) && requestedTenant.Length <= ReadClaims.MaxFieldLength)
        {
            return requestedTenant;
        }
        string? tenantSet = user.FindFirst(ReadClaims.TenantSetClaim)?.Value;
        if (!string.IsNullOrEmpty(tenantSet) && tenantSet.Length <= ReadClaims.MaxFieldLength + 64)
        {
            return tenantSet;
        }
        return null;
    }

    private static async Task WriteProblemAsync(HttpContext context, int statusCode, string body, string? retryAfter)
    {
        context.Response.StatusCode = statusCode;
        if (retryAfter is not null)
        {
            context.Response.Headers.RetryAfter = retryAfter;
        }
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsync(body, Encoding.UTF8);
    }

    internal sealed class BoundedResponseCaptureStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _maxCaptureBytes;
        private readonly IHeaderDictionary _headers;
        private byte[]? _buffer;
        private int _written;
        private bool _overflowed;
        private bool _committed;

        public BoundedResponseCaptureStream(Stream inner, int maxCaptureBytes, IHeaderDictionary headers)
        {
            _inner = inner;
            _maxCaptureBytes = maxCaptureBytes;
            _headers = headers;
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Min(maxCaptureBytes, 16_384));
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position
        {
            get => _written;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _overflowed ? _inner.FlushAsync(cancellationToken) : Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_overflowed)
            {
                _inner.Write(buffer);
                return;
            }
            if (_written + buffer.Length <= _maxCaptureBytes)
            {
                AppendToBuffer(buffer);
                return;
            }
            TransitionToPassthroughSync(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_overflowed)
            {
                await _inner.WriteAsync(buffer, cancellationToken);
                return;
            }
            if (_written + buffer.Length <= _maxCaptureBytes)
            {
                AppendToBuffer(buffer.Span);
                return;
            }
            await TransitionToPassthroughAsync(buffer, cancellationToken);
        }

        public async Task CommitAsync(bool cacheableStatus, Action<byte[]> store, CancellationToken cancellationToken)
        {
            if (_committed || _overflowed)
            {
                return;
            }
            _committed = true;
            if (_written == 0)
            {
                return;
            }
            if (cacheableStatus)
            {
                _headers["X-Nealytics-Cache"] = "MISS";
                byte[] copy = new byte[_written];
                Buffer.BlockCopy(_buffer!, 0, copy, 0, _written);
                store(copy);
            }
            await _inner.WriteAsync(_buffer.AsMemory(0, _written), cancellationToken);
        }

        private void AppendToBuffer(ReadOnlySpan<byte> source)
        {
            int required = _written + source.Length;
            if (required > _buffer!.Length)
            {
                int nextSize = Math.Min(_maxCaptureBytes, Math.Max(_buffer.Length * 2, required));
                byte[] bigger = ArrayPool<byte>.Shared.Rent(nextSize);
                Buffer.BlockCopy(_buffer, 0, bigger, 0, _written);
                ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
                _buffer = bigger;
            }
            source.CopyTo(_buffer.AsSpan(_written));
            _written = required;
        }

        private void TransitionToPassthroughSync(ReadOnlySpan<byte> tail)
        {
            _overflowed = true;
            _headers["X-Nealytics-Cache"] = "BYPASS";
            if (_written > 0)
            {
                _inner.Write(_buffer!, 0, _written);
                _written = 0;
            }
            ReleaseBuffer();
            _inner.Write(tail);
        }

        private async ValueTask TransitionToPassthroughAsync(ReadOnlyMemory<byte> tail, CancellationToken cancellationToken)
        {
            _overflowed = true;
            _headers["X-Nealytics-Cache"] = "BYPASS";
            if (_written > 0)
            {
                await _inner.WriteAsync(_buffer.AsMemory(0, _written), cancellationToken);
                _written = 0;
            }
            ReleaseBuffer();
            await _inner.WriteAsync(tail, cancellationToken);
        }

        private void ReleaseBuffer()
        {
            byte[]? rented = Interlocked.Exchange(ref _buffer, null);
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }

        protected override void Dispose(bool disposing)
        {
            ReleaseBuffer();
            base.Dispose(disposing);
        }
    }
}
