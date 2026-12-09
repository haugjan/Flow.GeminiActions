using System.Net;
using System.Net.Http;
using Flow.GeminiActions.GeminiClient;
using Flow.GeminiActions.Settings;
using Shouldly;

namespace Flow.GeminiActions.Test;

public class GeminiClientTest
{
    private static (GeminiClient.GeminiClient client, TestHttpMessageHandler handler) Build(
        PluginSettings? settings = null
    )
    {
        var handler = new TestHttpMessageHandler();
        // Match the production factory shape: one shared HttpClient.
        var shared = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("https://generativelanguage.googleapis.com/"),
        };
        Func<HttpClient> http = () => shared;
        settings ??= new PluginSettings
        {
            ApiKey = "test-key",
            Model = "gemini-2.5-flash",
            FallbackModels = ["gemini-fallback"],
            HedgeDelayMs = 0,
        };
        return (new GeminiClient.GeminiClient(http, settings), handler);
    }

    [Fact]
    public async Task GenerateAsync_ReturnsFirstCandidateText()
    {
        var (client, handler) = Build();
        handler.SetResponse(
            HttpStatusCode.OK,
            """{"candidates":[{"content":{"parts":[{"text":"Hello world"}]}}]}"""
        );

        var result = await client.GenerateAsync(
            "translate",
            "hallo welt",
            TestContext.Current.CancellationToken
        );

        result.ShouldBe("Hello world");
    }

    [Fact]
    public async Task GenerateAsync_TrimsWhitespaceFromResponse()
    {
        var (client, handler) = Build();
        handler.SetResponse(
            HttpStatusCode.OK,
            """{"candidates":[{"content":{"parts":[{"text":"  Hello\n"}]}}]}"""
        );

        var result = await client.GenerateAsync("x", "y", TestContext.Current.CancellationToken);

        result.ShouldBe("Hello");
    }

    [Fact]
    public async Task GenerateAsync_PostsToCorrectModelEndpoint()
    {
        var settings = new PluginSettings { ApiKey = "abc", Model = "gemini-2.5-pro" };
        var (client, handler) = Build(settings);
        handler.SetResponse(
            HttpStatusCode.OK,
            """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""
        );

        await client.GenerateAsync("inst", "txt", TestContext.Current.CancellationToken);

        handler.LastRequest.ShouldNotBeNull();
        handler.LastRequest!.Method.ShouldBe(HttpMethod.Post);
        handler
            .LastRequest!.RequestUri!.ToString()
            .ShouldContain("v1beta/models/gemini-2.5-pro:generateContent");
    }

    [Fact]
    public async Task GenerateAsync_SendsInstructionAsSystemInstruction_AndTextAsContent()
    {
        var (client, handler) = Build();
        handler.SetResponse(
            HttpStatusCode.OK,
            """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""
        );

        await client.GenerateAsync(
            "Translate to English",
            "Hallo Welt",
            TestContext.Current.CancellationToken
        );

        handler.LastRequestBody.ShouldNotBeNull();
        handler.LastRequestBody.ShouldContain("system_instruction");
        handler.LastRequestBody.ShouldContain("Translate to English");
        handler.LastRequestBody.ShouldContain("Hallo Welt");
        // "thought: false" must not appear in outgoing requests
        handler.LastRequestBody.ShouldNotContain("thought");
    }

    [Fact]
    public async Task GenerateAsync_ThrowsWhenApiKeyMissing()
    {
        var settings = new PluginSettings { ApiKey = string.Empty };
        var (client, _) = Build(settings);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            client.GenerateAsync("i", "t", TestContext.Current.CancellationToken)
        );
        ex.Message.ShouldContain("API key");
    }

    [Fact]
    public async Task GenerateAsync_ThrowsHttpRequestException_OnHttpError()
    {
        var (client, handler) = Build();
        handler.SetResponse(
            HttpStatusCode.Unauthorized,
            """{"error":{"code":401,"message":"API key not valid","status":"UNAUTHENTICATED"}}"""
        );

        var ex = await Should.ThrowAsync<HttpRequestException>(() =>
            client.GenerateAsync("i", "t", TestContext.Current.CancellationToken)
        );
        ex.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        ex.Message.ShouldContain("API key not valid");
    }

    [Fact]
    public async Task GenerateAsync_ThrowsWhenResponseHasNoCandidates()
    {
        var (client, handler) = Build();
        handler.SetResponse(HttpStatusCode.OK, """{"candidates":[]}""");

        await Should.ThrowAsync<InvalidOperationException>(() =>
            client.GenerateAsync("i", "t", TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task GenerateAsync_FailsOverToNextModel_OnOverload_WithoutWaiting()
    {
        var (client, handler) = Build();
        handler.EnqueueResponse(
            HttpStatusCode.ServiceUnavailable,
            """{"error":{"code":503,"message":"The model is overloaded.","status":"UNAVAILABLE"}}"""
        );
        handler.EnqueueResponse(
            HttpStatusCode.OK,
            """{"candidates":[{"content":{"parts":[{"text":"fallback wins"}]}}]}"""
        );

        var callbackInvoked = false;
        string? status = null;
        var result = await client.GenerateAsync(
            "i",
            "t",
            TestContext.Current.CancellationToken,
            onOverloaded: _ =>
            {
                callbackInvoked = true;
                return Task.CompletedTask;
            },
            onStatus: m => status = m
        );

        result.ShouldBe("fallback wins");
        callbackInvoked.ShouldBeFalse();
        status.ShouldBe("gemini-fallback");
        handler.RequestCount.ShouldBe(2);
        handler.LastRequest!.RequestUri!.ToString().ShouldContain("models/gemini-fallback:generateContent");
    }

    [Fact]
    public async Task GenerateAsync_FailsOver_OnRateLimit()
    {
        var (client, handler) = Build();
        handler.EnqueueResponse(HttpStatusCode.TooManyRequests, """{"error":{"code":429}}""");
        handler.EnqueueResponse(
            HttpStatusCode.OK,
            """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""
        );

        var result = await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        result.ShouldBe("ok");
        handler.RequestCount.ShouldBe(2);
    }

    [Fact]
    public async Task GenerateAsync_RetriesWholeChain_WhenAllModelsOverloaded()
    {
        var (client, handler) = Build();
        handler.EnqueueResponse(HttpStatusCode.ServiceUnavailable, """{"error":{"code":503}}""");
        handler.EnqueueResponse(HttpStatusCode.ServiceUnavailable, """{"error":{"code":503}}""");
        handler.EnqueueResponse(
            HttpStatusCode.OK,
            """{"candidates":[{"content":{"parts":[{"text":"second round wins"}]}}]}"""
        );

        var delays = new List<TimeSpan>();
        var result = await client.GenerateAsync(
            "i",
            "t",
            TestContext.Current.CancellationToken,
            onOverloaded: delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            }
        );

        result.ShouldBe("second round wins");
        handler.RequestCount.ShouldBe(3);
        delays.ShouldBe([TimeSpan.FromSeconds(2)]);
    }

    [Fact]
    public async Task GenerateAsync_GivesUpAfterThreeRounds()
    {
        var (client, handler) = Build();
        handler.SetResponse(HttpStatusCode.ServiceUnavailable, """{"error":{"code":503}}""");

        await Should.ThrowAsync<HttpRequestException>(() =>
            client.GenerateAsync(
                "i",
                "t",
                TestContext.Current.CancellationToken,
                onOverloaded: _ => Task.CompletedTask
            )
        );
        handler.RequestCount.ShouldBe(6); // 3 rounds x 2 models
    }

    [Fact]
    public async Task GenerateAsync_SingleRound_WhenCallbackIsNull()
    {
        var (client, handler) = Build();
        handler.SetResponse(HttpStatusCode.ServiceUnavailable, """{"error":{"code":503}}""");

        await Should.ThrowAsync<HttpRequestException>(() =>
            client.GenerateAsync("i", "t", TestContext.Current.CancellationToken)
        );
        handler.RequestCount.ShouldBe(2);
    }

    [Fact]
    public async Task GenerateAsync_DoesNotRetry_OnNonRetryableStatus()
    {
        var (client, handler) = Build();
        handler.SetResponse(HttpStatusCode.Unauthorized, """{"error":{"code":401}}""");

        await Should.ThrowAsync<HttpRequestException>(() =>
            client.GenerateAsync(
                "i",
                "t",
                TestContext.Current.CancellationToken,
                onOverloaded: _ => Task.CompletedTask
            )
        );
        handler.RequestCount.ShouldBe(1);
    }

    [Fact]
    public async Task GenerateAsync_SendsThinkingBudget_ForGemini2()
    {
        var (client, handler) = Build();
        handler.SetResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""");

        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        handler.LastRequestBody.ShouldContain("\"thinkingBudget\":0");
        handler.LastRequestBody.ShouldNotContain("thinkingLevel");
    }

    [Fact]
    public async Task GenerateAsync_SendsMinimalThinkingLevel_ForGemini3()
    {
        var settings = new PluginSettings { ApiKey = "k", Model = "gemini-3.1-flash-lite-t1", FallbackModels = [] };
        var (client, handler) = Build(settings);
        handler.SetResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""");

        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        handler.LastRequestBody.ShouldContain("\"thinkingLevel\":\"minimal\"");
        handler.LastRequestBody.ShouldNotContain("thinkingBudget");
    }

    [Fact]
    public async Task GenerateAsync_StepsDownThinkingLevel_WhenModelRejectsIt()
    {
        var settings = new PluginSettings { ApiKey = "k", Model = "gemini-3.9-test-t2", FallbackModels = [] };
        var (client, handler) = Build(settings);
        handler.EnqueueResponse(
            HttpStatusCode.BadRequest,
            """{"error":{"code":400,"message":"Thinking level MINIMAL is not supported for this model."}}"""
        );
        handler.EnqueueResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""");

        var result = await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        result.ShouldBe("ok");
        handler.RequestCount.ShouldBe(2);
        handler.LastRequestBody.ShouldContain("\"thinkingLevel\":\"low\"");

        // Learned: the next call goes straight to "low".
        handler.SetResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""");
        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);
        handler.RequestCount.ShouldBe(3);
    }

    [Fact]
    public async Task GenerateAsync_RemembersOverloadedModel_AndSkipsItNextTime()
    {
        var (client, handler) = Build();
        handler.EnqueueResponse(HttpStatusCode.ServiceUnavailable, """{"error":{"code":503}}""");
        handler.EnqueueResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"a"}]}}]}""");
        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        client.CoolingDown.ShouldBe(["gemini-2.5-flash"]);

        // Second call goes straight to the fallback: one request, no wasted attempt.
        handler.SetResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"b"}]}}]}""");
        var result = await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        result.ShouldBe("b");
        handler.RequestCount.ShouldBe(3);
        handler.LastRequest!.RequestUri!.ToString().ShouldContain("models/gemini-fallback:generateContent");
    }

    [Fact]
    public async Task GenerateAsync_CooledModel_IsStillUsedAsLastResort_AndRecovers()
    {
        var (client, handler) = Build();
        handler.EnqueueResponse(HttpStatusCode.ServiceUnavailable, """{"error":{"code":503}}""");
        handler.EnqueueResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"a"}]}}]}""");
        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        // Now the fallback is busy; the cooled main model is tried last and answers.
        handler.EnqueueResponse(HttpStatusCode.ServiceUnavailable, """{"error":{"code":503}}""");
        handler.EnqueueResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"main is back"}]}}]}""");
        var result = await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        result.ShouldBe("main is back");
        handler.LastRequest!.RequestUri!.ToString().ShouldContain("models/gemini-2.5-flash:generateContent");
        client.CoolingDown.ShouldBe(["gemini-fallback"]);
    }

    [Fact]
    public async Task GenerateAsync_DoesNotCoolModel_OnAuthError()
    {
        var (client, handler) = Build();
        handler.SetResponse(HttpStatusCode.Unauthorized, """{"error":{"code":401}}""");

        await Should.ThrowAsync<HttpRequestException>(() =>
            client.GenerateAsync("i", "t", TestContext.Current.CancellationToken)
        );
        client.CoolingDown.ShouldBeEmpty();
    }

    [Fact]
    public async Task GenerateAsync_SendsLowThinkingLevel_ForGemini4()
    {
        var settings = new PluginSettings { ApiKey = "k", Model = "gemini-4-hydrogen-t1", FallbackModels = [] };
        var (client, handler) = Build(settings);
        handler.SetResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""");

        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);

        handler.LastRequestBody.ShouldContain("\"thinkingLevel\":\"low\"");
    }

    [Fact]
    public async Task GenerateAsync_SendsApiKeyPerRequest_AndReusesClient()
    {
        var settings = new PluginSettings { ApiKey = "first-key", Model = "gemini-2.5-flash" };
        var (client, handler) = Build(settings);
        handler.SetResponse(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""");

        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);
        handler.LastRequest!.Headers.GetValues("x-goog-api-key").ShouldBe(["first-key"]);

        // Changing the key in settings applies to the next call on the same client.
        settings.ApiKey = "second-key";
        await client.GenerateAsync("i", "t", TestContext.Current.CancellationToken);
        handler.LastRequest!.Headers.GetValues("x-goog-api-key").ShouldBe(["second-key"]);
    }
}
