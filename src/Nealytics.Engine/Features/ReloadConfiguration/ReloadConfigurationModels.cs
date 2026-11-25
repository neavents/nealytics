namespace Nealytics.Engine.Features.ReloadConfiguration;

using System.Collections.Generic;
using System.Text.Json.Serialization;

public sealed record ReloadConfigurationResponse(
    long ConfigRevision,
    int Projects,
    bool StorageReconciled,
    string Status);

public sealed record ReloadErrorResponse(
    string Error,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Reasons = null);
