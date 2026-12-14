using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Worker.Lite;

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
            yield return EventWriter.Failed(context.InvocationId, context.Generation, 0, sendFailure);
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
                    response.ReasonPhrase);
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
                call.Name,
                call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString());
        }

        yield return EventWriter.Completed(context.InvocationId, context.Generation, finishReason);
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed class ToolCallAccumulator
    {
        public string CallId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public StringBuilder Arguments { get; } = new();
    }
}
