namespace Nealytics.Engine.Infrastructure.Serialization;

using System;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

public enum AnalyticsOutputFormatKind
{
    Json = 0,
    Ndjson = 1,
    Csv = 2,
    Parquet = 3,
}

public static class AnalyticsOutputNegotiation
{
    public const string JsonContentType = "application/json; charset=utf-8";
    public const string NdjsonContentType = "application/x-ndjson; charset=utf-8";
    public const string CsvContentType = "text/csv; charset=utf-8";
    public const string ParquetContentType = "application/vnd.apache.parquet";

    public static string ContentTypeFor(AnalyticsOutputFormatKind format) => format switch
    {
        AnalyticsOutputFormatKind.Ndjson => NdjsonContentType,
        AnalyticsOutputFormatKind.Csv => CsvContentType,
        AnalyticsOutputFormatKind.Parquet => ParquetContentType,
        _ => JsonContentType,
    };

    public static string CacheToken(HttpRequest request)
    {
        if (TryResolve(request, out AnalyticsOutputFormatKind format, out int statusCode, out _))
        {
            return format.ToString().ToLowerInvariant();
        }
        return statusCode == StatusCodes.Status406NotAcceptable ? "406" : "invalid";
    }

    public static bool TryResolve(
        HttpRequest request,
        out AnalyticsOutputFormatKind format,
        out int statusCode,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        StringValues queryValues = request.Query["format"];
        if (queryValues.Count > 0)
        {
            string? candidate = null;
            for (int i = 0; i < queryValues.Count; i++)
            {
                string trimmed = (queryValues[i] ?? string.Empty).Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }
                if (candidate is not null && !string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    format = AnalyticsOutputFormatKind.Json;
                    statusCode = StatusCodes.Status400BadRequest;
                    error = "Query parameter 'format' must not conflict across repeated values.";
                    return false;
                }
                candidate = trimmed;
            }
            if (candidate is not null)
            {
                if (TryParseFormatToken(candidate, out format))
                {
                    statusCode = StatusCodes.Status200OK;
                    error = null;
                    return true;
                }
                format = AnalyticsOutputFormatKind.Json;
                statusCode = StatusCodes.Status400BadRequest;
                error = "Query parameter 'format' must be one of: json, ndjson, csv, parquet.";
                return false;
            }
        }

        string accept = request.Headers.Accept.ToString();
        if (string.IsNullOrWhiteSpace(accept))
        {
            format = AnalyticsOutputFormatKind.Json;
            statusCode = StatusCodes.Status200OK;
            error = null;
            return true;
        }

        if (TryNegotiateAccept(accept, out format))
        {
            statusCode = StatusCodes.Status200OK;
            error = null;
            return true;
        }

        format = AnalyticsOutputFormatKind.Json;
        statusCode = StatusCodes.Status406NotAcceptable;
        error = "Unsupported Accept media type. Supported types: application/json, application/x-ndjson, text/csv, application/vnd.apache.parquet.";
        return false;
    }

    public static bool TryParseFormatToken(string? value, out AnalyticsOutputFormatKind format)
    {
        switch ((value ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "json":
                format = AnalyticsOutputFormatKind.Json;
                return true;
            case "ndjson":
                format = AnalyticsOutputFormatKind.Ndjson;
                return true;
            case "csv":
                format = AnalyticsOutputFormatKind.Csv;
                return true;
            case "parquet":
                format = AnalyticsOutputFormatKind.Parquet;
                return true;
            default:
                format = AnalyticsOutputFormatKind.Json;
                return false;
        }
    }

    private static bool TryNegotiateAccept(string header, out AnalyticsOutputFormatKind bestFormat)
    {
        bestFormat = AnalyticsOutputFormatKind.Json;
        double bestQ = -1.0;
        int bestSpecificity = -1;

        string[] segments = header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            int semi = segment.IndexOf(';');
            string media = (semi >= 0 ? segment[..semi] : segment).Trim().ToLowerInvariant();
            double q = 1.0;
            if (semi >= 0)
            {
                string[] parameters = segment[(semi + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int p = 0; p < parameters.Length; p++)
                {
                    int eq = parameters[p].IndexOf('=');
                    if (eq > 0 && string.Equals(parameters[p][..eq].Trim(), "q", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!double.TryParse(parameters[p][(eq + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedQ)
                            || parsedQ < 0.0 || parsedQ > 1.0)
                        {
                            return false;
                        }
                        q = parsedQ;
                    }
                }
            }
            if (q <= 0.0)
            {
                continue;
            }
            AnalyticsOutputFormatKind candidate;
            int specificity;
            switch (media)
            {
                case "application/json":
                    candidate = AnalyticsOutputFormatKind.Json;
                    specificity = 2;
                    break;
                case "application/x-ndjson":
                case "application/ndjson":
                    candidate = AnalyticsOutputFormatKind.Ndjson;
                    specificity = 2;
                    break;
                case "text/csv":
                    candidate = AnalyticsOutputFormatKind.Csv;
                    specificity = 2;
                    break;
                case "application/vnd.apache.parquet":
                case "application/parquet":
                    candidate = AnalyticsOutputFormatKind.Parquet;
                    specificity = 2;
                    break;
                case "application/*":
                    candidate = AnalyticsOutputFormatKind.Json;
                    specificity = 1;
                    break;
                case "*/*":
                    candidate = AnalyticsOutputFormatKind.Json;
                    specificity = 0;
                    break;
                default:
                    continue;
            }
            if (q > bestQ || (Math.Abs(q - bestQ) < 1e-9 && specificity > bestSpecificity))
            {
                bestQ = q;
                bestSpecificity = specificity;
                bestFormat = candidate;
            }
        }
        return bestQ > 0.0;
    }
}
