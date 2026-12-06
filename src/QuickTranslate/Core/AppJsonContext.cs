using System.Text.Json.Serialization;

namespace QuickTranslate.Core;

internal sealed record DeepSeekRequest(
    string Model,
    double Temperature,
    bool Stream,
    ChatMessage[] Messages,
    [property: JsonPropertyName("reasoning_effort")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ReasoningEffort = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(DeepSeekRequest))]
internal sealed partial class AppJsonContext : JsonSerializerContext;
