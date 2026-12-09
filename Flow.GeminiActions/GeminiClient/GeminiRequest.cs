using System.Text.Json.Serialization;

namespace Flow.GeminiActions.GeminiClient;

internal sealed record GeminiRequest(
    [property: JsonPropertyName("system_instruction")] GeminiContent SystemInstruction,
    [property: JsonPropertyName("contents")] IReadOnlyList<GeminiContent> Contents,
    [property: JsonPropertyName("generationConfig"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GeminiGenerationConfig? GenerationConfig = null
);

internal sealed record GeminiGenerationConfig(
    [property: JsonPropertyName("thinkingConfig")] GeminiThinkingConfig? ThinkingConfig = null
);

internal sealed record GeminiThinkingConfig(
    [property: JsonPropertyName("thinkingBudget"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ThinkingBudget = null,
    [property: JsonPropertyName("thinkingLevel"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ThinkingLevel = null
);

internal sealed record GeminiContent(
    [property: JsonPropertyName("parts")] IReadOnlyList<GeminiPart> Parts
);

internal sealed record GeminiPart(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("thought"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Thought = false
);
