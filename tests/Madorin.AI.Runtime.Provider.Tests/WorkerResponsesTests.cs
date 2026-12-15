using System.Security.Cryptography;
using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Contracts.Serialization;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Server.ProviderWorkers;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Provider.Tests;

/// <summary>验证 P4 OpenAI Responses Lite Worker 的协议搬运、边界与失败归一。</summary>
[TestClass]
public sealed class WorkerResponsesTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_StreamsTextReasoningUsageAndBuildsResponsesRequest()
    {
        const string payload =
            "event: response.reasoning_summary_text.delta\n" +
            "data: {\"type\":\"response.reasoning_summary_text.delta\",\"item_id\":\"reasoning-1\",\"output_index\":0,\"delta\":\"think\"}\n\n" +
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg-1\",\"output_index\":1,\"delta\":\"Hel\"}\n\n" +
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg-1\",\"output_index\":1,\"delta\":\"lo\"}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp-1\",\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":5,\"output_tokens\":2}}}\n\n" +
            "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(
            "think",
            string.Concat(events.OfType<ReasoningDeltaProviderEvent>().Select(static item => item.Delta)));
        Assert.AreEqual(
            "Hello",
            string.Concat(events.OfType<TextDeltaProviderEvent>().Select(static item => item.Delta)));
        var usage = Assert.ContainsSingle(events.OfType<UsageUpdatedProviderEvent>());
        Assert.AreEqual(5, usage.InputTokens);
        Assert.AreEqual(2, usage.OutputTokens);
        Assert.AreEqual(ProviderUsageAccuracy.Exact, usage.Accuracy);
        Assert.AreEqual(
            "stop",
            Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);

        var request = Assert.ContainsSingle(server.Requests);
        Assert.AreEqual("POST", request.Method);
        Assert.AreEqual("/v1/responses", request.Path);
        Assert.AreEqual("text/event-stream", request.Headers["Accept"]);
        Assert.AreEqual($"Bearer {ProviderAdapterTestFactory.ApiKey}", request.Headers["Authorization"]);
        Assert.AreEqual("Madorin-AI-Runtime/1.0", request.Headers["User-Agent"]);
        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        Assert.AreEqual(ProviderAdapterTestFactory.ModelId, root.GetProperty("model").GetString());
        Assert.IsTrue(root.GetProperty("stream").GetBoolean());
        Assert.IsFalse(root.GetProperty("store").GetBoolean());
        var include = root.GetProperty("include").EnumerateArray().Select(static item => item.GetString()).ToArray();
        CollectionAssert.Contains(include, "reasoning.encrypted_content");
        var input = root.GetProperty("input");
        Assert.HasCount(1, input.EnumerateArray().ToArray());
        var message = input[0];
        Assert.AreEqual("message", message.GetProperty("type").GetString());
        Assert.AreEqual("user", message.GetProperty("role").GetString());
        var content = message.GetProperty("content")[0];
        Assert.AreEqual("input_text", content.GetProperty("type").GetString());
        Assert.AreEqual("sensitive prompt", content.GetProperty("text").GetString());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_UsesConfiguredUserAgentAndCustomAuthenticationHeader()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(
            server,
            authenticationHeader: "X-OpenAI-Key",
            authenticationScheme: "Token",
            userAgent: "axis-code-madorin/1.0");

        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>());
        var request = Assert.ContainsSingle(server.Requests);
        Assert.AreEqual($"Token {ProviderAdapterTestFactory.ApiKey}", request.Headers["X-OpenAI-Key"]);
        Assert.IsFalse(request.Headers.ContainsKey("Authorization"));
        Assert.AreEqual("axis-code-madorin/1.0", request.Headers["User-Agent"]);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_NonStreamingMapsTextReasoningToolUsageAndFinishReason()
    {
        const string responseBody =
            "{\"id\":\"resp-1\",\"object\":\"response\",\"status\":\"completed\",\"output\":[" +
            "{\"type\":\"reasoning\",\"id\":\"reasoning-1\",\"summary\":[{\"type\":\"summary_text\",\"text\":\"think\"}],\"encrypted_content\":\"encrypted-marker\"}," +
            "{\"type\":\"message\",\"id\":\"msg-1\",\"status\":\"completed\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"OK\"}]}," +
            "{\"type\":\"function_call\",\"id\":\"fc-1\",\"call_id\":\"call-1\",\"name\":\"get_weather\",\"arguments\":\"{\\\"city\\\":\\\"Shanghai\\\"}\"}" +
            "],\"usage\":{\"input_tokens\":3,\"output_tokens\":1}}";
        await using var server = await FakeProviderServer.StartAsync(
            _ => new FakeProviderResponse(200, "application/json", [new FakeProviderChunk(responseBody)]),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var request = CreateRequest(connection, [WeatherTool()]) with { UseNonStreamingResponse = true };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            request,
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(
            "think",
            string.Concat(events.OfType<ReasoningDeltaProviderEvent>().Select(static item => item.Delta)));
        Assert.AreEqual(
            "OK",
            string.Concat(events.OfType<TextDeltaProviderEvent>().Select(static item => item.Delta)));
        var delta = Assert.ContainsSingle(events.OfType<ToolCallDeltaProviderEvent>());
        Assert.AreEqual("call-1", delta.CallId);
        Assert.AreEqual("get_weather", delta.Name);
        Assert.AreEqual("{\"city\":\"Shanghai\"}", delta.ArgumentsDelta);
        var tool = Assert.ContainsSingle(events.OfType<ToolCallCompleteProviderEvent>());
        Assert.AreEqual("call-1", tool.CallId);
        Assert.AreEqual("weather", tool.ToolId);
        Assert.AreEqual("get_weather", tool.Name);
        Assert.AreEqual("{\"city\":\"Shanghai\"}", tool.ArgumentsJson);
        var usage = Assert.ContainsSingle(events.OfType<UsageUpdatedProviderEvent>());
        Assert.AreEqual(3, usage.InputTokens);
        Assert.AreEqual(1, usage.OutputTokens);
        Assert.AreEqual(
            "tool_calls",
            Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);
        Assert.DoesNotContain(
            "encrypted-marker",
            string.Join("|", events.OfType<ReasoningDeltaProviderEvent>().Select(static item => item.Delta)),
            StringComparison.Ordinal);

        var captured = Assert.ContainsSingle(server.Requests);
        Assert.IsFalse(captured.Headers.ContainsKey("Accept"));
        using var body = JsonDocument.Parse(captured.Body);
        Assert.IsFalse(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.IsFalse(body.RootElement.GetProperty("store").GetBoolean());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_StreamsToolCallDeltasAndRestoresToolId()
    {
        const string payload =
            "event: response.output_item.added\n" +
            "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"id\":\"fc-1\",\"type\":\"function_call\",\"status\":\"in_progress\",\"arguments\":\"\",\"call_id\":\"call-1\",\"name\":\"cancel_job\"}}\n\n" +
            "event: response.function_call_arguments.delta\n" +
            "data: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc-1\",\"output_index\":0,\"delta\":\"{\\\"city\\\":\"}\n\n" +
            "event: response.function_call_arguments.delta\n" +
            "data: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc-1\",\"output_index\":0,\"delta\":\"\\\"Shanghai\\\"}\"}\n\n" +
            "event: response.function_call_arguments.done\n" +
            "data: {\"type\":\"response.function_call_arguments.done\",\"item_id\":\"fc-1\",\"output_index\":0,\"arguments\":\"{\\\"city\\\":\\\"Shanghai\\\"}\"}\n\n" +
            "event: response.output_item.done\n" +
            "data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"id\":\"fc-1\",\"type\":\"function_call\",\"status\":\"completed\",\"arguments\":\"{\\\"city\\\":\\\"Shanghai\\\"}\",\"call_id\":\"call-1\",\"name\":\"cancel_job\"}}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":5,\"output_tokens\":3}}}\n\n" +
            "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        ToolDescriptor[] tools = [new("tool-dot", "builtin", "cancel.job", "Cancel a job", "{\"type\":\"object\"}")];
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection, tools),
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        var deltas = events.OfType<ToolCallDeltaProviderEvent>().ToArray();
        Assert.HasCount(2, deltas);
        Assert.AreEqual("call-1", deltas[0].CallId);
        Assert.AreEqual("cancel_job", deltas[0].Name);
        Assert.AreEqual("{\"city\":\"Shanghai\"}", string.Concat(deltas.Select(static item => item.ArgumentsDelta)));
        var complete = Assert.ContainsSingle(events.OfType<ToolCallCompleteProviderEvent>());
        Assert.AreEqual("call-1", complete.CallId);
        Assert.AreEqual("tool-dot", complete.ToolId);
        Assert.AreEqual("cancel_job", complete.Name);
        Assert.AreEqual("{\"city\":\"Shanghai\"}", complete.ArgumentsJson);
        Assert.AreEqual(
            "tool_calls",
            Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);

        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        var declared = Assert.ContainsSingle(body.RootElement.GetProperty("tools").EnumerateArray());
        Assert.AreEqual("function", declared.GetProperty("type").GetString());
        Assert.AreEqual("cancel_job", declared.GetProperty("name").GetString());
        Assert.AreEqual("Cancel a job", declared.GetProperty("description").GetString());
        Assert.AreEqual("object", declared.GetProperty("parameters").GetProperty("type").GetString());
    }

    [TestMethod]
    [DataRow("{\"city\":\"Shanghai\"}", false)]
    [DataRow("", true)]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_ToolCallOnlyInOutputItemDoneEmitsOneDeltaAndOneComplete(
        string arguments,
        bool expectEmptyObject)
    {
        var encodedArguments = JsonSerializer.Serialize(arguments, RuntimeJsonContext.Default.String);
        var payload =
            "event: response.output_item.done\n" +
            "data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"id\":\"fc-1\",\"type\":\"function_call\",\"status\":\"completed\",\"arguments\":" + encodedArguments + ",\"call_id\":\"call-1\",\"name\":\"get_weather\"}}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[{\"id\":\"fc-1\",\"type\":\"function_call\",\"status\":\"completed\",\"arguments\":" + encodedArguments + ",\"call_id\":\"call-1\",\"name\":\"get_weather\"}],\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n" +
            "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection, [WeatherTool()]),
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        var expected = expectEmptyObject ? "{}" : arguments;
        var delta = Assert.ContainsSingle(events.OfType<ToolCallDeltaProviderEvent>());
        Assert.AreEqual("call-1", delta.CallId);
        Assert.AreEqual("get_weather", delta.Name);
        Assert.AreEqual(expected, delta.ArgumentsDelta);
        var complete = Assert.ContainsSingle(events.OfType<ToolCallCompleteProviderEvent>());
        Assert.AreEqual(expected, complete.ArgumentsJson);
        Assert.AreEqual("weather", complete.ToolId);
        Assert.AreEqual(
            "tool_calls",
            Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_MapsRequestControlToolsAndStructuredOutput()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        using var schema = JsonDocument.Parse(
            "{\"type\":\"object\",\"properties\":{\"ok\":{\"type\":\"boolean\"}},\"required\":[\"ok\"]}");
        var structured = new RuntimeStructuredOutput("answer", schema.RootElement.Clone());
        var request = CreateRequest(connection, [WeatherTool()], structured) with
        {
            RequestControl = new ExpertRequestControl
            {
                Temperature = 0.6,
                TopP = 0.9,
                MaxTokens = 256,
                FrequencyPenalty = 0.1,
                PresencePenalty = 0.2,
                Seed = 42,
                StopSequences = ["END"]
            }
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            request,
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        var root = body.RootElement;
        Assert.AreEqual(0.6, root.GetProperty("temperature").GetDouble());
        Assert.AreEqual(0.9, root.GetProperty("top_p").GetDouble());
        Assert.AreEqual(256, root.GetProperty("max_output_tokens").GetInt32());
        Assert.IsFalse(root.TryGetProperty("frequency_penalty", out _));
        Assert.IsFalse(root.TryGetProperty("presence_penalty", out _));
        Assert.IsFalse(root.TryGetProperty("seed", out _));
        Assert.IsFalse(root.TryGetProperty("stop", out _));
        var format = root.GetProperty("text").GetProperty("format");
        Assert.AreEqual("json_schema", format.GetProperty("type").GetString());
        Assert.AreEqual("answer", format.GetProperty("name").GetString());
        Assert.IsTrue(format.GetProperty("strict").GetBoolean());
        Assert.AreEqual(
            "boolean",
            format.GetProperty("schema").GetProperty("properties").GetProperty("ok").GetProperty("type").GetString());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_StreamCompletedOnlyOutputFallbackEmitsMessageAndToolCall()
    {
        const string payload =
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[" +
            "{\"type\":\"message\",\"id\":\"msg-1\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Hello\"}]}," +
            "{\"type\":\"function_call\",\"id\":\"fc-1\",\"call_id\":\"call-1\",\"name\":\"get_weather\",\"arguments\":\"{\\\"city\\\":\\\"Shanghai\\\"}\"}" +
            "],\"usage\":{\"input_tokens\":5,\"output_tokens\":2}}}\n\n" +
            "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection, [WeatherTool()]),
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(
            "Hello",
            string.Concat(events.OfType<TextDeltaProviderEvent>().Select(static item => item.Delta)));
        Assert.AreEqual(
            "{\"city\":\"Shanghai\"}",
            string.Concat(events.OfType<ToolCallDeltaProviderEvent>().Select(static item => item.ArgumentsDelta)));
        var tool = Assert.ContainsSingle(events.OfType<ToolCallCompleteProviderEvent>());
        Assert.AreEqual("call-1", tool.CallId);
        Assert.AreEqual("weather", tool.ToolId);
        Assert.AreEqual(
            "tool_calls",
            Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_MapsHistoryMessagesAndAttachmentsIntoResponsesInput()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        byte[] imageBytes = [1, 2, 3];
        byte[] pdfBytes = [4, 5, 6, 7];
        var imageBlob = Reference(imageBytes, "image/png");
        var pdfBlob = Reference(pdfBytes, "application/pdf");
        using var arguments = JsonDocument.Parse("{\"path\":\"a.txt\"}");
        RuntimeProviderMessage[] messages =
        [
            new(
                RuntimeProviderRoles.User,
                [new TextContentBlock("inspect"), new BlobRefContentBlock(imageBlob)]),
            new(
                RuntimeProviderRoles.Assistant,
                [
                    new ReasoningContentBlock("think"),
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
                        [new TextContentBlock("sunny"), new BlobRefContentBlock(pdfBlob)])
                ]),
            new(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
        ];
        var opens = 0;
        var request = CreateRequest(connection, [WeatherTool()]) with
        {
            Messages = messages,
            HistoryMessageCount = messages.Length,
            OpenBlobRead = (reference, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref opens);
                var bytes = reference.BlobId == imageBlob.BlobId ? imageBytes : pdfBytes;
                return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
            }
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            request,
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>());
        Assert.AreEqual(2, opens);
        var captured = Assert.ContainsSingle(server.Requests);
        Assert.DoesNotContain(imageBlob.BlobId, captured.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(pdfBlob.BlobId, captured.Body, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(captured.Body);
        var input = body.RootElement.GetProperty("input");
        Assert.HasCount(5, input.EnumerateArray().ToArray());

        var user = input[0];
        Assert.AreEqual("user", user.GetProperty("role").GetString());
        var userParts = user.GetProperty("content").EnumerateArray().ToArray();
        Assert.HasCount(2, userParts);
        Assert.AreEqual("input_text", userParts[0].GetProperty("type").GetString());
        Assert.AreEqual("inspect", userParts[0].GetProperty("text").GetString());
        Assert.AreEqual("input_image", userParts[1].GetProperty("type").GetString());
        Assert.AreEqual(
            "data:image/png;base64," + Convert.ToBase64String(imageBytes),
            userParts[1].GetProperty("image_url").GetString());

        var reasoning = input[1];
        Assert.AreEqual("reasoning", reasoning.GetProperty("type").GetString());
        Assert.AreEqual("think", reasoning.GetProperty("summary")[0].GetProperty("text").GetString());
        Assert.IsFalse(reasoning.TryGetProperty("encrypted_content", out _));

        var toolCall = input[2];
        Assert.AreEqual("function_call", toolCall.GetProperty("type").GetString());
        Assert.AreEqual("call-1", toolCall.GetProperty("call_id").GetString());
        Assert.AreEqual("get_weather", toolCall.GetProperty("name").GetString());
        Assert.AreEqual("{\"path\":\"a.txt\"}", toolCall.GetProperty("arguments").GetString());

        var toolResult = input[3];
        Assert.AreEqual("function_call_output", toolResult.GetProperty("type").GetString());
        Assert.AreEqual("call-1", toolResult.GetProperty("call_id").GetString());
        var output = toolResult.GetProperty("output").EnumerateArray().ToArray();
        Assert.HasCount(2, output);
        Assert.AreEqual("input_text", output[0].GetProperty("type").GetString());
        Assert.AreEqual("sunny", output[0].GetProperty("text").GetString());
        Assert.AreEqual("input_file", output[1].GetProperty("type").GetString());
        Assert.AreEqual("attachment.pdf", output[1].GetProperty("filename").GetString());
        Assert.AreEqual(
            "data:application/pdf;base64," + Convert.ToBase64String(pdfBytes),
            output[1].GetProperty("file_data").GetString());

        Assert.AreEqual("continue", input[4].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_RejectsUnsupportedMediaBeforeReadingBlobsOrHttp()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var validImage = Reference([1, 2, 3], "image/png");
        var invalidAudio = Reference([4, 5, 6], "audio/wav");
        var opens = 0;
        var request = CreateRequest(connection) with
        {
            Messages =
            [
                new(
                    RuntimeProviderRoles.User,
                    [
                        new BlobRefContentBlock(validImage),
                        new BlobRefContentBlock(invalidAudio)
                    ])
            ],
            OpenBlobRead = (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref opens);
                return Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));
            }
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            request,
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderRequestFailed", failure.Error.Code);
        Assert.IsFalse(failure.Error.IsRetryable);
        Assert.Contains("codec", failure.Error.Message, StringComparison.Ordinal);
        Assert.Contains("audio/wav", failure.Error.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, opens);
        Assert.IsEmpty(server.Requests);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_ReplaysEncryptedReasoningWithoutStreamingSignature()
    {
        var marker = "openai-encrypted-" + Guid.NewGuid().ToString("N");
        var calls = 0;
        await using var server = await FakeProviderServer.StartAsync(
            _ => Interlocked.Increment(ref calls) == 1
                ? ProviderProtocolScripts.OpenAIEncryptedReasoning(marker)
                : ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(
            server,
            providerId: "openai-signature-" + Guid.NewGuid().ToString("N"));
        var adapter = supervisor.CreateAdapter("OpenAI", connection);
        var request = CreateRequest(connection);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            request,
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(
            "think",
            string.Concat(events.OfType<ReasoningDeltaProviderEvent>().Select(static item => item.Delta)));
        Assert.IsEmpty(
            events.OfType<ReasoningDeltaProviderEvent>()
                .SelectMany(static item => item.ProviderExtensions ?? []));
        Assert.DoesNotContain(marker, Assert.ContainsSingle(server.Requests).Body, StringComparison.Ordinal);

        var followUp = request with
        {
            InvocationId = Guid.NewGuid().ToString("N"),
            Messages =
            [
                new(RuntimeProviderRoles.Assistant, [new ReasoningContentBlock("think")]),
                new(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
            ],
            HistoryMessageCount = 1
        };
        var followEvents = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            followUp,
            TestContext.CancellationToken);

        Assert.IsEmpty(followEvents.OfType<InvocationFailedProviderEvent>());
        Assert.ContainsSingle(followEvents.OfType<InvocationCompletedProviderEvent>());
        Assert.HasCount(2, server.Requests);
        Assert.Contains(marker, server.Requests[1].Body, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(server.Requests[1].Body);
        var reasoning = body.RootElement.GetProperty("input")[0];
        Assert.AreEqual("reasoning", reasoning.GetProperty("type").GetString());
        Assert.AreEqual(marker, reasoning.GetProperty("encrypted_content").GetString());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_UsesOwnReasoningSignatureAndOmitsForeignExtensions()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var ownExtension = ProviderExtensionData.CreateString(
            "provider.openai",
            "reasoning.signature",
            "own-signature-marker");
        var foreignExtension = ProviderExtensionData.CreateString(
            "provider.anthropic",
            "reasoning.signature",
            "foreign-signature-marker");
        var request = CreateRequest(connection) with
        {
            Messages =
            [
                new(
                    RuntimeProviderRoles.Assistant,
                    [new ReasoningContentBlock("own think", [ownExtension, foreignExtension])]),
                new(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
            ],
            HistoryMessageCount = 1
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            request,
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        var adjustment = Assert.ContainsSingle(events.OfType<ProjectionAdjustedProviderEvent>());
        Assert.AreEqual("provider_extension_omitted", adjustment.Code);
        Assert.AreEqual("provider.anthropic", adjustment.ExtensionNamespace);
        Assert.AreEqual("reasoning.signature", adjustment.ExtensionName);
        var captured = Assert.ContainsSingle(server.Requests);
        Assert.Contains("own-signature-marker", captured.Body, StringComparison.Ordinal);
        Assert.Contains("own think", captured.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign-signature-marker", captured.Body, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(captured.Body);
        var reasoning = body.RootElement.GetProperty("input")[0];
        Assert.AreEqual("own-signature-marker", reasoning.GetProperty("encrypted_content").GetString());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_FiltersHistoricalReasoningAndRejectsUnsupportedCurrentCapabilities()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var noReasoning = CreateConnection(
            server,
            capabilities: new ProviderCapabilities(Streaming: true, Reasoning: false));
        using var arguments = JsonDocument.Parse("{\"path\":\"a.txt\"}");
        RuntimeProviderMessage[] history =
        [
            new(RuntimeProviderRoles.User, [new TextContentBlock("inspect")]),
            new(
                RuntimeProviderRoles.Assistant,
                [
                    new ReasoningContentBlock("historical thinking"),
                    new ToolCallContentBlock(
                        "c",
                        "weather",
                        "get_weather",
                        arguments.RootElement.Clone())
                ]),
            new(
                RuntimeProviderRoles.Tool,
                [new ToolResultContentBlock("c", "weather", true, [new TextContentBlock("sunny")])]),
            new(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
        ];
        var adapter = supervisor.CreateAdapter("OpenAI", noReasoning);
        var historyRequest = CreateRequest(noReasoning, [WeatherTool()]) with
        {
            Messages = history,
            HistoryMessageCount = history.Length
        };
        var historyEvents = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            historyRequest,
            TestContext.CancellationToken);

        Assert.IsEmpty(historyEvents.OfType<InvocationFailedProviderEvent>());
        Assert.ContainsSingle(historyEvents.OfType<InvocationCompletedProviderEvent>());
        var captured = Assert.ContainsSingle(server.Requests);
        Assert.DoesNotContain("historical thinking", captured.Body, StringComparison.Ordinal);

        var currentReasoning = historyRequest with
        {
            InvocationId = Guid.NewGuid().ToString("N"),
            HistoryMessageCount = 0
        };
        var reasoningEvents = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            currentReasoning,
            TestContext.CancellationToken);
        var reasoningFailure = Assert.ContainsSingle(reasoningEvents.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("CapabilityNotSupported", reasoningFailure.Error.Code);
        Assert.AreEqual("capability", reasoningFailure.Error.Category);
        Assert.IsFalse(reasoningFailure.Error.IsRetryable);
        Assert.ContainsSingle(server.Requests);

        var noTools = CreateConnection(
            server,
            capabilities: new ProviderCapabilities(
                Streaming: true,
                ToolCalling: false,
                Reasoning: true));
        var toolRequest = CreateRequest(noTools, [WeatherTool()]) with
        {
            Messages =
            [
                new(RuntimeProviderRoles.User, [new TextContentBlock("inspect")]),
                new(
                    RuntimeProviderRoles.Assistant,
                    [
                        new ToolCallContentBlock(
                            "c",
                            "weather",
                            "get_weather",
                            arguments.RootElement.Clone())
                    ]),
                new(
                    RuntimeProviderRoles.Tool,
                    [new ToolResultContentBlock("c", "weather", true, [new TextContentBlock("sunny")])])
            ],
            HistoryMessageCount = 0
        };
        var toolEvents = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", noTools),
            toolRequest,
            TestContext.CancellationToken);
        var toolFailure = Assert.ContainsSingle(toolEvents.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("CapabilityNotSupported", toolFailure.Error.Code);
        Assert.AreEqual("capability", toolFailure.Error.Category);
        Assert.IsFalse(toolFailure.Error.IsRetryable);
        Assert.ContainsSingle(server.Requests);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_RespectsMaxToolsAndRejectsInvalidMaxTools()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        ToolDescriptor[] tools =
        [
            WeatherTool(),
            new("search", "host", "search_web", "Search the web.", "{\"type\":\"object\"}")
        ];

        var limited = CreateConnection(server, maxTools: 1);
        var limitedEvents = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", limited),
            CreateRequest(limited, tools),
            TestContext.CancellationToken);
        Assert.ContainsSingle(limitedEvents.OfType<InvocationCompletedProviderEvent>());
        using (var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body))
        {
            var declared = body.RootElement.GetProperty("tools").EnumerateArray().ToArray();
            Assert.HasCount(1, declared);
            Assert.AreEqual("get_weather", declared[0].GetProperty("name").GetString());
        }

        var unlimited = CreateConnection(server, maxTools: 0);
        var unlimitedEvents = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", unlimited),
            CreateRequest(unlimited, tools),
            TestContext.CancellationToken);
        Assert.ContainsSingle(unlimitedEvents.OfType<InvocationCompletedProviderEvent>());
        using (var body = JsonDocument.Parse(server.Requests[1].Body))
        {
            Assert.HasCount(2, body.RootElement.GetProperty("tools").EnumerateArray().ToArray());
        }

        var invalid = CreateConnection(server, maxTools: -1);
        var invalidEvents = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", invalid),
            CreateRequest(invalid, tools),
            TestContext.CancellationToken);
        var failure = Assert.ContainsSingle(invalidEvents.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderRequestFailed", failure.Error.Code);
        Assert.IsFalse(failure.Error.IsRetryable);
        Assert.HasCount(2, server.Requests);
    }

    [TestMethod]
    [DataRow(401, "AuthenticationFailed", "authentication", false)]
    [DataRow(429, "ProviderRateLimited", "rate_limit", true)]
    [DataRow(503, "ProviderRequestFailed", "provider", true)]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_MapsHttpFailureWithoutLeakingResponseBody(
        int statusCode,
        string expectedCode,
        string expectedCategory,
        bool expectedRetryable)
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.Error(
                statusCode,
                "{\"error\":{\"message\":\"" + ProviderAdapterTestFactory.ApiKey
                    + " sensitive prompt secret-upstream-body\"}}"),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        Assert.ContainsSingle(server.Requests);
        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(expectedCode, failure.Error.Code);
        Assert.AreEqual(expectedCategory, failure.Error.Category);
        Assert.AreEqual(expectedRetryable, failure.Error.IsRetryable);
        Assert.Contains($"OpenAI returned {statusCode}", failure.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderAdapterTestFactory.ApiKey, failure.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive prompt", failure.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-upstream-body", failure.Error.Message, StringComparison.Ordinal);
        Assert.IsFalse(string.IsNullOrWhiteSpace(failure.Error.DiagnosticId));
        Assert.IsEmpty(events.OfType<InvocationCompletedProviderEvent>());
    }

    [TestMethod]
    [DataRow("query")]
    [DataRow("fragment")]
    [DataRow("ftp")]
    [DataRow("relative")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_RejectsInvalidBaseUrlBeforeHttp(string problem)
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        var baseUrl = problem switch
        {
            "query" => new Uri(server.BaseAddress, "v1?api-version=1").AbsoluteUri,
            "fragment" => new Uri(server.BaseAddress, "v1#fragment").AbsoluteUri,
            "ftp" => "ftp://example.invalid/v1",
            _ => "/v1"
        };
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server, baseUrl: baseUrl);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderRequestFailed", failure.Error.Code);
        Assert.IsFalse(failure.Error.IsRetryable);
        Assert.Contains("base URL is invalid", failure.Error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(server.Requests);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_RequiresApiKeyBeforeHttp()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server, apiKey: string.Empty);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("AuthenticationFailed", failure.Error.Code);
        Assert.IsFalse(failure.Error.IsRetryable);
        Assert.IsEmpty(server.Requests);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_MalformedOrFailedStreamStaysAlive()
    {
        var calls = 0;
        await using var server = await FakeProviderServer.StartAsync(
            _ => Interlocked.Increment(ref calls) switch
            {
                1 => FakeProviderResponse.EventStream(new FakeProviderChunk("data: {not-json}\n\n")),
                2 => FakeProviderResponse.EventStream(),
                3 => FakeProviderResponse.EventStream(new FakeProviderChunk(
                    "event: response.failed\n" +
                    "data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\","
                    + "\"error\":{\"code\":\"rate_limit_exceeded\",\"message\":\"secret-upstream-body\"}}}\n\n")),
                _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI)
            },
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var adapter = supervisor.CreateAdapter("OpenAI", connection);

        var malformed = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            CreateRequest(connection) with { InvocationId = "inv-malformed" },
            TestContext.CancellationToken);
        var malformedFailure = Assert.ContainsSingle(malformed.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderProtocolError", malformedFailure.Error.Code);
        Assert.IsFalse(malformedFailure.Error.IsRetryable);
        Assert.DoesNotContain("not-json", malformedFailure.Error.Message, StringComparison.Ordinal);

        var empty = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            CreateRequest(connection) with { InvocationId = "inv-empty-stream" },
            TestContext.CancellationToken);
        var emptyFailure = Assert.ContainsSingle(empty.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderProtocolError", emptyFailure.Error.Code);
        Assert.IsFalse(emptyFailure.Error.IsRetryable);

        var failed = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            CreateRequest(connection) with { InvocationId = "inv-failed-event" },
            TestContext.CancellationToken);
        var failedEvent = Assert.ContainsSingle(failed.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderRateLimited", failedEvent.Error.Code);
        Assert.AreEqual("rate_limit", failedEvent.Error.Category);
        Assert.IsTrue(failedEvent.Error.IsRetryable);
        Assert.DoesNotContain("secret-upstream-body", failedEvent.Error.Message, StringComparison.Ordinal);

        var recovered = await ProviderAdapterTestFactory.CollectAsync(
            adapter,
            CreateRequest(connection) with { InvocationId = "inv-recovered" },
            TestContext.CancellationToken);
        Assert.IsEmpty(recovered.OfType<InvocationFailedProviderEvent>());
        Assert.ContainsSingle(recovered.OfType<InvocationCompletedProviderEvent>());
        Assert.HasCount(4, server.Requests);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_StreamEndingAfterUpdatesAdjustsFinishReasonAndUsage()
    {
        const string payload =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg-1\",\"output_index\":0,\"delta\":\"Hel\"}\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection),
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(
            "Hel",
            string.Concat(events.OfType<TextDeltaProviderEvent>().Select(static item => item.Delta)));
        var adjustment = Assert.ContainsSingle(events.OfType<ProjectionAdjustedProviderEvent>());
        Assert.AreEqual("stream_ended_without_finish_reason", adjustment.Code);
        Assert.AreEqual("openai", adjustment.ExtensionNamespace);
        Assert.AreEqual("finish_reason", adjustment.ExtensionName);
        var usage = Assert.ContainsSingle(events.OfType<UsageUpdatedProviderEvent>());
        Assert.AreEqual(ProviderUsageAccuracy.Unknown, usage.Accuracy);
        Assert.IsNull(usage.InputTokens);
        Assert.IsNull(usage.OutputTokens);
        Assert.AreEqual(
            "stop",
            Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);
    }

    [TestMethod]
    [DataRow("max_output_tokens", "length")]
    [DataRow("content_filter", "content_filter")]
    [DataRow("other", "stop")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_MapsIncompleteReasonAndUnknownUsage(
        string reason,
        string expectedFinishReason)
    {
        var responseBody =
            "{\"id\":\"resp-1\",\"object\":\"response\",\"status\":\"incomplete\","
            + "\"incomplete_details\":{\"reason\":\"" + reason + "\"},"
            + "\"output\":[{\"type\":\"message\",\"id\":\"msg-1\",\"role\":\"assistant\","
            + "\"content\":[{\"type\":\"output_text\",\"text\":\"OK\"}]}]}";
        await using var server = await FakeProviderServer.StartAsync(
            _ => new FakeProviderResponse(200, "application/json", [new FakeProviderChunk(responseBody)]),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection) with { UseNonStreamingResponse = true },
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(
            "OK",
            string.Concat(events.OfType<TextDeltaProviderEvent>().Select(static item => item.Delta)));
        var usage = Assert.ContainsSingle(events.OfType<UsageUpdatedProviderEvent>());
        Assert.AreEqual(ProviderUsageAccuracy.Unknown, usage.Accuracy);
        Assert.IsNull(usage.InputTokens);
        Assert.IsNull(usage.OutputTokens);
        Assert.AreEqual(
            expectedFinishReason,
            Assert.ContainsSingle(events.OfType<InvocationCompletedProviderEvent>()).FinishReason);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_MapsTextOnlyToolResultAsString()
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        using var arguments = JsonDocument.Parse("{\"city\":\"Shanghai\"}");
        RuntimeProviderMessage[] messages =
        [
            new(RuntimeProviderRoles.User, [new TextContentBlock("weather?")]),
            new(
                RuntimeProviderRoles.Assistant,
                [
                    new ToolCallContentBlock(
                        "call-1",
                        "weather",
                        "get_weather",
                        arguments.RootElement.Clone())
                ]),
            new(
                RuntimeProviderRoles.Tool,
                [new ToolResultContentBlock("call-1", "weather", true, [new TextContentBlock("sunny")])]),
            new(RuntimeProviderRoles.User, [new TextContentBlock("continue")])
        ];
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection, [WeatherTool()]) with
            {
                Messages = messages,
                HistoryMessageCount = 2
            },
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        using var body = JsonDocument.Parse(Assert.ContainsSingle(server.Requests).Body);
        var input = body.RootElement.GetProperty("input");
        var toolResult = input[2];
        Assert.AreEqual("function_call_output", toolResult.GetProperty("type").GetString());
        Assert.AreEqual("call-1", toolResult.GetProperty("call_id").GetString());
        Assert.AreEqual(JsonValueKind.String, toolResult.GetProperty("output").ValueKind);
        Assert.AreEqual("sunny", toolResult.GetProperty("output").GetString());
    }

    [TestMethod]
    [DataRow("png", "image/png")]
    [DataRow("jpeg", "image/jpeg")]
    [DataRow("webp", "image/webp")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_DetectsImageContentTypeBeforeStoring(
        string kind,
        string expectedMime)
    {
        byte[] bytes = kind switch
        {
            "jpeg" => [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02],
            "webp" => [.. "RIFF"u8.ToArray(), 0x10, 0x00, 0x00, 0x00, .. "WEBP"u8.ToArray(), 0x01],
            _ => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]
        };
        var payload =
            "event: response.output_item.done\n" +
            "data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":"
            + "{\"id\":\"ig-1\",\"type\":\"image_generation_call\",\"status\":\"completed\",\"result\":\""
            + Convert.ToBase64String(bytes)
            + "\"}}\n\n"
            + "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[],"
            + "\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n"
            + "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var storedMime = string.Empty;
        var storedBytes = Array.Empty<byte>();
        var request = CreateRequest(connection) with
        {
            StoreOutputBlob = async (source, mime, length, sha256, ct) =>
            {
                storedMime = mime;
                using var copy = new MemoryStream();
                await source.CopyToAsync(copy, ct);
                storedBytes = copy.ToArray();
                return new BlobReference(
                    "blob-" + Guid.NewGuid().ToString("N"),
                    length,
                    sha256,
                    mime,
                    "run:test",
                    DateTimeOffset.UtcNow.AddHours(1));
            }
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            request,
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual(expectedMime, storedMime);
        CollectionAssert.AreEqual(bytes, storedBytes);
        var attachment = Assert.ContainsSingle(events.OfType<AttachmentCompletedProviderEvent>());
        Assert.AreEqual(expectedMime, attachment.Blob.ContentType);
        Assert.AreEqual(bytes.Length, attachment.Blob.Length);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_RejectsImageOverQuotaBeforeStore()
    {
        var bytes = RandomNumberGenerator.GetBytes(300_001);
        var payload =
            "event: response.output_item.done\n" +
            "data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":"
            + "{\"id\":\"ig-1\",\"type\":\"image_generation_call\",\"status\":\"completed\",\"result\":\""
            + Convert.ToBase64String(bytes)
            + "\"}}\n\n"
            + "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[]}}\n\n"
            + "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var storeCalls = 0;
        var request = CreateRequest(connection) with
        {
            MaximumBufferedBlobBytes = 300_000,
            StoreOutputBlob = (_, _, _, _, _) =>
            {
                Interlocked.Increment(ref storeCalls);
                throw new InvalidOperationException("Oversize output must not reach storage.");
            }
        };
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            request,
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderProtocolError", failure.Error.Code);
        Assert.IsFalse(failure.Error.IsRetryable);
        Assert.IsEmpty(events.OfType<AttachmentCompletedProviderEvent>());
        Assert.AreEqual(0, storeCalls);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(2)]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_RejectsHistoryMessageCountOutsideMessagesBeforeHttp(int count)
    {
        await using var server = await FakeProviderServer.StartAsync(
            _ => ProviderProtocolScripts.NormalText(ProviderAdapterKind.OpenAI),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection) with { HistoryMessageCount = count },
            TestContext.CancellationToken);

        var failure = Assert.ContainsSingle(events.OfType<InvocationFailedProviderEvent>());
        Assert.AreEqual("ProviderRequestFailed", failure.Error.Code);
        Assert.IsFalse(failure.Error.IsRetryable);
        Assert.IsEmpty(server.Requests);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OpenAIWorker_FlushesPendingToolArgumentsWhenMetadataArrivesLater()
    {
        const string payload =
            "event: response.function_call_arguments.delta\n" +
            "data: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc-1\",\"output_index\":0,\"delta\":\"{\\\"city\\\":\\\"Shanghai\\\"}\"}\n\n" +
            "event: response.output_item.added\n" +
            "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"id\":\"fc-1\",\"type\":\"function_call\",\"status\":\"in_progress\",\"arguments\":\"\",\"call_id\":\"call-1\",\"name\":\"get_weather\"}}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n" +
            "data: [DONE]\n\n";
        await using var server = await FakeProviderServer.StartAsync(
            _ => FakeProviderResponse.EventStream(new FakeProviderChunk(payload)),
            TestContext.CancellationToken);
        await using var supervisor = new ProviderWorkerSupervisor(AppContext.BaseDirectory);
        var connection = CreateConnection(server);
        var events = await ProviderAdapterTestFactory.CollectAsync(
            supervisor.CreateAdapter("OpenAI", connection),
            CreateRequest(connection, [WeatherTool()]),
            TestContext.CancellationToken);

        Assert.IsEmpty(events.OfType<InvocationFailedProviderEvent>());
        var delta = Assert.ContainsSingle(events.OfType<ToolCallDeltaProviderEvent>());
        Assert.AreEqual("call-1", delta.CallId);
        Assert.AreEqual("get_weather", delta.Name);
        Assert.AreEqual("{\"city\":\"Shanghai\"}", delta.ArgumentsDelta);
        var complete = Assert.ContainsSingle(events.OfType<ToolCallCompleteProviderEvent>());
        Assert.AreEqual("{\"city\":\"Shanghai\"}", complete.ArgumentsJson);
        Assert.AreEqual("weather", complete.ToolId);
    }

    private static ProviderConnectionConfig CreateConnection(
        FakeProviderServer server,
        string? apiKey = null,
        string? authenticationHeader = null,
        string? authenticationScheme = null,
        string? userAgent = null,
        string? baseUrl = null,
        ProviderCapabilities? capabilities = null,
        int? maxTools = null,
        string? providerId = null) =>
        new(
            ProviderId: providerId ?? "worker-openai-" + Guid.NewGuid().ToString("N"),
            Protocol: "OpenAI",
            BaseUrl: baseUrl ?? new Uri(server.BaseAddress, "v1").AbsoluteUri,
            ApiKey: apiKey ?? ProviderAdapterTestFactory.ApiKey,
            AuthenticationHeader: authenticationHeader,
            AuthenticationScheme: authenticationScheme,
            UserAgent: userAgent,
            Models: [ProviderAdapterTestFactory.ModelId],
            Capabilities: capabilities,
            MaxTools: maxTools);

    private static RuntimeProviderRequest CreateRequest(
        ProviderConnectionConfig connection,
        ToolDescriptor[]? tools = null,
        RuntimeStructuredOutput? structuredOutput = null) =>
        ProviderAdapterTestFactory.CreateRequest(tools, structuredOutput) with
        {
            InvocationId = Guid.NewGuid().ToString("N"),
            ProviderId = connection.ProviderId
        };

    private static ToolDescriptor WeatherTool() =>
        new("weather", "host", "get_weather", "Gets weather.", "{\"type\":\"object\"}");

    private static BlobReference Reference(byte[] bytes, string contentType) =>
        new(
            "blob-" + Guid.NewGuid().ToString("N"),
            bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)),
            contentType,
            "run:test",
            DateTimeOffset.UtcNow.AddHours(1));
}
