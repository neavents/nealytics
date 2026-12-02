namespace Nealytics.Engine.Features.HealthCheckCli;

using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using Nealytics.Engine.Features.OpenApiAndSdk;
using Nealytics.Engine.Infrastructure.Serialization;

public static class HealthCheckCliRunner
{
    private const string DefaultHealthUrl = "http://127.0.0.1:5000/health";

    public static bool TryRun(
        string[] args,
        TextWriter standardOutput,
        TextWriter standardError,
        out int exitCode) =>
        TryRun(
            args,
            Environment.GetEnvironmentVariable("ASPNETCORE_URLS"),
            null,
            TimeSpan.FromSeconds(5),
            standardOutput,
            standardError,
            out exitCode);

    internal static bool TryRun(
        string[] args,
        string? configuredUrls,
        HttpMessageHandler? messageHandler,
        TimeSpan timeout,
        TextWriter standardOutput,
        TextWriter standardError,
        out int exitCode)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(standardOutput);
        ArgumentNullException.ThrowIfNull(standardError);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout.Ticks, 0L);

        if (!Array.Exists(args, arg => arg == "--healthcheck"))
        {
            exitCode = 0;
            return false;
        }

        if (!TryParseTargetUri(args, configuredUrls, out Uri? targetUri, out string? argumentError))
        {
            WriteError(standardError, argumentError!);
            exitCode = 2;
            return true;
        }

        HttpMessageHandler effectiveHandler = messageHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = timeout,
        };
        bool disposeHandler = messageHandler is null;

        try
        {
            using HttpClient client = new(effectiveHandler, disposeHandler)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            using CancellationTokenSource cts = new(timeout);
            using HttpRequestMessage request = new(HttpMethod.Get, targetUri);
            using HttpResponseMessage response = client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .GetAwaiter()
                .GetResult();
            int statusCode = (int)response.StatusCode;
            if (statusCode >= 200 && statusCode <= 299)
            {
                standardOutput.WriteLine("healthy");
                exitCode = 0;
                return true;
            }

            WriteError(standardError, $"Health endpoint '{targetUri}' returned HTTP {statusCode}.");
            exitCode = 1;
            return true;
        }
        catch (Exception error) when (error is HttpRequestException
            or OperationCanceledException
            or UriFormatException
            or InvalidOperationException)
        {
            WriteError(standardError, $"Health probe to '{targetUri}' failed: {error.Message}");
            exitCode = 1;
            return true;
        }
    }

    internal static Uri ResolveDefaultHealthUri(string? configuredUrls)
    {
        if (string.IsNullOrWhiteSpace(configuredUrls))
        {
            return new Uri(DefaultHealthUrl);
        }

        string[] candidates = configuredUrls.Split(
            ';',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string rawCandidate in candidates)
        {
            if (TryBuildHealthUri(rawCandidate, out Uri? healthUri))
            {
                return healthUri!;
            }
        }

        return new Uri(DefaultHealthUrl);
    }

    private static bool TryParseTargetUri(
        string[] args,
        string? configuredUrls,
        out Uri? targetUri,
        out string? error)
    {
        targetUri = null;
        error = null;
        string? explicitUrl = null;

        for (int index = 0; index < args.Length; index++)
        {
            string current = args[index];
            if (current == "--healthcheck")
            {
                continue;
            }

            if (current == "--url")
            {
                if (explicitUrl is not null)
                {
                    error = "Flag --url may only be specified once.";
                    return false;
                }
                if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
                {
                    error = "Flag --url requires a non-empty HTTP or HTTPS URL.";
                    return false;
                }
                index++;
                explicitUrl = args[index];
                continue;
            }

            error = $"Unsupported --healthcheck argument '{current}'.";
            return false;
        }

        if (explicitUrl is null)
        {
            targetUri = ResolveDefaultHealthUri(configuredUrls);
            return true;
        }

        if (!TryParseHttpUri(explicitUrl, out Uri? parsedUri))
        {
            error = $"Flag --url value '{explicitUrl}' is not a valid absolute HTTP or HTTPS URL.";
            return false;
        }

        targetUri = parsedUri;
        return true;
    }

    private static bool TryBuildHealthUri(string rawBinding, out Uri? healthUri)
    {
        healthUri = null;
        string normalized = ReplaceWildcardHostPrefix(rawBinding);
        if (!TryParseHttpUri(normalized, out Uri? parsed))
        {
            return false;
        }

        UriBuilder builder = new(parsed!);
        if (builder.Host == "0.0.0.0" || builder.Host == "[::]")
        {
            builder.Host = "127.0.0.1";
        }

        string basePath = builder.Path.TrimEnd('/');
        builder.Path = $"{basePath}/health";
        builder.Query = string.Empty;
        builder.Fragment = string.Empty;
        healthUri = builder.Uri;
        return true;
    }

    private static string ReplaceWildcardHostPrefix(string rawBinding)
    {
        if (rawBinding.StartsWith("http://+:", StringComparison.OrdinalIgnoreCase)
            || rawBinding.StartsWith("http://*:", StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat("http://127.0.0.1:", rawBinding.AsSpan(9));
        }

        if (rawBinding.StartsWith("https://+:", StringComparison.OrdinalIgnoreCase)
            || rawBinding.StartsWith("https://*:", StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat("https://127.0.0.1:", rawBinding.AsSpan(10));
        }

        return rawBinding;
    }

    private static bool TryParseHttpUri(string value, out Uri? uri)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed))
        {
            uri = null;
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            uri = null;
            return false;
        }

        uri = parsed;
        return true;
    }

    private static void WriteError(TextWriter standardError, string message)
    {
        DeveloperCliErrorResponse err = new()
        {
            Success = false,
            Error = message,
        };
        standardError.WriteLine(JsonSerializer.Serialize(err, TelemetryAotContext.Default.DeveloperCliErrorResponse));
    }
}
