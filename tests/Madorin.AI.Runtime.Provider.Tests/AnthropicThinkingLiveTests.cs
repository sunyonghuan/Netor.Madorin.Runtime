using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Server.ProviderWorkers;

namespace Madorin.AI.Runtime.Provider.Tests;

[TestClass]
[TestCategory("External")]
public sealed class AnthropicThinkingLiveTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task Lite_EnableThinking_IsAcceptedByGateway()
    {
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory,
            workerLog: l => TestContext.WriteLine("WORKER-STDERR: " + l));
        var connection = new ProviderConnectionConfig("anthropic-thinking", "Anthropic",
            "http://127.0.0.1:3425", "magpie", Models: ["auto/claude-fable-5-1"],
            Capabilities: new(Streaming: true, Reasoning: true));
        var request = ProviderAdapterTestFactory.CreateRequest() with
        {
            ProviderId = "anthropic-thinking",
            ModelId = "auto/claude-fable-5-1",
            Messages = [new RuntimeProviderMessage(RuntimeProviderRoles.User,
                [new TextContentBlock("What is 17 * 23? Reply with only the number.")])],
            RequestControl = new ExpertRequestControl
            {
                EnableThinking = true,
                MaxTokens = 4_096,
                ThinkingBudgetTokens = 1_024
            },
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Anthropic", connection), request, TestContext.CancellationToken);
        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>(),
            string.Join("|", events.OfType<InvocationFailedProviderEvent>().Select(e => e.Error.Message)));
        Assert.AreEqual("stop", Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);
        var text = string.Concat(events.OfType<TextDeltaProviderEvent>().Select(e => e.Delta));
        var reasoning = string.Concat(events.OfType<ReasoningDeltaProviderEvent>().Select(e => e.Delta));
        TestContext.WriteLine("TEXT=[" + text + "] REASONING-LEN=" + reasoning.Length);
        StringAssert.Contains(text, "391");
    }
}
