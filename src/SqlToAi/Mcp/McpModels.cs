using System.Text.Json.Serialization;

namespace SqlToAi.Mcp;

public sealed class ToolDefinition
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    [JsonPropertyName("inputSchema")]
    public ToolInputSchema InputSchema { get; init; } = new();
}

public sealed class ToolInputSchema
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "object";

    [JsonPropertyName("properties")]
    public Dictionary<string, ToolParameterDefinition> Properties { get; init; } = [];

    [JsonPropertyName("required")]
    public IReadOnlyList<string> Required { get; init; } = [];
}

public sealed class ToolParameterDefinition
{
    [JsonPropertyName("type")]
    public string? Type { get; init; } = "string";

    [JsonPropertyName("anyOf")]
    public IReadOnlyList<ToolParameterDefinition>? AnyOf { get; init; }

    [JsonPropertyName("items")]
    public ToolParameterDefinition? Items { get; init; }

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;
}

public sealed class ToolCallParams
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("arguments")]
    public Dictionary<string, object?> Arguments { get; init; } = [];
}

public sealed class ToolCallResult
{
    [JsonPropertyName("content")]
    public IReadOnlyList<ToolContent> Content { get; init; } = [];

    [JsonPropertyName("isError")]
    public bool IsError { get; init; }

    public static ToolCallResult Success(string text) => new()
    {
        Content = [new ToolContent { Type = "text", Text = text }],
        IsError = false
    };

    public static ToolCallResult Failure(string errorCode, string message) => new()
    {
        Content = [new ToolContent { Type = "text", Text = $"[{errorCode}] {message}" }],
        IsError = true
    };
}

public sealed class ToolContent
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "text";

    [JsonPropertyName("text")]
    public string? Text { get; init; }
}
