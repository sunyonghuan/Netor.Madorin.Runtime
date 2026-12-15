using System.Security.Cryptography;
using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Server.ProviderWorkers;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Provider.Tests;

/// <summary>验证 P3 四个专用兼容 Worker 的端点、认证、协议补丁与附件限制。</summary>
[TestClass]
public sealed class WorkerDedicatedCompatibleTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("Kimi", "kimi", "v1", true)]
    [DataRow("Aliyun", "aliyun", "v1", false)]
    [DataRow("Gemini", "gemini", "v1beta/openai", false)]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task DedicatedWorkers_UseCompatibleEndpointBearerAndNegotiatedCapabilities(
        string protocol,
        string slug,
        string basePath,
        bool expectsReasoning)
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(protocol, server, basePath, providerId: "worker-" + slug);
        var adapter = supervisor.CreateAdapter(protocol, connection);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            CreateRequest(connection),
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(
            "stop",
            Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);
        var request = Assert.ContainsSingle(server.Requests);
        Assert.AreEqual("POST", request.Method);
        Assert.AreEqual($"/{basePath}/chat/completions", request.Path);
        Assert.AreEqual($"Bearer {ProviderAdapterTestFactory.ApiKey}", request.Headers["Authorization"]);
        Assert.IsFalse(request.Headers.ContainsKey("api-key"));
        using var body = JsonDocument.Parse(request.Body);
        Assert.IsTrue(
            body.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.AreEqual(
            "sensitive prompt",
            body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.AreEqual(expectsReasoning, adapter.Capabilities.Reasoning);
        Assert.IsTrue(adapter.Capabilities.ToolCalling);
        Assert.IsTrue(adapter.Capabilities.Usage);
        Assert.IsTrue(supervisor.TryGetProcess(slug, out var process));
        Assert.IsTrue(process.ProcessId.HasValue);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AzureOpenAIWorker_UsesDeploymentPathApiVersionAndApiKeyHeader()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);

        var defaultConnection = CreateConnection(
            "Azure OpenAI",
            server,
            basePath: "proxy",
            providerId: "worker-azure-default");
        var defaultEvents = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Azure OpenAI", defaultConnection),
            CreateRequest(defaultConnection) with { ModelId = "deployment-a" },
            TestContext.CancellationToken);
        Assert.IsEmpty(defaultEvents.OfType<InvocationFailedProviderEvent>());
        Assert.ContainsSingle(defaultEvents.OfType<InvocationCompletedProviderEvent>());

        var customConnection = CreateConnection(
            "Azure OpenAI",
            server,
            basePath: string.Empty,
            providerId: "worker-azure-custom",
            apiVersion: "2025-04-01-preview");
        var customEvents = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Azure OpenAI", customConnection),
            CreateRequest(customConnection) with { ModelId = "deployment-b" },
            TestContext.CancellationToken);
        Assert.IsEmpty(customEvents.OfType<InvocationFailedProviderEvent>());
        Assert.ContainsSingle(customEvents.OfType<InvocationCompletedProviderEvent>());

        Assert.HasCount(2, server.Requests);
        var first = server.Requests[0];
        Assert.AreEqual("/proxy/openai/deployments/deployment-a/chat/completions", first.Path);
        Assert.AreEqual("?api-version=2024-10-21", first.QueryString);
        Assert.AreEqual(ProviderAdapterTestFactory.ApiKey, first.Headers["api-key"]);
        Assert.IsFalse(first.Headers.ContainsKey("Authorization"));
        using (var body = JsonDocument.Parse(first.Body))
        {
            Assert.AreEqual("deployment-a", body.RootElement.GetProperty("model").GetString());
        }

        var second = server.Requests[1];
        Assert.AreEqual("/openai/deployments/deployment-b/chat/completions", second.Path);
        Assert.AreEqual("?api-version=2025-04-01-preview", second.QueryString);
        Assert.AreEqual(ProviderAdapterTestFactory.ApiKey, second.Headers["api-key"]);
        Assert.IsFalse(second.Headers.ContainsKey("Authorization"));
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AzureOpenAIWorker_RejectsInvalidEndpointAndApiVersionBeforeHttp()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var resource = server.BaseAddress.AbsoluteUri.TrimEnd('/');
        (string BaseUrl, string? ApiVersion)[] cases =
        [
            (resource + "/?query=1", null),
            (resource + "/#fragment", null),
            (resource, "bad version"),
            (resource, new string('a', 129))
        ];

        foreach (var (baseUrl, apiVersion) in cases)
        {
            var connection = new ProviderConnectionConfig(
                ProviderId: "worker-azure-invalid",
                Protocol: "Azure OpenAI",
                BaseUrl: baseUrl,
                ApiKey: ProviderAdapterTestFactory.ApiKey,
                ApiVersion: apiVersion,
                Models: [ProviderAdapterTestFactory.ModelId]);
            var events = await ProviderAdapterTestFactory.CollectAsync(
                supervisor.CreateAdapter("Azure OpenAI", connection),
                CreateRequest(connection),
                TestContext.CancellationToken);

            var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
            Assert.AreEqual("ProviderRequestFailed", failure.Error.Code);
            Assert.IsFalse(failure.Error.IsRetryable);
            Assert.IsEmpty(events.OfType<InvocationCompletedProviderEvent>());
        }

        Assert.IsEmpty(server.Requests);
    }

    [TestMethod]
    [DataRow("Kimi", "v1")]
    [DataRow("Aliyun", "v1")]
    [DataRow("Azure OpenAI", "")]
    [DataRow("Gemini", "v1beta/openai")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task DedicatedWorkers_RequireApiKeyBeforeHttp(string protocol, string basePath)
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(protocol, server, basePath, apiKey: string.Empty);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter(protocol, connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("AuthenticationFailed", failure.Error.Code);
        Assert.IsEmpty(server.Requests);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task KimiWorker_InjectsThinkingMarksPartialAndOmitsBlankTextParts()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection("Kimi", server);
        byte[] imageBytes = [1, 2, 3];
        var blob = Reference(imageBytes, "image/png");
        using var arguments = JsonDocument.Parse("""{"path":"a.txt"}""");
        RuntimeProviderMessage[] messages =
        [
            new(
                RuntimeProviderRoles.User,
                [
                    new TextContentBlock(string.Empty),
                    new TextContentBlock("inspect"),
                    new BlobRefContentBlock(blob)
                ]),
            new(
                RuntimeProviderRoles.Assistant,
                [
                    new ReasoningContentBlock("hidden"),
                    new ToolCallContentBlock(
                        "call-1",
                        "weather",
                        "get_weather",
                        arguments.RootElement.Clone())
                ]),
            new(
                RuntimeProviderRoles.Tool,
                [
                    new ToolResultContentBlock(
                        "call-1",
                        "weather",
                        true,
                        [new TextContentBlock("sunny")])
                ]),
            new(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
        ];
        var opens = 0;
        var request = CreateRequest(connection, [WeatherTool()]) with
        {
            Messages = messages,
            OpenBlobRead = (reference, ct) =>
            {
                Assert.AreEqual(blob, reference);
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref opens);
                return Task.FromResult<Stream>(new MemoryStream(imageBytes, writable: false));
            }
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Kimi", connection),
            request,
            TestContext.CancellationToken);

        Assert.IsEmpty(
            events.OfType<InvocationFailedProviderEvent>(),
            string.Join(" | ", events.OfType<InvocationFailedProviderEvent>().Select(static item => item.Error.Message)));
        Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>());
        Assert.AreEqual(1, opens);
        var captured = Assert.ContainsSingle(server.Requests);
        using var body = JsonDocument.Parse(captured.Body);
        var root = body.RootElement;
        Assert.AreEqual("enabled", root.GetProperty("thinking").GetProperty("type").GetString());
        var serialized = root.GetProperty("messages").EnumerateArray().ToArray();
        Assert.HasCount(4, serialized);

        var userParts = serialized[0].GetProperty("content").EnumerateArray().ToArray();
        Assert.HasCount(2, userParts);
        Assert.AreEqual("text", userParts[0].GetProperty("type").GetString());
        Assert.AreEqual("inspect", userParts[0].GetProperty("text").GetString());
        Assert.AreEqual("image_url", userParts[1].GetProperty("type").GetString());

        var assistant = serialized[1];
        Assert.IsTrue(assistant.GetProperty("partial").GetBoolean());
        Assert.AreEqual(string.Empty, assistant.GetProperty("content").GetString());
        Assert.IsFalse(assistant.TryGetProperty("reasoning_content", out _));
        var call = assistant.GetProperty("tool_calls")[0];
        Assert.AreEqual("call-1", call.GetProperty("id").GetString());
        Assert.AreEqual("get_weather", call.GetProperty("function").GetProperty("name").GetString());
        Assert.AreEqual(
            """{"path":"a.txt"}""",
            call.GetProperty("function").GetProperty("arguments").GetString());
        Assert.AreEqual("sunny", serialized[2].GetProperty("content").GetString());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task KimiWorker_TruncatesToolsUsingDefaultAndExplicitMaxTools()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        ToolDescriptor[] tools =
        [
            .. Enumerable.Range(0, 130).Select(static index => new ToolDescriptor(
                $"tool-{index}",
                "host",
                $"provider_tool_{index:D3}",
                "Tool",
                """{"type":"object"}"""))
        ];

        var defaultConnection = CreateConnection("Kimi", server, providerId: "kimi-default");
        var defaultEvents = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Kimi", defaultConnection),
            CreateRequest(defaultConnection, tools),
            TestContext.CancellationToken);
        Assert.ContainsSingle(defaultEvents.OfType<InvocationCompletedProviderEvent>());

        var twoConnection = CreateConnection("Kimi", server, providerId: "kimi-two", maxTools: 2);
        var twoEvents = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Kimi", twoConnection),
            CreateRequest(twoConnection, tools),
            TestContext.CancellationToken);
        Assert.ContainsSingle(twoEvents.OfType<InvocationCompletedProviderEvent>());

        var zeroConnection = CreateConnection("Kimi", server, providerId: "kimi-zero", maxTools: 0);
        var zeroEvents = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Kimi", zeroConnection),
            CreateRequest(zeroConnection, tools),
            TestContext.CancellationToken);
        Assert.ContainsSingle(zeroEvents.OfType<InvocationCompletedProviderEvent>());

        Assert.HasCount(3, server.Requests);
        using (var body = JsonDocument.Parse(server.Requests[0].Body))
        {
            var declared = body.RootElement.GetProperty("tools").EnumerateArray().ToArray();
            Assert.HasCount(128, declared);
            Assert.AreEqual(
                "provider_tool_000",
                declared[0].GetProperty("function").GetProperty("name").GetString());
            Assert.AreEqual(
                "provider_tool_127",
                declared[^1].GetProperty("function").GetProperty("name").GetString());
        }

        using (var body = JsonDocument.Parse(server.Requests[1].Body))
        {
            Assert.HasCount(2, body.RootElement.GetProperty("tools").EnumerateArray());
        }

        using (var body = JsonDocument.Parse(server.Requests[2].Body))
        {
            Assert.HasCount(130, body.RootElement.GetProperty("tools").EnumerateArray());
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task KimiWorker_RejectsNegativeMaxToolsBeforeHttp()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection("Kimi", server, maxTools: -1);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Kimi", connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderRequestFailed", failure.Error.Code);
        Assert.IsFalse(failure.Error.IsRetryable);
        Assert.IsEmpty(server.Requests);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AliyunWorker_RejectsOversizedInlineVideoBeforeBlobReadOrHttp()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection("Aliyun", server);
        var blob = new BlobReference(
            "too-large",
            8_000_000,
            new string('0', 64),
            "video/mp4",
            "run:test",
            DateTimeOffset.UtcNow.AddMinutes(5));
        var opens = 0;
        var request = CreateRequest(connection) with
        {
            Messages =
            [
                new(RuntimeProviderRoles.User, [new BlobRefContentBlock(blob)])
            ],
            OpenBlobRead = (_, _) =>
            {
                Interlocked.Increment(ref opens);
                return Task.FromResult<Stream>(new MemoryStream([1, 2, 3], writable: false));
            }
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Aliyun", connection),
            request,
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderRequestFailed", failure.Error.Code);
        Assert.IsFalse(failure.Error.IsRetryable);
        Assert.AreEqual(0, opens);
        Assert.IsEmpty(server.Requests);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AliyunWorker_ConnectionCapabilitiesAllowCurrentReasoning()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection("Aliyun", server) with
        {
            Capabilities = new ProviderCapabilities(
                Streaming: true,
                ToolCalling: true,
                Reasoning: true)
        };
        var request = CreateRequest(connection) with
        {
            Messages =
            [
                new(RuntimeProviderRoles.Assistant, [new ReasoningContentBlock("current thinking")]),
                new(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
            ],
            HistoryMessageCount = 0
        };

        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Aliyun", connection),
            request,
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>());
        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        Assert.DoesNotContain(
            "current thinking",
            body.RootElement.GetRawText(),
            StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AliyunWorker_ConnectionCapabilitiesRejectCurrentToolCallBeforeHttp()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAICompatible),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection("Aliyun", server) with
        {
            Capabilities = new ProviderCapabilities(Streaming: true, ToolCalling: false)
        };
        using var arguments = JsonDocument.Parse("{}");
        var request = CreateRequest(connection) with
        {
            Messages =
            [
                new(
                    RuntimeProviderRoles.Assistant,
                    [
                        new ToolCallContentBlock(
                            "call-1",
                            "weather",
                            "get_weather",
                            arguments.RootElement.Clone())
                    ])
            ],
            HistoryMessageCount = 0
        };

        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("Aliyun", connection),
            request,
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("CapabilityNotSupported", failure.Error.Code);
        Assert.AreEqual("capability", failure.Error.Category);
        Assert.IsEmpty(server.Requests);
    }

    private static ProviderConnectionConfig CreateConnection(
        string protocol,
        FakeProviderServer server,
        string basePath = "v1",
        string apiKey = ProviderAdapterTestFactory.ApiKey,
        string? providerId = null,
        string? apiVersion = null,
        int? maxTools = null)
    {
        var baseUrl = string.IsNullOrEmpty(basePath)
            ? server.BaseAddress.AbsoluteUri
            : new Uri(server.BaseAddress, basePath).AbsoluteUri;
        return new ProviderConnectionConfig(
            ProviderId: providerId ?? "worker-" + protocol.Replace(' ', '-'),
            Protocol: protocol,
            BaseUrl: baseUrl,
            ApiKey: apiKey,
            ApiVersion: apiVersion,
            MaxTools: maxTools,
            Models: [ProviderAdapterTestFactory.ModelId]);
    }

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

    private static BlobReference Reference(byte[] bytes, string mime) => new(
        "private-test-blob",
        bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)),
        mime,
        "run:test",
        DateTimeOffset.UtcNow.AddHours(1));
}
