using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Server.ProviderWorkers;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Provider.Tests;

/// <summary>验证三个 Chat Completions Lite Worker 的字段搬运与宿主进程链路。</summary>
[TestClass]
public sealed class WorkerChatCompletionsTests
{
    private const string StreamingPayload =
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"think\"},\"finish_reason\":null}]}\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hel\"},\"finish_reason\":null}]}\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"lo\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2}}\n\n" +
        "data: [DONE]\n\n";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("OpenAI Compatible", "openai-compatible", ProviderAdapterTestFactory.ApiKey, "Bearer provider-test-key")]
    [DataRow("GLM", "glm", ProviderAdapterTestFactory.ApiKey, "Bearer provider-test-key")]
    [DataRow("Ollama", "ollama", "", "")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task StreamingWorkers_MapTextReasoningUsageEndpointAndAuthentication(
        string protocol,
        string slug,
        string apiKey,
        string expectedAuthentication)
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(StreamingPayload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(protocol, server, apiKey);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter(protocol, connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("think", Assert.ContainsSingle(events.OfType<ReasoningDeltaProviderEvent>()).Delta);
        Assert.AreEqual("Hello", string.Concat(events.OfType<TextDeltaProviderEvent>().Select(static item => item.Delta)));
        var usage = Assert.ContainsSingle(events.OfType<UsageUpdatedProviderEvent>());
        Assert.AreEqual(5, usage.InputTokens);
        Assert.AreEqual(2, usage.OutputTokens);
        Assert.AreEqual("stop", Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);

        var request = Assert.ContainsSingle(server.Requests);
        Assert.AreEqual("POST", request.Method);
        Assert.AreEqual("/v1/chat/completions", request.Path);
        Assert.AreEqual("text/event-stream", request.Headers["Accept"]);
        Assert.AreEqual("Madorin-AI-Runtime/1.0", request.Headers["User-Agent"]);
        if (expectedAuthentication.Length == 0)
        {
            Assert.IsFalse(request.Headers.ContainsKey("Authorization"));
        }
        else
        {
            Assert.AreEqual(expectedAuthentication, request.Headers["Authorization"]);
        }

        using var body = JsonDocument.Parse(request.Body);
        Assert.AreEqual(ProviderAdapterTestFactory.ModelId, body.RootElement.GetProperty("model").GetString());
        Assert.IsTrue(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.IsTrue(body.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.AreEqual("sensitive prompt", body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.IsTrue(supervisor.TryGetProcess(slug, out var process));
        Assert.IsTrue(process.ProcessId.HasValue);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OllamaWorker_ConfiguredCredentialUsesCustomHeader()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(
            "Ollama",
            server,
            ProviderAdapterTestFactory.ApiKey,
            authenticationHeader: "X-Ollama-Key",
            authenticationScheme: "Token");

        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Ollama", connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>());
        var request = Assert.ContainsSingle(server.Requests);
        Assert.AreEqual($"Token {ProviderAdapterTestFactory.ApiKey}", request.Headers["X-Ollama-Key"]);
        Assert.IsFalse(request.Headers.ContainsKey("Authorization"));
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAICompatibleWorker_UsesConfiguredUserAgent()
    {
        const string userAgent = "axis-code-madorin/1.0";
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(
            "OpenAI Compatible",
            server,
            ProviderAdapterTestFactory.ApiKey,
            userAgent: userAgent);

        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI Compatible", connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>());
        Assert.AreEqual(userAgent, Assert.ContainsSingle(server.Requests).Headers["User-Agent"]);
    }

    [TestMethod]
    [DataRow("OpenAI Compatible", ProviderAdapterTestFactory.ApiKey)]
    [DataRow("GLM", ProviderAdapterTestFactory.ApiKey)]
    [DataRow("Ollama", "")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task NonStreamingWorkers_MapTextToolAndUsage(string protocol, string apiKey)
    {
        const string response =
            """
            {"id":"c1","choices":[{"index":0,"message":{"role":"assistant","content":"OK","reasoning_content":"think","tool_calls":[{"id":"call-1","type":"function","function":{"name":"get_weather","arguments":"{\"city\":\"Shanghai\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":3,"completion_tokens":1}}
            """;
        await using var server = await FakeProviderServer.StartAsync(
            _ => new FakeProviderResponse(200, "application/json", [new FakeProviderChunk(response)]),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(protocol, server, apiKey);
        var request = CreateRequest(connection, [WeatherTool()]) with { UseNonStreamingResponse = true };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter(protocol, connection),
            request,
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("think", Assert.ContainsSingle(events.OfType<ReasoningDeltaProviderEvent>()).Delta);
        Assert.AreEqual("OK", Assert.ContainsSingle(events.OfType<TextDeltaProviderEvent>()).Delta);
        var tool = Assert.ContainsSingle(events.OfType<ToolCallCompleteProviderEvent>());
        Assert.AreEqual("weather", tool.ToolId);
        Assert.AreEqual("get_weather", tool.Name);
        Assert.AreEqual("""{"city":"Shanghai"}""", tool.ArgumentsJson);
        var usage = Assert.ContainsSingle(events.OfType<UsageUpdatedProviderEvent>());
        Assert.AreEqual(3, usage.InputTokens);
        Assert.AreEqual(1, usage.OutputTokens);
        Assert.AreEqual("tool_calls", Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);

        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        Assert.IsFalse(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.IsFalse(body.RootElement.TryGetProperty("stream_options", out _));
    }

    [TestMethod]
    [DataRow("OpenAI Compatible", ProviderAdapterTestFactory.ApiKey)]
    [DataRow("GLM", ProviderAdapterTestFactory.ApiKey)]
    [DataRow("Ollama", "")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task StreamingWorkers_MapToolNameAndRestoreToolId(string protocol, string apiKey)
    {
        const string payload =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"tool_calls\":[{\"index\":0,\"id\":\"call-1\",\"type\":\"function\",\"function\":{\"name\":\"cancel_job\",\"arguments\":\"{\\\"city\\\":\"}}]},\"finish_reason\":null}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"Shanghai\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":3}}\n\n" +
            "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(protocol, server, apiKey);
        ToolDescriptor[] tools =
        [
            new("tool-dot", "builtin", "cancel.job", "Cancel a job", """{"type":"object"}""")
        ];
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter(protocol, connection),
            CreateRequest(connection, tools),
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        var declared = Assert.ContainsSingle(body.RootElement.GetProperty("tools").EnumerateArray());
        Assert.AreEqual("cancel_job", declared.GetProperty("function").GetProperty("name").GetString());

        var deltas = events.OfType<ToolCallDeltaProviderEvent>().ToArray();
        Assert.HasCount(2, deltas);
        Assert.AreEqual("call-1", deltas[0].CallId);
        Assert.AreEqual("cancel_job", deltas[0].Name);
        Assert.AreEqual("""{"city":"Shanghai"}""", string.Concat(deltas.Select(static item => item.ArgumentsDelta)));
        var complete = Assert.ContainsSingle(events.OfType<ToolCallCompleteProviderEvent>());
        Assert.AreEqual("call-1", complete.CallId);
        Assert.AreEqual("tool-dot", complete.ToolId);
        Assert.AreEqual("cancel_job", complete.Name);
        Assert.AreEqual("""{"city":"Shanghai"}""", complete.ArgumentsJson);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task StreamingWorker_PreservesAssistantHistoryWithoutInjectingReasoningContent()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection("OpenAI Compatible", server);
        using var arguments = JsonDocument.Parse("""{"path":"a.txt"}""");
        RuntimeProviderMessage[] messages =
        [
            new(RuntimeProviderRoles.User, [new TextContentBlock("read a.txt")]),
            new(
                RuntimeProviderRoles.Assistant,
                [
                    new ReasoningContentBlock("hidden-thought"),
                    new ToolCallContentBlock("call-1", "tool-weather", "get_weather", arguments.RootElement.Clone())
                ]),
            new(
                RuntimeProviderRoles.Tool,
                [new ToolResultContentBlock("call-1", "tool-weather", true, [new TextContentBlock("sunny")])]),
            new(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
        ];
        var request = CreateRequest(connection, [WeatherTool()]) with
        {
            Messages = messages,
            HistoryMessageCount = 3
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI Compatible", connection),
            request,
            TestContext.CancellationToken);

        Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>());
        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        var serialized = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.HasCount(4, serialized);
        var assistant = serialized[1];
        Assert.AreEqual("assistant", assistant.GetProperty("role").GetString());
        Assert.AreEqual(string.Empty, assistant.GetProperty("content").GetString());
        Assert.IsFalse(assistant.TryGetProperty("reasoning_content", out _));
        var call = assistant.GetProperty("tool_calls")[0];
        Assert.AreEqual("call-1", call.GetProperty("id").GetString());
        Assert.AreEqual("get_weather", call.GetProperty("function").GetProperty("name").GetString());
        Assert.AreEqual(
            """{"path":"a.txt"}""",
            call.GetProperty("function").GetProperty("arguments").GetString());
        var tool = serialized[2];
        Assert.AreEqual("tool", tool.GetProperty("role").GetString());
        Assert.AreEqual("call-1", tool.GetProperty("tool_call_id").GetString());
        Assert.AreEqual("sunny", tool.GetProperty("content").GetString());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task StreamingWorker_ForwardsRequestControlAndStructuredOutput()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection("OpenAI Compatible", server);
        using var schema = JsonDocument.Parse(
            """{"type":"object","properties":{"ok":{"type":"boolean"}},"required":["ok"]}""");
        var structured = new RuntimeStructuredOutput("answer", schema.RootElement.Clone());
        var request = ProviderAdapterTestFactory.CreateRequest(null, structured) with
        {
            InvocationId = Guid.NewGuid().ToString("N"),
            ProviderId = connection.ProviderId,
            RequestControl = new ExpertRequestControl
            {
                Temperature = 0.6,
                TopP = 0.9,
                FrequencyPenalty = 0.1,
                PresencePenalty = 0.2,
                Seed = 42,
                StopSequences = ["END"]
            }
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI Compatible", connection),
            request,
            TestContext.CancellationToken);

        Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>());
        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        var root = body.RootElement;
        Assert.AreEqual(0.6, root.GetProperty("temperature").GetDouble());
        Assert.AreEqual(128, root.GetProperty("max_tokens").GetInt32());
        Assert.AreEqual(0.9, root.GetProperty("top_p").GetDouble());
        Assert.AreEqual(0.1, root.GetProperty("frequency_penalty").GetDouble());
        Assert.AreEqual(0.2, root.GetProperty("presence_penalty").GetDouble());
        Assert.AreEqual(42, root.GetProperty("seed").GetInt32());
        Assert.AreEqual("END", root.GetProperty("stop")[0].GetString());
        var format = root.GetProperty("response_format");
        Assert.AreEqual("json_schema", format.GetProperty("type").GetString());
        var jsonSchema = format.GetProperty("json_schema");
        Assert.AreEqual("answer", jsonSchema.GetProperty("name").GetString());
        Assert.IsTrue(jsonSchema.GetProperty("strict").GetBoolean());
        Assert.AreEqual("boolean", jsonSchema.GetProperty("schema").GetProperty("properties")
            .GetProperty("ok").GetProperty("type").GetString());
    }

    [TestMethod]
    [DataRow("OpenAI Compatible", 401, "AuthenticationFailed", "authentication", false)]
    [DataRow("OpenAI Compatible", 429, "ProviderRateLimited", "rate_limit", true)]
    [DataRow("GLM", 503, "ProviderRequestFailed", "provider", true)]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Workers_MapHttpFailureWithoutLeakingResponseBody(
        string protocol,
        int statusCode,
        string expectedCode,
        string expectedCategory,
        bool expectedRetryable)
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.Error(
                statusCode,
                $"{{\"error\":{{\"message\":\"{ProviderAdapterTestFactory.ApiKey} sensitive prompt secret-upstream-body\"}}}}"),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(protocol, server);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter(protocol, connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        Assert.ContainsSingle(server.Requests);
        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(expectedCode, failure.Error.Code);
        Assert.AreEqual(expectedCategory, failure.Error.Category);
        Assert.AreEqual(expectedRetryable, failure.Error.IsRetryable);
        Assert.Contains($"{protocol} returned {statusCode}", failure.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderAdapterTestFactory.ApiKey, failure.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive prompt", failure.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-upstream-body", failure.Error.Message, StringComparison.Ordinal);
        Assert.IsFalse(string.IsNullOrWhiteSpace(failure.Error.DiagnosticId));
        Assert.IsEmpty(events.OfType<InvocationCompletedProviderEvent>());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Worker_MalformedStreamFailsInvocationAndStaysAlive()
    {
        var calls = 0;
        await using var server = await FakeProviderServer.StartAsync(
            _ => Interlocked.Increment(ref calls) == 1
                ? FakeProviderResponse.EventStream(new FakeProviderChunk("data: {not-json}\n\n"))
                : ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection("OpenAI Compatible", server);
        var adapter = supervisor.CreateAdapter("OpenAI Compatible", connection);

        var first = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            CreateRequest(connection) with { InvocationId = "inv-malformed" },
            TestContext.CancellationToken);
        var failure = Assert.ContainsSingle(first.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderProtocolError", failure.Error.Code);
        Assert.IsFalse(failure.Error.IsRetryable);
        Assert.DoesNotContain("not-json", failure.Error.Message, StringComparison.Ordinal);

        var second = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            CreateRequest(connection) with { InvocationId = "inv-after-malformed" },
            TestContext.CancellationToken);
        Assert.IsEmpty(second.OfType<InvocationFailedProviderEvent>());
        Assert.ContainsSingle(second.OfType<InvocationCompletedProviderEvent>());
        Assert.HasCount(2, server.Requests);
    }

    [TestMethod]
    [DataRow("OpenAI Compatible")]
    [DataRow("GLM")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Workers_RequireApiKeyBeforeHttp(string protocol)
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(protocol, server, "");
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter(protocol, connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("AuthenticationFailed", failure.Error.Code);
        Assert.IsEmpty(server.Requests);
    }

    private static ProviderConnectionConfig CreateConnection(
        string protocol,
        FakeProviderServer server,
        string apiKey = ProviderAdapterTestFactory.ApiKey,
        string? authenticationHeader = null,
        string? authenticationScheme = null,
        string? userAgent = null) =>
        new(
            ProviderId: "worker-" + protocol.Replace(' ', '-'),
            Protocol: protocol,
            BaseUrl: new Uri(server.BaseAddress, "v1").AbsoluteUri,
            ApiKey: apiKey,
            AuthenticationHeader: authenticationHeader,
            AuthenticationScheme: authenticationScheme,
            UserAgent: userAgent,
            Models: [ProviderAdapterTestFactory.ModelId]);

    private static RuntimeProviderRequest CreateRequest(
        ProviderConnectionConfig connection,
        ToolDescriptor[]? tools = null) =>
        ProviderAdapterTestFactory.CreateRequest(tools) with
        {
            InvocationId = Guid.NewGuid().ToString("N"),
            ProviderId = connection.ProviderId
        };

    private static ToolDescriptor WeatherTool() =>
        new("weather", "host", "get_weather", "Gets weather.", """{"type":"object"}""");
}
