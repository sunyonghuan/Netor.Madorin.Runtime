using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

internal sealed record ResponsesProjectionAdjustment(string ExtensionNamespace, string ExtensionName);

internal sealed record ResponsesRequestPreparation(
    byte[] Body,
    IReadOnlyList<ResponsesProjectionAdjustment> ProjectionAdjustments);

internal sealed class ResponsesUnsupportedMediaException(string message) : NotSupportedException(message);

/// <summary>
/// 把 Runtime 请求直接搬运为 OpenAI Responses 请求体，不构造领域对象树。
/// 工具、推理、结构化输出与附件均按 Responses 字段写入；不支持媒体在读取 Blob 前失败。
/// </summary>
internal static class ResponsesRequestBuilder
{
    private const string OpenAiNamespace = "provider.openai";
    private const string ReasoningSignatureName = "reasoning.signature";

    public static async Task<ResponsesRequestPreparation> BuildAsync(
        InvokeContext context,
        ResponsesProfile profile,
        BlobReader blobReader,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(blobReader);
        if (context.MaxTools is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(context),
                "Max tools must be zero, a positive integer, or null.");
        }

        using var document = JsonDocument.Parse(context.RequestJson);
        var root = document.RootElement;
        ValidateHistoryBoundaryAndCapabilities(root, context, profile);
        ValidateAllBlobCodecs(root);
        ResponsesReasoningStore.Sweep();
        var reasoningEnabled = context.ConnectionCapabilities?.Reasoning ?? profile.Reasoning;
        var adjustments = new List<ResponsesProjectionAdjustment>();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("model", context.ModelId);
            await WriteInputAsync(
                    writer,
                    root,
                    context,
                    blobReader,
                    reasoningEnabled,
                    adjustments,
                    ct)
                .ConfigureAwait(false);
            WriteRequestControl(writer, root);
            WriteTools(writer, root, context.MaxTools);
            WriteStructuredOutput(writer, root);
            writer.WriteBoolean("stream", !context.UseNonStreamingResponse);
            writer.WriteBoolean("store", false);
            writer.WriteStartArray("include");
            writer.WriteStringValue("reasoning.encrypted_content");
            writer.WriteEndArray();
            writer.WriteEndObject();
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }

        ResponsesReasoningStore.Sweep();
        return new ResponsesRequestPreparation(stream.ToArray(), adjustments);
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
            writer.WritePropertyName("max_output_tokens");
            maxTokens.WriteTo(writer);
        }

        if (hasControl
            && control.TryGetProperty("topP", out var topP)
            && topP.ValueKind == JsonValueKind.Number)
        {
            writer.WritePropertyName("top_p");
            topP.WriteTo(writer);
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
            writer.WriteString("name", providerName);
            writer.WriteString("description", GetString(tool, "description") ?? string.Empty);
            writer.WritePropertyName("parameters");
            WriteSchema(writer, tool, "inputSchemaJson");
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

        writer.WriteStartObject("text");
        writer.WriteStartObject("format");
        writer.WriteString("type", "json_schema");
        writer.WriteString("name", GetString(structured, "name") ?? string.Empty);
        var description = GetString(structured, "description");
        if (!string.IsNullOrWhiteSpace(description))
        {
            writer.WriteString("description", description);
        }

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

    private static async Task WriteInputAsync(
        Utf8JsonWriter writer,
        JsonElement root,
        InvokeContext context,
        BlobReader blobReader,
        bool reasoningEnabled,
        List<ResponsesProjectionAdjustment> adjustments,
        CancellationToken ct)
    {
        writer.WriteStartArray("input");
        if (!root.TryGetProperty("messages", out var messages)
            || messages.ValueKind != JsonValueKind.Array)
        {
            writer.WriteEndArray();
            return;
        }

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
            switch (role)
            {
                case "system":
                case "developer":
                    WriteSystemOrDeveloperMessage(writer, role, content);
                    break;
                case "user":
                    await WriteUserMessageAsync(writer, content, blobReader, ct).ConfigureAwait(false);
                    break;
                case "assistant":
                    WriteAssistantMessage(
                        writer,
                        content,
                        context,
                        reasoningEnabled,
                        adjustments);
                    break;
                case "tool":
                    await WriteToolResultsAsync(writer, content, blobReader, ct).ConfigureAwait(false);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported Provider message role '{role}'.");
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteSystemOrDeveloperMessage(
        Utf8JsonWriter writer,
        string role,
        JsonElement content)
    {
        var text = new StringBuilder();
        if (content.ValueKind == JsonValueKind.String)
        {
            text.Append(content.GetString());
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (string.Equals(GetString(block, "type"), "text", StringComparison.Ordinal))
                {
                    text.Append(GetString(block, "text"));
                }
            }
        }

        if (string.IsNullOrWhiteSpace(text.ToString()))
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("type", "message");
        writer.WriteString("role", role);
        writer.WriteStartArray("content");
        WriteInputText(writer, text.ToString());
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static async Task WriteUserMessageAsync(
        Utf8JsonWriter writer,
        JsonElement content,
        BlobReader blobReader,
        CancellationToken ct)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "message");
        writer.WriteString("role", "user");
        writer.WriteStartArray("content");
        if (content.ValueKind == JsonValueKind.String)
        {
            WriteInputText(writer, content.GetString() ?? string.Empty);
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var type = GetString(block, "type");
                switch (type)
                {
                    case "text":
                        WriteInputText(writer, GetString(block, "text") ?? string.Empty);
                        break;
                    case "blob_ref":
                        await WriteInputBlobAsync(writer, block, blobReader, ct).ConfigureAwait(false);
                        break;
                    case "reasoning":
                        break;
                    default:
                        throw new NotSupportedException(
                            $"Unsupported content block '{type}' in a Responses user message.");
                }
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteAssistantMessage(
        Utf8JsonWriter writer,
        JsonElement content,
        InvokeContext context,
        bool includeReasoning,
        List<ResponsesProjectionAdjustment> adjustments)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            WriteAssistantTextMessage(writer, content.GetString() ?? string.Empty);
            return;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var type = GetString(block, "type");
            switch (type)
            {
                case "text":
                    WriteAssistantTextMessage(writer, GetString(block, "text") ?? string.Empty);
                    break;
                case "reasoning":
                    if (includeReasoning)
                    {
                        WriteReasoningItem(writer, block, context, adjustments);
                    }

                    break;
                case "tool_call":
                    WriteFunctionCallItem(writer, block, context);
                    break;
                default:
                    break;
            }
        }
    }

    private static void WriteAssistantTextMessage(Utf8JsonWriter writer, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "message");
        writer.WriteString("role", "assistant");
        writer.WriteStartArray("content");
        writer.WriteStartObject();
        writer.WriteString("type", "output_text");
        writer.WriteString("text", text);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteReasoningItem(
        Utf8JsonWriter writer,
        JsonElement block,
        InvokeContext context,
        List<ResponsesProjectionAdjustment> adjustments)
    {
        var text = GetString(block, "content") ?? string.Empty;
        string? ownSignature = null;
        if (block.TryGetProperty("providerExtensions", out var extensions)
            && extensions.ValueKind != JsonValueKind.Null)
        {
            if (extensions.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Reasoning provider extensions must be an array.");
            }

            foreach (var extension in extensions.EnumerateArray())
            {
                if (extension.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("Reasoning provider extension must be an object.");
                }

                var extensionNamespace = GetString(extension, "namespace") ?? string.Empty;
                var extensionName = GetString(extension, "name") ?? string.Empty;
                if (extensionNamespace.Length == 0 || extensionName.Length == 0)
                {
                    throw new InvalidDataException("Reasoning provider extension is missing an identifier.");
                }

                if (string.Equals(extensionNamespace, OpenAiNamespace, StringComparison.Ordinal)
                    && string.Equals(extensionName, ReasoningSignatureName, StringComparison.Ordinal))
                {
                    if (extension.TryGetProperty("value", out var value)
                        && value.ValueKind == JsonValueKind.String)
                    {
                        ownSignature = value.GetString();
                    }

                    continue;
                }

                adjustments.Add(new ResponsesProjectionAdjustment(extensionNamespace, extensionName));
            }
        }

        var encryptedContent = !string.IsNullOrEmpty(ownSignature)
            ? ownSignature
            : ResponsesReasoningStore.TryGet(context.ProviderId, text);
        if (text.Length == 0 && string.IsNullOrEmpty(encryptedContent))
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("type", "reasoning");
        writer.WriteStartArray("summary");
        if (text.Length > 0)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "summary_text");
            writer.WriteString("text", text);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        if (!string.IsNullOrEmpty(encryptedContent))
        {
            writer.WriteString("encrypted_content", encryptedContent);
        }

        writer.WriteEndObject();
    }

    private static void WriteFunctionCallItem(
        Utf8JsonWriter writer,
        JsonElement block,
        InvokeContext context)
    {
        var toolId = GetString(block, "toolId") ?? string.Empty;
        var storedName = GetString(block, "name") ?? string.Empty;
        var arguments = block.TryGetProperty("arguments", out var argumentElement)
            ? SerializeToolArguments(argumentElement)
            : "{}";
        writer.WriteStartObject();
        writer.WriteString("type", "function_call");
        writer.WriteString("call_id", GetString(block, "callId") ?? string.Empty);
        writer.WriteString("name", ToolNamePolicy.GetHistoryName(context.Tools, toolId, storedName));
        writer.WriteString("arguments", arguments);
        writer.WriteEndObject();
    }

    private static async Task WriteToolResultsAsync(
        Utf8JsonWriter writer,
        JsonElement content,
        BlobReader blobReader,
        CancellationToken ct)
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
            var parts = new List<ToolOutputPart>();
            if (block.TryGetProperty("content", out var inner))
            {
                CollectToolResultParts(inner, parts);
            }

            writer.WriteStartObject();
            writer.WriteString("type", "function_call_output");
            writer.WriteString("call_id", callId);
            writer.WritePropertyName("output");
            if (parts.All(static part => part.IsText))
            {
                var text = parts.Count switch
                {
                    0 => string.Empty,
                    1 => parts[0].Text ?? string.Empty,
                    _ => string.Join("\n", parts.Select(static part => part.Text ?? string.Empty))
                };
                writer.WriteStringValue(text);
            }
            else
            {
                writer.WriteStartArray();
                foreach (var part in parts)
                {
                    if (part.IsText)
                    {
                        WriteInputText(writer, part.Text ?? string.Empty);
                    }
                    else
                    {
                        await WriteToolOutputBlobAsync(writer, part.Blob, blobReader, ct)
                            .ConfigureAwait(false);
                    }
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }
    }

    private static void CollectToolResultParts(JsonElement content, List<ToolOutputPart> parts)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            parts.Add(new ToolOutputPart(true, content.GetString() ?? string.Empty, default));
            return;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var part in content.EnumerateArray())
        {
            switch (GetString(part, "type"))
            {
                case "text":
                    parts.Add(new ToolOutputPart(true, GetString(part, "text") ?? string.Empty, default));
                    break;
                case "blob_ref":
                    parts.Add(new ToolOutputPart(false, null, part));
                    break;
                case "tool_result":
                    if (part.TryGetProperty("content", out var nested))
                    {
                        CollectToolResultParts(nested, parts);
                    }

                    break;
                default:
                    break;
            }
        }
    }

    private static async Task WriteInputBlobAsync(
        Utf8JsonWriter writer,
        JsonElement block,
        BlobReader blobReader,
        CancellationToken ct)
    {
        var blob = GetBlobObject(block);
        var mediaType = GetWireMediaType(blob);
        var dataUrl = await blobReader.ReadAsDataUrlAsync(blob, ct).ConfigureAwait(false);
        writer.WriteStartObject();
        WriteBlobPartFields(writer, mediaType, dataUrl);
        writer.WriteEndObject();
    }

    private static async Task WriteToolOutputBlobAsync(
        Utf8JsonWriter writer,
        JsonElement block,
        BlobReader blobReader,
        CancellationToken ct)
    {
        var blob = GetBlobObject(block);
        var mediaType = GetWireMediaType(blob);
        var dataUrl = await blobReader.ReadAsDataUrlAsync(blob, ct).ConfigureAwait(false);
        writer.WriteStartObject();
        WriteBlobPartFields(writer, mediaType, dataUrl);
        writer.WriteEndObject();
    }

    private static void WriteBlobPartFields(Utf8JsonWriter writer, string mediaType, string dataUrl)
    {
        if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            writer.WriteString("type", "input_image");
            writer.WriteString("image_url", dataUrl);
            return;
        }

        writer.WriteString("type", "input_file");
        writer.WriteString("filename", "attachment.pdf");
        writer.WriteString("file_data", dataUrl);
    }

    private static JsonElement GetBlobObject(JsonElement block)
    {
        if (!block.TryGetProperty("blob", out var blob) || blob.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Attachment content block has no Blob reference.");
        }

        return blob;
    }

    private static string GetWireMediaType(JsonElement blob)
    {
        var mediaType = GetString(blob, "contentType") ?? string.Empty;
        var separator = mediaType.IndexOf(';');
        if (separator >= 0)
        {
            mediaType = mediaType[..separator];
        }

        mediaType = mediaType.Trim();
        if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            return mediaType;
        }

        throw new ResponsesUnsupportedMediaException(
            $"OpenAI Responses has no wire codec for attachment content type '{mediaType}'.");
    }

    private static void WriteInputText(Utf8JsonWriter writer, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "input_text");
        writer.WriteString("text", text);
        writer.WriteEndObject();
    }

    private static void ValidateAllBlobCodecs(JsonElement root)
    {
        if (!root.TryGetProperty("messages", out var messages)
            || messages.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("content", out var content))
            {
                ValidateContentBlobCodecs(content);
            }
        }
    }

    private static void ValidateContentBlobCodecs(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var block in content.EnumerateArray())
        {
            var type = GetString(block, "type");
            if (string.Equals(type, "blob_ref", StringComparison.Ordinal))
            {
                _ = GetWireMediaType(GetBlobObject(block));
            }
            else if (string.Equals(type, "tool_result", StringComparison.Ordinal)
                && block.TryGetProperty("content", out var nested))
            {
                ValidateContentBlobCodecs(nested);
            }
        }
    }

    private static void ValidateHistoryBoundaryAndCapabilities(
        JsonElement root,
        InvokeContext context,
        ResponsesProfile profile)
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
        var toolCalling = context.ConnectionCapabilities?.ToolCalling ?? profile.ToolCalling;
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

    private readonly record struct ToolOutputPart(bool IsText, string? Text, JsonElement Blob);
}
