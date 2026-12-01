namespace Nealytics.Engine.Infrastructure.Networking;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

internal static class AzureSharedKeySigner
{
    public const string ServiceVersion = "2023-11-03";

    public static void Sign(
        HttpRequestMessage request,
        string accountName,
        byte[] accountKey,
        DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(accountKey);
        string rfcDate = timestamp.UtcDateTime.ToString("R", CultureInfo.InvariantCulture);
        request.Headers.Remove("x-ms-date");
        request.Headers.Add("x-ms-date", rfcDate);
        request.Headers.Remove("x-ms-version");
        request.Headers.Add("x-ms-version", ServiceVersion);

        long? contentLength = request.Content?.Headers.ContentLength;
        string contentLengthHeader = contentLength is > 0
            ? contentLength.Value.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        string contentType = request.Content?.Headers.ContentType?.ToString() ?? string.Empty;
        string contentEncoding = SingleContentHeader(request, "Content-Encoding");
        string contentLanguage = SingleContentHeader(request, "Content-Language");
        string contentMd5 = SingleContentHeader(request, "Content-MD5");
        string ifMatch = SingleRequestHeader(request, "If-Match");
        string ifNoneMatch = SingleRequestHeader(request, "If-None-Match");

        StringBuilder canonicalHeaders = new();
        SortedDictionary<string, string> msHeaders = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            string lower = header.Key.ToLowerInvariant();
            if (lower.StartsWith("x-ms-", StringComparison.Ordinal))
            {
                msHeaders[lower] = string.Join(',', header.Value).Trim();
            }
        }
        foreach (KeyValuePair<string, string> pair in msHeaders)
        {
            canonicalHeaders.Append(pair.Key).Append(':').Append(pair.Value).Append('\n');
        }

        Uri address = request.RequestUri!;
        StringBuilder canonicalResource = new();
        canonicalResource.Append('/').Append(accountName).Append(address.AbsolutePath);
        string query = address.Query.TrimStart('?');
        if (query.Length != 0)
        {
            SortedDictionary<string, List<string>> parameters = new(StringComparer.Ordinal);
            foreach (string segment in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = segment.IndexOf('=');
                string key = (eq >= 0 ? segment[..eq] : segment).ToLowerInvariant();
                string value = eq >= 0 ? Uri.UnescapeDataString(segment[(eq + 1)..]) : string.Empty;
                if (!parameters.TryGetValue(key, out List<string>? values))
                {
                    values = [];
                    parameters[key] = values;
                }
                values.Add(value);
            }
            foreach (KeyValuePair<string, List<string>> param in parameters)
            {
                param.Value.Sort(StringComparer.Ordinal);
                canonicalResource.Append('\n').Append(param.Key).Append(':').Append(string.Join(',', param.Value));
            }
        }

        string stringToSign = request.Method.Method + "\n"
            + contentEncoding + "\n"
            + contentLanguage + "\n"
            + contentLengthHeader + "\n"
            + contentMd5 + "\n"
            + contentType + "\n"
            + "\n"
            + "\n"
            + ifMatch + "\n"
            + ifNoneMatch + "\n"
            + "\n"
            + "\n"
            + canonicalHeaders
            + canonicalResource;

        byte[] signatureBytes = HMACSHA256.HashData(accountKey, Encoding.UTF8.GetBytes(stringToSign));
        string signature = Convert.ToBase64String(signatureBytes);
        request.Headers.TryAddWithoutValidation("Authorization", "SharedKey " + accountName + ":" + signature);
    }

    private static string SingleRequestHeader(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out IEnumerable<string>? values)
            ? string.Join(',', values)
            : string.Empty;

    private static string SingleContentHeader(HttpRequestMessage request, string name) =>
        request.Content is not null && request.Content.Headers.TryGetValues(name, out IEnumerable<string>? values)
            ? string.Join(',', values)
            : string.Empty;
}
