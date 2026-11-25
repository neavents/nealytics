namespace Nealytics.Engine.Features.HttpImport;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Cryptography;
using Nealytics.Engine.Infrastructure.Configuration;

internal sealed class HttpSources : IDisposable
{
    private static readonly FrozenSet<string> ReservedHeaders = new[]
    {
        "host", "range", "accept-encoding", "connection", "keep-alive", "upgrade", "trailer",
        "transfer-encoding", "te", "expect"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly FrozenDictionary<string, HttpSource> _sources;

    public HttpSources(TelemetryEngineOptions options, ProjectCatalog projects)
        : this(options, projects, DecodeNewKey)
    {
    }

    internal HttpSources(TelemetryEngineOptions options, ProjectCatalog projects, Func<string?, byte[]> decodeKey)
    {
        if (options.HttpSources is null
            || options.HttpSources.Count > 32
            || (options.HttpSources.Count != 0
                && (!options.EnableImportJobs || (!options.EnableNdjsonImport && !options.EnableCsvImport && !options.EnableParquetImport))))
        {
            throw new InvalidOperationException("HTTP accepts at most 32 sources and requires NDJSON import jobs.");
        }

        Dictionary<string, HttpSource> sources = new(StringComparer.Ordinal);
        try
        {
            foreach (HttpSourceOptions declaration in options.HttpSources)
            {
                HttpSource compiled = CompileSource(declaration, sources, projects, options, decodeKey);
                sources.Add(compiled.Name, compiled);
            }
            _sources = sources.ToFrozenDictionary(StringComparer.Ordinal);
        }
        catch
        {
            foreach (HttpSource source in sources.Values)
            {
                source.Dispose();
            }
            throw;
        }
    }

    public int Count => _sources.Count;

    public HttpSource? Find(string name, string project) =>
        _sources.TryGetValue(name, out HttpSource? source) && source.ProjectId == project ? source : null;

    private static HttpSource CompileSource(
        HttpSourceOptions? declaration,
        Dictionary<string, HttpSource> existing,
        ProjectCatalog projects,
        TelemetryEngineOptions options,
        Func<string?, byte[]> decodeKey)
    {
        if (declaration is null
            || !IsValidSourceName(declaration.Name)
            || existing.ContainsKey(declaration.Name)
            || !IsValidProjectId(declaration.ProjectId, projects)
            || !IsSupportedFormat(declaration.Format, declaration.ProjectId, options)
            || !IsSupportedCompression(declaration.Compression, declaration.Format))
        {
            throw InvalidDeclaration();
        }

        Uri url = ParseEndpointUrl(declaration.Url, declaration.AllowInsecureHttp);

        if (declaration.MaxObjectBytes < 1 || declaration.RequestTimeoutSeconds is < 1 or > 120)
        {
            throw InvalidDeclaration();
        }

        FrozenDictionary<string, string> headers = CompileValidatedHeaders(declaration.Headers);
        byte[] key = decodeKey(declaration.IdentityKey);
        return new HttpSource(
            declaration.Name,
            declaration.ProjectId,
            url,
            headers,
            key,
            declaration.MaxObjectBytes,
            TimeSpan.FromSeconds(declaration.RequestTimeoutSeconds),
            declaration.Format,
            declaration.Compression);
    }

    private static bool IsSupportedFormat(string? format, string projectId, TelemetryEngineOptions options) =>
        (format == "ndjson" && options.EnableNdjsonImport)
        || (format == "csv" && options.EnableCsvImport && options.CsvSourceMappings.ContainsKey(projectId))
        || (format == "parquet" && options.EnableParquetImport && options.ParquetSourceMappings.ContainsKey(projectId));

    private static bool IsSupportedCompression(string? compression, string? format) =>
        compression is "none" or "gzip" or "zstd"
        && (format != "parquet" || compression == "none");

    private static bool IsValidSourceName(string? value) =>
        value is not null
        && value.Length is > 0 and <= 64
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool IsValidProjectId(string? projectId, ProjectCatalog projects) =>
        !string.IsNullOrWhiteSpace(projectId)
        && projectId.Length <= 256
        && projects.Resolve(projectId) is not null;

    private static Uri ParseEndpointUrl(string? rawUrl, bool allowInsecureHttp)
    {
        if (!TryCreateBoundedUri(rawUrl, out Uri? url))
        {
            throw InvalidDeclaration();
        }

        bool allowedScheme = url.Scheme == "https" || (url.Scheme == "http" && allowInsecureHttp);
        if (!allowedScheme || url.UserInfo.Length != 0 || url.Fragment.Length != 0)
        {
            throw InvalidDeclaration();
        }

        return url;
    }

    private static bool TryCreateBoundedUri(string? rawUrl, [NotNullWhen(true)] out Uri? url)
    {
        url = null;
        if (rawUrl is null || rawUrl.Length > 16_384)
        {
            return false;
        }
        return Uri.TryCreate(rawUrl, UriKind.Absolute, out url) && url.AbsoluteUri.Length <= 16_384;
    }

    private static FrozenDictionary<string, string> CompileValidatedHeaders(Dictionary<string, string>? declarations)
    {
        if (declarations is null || declarations.Count > 32)
        {
            throw InvalidDeclaration();
        }

        Dictionary<string, string> headers = new(StringComparer.Ordinal);
        int aggregateBytes = 0;
        foreach (KeyValuePair<string, string> header in declarations)
        {
            string normalizedName = header.Key.ToLowerInvariant();
            string value = header.Value;

            if (!IsValidHeaderName(header.Key, normalizedName)
                || !IsValidHeaderValue(value)
                || !headers.TryAdd(normalizedName, value))
            {
                throw InvalidDeclaration();
            }

            aggregateBytes += normalizedName.Length + value.Length;
            if (aggregateBytes > 16_384)
            {
                throw InvalidDeclaration();
            }
        }
        return headers.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static bool IsValidHeaderName(string originalName, string normalizedName)
    {
        if (normalizedName.Length is < 1 or > 128)
        {
            return false;
        }
        if (!originalName.All(IsHttpTokenCharacter))
        {
            return false;
        }
        if (ReservedHeaders.Contains(normalizedName)
            || normalizedName.StartsWith("if-", StringComparison.Ordinal)
            || normalizedName.StartsWith("content-", StringComparison.Ordinal)
            || normalizedName.StartsWith("proxy-", StringComparison.Ordinal))
        {
            return false;
        }
        return true;
    }

    private static bool IsHttpTokenCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character)
        || character is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    private static bool IsValidHeaderValue(string? value) =>
        value is not null
        && value.Length <= 4_096
        && value.All(character => character is >= ' ' and <= '~');

    private static byte[] DecodeNewKey(string? encoded) => DecodeOwnedKey(encoded, new byte[32]);

    internal static byte[] DecodeOwnedKey(string? encoded, byte[] key)
    {
        if (!TryDecodeKey(encoded, key))
        {
            CryptographicOperations.ZeroMemory(key);
            throw InvalidDeclaration();
        }
        return key;
    }

    private static bool TryDecodeKey(string? encoded, byte[] key)
    {
        if (encoded is null || encoded.Length != 44)
        {
            return false;
        }
        return Convert.TryFromBase64String(encoded, key, out int bytes) && bytes == 32;
    }

    private static InvalidOperationException InvalidDeclaration() =>
        new("HTTP source settings are invalid or conflict with a declared source.");

    public void Dispose()
    {
        foreach (HttpSource source in _sources.Values)
        {
            source.Dispose();
        }
    }
}
