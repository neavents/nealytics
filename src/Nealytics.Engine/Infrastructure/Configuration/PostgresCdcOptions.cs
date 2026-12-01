namespace Nealytics.Engine.Infrastructure.Configuration;

using System.Collections.Generic;

public sealed class PostgresCdcTableBindingOptions
{
    public string Schema { get; set; } = "public";
    public string Table { get; set; } = string.Empty;
    public List<string> KeyColumns { get; set; } = [];
    public string TargetKind { get; set; } = "events";
    public SourceMappingOptions? SourceMapping { get; set; }
    public bool IncludeDeletes { get; set; }
    public string ReferenceTable { get; set; } = string.Empty;
    public string TenantIdColumn { get; set; } = string.Empty;
    public string StaticTenantId { get; set; } = string.Empty;
    public string KeyColumn { get; set; } = string.Empty;
    public Dictionary<string, string> AttributeColumns { get; set; } = [];
    public string DeleteMode { get; set; } = "clear_attributes";
}

public sealed class PostgresCdcSourceOptions
{
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 5_432;
    public string Database { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string SslMode { get; set; } = "verify-full";
    public bool AllowInsecurePlaintext { get; set; }
    public string? SslCaLocation { get; set; }
    public string SlotName { get; set; } = string.Empty;
    public string PublicationName { get; set; } = string.Empty;
    public bool AutoCreateSlot { get; set; } = true;
    public string SnapshotMode { get; set; } = "initial";
    public int SnapshotBatchSize { get; set; } = 500;
    public int PollIdleMs { get; set; } = 250;
    public string PoisonPolicy { get; set; } = "stop";
    public List<PostgresCdcTableBindingOptions> Tables { get; set; } = [];
}
