using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 把 Runtime 请求直接搬运为 Chat Completions 请求体，不构造领域对象树。
/// 附件通过 BlobReader 拉取；工具结果附件在整组 tool 消息后汇总为一条 user 消息。
/// </summary>
internal static class ChatCompletionsRequestBuilder
{
    public static async Task<byte[]> BuildAsync(
        InvokeContext context,
        ChatCompletionsProfile profile,
        BlobReader blobReader,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(blobReader);
        var maxTools = context.MaxTools ?? profile.DefaultMaxTools;
        if (maxTools is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(context),
                "Max tools must be zero, a positive integer, or null.");
        }

        using var document = JsonDocument.Parse(context.RequestJson);
        var root = document.RootElement;
        ValidateHistoryBoundaryAndCapabilities(root, context, profile);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("model", context.ModelId);
            await WriteMessagesAsync(writer, root, context.Tools, blobReader, profile, ct)
                .ConfigureAwait(false);
            WriteRequestControl(writer, root);
            WriteTools(writer, root, maxTools);
            WriteStructuredOutput(writer, root);
            var streaming = !context.UseNonStreamingResponse;
            writer.WriteBoolean("stream", streaming);
            if (streaming && profile.IncludeUsageInStream)
            {
                writer.WriteStartObject("stream_options");
                writer.WriteBoolean("include_usage", true);
                writer.WriteEndObject();
            }

            if (profile.InjectThinkingEnabled)
            {
                writer.WriteStartObject("thinking");
                writer.WriteString("type", "enabled");
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }

        return stream.ToArray();
    }

    private static async Task WriteMessagesAsync(
        Utf8JsonWriter writer,
        JsonElement root,
        IReadOnlyList<(string ToolId, string? DisplayName)> tools,
        BlobReader blobReader,
        ChatCompletionsProfile profile,
        CancellationToken ct)
    {
        writer.WriteStartArray("messages");
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
        {
            writer.WriteEndArray();
            return;
        }

        var pendingAttachments = new List<PendingPart>();
        foreach (var message in messages.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (message.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var role = GetString(message, "role") ?? "user";
            var content = message.TryGetProperty("content", out var contentElement)
                ? contentElement
                : default;
            if (!string.Equals(role, "tool", StringComparison.Ordinal)
                && pendingAttachments.Count > 0)
            {
                await WriteAttachmentMessageAsync(writer, pendingAttachments, blobReader, profile, ct)
                    .ConfigureAwait(false);
                pendingAttachments.Clear();
            }

            switch (role)
            {
                case "assistant":
                    WriteAssistantMessage(writer, content, tools, profile);
                    break;
                case "tool":
                    WriteToolMessages(writer, content, pendingAttachments);
                    break;
                default:
                    await WriteTextOrMultipartMessageAsync(
                            writer,
                            role,
                            content,
                            blobReader,
                            profile,
                            ct)
                        .ConfigureAwait(false);
                    break;
            }
        }

        if (pendingAttachments.Count > 0)
        {
            await WriteAttachmentMessageAsync(writer, pendingAttachments, blobReader, profile, ct)
                .ConfigureAwait(false);
        }

        writer.WriteEndArray();
    }

    private static void WriteAssistantMessage(
        Utf8JsonWriter writer,
        JsonElement content,
        IReadOnlyList<(string ToolId, string? DisplayName)> tools,
        ChatCompletionsProfile profile)
    {
        var text = new StringBuilder();
        var toolCalls = new List<JsonElement>();
        if (content.ValueKind == JsonValueKind.String)
        {
            text.Append(content.GetString());
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                var type = GetString(block, "type");
                switch (type)
                {
                    case "text":
                        text.Append(GetString(block, "text"));
                        break;
                    case "tool_call":
                        toolCalls.Add(block);
                        break;
                    case "reasoning":
                        // 思考内容不进入正文，也不向通用 Chat Completions 渠道强制补写。
                        break;
                    default:
                        break;
                }
            }
        }

        writer.WriteStartObject();
        writer.WriteString("role", "assistant");
        writer.WriteString("content", text.ToString());
        if (toolCalls.Count > 0)
        {
            writer.WriteStartArray("tool_calls");
            foreach (var call in toolCalls)
            {
                var toolId = GetString(call, "toolId") ?? string.Empty;
                var storedName = GetString(call, "name") ?? string.Empty;
                var arguments = call.TryGetProperty("arguments", out var argumentElement)
                    ? argumentElement
                    : default;
                writer.WriteStartObject();
                writer.WriteString("id", GetString(call, "callId") ?? string.Empty);
                writer.WriteString("type", "function");
                writer.WriteStartObject("function");
                writer.WriteString("name", ToolNamePolicy.GetHistoryName(tools, toolId, storedName));
                writer.WriteString("arguments", SerializeToolArguments(arguments));
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            if (profile.MarkAssistantToolCallsPartial)
            {
                writer.WriteBoolean("partial", true);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteToolMessages(
        Utf8JsonWriter writer,
        JsonElement content,
        List<PendingPart> pendingAttachments)
    {
        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (!string.Equals(GetString(block, "type"), "tool_result", StringComparison.Ordinal))
            {
                continue;
            }

            var callId = GetString(block, "callId") ?? string.Empty;
            var texts = new List<string>();
            var blobs = new List<JsonElement>();
            if (block.TryGetProperty("content", out var inner))
            {
                CollectToolResultParts(inner, texts, blobs);
            }

            var text = texts.Count switch
            {
                0 => string.Empty,
                1 => texts[0],
                _ => string.Join("\n", texts)
            };
            writer.WriteStartObject();
            writer.WriteString("role", "tool");
            writer.WriteString("tool_call_id", callId);
            writer.WriteString(
                "content",
                blobs.Count > 0 && text.Length == 0
                    ? "Attachments follow in the next user message."
                    : text);
            writer.WriteEndObject();
            if (blobs.Count > 0)
            {
                pendingAttachments.Add(PendingPart.TextPart($"Attachments for tool call '{callId}':"));
                foreach (var blob in blobs)
                {
                    pendingAttachments.Add(PendingPart.BlobPart(blob));
                }
            }
        }
    }

    private static void CollectToolResultParts(
        JsonElement content,
        List<string> texts,
        List<JsonElement> blobs)
    {
        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var part in content.EnumerateArray())
        {
            var type = GetString(part, "type");
            switch (type)
            {
                case "text":
                    texts.Add(GetString(part, "text") ?? string.Empty);
                    break;
                case "blob_ref":
                    blobs.Add(part);
                    break;
                case "tool_result":
                    if (part.TryGetProperty("content", out var nested))
                    {
                        CollectToolResultParts(nested, texts, blobs);
                    }

                    break;
                default:
                    break;
            }
        }
    }

    private static async Task WriteTextOrMultipartMessageAsync(
        Utf8JsonWriter writer,
        string role,
        JsonElement content,
        BlobReader blobReader,
        ChatCompletionsProfile profile,
        CancellationToken ct)
    {
        writer.WriteStartObject();
        writer.WriteString("role", role);
        if (content.ValueKind == JsonValueKind.String)
        {
            writer.WriteString("content", content.GetString() ?? string.Empty);
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            var hasBlob = false;
            foreach (var block in content.EnumerateArray())
            {
                if (string.Equals(GetString(block, "type"), "blob_ref", StringComparison.Ordinal))
                {
                    hasBlob = true;
                    break;
                }
            }

            if (hasBlob)
            {
                writer.WriteStartArray("content");
                foreach (var block in content.EnumerateArray())
                {
                    var type = GetString(block, "type");
                    switch (type)
                    {
                        case "text":
                            var text = GetString(block, "text") ?? string.Empty;
                            if (!profile.OmitEmptyTextParts || !string.IsNullOrWhiteSpace(text))
                            {
                                WriteTextPart(writer, text);
                            }

                            break;
                        case "blob_ref":
                            await WriteBlobPartAsync(writer, block, blobReader, profile, ct)
                                .ConfigureAwait(false);
                            break;
                        case "reasoning":
                            break;
                        default:
                            throw new NotSupportedException(
                                $"Unsupported content block '{type}' in a message with attachments.");
                    }
                }

                writer.WriteEndArray();
            }
            else
            {
                var text = new StringBuilder();
                foreach (var block in content.EnumerateArray())
                {
                    if (string.Equals(GetString(block, "type"), "text", StringComparison.Ordinal))
                    {
                        text.Append(GetString(block, "text"));
                    }
                }

                writer.WriteString("content", text.ToString());
            }
        }
        else
        {
            writer.WriteString("content", string.Empty);
        }

        writer.WriteEndObject();
    }

    private static async Task WriteAttachmentMessageAsync(
        Utf8JsonWriter writer,
        List<PendingPart> pendingAttachments,
        BlobReader blobReader,
        ChatCompletionsProfile profile,
        CancellationToken ct)
    {
        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WriteStartArray("content");
        foreach (var part in pendingAttachments)
        {
            if (part.IsText)
            {
                WriteTextPart(writer, part.Text ?? string.Empty);
            }
            else
            {
                await WriteBlobPartAsync(writer, part.Blob, blobReader, profile, ct)
                    .ConfigureAwait(false);
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteTextPart(Utf8JsonWriter writer, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "text");
        writer.WriteString("text", text);
        writer.WriteEndObject();
    }

    private static async Task WriteBlobPartAsync(
        Utf8JsonWriter writer,
        JsonElement block,
        BlobReader blobReader,
        ChatCompletionsProfile profile,
        CancellationToken ct)
    {
        if (!block.TryGetProperty("blob", out var blob) || blob.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Attachment content block has no Blob reference.");
        }

        var mediaType = GetString(blob, "contentType") ?? string.Empty;
        var isVideo = mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
        if (isVideo
            && profile.MaximumInlineVideoEncodedBytes is { } maximumInlineVideoEncodedBytes)
        {
            ValidateInlineVideoSize(blob, mediaType, maximumInlineVideoEncodedBytes);
        }

        var dataUrl = await blobReader.ReadAsDataUrlAsync(blob, ct).ConfigureAwait(false);
        writer.WriteStartObject();
        if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            writer.WriteString("type", "image_url");
            writer.WriteStartObject("image_url");
            writer.WriteString("url", dataUrl);
            writer.WriteEndObject();
        }
        else if (isVideo && profile.UseVideoUrlContent)
        {
            writer.WriteString("type", "video_url");
            writer.WriteStartObject("video_url");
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
    }

    private static void WriteRequestControl(Utf8JsonWriter writer, JsonElement root)
    {
        var hasControl = root.TryGetProperty("requestControl", out var control)
            && control.ValueKind == JsonValueKind.Object;
        if (TryGetNumber(hasControl ? control : default, root, "temperature", out var temperature))
        {
            writer.WritePropertyName("temperature");
            temperature.WriteTo(writer);
        }

        if (TryGetNumber(hasControl ? control : default, root, "maxTokens", out var maxTokens))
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

    private static bool TryGetNumber(
        JsonElement control,
        JsonElement root,
        string name,
        out JsonElement value)
    {
        if (control.ValueKind == JsonValueKind.Object
            && control.TryGetProperty(name, out value)
            && value.ValueKind == JsonValueKind.Number)
        {
            return true;
        }

        if (root.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Number)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static void WriteTools(Utf8JsonWriter writer, JsonElement root, int? maxTools)
    {
        if (!root.TryGetProperty("tools", out var tools)
            || tools.ValueKind != JsonValueKind.Array
            || tools.GetArrayLength() == 0)
        {
            return;
        }

        var totalCount = tools.GetArrayLength();
        var retainedCount = maxTools is > 0 ? Math.Min(totalCount, maxTools.Value) : totalCount;
        var names = new HashSet<string>(StringComparer.Ordinal);
        writer.WriteStartArray("tools");
        var index = 0;
        foreach (var tool in tools.EnumerateArray())
        {
            var toolId = GetString(tool, "toolId") ?? string.Empty;
            var displayName = GetString(tool, "displayName");
            var providerName = ToolNamePolicy.GetName(toolId, displayName);
            if (!names.Add(providerName))
            {
                throw new InvalidOperationException(
                    $"Provider tool name '{providerName}' is duplicated in the current tool catalog.");
            }

            if (index++ >= retainedCount)
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("type", "function");
            writer.WriteStartObject("function");
            writer.WriteString("name", providerName);
            writer.WriteString("description", GetString(tool, "description") ?? string.Empty);
            writer.WritePropertyName("parameters");
            WriteSchema(writer, tool, "inputSchemaJson");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteStructuredOutput(Utf8JsonWriter writer, JsonElement root)
    {
        if (!root.TryGetProperty("structuredOutput", out var structured)
            || structured.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        writer.WriteStartObject("response_format");
        writer.WriteString("type", "json_schema");
        writer.WriteStartObject("json_schema");
        writer.WriteString("name", GetString(structured, "name") ?? string.Empty);
        writer.WriteBoolean("strict", true);
        writer.WritePropertyName("schema");
        WriteSchema(writer, structured, "schema");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteSchema(Utf8JsonWriter writer, JsonElement owner, string propertyName)
    {
        if (!owner.TryGetProperty(propertyName, out var schema))
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        if (schema.ValueKind == JsonValueKind.String)
        {
            using var parsed = JsonDocument.Parse(schema.GetString() ?? "{}");
            parsed.RootElement.WriteTo(writer);
            return;
        }

        schema.WriteTo(writer);
    }

    private static string SerializeToolArguments(JsonElement arguments)
    {
        if (arguments.ValueKind == JsonValueKind.Object)
        {
            return arguments.GetRawText();
        }

        if (arguments.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return "{}";
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            arguments.WriteTo(writer);
            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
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

    private static void ValidateInlineVideoSize(
        JsonElement blob,
        string mediaType,
        int maximumEncodedBytes)
    {
        if (!blob.TryGetProperty("length", out var lengthElement)
            || lengthElement.ValueKind != JsonValueKind.Number
            || !lengthElement.TryGetInt64(out var length)
            || length < 0)
        {
            throw new InvalidDataException("Attachment descriptor has an invalid length.");
        }

        var prefix = $"data:{mediaType};base64,";
        var maximumBase64Length = (long)maximumEncodedBytes - Encoding.UTF8.GetByteCount(prefix) - 1;
        if (maximumBase64Length < 0)
        {
            throw new InvalidDataException(
                "The Aliyun inline video exceeds the 10 MB encoded data URI limit.");
        }

        var maximumRawLength = (maximumBase64Length / 4) * 3;
        if (length > maximumRawLength)
        {
            throw new InvalidDataException(
                "The Aliyun inline video exceeds the 10 MB encoded data URI limit.");
        }
    }

    private static void ValidateHistoryBoundaryAndCapabilities(
        JsonElement root,
        InvokeContext context,
        ChatCompletionsProfile profile)
    {
        if (!root.TryGetProperty("messages", out var messages)
            || messages.ValueKind != JsonValueKind.Array)
        {
            if (context.HistoryMessageCount != 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(context),
                    "HistoryMessageCount must identify a leading message prefix.");
            }

            return;
        }

        var messageCount = messages.GetArrayLength();
        if (context.HistoryMessageCount < 0 || context.HistoryMessageCount > messageCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(context),
                "HistoryMessageCount must identify a leading message prefix.");
        }

        var reasoning = context.ConnectionCapabilities?.Reasoning ?? profile.Reasoning;
        var toolCalling = context.ConnectionCapabilities?.ToolCalling ?? true;
        if (reasoning && toolCalling)
        {
            return;
        }

        var index = 0;
        foreach (var message in messages.EnumerateArray())
        {
            if (index++ < context.HistoryMessageCount)
            {
                continue;
            }

            if (message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("content", out var content))
            {
                ValidateCurrentContent(content, reasoning, toolCalling);
            }
        }
    }

    private static void ValidateCurrentContent(
        JsonElement content,
        bool reasoning,
        bool toolCalling)
    {
        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var block in content.EnumerateArray())
        {
            var type = GetString(block, "type");
            if (type is "tool_call" or "tool_result" && !toolCalling)
            {
                throw new CapabilityNotSupportedException("tool_calling");
            }

            if (type == "reasoning" && !reasoning)
            {
                throw new CapabilityNotSupportedException("reasoning");
            }

            if (type == "tool_result"
                && block.TryGetProperty("content", out var nested))
            {
                ValidateCurrentContent(nested, reasoning, toolCalling);
            }
        }
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    private readonly record struct PendingPart(bool IsText, string? Text, JsonElement Blob)
    {
        public static PendingPart TextPart(string text) => new(true, text, default);

        public static PendingPart BlobPart(JsonElement block) => new(false, null, block);
    }
}

internal sealed class CapabilityNotSupportedException(string capability)
    : Exception($"Provider capability '{capability}' is not supported for this request.")
{
    public string Capability { get; } = capability;
}
