using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Providers.DeepSeek;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Provider.Tests;

/// <summary>重写版 DeepSeek HTTP 适配器的真实 API 冒烟测试，仅在显式开启时运行。</summary>
[TestClass]
[TestCategory("External")]
[TestCategory("DeepSeek")]
public sealed class DeepSeekHttpLiveSmokeTests
{
    private static readonly ToolDescriptor SmokeTool = new(
        "tool-smoke",
        "builtin",
        "get_weather",
        "Get the weather for a city",
        """{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}""");

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task Http_Streaming_ReturnsTextAndUsage()
    {
        var configuration = RequireConfiguration();
        using var adapter = CreateAdapter(configuration);
        var events = await EnumerateAsync(adapter, new RuntimeProviderRequest(
            "inv-live-text",
            "agent-live",
            "deepseek",
            configuration.ModelId,
            [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("Reply with exactly OK.")])],
            Temperature: 0f,
            MaxTokens: 32,
            CancellationToken: TestContext.CancellationToken));

        Assert.IsFalse(events.OfType<InvocationFailedProviderEvent>().Any(), Describe(events));
        var text = string.Concat(events.OfType<TextDeltaProviderEvent>().Select(static item => item.Delta));
        StringAssert.Contains(text, "OK");
        Assert.IsTrue(events.OfType<UsageUpdatedProviderEvent>().Any(), Describe(events));
        Assert.AreEqual("stop", events.OfType<InvocationCompletedProviderEvent>().Single().FinishReason);
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task Http_Streaming_ToolCall_IsCompletedWithArguments()
    {
        var configuration = RequireConfiguration();
        using var adapter = CreateAdapter(configuration);
        var events = await EnumerateAsync(adapter, new RuntimeProviderRequest(
            "inv-live-tool",
            "agent-live",
            "deepseek",
            configuration.ModelId,
            [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("What is the weather in Beijing? Use the tool.")])],
            Tools: [SmokeTool],
            Temperature: 0f,
            MaxTokens: 256,
            CancellationToken: TestContext.CancellationToken));

        Assert.IsFalse(events.OfType<InvocationFailedProviderEvent>().Any(), Describe(events));
        var call = events.OfType<ToolCallCompleteProviderEvent>().Single();
        Assert.AreEqual("tool-smoke", call.ToolId);
        Assert.AreEqual("get_weather", call.Name);
        using var arguments = JsonDocument.Parse(call.ArgumentsJson);
        StringAssert.Contains(arguments.RootElement.GetProperty("city").GetString()!, "Beijing");
        Assert.AreEqual("tool_calls", events.OfType<InvocationCompletedProviderEvent>().Single().FinishReason);
    }

    private static DeepSeekHttpProviderAdapter CreateAdapter(DeepSeekSmokeConfiguration configuration) =>
        new(configuration.BaseUrl, configuration.ApiKey, providerId: "deepseek");

    private async Task<RuntimeProviderEvent[]> EnumerateAsync(
        DeepSeekHttpProviderAdapter adapter,
        RuntimeProviderRequest request)
    {
        var events = new List<RuntimeProviderEvent>();
        await foreach (var providerEvent in adapter.CompleteStreamingAsync(request, TestContext.CancellationToken))
        {
            events.Add(providerEvent);
        }

        return [.. events];
    }

    private static string Describe(RuntimeProviderEvent[] events) =>
        string.Join(
            " | ",
            events.Select(static item => item switch
            {
                InvocationFailedProviderEvent failed => $"failed:{failed.Error.Code}:{failed.Error.Message}",
                _ => item.GetType().Name
            }));

    private static DeepSeekSmokeConfiguration RequireConfiguration()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("MADORIN_PROVIDER_SMOKE"),
                "1",
                StringComparison.Ordinal))
        {
            Assert.Inconclusive("Set MADORIN_PROVIDER_SMOKE=1 to run opt-in real Provider smoke tests.");
        }

        var apiKey = Environment.GetEnvironmentVariable("MADORIN_DEEPSEEK_API_KEY");
        var baseUrl = Environment.GetEnvironmentVariable("MADORIN_DEEPSEEK_BASE_URL");
        var modelId = Environment.GetEnvironmentVariable("MADORIN_DEEPSEEK_MODEL_ID");
        if (string.IsNullOrWhiteSpace(apiKey)
            || string.IsNullOrWhiteSpace(baseUrl)
            || string.IsNullOrWhiteSpace(modelId))
        {
            Assert.Inconclusive(
                "MADORIN_DEEPSEEK_API_KEY, MADORIN_DEEPSEEK_BASE_URL, and MADORIN_DEEPSEEK_MODEL_ID are required.");
        }

        return new DeepSeekSmokeConfiguration(apiKey, baseUrl, modelId);
    }

    private sealed record DeepSeekSmokeConfiguration(string ApiKey, string BaseUrl, string ModelId);
}
