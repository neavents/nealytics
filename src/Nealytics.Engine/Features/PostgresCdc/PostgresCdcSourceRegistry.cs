namespace Nealytics.Engine.Features.PostgresCdc;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using Nealytics.Engine.Features.SourceMapping;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Security;

internal sealed class CompiledPostgresCdcTableBinding
{
    public string Schema { get; init; } = string.Empty;
    public string Table { get; init; } = string.Empty;
    public string[] KeyColumns { get; init; } = [];
    public string TargetKind { get; init; } = "events";
    public SourceRecordMapping? EventMapping { get; init; }
    public string? TimestampColumn { get; init; }
    public bool IncludeDeletes { get; init; }
    public ReferenceTable? ReferenceTable { get; init; }
    public string TenantIdColumn { get; init; } = string.Empty;
    public string StaticTenantId { get; init; } = string.Empty;
    public string KeyColumn { get; init; } = string.Empty;
    public FrozenDictionary<string, string> AttributeColumns { get; init; } = FrozenDictionary<string, string>.Empty;
    public string DeleteMode { get; init; } = "clear_attributes";
    public string[] SelectColumns { get; init; } = [];
}

internal sealed class CompiledPostgresCdcSource
{
    public string Name { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public IngestionKeyPolicy Policy { get; init; } = null!;
    public ProjectContext Project { get; init; } = null!;
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public string Database { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    public string SslMode { get; init; } = "verify-full";
    public string? SslCaLocation { get; init; }
    public string SlotName { get; init; } = string.Empty;
    public string PublicationName { get; init; } = string.Empty;
    public bool AutoCreateSlot { get; init; }
    public string SnapshotMode { get; init; } = "initial";
    public int SnapshotBatchSize { get; init; }
    public int PollIdleMs { get; init; }
    public string PoisonPolicy { get; init; } = "stop";
    public IReadOnlyList<CompiledPostgresCdcTableBinding> Tables { get; init; } = [];
    public FrozenDictionary<(string Schema, string Table), CompiledPostgresCdcTableBinding> TableMap { get; init; } =
        FrozenDictionary<(string, string), CompiledPostgresCdcTableBinding>.Empty;
}

internal sealed class PostgresCdcSourceRegistry
{
    public const int MaxSources = 16;
    public const int MaxTablesPerSource = 32;

    private readonly FrozenDictionary<string, CompiledPostgresCdcSource> _sources;

    public PostgresCdcSourceRegistry(
        TelemetryEngineOptions options,
        ApiKeyValidator keys,
        ProjectCatalog projects)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(projects);

        if (options.PostgresCdcSources is null || options.PostgresCdcSources.Count > MaxSources)
        {
            throw new InvalidOperationException("PostgresCdcSources accepts at most 16 declarations.");
        }
        if (!options.EnablePostgresCdc && options.PostgresCdcSources.Count != 0)
        {
            throw new InvalidOperationException("PostgresCdcSources requires EnablePostgresCdc to be enabled.");
        }

        Dictionary<string, CompiledPostgresCdcSource> compiled = new(StringComparer.Ordinal);
        bool hasEventTarget = false;

        for (int index = 0; index < options.PostgresCdcSources.Count; index++)
        {
            PostgresCdcSourceOptions? decl = options.PostgresCdcSources[index];
            if (decl is null || !IsValidSourceToken(decl.Name) || compiled.ContainsKey(decl.Name))
            {
                throw new InvalidOperationException($"PostgresCdcSources[{index}] has a missing, invalid or duplicate Name.");
            }
            if (!decl.Enabled)
            {
                continue;
            }
            CompiledPostgresCdcSource entry = CompileSource(decl, options, keys, projects);
            if (entry.Tables.Any(table => table.TargetKind == "events"))
            {
                hasEventTarget = true;
            }
            compiled.Add(entry.Name, entry);
        }

        if (hasEventTarget && options.EnableAnalyticsRollupPlanning && options.AnalyticsRollupSourceIsAppendOnly)
        {
            throw new InvalidOperationException(
                "PostgreSQL CDC event ingestion cannot qualify the append-only analytics rollup assertion.");
        }

        _sources = compiled.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public int Count => _sources.Count;

    public IEnumerable<CompiledPostgresCdcSource> All => _sources.Values;

    public CompiledPostgresCdcSource? Find(string name, string projectId) =>
        _sources.TryGetValue(name, out CompiledPostgresCdcSource? source)
        && string.Equals(source.ProjectId, projectId, StringComparison.Ordinal)
            ? source
            : null;

    public SourceRecordMapping? FindEventMappingForQuarantine(string projectId, string sourceName)
    {
        int colon = sourceName.IndexOf(':');
        if (colon <= 0 || colon >= sourceName.Length - 1)
        {
            return null;
        }
        string cdcName = sourceName[..colon];
        string relFull = sourceName[(colon + 1)..];
        int dot = relFull.IndexOf('.');
        if (dot <= 0 || dot >= relFull.Length - 1)
        {
            return null;
        }
        string schema = relFull[..dot];
        string table = relFull[(dot + 1)..];
        CompiledPostgresCdcSource? src = Find(cdcName, projectId);
        if (src is null)
        {
            return null;
        }
        return src.TableMap.TryGetValue((schema, table), out CompiledPostgresCdcTableBinding? binding)
            ? binding.EventMapping
            : null;
    }

    private static CompiledPostgresCdcSource CompileSource(
        PostgresCdcSourceOptions decl,
        TelemetryEngineOptions engineOptions,
        ApiKeyValidator keys,
        ProjectCatalog projects)
    {
        if (string.IsNullOrWhiteSpace(decl.ProjectId)
            || decl.ProjectId.Length > 256
            || !keys.TryResolve(decl.ProjectKey, out IngestionKeyPolicy? policy)
            || !policy.IsServer
            || !string.Equals(policy.PinnedProject, decl.ProjectId.Trim(), StringComparison.Ordinal)
            || !policy.PermitsProject(decl.ProjectId.Trim()))
        {
            throw new InvalidOperationException($"PostgreSQL CDC source '{decl.Name}' requires a matching server ProjectKey.");
        }
        ProjectContext? project = projects.Resolve(decl.ProjectId.Trim());
        if (project is null)
        {
            throw new InvalidOperationException($"PostgreSQL CDC source '{decl.Name}' references unknown project '{decl.ProjectId}'.");
        }
        if (string.IsNullOrWhiteSpace(decl.Host) || decl.Host.Length > 256
            || decl.Port is < 1 or > 65_535
            || string.IsNullOrWhiteSpace(decl.Database) || decl.Database.Length > 128
            || string.IsNullOrWhiteSpace(decl.Username) || decl.Username.Length > 128
            || decl.Password is null || decl.Password.Length > 512)
        {
            throw new InvalidOperationException($"PostgreSQL CDC source '{decl.Name}' endpoint or credentials are invalid.");
        }
        if (decl.SslMode is not ("verify-full" or "require" or "disable")
            || (decl.SslMode == "disable" && !decl.AllowInsecurePlaintext))
        {
            throw new InvalidOperationException($"PostgreSQL CDC source '{decl.Name}' TLS configuration is invalid.");
        }
        if (!IsValidPgIdentifier(decl.SlotName) || !IsValidPgIdentifier(decl.PublicationName))
        {
            throw new InvalidOperationException($"PostgreSQL CDC source '{decl.Name}' SlotName or PublicationName is invalid.");
        }
        if (decl.SnapshotMode is not ("initial" or "never")
            || decl.SnapshotBatchSize is < 1 or > 10_000
            || decl.PollIdleMs is < 50 or > 30_000)
        {
            throw new InvalidOperationException($"PostgreSQL CDC source '{decl.Name}' snapshot or poll settings are out of bounds.");
        }
        if (decl.PoisonPolicy is not ("stop" or "quarantine")
            || (decl.PoisonPolicy == "quarantine" && !engineOptions.EnableQuarantine))
        {
            throw new InvalidOperationException($"PostgreSQL CDC source '{decl.Name}' PoisonPolicy configuration is invalid.");
        }
        if (decl.Tables is null || decl.Tables.Count is < 1 or > MaxTablesPerSource)
        {
            throw new InvalidOperationException($"PostgreSQL CDC source '{decl.Name}' requires 1 to 32 table bindings.");
        }

        List<CompiledPostgresCdcTableBinding> bindings = new(decl.Tables.Count);
        Dictionary<(string Schema, string Table), CompiledPostgresCdcTableBinding> tableMap = [];
        foreach (PostgresCdcTableBindingOptions tableDecl in decl.Tables)
        {
            CompiledPostgresCdcTableBinding binding = CompileBinding(decl.Name, project, tableDecl);
            if (!tableMap.TryAdd((binding.Schema, binding.Table), binding))
            {
                throw new InvalidOperationException($"PostgreSQL CDC source '{decl.Name}' declares duplicate table binding '{binding.Schema}.{binding.Table}'.");
            }
            bindings.Add(binding);
        }

        return new CompiledPostgresCdcSource
        {
            Name = decl.Name,
            ProjectId = decl.ProjectId.Trim(),
            Policy = policy,
            Project = project,
            Host = decl.Host.Trim(),
            Port = decl.Port,
            Database = decl.Database.Trim(),
            Username = decl.Username.Trim(),
            Password = decl.Password,
            SslMode = decl.SslMode,
            SslCaLocation = string.IsNullOrWhiteSpace(decl.SslCaLocation) ? null : decl.SslCaLocation.Trim(),
            SlotName = decl.SlotName,
            PublicationName = decl.PublicationName,
            AutoCreateSlot = decl.AutoCreateSlot,
            SnapshotMode = decl.SnapshotMode,
            SnapshotBatchSize = decl.SnapshotBatchSize,
            PollIdleMs = decl.PollIdleMs,
            PoisonPolicy = decl.PoisonPolicy,
            Tables = bindings,
            TableMap = tableMap.ToFrozenDictionary(),
        };
    }

    private static CompiledPostgresCdcTableBinding CompileBinding(
        string sourceName,
        ProjectContext project,
        PostgresCdcTableBindingOptions? tableDecl)
    {
        if (tableDecl is null
            || !IsValidPgIdentifier(tableDecl.Schema)
            || !IsValidPgIdentifier(tableDecl.Table)
            || tableDecl.KeyColumns is null
            || tableDecl.KeyColumns.Count is < 1 or > 8)
        {
            throw new InvalidOperationException($"PostgreSQL CDC source '{sourceName}' table binding requires valid Schema, Table and 1..8 KeyColumns.");
        }
        HashSet<string> keySet = new(StringComparer.Ordinal);
        foreach (string keyCol in tableDecl.KeyColumns)
        {
            if (!IsValidPgIdentifier(keyCol) || !keySet.Add(keyCol))
            {
                throw new InvalidOperationException($"PostgreSQL CDC source '{sourceName}' has invalid or duplicate KeyColumns entry.");
            }
        }

        if (tableDecl.TargetKind == "events")
        {
            if (tableDecl.SourceMapping is null)
            {
                throw new InvalidOperationException($"PostgreSQL CDC event binding '{tableDecl.Schema}.{tableDecl.Table}' requires SourceMapping.");
            }
            SourceRecordMapping compiledMapping = SourceRecordMapping.Compile(tableDecl.SourceMapping);
            string? tsCol = tableDecl.SourceMapping.Fields.TryGetValue("timestamp", out SourceFieldOptions? tsField)
                && tsField.Path is { Length: 1 }
                ? tsField.Path[0]
                : null;
            return new CompiledPostgresCdcTableBinding
            {
                Schema = tableDecl.Schema,
                Table = tableDecl.Table,
                KeyColumns = [.. tableDecl.KeyColumns],
                TargetKind = "events",
                EventMapping = compiledMapping,
                TimestampColumn = tsCol,
                IncludeDeletes = tableDecl.IncludeDeletes,
                SelectColumns = ["*"],
            };
        }

        if (tableDecl.TargetKind != "reference_table")
        {
            throw new InvalidOperationException($"PostgreSQL CDC table binding '{tableDecl.Schema}.{tableDecl.Table}' has invalid TargetKind.");
        }

        ReferenceTable? refTable = project.ReferenceTables?.Find(tableDecl.ReferenceTable);
        if (refTable is null)
        {
            throw new InvalidOperationException($"PostgreSQL CDC table binding references undeclared ReferenceTable '{tableDecl.ReferenceTable}'.");
        }
        bool hasCol = !string.IsNullOrWhiteSpace(tableDecl.TenantIdColumn);
        bool hasStatic = !string.IsNullOrWhiteSpace(tableDecl.StaticTenantId);
        if (hasCol == hasStatic)
        {
            throw new InvalidOperationException("PostgreSQL CDC reference_table binding requires exactly one of TenantIdColumn or StaticTenantId.");
        }
        if (hasCol && !IsValidPgIdentifier(tableDecl.TenantIdColumn))
        {
            throw new InvalidOperationException("PostgreSQL CDC TenantIdColumn must be a valid identifier.");
        }
        if (hasStatic && (tableDecl.StaticTenantId.Trim().Length > 256 || tableDecl.StaticTenantId.Any(char.IsControl)))
        {
            throw new InvalidOperationException("PostgreSQL CDC StaticTenantId is invalid.");
        }
        string keyColumn = string.IsNullOrWhiteSpace(tableDecl.KeyColumn) ? tableDecl.KeyColumns[0] : tableDecl.KeyColumn;
        if (!IsValidPgIdentifier(keyColumn) || tableDecl.DeleteMode is not ("clear_attributes" or "ignore"))
        {
            throw new InvalidOperationException("PostgreSQL CDC reference_table KeyColumn or DeleteMode is invalid.");
        }
        if (tableDecl.AttributeColumns is null || tableDecl.AttributeColumns.Count == 0)
        {
            throw new InvalidOperationException("PostgreSQL CDC reference_table requires at least one AttributeColumns mapping.");
        }

        Dictionary<string, string> attrs = new(StringComparer.Ordinal);
        HashSet<string> selectCols = new(StringComparer.Ordinal);
        foreach (string k in tableDecl.KeyColumns)
        {
            selectCols.Add(k);
        }
        selectCols.Add(keyColumn);
        if (hasCol)
        {
            selectCols.Add(tableDecl.TenantIdColumn);
        }
        foreach (KeyValuePair<string, string> pair in tableDecl.AttributeColumns)
        {
            if (!refTable.HasAttribute(pair.Key) || !IsValidPgIdentifier(pair.Value))
            {
                throw new InvalidOperationException(
                    $"PostgreSQL CDC AttributeColumns entry '{pair.Key} -> {pair.Value}' does not match declared reference table '{refTable.Name}'.");
            }
            attrs[pair.Key] = pair.Value;
            selectCols.Add(pair.Value);
        }

        return new CompiledPostgresCdcTableBinding
        {
            Schema = tableDecl.Schema,
            Table = tableDecl.Table,
            KeyColumns = [.. tableDecl.KeyColumns],
            TargetKind = "reference_table",
            ReferenceTable = refTable,
            TenantIdColumn = hasCol ? tableDecl.TenantIdColumn : string.Empty,
            StaticTenantId = hasStatic ? tableDecl.StaticTenantId.Trim() : string.Empty,
            KeyColumn = keyColumn,
            AttributeColumns = attrs.ToFrozenDictionary(StringComparer.Ordinal),
            DeleteMode = tableDecl.DeleteMode,
            SelectColumns = selectCols.OrderBy(col => col, StringComparer.Ordinal).ToArray(),
        };
    }

    internal static bool IsValidSourceToken(string? name) =>
        !string.IsNullOrEmpty(name)
        && name.Length <= 64
        && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    internal static bool IsValidPgIdentifier(string? identifier)
    {
        if (string.IsNullOrEmpty(identifier) || identifier.Length > 63)
        {
            return false;
        }
        if (!(char.IsAsciiLetter(identifier[0]) || identifier[0] == '_'))
        {
            return false;
        }
        for (int i = 1; i < identifier.Length; i++)
        {
            char ch = identifier[i];
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_'))
            {
                return false;
            }
        }
        return true;
    }
}
