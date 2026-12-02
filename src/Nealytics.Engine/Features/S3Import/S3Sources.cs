namespace Nealytics.Engine.Features.S3Import;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Nealytics.Engine.Infrastructure.Configuration;

internal sealed record S3Source(
    string Name, string ProjectId, Uri Endpoint, string Bucket, string Region, string Prefix,
    string AccessKey, string SecretKey, string SessionToken, bool PathStyle, long MaxObjectBytes,
    TimeSpan Timeout, string Format = "ndjson", string Compression = "none",
    int AutoSyncIntervalSeconds = 0, int AutoSyncMaxObjectsPerPoll = 100);

internal sealed class S3Sources
{
    private static readonly Encoding StrictUtf8 = Encoding.GetEncoding(
        Encoding.UTF8.CodePage,
        EncoderFallback.ExceptionFallback,
        DecoderFallback.ExceptionFallback);

    private readonly FrozenDictionary<string, S3Source> _sources;

    public S3Sources(TelemetryEngineOptions options, ProjectCatalog projects)
    {
        if (options.S3Sources is null
            || options.S3Sources.Count > 32
            || (options.S3Sources.Count != 0
                && (!options.EnableImportJobs || (!options.EnableNdjsonImport && !options.EnableCsvImport && !options.EnableParquetImport))))
        {
            throw new InvalidOperationException("S3 accepts at most 32 sources and requires import jobs.");
        }

        Dictionary<string, S3Source> sources = new(StringComparer.Ordinal);
        foreach (S3SourceOptions declaration in options.S3Sources)
        {
            S3Source compiled = CompileSource(declaration, sources, projects, options);
            sources.Add(compiled.Name, compiled);
        }
        _sources = sources.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public int Count => _sources.Count;

    public S3Source? Find(string name, string project) =>
        _sources.TryGetValue(name, out S3Source? source) && source.ProjectId == project ? source : null;

    public IEnumerable<S3Source> All => _sources.Values;

    internal static bool Key(S3Source source, string? key) =>
        key is not null
        && key.Length != 0
        && FitsStrictUtf8ByteLimit(key, 1_024)
        && key.StartsWith(source.Prefix, StringComparison.Ordinal);

    internal static bool Version(string? version) =>
        version is null
        || (version.Length != 0 && FitsStrictUtf8ByteLimit(version, 2_048));

    private static S3Source CompileSource(
        S3SourceOptions? declaration,
        Dictionary<string, S3Source> existing,
        ProjectCatalog projects,
        TelemetryEngineOptions options)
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

        Uri endpoint = ParseEndpointUri(declaration.Endpoint, declaration.AllowInsecureHttp, declaration.PathStyle);

        if (!IsValidBucketName(declaration.Bucket)
            || !IsValidIdentifierToken(declaration.Region, 64)
            || !FitsStrictUtf8ByteLimit(declaration.Prefix, 1_024)
            || !IsValidIdentifierToken(declaration.AccessKey, 128)
            || !IsValidVisibleAscii(declaration.SecretKey, 256, allowEmpty: false)
            || !IsValidVisibleAscii(declaration.SessionToken, 4_096, allowEmpty: true)
            || declaration.MaxObjectBytes < 1
            || declaration.RequestTimeoutSeconds is < 1 or > 120
            || (declaration.AutoSyncIntervalSeconds != 0 && declaration.AutoSyncIntervalSeconds is < 5 or > 3_600)
            || declaration.AutoSyncMaxObjectsPerPoll is < 1 or > 1_000)
        {
            throw InvalidDeclaration();
        }

        return new S3Source(
            declaration.Name,
            declaration.ProjectId,
            endpoint,
            declaration.Bucket,
            declaration.Region,
            declaration.Prefix,
            declaration.AccessKey,
            declaration.SecretKey,
            declaration.SessionToken,
            declaration.PathStyle,
            declaration.MaxObjectBytes,
            TimeSpan.FromSeconds(declaration.RequestTimeoutSeconds),
            declaration.Format,
            declaration.Compression,
            declaration.AutoSyncIntervalSeconds,
            declaration.AutoSyncMaxObjectsPerPoll);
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

    private static Uri ParseEndpointUri(string? rawEndpoint, bool allowInsecureHttp, bool pathStyle)
    {
        if (!Uri.TryCreate(rawEndpoint, UriKind.Absolute, out Uri? endpoint))
        {
            throw InvalidDeclaration();
        }

        bool allowedScheme = endpoint.Scheme == "https" || (endpoint.Scheme == "http" && allowInsecureHttp);
        if (!allowedScheme
            || endpoint.AbsolutePath != "/"
            || endpoint.UserInfo.Length != 0
            || endpoint.Query.Length != 0
            || endpoint.Fragment.Length != 0
            || (!pathStyle && endpoint.HostNameType != UriHostNameType.Dns))
        {
            throw InvalidDeclaration();
        }

        return endpoint;
    }

    private static bool IsValidIdentifierToken(string? value, int maxLength) =>
        value is not null
        && value.Length > 0
        && value.Length <= maxLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool IsValidVisibleAscii(string? value, int maxLength, bool allowEmpty) =>
        value is not null
        && (allowEmpty || value.Length != 0)
        && value.Length <= maxLength
        && value.All(character => character is >= '!' and <= '~');

    private static bool IsValidBucketName(string? value) =>
        value is not null
        && value.Length is >= 3 and <= 63
        && char.IsAsciiLetterOrDigit(value[0])
        && char.IsAsciiLetterOrDigit(value[^1])
        && value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')
        && !value.Contains("..", StringComparison.Ordinal);

    private static bool FitsStrictUtf8ByteLimit(string? value, int maxBytes)
    {
        try
        {
            return value is not null && StrictUtf8.GetByteCount(value) <= maxBytes;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static InvalidOperationException InvalidDeclaration() =>
        new("S3 source settings are invalid or conflict with a declared source.");
}
