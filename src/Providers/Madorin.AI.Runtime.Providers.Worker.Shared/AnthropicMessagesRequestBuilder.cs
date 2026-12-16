using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 把 Runtime 请求直接搬运为 Anthropic Messages 请求体，不构造领域对象树。
/// system 消息合并到顶层 system；tool 角色的结果转为 user 消息中的 tool_result 块；
/// 附件通过 BlobReader 拉取并以 base64 内联。
/// </summary>
internal static class AnthropicMessagesRequestBuilder
{
    /// <summary>请求未指定 max_tokens 时的默认输出上限。</summary>
    public const int DefaultMaxTokens = 8_192;

    private const string ReasoningSignatureNamespace = "provider.anthropic";
    private const string ReasoningSignatureName = "reasoning.signature";

    /// <summary>Anthropic 规定思考预算至少 1024 token。</summary>
    public const int MinimumThinkingBudgetTokens = 1_024;

    public static async Task<byte[]> BuildAsync(
        InvokeContext context,
        AnthropicMessagesProfile profile,
        BlobReader blobReader,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(blobReader);
        using var document = JsonDocument.Parse(context.RequestJson);
        var root = document.RootElement;
        ValidateHistoryBoundary(root, context);
        var maxTokens = ResolveMaxTokens(root);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("model", context.ModelId);
            var system = await WriteMessagesAsync(writer, root, context, blobReader, ct).ConfigureAwait(false);
            if (system.Length > 0)
            {
                writer.WriteString("system", system.ToString());
            }

            writer.WriteNumber("max_tokens", maxTokens);
            WriteRequestControl(writer, root, maxTokens);
            WriteTools(writer, root, context.MaxTools);
            writer.WriteBoolean("stream", !context.UseNonStreamingResponse);
            writer.WriteEndObject();
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }

        return stream.ToArray();
    }

    private static int ResolveMaxTokens(JsonElement root)
    {
        var hasControl = root.TryGetProperty("requestControl", out var control)
            && control.ValueKind == JsonValueKind.Object;
        if (hasControl
            && control.TryGetProperty("maxTokens", out var fromControl)
            && fromControl.ValueKind == JsonValueKind.Number
            && fromControl.TryGetInt32(out var controlValue)
            && controlValue > 0)
        {
            return controlValue;
        }

        if (root.TryGetProperty("maxTokens", out var fromRoot)
            && fromRoot.ValueKind == JsonValueKind.Number
            && fromRoot.TryGetInt32(out var rootValue)
            && rootValue > 0)
        {
            return rootValue;
        }

        return DefaultMaxTokens;
    }

    private static async Task<StringBuilder> WriteMessagesAsync(
        Utf8JsonWriter writer,
        JsonElement root,
        InvokeContext context,
        BlobReader blobReader,
        CancellationToken ct)
    {
        var system = new StringBuilder();
        var pendingToolResults = new List<JsonElement>();
        writer.WriteStartArray("messages");
        if (root.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var message in messages.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (message.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var role = GetString(message, "role") ?? "user";
                var content = message.TryGetProperty("content", out var contentElement) ? contentElement : default;
                switch (role)
                {
                    case "system":
                        AppendText(system, content);
                        break;
                    case "assistant":
                        await FlushToolResultsAsync(writer, pendingToolResults, blobReader, ct).ConfigureAwait(false);
                        WriteAssistantMessage(writer, content, context.Tools);
                        break;
                    case "tool":
                        CollectToolResults(content, pendingToolResults);
                        break;
                    default:
                        await FlushToolResultsAsync(writer, pendingToolResults, blobReader, ct).ConfigureAwait(false);
                        await WriteUserMessageAsync(writer, content, blobReader, ct).ConfigureAwait(false);
                        break;
                }
            }
        }

        await FlushToolResultsAsync(writer, pendingToolResults, blobReader, ct).ConfigureAwait(false);
        writer.WriteEndArray();
        return system;
    }

    private static void AppendText(StringBuilder builder, JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            builder.Append(content.GetString());
            return;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (string.Equals(GetString(block, "type"), "text", StringComparison.Ordinal))
            {
                builder.Append(GetString(block, "text"));
            }
        }
    }

    private static void WriteAssistantMessage(
        Utf8JsonWriter writer,
        JsonElement content,
        IReadOnlyList<(string ToolId, string? DisplayName)> tools)
    {
        writer.WriteStartObject();
        writer.WriteString("role", "assistant");
        if (content.ValueKind == JsonValueKind.String)
        {
            writer.WriteString("content", content.GetString() ?? string.Empty);
            writer.WriteEndObject();
            return;
        }

        writer.WriteStartArray("content");
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                switch (GetString(block, "type"))
                {
                    case "text":
                        writer.WriteStartObject();
                        writer.WriteString("type", "text");
                        writer.WriteString("text", GetString(block, "text") ?? string.Empty);
                        writer.WriteEndObject();
                        break;
                    case "reasoning":
                        WriteThinkingBlock(writer, block);
                        break;
                    case "tool_call":
                        WriteToolUseBlock(writer, block, tools);
                        break;
                    default:
                        break;
                }
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// 回传思考块及其签名。签名由宿主放在 providerExtensions 中；缺失时发送空签名，
    /// 让服务端按普通思考块处理而不是拒绝整个请求。
    /// </summary>
    private static void WriteThinkingBlock(Utf8JsonWriter writer, JsonElement block)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "thinking");
        writer.WriteString("thinking", GetString(block, "content") ?? string.Empty);
        writer.WriteString("signature", FindReasoningSignature(block) ?? string.Empty);
        writer.WriteEndObject();
    }

    private static string? FindReasoningSignature(JsonElement block)
    {
        if (!block.TryGetProperty("providerExtensions", out var extensions)
            || extensions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var extension in extensions.EnumerateArray())
        {
            if (string.Equals(GetString(extension, "namespace"), ReasoningSignatureNamespace, StringComparison.Ordinal)
                && string.Equals(GetString(extension, "name"), ReasoningSignatureName, StringComparison.Ordinal)
                && extension.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }

        return null;
    }

    private static void WriteToolUseBlock(
        Utf8JsonWriter writer,
        JsonElement block,
        IReadOnlyList<(string ToolId, string? DisplayName)> tools)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "tool_use");
        writer.WriteString("id", GetString(block, "callId") ?? string.Empty);
        writer.WriteString(
            "name",
            ToolNamePolicy.GetHistoryName(
                tools,
                GetString(block, "toolId") ?? string.Empty,
                GetString(block, "name") ?? string.Empty));
        writer.WritePropertyName("input");
        WriteToolInput(writer, block);
        writer.WriteEndObject();
    }

    private static void WriteToolInput(Utf8JsonWriter writer, JsonElement block)
    {
        if (block.TryGetProperty("arguments", out var arguments))
        {
            if (arguments.ValueKind == JsonValueKind.Object)
            {
                arguments.WriteTo(writer);
                return;
            }

            if (arguments.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
                return;
            }

            writer.WriteStartObject();
            writer.WritePropertyName("value");
            arguments.WriteTo(writer);
            writer.WriteEndObject();
            return;
        }

        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    private static void CollectToolResults(JsonElement content, List<JsonElement> pending)
    {
        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (string.Equals(GetString(block, "type"), "tool_result", StringComparison.Ordinal))
            {
                pending.Add(block);
            }
        }
    }

    /// <summary>
    /// 把累积的 tool 角色消息合并为一条 user 消息中的 tool_result 块，满足 Anthropic 的角色交替要求。
    /// 结果中的 Blob 引用按 Anthropic 要求以内联 base64 图片或文档块回传。
    /// </summary>
    private static async Task FlushToolResultsAsync(
        Utf8JsonWriter writer,
        List<JsonElement> pending,
        BlobReader blobReader,
        CancellationToken ct)
    {
        if (pending.Count == 0)
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WriteStartArray("content");
        foreach (var block in pending)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "tool_result");
            writer.WriteString("tool_use_id", GetString(block, "callId") ?? string.Empty);
            if (block.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            {
                writer.WriteBoolean("is_error", true);
            }

            var parts = CollectToolResultParts(block);
            if (parts.Count == 1 && parts[0].Type == "text")
            {
                writer.WriteString("content", parts[0].Text);
            }
            else if (parts.Count > 0)
            {
                writer.WriteStartArray("content");
                foreach (var part in parts)
                {
                    if (part.Type == "text")
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "text");
                        writer.WriteString("text", part.Text);
                        writer.WriteEndObject();
                    }
                    else
                    {
                        await WriteBlobBlockAsync(writer, part.Blob, blobReader, ct).ConfigureAwait(false);
                    }
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        pending.Clear();
    }

    private static List<(string Type, string Text, JsonElement Blob)> CollectToolResultParts(JsonElement block)
    {
        var parts = new List<(string Type, string Text, JsonElement Blob)>();
        if (!block.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return parts;
        }

        var text = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            switch (GetString(part, "type"))
            {
                case "text":
                    text.Append(GetString(part, "text") ?? string.Empty);
                    break;
                case "blob_ref":
                    if (text.Length > 0)
                    {
                        parts.Add(("text", text.ToString(), default));
                        text.Clear();
                    }

                    parts.Add(("blob", string.Empty, part));
                    break;
            }
        }

        if (text.Length > 0)
        {
            parts.Add(("text", text.ToString(), default));
        }

        return parts;
    }

    private static async Task WriteUserMessageAsync(
        Utf8JsonWriter writer,
        JsonElement content,
        BlobReader blobReader,
        CancellationToken ct)
    {
        writer.WriteStartObject();
        writer.WriteString("role", "user");
        if (content.ValueKind == JsonValueKind.String)
        {
            writer.WriteString("content", content.GetString() ?? string.Empty);
            writer.WriteEndObject();
            return;
        }

        writer.WriteStartArray("content");
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                switch (GetString(block, "type"))
                {
                    case "text":
                        writer.WriteStartObject();
                        writer.WriteString("type", "text");
                        writer.WriteString("text", GetString(block, "text") ?? string.Empty);
                        writer.WriteEndObject();
                        break;
                    case "blob_ref":
                        await WriteBlobBlockAsync(writer, block, blobReader, ct).ConfigureAwait(false);
                        break;
                    case "reasoning":
                        break;
                    default:
                        throw new NotSupportedException(
                            $"Unsupported content block '{GetString(block, "type")}' in an Anthropic user message.");
                }
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static async Task WriteBlobBlockAsync(
        Utf8JsonWriter writer,
        JsonElement block,
        BlobReader blobReader,
        CancellationToken ct)
    {
        if (!block.TryGetProperty("blob", out var blob) || blob.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Attachment content block has no Blob reference.");
        }

        var mediaType = GetString(blob, "contentType") ?? "application/octet-stream";
        var dataUrl = await blobReader.ReadAsDataUrlAsync(blob, ct).ConfigureAwait(false);
        var separator = dataUrl.IndexOf(',');
        var base64 = separator < 0 ? dataUrl : dataUrl[(separator + 1)..];
        writer.WriteStartObject();
        writer.WriteString("type", mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "image" : "document");
        writer.WriteStartObject("source");
        writer.WriteString("type", "base64");
        writer.WriteString("media_type", mediaType);
        writer.WriteString("data", base64);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>
    /// 写出请求控制项。开启思考时 Anthropic 要求 temperature 固定为 1，且预算必须小于 max_tokens；
    /// 预算默认取 max_tokens 的一半，并限制在 [MinimumThinkingBudgetTokens, max_tokens - 1]。
    /// </summary>
    private static void WriteRequestControl(Utf8JsonWriter writer, JsonElement root, int maxTokens)
    {
        var hasControl = root.TryGetProperty("requestControl", out var control)
            && control.ValueKind == JsonValueKind.Object;
        var thinkingBudget = ResolveThinkingBudgetTokens(hasControl ? control : default, maxTokens);
        if (thinkingBudget is null
            && TryGetNumber(hasControl ? control : default, root, "temperature", out var temperature))
        {
            writer.WritePropertyName("temperature");
            temperature.WriteTo(writer);
        }

        if (thinkingBudget is { } budget)
        {
            writer.WriteNumber("temperature", 1);
            writer.WriteStartObject("thinking");
            writer.WriteString("type", "enabled");
            writer.WriteNumber("budget_tokens", budget);
            writer.WriteEndObject();
        }

        if (TryGetNumber(hasControl ? control : default, root, "topP", out var topP))
        {
            writer.WritePropertyName("top_p");
            topP.WriteTo(writer);
        }

        if (TryGetNumber(hasControl ? control : default, root, "topK", out var topK))
        {
            writer.WritePropertyName("top_k");
            topK.WriteTo(writer);
        }

        if (hasControl
            && control.TryGetProperty("stopSequences", out var stops)
            && stops.ValueKind == JsonValueKind.Array
            && stops.GetArrayLength() > 0)
        {
            writer.WritePropertyName("stop_sequences");
            stops.WriteTo(writer);
        }
    }

    private static int? ResolveThinkingBudgetTokens(JsonElement control, int maxTokens)
    {
        if (control.ValueKind != JsonValueKind.Object
            || !control.TryGetProperty("enableThinking", out var enabled)
            || enabled.ValueKind != JsonValueKind.True)
        {
            return null;
        }

        var ceiling = Math.Max(maxTokens - 1, MinimumThinkingBudgetTokens);
        if (control.TryGetProperty("thinkingBudgetTokens", out var requested)
            && requested.ValueKind == JsonValueKind.Number
            && requested.TryGetInt32(out var requestedValue))
        {
            return Math.Clamp(requestedValue, MinimumThinkingBudgetTokens, ceiling);
        }

        return Math.Clamp(maxTokens / 2, MinimumThinkingBudgetTokens, ceiling);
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

        var retained = maxTools is > 0 ? Math.Min(tools.GetArrayLength(), maxTools.Value) : tools.GetArrayLength();
        var names = new HashSet<string>(StringComparer.Ordinal);
        writer.WriteStartArray("tools");
        var index = 0;
        foreach (var tool in tools.EnumerateArray())
        {
            var toolId = GetString(tool, "toolId") ?? string.Empty;
            var providerName = ToolNamePolicy.GetName(toolId, GetString(tool, "displayName"));
            if (!names.Add(providerName))
            {
                throw new InvalidOperationException(
                    $"Provider tool name '{providerName}' is duplicated in the current tool catalog.");
            }

            if (index++ >= retained)
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("name", providerName);
            writer.WriteString("description", GetString(tool, "description") ?? string.Empty);
            writer.WritePropertyName("input_schema");
            WriteSchema(writer, tool, "inputSchemaJson");
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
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

    private static void ValidateHistoryBoundary(JsonElement root, InvokeContext context)
    {
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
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
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
