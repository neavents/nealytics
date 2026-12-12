namespace Nealytics.Engine.Infrastructure.Networking;

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RequestDecompression;

internal sealed class MalformedCompressedBodyException(InvalidDataException inner)
    : BadHttpRequestException("Malformed compressed request body.", StatusCodes.Status400BadRequest, inner);

internal static class GuardedRequestDecompression
{
    internal static void WrapProviders(RequestDecompressionOptions options)
    {
        string[] keys = options.DecompressionProviders.Keys.ToArray();
        for (int index = 0; index < keys.Length; index++)
        {
            string key = keys[index];
            IDecompressionProvider provider = options.DecompressionProviders[key];
            if (provider is not GuardedDecompressionProvider)
            {
                options.DecompressionProviders[key] = new GuardedDecompressionProvider(provider);
            }
        }
    }

    private sealed class GuardedDecompressionProvider(IDecompressionProvider inner) : IDecompressionProvider
    {
        public Stream GetDecompressionStream(Stream stream) =>
            new GuardedDecompressionStream(inner.GetDecompressionStream(stream));
    }

    private sealed class GuardedDecompressionStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch (InvalidDataException exception)
            {
                throw CreateBadRequest(exception);
            }
        }

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return inner.Read(buffer);
            }
            catch (InvalidDataException exception)
            {
                throw CreateBadRequest(exception);
            }
        }

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            try
            {
                return await inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException exception)
            {
                throw CreateBadRequest(exception);
            }
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException exception)
            {
                throw CreateBadRequest(exception);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();

        private static BadHttpRequestException CreateBadRequest(InvalidDataException exception) =>
            new MalformedCompressedBodyException(exception);
    }
}
