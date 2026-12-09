using System.Collections.Concurrent;
using System.Diagnostics;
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
        Func<TimeSpan, Task>? onOverloaded = null,
        Action<string>? onStatus = null
    );

    /// <summary>Opens (or keeps alive) the TLS connection so the next call skips the handshake.</summary>
    void WarmUp();
}

internal sealed partial class GeminiClient(Func<HttpClient> httpClientFactory, PluginSettings settings)
    : IGeminiClient
{
    private static readonly string DiagLogPath = Path.Combine(
        Path.GetTempPath(),
        "GeminiActions-diagnostics.log"
    );

    private static readonly object DiagLock = new();

    // When every model in the chain is overloaded, wait this long before another
    // full round. Only used when the caller passes onOverloaded.
    private static readonly TimeSpan[] RoundDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    // Thinking config learned at runtime for models that rejected the default one
    // (e.g. "Thinking level MINIMAL is not supported for this model").
    private static readonly ConcurrentDictionary<string, ThinkingMode> LearnedThinking = new(
        StringComparer.OrdinalIgnoreCase
    );

    private static long _lastWarmUpTicks;

    // Peak-hour memory: a model that was overloaded, rate-limited, timed out or lost
    // a hedge race is moved to the back of the chain until its cooldown ends, so the
    // next requests go straight to a model that is answering. Key = model, value =
    // Environment.TickCount64 when the cooldown ends.
    private readonly ConcurrentDictionary<string, long> _cooldownUntil = new(
        StringComparer.OrdinalIgnoreCase
    );

    internal static readonly TimeSpan BusyCooldown = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan SlowCooldown = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan UnavailableCooldown = TimeSpan.FromMinutes(60);

    /// <summary>Models currently cooling down (for tests and diagnostics).</summary>
    internal IReadOnlyCollection<string> CoolingDown =>
        _cooldownUntil.Where(kv => kv.Value > Environment.TickCount64).Select(kv => kv.Key).ToList();

    private void Cool(string model, TimeSpan duration)
    {
        var until = Environment.TickCount64 + (long)duration.TotalMilliseconds;
        _cooldownUntil.AddOrUpdate(model, until, (_, old) => Math.Max(old, until));
        WriteDiagNote($"cooldown {model} for {duration.TotalMinutes:0} min");
    }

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

        for (var round = 0; ; round++)
        {
            var models = ModelChain();
            try
            {
                return await RunRoundAsync(models, instruction, text, onStatus, token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
                when (onOverloaded is not null
                    && round < RoundDelays.Length
                    && IsRetryable(ex)
                    && !token.IsCancellationRequested
                )
            {
                await onOverloaded(RoundDelays[round]).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Tries the models in order. A model that fails with a retryable error hands over
    /// to the next one immediately; a model that is merely slow gets a parallel
    /// "hedge" request to the next model after <see cref="PluginSettings.HedgeDelayMs"/>.
    /// The first successful answer wins and the rest are cancelled.
    /// </summary>
    private async Task<string> RunRoundAsync(
        IReadOnlyList<string> models,
        string instruction,
        string text,
        Action<string>? onStatus,
        CancellationToken token
    )
    {
        using var roundCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = new List<Task<string>>();
        var modelOf = new Dictionary<Task<string>, string>();
        var next = 0;
        Exception? lastError = null;
        var hedgeDelay = TimeSpan.FromMilliseconds(Math.Clamp(settings.HedgeDelayMs, 0, 60_000));

        void StartNext()
        {
            var model = models[next++];
            if (next > 1)
                onStatus?.Invoke(model);
            var task = CallModelAsync(model, instruction, text, roundCts.Token);
            running.Add(task);
            modelOf[task] = model;
        }

        try
        {
            StartNext();
            while (running.Count > 0)
            {
                var canHedge = next < models.Count && settings.HedgeDelayMs > 0;
                var hedgeTimer = canHedge
                    ? Task.Delay(hedgeDelay, roundCts.Token)
                    : Task.Delay(Timeout.Infinite, roundCts.Token);

                var finished = await Task.WhenAny(running.Append(hedgeTimer)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (finished == hedgeTimer)
                {
                    StartNext();
                    continue;
                }

                var call = (Task<string>)finished;
                running.Remove(call);

                var callModel = modelOf[call];
                if (call.IsCompletedSuccessfully)
                {
                    _cooldownUntil.TryRemove(callModel, out _);
                    // Models still running were started earlier and are slower: demote them.
                    foreach (var loser in running)
                        Cool(modelOf[loser], SlowCooldown);
                    return call.Result;
                }

                lastError = call.Exception?.GetBaseException() ?? new OperationCanceledException();
                if (!IsFailoverable(lastError))
                    throw lastError;

                Cool(callModel, IsRetryable(lastError) ? BusyCooldown : UnavailableCooldown);

                // Fail over right away instead of waiting for the hedge timer.
                if (next < models.Count)
                    StartNext();
            }

            throw lastError ?? new InvalidOperationException("No Gemini model configured.");
        }
        finally
        {
            roundCts.Cancel();
            foreach (var t in running)
                _ = t.ContinueWith(
                    static t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted
                );
        }
    }

    private async Task<string> CallModelAsync(
        string model,
        string instruction,
        string text,
        CancellationToken token
    )
    {
        // Each attempt gets its own timeout so a hung request fails over instead of
        // eating the whole budget.
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        attemptCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.Timeout.TotalSeconds, 5, 120)));

        var mode = ThinkingFor(model);
        while (true)
        {
            try
            {
                return await CallAsync(model, mode, instruction, text, attemptCts.Token)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
                when (ex.StatusCode == HttpStatusCode.BadRequest
                    && ex.Message.Contains("thinking", StringComparison.OrdinalIgnoreCase)
                    && mode != ThinkingMode.None
                )
            {
                // Model rejected our thinking config: step down and remember it.
                mode = mode switch
                {
                    ThinkingMode.Budget0 => ThinkingMode.Minimal,
                    ThinkingMode.Minimal => ThinkingMode.Low,
                    _ => ThinkingMode.None,
                };
                LearnedThinking[model] = mode;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"{model} did not answer in time.");
            }
        }
    }

    private async Task<string> CallAsync(
        string model,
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
        var path = $"v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

        var client = httpClientFactory();
        using var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(requestJson, Encoding.UTF8, "application/json"),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        message.Headers.Add("x-goog-api-key", settings.ApiKey);

        var sw = Stopwatch.StartNew();
        using var httpResponse = await client
            .SendAsync(message, token)
            .ConfigureAwait(false);

        var rawBody = await httpResponse
            .Content.ReadAsStringAsync(token)
            .ConfigureAwait(false);
        sw.Stop();

        if (!httpResponse.IsSuccessStatusCode)
        {
            var detail = TryExtractErrorMessage(rawBody) ?? rawBody;
            WriteDiagLog(model, sw.ElapsedMilliseconds, instruction, text, requestJson, (int)httpResponse.StatusCode, rawBody, error: detail);
            throw new HttpRequestException(
                $"Gemini API returned {(int)httpResponse.StatusCode} {httpResponse.StatusCode}: {detail}",
                inner: null,
                statusCode: httpResponse.StatusCode
            );
        }

        var data = JsonSerializer.Deserialize<GeminiResponse>(rawBody);

        if (data?.Error is { } err)
        {
            WriteDiagLog(model, sw.ElapsedMilliseconds, instruction, text, requestJson, (int)httpResponse.StatusCode, rawBody, error: err.Message);
            throw new HttpRequestException($"Gemini API error: {err.Message}");
        }

        var output = data?.FirstText();

        WriteDiagLog(model, sw.ElapsedMilliseconds, instruction, text, requestJson, (int)httpResponse.StatusCode, rawBody, output: output);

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
        if (now - last < 45_000 && last != 0)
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

    private List<string> ModelChain()
    {
        var chain = new List<string>();
        void Add(string? m)
        {
            m = m?.Trim();
            if (!string.IsNullOrEmpty(m) && !chain.Contains(m, StringComparer.OrdinalIgnoreCase))
                chain.Add(m);
        }

        Add(settings.Model);
        foreach (var m in settings.FallbackModels ?? [])
            Add(m);
        if (chain.Count == 0)
            Add(PluginSettings.DefaultModel);

        // Healthy models first (keeping the configured order), cooling ones last.
        // If every model is cooling down, the configured order is used as is.
        var now = Environment.TickCount64;
        return chain
            .OrderBy(m => _cooldownUntil.TryGetValue(m, out var until) && until > now ? 1 : 0)
            .ToList();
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
            _ => ThinkingMode.Low, // Gemini 4 rejects MINIMAL
        };
    }

    private static GeminiThinkingConfig ToConfig(ThinkingMode mode) =>
        mode switch
        {
            ThinkingMode.Budget0 => new GeminiThinkingConfig(ThinkingBudget: 0),
            ThinkingMode.Minimal => new GeminiThinkingConfig(ThinkingLevel: "minimal"),
            _ => new GeminiThinkingConfig(ThinkingLevel: "low"),
        };

    private static bool IsRetryable(Exception ex) =>
        ex switch
        {
            HttpRequestException { StatusCode: { } s } => s
                is HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.GatewayTimeout,
            HttpRequestException => true, // network error, no status
            TimeoutException => true,
            _ => false,
        };

    // Errors where another model may still work: overload/quota/timeouts, plus a
    // model that is gone or unavailable on this key (404 / 400 model-specific).
    private static bool IsFailoverable(Exception ex) =>
        IsRetryable(ex)
        || ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.BadRequest }
        || ex is InvalidOperationException; // empty response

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

    private static void WriteDiagNote(string note)
    {
        try
        {
            lock (DiagLock)
                File.AppendAllText(
                    DiagLogPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {note}{Environment.NewLine}"
                );
        }
        catch
        {
            // Never let logging break the call
        }
    }

    private static void WriteDiagLog(
        string model,
        long elapsedMs,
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
            var instrSnippet = instruction.Length > 120 ? instruction[..120] + "…" : instruction;
            var textSnippet = text.Length > 400 ? text[..400] + "…" : text;
            var entry =
                $"""
                [{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] model={model} status={statusCode} elapsed={elapsedMs}ms
                INSTRUCTION: {instrSnippet}
                TEXT ({text.Length} chars): {textSnippet}
                REQUEST: {requestJson}
                RESPONSE: {rawResponse}
                OUTPUT: {output ?? "(null)"}
                {(error is not null ? $"ERROR: {error}" : "")}
                ---
                """;

            lock (DiagLock)
            {
                var fi = new FileInfo(DiagLogPath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                    fi.Delete();
                File.AppendAllText(DiagLogPath, entry + Environment.NewLine);
            }
        }
        catch
        {
            // Never let logging break the call
        }
    }
}
