namespace Nealytics.Engine.Features.OpenApiAndSdk;

using System.Collections.Generic;
using System.Text.Json.Serialization;

public sealed class OpenApiDocumentResponse
{
    public string Openapi { get; init; } = "3.1.0";
    public OpenApiInfo Info { get; init; } = new();
    public Dictionary<string, OpenApiPathItem> Paths { get; init; } = new();
    public OpenApiComponents Components { get; init; } = new();
}

public sealed class OpenApiInfo
{
    public string Title { get; init; } = "Nealytics Engine API";
    public string Version { get; init; } = "1.0.0";
    public string Description { get; init; } = string.Empty;
    [JsonPropertyName("x-nealytics-project")]
    public string ProjectId { get; init; } = "default";
    [JsonPropertyName("x-nealytics-config-revision")]
    public long ConfigRevision { get; init; } = 1;
}

public sealed class OpenApiPathItem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenApiOperation? Get { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenApiOperation? Post { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenApiOperation? Put { get; init; }
}

public sealed class OpenApiOperation
{
    public string OperationId { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public List<string> Tags { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<OpenApiParameter>? Parameters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenApiRequestBody? RequestBody { get; init; }
    public Dictionary<string, OpenApiResponseSpec> Responses { get; init; } = new();
    public List<Dictionary<string, List<string>>> Security { get; init; } = [];
}

public sealed class OpenApiParameter
{
    public string Name { get; init; } = string.Empty;
    public string In { get; init; } = "query";
    public bool Required { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
    public OpenApiSchema Schema { get; init; } = new();
}

public sealed class OpenApiRequestBody
{
    public bool Required { get; init; } = true;
    public Dictionary<string, OpenApiMediaType> Content { get; init; } = new();
}

public sealed class OpenApiMediaType
{
    public OpenApiSchema Schema { get; init; } = new();
}

public sealed class OpenApiResponseSpec
{
    public string Description { get; init; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, OpenApiMediaType>? Content { get; init; }
}

public sealed class OpenApiSchema
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Format { get; init; }
    [JsonPropertyName("$ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Ref { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Enum { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, OpenApiSchema>? Properties { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Required { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenApiSchema? Items { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenApiSchema? AdditionalProperties { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Minimum { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Maximum { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Default { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
    [JsonPropertyName("x-server-only")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? XServerOnly { get; init; }
}

public sealed class OpenApiComponents
{
    public Dictionary<string, OpenApiSchema> Schemas { get; init; } = new();
    public Dictionary<string, OpenApiSecurityScheme> SecuritySchemes { get; init; } = new();
}

public sealed class OpenApiSecurityScheme
{
    public string Type { get; init; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Scheme { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BearerFormat { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? In { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }
}

public sealed class DeveloperCliErrorResponse
{
    public bool Success { get; init; }
    public string Error { get; init; } = string.Empty;
}
