using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Worker;

/// <summary>
/// 直接按 Chat Completions 协议调用 DeepSeek，并逐行搬运 SSE 响应。
/// 增量文本与工具参数以 JSON 字符串值原样写入输出帧，不构造中间对象。
/// </summary>
internal sealed class DeepSeekClient : IDisposable
{
    private readonly HttpClient _httpClient = new(new SocketsHttpHandler(), disposeHandler: true)
    {
        // 建连和响应头必须有上限；流式响应体由逐行读取配合调用方的取消令牌控制。
        Timeout = TimeSpan.FromMinutes(10)
    };

    /// <summary>执行请求并返回逐帧输出；每帧是宿主可识别的 event 帧。</summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> StreamAsync(
        InvokeContext context,
        string requestBody,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, context.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.ApiKey);
        request.Headers.Accept.ParseAdd("text/event-stream");

        HttpResponseMessage? response = null;
        string? sendFailure = null;
        try
        {
            response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            sendFailure = ex.Message;
        }

        if (response is null)
        {
            yield return EventWriter.Failed(context.InvocationId, context.Generation, 0, sendFailure, "DeepSeek");
            yield break;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                yield return EventWriter.Failed(
                    context.InvocationId,
                    context.Generation,
                    (int)response.StatusCode,
                    response.ReasonPhrase,
                    "DeepSeek");
                yield break;
            }

            await foreach (var output in ReadStreamAsync(response, context, ct).ConfigureAwait(false))
            {
                yield return output;
            }
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadStreamAsync(
        HttpResponseMessage response,
        InvokeContext context,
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

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var payload = line["data:".Length..].Trim();
            if (payload == "[DONE]")
            {
                break;
            }

            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                yield return EventWriter.Usage(
                    context.InvocationId,
                    context.Generation,
                    usage.TryGetProperty("prompt_tokens", out var inputTokens) && inputTokens.ValueKind == JsonValueKind.Number
                        ? inputTokens.GetInt32()
                        : null,
                    usage.TryGetProperty("completion_tokens", out var outputTokens) && outputTokens.ValueKind == JsonValueKind.Number
                        ? outputTokens.GetInt32()
                        : null);
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var choice in choices.EnumerateArray())
            {
                if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                {
                    finishReason = reason.GetString() ?? finishReason;
                }

                if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (delta.TryGetProperty("reasoning_content", out var reasoning) && reasoning.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(reasoning.GetString()))
                {
                    yield return EventWriter.Reasoning(context.InvocationId, context.Generation, reasoning.GetString()!);
                }

                if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(content.GetString()))
                {
                    yield return EventWriter.Text(context.InvocationId, context.Generation, content.GetString()!);
                }

                if (!delta.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var call in calls.EnumerateArray())
                {
                    var index = call.TryGetProperty("index", out var indexElement) && indexElement.ValueKind == JsonValueKind.Number
                        ? indexElement.GetInt32()
                        : 0;
                    if (!toolCalls.TryGetValue(index, out var accumulator))
                    {
                        accumulator = new ToolCallAccumulator();
                        toolCalls[index] = accumulator;
                    }

                    if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        accumulator.CallId = id.GetString() ?? string.Empty;
                    }

                    if (call.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
                    {
                        if (function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                        {
                            accumulator.Name = name.GetString() ?? string.Empty;
                        }

                        if (function.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.String)
                        {
                            var deltaText = arguments.GetString() ?? string.Empty;
                            accumulator.Arguments.Append(deltaText);
                            yield return EventWriter.ToolCallDelta(
                                context.InvocationId,
                                context.Generation,
                                accumulator.CallId,
                                accumulator.Name,
                                deltaText);
                        }
                    }
                }
            }
        }

        foreach (var call in toolCalls.Values)
        {
            yield return EventWriter.ToolCallComplete(
                context.InvocationId,
                context.Generation,
                call.CallId,
                ToolNamePolicy.ResolveToolId(context.Tools, call.Name),
                call.Name,
                call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString());
        }

        yield return EventWriter.Completed(context.InvocationId, context.Generation, finishReason);
    }

    /// <summary>非流式：一次 HTTP 请求取回完整响应，再展开为与流式相同顺序的事件。</summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> InvokeNonStreamingAsync(
        InvokeContext context,
        string streamingRequestBody,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var body = ConvertToNonStreaming(streamingRequestBody);
        using var request = new HttpRequestMessage(HttpMethod.Post, context.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.ApiKey);

        string? sendFailure = null;
        HttpResponseMessage? response = null;
        try
        {
            response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            sendFailure = ex.Message;
        }

        if (response is null)
        {
            yield return EventWriter.Failed(context.InvocationId, context.Generation, 0, sendFailure, "DeepSeek");
            yield break;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                yield return EventWriter.Failed(
                    context.InvocationId, context.Generation, (int)response.StatusCode, response.ReasonPhrase, "DeepSeek");
                yield break;
            }

            var content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                yield return EventWriter.Usage(
                    context.InvocationId,
                    context.Generation,
                    usage.TryGetProperty("prompt_tokens", out var inputTokens) && inputTokens.ValueKind == JsonValueKind.Number
                        ? inputTokens.GetInt32()
                        : null,
                    usage.TryGetProperty("completion_tokens", out var outputTokens) && outputTokens.ValueKind == JsonValueKind.Number
                        ? outputTokens.GetInt32()
                        : null);
            }

            var finishReason = "stop";
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
            {
                foreach (var choice in choices.EnumerateArray())
                {
                    if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                    {
                        finishReason = reason.GetString() ?? finishReason;
                    }

                    if (!choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (message.TryGetProperty("reasoning_content", out var reasoning) && reasoning.ValueKind == JsonValueKind.String
                        && !string.IsNullOrEmpty(reasoning.GetString()))
                    {
                        yield return EventWriter.Reasoning(context.InvocationId, context.Generation, reasoning.GetString()!);
                    }

                    if (message.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String
                        && !string.IsNullOrEmpty(text.GetString()))
                    {
                        yield return EventWriter.Text(context.InvocationId, context.Generation, text.GetString()!);
                    }

                    if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var call in calls.EnumerateArray())
                        {
                            var callId = call.TryGetProperty("id", out var id) ? id.GetString() ?? string.Empty : string.Empty;
                            var function = call.GetProperty("function");
                            var name = function.TryGetProperty("name", out var functionName) ? functionName.GetString() ?? string.Empty : string.Empty;
                            var arguments = function.TryGetProperty("arguments", out var functionArguments)
                                ? functionArguments.GetString() ?? "{}"
                                : "{}";
                            yield return EventWriter.ToolCallComplete(
                                context.InvocationId,
                                context.Generation,
                                callId,
                                ToolNamePolicy.ResolveToolId(context.Tools, name),
                                name,
                                arguments);
                        }
                    }
                }
            }

            yield return EventWriter.Completed(context.InvocationId, context.Generation, finishReason);
        }
    }

    /// <summary>把流式请求体改成非流式：去掉 stream 与 stream_options，补上 stream=false。</summary>
    private static string ConvertToNonStreaming(string streamingBody)
    {
        using var document = JsonDocument.Parse(streamingBody);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals("stream") || property.NameEquals("stream_options"))
                {
                    continue;
                }

                property.WriteTo(writer);
            }

            writer.WriteBoolean("stream", false);
            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed class ToolCallAccumulator
    {
        public string CallId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public StringBuilder Arguments { get; } = new();
    }
}
