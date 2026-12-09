using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Flow.GeminiActions.Settings;

namespace Flow.GeminiActions.GeminiClient;

internal interface IGeminiClient
{
    Task<string> GenerateAsync(
        string instruction,
        string text,
        CancellationToken token,
        Func<TimeSpan, Task>? onOverloaded = null,
        Action<string>? onStatus = null
    );
}

internal sealed partial class GeminiClient(Func<HttpClient> httpClientFactory, PluginSettings settings)
    : IGeminiClient
{
    private static readonly string DiagLogPath = Path.Combine(
        Path.GetTempPath(),
        "GeminiActions-diagnostics.log"
    );

    // When every model in the chain is busy: wait 2 s before the second round,
    // 5 s before the third. Three rounds total. (Failover between models inside
    // a round is immediate; see GeminiClient.Fallback.cs.)
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
    ];

    public async Task<string> GenerateAsync(
        string instruction,
        string text,
        CancellationToken token,
        Func<TimeSpan, Task>? onOverloaded = null,
        Action<string>? onStatus = null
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
                return await RunChainAsync(instruction, text, onStatus, token).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (onOverloaded is not null
                    && attempt < RetryDelays.Length
                    && IsRetryableError(ex)
                    && !token.IsCancellationRequested
                )
            {
                await onOverloaded(RetryDelays[attempt]).ConfigureAwait(false);
            }
        }
    }

    private Task<string> CallAsync(string instruction, string text, CancellationToken token) =>
        CallAsync(settings.Model, instruction, text, token);

    private async Task<string> CallAsync(
        string model,
        string instruction,
        string text,
        CancellationToken token
    )
    {
        var thinking = ThinkingPolicy.For(model);
        while (true)
        {
            try
            {
                return await SendAsync(model, thinking, instruction, text, token)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
                when (ThinkingPolicy.TryStepDown(model, ex, ref thinking))
            {
                // The model rejected the thinking config; retry with the next one.
            }
        }
    }

    private async Task<string> SendAsync(
        string model,
        ThinkingMode thinking,
        string instruction,
        string text,
        CancellationToken token
    )
    {
        var request = new GeminiRequest(
            SystemInstruction: new GeminiContent(Parts: [new GeminiPart(Text: instruction)]),
            Contents: [new GeminiContent(Parts: [new GeminiPart(Text: text)])],
            GenerationConfig: ThinkingPolicy.ToGenerationConfig(thinking)
        );

        var requestJson = JsonSerializer.Serialize(request);
        var path = $"v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

        using var client = httpClientFactory();
        using var httpResponse = await client
            .PostAsJsonAsync(path, request, cancellationToken: token)
            .ConfigureAwait(false);

        var rawBody = await httpResponse
            .Content.ReadAsStringAsync(token)
            .ConfigureAwait(false);

        if (!httpResponse.IsSuccessStatusCode)
        {
            var detail = TryExtractErrorMessage(rawBody) ?? rawBody;
            WriteDiagLog(model, instruction, text, requestJson, (int)httpResponse.StatusCode, rawBody, error: detail);
            throw new HttpRequestException(
                $"Gemini API returned {(int)httpResponse.StatusCode} {httpResponse.StatusCode}: {detail}",
                inner: null,
                statusCode: httpResponse.StatusCode
            );
        }

        var data = JsonSerializer.Deserialize<GeminiResponse>(rawBody);

        if (data?.Error is { } err)
        {
            WriteDiagLog(model, instruction, text, requestJson, (int)httpResponse.StatusCode, rawBody, error: err.Message);
            throw new HttpRequestException($"Gemini API error: {err.Message}");
        }

        var output = data?.FirstText();

        WriteDiagLog(model, instruction, text, requestJson, (int)httpResponse.StatusCode, rawBody, output: output);

        if (string.IsNullOrWhiteSpace(output))
            throw new InvalidOperationException("Gemini returned an empty response.");

        return output.Trim();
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
