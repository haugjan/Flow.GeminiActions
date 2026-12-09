using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using Flow.GeminiActions.Settings;

namespace Flow.GeminiActions.GeminiClient;

// Model fallback, hedged requests and peak-hour cooldown.
internal sealed partial class GeminiClient
{
    internal static readonly TimeSpan BusyCooldown = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan SlowCooldown = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan UnavailableCooldown = TimeSpan.FromMinutes(60);

    // Cooldowns live per settings instance (one per plugin in production), so they
    // are shared by the quick actions and the editor window.
    // Value: model -> Environment.TickCount64 when its cooldown ends.
    private static readonly ConditionalWeakTable<
        PluginSettings,
        ConcurrentDictionary<string, long>
    > CooldownTables = new();

    private static readonly object DiagNoteLock = new();

    private ConcurrentDictionary<string, long> Cooldowns =>
        CooldownTables.GetValue(
            settings,
            _ => new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        );

    /// <summary>Models currently cooling down (for tests and diagnostics).</summary>
    internal IReadOnlyCollection<string> CoolingDown =>
        Cooldowns.Where(kv => kv.Value > Environment.TickCount64).Select(kv => kv.Key).ToList();

    /// <summary>
    /// Tries the models in order. A model that fails with a retryable error hands over
    /// to the next one immediately; a model that is merely slow gets a parallel
    /// "hedge" request to the next model after <see cref="PluginSettings.HedgeDelayMs"/>.
    /// The first successful answer wins and the rest are cancelled.
    /// </summary>
    private async Task<string> RunChainAsync(
        string instruction,
        string text,
        Action<string>? onStatus,
        CancellationToken token
    )
    {
        var models = ModelChain();
        using var chainCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = new List<Task<string>>();
        var modelOf = new Dictionary<Task<string>, string>();
        var next = 0;
        Exception? lastError = null;
        var hedgeMs = Math.Clamp(settings.HedgeDelayMs, 0, 60_000);

        void StartNext()
        {
            var model = models[next++];
            if (next > 1)
                onStatus?.Invoke(model);
            var task = CallModelAsync(model, instruction, text, chainCts.Token);
            running.Add(task);
            modelOf[task] = model;
        }

        try
        {
            StartNext();
            while (running.Count > 0)
            {
                var hedgeTimer =
                    next < models.Count && hedgeMs > 0
                        ? Task.Delay(hedgeMs, chainCts.Token)
                        : Task.Delay(Timeout.Infinite, chainCts.Token);

                var finished = await Task.WhenAny(running.Append(hedgeTimer)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (finished == hedgeTimer)
                {
                    StartNext();
                    continue;
                }

                var call = (Task<string>)finished;
                var model = modelOf[call];
                running.Remove(call);

                if (call.IsCompletedSuccessfully)
                {
                    Cooldowns.TryRemove(model, out _);
                    // Models still running were started earlier and are slower.
                    foreach (var loser in running)
                        Cool(modelOf[loser], SlowCooldown);
                    return call.Result;
                }

                lastError = call.Exception?.GetBaseException() ?? new OperationCanceledException();
                if (!IsFailoverable(lastError))
                    throw lastError;

                Cool(model, IsRetryableError(lastError) ? BusyCooldown : UnavailableCooldown);

                // Fail over right away instead of waiting for the hedge timer.
                if (next < models.Count)
                    StartNext();
            }

            throw lastError ?? new InvalidOperationException("No Gemini model configured.");
        }
        finally
        {
            chainCts.Cancel();
            foreach (var t in running)
                _ = t.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private async Task<string> CallModelAsync(
        string model,
        string instruction,
        string text,
        CancellationToken token
    )
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await CallAsync(model, instruction, text, token).ConfigureAwait(false);
            WriteDiagNote($"{model} answered in {sw.ElapsedMilliseconds} ms");
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // HttpClient timeout: report it as a timeout so the chain fails over.
            WriteDiagNote($"{model} timed out after {sw.ElapsedMilliseconds} ms");
            throw new TimeoutException($"{model} did not answer in time.");
        }
    }

    /// <summary>Main model, then fallbacks; models cooling down go last.</summary>
    private List<string> ModelChain()
    {
        var chain = new List<string>();
        foreach (var m in new[] { settings.Model }.Concat(settings.FallbackModels ?? []))
        {
            var model = m?.Trim();
            if (!string.IsNullOrEmpty(model) && !chain.Contains(model, StringComparer.OrdinalIgnoreCase))
                chain.Add(model);
        }
        if (chain.Count == 0)
            chain.Add(new PluginSettings().Model);

        var now = Environment.TickCount64;
        return chain
            .OrderBy(m => Cooldowns.TryGetValue(m, out var until) && until > now ? 1 : 0)
            .ToList();
    }

    private void Cool(string model, TimeSpan duration)
    {
        var until = Environment.TickCount64 + (long)duration.TotalMilliseconds;
        Cooldowns.AddOrUpdate(model, until, (_, old) => Math.Max(old, until));
        WriteDiagNote($"cooldown {model} for {duration.TotalMinutes:0} min");
    }

    private static bool IsRetryableError(Exception ex) =>
        ex switch
        {
            HttpRequestException { StatusCode: { } status } => status
                is HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.GatewayTimeout,
            HttpRequestException => true, // network error, no status
            TimeoutException => true,
            _ => false,
        };

    // Errors where another model may still work: overload, quota, timeouts, a model
    // that is gone or not available on this key (404 / 400), or an empty answer.
    // Auth errors (401/403) are not: every model would fail the same way.
    private static bool IsFailoverable(Exception ex) =>
        IsRetryableError(ex)
        || ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.BadRequest }
        || ex is InvalidOperationException;

    private static void WriteDiagNote(string note)
    {
        try
        {
            lock (DiagNoteLock)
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
}
