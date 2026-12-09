using System.Net;
using System.Net.Http;
using Flow.GeminiActions.GeminiClient;
using Flow.GeminiActions.Settings;
using Shouldly;

namespace Flow.GeminiActions.Test;

public class GeminiHttpTest
{
    private const string Ok = """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""";

    [Fact]
    public async Task Factory_SharesHandler_AcrossDisposedClients()
    {
        var handler = new TestHttpMessageHandler();
        handler.SetResponse(HttpStatusCode.OK, Ok);
        var settings = new PluginSettings { ApiKey = "k", Model = "gemini-2.5-flash" };
        var client = new GeminiClient.GeminiClient(GeminiHttp.CreateFactory(settings, handler), settings);

        // GeminiClient disposes the HttpClient after each call; the shared
        // handler must survive that.
        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);
        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        handler.RequestCount.ShouldBe(2);
    }

    [Fact]
    public async Task Factory_UsesCurrentApiKey()
    {
        var handler = new TestHttpMessageHandler();
        handler.SetResponse(HttpStatusCode.OK, Ok);
        var settings = new PluginSettings { ApiKey = "first-key", Model = "gemini-2.5-flash" };
        var client = new GeminiClient.GeminiClient(GeminiHttp.CreateFactory(settings, handler), settings);

        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);
        handler.LastRequest!.Headers.GetValues("x-goog-api-key").ShouldBe(["first-key"]);

        settings.ApiKey = "second-key";
        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);
        handler.LastRequest!.Headers.GetValues("x-goog-api-key").ShouldBe(["second-key"]);
    }

    [Fact]
    public void Factory_AppliesBaseAddressAndTimeout()
    {
        var settings = new PluginSettings { Timeout = TimeSpan.FromSeconds(500) };
        using var http = GeminiHttp.CreateFactory(settings, new TestHttpMessageHandler())();

        http.BaseAddress.ShouldBe(GeminiHttp.BaseAddress);
        http.Timeout.ShouldBe(TimeSpan.FromSeconds(120)); // clamped
        http.DefaultRequestVersion.ShouldBe(HttpVersion.Version20);
    }

    [Fact]
    public async Task Warmer_SendsAtMostOneRequestPerInterval()
    {
        var handler = new TestHttpMessageHandler();
        handler.SetResponse(HttpStatusCode.OK, "{}");
        var settings = new PluginSettings { ApiKey = "k" };
        var warmer = new ConnectionWarmer(GeminiHttp.CreateFactory(settings, handler), settings);

        warmer.WarmUp();
        warmer.WarmUp();
        warmer.WarmUp();
        for (var i = 0; i < 50 && handler.RequestCount == 0; i++)
            await Task.Delay(20, TestContext.Current.CancellationToken);

        handler.RequestCount.ShouldBe(1);
        handler.LastRequest!.RequestUri!.ToString().ShouldContain("v1beta/models?pageSize=1");
    }
}
