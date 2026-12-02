namespace Nealytics.Engine.Features.ValidateConfiguration;

using System.Text.Json.Serialization;

public sealed record ConfigurationValidationResponse(
    bool Valid,
    int Projects,
    bool KafkaEnabled,
    bool ImportJobsEnabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResourceBracket = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? MemoryMiB = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CpuCores = null);
