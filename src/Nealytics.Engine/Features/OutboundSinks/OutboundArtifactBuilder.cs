namespace Nealytics.Engine.Features.OutboundSinks;

using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Infrastructure.Serialization;
using ZstdSharp;

internal sealed record OutboundExportArtifact(
    int RowCount,
    int PartBytes,
    string PartSha256,
    string FileExtension,
    string ContentType,
    byte[] PartData,
    byte[] SuccessManifestBytes);

internal static class OutboundArtifactBuilder
{
    public static async Task<OutboundExportArtifact> BuildAsync(
        Guid exportId,
        string tenantId,
        OutboundSink sink,
        TabularTable table,
        int maxPartBytes,
        DateTime completedAtUtc,
        CancellationToken cancellationToken)
    {
        AnalyticsOutputFormatKind format = sink.Format switch
        {
            "csv" => AnalyticsOutputFormatKind.Csv,
            "parquet" => AnalyticsOutputFormatKind.Parquet,
            _ => AnalyticsOutputFormatKind.Ndjson,
        };

        byte[] partBytes;
        using (MemoryStream raw = new())
        {
            if (sink.Compression == "none")
            {
                await TabularOutputWriter.WriteAsync(raw, format, table, cancellationToken);
            }
            else if (sink.Compression == "gzip")
            {
                using (GZipStream gz = new(raw, CompressionLevel.Fastest, leaveOpen: true))
                {
                    await TabularOutputWriter.WriteAsync(gz, format, table, cancellationToken);
                }
            }
            else if (sink.Compression == "zstd")
            {
                using (CompressionStream zs = new(raw, level: 3))
                {
                    await TabularOutputWriter.WriteAsync(zs, format, table, cancellationToken);
                }
            }
            else
            {
                throw new InvalidOperationException("Unsupported outbound compression.");
            }
            if (raw.Length > maxPartBytes)
            {
                throw new OutboundExportException(413, "export_part_too_large");
            }
            partBytes = raw.ToArray();
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(partBytes));
        string extension = sink.Format + (sink.Compression switch
        {
            "gzip" => ".gz",
            "zstd" => ".zst",
            _ => string.Empty,
        });
        string contentType = sink.Compression == "none"
            ? AnalyticsOutputNegotiation.ContentTypeFor(format)
            : "application/octet-stream";

        OutboundSuccessManifest manifest = new(
            exportId,
            sink.ProjectId,
            tenantId,
            sink.Name,
            sink.Provider,
            sink.Format,
            sink.Compression,
            table.Rows.Count,
            partBytes.Length,
            sha256,
            "part-00000." + extension,
            completedAtUtc);
        byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(
            manifest,
            TelemetryAotContext.Default.OutboundSuccessManifest);

        return new OutboundExportArtifact(
            table.Rows.Count,
            partBytes.Length,
            sha256,
            extension,
            contentType,
            partBytes,
            manifestBytes);
    }
}
