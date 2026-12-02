namespace Nealytics.Engine.Features.S3Import;

using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Features.ImportJobs;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Infrastructure.Networking;
using Nealytics.Engine.Infrastructure.Storage.Wal;

internal sealed class S3ObjectClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly ImportJobLimits _limits;
    private readonly NdjsonImportLimits _input;
    private readonly Func<DateTimeOffset> _now;
    private readonly ArrayPool<byte> _pool;

    public S3ObjectClient(ImportJobLimits limits, NdjsonImportLimits input)
        : this(limits, input, CreateHandler())
    {
    }

    internal S3ObjectClient(ImportJobLimits limits, NdjsonImportLimits input, HttpMessageHandler handler,
        Func<DateTimeOffset>? now = null, ArrayPool<byte>? pool = null)
    {
        _limits = limits;
        _input = input;
        _http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _pool = pool ?? ArrayPool<byte>.Shared;
    }

    internal static SocketsHttpHandler CreateHandler() => ObjectSourceTransport.CreateHandler();

    public Task<S3ObjectSnapshot> InspectAsync(S3Source source, S3ObjectRequest descriptor, CancellationToken cancellationToken)
    {
        if (!S3Sources.Key(source, descriptor.Key) || !S3Sources.Version(descriptor.VersionId))
        {
            throw new S3ImportException(400, "invalid_object_request");
        }
        HttpRequestMessage request = new(HttpMethod.Head, S3ObjectAddress.Create(source, descriptor.Key, descriptor.VersionId));
        return FetchAsync(source, request, (response, _) =>
        {
            RequireStatus(response, HttpStatusCode.OK);
            string? tag = Header(response, "ETag");
            string? version = Header(response, "x-amz-version-id");
            long? bytes = response.Content.Headers.ContentLength;
            RequireEncoding(response);
            if (!S3ObjectSnapshot.IsETag(tag) || !S3Sources.Version(version) || bytes is null or < 0)
            {
                throw new S3ImportException(502, "source_protocol_error");
            }
            if (bytes > source.MaxObjectBytes)
            {
                throw new S3ImportException(413, "source_too_large");
            }
            if (descriptor.VersionId is not null && descriptor.VersionId != version)
            {
                throw new S3ImportException(409, "source_changed");
            }
            return Task.FromResult(new S3ObjectSnapshot(descriptor.Key, version, tag!, bytes.Value,
                S3ObjectSnapshot.Identity(source, descriptor.Key, version, tag!, bytes.Value)));
        }, cancellationToken);
    }

    public Task<ListedObjectsPage> ListObjectsAsync(
        S3Source source,
        string? continuationToken,
        string? startAfter,
        CancellationToken cancellationToken)
    {
        HttpRequestMessage request = new(
            HttpMethod.Get,
            S3ObjectAddress.CreateList(source, source.AutoSyncMaxObjectsPerPoll, continuationToken, startAfter));
        return FetchAsync(source, request, async (response, token) =>
        {
            RequireStatus(response, HttpStatusCode.OK);
            RequireEncoding(response);
            try
            {
                Stream body = await response.Content.ReadAsStreamAsync(token);
                return await ListObjectsXmlParser.ParseAsync(body, token);
            }
            catch (InvalidDataException)
            {
                throw new S3ImportException(502, "source_protocol_error");
            }
        }, cancellationToken);
    }

    public async Task<ObjectSourceChunk> ReadChunkAsync(S3Source source, S3ObjectSnapshot snapshot, long offset,
        int? exactLength, CancellationToken cancellationToken)
    {
        ValidateChunkRequest(source, snapshot, offset, exactLength);
        int count = exactLength ?? (int)Math.Min(_limits.ChunkBytes, snapshot.Bytes - offset);
        HttpRequestMessage request = CreateChunkRequest(source, snapshot, offset, count);
        WalRecordBuffer buffer = new WalRecordBuffer(_limits.ChunkBytes, _pool);
        try
        {
            int length = await FetchAsync(source, request, async (response, token) =>
            {
                RequireStatus(response, count == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent);
                RequireRepresentation(response, snapshot);
                if (response.Content.Headers.ContentLength != count)
                {
                    throw new S3ImportException(502, "source_protocol_error");
                }
                if (count == 0)
                {
                    return 0;
                }
                RequireValidContentRange(response.Content.Headers.ContentRange, offset, count, snapshot.Bytes);
                Stream body = await response.Content.ReadAsStreamAsync(token);
                if (!await ObjectSourceTransport.ReadExactlyAsync(body, buffer, count, token))
                {
                    throw new S3ImportException(502, "source_protocol_error");
                }
                int framed = exactLength ?? FrameChunk(source.Format, buffer.WrittenMemory.Span,
                    offset == 0, offset + count == snapshot.Bytes);
                if (framed == 0)
                {
                    throw new S3ImportException(413, "source_record_too_large");
                }
                return framed;
            }, cancellationToken);
            return new ObjectSourceChunk(buffer, length);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    public async Task<byte[]> ReadRangeBytesAsync(
        S3Source source,
        S3ObjectSnapshot snapshot,
        long offset,
        int count,
        CancellationToken cancellationToken)
    {
        if (!snapshot.IsValid(source) || offset < 0 || count <= 0 || offset + count > snapshot.Bytes)
        {
            throw new S3ImportException(400, "invalid_object_request");
        }
        HttpRequestMessage request = CreateChunkRequest(source, snapshot, offset, count);
        return await FetchAsync(source, request, async (response, token) =>
        {
            RequireStatus(response, HttpStatusCode.PartialContent);
            RequireRepresentation(response, snapshot);
            if (response.Content.Headers.ContentLength != count)
            {
                throw new S3ImportException(502, "source_protocol_error");
            }
            RequireValidContentRange(response.Content.Headers.ContentRange, offset, count, snapshot.Bytes);
            byte[] result = new byte[count];
            int total = 0;
            Stream body = await response.Content.ReadAsStreamAsync(token);
            while (total < count)
            {
                int read = await body.ReadAsync(result.AsMemory(total, count - total), token);
                if (read == 0)
                {
                    throw new S3ImportException(502, "source_protocol_error");
                }
                total += read;
            }
            return result;
        }, cancellationToken);
    }

    private int FrameChunk(string format, ReadOnlySpan<byte> bytes, bool includeHeaderRow, bool final) =>
        format == "csv"
            ? CsvChunkBoundary.Length(bytes, final, includeHeaderRow, _input.LineBytes, _input.Records)
            : NdjsonChunkBoundary.Length(bytes, final, _input.Records);

    private void ValidateChunkRequest(S3Source source, S3ObjectSnapshot snapshot, long offset, int? exactLength)
    {
        if (!snapshot.IsValid(source) || offset < 0 || offset > snapshot.Bytes)
        {
            throw new S3ImportException(400, "invalid_object_request");
        }
        if (offset == snapshot.Bytes && snapshot.Bytes != 0)
        {
            throw new S3ImportException(400, "invalid_object_request");
        }
        if (exactLength is int requested)
        {
            if (requested < 0 || requested > _limits.ChunkBytes || requested > snapshot.Bytes - offset)
            {
                throw new S3ImportException(400, "invalid_object_request");
            }
            if (requested == 0 && snapshot.Bytes != 0)
            {
                throw new S3ImportException(400, "invalid_object_request");
            }
        }
    }

    private static HttpRequestMessage CreateChunkRequest(S3Source source, S3ObjectSnapshot snapshot, long offset, int count)
    {
        HttpRequestMessage request = new HttpRequestMessage(count == 0 ? HttpMethod.Head : HttpMethod.Get,
            S3ObjectAddress.Create(source, snapshot.Key, snapshot.VersionId));
        request.Headers.IfMatch.Add(new EntityTagHeaderValue(snapshot.ETag));
        if (count != 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
        }
        return request;
    }

    private static void RequireValidContentRange(ContentRangeHeaderValue? range, long offset, int count, long totalBytes)
    {
        if (range is null || range.Unit != "bytes")
        {
            throw new S3ImportException(502, "source_protocol_error");
        }
        if (range.From != offset || range.To != offset + count - 1 || range.Length != totalBytes)
        {
            throw new S3ImportException(502, "source_protocol_error");
        }
    }

    private async Task<T> FetchAsync<T>(S3Source source, HttpRequestMessage request,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        using (request)
        using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(source.Timeout);
            try
            {
                S3RequestSigner.Sign(request, source, _now());
                using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                return await read(response, deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new S3ImportException(504, "source_timeout");
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                throw new S3ImportException(502, "source_unavailable");
            }
        }
    }

    private static void RequireRepresentation(HttpResponseMessage response, S3ObjectSnapshot snapshot)
    {
        RequireEncoding(response);
        if (Header(response, "ETag") != snapshot.ETag || Header(response, "x-amz-version-id") != snapshot.VersionId)
        {
            throw new S3ImportException(409, "source_changed");
        }
    }

    private static void RequireEncoding(HttpResponseMessage response)
    {
        if (!ObjectSourceTransport.SupportsIdentityEncoding(response.Content.Headers))
        {
            throw new S3ImportException(415, "source_encoding_unsupported");
        }
    }

    private static string? Header(HttpResponseMessage response, string name)
    {
        if (!ObjectSourceTransport.TryGetSingleHeader(response, name, out string? value))
        {
            throw new S3ImportException(502, "source_protocol_error");
        }
        return value;
    }

    private static void RequireStatus(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode == expected)
        {
            return;
        }
        throw response.StatusCode switch
        {
            HttpStatusCode.NotFound => new S3ImportException(404, "source_object_not_found"),
            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => new S3ImportException(502, "source_access_denied"),
            HttpStatusCode.PreconditionFailed or HttpStatusCode.RequestedRangeNotSatisfiable => new S3ImportException(409, "source_changed"),
            >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => new S3ImportException(502, "source_protocol_error"),
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => new S3ImportException(502, "source_redirect_refused"),
            _ => new S3ImportException(502, "source_unavailable")
        };
    }

    public void Dispose() => _http.Dispose();
}
