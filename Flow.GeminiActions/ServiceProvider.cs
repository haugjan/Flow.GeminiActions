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
        // Clients share one pooled handler, so the connection is reused.
        services.AddSingleton(GeminiHttp.CreateFactory(settings));

        services.AddScoped<IGeminiClient, GeminiClient.GeminiClient>();
        services.AddScoped<IResultCreator, ResultCreator>();
        services.AddScoped<IActionRunner, ActionRunner>();
        services.AddScoped<IConfigurator, Configurator>();
        services.AddScoped<SettingsViewModel>();
        services.AddSingleton<ConnectionWarmer>();
    }
}
