using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Madorin.AI.Runtime.Providers.Abstractions;

namespace Madorin.AI.Runtime.Providers.DeepSeek;

public sealed partial class DeepSeekHttpProviderAdapter
{
    private static async IAsyncEnumerable<RuntimeProviderEvent> ReadStreamAsync(
        RuntimeProviderRequest request,
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var finishReason = "stop";
        var toolCalls = new Dictionary<int, ToolCallAccumulator>();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var payload = line["data:".Length..].Trim();
            if (payload == "[DONE]")
            {
                break;
            }

            ChatCompletionChunk? chunk;
            try
            {
                chunk = JsonSerializer.Deserialize(payload, DeepSeekJsonContext.Default.ChatCompletionChunk);
            }
            catch (JsonException)
            {
                continue;
            }

            if (chunk is null)
            {
                continue;
            }

            if (chunk.Usage is { } usage)
            {
                yield return new UsageUpdatedProviderEvent(
                    request.InvocationId,
                    usage.PromptTokens,
                    usage.CompletionTokens);
            }

            foreach (var choice in chunk.Choices ?? [])
            {
                if (choice.FinishReason is { } reason)
                {
                    finishReason = reason;
                }

                var delta = choice.Delta;
                if (delta is null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(delta.ReasoningContent))
                {
                    yield return new ReasoningDeltaProviderEvent(request.InvocationId, delta.ReasoningContent);
                }

                if (!string.IsNullOrEmpty(delta.Content))
                {
                    yield return new TextDeltaProviderEvent(request.InvocationId, delta.Content);
                }

                foreach (var call in delta.ToolCalls ?? [])
                {
                    // 流式 tool_calls 按 index 聚合；id 只在第一个分片出现。
                    if (!toolCalls.TryGetValue(call.Index, out var accumulator))
                    {
                        accumulator = new ToolCallAccumulator(call.Id ?? string.Empty, call.Function?.Name ?? string.Empty);
                        toolCalls[call.Index] = accumulator;
                    }

                    if (!string.IsNullOrEmpty(call.Id))
                    {
                        accumulator.CallId = call.Id;
                    }

                    if (!string.IsNullOrEmpty(call.Function?.Name))
                    {
                        accumulator.Name = call.Function.Name;
                    }

                    if (!string.IsNullOrEmpty(call.Function?.Arguments))
                    {
                        accumulator.Arguments.Append(call.Function.Arguments);
                        yield return new ToolCallDeltaProviderEvent(
                            request.InvocationId,
                            accumulator.CallId,
                            accumulator.Name,
                            call.Function.Arguments);
                    }
                }
            }
        }

        foreach (var call in toolCalls.Values)
        {
            yield return new ToolCallCompleteProviderEvent(
                request.InvocationId,
                call.CallId,
                ProviderToolNamePolicy.ResolveToolId(request.Tools, call.Name),
                call.Name,
                call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString());
        }

        yield return new InvocationCompletedProviderEvent(request.InvocationId, finishReason);
    }

    private sealed class ToolCallAccumulator(string callId, string name)
    {
        public string CallId { get; set; } = callId;

        public string Name { get; set; } = name;

        public StringBuilder Arguments { get; } = new();
    }
}

internal sealed class ChatCompletionChunk
{
    [JsonPropertyName("choices")]
    public List<ChunkChoice>? Choices { get; set; }

    [JsonPropertyName("usage")]
    public ChunkUsage? Usage { get; set; }
}

internal sealed class ChunkChoice
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }

    [JsonPropertyName("delta")]
    public ChunkDelta? Delta { get; set; }
}

internal sealed class ChunkDelta
{
    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("reasoning_content")]
    public string? ReasoningContent { get; set; }

    [JsonPropertyName("tool_calls")]
    public List<ChunkToolCall>? ToolCalls { get; set; }
}

internal sealed class ChunkToolCall
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("function")]
    public ChunkToolCallFunction? Function { get; set; }
}

internal sealed class ChunkToolCallFunction
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("arguments")]
    public string? Arguments { get; set; }
}

internal sealed class ChunkUsage
{
    [JsonPropertyName("prompt_tokens")]
    public int? PromptTokens { get; set; }

    [JsonPropertyName("completion_tokens")]
    public int? CompletionTokens { get; set; }
}

[JsonSerializable(typeof(ChatCompletionChunk))]
internal sealed partial class DeepSeekJsonContext : JsonSerializerContext
{
}
