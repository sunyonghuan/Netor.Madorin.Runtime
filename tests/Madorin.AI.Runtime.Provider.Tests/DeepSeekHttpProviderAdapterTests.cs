using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Providers.DeepSeek;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Provider.Tests;

/// <summary>验证不依赖 MEAI 的 DeepSeek HTTP 适配器与原实现在协议层面等价。</summary>
[TestClass]
public sealed class DeepSeekHttpProviderAdapterTests
{
    private static readonly ToolDescriptor SampleTool = new(
        "tool-1",
        "builtin",
        "read_file",
        "Read a file",
        """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task Request_WritesReasoningContentOnLastAssistantToolCall()
    {
        FakeProviderRequest? captured = null;
        await using var server = await FakeProviderServer.StartAsync(
            request =>
            {
                captured = request;
                return ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible);
            },
            TestContext.CancellationToken);
        using var adapter = CreateAdapter(server);

        var messages = new[]
        {
            new RuntimeProviderMessage(
                RuntimeProviderRoles.Assistant,
                [new ToolCallContentBlock("call-1", "tool-1", "read_file",
                    JsonDocument.Parse("""{"path":"a.txt"}""").RootElement.Clone())]),
            new RuntimeProviderMessage(
                RuntimeProviderRoles.Tool,
                [new ToolResultContentBlock("call-1", "tool-1", true, [new TextContentBlock("contents")])]),
            new RuntimeProviderMessage(
                RuntimeProviderRoles.Assistant,
                [new ReasoningContentBlock("think-before-answer", null),
                 new ToolCallContentBlock("call-2", "tool-1", "read_file",
                     JsonDocument.Parse("""{"path":"b.txt"}""").RootElement.Clone())]),
            new RuntimeProviderMessage(
                RuntimeProviderRoles.Tool,
                [new ToolResultContentBlock("call-2", "tool-1", true, [new TextContentBlock("more")])]),
            new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
        };

        await EnumerateAsync(adapter, CreateRequest(messages, tools: [SampleTool]), TestContext.CancellationToken);

        Assert.IsNotNull(captured);
        using var document = JsonDocument.Parse(captured.Body);
        var serialized = document.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        // 只有最后一条带 tool_calls 的 assistant 消息写入真实 reasoning，其余写空。
        Assert.AreEqual(string.Empty, serialized[0].GetProperty("reasoning_content").GetString());
        Assert.AreEqual("think-before-answer", serialized[2].GetProperty("reasoning_content").GetString());
        Assert.AreEqual("call-2", serialized[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.AreEqual("read_file", serialized[2].GetProperty("tool_calls")[0].GetProperty("function")
            .GetProperty("name").GetString());
        Assert.AreEqual("call-1", serialized[1].GetProperty("tool_call_id").GetString());
        Assert.AreEqual("contents", serialized[1].GetProperty("content").GetString());
    }

    [TestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task Request_DeclaresToolsAndStreamOptions()
    {
        FakeProviderRequest? captured = null;
        await using var server = await FakeProviderServer.StartAsync(
            request =>
            {
                captured = request;
                return ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible);
            },
            TestContext.CancellationToken);
        using var adapter = CreateAdapter(server);

        await EnumerateAsync(adapter, CreateRequest(
            [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hello")])],
            tools: [SampleTool]), TestContext.CancellationToken);

        Assert.IsNotNull(captured);
        Assert.AreEqual("/chat/completions", captured.Path);
        Assert.AreEqual("POST", captured.Method);
        Assert.AreEqual("Bearer test-key", captured.Headers["Authorization"]);
        using var document = JsonDocument.Parse(captured.Body);
        var root = document.RootElement;
        Assert.AreEqual("deepseek-v4-pro", root.GetProperty("model").GetString());
        Assert.IsTrue(root.GetProperty("stream").GetBoolean());
        Assert.IsTrue(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        var tool = root.GetProperty("tools")[0];
        Assert.AreEqual("function", tool.GetProperty("type").GetString());
        Assert.AreEqual("read_file", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.AreEqual("object", tool.GetProperty("function").GetProperty("parameters").GetProperty("type").GetString());
    }

    [TestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task Stream_ParsesTextReasoningToolsAndUsage()
    {
        var sse =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"thinking\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call-9\",\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"arguments\":\"\"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"path\\\":\\\"x\\\"}\"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":7}}\n\n" +
            "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => new FakeProviderResponse(200, "text/event-stream", [new FakeProviderChunk(sse)]),
            TestContext.CancellationToken);
        using var adapter = CreateAdapter(server);

        var events = await EnumerateAsync(adapter, CreateRequest(
            [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hi")])],
            tools: [SampleTool]), TestContext.CancellationToken);

        var reasoning = events.OfType<ReasoningDeltaProviderEvent>().Single();
        Assert.AreEqual("thinking", reasoning.Delta);
        Assert.AreEqual("Hello", events.OfType<TextDeltaProviderEvent>().Single().Delta);
        var completed = events.OfType<ToolCallCompleteProviderEvent>().Single();
        Assert.AreEqual("call-9", completed.CallId);
        Assert.AreEqual("tool-1", completed.ToolId);
        Assert.AreEqual("read_file", completed.Name);
        Assert.AreEqual("""{"path":"x"}""", completed.ArgumentsJson);
        var usage = events.OfType<UsageUpdatedProviderEvent>().Single();
        Assert.AreEqual(11, usage.InputTokens);
        Assert.AreEqual(7, usage.OutputTokens);
        Assert.AreEqual("tool_calls", events.OfType<InvocationCompletedProviderEvent>().Single().FinishReason);
    }

    [TestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task HttpError_ReturnsInvocationFailedWithStatusCode()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.Error(401, """{"error":{"message":"bad key"}}"""),
            TestContext.CancellationToken);
        using var adapter = CreateAdapter(server);

        var events = await EnumerateAsync(adapter, CreateRequest(
            [new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hi")])]),
            TestContext.CancellationToken);

        var failure = events.OfType<InvocationFailedProviderEvent>().Single();
        Assert.AreEqual(RuntimeErrorCodes.AuthenticationFailed, failure.Error.Code);
        Assert.IsFalse(events.OfType<InvocationCompletedProviderEvent>().Any());
    }

    [TestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task Reasoning_NotInjectedWhenNoAssistantToolCalls()
    {
        FakeProviderRequest? captured = null;
        await using var server = await FakeProviderServer.StartAsync(
            request =>
            {
                captured = request;
                return ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible);
            },
            TestContext.CancellationToken);
        using var adapter = CreateAdapter(server);

        await EnumerateAsync(adapter, CreateRequest(
        [
            new RuntimeProviderMessage(RuntimeProviderRoles.Assistant, [new TextContentBlock("hi there")]),
            new RuntimeProviderMessage(RuntimeProviderRoles.User, [new TextContentBlock("hello")])
        ]), TestContext.CancellationToken);

        Assert.IsNotNull(captured);
        using var document = JsonDocument.Parse(captured.Body);
        var serialized = document.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.AreEqual(string.Empty, serialized[0].GetProperty("reasoning_content").GetString());
        Assert.IsFalse(serialized[1].TryGetProperty("reasoning_content", out _));
    }

    private static DeepSeekHttpProviderAdapter CreateAdapter(FakeProviderServer server) =>
        new(
            server.BaseAddress.AbsoluteUri.TrimEnd('/'),
            "test-key",
            models: null,
            providerId: "deepseek");

    private static RuntimeProviderRequest CreateRequest(
        RuntimeProviderMessage[] messages,
        ToolDescriptor[]? tools = null) =>
        new(
            "inv-http",
            "agent-http",
            "deepseek",
            "deepseek-v4-pro",
            messages,
            Tools: tools,
            Temperature: 0.5f,
            MaxTokens: 100,
            CancellationToken: CancellationToken.None);

    private static async Task<RuntimeProviderEvent[]> EnumerateAsync(
        DeepSeekHttpProviderAdapter adapter,
        RuntimeProviderRequest request,
        CancellationToken ct)
    {
        var events = new List<RuntimeProviderEvent>();
        await foreach (var providerEvent in adapter.CompleteStreamingAsync(request, ct))
        {
            events.Add(providerEvent);
        }

        return [.. events];
    }
}
