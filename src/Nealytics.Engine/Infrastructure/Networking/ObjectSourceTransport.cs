namespace Nealytics.Engine.Infrastructure.Networking;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Storage.Wal;

internal static class ObjectSourceTransport
{
    public static SocketsHttpHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        UseProxy = false,
        MaxConnectionsPerServer = 1,
        MaxResponseHeadersLength = 16,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
    };

    public static bool TryGetSingleHeader(HttpResponseMessage response, string name, out string? value)
    {
        value = null;
        if (!response.Headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            return true;
        }
        foreach (string entry in values)
        {
            if (value is not null)
            {
                return false;
            }
            value = entry;
        }
        return true;
    }

    public static bool SupportsIdentityEncoding(HttpContentHeaders headers)
    {
        foreach (string encoding in headers.ContentEncoding)
        {
            if (!encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    public static async Task<bool> ReadExactlyAsync(Stream body, WalRecordBuffer buffer, int count, CancellationToken cancellationToken)
    {
        while (buffer.WrittenMemory.Length < count)
        {
            int size = Math.Min(8_192, count - buffer.WrittenMemory.Length);
            int read = await body.ReadAsync(buffer.GetMemory(size)[..size], cancellationToken);
            if (read == 0)
            {
                return false;
            }
            buffer.Advance(read);
        }
        byte[] extra = new byte[1];
        return await body.ReadAsync(extra, cancellationToken) == 0;
    }
}
