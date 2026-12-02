namespace Nealytics.Engine.Features.GcsImport;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Nealytics.Engine.Infrastructure.Configuration;

internal sealed class GcsSources : IDisposable
{
    private static readonly Encoding StrictUtf8 = Encoding.GetEncoding(
        Encoding.UTF8.CodePage,
        EncoderFallback.ExceptionFallback,
        DecoderFallback.ExceptionFallback);

    private readonly FrozenDictionary<string, GcsSource> _sources;

    public GcsSources(TelemetryEngineOptions options, ProjectCatalog projects)
        : this(options, projects, DecodeNewKey)
    {
    }

    internal GcsSources(TelemetryEngineOptions options, ProjectCatalog projects, Func<string?, byte[]> decodeKey)
    {
        if (options.GcsSources is null
            || options.GcsSources.Count > 32
            || (options.GcsSources.Count != 0
                && (!options.EnableImportJobs || (!options.EnableNdjsonImport && !options.EnableCsvImport && !options.EnableParquetImport))))
        {
            throw new InvalidOperationException("GCS accepts at most 32 sources and requires NDJSON import jobs.");
        }

        Dictionary<string, GcsSource> sources = new(StringComparer.Ordinal);
        try
        {
            foreach (GcsSourceOptions declaration in options.GcsSources)
            {
                GcsSource compiled = CompileSource(declaration, sources, projects, options, decodeKey);
                sources.Add(compiled.Name, compiled);
            }
            _sources = sources.ToFrozenDictionary(StringComparer.Ordinal);
        }
        catch
        {
            foreach (GcsSource source in sources.Values)
            {
                source.Dispose();
            }
            throw;
        }
    }

    public int Count => _sources.Count;

    public GcsSource? Find(string name, string project) =>
        _sources.TryGetValue(name, out GcsSource? source) && source.ProjectId == project ? source : null;

    public IEnumerable<GcsSource> All => _sources.Values;

    internal static bool Key(GcsSource source, string? key) =>
        key is not null
        && key.Length != 0
        && FitsSingleLineUtf8Limit(key)
        && key is not "." and not ".."
        && !key.StartsWith(".well-known/acme-challenge/", StringComparison.Ordinal)
        && key.StartsWith(source.Prefix, StringComparison.Ordinal);

    private static GcsSource CompileSource(
        GcsSourceOptions? declaration,
        Dictionary<string, GcsSource> existing,
        ProjectCatalog projects,
        TelemetryEngineOptions options,
        Func<string?, byte[]> decodeKey)
    {
        if (declaration is null
            || !IsValidIdentifierToken(declaration.Name, 64)
            || existing.ContainsKey(declaration.Name)
            || !IsValidProjectId(declaration.ProjectId, projects)
            || !IsSupportedFormat(declaration.Format, declaration.ProjectId, options)
            || !IsSupportedCompression(declaration.Compression, declaration.Format))
        {
            throw InvalidDeclaration();
        }

        Uri endpoint = ParseEndpointUri(declaration.Endpoint, declaration.AllowInsecureHttp);

        if (!IsValidBucketName(declaration.Bucket)
            || !FitsSingleLineUtf8Limit(declaration.Prefix)
            || !IsValidIdentifierToken(declaration.AccessKey, 128)
            || !IsValidSecretAscii(declaration.SecretKey)
            || declaration.MaxObjectBytes < 1
            || declaration.RequestTimeoutSeconds is < 1 or > 120
            || (declaration.AutoSyncIntervalSeconds != 0 && declaration.AutoSyncIntervalSeconds is < 5 or > 3_600)
            || declaration.AutoSyncMaxObjectsPerPoll is < 1 or > 1_000)
        {
            throw InvalidDeclaration();
        }

        return new GcsSource(declaration, endpoint, decodeKey(declaration.IdentityKey));
    }

    private static bool IsSupportedFormat(string? format, string projectId, TelemetryEngineOptions options) =>
        (format == "ndjson" && options.EnableNdjsonImport)
        || (format == "csv" && options.EnableCsvImport && options.CsvSourceMappings.ContainsKey(projectId))
        || (format == "parquet" && options.EnableParquetImport && options.ParquetSourceMappings.ContainsKey(projectId));

    private static bool IsSupportedCompression(string? compression, string? format) =>
        compression is "none" or "gzip" or "zstd"
        && (format != "parquet" || compression == "none");

    private static bool IsValidProjectId(string? projectId, ProjectCatalog projects) =>
        !string.IsNullOrWhiteSpace(projectId)
        && projectId.Length <= 256
        && projects.Resolve(projectId) is not null;

    private static Uri ParseEndpointUri(string? rawEndpoint, bool allowInsecureHttp)
    {
        if (rawEndpoint is null || rawEndpoint.Length > 4_096)
        {
            throw InvalidDeclaration();
        }
        if (!Uri.TryCreate(rawEndpoint, UriKind.Absolute, out Uri? endpoint) || endpoint.AbsoluteUri.Length > 4_096)
        {
            throw InvalidDeclaration();
        }

        bool allowedScheme = endpoint.Scheme == "https" || (endpoint.Scheme == "http" && allowInsecureHttp);
        if (!allowedScheme
            || endpoint.AbsolutePath != "/"
            || endpoint.UserInfo.Length != 0
            || endpoint.Query.Length != 0
            || endpoint.Fragment.Length != 0
            || !HasCanonicalIdnHost(endpoint))
        {
            throw InvalidDeclaration();
        }

        return endpoint;
    }

    private static bool HasCanonicalIdnHost(Uri endpoint)
    {
        try
        {
            _ = endpoint.IdnHost;
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static bool IsValidIdentifierToken(string? value, int maxLength) =>
        value is not null
        && value.Length > 0
        && value.Length <= maxLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool IsValidSecretAscii(string? value) =>
        value is not null
        && value.Length is > 0 and <= 256
        && value.All(character => character is >= '!' and <= '~');

    private static bool IsValidBucketName(string? value)
    {
        if (value is null
            || value.Length is < 3 or > 222
            || !char.IsAsciiLetterOrDigit(value[0])
            || !char.IsAsciiLetterOrDigit(value[^1])
            || !value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.'))
        {
            return false;
        }

        string[] components = value.Split('.');
        bool allComponentsValid = components.All(part => part.Length is > 0 and <= 63);
        bool looksLikeIpv4 = components.Length == 4
            && components.All(part => byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _));
        return allComponentsValid && !looksLikeIpv4;
    }

    private static bool FitsSingleLineUtf8Limit(string? value)
    {
        try
        {
            return value is not null
                && !value.Contains('\r')
                && !value.Contains('\n')
                && StrictUtf8.GetByteCount(value) <= 1_024;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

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
        new("GCS source settings are invalid or conflict with a declared source.");

    public void Dispose()
    {
        foreach (GcsSource source in _sources.Values)
        {
            source.Dispose();
        }
    }
}
