using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Providers.WorkerHost;
using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Provider.Tests;

/// <summary>直接验证各 Lite Worker 链接复用的帧协议与搬运最小件。</summary>
[TestClass]
public sealed class WorkerSharedMinimalTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void FrameReader_ReadsInvokeFieldsAndPreservesRawRequest()
    {
        const string frame =
            """
            {
              "type": "invoke",
              "invocationId": "inv-1",
              "generation": "gen-1",
              "connection": {
                "providerId": "provider-1",
                "protocol": "OpenAI Compatible",
                "apiKey": "unit-test-credential",
                "baseUrl": "https://example.test/v1",
                "authenticationHeader": "Authorization",
                "authenticationScheme": "Bearer",
                "apiVersion": "2024-10-21",
                "configurationVersion": "2",
                "userAgent": "test-agent",
                "probePath": "/models",
                "maxTools": 8
              },
              "request": {
                "modelId": "deepseek-flash",
                "useNonStreamingResponse": true,
                "messages": [{"role": "user", "content": [{"type": "text", "text": "hello"}]}],
                "tools": [
                  {"toolId": "tool.space", "displayName": "Cancel agent job"},
                  {"toolId": "tool-dot", "displayName": "cancel.job"}
                ],
                "requestControl": {"temperature": 0.25}
              },
              "maximumBufferedBlobBytes": 12345,
              "historyMessageCount": 2
            }
            """;

        var context = FrameReader.ReadInvoke(Bytes(frame));

        Assert.IsNotNull(context);
        Assert.AreEqual("inv-1", context.InvocationId);
        Assert.AreEqual("gen-1", context.Generation);
        Assert.AreEqual("deepseek-flash", context.ModelId);
        Assert.AreEqual("unit-test-credential", context.ApiKey);
        Assert.AreEqual("https://example.test/v1", context.BaseUrl);
        Assert.IsTrue(context.UseNonStreamingResponse);
        Assert.AreEqual("provider-1", context.ProviderId);
        Assert.AreEqual("OpenAI Compatible", context.Protocol);
        Assert.AreEqual("Authorization", context.AuthenticationHeader);
        Assert.AreEqual("Bearer", context.AuthenticationScheme);
        Assert.AreEqual("2024-10-21", context.ApiVersion);
        Assert.AreEqual("2", context.ConfigurationVersion);
        Assert.AreEqual("test-agent", context.UserAgent);
        Assert.AreEqual("/models", context.ProbePath);
        Assert.AreEqual(8, context.MaxTools);
        Assert.HasCount(2, context.Tools);
        Assert.AreEqual(("tool.space", "Cancel agent job"), context.Tools[0]);
        Assert.AreEqual(("tool-dot", "cancel.job"), context.Tools[1]);

        using var request = JsonDocument.Parse(context.RequestJson);
        Assert.AreEqual("deepseek-flash", request.RootElement.GetProperty("modelId").GetString());
        Assert.AreEqual("hello", request.RootElement.GetProperty("messages")[0]
            .GetProperty("content")[0].GetProperty("text").GetString());
        Assert.AreEqual(0.25, request.RootElement.GetProperty("requestControl").GetProperty("temperature").GetDouble());
    }

    [TestMethod]
    public void FrameReader_RejectsIncompleteOrMalformedInvoke()
    {
        Assert.IsNull(FrameReader.ReadInvoke(Bytes("{}")));
        Assert.IsNull(FrameReader.ReadInvoke(Bytes("""{"request":{"modelId":"model"}}""")));
        Assert.IsNull(FrameReader.ReadInvoke(Bytes("""{"invocationId":"inv","request":{"messages":[]}}""")));
        Assert.IsNull(FrameReader.ReadInvoke(Bytes("""{"invocationId":"inv","connection":{}}""")));
        Assert.Throws<JsonException>(() => FrameReader.ReadInvoke(Bytes("{not-json")));

        var ping = Bytes("""{"type":"ping","id":"ping-1"}""");
        Assert.AreEqual(FrameTypes.Ping, FrameReader.ReadType(ping));
        Assert.AreEqual("ping-1", FrameReader.ReadStringProperty(ping, "id"));
        Assert.IsNull(FrameReader.ReadStringProperty(Bytes("[]"), "id"));
    }

    [TestMethod]
    public async Task FrameCodec_RoundTripsFramesAndRejectsInvalidLengths()
    {
        var payload = Bytes("""{"type":"ping","id":"p1"}""");
        await using var stream = new MemoryStream();
        await FrameCodec.WriteAsync(stream, payload, TestContext.CancellationToken);
        stream.Position = 0;

        var read = await FrameCodec.ReadAsync(stream, TestContext.CancellationToken);

        Assert.IsNotNull(read);
        Assert.AreEqual(payload.Length, read.Value.Length);
        CollectionAssert.AreEqual(payload, read.Value.Buffer);

        await using var zero = FrameFromLength(0);
        await Assert.ThrowsAsync<InvalidDataException>(
            async () => await FrameCodec.ReadAsync(zero, TestContext.CancellationToken));
        await using var oversized = FrameFromLength((uint)FrameCodec.MaximumFrameLength + 1);
        await Assert.ThrowsAsync<InvalidDataException>(
            async () => await FrameCodec.ReadAsync(oversized, TestContext.CancellationToken));
        await using var truncated = FrameFromLength(4);
        await Assert.ThrowsAsync<EndOfStreamException>(
            async () => await FrameCodec.ReadAsync(truncated, TestContext.CancellationToken));
    }

    [TestMethod]
    public void EventWriter_SerializesContractFieldsAndProviderFailures()
    {
        using (var document = JsonDocument.Parse(EventWriter.Text("inv-1", "gen-1", "你好")))
        {
            var root = document.RootElement;
            Assert.AreEqual("event", root.GetProperty("type").GetString());
            Assert.AreEqual("inv-1", root.GetProperty("invocationId").GetString());
            Assert.AreEqual("gen-1", root.GetProperty("generation").GetString());
            var providerEvent = root.GetProperty("event");
            Assert.AreEqual("text_delta", providerEvent.GetProperty("type").GetString());
            Assert.AreEqual("你好", providerEvent.GetProperty("delta").GetString());
            Assert.AreEqual("inv-1", providerEvent.GetProperty("invocationId").GetString());
        }

        using (var document = JsonDocument.Parse(EventWriter.ReasoningCompleted("inv-1", null)))
        {
            var root = document.RootElement;
            Assert.IsFalse(root.TryGetProperty("generation", out _));
            Assert.AreEqual("reasoning_completed", root.GetProperty("event").GetProperty("type").GetString());
        }

        using (var document = JsonDocument.Parse(EventWriter.Usage("inv-1", null, null, 7)))
        {
            var usage = document.RootElement.GetProperty("event");
            Assert.AreEqual("usage_updated", usage.GetProperty("type").GetString());
            Assert.AreEqual(JsonValueKind.Null, usage.GetProperty("inputTokens").ValueKind);
            Assert.AreEqual(7, usage.GetProperty("outputTokens").GetInt32());
            Assert.AreEqual(2, usage.GetProperty("accuracy").GetInt32());
        }

        using (var document = JsonDocument.Parse(EventWriter.AttachmentCompleted(
                   "inv-1",
                   null,
                   Bytes("""{"blobId":"blob-1","length":3}"""),
                   "result.png")))
        {
            var attachment = document.RootElement.GetProperty("event");
            Assert.AreEqual("attachment_completed", attachment.GetProperty("type").GetString());
            Assert.AreEqual("blob-1", attachment.GetProperty("blob").GetProperty("blobId").GetString());
            Assert.AreEqual("result.png", attachment.GetProperty("fileName").GetString());
        }

        using (var document = JsonDocument.Parse(EventWriter.Failed("inv-1", null, 429, "Too Many Requests", "DeepSeek")))
        {
            var error = document.RootElement.GetProperty("event").GetProperty("error");
            Assert.AreEqual("ProviderRateLimited", error.GetProperty("code").GetString());
            Assert.AreEqual("rate_limit", error.GetProperty("category").GetString());
            Assert.AreEqual("DeepSeek returned 429 Too Many Requests", error.GetProperty("message").GetString());
            Assert.IsTrue(error.GetProperty("isRetryable").GetBoolean());
            Assert.IsFalse(string.IsNullOrWhiteSpace(error.GetProperty("diagnosticId").GetString()));
        }

        using (var document = JsonDocument.Parse(EventWriter.Failed("inv-1", null, 401, null, "DeepSeek")))
        {
            var error = document.RootElement.GetProperty("event").GetProperty("error");
            Assert.AreEqual("AuthenticationFailed", error.GetProperty("code").GetString());
            Assert.AreEqual("authentication", error.GetProperty("category").GetString());
            Assert.AreEqual("DeepSeek returned 401", error.GetProperty("message").GetString());
            Assert.IsFalse(error.GetProperty("isRetryable").GetBoolean());
        }
    }

    [TestMethod]
    public async Task EventWriter_FramesDeserializeWithHostContract()
    {
        var usage = Assert.IsInstanceOfType<UsageUpdatedProviderEvent>(
            await ReadHostEventAsync(EventWriter.Usage("inv-1", "gen-1", 9, 4)));
        Assert.AreEqual(9, usage.InputTokens);
        Assert.AreEqual(4, usage.OutputTokens);
        Assert.AreEqual(ProviderUsageAccuracy.Exact, usage.Accuracy);

        var failure = Assert.IsInstanceOfType<InvocationFailedProviderEvent>(
            await ReadHostEventAsync(EventWriter.Failed("inv-1", null, 429, "Too Many Requests", "DeepSeek")));
        Assert.AreEqual("rate_limit", failure.Error.Category);
        Assert.IsTrue(failure.Error.IsRetryable);
        Assert.IsFalse(string.IsNullOrWhiteSpace(failure.Error.DiagnosticId));

        var protocolFailure = Assert.IsInstanceOfType<InvocationFailedProviderEvent>(
            await ReadHostEventAsync(EventWriter.FailedWithMessage(
                "inv-1", null, "ProviderProtocolError", "Malformed response.", retryable: true)));
        Assert.AreEqual("ProviderProtocolError", protocolFailure.Error.Code);
        Assert.IsTrue(protocolFailure.Error.IsRetryable);
        Assert.IsFalse(string.IsNullOrWhiteSpace(protocolFailure.Error.DiagnosticId));

        var attachment = Assert.IsInstanceOfType<AttachmentCompletedProviderEvent>(
            await ReadHostEventAsync(EventWriter.AttachmentCompleted(
                "inv-1",
                null,
                Bytes(
                    """{"blobId":"blob-1","length":3,"sha256":"0000000000000000000000000000000000000000000000000000000000000000","contentType":"image/png","accessScope":"run:test","expiresAt":"2026-12-15T00:00:00+00:00"}"""),
                "result.png")));
        Assert.AreEqual("blob-1", attachment.Blob.BlobId);
        Assert.AreEqual("result.png", attachment.FileName);

        var tool = Assert.IsInstanceOfType<ToolCallCompleteProviderEvent>(
            await ReadHostEventAsync(EventWriter.ToolCallComplete(
                "inv-1", "gen-1", "call-1", "tool-id", "tool_name", """{"value":1}""")));
        Assert.AreEqual("call-1", tool.CallId);
        Assert.AreEqual("tool-id", tool.ToolId);
        Assert.AreEqual("tool_name", tool.Name);
        Assert.AreEqual("""{"value":1}""", tool.ArgumentsJson);
    }

    [TestMethod]
    public async Task BlobReader_ReadsChunksIntoDataUrlAndRejectsHostErrors()
    {
        using var blob = JsonDocument.Parse("""{"length":5,"contentType":"image/png"}""");
        await using var input = new MemoryStream();
        await FrameCodec.WriteAsync(input, Bytes("""{"type":"blob.chunk","data":"AQID","endOfBlob":false}"""),
            TestContext.CancellationToken);
        await FrameCodec.WriteAsync(input, Bytes("""{"type":"blob.chunk","data":"BAU=","endOfBlob":true}"""),
            TestContext.CancellationToken);
        input.Position = 0;
        await using var output = new MemoryStream();
        var context = new InvokeContext("inv-1", "gen-1", "model", null, "https://example.test", "{}", false);
        var reader = new BlobReader(input, output, context);

        var dataUrl = await reader.ReadAsDataUrlAsync(blob.RootElement, TestContext.CancellationToken);

        Assert.AreEqual("data:image/png;base64,AQIDBAU=", dataUrl);
        output.Position = 0;
        var request = await FrameCodec.ReadAsync(output, TestContext.CancellationToken);
        Assert.IsNotNull(request);
        using var requestJson = JsonDocument.Parse(request.Value.Buffer.AsMemory(0, request.Value.Length));
        Assert.AreEqual("blob.read", requestJson.RootElement.GetProperty("type").GetString());
        Assert.AreEqual("inv-1", requestJson.RootElement.GetProperty("invocationId").GetString());
        Assert.AreEqual("gen-1", requestJson.RootElement.GetProperty("generation").GetString());
        Assert.AreEqual(0, requestJson.RootElement.GetProperty("offset").GetInt64());
        Assert.AreEqual(5, requestJson.RootElement.GetProperty("count").GetInt32());
        Assert.AreEqual(5, requestJson.RootElement.GetProperty("blob").GetProperty("length").GetInt64());

        await using var closedInput = new MemoryStream();
        await using var closedOutput = new MemoryStream();
        var closedReader = new BlobReader(closedInput, closedOutput, context);
        await Assert.ThrowsAsync<IOException>(
            async () => await closedReader.ReadAsDataUrlAsync(blob.RootElement, TestContext.CancellationToken));

        await using var errorInput = new MemoryStream();
        await FrameCodec.WriteAsync(errorInput,
            Bytes("""{"type":"blob.chunk","data":"","endOfBlob":true,"error":"denied"}"""),
            TestContext.CancellationToken);
        errorInput.Position = 0;
        await using var errorOutput = new MemoryStream();
        var errorReader = new BlobReader(errorInput, errorOutput, context);
        var failure = await Assert.ThrowsAsync<IOException>(
            async () => await errorReader.ReadAsDataUrlAsync(blob.RootElement, TestContext.CancellationToken));
        Assert.Contains("Attachment read failed: denied", failure.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ToolNamePolicy_MapsAndResolvesProviderNames()
    {
        var longToolId = new string('x', 70);
        (string ToolId, string? DisplayName)[] tools =
        [
            ("tool-space", "tool-space"),
            ("tool-dot", "cancel.job"),
            ("tool-fallback", "Read a file"),
            (longToolId, "Read a very long file")
        ];

        Assert.AreEqual("tool-space", ToolNamePolicy.GetName(tools[0].ToolId, tools[0].DisplayName));
        Assert.AreEqual("cancel_job", ToolNamePolicy.GetName(tools[1].ToolId, tools[1].DisplayName));
        Assert.AreEqual("tool-fallback", ToolNamePolicy.GetName(tools[2].ToolId, tools[2].DisplayName));
        Assert.AreEqual("a__b", ToolNamePolicy.GetName("a.b", null));

        var longName = ToolNamePolicy.GetName(longToolId, tools[3].DisplayName);
        Assert.AreEqual(64, longName.Length);
        Assert.AreEqual(longToolId, ToolNamePolicy.ResolveToolId(tools, longName));
        Assert.AreEqual("tool-dot", ToolNamePolicy.ResolveToolId(tools, "cancel_job"));
        Assert.AreEqual("tool-fallback", ToolNamePolicy.ResolveToolId(tools, "tool-fallback"));
        Assert.AreEqual("unknown_tool", ToolNamePolicy.ResolveToolId(tools, "unknown_tool"));
    }

    private static byte[] Bytes(string json) => Encoding.UTF8.GetBytes(json);

    private async Task<RuntimeProviderEvent> ReadHostEventAsync(byte[] body)
    {
        await using var stream = new MemoryStream();
        await FrameCodec.WriteAsync(stream, body, TestContext.CancellationToken);
        stream.Position = 0;
        var read = await ProviderWorkerFrameCodec.ReadAsync(stream, TestContext.CancellationToken);
        Assert.AreEqual(ProviderWorkerFrameReadStatus.Frame, read.Status);
        var frame = Assert.IsInstanceOfType<EventFrame>(read.Frame);
        return frame.Event;
    }

    private static MemoryStream FrameFromLength(uint length)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, length);
        return new MemoryStream(header);
    }
}
