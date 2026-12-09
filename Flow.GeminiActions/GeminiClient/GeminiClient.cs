using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Flow.GeminiActions.Settings;

namespace Flow.GeminiActions.GeminiClient;

internal interface IGeminiClient
{
    Task<string> GenerateAsync(
        string instruction,
        string text,
        CancellationToken token,
        Func<TimeSpan, Task>? onOverloaded = null
    );

    /// <summary>Opens (or keeps alive) the pooled connection so the next call skips the handshake.</summary>
    void WarmUp();
}

internal sealed partial class GeminiClient(Func<HttpClient> httpClientFactory, PluginSettings settings)
    : IGeminiClient
{
    private static readonly string DiagLogPath = Path.Combine(
        Path.GetTempPath(),
        "GeminiActions-diagnostics.log"
    );

    // Delays between attempts on overload: 5 s before the second attempt,
    // 10 s before the third. Three attempts total.
    private static long _lastWarmUpTicks;

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
    ];

    // Thinking config learned at runtime for models that rejected the default one
    // (e.g. "Thinking level MINIMAL is not supported for this model").
    private static readonly ConcurrentDictionary<string, ThinkingMode> LearnedThinking = new(
        StringComparer.OrdinalIgnoreCase
    );

    public async Task<string> GenerateAsync(
        string instruction,
        string text,
        CancellationToken token,
        Func<TimeSpan, Task>? onOverloaded = null
    )
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException(
                "Gemini API key is missing. Open the plugin settings and paste your key."
            );

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await CallWithThinkingFallbackAsync(instruction, text, token)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
                when (onOverloaded is not null
                    && attempt < RetryDelays.Length
                    && IsRetryable(ex.StatusCode)
                )
            {
                await onOverloaded(RetryDelays[attempt]).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> CallWithThinkingFallbackAsync(
        string instruction,
        string text,
        CancellationToken token
    )
    {
        var model = settings.Model;
        var mode = ThinkingFor(model);
        while (true)
        {
            try
            {
                return await CallAsync(mode, instruction, text, token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
                when (ex.StatusCode == HttpStatusCode.BadRequest
                    && ex.Message.Contains("thinking", StringComparison.OrdinalIgnoreCase)
                    && mode != ThinkingMode.None
                )
            {
                // The model rejected our thinking config: step down and remember it.
                mode = mode switch
                {
                    ThinkingMode.Budget0 => ThinkingMode.Minimal,
                    ThinkingMode.Minimal => ThinkingMode.Low,
                    _ => ThinkingMode.None,
                };
                LearnedThinking[model] = mode;
            }
        }
    }

    internal enum ThinkingMode
    {
        None,
        Budget0,
        Minimal,
        Low,
    }

    [GeneratedRegex(@"gemini-(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex MajorVersionRegex();

    // Gemini 2.x disables thinking with thinkingBudget: 0, but Gemini 3+ rejects that
    // with 400 INVALID_ARGUMENT and expects thinkingLevel instead. Gemini 4 models
    // reject "minimal" and need "low".
    internal static ThinkingMode ThinkingFor(string model)
    {
        if (LearnedThinking.TryGetValue(model, out var learned))
            return learned;

        var match = MajorVersionRegex().Match(model);
        if (!match.Success)
            return ThinkingMode.Minimal; // aliases such as gemini-flash-lite-latest
        var major = int.Parse(match.Groups[1].Value);
        return major switch
        {
            < 3 => ThinkingMode.Budget0,
            3 => ThinkingMode.Minimal,
            _ => ThinkingMode.Low,
        };
    }

    private static GeminiThinkingConfig ToConfig(ThinkingMode mode) =>
        mode switch
        {
            ThinkingMode.Budget0 => new GeminiThinkingConfig(ThinkingBudget: 0),
            ThinkingMode.Minimal => new GeminiThinkingConfig(ThinkingLevel: "minimal"),
            _ => new GeminiThinkingConfig(ThinkingLevel: "low"),
        };

    private async Task<string> CallAsync(
        ThinkingMode mode,
        string instruction,
        string text,
        CancellationToken token
    )
    {
        var request = new GeminiRequest(
            SystemInstruction: new GeminiContent(Parts: [new GeminiPart(Text: instruction)]),
            Contents: [new GeminiContent(Parts: [new GeminiPart(Text: text)])],
            GenerationConfig: mode == ThinkingMode.None
                ? null
                : new GeminiGenerationConfig(ThinkingConfig: ToConfig(mode))
        );

        var requestJson = JsonSerializer.Serialize(request);
        var path = $"v1beta/models/{Uri.EscapeDataString(settings.Model)}:generateContent";

        // The shared HttpClient has no timeout of its own; apply the user's per request.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.Timeout.TotalSeconds, 5, 120)));

        var client = httpClientFactory();
        using var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(requestJson, Encoding.UTF8, "application/json"),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        message.Headers.Add("x-goog-api-key", settings.ApiKey);

        using var httpResponse = await client
            .SendAsync(message, timeoutCts.Token)
            .ConfigureAwait(false);

        var rawBody = await httpResponse
            .Content.ReadAsStringAsync(timeoutCts.Token)
            .ConfigureAwait(false);

        if (!httpResponse.IsSuccessStatusCode)
        {
            var detail = TryExtractErrorMessage(rawBody) ?? rawBody;
            WriteDiagLog(settings.Model, instruction, text, requestJson, (int)httpResponse.StatusCode, rawBody, error: detail);
            throw new HttpRequestException(
                $"Gemini API returned {(int)httpResponse.StatusCode} {httpResponse.StatusCode}: {detail}",
                inner: null,
                statusCode: httpResponse.StatusCode
            );
        }

        var data = JsonSerializer.Deserialize<GeminiResponse>(rawBody);

        if (data?.Error is { } err)
        {
            WriteDiagLog(settings.Model, instruction, text, requestJson, (int)httpResponse.StatusCode, rawBody, error: err.Message);
            throw new HttpRequestException($"Gemini API error: {err.Message}");
        }

        var output = data?.FirstText();

        WriteDiagLog(settings.Model, instruction, text, requestJson, (int)httpResponse.StatusCode, rawBody, output: output);

        if (string.IsNullOrWhiteSpace(output))
            throw new InvalidOperationException("Gemini returned an empty response.");

        return output.Trim();
    }

    public void WarmUp()
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            return;

        // At most once every 45 s: enough to keep the pooled connection alive.
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastWarmUpTicks);
        if (last != 0 && now - last < 45_000)
            return;
        if (Interlocked.CompareExchange(ref _lastWarmUpTicks, now, last) != last)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Get, "v1beta/models?pageSize=1")
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };
                message.Headers.Add("x-goog-api-key", settings.ApiKey);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var _ = await httpClientFactory()
                    .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best effort only
            }
        });
    }

    private static bool IsRetryable(HttpStatusCode? status) =>
        status is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests;

    private static string? TryExtractErrorMessage(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (
                doc.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("message", out var msg)
            )
                return msg.GetString();
        }
        catch
        {
            // ignore – fall back to raw body
        }
        return null;
    }

    private static void WriteDiagLog(
        string model,
        string instruction,
        string text,
        string requestJson,
        int statusCode,
        string rawResponse,
        string? output = null,
        string? error = null
    )
    {
        try
        {
            var fi = new FileInfo(DiagLogPath);
            if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                fi.Delete();

            var instrSnippet = instruction.Length > 120 ? instruction[..120] + "…" : instruction;
            var textSnippet = text.Length > 400 ? text[..400] + "…" : text;
            var entry =
                $"""
                [{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] model={model} status={statusCode}
                INSTRUCTION: {instrSnippet}
                TEXT ({text.Length} chars): {textSnippet}
                REQUEST: {requestJson}
                RESPONSE: {rawResponse}
                OUTPUT: {output ?? "(null)"}
                {(error is not null ? $"ERROR: {error}" : "")}
                ---
                """;

            File.AppendAllText(DiagLogPath, entry + Environment.NewLine);
        }
        catch
        {
            // Never let logging break the call
        }
    }
}
