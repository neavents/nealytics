namespace Nealytics.Engine.Features.UpsertReferenceTable;

using System.Collections.Generic;

public sealed class ReferenceTableUpsertPayload
{
    public string ProjectId { get; init; } = string.Empty;

    public string TenantId { get; init; } = string.Empty;

    public List<ReferenceTableRowInput>? Rows { get; init; }
}

public sealed class ReferenceTableRowInput
{
    public string Key { get; init; } = string.Empty;

    public string? TenantId { get; init; }

    public Dictionary<string, string?>? Attributes { get; init; }
}

public sealed class ReferenceTableUpsertResponse
{
    public string Table { get; init; } = string.Empty;

    public int Keys { get; init; }

    public int Values { get; init; }
}

public readonly struct ReferenceAttributeRow
{
    public string TenantId { get; init; }
    public string TableName { get; init; }
    public string Attribute { get; init; }
    public string KeyValue { get; init; }
    public string Value { get; init; }
}
