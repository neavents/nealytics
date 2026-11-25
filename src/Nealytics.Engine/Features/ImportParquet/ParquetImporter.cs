namespace Nealytics.Engine.Features.ImportParquet;

using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nealytics.Engine.Features.ImportNdjson;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Features.UpsertReferenceTable;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

internal sealed class ParquetImporter(
    DurableIngestDispatcher dispatcher,
    IngestGate gate,
    DimensionSanitizer dimensions,
    MeasureSanitizer measures,
    NdjsonImportLimits limits,
    IHostApplicationLifetime lifetime,
    QuarantineStore? quarantine = null)
{
    public async Task<ParquetImportResponse> IngestFileAsync(
        ReadOnlyMemory<byte> fileBytes,
        ParquetProjectMapping mapping,
        IngestionKeyPolicy policy,
        DateTime receivedAt,
        CancellationToken cancellationToken,
        bool quarantineOnError = false)
    {
        ParquetFileMetadata metadata;
        ParquetCell[][] rows;
        try
        {
            ParquetFileReader reader = new();
            if (fileBytes.Length < 12 || !ParquetFileReader.HasParquetMagic(fileBytes.Span.Slice(0, 4)))
            {
                return new(0, 0, "invalid_parquet");
            }
            int footerLen = ParquetFileReader.ParseFooterLengthFromTail(
                fileBytes.Span.Slice(fileBytes.Length - 8, 8), fileBytes.Length);
            metadata = reader.ParseMetadata(fileBytes.Slice(fileBytes.Length - 8 - footerLen, footerLen));
            rows = reader.ReadAllRows(fileBytes);
        }
        catch (InvalidDataException)
        {
            return new(0, 0, "invalid_parquet");
        }

        ParquetImportResponse result = await IngestRowsAsync(
            metadata.Columns,
            rows,
            fileBytes.Length,
            mapping,
            policy,
            "parquet",
            "upload",
            receivedAt,
            cancellationToken,
            quarantineOnError);
        return result with
        {
            NextByteOffset = result.Error is null ? fileBytes.Length : result.NextByteOffset,
        };
    }

    public Task<ParquetImportResponse> IngestRowsAsync(
        IReadOnlyList<ParquetSchemaColumn> schema,
        IReadOnlyList<ParquetCell[]> rows,
        long nextByteOffsetOnSuccess,
        ParquetProjectMapping mapping,
        IngestionKeyPolicy policy,
        string quarantineSourceKind,
        string quarantineSourceName,
        DateTime receivedAt,
        CancellationToken cancellationToken,
        bool quarantineOnError = false) =>
        IngestRowsCoreAsync(
            schema, rows, nextByteOffsetOnSuccess, mapping, policy,
            quarantineSourceKind, quarantineSourceName, receivedAt, cancellationToken, quarantineOnError);

    public static ReferenceUpsertParseResult ParseReferenceRows(
        ReadOnlyMemory<byte> fileBytes,
        ReferenceTable table,
        string projectId,
        string? defaultTenantRaw,
        int maxRows)
    {
        if (defaultTenantRaw is not null && HasControlChar(defaultTenantRaw))
        {
            return new(false, 400, "Query parameter 'tenantId' must be 1 to 256 printable characters.", projectId, 0, []);
        }
        string defaultTenant = defaultTenantRaw?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(defaultTenant)
            && defaultTenant.Length > ReferenceTableRegistry.MaxKeyLength)
        {
            return new(false, 400, "Query parameter 'tenantId' must be 1 to 256 printable characters.", projectId, 0, []);
        }

        ParquetFileMetadata metadata;
        ParquetCell[][] rows;
        try
        {
            ParquetFileReader reader = new();
            if (fileBytes.Length < 12 || !ParquetFileReader.HasParquetMagic(fileBytes.Span.Slice(0, 4)))
            {
                return new(false, 400, "Invalid Parquet payload.", projectId, 0, []);
            }
            int footerLen = ParquetFileReader.ParseFooterLengthFromTail(
                fileBytes.Span.Slice(fileBytes.Length - 8, 8), fileBytes.Length);
            metadata = reader.ParseMetadata(fileBytes.Slice(fileBytes.Length - 8 - footerLen, footerLen));
            rows = reader.ReadAllRows(fileBytes);
        }
        catch (InvalidDataException)
        {
            return new(false, 400, "Invalid Parquet payload.", projectId, 0, []);
        }

        if (rows.Length == 0)
        {
            return new(false, 400, "Provide at least one reference row.", projectId, 0, []);
        }
        if (rows.Length > maxRows)
        {
            return new(false, 400, $"At most {maxRows} reference rows may be imported in one batch.", projectId, 0, []);
        }

        int tenantIdx = -1;
        int keyIdx = -1;
        List<(int ColumnIndex, string Attr)> attrCols = [];
        for (int c = 0; c < metadata.Columns.Count; c++)
        {
            string colName = metadata.Columns[c].Name;
            if (colName is "tenantId" or "tenant_id")
            {
                if (tenantIdx >= 0)
                {
                    return new(false, 400, "Parquet file contains duplicate tenant columns.", projectId, 0, []);
                }
                tenantIdx = c;
            }
            else if (string.Equals(colName, "key", StringComparison.Ordinal)
                || string.Equals(colName, table.JoinColumn, StringComparison.Ordinal))
            {
                if (keyIdx >= 0)
                {
                    return new(false, 400, "Parquet file contains duplicate key columns.", projectId, 0, []);
                }
                keyIdx = c;
            }
            else if (table.HasAttribute(colName))
            {
                attrCols.Add((c, colName));
            }
            else
            {
                return new(false, 400, $"Column '{colName}' is not a declared attribute of '{table.Name}'.", projectId, 0, []);
            }
        }

        if (keyIdx < 0 || attrCols.Count == 0)
        {
            return new(false, 400, "Parquet header must include a key column and at least one declared attribute.", projectId, 0, []);
        }

        List<ReferenceAttributeRow> output = new(rows.Length * attrCols.Count);
        for (int r = 0; r < rows.Length; r++)
        {
            ParquetCell[] row = rows[r];
            string rawTenantCell = tenantIdx >= 0
                ? ParquetProjectMapping.FormatCell(metadata.Columns[tenantIdx].Kind, row[tenantIdx])
                : defaultTenant;
            string tenantId = rawTenantCell.Trim();
            if (HasControlChar(rawTenantCell) || string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > ReferenceTableRegistry.MaxKeyLength)
            {
                return new(false, 400, $"row {r}: tenantId must be 1 to 256 printable characters.", projectId, 0, []);
            }
            string rawKeyCell = ParquetProjectMapping.FormatCell(metadata.Columns[keyIdx].Kind, row[keyIdx]);
            string keyValue = rawKeyCell.Trim();
            if (HasControlChar(rawKeyCell) || string.IsNullOrWhiteSpace(keyValue) || keyValue.Length > ReferenceTableRegistry.MaxKeyLength)
            {
                return new(false, 400, $"row {r}: key must be 1 to 256 printable characters.", projectId, 0, []);
            }
            for (int a = 0; a < attrCols.Count; a++)
            {
                (int colIdx, string attrName) = attrCols[a];
                string val = ParquetProjectMapping.FormatCell(metadata.Columns[colIdx].Kind, row[colIdx]);
                if (val.Length > ReferenceTableRegistry.MaxValueLength)
                {
                    return new(false, 400, $"row {r}: attribute '{attrName}' exceeds {ReferenceTableRegistry.MaxValueLength} characters.", projectId, 0, []);
                }
                output.Add(new ReferenceAttributeRow
                {
                    TenantId = tenantId,
                    TableName = table.Name,
                    Attribute = attrName,
                    KeyValue = keyValue,
                    Value = val,
                });
            }
        }
        return new(true, 200, null, projectId, rows.Length, output);
    }

    private async Task<ParquetImportResponse> IngestRowsCoreAsync(
        IReadOnlyList<ParquetSchemaColumn> schema,
        IReadOnlyList<ParquetCell[]> rows,
        long nextByteOffsetOnSuccess,
        ParquetProjectMapping mapping,
        IngestionKeyPolicy policy,
        string quarantineSourceKind,
        string quarantineSourceName,
        DateTime receivedAt,
        CancellationToken cancellationToken,
        bool quarantineOnError)
    {
        FrozenDictionary<string, int>? columns = mapping.BindSchema(schema);
        if (columns is null)
        {
            return new(0, 0, "invalid_header");
        }

        int accepted = 0;
        int quarantined = 0;
        for (int index = 0; index < rows.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (accepted == limits.Records)
            {
                return new(accepted, 0, "record_limit", quarantined);
            }

            ParquetCell[] row = rows[index];
            string? rowError = row.Length != columns.Count ? "column_count" : null;
            GlobalTelemetryPayload? payload = null;
            if (rowError is null)
            {
                try
                {
                    payload = mapping.Read(columns, schema, row, limits.LineBytes);
                }
                catch (InvalidDataException)
                {
                    rowError = "invalid_mapping";
                }
            }
            if (rowError is null)
            {
                IngestRejection rejection = gate.Check(policy, payload, receivedAt, out _);
                if (rejection != IngestRejection.None)
                {
                    rowError = IngestValidation.Tag(rejection);
                }
            }
            if (rowError is not null)
            {
                if (!quarantineOnError)
                {
                    return new(accepted, 0, rowError, quarantined);
                }
                byte[] rawRow = SerializeRowAsJson(schema, row);
                QuarantineRecordOutcome outcome = quarantine!.TryRecord(
                    policy.PinnedProject!, quarantineSourceKind, quarantineSourceName, index + 1L,
                    rowError, rawRow, null, receivedAt, out _);
                if (outcome != QuarantineRecordOutcome.Stored)
                {
                    return new(accepted, 0, QuarantineError(outcome), quarantined);
                }
                quarantined++;
                continue;
            }

            dimensions.Sanitize(payload!);
            measures.Sanitize(payload!);
            await dispatcher.AppendAsync(payload!, lifetime.ApplicationStopping);
            accepted++;
        }

        return new(accepted, nextByteOffsetOnSuccess, null, quarantined);
    }

    private static byte[] SerializeRowAsJson(IReadOnlyList<ParquetSchemaColumn> schema, ParquetCell[] row)
    {
        ArrayBufferWriter<byte> buffer = new(256);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            int count = Math.Min(schema.Count, row.Length);
            for (int c = 0; c < count; c++)
            {
                if (row[c].IsNull)
                {
                    writer.WriteNull(schema[c].Name);
                }
                else
                {
                    writer.WriteString(schema[c].Name, ParquetProjectMapping.FormatCell(schema[c].Kind, row[c]));
                }
            }
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static bool HasControlChar(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static string QuarantineError(QuarantineRecordOutcome outcome) => outcome switch
    {
        QuarantineRecordOutcome.Full => "quarantine_full",
        QuarantineRecordOutcome.PayloadTooLarge => "quarantine_payload_too_large",
        _ => "quarantine_unavailable",
    };
}
