using System.Net;
using System.Net.Http;
using Flow.GeminiActions.Settings;

namespace Flow.GeminiActions.GeminiClient;

/// <summary>
/// Builds the HttpClient factory used by <see cref="GeminiClient"/>. Every client
/// is a cheap wrapper over one shared, pooled handler, so the TCP/TLS (HTTP/2)
/// connection is reused between calls instead of paying a new handshake each
/// time, while the API key and timeout are still read from the current settings.
/// Disposing a client does not dispose the shared handler.
/// </summary>
internal static class GeminiHttp
{
    public static readonly Uri BaseAddress = new("https://generativelanguage.googleapis.com/");

    private static readonly Lazy<SocketsHttpHandler> SharedHandler = new(() =>
        new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.All,
        }
    );

    public static Func<HttpClient> CreateFactory(
        PluginSettings settings,
        HttpMessageHandler? handler = null
    ) =>
        () =>
        {
            var http = new HttpClient(handler ?? SharedHandler.Value, disposeHandler: false)
            {
                BaseAddress = BaseAddress,
                Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.Timeout.TotalSeconds, 5, 120)),
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                http.DefaultRequestHeaders.Add("x-goog-api-key", settings.ApiKey);
            return http;
        };
}
