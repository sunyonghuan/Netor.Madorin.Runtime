using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Worker.Lite;

/// <summary>
/// 把 Runtime 格式的请求搬运成 DeepSeek Chat Completions 请求体。
/// 消息与工具声明按字段透传，不构建中间对象；reasoning_content 的补写规则与原实现一致。
/// </summary>
internal static class RequestBuilder
{
    public static string Build(string modelId, string requestJson)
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
            WriteMessages(writer, root, lastAssistantToolCallIndex, reasoning);

            if (root.TryGetProperty("temperature", out var temperature) && temperature.ValueKind == JsonValueKind.Number)
            {
                writer.WritePropertyName("temperature");
                temperature.WriteTo(writer);
            }

            if (root.TryGetProperty("maxTokens", out var maxTokens) && maxTokens.ValueKind == JsonValueKind.Number)
            {
                writer.WritePropertyName("max_tokens");
                maxTokens.WriteTo(writer);
            }

            WriteTools(writer, root);
            WriteStructuredOutput(writer, root);
            writer.WriteBoolean("stream", true);
            writer.WriteStartObject("stream_options");
            writer.WriteBoolean("include_usage", true);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteMessages(
        Utf8JsonWriter writer,
        JsonElement root,
        int lastAssistantToolCallIndex,
        string? reasoning)
    {
        writer.WriteStartArray("messages");
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
        {
            writer.WriteEndArray();
            return;
        }

        var index = 0;
        foreach (var message in messages.EnumerateArray())
        {
            var role = message.TryGetProperty("role", out var roleElement)
                && roleElement.ValueKind == JsonValueKind.String
                    ? roleElement.GetString()
                    : null;
            var content = message.TryGetProperty("content", out var contentElement)
                ? contentElement
                : default;

            writer.WriteStartObject();
            switch (role)
            {
                case "assistant":
                    WriteAssistantMessage(writer, content, index == lastAssistantToolCallIndex ? reasoning : null);
                    break;
                case "tool":
                    WriteToolMessage(writer, content);
                    break;
                default:
                    writer.WriteString("role", role ?? "user");
                    WriteUserOrSystemContent(writer, content);
                    break;
            }

            writer.WriteEndObject();
            index++;
        }

        writer.WriteEndArray();
    }

    private static void WriteAssistantMessage(Utf8JsonWriter writer, JsonElement content, string? reasoning)
    {
        writer.WriteString("role", "assistant");
        if (content.ValueKind != JsonValueKind.Array)
        {
            writer.WriteString("content", string.Empty);
            writer.WriteString("reasoning_content", string.Empty);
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
                    arguments.WriteTo(writer);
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

        writer.WriteString("reasoning_content", reasoning ?? string.Empty);
    }

    private static void WriteUserOrSystemContent(Utf8JsonWriter writer, JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.Array)
        {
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

    private static void WriteToolMessage(Utf8JsonWriter writer, JsonElement content)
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
            writer.WriteStartObject();
            writer.WriteString("type", "function");
            writer.WriteStartObject("function");
            writer.WriteString("name", tool.GetProperty("displayName").GetString());
            writer.WriteString("description", tool.GetProperty("description").GetString());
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
                        return reasoning.GetString();
                    }
                }

                return null;
            }
        }

        return null;
    }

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
