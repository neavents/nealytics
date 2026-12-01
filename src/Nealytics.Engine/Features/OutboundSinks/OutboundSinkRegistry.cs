namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Nealytics.Engine.Infrastructure.Configuration;

internal sealed record OutboundSinkLimits(int MaxJobs, int MaxRows, int MaxPartBytes)
{
    public static OutboundSinkLimits Create(TelemetryEngineOptions options)
    {
        if (options.OutboundSinkMaxJobs is < 1 or > 4_096
            || options.OutboundSinkMaxRows is < 1 or > 1_000_000
            || options.OutboundSinkMaxPartBytes is < 4_096 or > 67_108_864)
        {
            throw new InvalidOperationException(
                "Outbound sink limits require 1-4096 jobs, 1-1000000 rows, and 4096-67108864 part bytes.");
        }
        return new(options.OutboundSinkMaxJobs, options.OutboundSinkMaxRows, options.OutboundSinkMaxPartBytes);
    }
}

internal sealed class OutboundSink : IDisposable
{
    private readonly byte[] _secretBytes;

    public OutboundSink(
        OutboundSinkOptions declaration,
        Uri? endpointUri,
        byte[] secretBytes,
        FrozenDictionary<string, string> headers,
        string contractHash)
    {
        Name = declaration.Name;
        ProjectId = declaration.ProjectId;
        Provider = declaration.Provider;
        Format = declaration.Format;
        Compression = declaration.Compression;
        EndpointUri = endpointUri;
        Bucket = declaration.Bucket;
        Container = declaration.Container;
        Region = declaration.Region;
        Prefix = declaration.Prefix;
        AccessKey = declaration.AccessKey;
        SecretKey = declaration.SecretKey;
        SessionToken = declaration.SessionToken;
        AccountName = declaration.AccountName;
        BootstrapServers = declaration.BootstrapServers;
        Topic = declaration.Topic;
        SecurityProtocol = declaration.SecurityProtocol;
        SaslMechanism = declaration.SaslMechanism;
        SaslUsername = declaration.SaslUsername;
        SaslPassword = declaration.SaslPassword;
        SslCaPem = declaration.SslCaPem;
        Headers = headers;
        DirectoryPath = declaration.DirectoryPath;
        PathStyle = declaration.PathStyle;
        Timeout = TimeSpan.FromSeconds(declaration.RequestTimeoutSeconds);
        ContractHash = contractHash;
        _secretBytes = secretBytes;
    }

    public string Name { get; }
    public string ProjectId { get; }
    public string Provider { get; }
    public string Format { get; }
    public string Compression { get; }
    public Uri? EndpointUri { get; }
    public string Bucket { get; }
    public string Container { get; }
    public string Region { get; }
    public string Prefix { get; }
    public string AccessKey { get; }
    public string SecretKey { get; }
    public string SessionToken { get; }
    public string AccountName { get; }
    public string BootstrapServers { get; }
    public string Topic { get; }
    public string SecurityProtocol { get; }
    public string SaslMechanism { get; }
    public string SaslUsername { get; }
    public string SaslPassword { get; }
    public string SslCaPem { get; }
    public FrozenDictionary<string, string> Headers { get; }
    public string DirectoryPath { get; }
    public bool PathStyle { get; }
    public TimeSpan Timeout { get; }
    public string ContractHash { get; }

    public ReadOnlySpan<byte> SecretSpan => _secretBytes;
    public byte[] SecretBytesCopy() => _secretBytes.Length == 0 ? [] : (byte[])_secretBytes.Clone();

    public void Dispose()
    {
        if (_secretBytes.Length != 0)
        {
            CryptographicOperations.ZeroMemory(_secretBytes);
        }
    }
}

internal sealed class OutboundSinkRegistry : IDisposable
{
    private static readonly FrozenSet<string> ReservedWebhookHeaders = new[]
    {
        "host", "content-length", "content-type", "content-digest", "idempotency-key",
        "x-nealytics-export-id", "x-nealytics-timestamp", "x-nealytics-signature-256",
        "connection", "keep-alive", "transfer-encoding", "upgrade"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly FrozenDictionary<string, OutboundSink> _sinks;

    public OutboundSinkRegistry(TelemetryEngineOptions options, ProjectCatalog projects)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(projects);
        _ = OutboundSinkLimits.Create(options);
        if (options.OutboundSinks is null || options.OutboundSinks.Count > 32)
        {
            throw new InvalidOperationException("Outbound sinks accept at most 32 declared definitions.");
        }
        if (options.OutboundSinks.Count != 0 && !options.EnableOutboundSinks)
        {
            throw new InvalidOperationException("Outbound sinks require EnableOutboundSinks when declarations are configured.");
        }
        Dictionary<string, OutboundSink> compiled = new(StringComparer.Ordinal);
        try
        {
            foreach (OutboundSinkOptions declaration in options.OutboundSinks)
            {
                OutboundSink sink = CompileSink(declaration, compiled, projects);
                compiled.Add(sink.Name, sink);
            }
            _sinks = compiled.ToFrozenDictionary(StringComparer.Ordinal);
        }
        catch
        {
            foreach (OutboundSink sink in compiled.Values)
            {
                sink.Dispose();
            }
            throw;
        }
    }

    public int Count => _sinks.Count;

    public OutboundSink? Find(string name, string projectId) =>
        _sinks.TryGetValue(name, out OutboundSink? sink) && sink.ProjectId == projectId ? sink : null;

    public IEnumerable<OutboundSink> All => _sinks.Values;

    private static OutboundSink CompileSink(
        OutboundSinkOptions? declaration,
        Dictionary<string, OutboundSink> existing,
        ProjectCatalog projects)
    {
        if (declaration is null
            || !IsValidIdentifierToken(declaration.Name, 64)
            || existing.ContainsKey(declaration.Name)
            || string.IsNullOrWhiteSpace(declaration.ProjectId)
            || declaration.ProjectId.Length > 256
            || projects.Resolve(declaration.ProjectId) is null
            || declaration.Format is not ("ndjson" or "csv" or "parquet")
            || declaration.Compression is not ("none" or "gzip" or "zstd")
            || (declaration.Format == "parquet" && declaration.Compression != "none")
            || declaration.RequestTimeoutSeconds is < 1 or > 120)
        {
            throw InvalidDeclaration();
        }

        Uri? endpointUri = null;
        byte[] secretBytes = [];
        FrozenDictionary<string, string> headers = FrozenDictionary<string, string>.Empty;

        switch (declaration.Provider)
        {
            case "s3":
                endpointUri = ParseHttpEndpoint(declaration.Endpoint, declaration.AllowInsecureHttp, requirePathRoot: true);
                if (!IsValidBucketOrContainer(declaration.Bucket)
                    || !IsValidIdentifierToken(declaration.Region, 64)
                    || declaration.Prefix.Length > 512
                    || !IsValidIdentifierToken(declaration.AccessKey, 128)
                    || !IsValidVisibleAscii(declaration.SecretKey, 256, allowEmpty: false)
                    || !IsValidVisibleAscii(declaration.SessionToken, 4_096, allowEmpty: true))
                {
                    throw InvalidDeclaration();
                }
                break;

            case "gcs":
                endpointUri = ParseHttpEndpoint(declaration.Endpoint, declaration.AllowInsecureHttp, requirePathRoot: true);
                if (!IsValidBucketOrContainer(declaration.Bucket)
                    || declaration.Prefix.Length > 512
                    || !IsValidIdentifierToken(declaration.AccessKey, 128)
                    || !IsValidVisibleAscii(declaration.SecretKey, 256, allowEmpty: false))
                {
                    throw InvalidDeclaration();
                }
                break;

            case "azure_blob":
                endpointUri = ParseHttpEndpoint(declaration.Endpoint, declaration.AllowInsecureHttp, requirePathRoot: true);
                if (!IsValidBucketOrContainer(declaration.Container)
                    || declaration.Prefix.Length > 512
                    || !IsValidIdentifierToken(declaration.AccountName, 64))
                {
                    throw InvalidDeclaration();
                }
                try
                {
                    secretBytes = Convert.FromBase64String(declaration.AccountKey);
                }
                catch (FormatException)
                {
                    throw InvalidDeclaration();
                }
                if (secretBytes.Length < 16 || secretBytes.Length > 128)
                {
                    throw InvalidDeclaration();
                }
                break;

            case "kafka":
                if (string.IsNullOrWhiteSpace(declaration.BootstrapServers)
                    || declaration.BootstrapServers.Length > 4_096
                    || !IsValidKafkaName(declaration.Topic)
                    || declaration.SecurityProtocol is not ("plaintext" or "ssl" or "sasl_ssl"))
                {
                    throw InvalidDeclaration();
                }
                ValidateKafkaAuth(declaration);
                break;

            case "webhook":
                endpointUri = ParseHttpEndpoint(declaration.Endpoint, declaration.AllowInsecureHttp, requirePathRoot: false);
                if (!IsValidVisibleAscii(declaration.SigningSecret, 256, allowEmpty: false)
                    || declaration.SigningSecret.Length < 16)
                {
                    throw InvalidDeclaration();
                }
                secretBytes = Encoding.UTF8.GetBytes(declaration.SigningSecret);
                headers = ValidateWebhookHeaders(declaration.Headers);
                break;

            case "filesystem":
                if (string.IsNullOrWhiteSpace(declaration.DirectoryPath)
                    || declaration.DirectoryPath.Length > 1_024
                    || !Path.IsPathRooted(declaration.DirectoryPath))
                {
                    throw InvalidDeclaration();
                }
                break;

            default:
                throw InvalidDeclaration();
        }

        string contractHash = ComputeContractHash(declaration, endpointUri);
        return new OutboundSink(declaration, endpointUri, secretBytes, headers, contractHash);
    }

    private static Uri ParseHttpEndpoint(string? raw, bool allowInsecureHttp, bool requirePathRoot)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 4_096 || !Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri))
        {
            throw InvalidDeclaration();
        }
        bool schemeOk = uri.Scheme == "https" || (uri.Scheme == "http" && allowInsecureHttp);
        if (!schemeOk || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
        {
            throw InvalidDeclaration();
        }
        if (requirePathRoot && (uri.AbsolutePath != "/" || uri.Query.Length != 0))
        {
            throw InvalidDeclaration();
        }
        return uri;
    }

    private static void ValidateKafkaAuth(OutboundSinkOptions declaration)
    {
        if (declaration.SecurityProtocol == "plaintext")
        {
            if (!string.IsNullOrEmpty(declaration.SaslMechanism)
                || !string.IsNullOrEmpty(declaration.SaslUsername)
                || !string.IsNullOrEmpty(declaration.SaslPassword)
                || !string.IsNullOrEmpty(declaration.SslCaPem))
            {
                throw InvalidDeclaration();
            }
            return;
        }
        if (declaration.SecurityProtocol == "sasl_ssl"
            && (declaration.SaslMechanism is not ("plain" or "scram-sha-256" or "scram-sha-512")
                || string.IsNullOrWhiteSpace(declaration.SaslUsername)
                || string.IsNullOrWhiteSpace(declaration.SaslPassword)))
        {
            throw InvalidDeclaration();
        }
    }

    private static FrozenDictionary<string, string> ValidateWebhookHeaders(Dictionary<string, string>? rawHeaders)
    {
        if (rawHeaders is null)
        {
            throw InvalidDeclaration();
        }
        if (rawHeaders.Count > 16)
        {
            throw InvalidDeclaration();
        }
        Dictionary<string, string> validated = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> pair in rawHeaders)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)
                || pair.Key.Length > 64
                || ReservedWebhookHeaders.Contains(pair.Key)
                || !pair.Key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
                || pair.Value is null
                || pair.Value.Length > 1_024
                || pair.Value.Any(ch => char.IsControl(ch)))
            {
                throw InvalidDeclaration();
            }
            validated.Add(pair.Key, pair.Value);
        }
        return validated.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static string ComputeContractHash(OutboundSinkOptions d, Uri? endpointUri)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            w.WriteStartArray();
            w.WriteStringValue("outbound-sink-v1");
            w.WriteStringValue(d.Name);
            w.WriteStringValue(d.ProjectId);
            w.WriteStringValue(d.Provider);
            w.WriteStringValue(d.Format);
            w.WriteStringValue(d.Compression);
            w.WriteStringValue(endpointUri?.AbsoluteUri ?? string.Empty);
            w.WriteStringValue(d.Bucket);
            w.WriteStringValue(d.Container);
            w.WriteStringValue(d.Region);
            w.WriteStringValue(d.Prefix);
            w.WriteStringValue(d.AccountName);
            w.WriteStringValue(d.BootstrapServers);
            w.WriteStringValue(d.Topic);
            w.WriteStringValue(d.DirectoryPath);
            w.WriteBooleanValue(d.PathStyle);
            w.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(ms.ToArray()));
    }

    private static bool IsValidIdentifierToken(string? value, int maxLength) =>
        value is not null
        && value.Length > 0
        && value.Length <= maxLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool IsValidKafkaName(string? value) =>
        value is not null
        && value.Length > 0
        && value.Length <= 249
        && value is not "." and not ".."
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static bool IsValidVisibleAscii(string? value, int maxLength, bool allowEmpty) =>
        value is not null
        && (allowEmpty || value.Length != 0)
        && value.Length <= maxLength
        && value.All(character => character is >= '!' and <= '~');

    private static bool IsValidBucketOrContainer(string? value) =>
        value is not null
        && value.Length is >= 3 and <= 63
        && char.IsAsciiLetterOrDigit(value[0])
        && char.IsAsciiLetterOrDigit(value[^1])
        && value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')
        && !value.Contains("..", StringComparison.Ordinal);

    private static InvalidOperationException InvalidDeclaration() =>
        new("Outbound sink settings are invalid or conflict with an existing declaration.");

    public void Dispose()
    {
        foreach (OutboundSink sink in _sinks.Values)
        {
            sink.Dispose();
        }
    }
}
