using System.Net.Http;
using Flow.GeminiActions.Actions;
using Flow.GeminiActions.GeminiClient;
using Flow.GeminiActions.Settings;
using Flow.Launcher.Plugin;
using Microsoft.Extensions.DependencyInjection;

namespace Flow.GeminiActions;

internal static class ServiceProvider
{
    public static void ConfigureServices(
        this ServiceCollection services,
        PluginInitContext context,
        PluginSettings settings
    )
    {
        services.AddSingleton(context);
        services.AddSingleton(settings);
        // One shared client so the TCP/TLS (HTTP/2) connection is reused between
        // calls instead of paying a new handshake every time. The timeout and the
        // API key are applied per request by GeminiClient, so settings changes
        // still take effect immediately.
        var http = new HttpClient(
            new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(10),
                EnableMultipleHttp2Connections = true,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            }
        )
        {
            BaseAddress = new Uri("https://generativelanguage.googleapis.com/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        services.AddSingleton<Func<HttpClient>>(_ => () => http);

        services.AddSingleton<IGeminiClient, GeminiClient.GeminiClient>();
        services.AddScoped<IResultCreator, ResultCreator>();
        services.AddScoped<IActionRunner, ActionRunner>();
        services.AddScoped<IConfigurator, Configurator>();
        services.AddScoped<SettingsViewModel>();
    }
}
