namespace Nealytics.Engine.Features.UpsertReferenceTable;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nealytics.Engine.Features.ImportCsv;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;

public sealed record ReferenceUpsertParseResult(
    bool Success,
    int StatusCode,
    string? ErrorMessage,
    string ProjectId,
    int KeyCount,
    IReadOnlyList<ReferenceAttributeRow> Rows);

public static class ReferenceTableIngestion
{
    public static ReferenceUpsertParseResult ParseJsonPayload(
        ReferenceTableUpsertPayload? payload,
        ReferenceTable table,
        IngestionKeyPolicy policy,
        int maxRows)
    {
        if (payload is null)
        {
            return Fail(400, "A reference table payload is required.");
        }

        string projectId = string.IsNullOrWhiteSpace(payload.ProjectId)
            ? policy.PinnedProject ?? string.Empty
            : payload.ProjectId.Trim();
        if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > ReferenceTableRegistry.MaxKeyLength)
        {
            return Fail(400, "ProjectId must be between 1 and 256 characters.");
        }

        if (!ApiKeyValidator.MayWriteProject(policy, projectId))
        {
            return Fail(403, null);
        }

        if (payload.Rows is null || payload.Rows.Count == 0)
        {
            return Fail(400, "Provide at least one reference row.");
        }

        if (payload.Rows.Count > maxRows)
        {
            return Fail(400, $"At most {maxRows} reference rows may be upserted in one batch.");
        }

        string defaultTenant = payload.TenantId?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(defaultTenant) && (defaultTenant.Length > ReferenceTableRegistry.MaxKeyLength || HasControlChar(defaultTenant)))
        {
            return Fail(400, "TenantId must not exceed 256 printable characters.");
        }

        List<ReferenceAttributeRow> expanded = new(payload.Rows.Count);
        for (int index = 0; index < payload.Rows.Count; index++)
        {
            ReferenceTableRowInput? row = payload.Rows[index];
            if (row is null)
            {
                return Fail(400, $"rows[{index}] must not be null.");
            }

            string tenantId = !string.IsNullOrWhiteSpace(row.TenantId) ? row.TenantId.Trim() : defaultTenant;
            if (!TryValidateToken(tenantId, allowEmpty: false, "tenantId", index, out string? tenantError))
            {
                return Fail(400, tenantError);
            }

            string keyValue = row.Key?.Trim() ?? string.Empty;
            if (!TryValidateToken(keyValue, allowEmpty: false, "key", index, out string? keyError))
            {
                return Fail(400, keyError);
            }

            if (row.Attributes is null || row.Attributes.Count == 0)
            {
                return Fail(400, $"rows[{index}].attributes must provide at least one declared attribute.");
            }

            foreach (KeyValuePair<string, string?> pair in row.Attributes)
            {
                if (!table.HasAttribute(pair.Key))
                {
                    return Fail(400, $"rows[{index}]: '{pair.Key}' is not a declared attribute of reference table '{table.Name}'.");
                }

                string value = pair.Value ?? string.Empty;
                if (value.Length > ReferenceTableRegistry.MaxValueLength)
                {
                    return Fail(400, $"rows[{index}].attributes['{pair.Key}'] exceeds {ReferenceTableRegistry.MaxValueLength} characters.");
                }

                expanded.Add(new ReferenceAttributeRow
                {
                    TenantId = tenantId,
                    TableName = table.Name,
                    Attribute = pair.Key,
                    KeyValue = keyValue,
                    Value = value,
                });
            }
        }

        return new ReferenceUpsertParseResult(true, 200, null, projectId, payload.Rows.Count, expanded);
    }

    public static async Task<ReferenceUpsertParseResult> ParseCsvAsync(
        PipeReader reader,
        ReferenceTable table,
        string projectId,
        string? defaultTenantRaw,
        int recordLimit,
        int maxRows,
        CancellationToken cancellationToken)
    {
        string defaultTenant = defaultTenantRaw?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(defaultTenant) && !TryValidateScalar(defaultTenant, allowEmpty: false))
        {
            return Fail(400, "Query parameter 'tenantId' must be 1 to 256 printable characters.");
        }

        string[]? header = null;
        int keyColumn = -1;
        int tenantColumn = -1;
        List<(int Column, string Attribute)> attributeColumns = [];
        List<ReferenceAttributeRow> rows = [];
        int rowCount = 0;

        await foreach (CsvRecord record in CsvRecordReader.ReadAsync(reader, recordLimit, cancellationToken))
        {
            if (record.Error is not null || record.Cells is null)
            {
                return Fail(400, record.Error ?? "invalid_csv");
            }

            if (header is null)
            {
                header = record.Cells;
                for (int col = 0; col < header.Length; col++)
                {
                    string name = header[col].Trim();
                    if (string.Equals(name, "key", StringComparison.Ordinal)
                        || string.Equals(name, table.JoinColumn, StringComparison.Ordinal))
                    {
                        if (keyColumn >= 0)
                        {
                            return Fail(400, "Duplicate key column in CSV header.");
                        }
                        keyColumn = col;
                    }
                    else if (string.Equals(name, "tenant_id", StringComparison.Ordinal)
                        || string.Equals(name, "tenantId", StringComparison.Ordinal))
                    {
                        if (tenantColumn >= 0)
                        {
                            return Fail(400, "Duplicate tenant column in CSV header.");
                        }
                        tenantColumn = col;
                    }
                    else if (table.HasAttribute(name))
                    {
                        attributeColumns.Add((col, name));
                    }
                    else
                    {
                        return Fail(400, $"Unknown column '{name}' in CSV header for reference table '{table.Name}'.");
                    }
                }

                if (keyColumn < 0 || attributeColumns.Count == 0)
                {
                    return Fail(400, $"CSV header for reference table '{table.Name}' requires a key/join column and at least one declared attribute.");
                }

                if (tenantColumn < 0 && string.IsNullOrEmpty(defaultTenant))
                {
                    return Fail(400, "Provide '?tenantId=' or a 'tenant_id' column in the CSV header.");
                }

                continue;
            }

            if (record.Cells.Length != header.Length)
            {
                return Fail(400, $"CSV row {rowCount} column count does not match header.");
            }

            rowCount++;
            if (rowCount > maxRows)
            {
                return Fail(400, $"At most {maxRows} reference rows may be imported in one batch.");
            }

            string tenantId = tenantColumn >= 0 ? record.Cells[tenantColumn].Trim() : defaultTenant;
            if (!TryValidateToken(tenantId, allowEmpty: false, "tenantId", rowCount - 1, out string? tenantError))
            {
                return Fail(400, tenantError);
            }

            string keyValue = record.Cells[keyColumn].Trim();
            if (!TryValidateToken(keyValue, allowEmpty: false, "key", rowCount - 1, out string? keyError))
            {
                return Fail(400, keyError);
            }

            foreach ((int colIndex, string attrName) in attributeColumns)
            {
                string value = record.Cells[colIndex];
                if (value.Length > ReferenceTableRegistry.MaxValueLength)
                {
                    return Fail(400, $"row {rowCount - 1} column '{attrName}' exceeds {ReferenceTableRegistry.MaxValueLength} characters.");
                }

                rows.Add(new ReferenceAttributeRow
                {
                    TenantId = tenantId,
                    TableName = table.Name,
                    Attribute = attrName,
                    KeyValue = keyValue,
                    Value = value,
                });
            }
        }

        if (rowCount == 0)
        {
            return Fail(400, "Provide at least one reference row.");
        }

        return new ReferenceUpsertParseResult(true, 200, null, projectId, rowCount, rows);
    }

    public static async Task<ReferenceUpsertParseResult> ParseNdjsonAsync(
        Stream body,
        ReferenceTable table,
        string projectId,
        string? defaultTenantRaw,
        int maxLineBytes,
        int maxRows,
        CancellationToken cancellationToken)
    {
        string defaultTenant = defaultTenantRaw?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(defaultTenant) && !TryValidateScalar(defaultTenant, allowEmpty: false))
        {
            return Fail(400, "Query parameter 'tenantId' must be 1 to 256 printable characters.");
        }

        using StreamReader reader = new StreamReader(body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: false, bufferSize: 16_384, leaveOpen: true);
        List<ReferenceAttributeRow> rows = [];
        int rowCount = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken);
            }
            catch (DecoderFallbackException)
            {
                return Fail(400, $"line {rowCount}: invalid UTF-8.");
            }
            if (line is null)
            {
                break;
            }

            if (Encoding.UTF8.GetByteCount(line) > maxLineBytes)
            {
                return Fail(400, "line_too_large");
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            rowCount++;
            if (rowCount > maxRows)
            {
                return Fail(400, $"At most {maxRows} reference rows may be imported in one batch.");
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(
                    line,
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return Fail(400, $"line {rowCount - 1}: expected a JSON object.");
                }

                string? rowTenant = null;
                string? rowKey = null;
                List<(string Attr, string Value)> attrs = [];

                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    if (string.Equals(property.Name, "tenantId", StringComparison.Ordinal)
                        || string.Equals(property.Name, "tenant_id", StringComparison.Ordinal))
                    {
                        if (property.Value.ValueKind != JsonValueKind.String)
                        {
                            return Fail(400, $"line {rowCount - 1}: tenantId must be a string.");
                        }
                        rowTenant = property.Value.GetString();
                    }
                    else if (string.Equals(property.Name, "key", StringComparison.Ordinal)
                        || string.Equals(property.Name, table.JoinColumn, StringComparison.Ordinal))
                    {
                        if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                        {
                            return Fail(400, $"line {rowCount - 1}: key must be a string or number.");
                        }
                        rowKey = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : property.Value.GetRawText();
                    }
                    else if (table.HasAttribute(property.Name))
                    {
                        string val = property.Value.ValueKind switch
                        {
                            JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                            JsonValueKind.Null => string.Empty,
                            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                            _ => "\u0000",
                        };
                        if (val == "\u0000")
                        {
                            return Fail(400, $"line {rowCount - 1}: attribute '{property.Name}' must be a scalar JSON value.");
                        }
                        if (val.Length > ReferenceTableRegistry.MaxValueLength)
                        {
                            return Fail(400, $"line {rowCount - 1}: attribute '{property.Name}' exceeds {ReferenceTableRegistry.MaxValueLength} characters.");
                        }
                        attrs.Add((property.Name, val));
                    }
                    else
                    {
                        return Fail(400, $"line {rowCount - 1}: '{property.Name}' is not a declared attribute of '{table.Name}'.");
                    }
                }

                string tenantId = !string.IsNullOrWhiteSpace(rowTenant) ? rowTenant.Trim() : defaultTenant;
                if (!TryValidateToken(tenantId, allowEmpty: false, "tenantId", rowCount - 1, out string? tenantError))
                {
                    return Fail(400, tenantError);
                }

                string keyValue = rowKey?.Trim() ?? string.Empty;
                if (!TryValidateToken(keyValue, allowEmpty: false, "key", rowCount - 1, out string? keyError))
                {
                    return Fail(400, keyError);
                }

                if (attrs.Count == 0)
                {
                    return Fail(400, $"line {rowCount - 1}: provide at least one declared attribute.");
                }

                foreach ((string attrName, string attrValue) in attrs)
                {
                    rows.Add(new ReferenceAttributeRow
                    {
                        TenantId = tenantId,
                        TableName = table.Name,
                        Attribute = attrName,
                        KeyValue = keyValue,
                        Value = attrValue,
                    });
                }
            }
            catch (JsonException)
            {
                return Fail(400, $"line {rowCount - 1}: invalid JSON.");
            }
            catch (DecoderFallbackException)
            {
                return Fail(400, $"line {rowCount - 1}: invalid UTF-8.");
            }
        }

        if (rowCount == 0)
        {
            return Fail(400, "Provide at least one reference row.");
        }

        return new ReferenceUpsertParseResult(true, 200, null, projectId, rowCount, rows);
    }

    private static bool TryValidateToken(string value, bool allowEmpty, string field, int rowIndex, out string? error)
    {
        if (!TryValidateScalar(value, allowEmpty))
        {
            error = $"rows[{rowIndex}].{field} must be 1 to {ReferenceTableRegistry.MaxKeyLength} printable characters.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryValidateScalar(string value, bool allowEmpty) =>
        (allowEmpty || value.Length > 0)
        && value.Length <= ReferenceTableRegistry.MaxKeyLength
        && !HasControlChar(value);

    private static bool HasControlChar(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index]))
            {
                return true;
            }
        }

        return false;
    }

    private static ReferenceUpsertParseResult Fail(int statusCode, string? message) =>
        new(false, statusCode, message, string.Empty, 0, Array.Empty<ReferenceAttributeRow>());
}
