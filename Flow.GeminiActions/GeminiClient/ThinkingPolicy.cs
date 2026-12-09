using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Flow.GeminiActions.GeminiClient;

internal enum ThinkingMode
{
    None,
    Budget0,
    Minimal,
    Low,
}

/// <summary>
/// Picks the "turn thinking off" config each model accepts. Gemini 2.x uses
/// <c>thinkingBudget: 0</c>; Gemini 3+ rejects that with 400 INVALID_ARGUMENT and
/// expects <c>thinkingLevel</c> instead; Gemini 4 also rejects <c>"minimal"</c>.
/// If a model still rejects the config, the caller steps down and the result is
/// remembered for that model.
/// </summary>
internal static class ThinkingPolicy
{
    private static readonly Regex MajorVersion = new(
        @"gemini-(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly ConcurrentDictionary<string, ThinkingMode> Learned = new(
        StringComparer.OrdinalIgnoreCase
    );

    public static ThinkingMode For(string model)
    {
        if (Learned.TryGetValue(model, out var learned))
            return learned;

        var match = MajorVersion.Match(model);
        if (!match.Success)
            return ThinkingMode.Minimal; // aliases such as gemini-flash-lite-latest

        return int.Parse(match.Groups[1].Value) switch
        {
            < 3 => ThinkingMode.Budget0,
            3 => ThinkingMode.Minimal,
            _ => ThinkingMode.Low,
        };
    }

    /// <summary>
    /// If <paramref name="ex"/> is the model rejecting our thinking config, moves
    /// <paramref name="mode"/> one step down (minimal → low → omitted), remembers it
    /// and returns true so the caller retries.
    /// </summary>
    public static bool TryStepDown(string model, HttpRequestException ex, ref ThinkingMode mode)
    {
        if (
            ex.StatusCode != HttpStatusCode.BadRequest
            || !ex.Message.Contains("thinking", StringComparison.OrdinalIgnoreCase)
            || mode == ThinkingMode.None
        )
            return false;

        mode = mode switch
        {
            ThinkingMode.Budget0 => ThinkingMode.Minimal,
            ThinkingMode.Minimal => ThinkingMode.Low,
            _ => ThinkingMode.None,
        };
        Learned[model] = mode;
        return true;
    }

    public static GeminiGenerationConfig? ToGenerationConfig(ThinkingMode mode) =>
        mode switch
        {
            ThinkingMode.None => null,
            ThinkingMode.Budget0 => new(ThinkingConfig: new GeminiThinkingConfig(ThinkingBudget: 0)),
            ThinkingMode.Minimal => new(ThinkingConfig: new GeminiThinkingConfig(ThinkingLevel: "minimal")),
            _ => new(ThinkingConfig: new GeminiThinkingConfig(ThinkingLevel: "low")),
        };
}
