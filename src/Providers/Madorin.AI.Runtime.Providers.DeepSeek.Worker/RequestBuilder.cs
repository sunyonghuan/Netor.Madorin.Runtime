using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Worker;

/// <summary>
/// 把 Runtime 格式的请求搬运成 DeepSeek Chat Completions 请求体。
/// 消息与工具声明按字段透传，不构建中间对象；reasoning_content 的补写规则与原实现一致。
/// </summary>
internal static class RequestBuilder
{
    public static async Task<string> BuildAsync(
        string modelId,
        string requestJson,
        BlobReader? blobReader,
        CancellationToken ct)
    {
        using var document = JsonDocument.Parse(requestJson);
        var root = document.RootElement;
        var reasoning = ExtractLastReasoning(root);
        var lastAssistantToolCallIndex = FindLastAssistantToolCallIndex(root);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("model", modelId);
            await WriteMessagesAsync(writer, root, lastAssistantToolCallIndex, reasoning, blobReader, ct)
                .ConfigureAwait(false);

            WriteRequestControl(writer, root);
            WriteTools(writer, root);
            WriteStructuredOutput(writer, root);
            writer.WriteBoolean("stream", true);
            writer.WriteStartObject("stream_options");
            writer.WriteBoolean("include_usage", true);
            writer.WriteEndObject();
            writer.WriteEndObject();
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>requestControl 优先于顶层同名参数；与宿主 ApplyRequestControl 的映射一致。</summary>
    private static void WriteRequestControl(Utf8JsonWriter writer, JsonElement root)
    {
        var hasControl = root.TryGetProperty("requestControl", out var control)
            && control.ValueKind == JsonValueKind.Object;
        if (TryPick(hasControl ? control : default, root, "temperature", out var temperature)
            && temperature.ValueKind == JsonValueKind.Number)
        {
            writer.WritePropertyName("temperature");
            temperature.WriteTo(writer);
        }

        if (TryPick(hasControl ? control : default, root, "maxTokens", out var maxTokens)
            && maxTokens.ValueKind == JsonValueKind.Number)
        {
            writer.WritePropertyName("max_tokens");
            maxTokens.WriteTo(writer);
        }

        if (!hasControl)
        {
            return;
        }

        foreach (var (source, target) in new[]
                 {
                     ("topP", "top_p"),
                     ("frequencyPenalty", "frequency_penalty"),
                     ("presencePenalty", "presence_penalty"),
                     ("seed", "seed")
                 })
        {
            if (control.TryGetProperty(source, out var value) && value.ValueKind == JsonValueKind.Number)
            {
                writer.WritePropertyName(target);
                value.WriteTo(writer);
            }
        }

        if (control.TryGetProperty("stopSequences", out var stops)
            && stops.ValueKind == JsonValueKind.Array
            && stops.GetArrayLength() > 0)
        {
            writer.WritePropertyName("stop");
            stops.WriteTo(writer);
        }
    }

    private static bool TryPick(JsonElement control, JsonElement root, string name, out JsonElement value) =>
        control.ValueKind == JsonValueKind.Object && control.TryGetProperty(name, out value)
        || root.TryGetProperty(name, out value);

    private static async Task WriteMessagesAsync(
        Utf8JsonWriter writer,
        JsonElement root,
        int lastAssistantToolCallIndex,
        string? reasoning,
        BlobReader? blobReader,
        CancellationToken ct)
    {
        writer.WriteStartArray("messages");
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
        {
            writer.WriteEndArray();
            return;
        }

        var index = 0;
        var pendingAttachments = new List<JsonElement>();
        foreach (var message in messages.EnumerateArray())
        {
            var role = message.TryGetProperty("role", out var roleElement)
                && roleElement.ValueKind == JsonValueKind.String
                    ? roleElement.GetString()
                    : null;
            var content = message.TryGetProperty("content", out var contentElement)
                ? contentElement
                : default;

            // 工具附件不能塞进 tool 消息；整组 tool 消息结束后以一条 user 消息承载。
            if (role != "tool" && pendingAttachments.Count > 0)
            {
                await WriteAttachmentMessageAsync(writer, pendingAttachments, blobReader, ct).ConfigureAwait(false);
                pendingAttachments.Clear();
            }

            writer.WriteStartObject();
            switch (role)
            {
                case "assistant":
                    WriteAssistantMessage(writer, content, index == lastAssistantToolCallIndex, reasoning);
                    break;
                case "tool":
                    WriteToolMessage(writer, content, pendingAttachments);
                    break;
                default:
                    writer.WriteString("role", role ?? "user");
                    await WriteUserOrSystemContentAsync(writer, content, blobReader, ct).ConfigureAwait(false);
                    break;
            }

            writer.WriteEndObject();
            index++;
        }

        if (pendingAttachments.Count > 0)
        {
            await WriteAttachmentMessageAsync(writer, pendingAttachments, blobReader, ct).ConfigureAwait(false);
        }

        writer.WriteEndArray();
    }

    /// <summary>工具结果里的附件汇总为一条 user 消息，与原 ProjectForChatCompletions 行为一致。</summary>
    private static async Task WriteAttachmentMessageAsync(
        Utf8JsonWriter writer,
        List<JsonElement> attachments,
        BlobReader? blobReader,
        CancellationToken ct)
    {
        writer.WriteStartObject();
        writer.WriteString("role", "user");
        await WriteMultipartContentAsync(writer, attachments, blobReader, ct).ConfigureAwait(false);
        writer.WriteEndObject();
    }

    /// <summary>
    /// 写出 assistant 消息。DeepSeek 要求工具调用多轮中的每条 assistant 消息都带 reasoning_content，
    /// 缺失会直接返回 400；只有最后一条带 tool_calls 的消息写入真实思考内容，其余写空字符串。
    /// </summary>
    private static void WriteAssistantMessage(
        Utf8JsonWriter writer,
        JsonElement content,
        bool isReasoningTarget,
        string? reasoning)
    {
        writer.WriteString("role", "assistant");
        if (content.ValueKind != JsonValueKind.Array)
        {
            writer.WriteString("content", string.Empty);
            writer.WriteString("reasoning_content", isReasoningTarget ? reasoning ?? string.Empty : string.Empty);
            return;
        }

        var text = new StringBuilder();
        var toolCalls = new List<JsonElement>();
        foreach (var block in content.EnumerateArray())
        {
            var type = block.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
            switch (type)
            {
                case "text":
                    if (block.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String)
                    {
                        text.Append(textElement.GetString());
                    }

                    break;
                case "tool_call":
                    toolCalls.Add(block.Clone());
                    break;
                case "reasoning":
                    // 思考内容不进入正文，由方法末尾统一写入 reasoning_content。
                    break;
            }
        }

        writer.WriteString("content", text.ToString());
        if (toolCalls.Count > 0)
        {
            writer.WriteStartArray("tool_calls");
            foreach (var call in toolCalls)
            {
                writer.WriteStartObject();
                writer.WriteString("id", call.TryGetProperty("callId", out var callId) ? callId.GetString() : null);
                writer.WriteString("type", "function");
                writer.WriteStartObject("function");
                writer.WriteString("name", call.TryGetProperty("name", out var name) ? name.GetString() : null);
                writer.WritePropertyName("arguments");
                if (call.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.Object)
                {
                    // Chat Completions 要求 arguments 是 JSON 字符串，不是嵌套对象。
                    writer.WriteStringValue(arguments.GetRawText());
                }
                else
                {
                    writer.WriteStringValue("{}");
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteString("reasoning_content", isReasoningTarget ? reasoning ?? string.Empty : string.Empty);
    }

    private static async Task WriteUserOrSystemContentAsync(
        Utf8JsonWriter writer,
        JsonElement content,
        BlobReader? blobReader,
        CancellationToken ct)
    {
        if (content.ValueKind == JsonValueKind.Array)
        {
            var hasBlob = false;
            foreach (var block in content.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var blockType) && blockType.GetString() == "blob_ref")
                {
                    hasBlob = true;
                    break;
                }
            }

            if (hasBlob)
            {
                await WriteMultipartContentAsync(writer, content.EnumerateArray().Select(static block => block.Clone()), blobReader, ct)
                    .ConfigureAwait(false);
                return;
            }

            var text = new StringBuilder();
            foreach (var block in content.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var type) && type.GetString() == "text"
                    && block.TryGetProperty("text", out var textElement))
                {
                    text.Append(textElement.GetString());
                }
            }

            writer.WriteString("content", text.ToString());
            return;
        }

        writer.WriteString("content", string.Empty);
    }

    /// <summary>含附件的消息按 OpenAI 多段内容格式输出；图片走 image_url，PDF 等其他类型走 file。</summary>
    private static async Task WriteMultipartContentAsync(
        Utf8JsonWriter writer,
        IEnumerable<JsonElement> content,
        BlobReader? blobReader,
        CancellationToken ct)
    {
        if (blobReader is null)
        {
            throw new InvalidOperationException("This request carries attachments but the Worker has no blob reader.");
        }

        writer.WriteStartArray("content");
        foreach (var block in content)
        {
            var type = block.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
            switch (type)
            {
                case "text":
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", block.GetProperty("text").GetString() ?? string.Empty);
                    writer.WriteEndObject();
                    break;
                case "blob_ref":
                    var dataUrl = await blobReader.ReadAsDataUrlAsync(block.GetProperty("blob"), ct).ConfigureAwait(false);
                    var mediaType = block.GetProperty("blob").GetProperty("contentType").GetString() ?? string.Empty;
                    writer.WriteStartObject();
                    if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    {
                        writer.WriteString("type", "image_url");
                        writer.WriteStartObject("image_url");
                        writer.WriteString("url", dataUrl);
                        writer.WriteEndObject();
                    }
                    else if (mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                    {
                        writer.WriteString("type", "input_audio");
                        writer.WriteStartObject("input_audio");
                        writer.WriteString("data", TrimDataUrl(dataUrl));
                        writer.WriteString("format", AudioFormat(mediaType));
                        writer.WriteEndObject();
                    }
                    else
                    {
                        writer.WriteString("type", "file");
                        writer.WriteStartObject("file");
                        writer.WriteString("file_data", dataUrl);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                    break;
                default:
                    throw new NotSupportedException(
                        $"Unsupported content block '{type}' in a message with attachments.");
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteToolMessage(Utf8JsonWriter writer, JsonElement content, List<JsonElement> pendingAttachments)
    {
        writer.WriteString("role", "tool");
        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (!block.TryGetProperty("type", out var type) || type.GetString() != "tool_result")
            {
                continue;
            }

            writer.WriteString("tool_call_id", block.TryGetProperty("callId", out var callId) ? callId.GetString() : null);
            var text = new StringBuilder();
            if (block.TryGetProperty("content", out var inner) && inner.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in inner.EnumerateArray())
                {
                    if (part.TryGetProperty("type", out var partType) && partType.GetString() == "text"
                        && part.TryGetProperty("text", out var partText))
                    {
                        text.Append(partText.GetString());
                    }
                    else if (part.TryGetProperty("type", out var blobType) && blobType.GetString() == "blob_ref")
                    {
                        pendingAttachments.Add(part.Clone());
                    }
                }
            }

            writer.WriteString("content", text.ToString());
        }
    }

    private static void WriteTools(Utf8JsonWriter writer, JsonElement root)
    {
        if (!root.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() == 0)
        {
            return;
        }

        writer.WriteStartArray("tools");
        foreach (var tool in tools.EnumerateArray())
        {
            var toolId = tool.TryGetProperty("toolId", out var idElement) ? idElement.GetString() ?? string.Empty : string.Empty;
            var displayName = tool.TryGetProperty("displayName", out var nameElement) ? nameElement.GetString() : null;
            writer.WriteStartObject();
            writer.WriteString("type", "function");
            writer.WriteStartObject("function");
            // 模型只接受 [a-zA-Z0-9_-]，带空格的 DisplayName 必须规范化，否则整个请求被拒绝。
            writer.WriteString("name", ToolNamePolicy.GetName(toolId, displayName));
            writer.WriteString("description", tool.TryGetProperty("description", out var description)
                ? description.GetString() ?? string.Empty
                : string.Empty);
            writer.WritePropertyName("parameters");
            using (var schema = JsonDocument.Parse(tool.GetProperty("inputSchemaJson").GetString()!))
            {
                schema.RootElement.WriteTo(writer);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteStructuredOutput(Utf8JsonWriter writer, JsonElement root)
    {
        if (!root.TryGetProperty("structuredOutput", out var structured) || structured.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        writer.WriteStartObject("response_format");
        writer.WriteString("type", "json_schema");
        writer.WriteStartObject("json_schema");
        writer.WriteString("name", structured.GetProperty("name").GetString());
        writer.WriteBoolean("strict", true);
        writer.WritePropertyName("schema");
        structured.GetProperty("schema").WriteTo(writer);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static string? ExtractLastReasoning(JsonElement root)
    {
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var message in messages.EnumerateArray().Reverse())
        {
            if (message.TryGetProperty("role", out var role) && role.GetString() == "assistant"
                && message.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (block.TryGetProperty("type", out var type) && type.GetString() == "reasoning"
                        && block.TryGetProperty("content", out var reasoning))
                    {
                        var value = reasoning.GetString();
                        return string.IsNullOrWhiteSpace(value) ? null : value;
                    }
                }

                // 只认最后一条 assistant 消息；它没有思考内容时不回溯更早的消息。
                return null;
            }
        }

        return null;
    }

    private static string TrimDataUrl(string dataUrl)
    {
        var separator = dataUrl.IndexOf(',');
        return separator < 0 ? dataUrl : dataUrl[(separator + 1)..];
    }

    private static string AudioFormat(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" => "mp3",
        "audio/wav" or "audio/x-wav" => "wav",
        _ => "wav"
    };

    private static int FindLastAssistantToolCallIndex(JsonElement root)
    {
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
        {
            return -1;
        }

        var target = -1;
        var index = 0;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.TryGetProperty("role", out var role) && role.GetString() == "assistant"
                && message.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.Array
                && content.EnumerateArray().Any(static block =>
                    block.TryGetProperty("type", out var type) && type.GetString() == "tool_call"))
            {
                target = index;
            }

            index++;
        }

        return target;
    }
}
