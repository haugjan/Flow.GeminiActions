using System.Net.Http;
using Flow.GeminiActions.Settings;

namespace Flow.GeminiActions.GeminiClient;

/// <summary>
/// Opens (or keeps alive) the pooled connection to the Gemini API in the
/// background, so the request that follows skips the TCP/TLS handshake.
/// </summary>
internal sealed class ConnectionWarmer(Func<HttpClient> httpClientFactory, PluginSettings settings)
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(45);

    private long _lastTicks;

    public void WarmUp()
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            return;

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastTicks);
        if (last != 0 && now - last < MinInterval.TotalMilliseconds)
            return;
        if (Interlocked.CompareExchange(ref _lastTicks, now, last) != last)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var client = httpClientFactory();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                // Cheap authenticated call; does not count against generation quota.
                using var _ = await client
                    .GetAsync("v1beta/models?pageSize=1", HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best effort only
            }
        });
    }
}
