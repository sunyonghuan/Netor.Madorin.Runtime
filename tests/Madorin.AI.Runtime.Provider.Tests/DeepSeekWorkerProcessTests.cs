using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Server.ProviderWorkers;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Provider.Tests;

/// <summary>验证宿主通过 ProviderWorkerSupervisor 驱动 Worker 进程的完整链路（握手、请求、流式响应）。</summary>
[TestClass]
public sealed class DeepSeekWorkerProcessTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Supervisor_RoutesRequestThroughWorkerProcess()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var adapter = supervisor.CreateAdapter(
            "DeepSeek",
            new ProviderConnectionConfig(
                ProviderId: "deepseek",
                Protocol: "DeepSeek",
                BaseUrl: server.BaseAddress.AbsoluteUri.TrimEnd('/'),
                ApiKey: "test-key"));

        var events = new List<RuntimeProviderEvent>();
        await foreach (var providerEvent in adapter.CompleteStreamingAsync(
                           new RuntimeProviderRequest(
                               "inv-process",
                               "agent-process",
                               "deepseek",
                               "deepseek-chat",
                               [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hello")])],
                               CancellationToken: TestContext.CancellationToken),
                           TestContext.CancellationToken))
        {
            events.Add(providerEvent);
        }

        Assert.IsFalse(events.OfType<InvocationFailedProviderEvent>().Any(), Describe(events));
        Assert.IsTrue(events.OfType<TextDeltaProviderEvent>().Any(), Describe(events));
        Assert.AreEqual("stop", events.OfType<InvocationCompletedProviderEvent>().Single().FinishReason);
    }

    private static string Describe(IReadOnlyList<RuntimeProviderEvent> events) =>
        string.Join(" | ", events.Select(static item => item.GetType().Name));

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Supervisor_RoutesNonStreamingRequestThroughWorkerProcess()
    {
        var nonStreaming = """{"id":"c1","choices":[{"index":0,"message":{"role":"assistant","content":"OK"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1}}""";
        await using var server = await FakeProviderServer.StartAsync(
            _ => new FakeProviderResponse(200, "application/json", [new FakeProviderChunk(nonStreaming)]),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var adapter = supervisor.CreateAdapter(
            "DeepSeek",
            new ProviderConnectionConfig(
                ProviderId: "deepseek",
                Protocol: "DeepSeek",
                BaseUrl: server.BaseAddress.AbsoluteUri.TrimEnd('/'),
                ApiKey: "test-key"));

        var events = new List<RuntimeProviderEvent>();
        await foreach (var providerEvent in adapter.CompleteStreamingAsync(
                           new RuntimeProviderRequest(
                               "inv-nostream",
                               "agent-process",
                               "deepseek",
                               "deepseek-chat",
                               [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hello")])],
                               CancellationToken: TestContext.CancellationToken)
                           with { UseNonStreamingResponse = true },
                           TestContext.CancellationToken))
        {
            events.Add(providerEvent);
        }

        Assert.IsFalse(events.OfType<InvocationFailedProviderEvent>().Any(), Describe(events));
        Assert.AreEqual("OK", string.Concat(events.OfType<TextDeltaProviderEvent>().Select(static item => item.Delta)));
        Assert.AreEqual("stop", events.OfType<InvocationCompletedProviderEvent>().Single().FinishReason);
        var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        Assert.IsFalse(body.RootElement.GetProperty("stream").GetBoolean());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Supervisor_ForwardsRequestControlParameters()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var adapter = supervisor.CreateAdapter(
            "DeepSeek",
            new ProviderConnectionConfig(
                ProviderId: "deepseek",
                Protocol: "DeepSeek",
                BaseUrl: server.BaseAddress.AbsoluteUri.TrimEnd('/'),
                ApiKey: "test-key"));

        await foreach (var _ in adapter.CompleteStreamingAsync(
                           new RuntimeProviderRequest(
                               "inv-control",
                               "agent-process",
                               "deepseek",
                               "deepseek-chat",
                               [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hello")])],
                               RequestControl: new ExpertRequestControl
                               {
                                   Temperature = 0.25,
                                   TopP = 0.9,
                                   StopSequences = ["END"]
                               },
                               CancellationToken: TestContext.CancellationToken),
                           TestContext.CancellationToken))
        {
        }

        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        Assert.AreEqual(0.25, body.RootElement.GetProperty("temperature").GetDouble());
        Assert.AreEqual(0.9, body.RootElement.GetProperty("top_p").GetDouble());
        Assert.AreEqual("END", body.RootElement.GetProperty("stop")[0].GetString());
    }
}
