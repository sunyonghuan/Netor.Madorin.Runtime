using System.Diagnostics;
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
                               "deepseek-v4-pro",
                               [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hello")])],
                               CancellationToken: TestContext.CancellationToken),
                           TestContext.CancellationToken))
        {
            events.Add(providerEvent);
        }

        Assert.IsFalse(events.OfType<InvocationFailedProviderEvent>().Any(), Describe(events));
        Assert.IsTrue(events.OfType<TextDeltaProviderEvent>().Any(), Describe(events));
        Assert.AreEqual("stop", events.OfType<InvocationCompletedProviderEvent>().Single().FinishReason);
        var usage = Assert.ContainsSingle(events.OfType<UsageUpdatedProviderEvent>());
        Assert.AreEqual(5, usage.InputTokens);
        Assert.AreEqual(2, usage.OutputTokens);
    }

    private static string Describe(IReadOnlyList<RuntimeProviderEvent> events) =>
        string.Join(" | ", events.Select(static item => item.GetType().Name));

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ConcurrentInvoke_DoesNotKillBusyWorker()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.SlowText(ProviderAdapterKind.OpenAICompatible, TimeSpan.FromSeconds(8)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var adapter = supervisor.CreateAdapter(
            "DeepSeek",
            new ProviderConnectionConfig(
                ProviderId: "deepseek",
                Protocol: "DeepSeek",
                BaseUrl: server.BaseAddress.AbsoluteUri.TrimEnd('/'),
                ApiKey: "test-key"));

        var first = CollectAsync(adapter, "inv-busy-a", TestContext.CancellationToken);
        await Task.Delay(500, TestContext.CancellationToken);
        var second = CollectAsync(adapter, "inv-busy-b", TestContext.CancellationToken);

        var completed = await Task.WhenAll(first, second).ConfigureAwait(false);

        Assert.IsFalse(completed[0].OfType<InvocationFailedProviderEvent>().Any(), Describe(completed[0]));
        Assert.IsFalse(completed[1].OfType<InvocationFailedProviderEvent>().Any(), Describe(completed[1]));
        Assert.IsTrue(supervisor.TryGetProcess("deepseek", out var worker));
        Assert.IsFalse(worker.IsFused);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Cancel_DuringStreaming_StopsInvocationImmediately()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.DelayedText(ProviderAdapterKind.OpenAICompatible, TimeSpan.FromSeconds(20)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var adapter = supervisor.CreateAdapter(
            "DeepSeek",
            new ProviderConnectionConfig(
                ProviderId: "deepseek",
 Protocol: "DeepSeek",
                BaseUrl: server.BaseAddress.AbsoluteUri.TrimEnd('/'),
                ApiKey: "test-key"));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var collect = CollectAsync(adapter, "inv-cancel-1", cancellation.Token);
        await Task.Delay(500, TestContext.CancellationToken);
        cancellation.Cancel();

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await collect.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        stopwatch.Stop();
        Assert.IsLessThan(TimeSpan.FromSeconds(5), stopwatch.Elapsed);
    }

    private static async Task<List<RuntimeProviderEvent>> CollectAsync(
        IRuntimeProviderAdapter adapter,
        string invocationId,
        CancellationToken ct)
    {
        var events = new List<RuntimeProviderEvent>();
        await foreach (var providerEvent in adapter.CompleteStreamingAsync(
                           CreateRequest(invocationId), ct).WithCancellation(ct))
        {
            events.Add(providerEvent);
        }

        return events;
    }

    private static RuntimeProviderRequest CreateRequest(string invocationId) =>
        new(
            invocationId,
            "agent-concurrent",
            "deepseek",
            "deepseek-v4-pro",
            [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hello")])]);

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
                               "deepseek-v4-pro",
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
        var usage = Assert.ContainsSingle(events.OfType<UsageUpdatedProviderEvent>());
        Assert.AreEqual(3, usage.InputTokens);
        Assert.AreEqual(1, usage.OutputTokens);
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
                               "deepseek-v4-pro",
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

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Supervisor_MapsToolNamesAndRestoresToolId()
    {
        const string toolCall =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call-space\",\"type\":\"function\",\"function\":{\"name\":\"tool-space\",\"arguments\":\"{\\\"city\\\":\\\"Shanghai\\\"}\"}}]}}]}\n\n" +
            "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(toolCall)),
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
                               "inv-tool-space",
                               "agent-process",
                               "deepseek",
                               "deepseek-v4-pro",
                               [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("cancel")])],
                               Tools:
                               [
                                   new ToolDescriptor(
                                       "tool-space",
                                       "builtin",
                                       "Cancel agent job",
                                       "Cancel an agent job",
                                       """{"type":"object"}"""),
                                   new ToolDescriptor(
                                       "tool-dot",
                                       "builtin",
                                       "cancel.job",
                                       "Cancel a job",
                                       """{"type":"object"}""")
                               ],
                               CancellationToken: TestContext.CancellationToken),
                           TestContext.CancellationToken))
        {
            events.Add(providerEvent);
        }

        Assert.IsFalse(events.OfType<InvocationFailedProviderEvent>().Any(), Describe(events));
        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        var declaredTools = body.RootElement.GetProperty("tools").EnumerateArray().ToArray();
        Assert.AreEqual("tool-space", declaredTools[0].GetProperty("function").GetProperty("name").GetString());
        Assert.AreEqual("cancel_job", declaredTools[1].GetProperty("function").GetProperty("name").GetString());

        var delta = Assert.ContainsSingle(events.OfType<ToolCallDeltaProviderEvent>());
        Assert.AreEqual("call-space", delta.CallId);
        Assert.AreEqual("tool-space", delta.Name);
        Assert.AreEqual("""{"city":"Shanghai"}""", delta.ArgumentsDelta);

        var completed = Assert.ContainsSingle(events.OfType<ToolCallCompleteProviderEvent>());
        Assert.AreEqual("call-space", completed.CallId);
        Assert.AreEqual("tool-space", completed.ToolId);
        Assert.AreEqual("tool-space", completed.Name);
        Assert.AreEqual("""{"city":"Shanghai"}""", completed.ArgumentsJson);
    }

    /// <summary>
    /// DeepSeek 要求工具调用多轮中的每条 assistant 消息都带 reasoning_content，缺失会返回 400。
    /// 只有最后一条带 tool_calls 的 assistant 写入真实思考内容，其余写空字符串。
    /// </summary>
    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Supervisor_ReasoningIsEchoedOnEveryAssistantMessage()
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

        using var arguments = JsonDocument.Parse("""{"path":"a.txt"}""");
        var messages = new[]
        {
            new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("read a.txt")]),
            new RuntimeProviderMessage(
                RuntimeProviderRoles.Assistant,
                [
                    new ReasoningContentBlock("first-thought"),
                    new ToolCallContentBlock("call-1", "tool-1", "read_file", arguments.RootElement.Clone())
                ]),
            new RuntimeProviderMessage(
                RuntimeProviderRoles.Tool,
                [new ToolResultContentBlock("call-1", "tool-1", true, [new TextContentBlock("contents")])]),
            new RuntimeProviderMessage(
                RuntimeProviderRoles.Assistant,
                [
                    new ReasoningContentBlock("second-thought"),
                    new ToolCallContentBlock("call-2", "tool-1", "read_file", arguments.RootElement.Clone())
                ]),
            new RuntimeProviderMessage(
                RuntimeProviderRoles.Tool,
                [new ToolResultContentBlock("call-2", "tool-1", true, [new TextContentBlock("more")])]),
            new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
        };

        await foreach (var _ in adapter.CompleteStreamingAsync(
                           new RuntimeProviderRequest(
                               "inv-reasoning",
                               "agent-process",
                               "deepseek",
                               "deepseek-v4-pro",
                               messages,
                               Tools:
                               [
                                   new ToolDescriptor(
                                       "tool-1", "builtin", "read_file", "Read a file",
                                       """{"type":"object"}""")
                               ],
                               CancellationToken: TestContext.CancellationToken),
                           TestContext.CancellationToken))
        {
        }

        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        var serialized = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();

        // 每条 assistant 消息都必须带 reasoning_content，否则 DeepSeek 直接返回 400。
        var assistants = serialized.Where(static message => message.GetProperty("role").GetString() == "assistant").ToArray();
        Assert.HasCount(2, assistants);
        Assert.IsTrue(assistants.All(static message => message.TryGetProperty("reasoning_content", out _)));

        // 只有最后一条带 tool_calls 的 assistant 写入真实思考内容，更早的写空字符串。
        Assert.AreEqual(string.Empty, assistants[0].GetProperty("reasoning_content").GetString());
        Assert.AreEqual("second-thought", assistants[1].GetProperty("reasoning_content").GetString());

        // 思考内容不得混入正文。
        Assert.AreEqual(string.Empty, assistants[0].GetProperty("content").GetString());
        Assert.AreEqual(string.Empty, assistants[1].GetProperty("content").GetString());
        var toolCall = assistants[1].GetProperty("tool_calls")[0];
        Assert.AreEqual("call-2", toolCall.GetProperty("id").GetString());
        // Chat Completions 要求 arguments 是 JSON 字符串，写成嵌套对象会被 DeepSeek 以 422 拒绝。
        var function = toolCall.GetProperty("function");
        Assert.AreEqual(JsonValueKind.String, function.GetProperty("arguments").ValueKind);
        Assert.AreEqual("read_file", function.GetProperty("name").GetString());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Supervisor_MapsStreamingReasoningTextAndUsage()
    {
        const string payload =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"think\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"OK\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2,\"total_tokens\":6}}\n\n" +
            "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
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
                               "inv-reasoning-stream",
                               "agent-process",
                               "deepseek",
                               "deepseek-v4-pro",
                               [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hello")])],
                               CancellationToken: TestContext.CancellationToken),
                           TestContext.CancellationToken))
        {
            events.Add(providerEvent);
        }

        Assert.IsFalse(events.OfType<InvocationFailedProviderEvent>().Any(), Describe(events));
        Assert.AreEqual("think", Assert.ContainsSingle(events.OfType<ReasoningDeltaProviderEvent>()).Delta);
        Assert.AreEqual("OK", Assert.ContainsSingle(events.OfType<TextDeltaProviderEvent>()).Delta);
        var usage = Assert.ContainsSingle(events.OfType<UsageUpdatedProviderEvent>());
        Assert.AreEqual(4, usage.InputTokens);
        Assert.AreEqual(2, usage.OutputTokens);
        Assert.AreEqual("stop", Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Supervisor_MapsProviderFailureWithoutLeakingResponseBody()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.Error(429, """{"error":{"message":"secret-upstream-body"}}"""),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var adapter = supervisor.CreateAdapter(
            "DeepSeek",
            new ProviderConnectionConfig(
                ProviderId: "deepseek",
                Protocol: "DeepSeek",
                BaseUrl: server.BaseAddress.AbsoluteUri.TrimEnd('/'),
                ApiKey: "test-key"));

        var events = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            new RuntimeProviderRequest(
                "inv-failure",
                "agent-process",
                "deepseek",
                "deepseek-v4-pro",
                [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hello")])],
                CancellationToken: TestContext.CancellationToken),
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(RuntimeErrorCodes.ProviderRateLimited, failure.Error.Code);
        Assert.AreEqual("rate_limit", failure.Error.Category);
        Assert.IsTrue(failure.Error.IsRetryable);
        Assert.IsFalse(string.IsNullOrWhiteSpace(failure.Error.DiagnosticId));
        Assert.Contains("DeepSeek returned 429", failure.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-upstream-body", failure.Error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(events.OfType<InvocationCompletedProviderEvent>());
    }
}
