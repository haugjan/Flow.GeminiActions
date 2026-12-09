using System.Net;
using System.Net.Http;
using Flow.GeminiActions.Settings;
using Shouldly;

namespace Flow.GeminiActions.Test;

public class ThinkingConfigTest
{
    private const string Ok = """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""";

    private static (GeminiClient.GeminiClient client, TestHttpMessageHandler handler) Build(string model)
    {
        var handler = new TestHttpMessageHandler();
        Func<HttpClient> http = () =>
            new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://generativelanguage.googleapis.com/"),
            };
        var settings = new PluginSettings { ApiKey = "k", Model = model };
        return (new GeminiClient.GeminiClient(http, settings), handler);
    }

    [Fact]
    public async Task Gemini2_SendsThinkingBudgetZero()
    {
        var (client, handler) = Build("gemini-2.5-flash");
        handler.SetResponse(HttpStatusCode.OK, Ok);

        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        handler.LastRequestBody.ShouldContain("\"thinkingBudget\":0");
        handler.LastRequestBody.ShouldNotContain("thinkingLevel");
    }

    [Fact]
    public async Task Gemini3_SendsMinimalThinkingLevel()
    {
        var (client, handler) = Build("gemini-3.1-flash-lite-thinking-test-1");
        handler.SetResponse(HttpStatusCode.OK, Ok);

        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        handler.LastRequestBody.ShouldContain("\"thinkingLevel\":\"minimal\"");
        handler.LastRequestBody.ShouldNotContain("thinkingBudget");
    }

    [Fact]
    public async Task Gemini4_SendsLowThinkingLevel()
    {
        var (client, handler) = Build("gemini-4-hydrogen-thinking-test-1");
        handler.SetResponse(HttpStatusCode.OK, Ok);

        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        handler.LastRequestBody.ShouldContain("\"thinkingLevel\":\"low\"");
    }

    [Fact]
    public async Task Alias_SendsMinimalThinkingLevel()
    {
        var (client, handler) = Build("gemini-flash-lite-latest-thinking-test-1");
        handler.SetResponse(HttpStatusCode.OK, Ok);

        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        handler.LastRequestBody.ShouldContain("\"thinkingLevel\":\"minimal\"");
    }

    [Fact]
    public async Task RejectedThinkingLevel_StepsDown_AndIsRemembered()
    {
        var (client, handler) = Build("gemini-3.9-thinking-test-2");
        handler.EnqueueResponse(
            HttpStatusCode.BadRequest,
            """{"error":{"code":400,"message":"Thinking level MINIMAL is not supported for this model."}}"""
        );
        handler.EnqueueResponse(HttpStatusCode.OK, Ok);

        var result = await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        result.ShouldBe("ok");
        handler.RequestCount.ShouldBe(2);
        handler.LastRequestBody.ShouldContain("\"thinkingLevel\":\"low\"");

        handler.SetResponse(HttpStatusCode.OK, Ok);
        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);
        handler.RequestCount.ShouldBe(3); // went straight to "low"
    }

    [Fact]
    public async Task OtherBadRequest_DoesNotChangeThinkingLevel()
    {
        var (client, handler) = Build("gemini-3.9-thinking-test-3");
        handler.SetResponse(
            HttpStatusCode.BadRequest,
            """{"error":{"code":400,"message":"Request contains an invalid argument."}}"""
        );

        await Should.ThrowAsync<HttpRequestException>(() =>
            client.GenerateAsync("i", "t", TestContext.Current.CancellationToken)
        );
        handler.LastRequestBody.ShouldContain("\"thinkingLevel\":\"minimal\"");
        GeminiClient.ThinkingPolicy.For("gemini-3.9-thinking-test-3").ShouldBe(GeminiClient.ThinkingMode.Minimal);
    }
}
