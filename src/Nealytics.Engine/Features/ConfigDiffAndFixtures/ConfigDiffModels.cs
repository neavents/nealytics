namespace Nealytics.Engine.Features.ConfigDiffAndFixtures;

using System.Collections.Generic;
using System.Text.Json.Serialization;

public sealed class ConfigDiffChangeItem
{
    public string Category { get; init; } = string.Empty;
    public string Severity { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
}

public sealed class ConfigDiffResponse
{
    public bool CompatibleWithLiveReload { get; init; }
    public bool RequiresStorageMigration { get; init; }
    public bool RequiresRestart { get; init; }
    public IReadOnlyList<string> BlockingReasons { get; init; } = [];
    public IReadOnlyList<ConfigDiffChangeItem> Changes { get; init; } = [];
}

public sealed class ConfigDiffWrapperPayload
{
    [JsonPropertyName("TelemetryEngine")]
    public Nealytics.Engine.Infrastructure.Configuration.TelemetryEngineOptions? TelemetryEngine { get; init; }
}
