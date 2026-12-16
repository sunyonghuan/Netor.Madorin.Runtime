using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 只负责 Anthropic Messages 的 HTTP 调用与响应搬运，不构造领域对象。
/// 流式响应按 Anthropic SSE 事件投影为宿主事件；思考签名缓存在进程内，供后续请求回传。
/// </summary>
internal sealed class AnthropicMessagesClient : IDisposable
{
    private const string DefaultUserAgent = "Madorin-AI-Runtime/1.0";
    private readonly HttpClient _httpClient;

    /// <summary>思考文本到签名的进程内缓存；键为 Provider 加思考文本。</summary>
    private static readonly ConcurrentDictionary<string, string> Signatures = new(StringComparer.Ordinal);

    public AnthropicMessagesClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All
        };
        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static string? FindSignature(string providerId, string reasoningText) =>
        Signatures.TryGetValue($"{providerId}\n{reasoningText}", out var signature) ? signature : null;

    public async Task InvokeAsync(
        WorkerInvocation invocation,
        AnthropicMessagesProfile profile,
        byte[] requestBody,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(requestBody);
        ct.ThrowIfCancellationRequested();

        var context = invocation.Context;
        var baseUrl = string.IsNullOrWhiteSpace(context.BaseUrl) ? profile.DefaultBaseUrl : context.BaseUrl.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            await SendFailureAsync(invocation, "ProviderRequestFailed",
                    $"{profile.DisplayName} base URL is not configured.", retryable: false)
                .ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(context.ApiKey))
        {
            await SendFailureAsync(invocation, "AuthenticationFailed",
                    $"{profile.DisplayName} API key is required.", retryable: false)
                .ConfigureAwait(false);
            return;
        }

        var endpoint = baseUrl.TrimEnd('/') + "/v1/messages";
        var streaming = !context.UseNonStreamingResponse;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(Encoding.UTF8.GetString(requestBody), Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("x-api-key", context.ApiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", profile.ApiVersion);
        request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        if (streaming)
        {
            request.Headers.Accept.ParseAdd("text/event-stream");
        }

        try
        {
            using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                await invocation.SendTerminalAsync(
                        EventWriter.Failed(
                            context.InvocationId,
                            context.Generation,
                            (int)response.StatusCode,
                            response.ReasonPhrase,
                            profile.DisplayName),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

        var finishReason = streaming
                ? await ReadStreamAsync(invocation, response, context, ct).ConfigureAwait(false)
                : await ReadNonStreamingAsync(invocation, response, context, ct).ConfigureAwait(false);
            await invocation.SendTerminalAsync(
                    EventWriter.Completed(context.InvocationId, context.Generation, finishReason),
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            await SendFailureAsync(invocation, "ProviderRequestFailed",
                    $"{profile.DisplayName} request timed out.", retryable: true)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            await SendFailureAsync(invocation, "ProviderRequestFailed",
                    $"{profile.DisplayName} request failed.", retryable: true)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            await SendFailureAsync(invocation, "ProviderProtocolError",
                    $"{profile.DisplayName} response could not be parsed.", retryable: true)
                .ConfigureAwait(false);
        }
    }

    private async Task<string> ReadStreamAsync(
        WorkerInvocation invocation,
        HttpResponseMessage response,
        InvokeContext context,
        CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var finishReason = "stop";
        var blocks = new Dictionary<int, BlockState>();
        var sawUsage = false;
        long storedBytes = 0;
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (!line.StartsWith("event:", StringComparison.Ordinal))
            {
                continue;
            }

            var eventName = line["event:".Length..].Trim();
            string? data = null;
            while (true)
            {
                var next = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (next is null || next.Length == 0)
                {
                    break;
                }

                if (next.StartsWith("data:", StringComparison.Ordinal))
                {
                    data = next["data:".Length..].Trim();
                }
            }

            if (data is null)
            {
                continue;
            }

            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            switch (eventName)
            {
                case "message_start":
                    if (root.TryGetProperty("message", out var started)
                        && started.TryGetProperty("usage", out var startUsage))
                    {
                        sawUsage |= await TryWriteUsageAsync(invocation, startUsage, ct).ConfigureAwait(false);
                    }

                    break;
                case "content_block_start":
                    if (root.TryGetProperty("index", out var startIndex) && startIndex.TryGetInt32(out var index))
                    {
                        JsonElement rawBlock = default;
                        if (root.TryGetProperty("content_block", out var contentBlock))
                        {
                            rawBlock = contentBlock.Clone();
                        }

                        blocks[index] = new BlockState(
                            GetString(root, "content_block", "type") ?? string.Empty,
                            GetString(root, "content_block", "id") ?? string.Empty,
                            GetString(root, "content_block", "name") ?? string.Empty,
                            rawBlock);
                    }

                    break;
                case "content_block_delta":
                    if (root.TryGetProperty("index", out var deltaIndex) && deltaIndex.TryGetInt32(out var blockIndex))
                    {
                        if (!blocks.TryGetValue(blockIndex, out var block))
                        {
                            var implicitType = root.TryGetProperty("delta", out var implicitDelta)
                                && GetString(implicitDelta, "type") == "thinking_delta"
                                    ? "thinking"
                                    : "text";
                            block = blocks[blockIndex] = new BlockState(implicitType, string.Empty, string.Empty, default);
                        }

                        await WriteDeltaAsync(invocation, block, root, ct).ConfigureAwait(false);
                    }

                    break;
                case "content_block_stop":
                    if (root.TryGetProperty("index", out var stopIndex) && stopIndex.TryGetInt32(out var stoppedIndex)
                        && blocks.Remove(stoppedIndex, out var stopped))
                    {
                        if (IsServerToolBlock(stopped.Type))
                        {
                            continue;
                        }

                        if (IsFileResultBlock(stopped.Type))
                        {
                            storedBytes += await StoreFileResultsAsync(
                                    invocation, _httpClient, response, stopped.RawBlock, context.MaximumBufferedBlobBytes - storedBytes, ct)
                                .ConfigureAwait(false);
                            continue;
                        }

                        await FinishBlockAsync(invocation, stopped, context, ct).ConfigureAwait(false);
                    }

                    break;
                case "message_delta":
                    if (root.TryGetProperty("delta", out var delta))
                    {
                        if (delta.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.String)
                        {
                            finishReason = MapFinishReason(stop.GetString());
                        }

                        if (delta.TryGetProperty("usage", out var usage))
                        {
                            sawUsage |= await TryWriteUsageAsync(invocation, usage, ct).ConfigureAwait(false);
                        }
                    }

                    break;
                case "message_stop":
                    break;
                case "error":
                    throw new InvalidDataException("Anthropic stream reported an error event.");
            }
        }

        if (!sawUsage)
        {
            await invocation.SendEventAsync(
                    EventWriter.UsageUnknown(context.InvocationId, context.Generation),
                    ct)
                .ConfigureAwait(false);
        }

        return finishReason;
    }

    private static async Task WriteDeltaAsync(
        WorkerInvocation invocation,
        BlockState block,
        JsonElement root,
        CancellationToken ct)
    {
        if (!root.TryGetProperty("delta", out var delta))
        {
            return;
        }

        var deltaType = GetString(delta, "type") ?? string.Empty;
        switch (deltaType)
        {
            case "text_delta":
                await invocation.SendEventAsync(
                        EventWriter.Text(
                            invocation.Context.InvocationId,
                            invocation.Context.Generation,
                            GetString(delta, "text") ?? string.Empty),
                        ct)
                    .ConfigureAwait(false);
                break;
            case "thinking_delta":
                var thinking = GetString(delta, "thinking") ?? string.Empty;
                block.Thinking.Append(thinking);
                if (thinking.Length > 0)
                {
                    await invocation.SendEventAsync(
                            EventWriter.Reasoning(
                                invocation.Context.InvocationId,
                                invocation.Context.Generation,
                                thinking),
                            ct)
                        .ConfigureAwait(false);
                }

                break;
            case "signature_delta":
                block.Signature.Append(GetString(delta, "signature") ?? string.Empty);
                break;
            case "input_json_delta":
                var partial = GetString(delta, "partial_json") ?? string.Empty;
                block.Input.Append(partial);
                await invocation.SendEventAsync(
                        EventWriter.ToolCallDelta(
                            invocation.Context.InvocationId,
                            invocation.Context.Generation,
                            block.Id,
                            block.Name,
                            partial),
                        ct)
                    .ConfigureAwait(false);
                break;
        }
    }

    private static async Task FinishBlockAsync(
        WorkerInvocation invocation,
        BlockState block,
        InvokeContext context,
        CancellationToken ct)
    {
        if (block.Type == "thinking" && block.Signature.Length > 0)
        {
            Signatures[$"{context.ProviderId}\n{block.Thinking}"] = block.Signature.ToString();
        }

        if (block.Type != "tool_use")
        {
            return;
        }

        await invocation.SendEventAsync(
                EventWriter.ToolCallComplete(
                    context.InvocationId,
                    context.Generation,
                    block.Id,
                    ToolNamePolicy.ResolveToolId(context.Tools, block.Name),
                    block.Name,
                    block.Input.Length == 0 ? "{}" : block.Input.ToString()),
                ct)
            .ConfigureAwait(false);
    }

    private static async Task<bool> TryWriteUsageAsync(
        WorkerInvocation invocation,
        JsonElement usage,
        CancellationToken ct)
    {
        var input = usage.TryGetProperty("input_tokens", out var inputTokens) && inputTokens.TryGetInt32(out var inputValue)
            ? inputValue
            : (int?)null;
        var output = usage.TryGetProperty("output_tokens", out var outputTokens) && outputTokens.TryGetInt32(out var outputValue)
            ? outputValue
            : (int?)null;
        if (input is null && output is null)
        {
            return false;
        }

        await invocation.SendEventAsync(
                EventWriter.Usage(
                    invocation.Context.InvocationId,
                    invocation.Context.Generation,
                    input,
                    output),
                ct)
            .ConfigureAwait(false);
        return true;
    }

    private static bool IsServerToolBlock(string type) =>
        type is "server_tool_use" or "web_search_tool_result" or "web_fetch_tool_result";

    private static bool IsFileResultBlock(string type) =>
        type is "container_upload" or "code_execution_tool_result" or "bash_code_execution_tool_result"
            or "text_editor_code_execution_tool_result";

    /// <summary>按内容块顺序下载 Anthropic 服务端工具生成的文件，并作为输出附件写回宿主。</summary>
    private static async Task<long> StoreFileResultsAsync(
        WorkerInvocation invocation,
        HttpClient httpClient,
        HttpResponseMessage response,
        JsonElement block,
        long remainingBytes,
        CancellationToken ct)
    {
        if (block.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        var stored = 0L;
        var baseUri = response.RequestMessage?.RequestUri;
        if (baseUri is null)
        {
            throw new InvalidDataException("Anthropic file download has no request base address.");
        }

        var rootUri = new Uri(baseUri.GetLeftPart(UriPartial.Authority));
        foreach (var fileId in GetFileIds(block))
        {
            var data = await DownloadFileAsync(httpClient, invocation.Context.ApiKey ?? string.Empty, rootUri, fileId, remainingBytes - stored, ct)
                .ConfigureAwait(false);
            stored += data.Data.Length;
            var blobJson = await WorkerBlobWriter.StoreAsync(invocation, data.Data, data.Mime, ct)
                .ConfigureAwait(false);
            await invocation.SendEventAsync(
                    EventWriter.AttachmentCompleted(
                        invocation.Context.InvocationId,
                        invocation.Context.Generation,
                        blobJson,
                        fileName: data.Name),
                    ct)
                .ConfigureAwait(false);
        }

        return stored;
    }

    private static IEnumerable<string> GetFileIds(JsonElement block)
    {
        var type = GetString(block, "type");
        if (type is "container_upload" or "code_execution_output" or "bash_code_execution_output")
        {
            yield return GetString(block, "file_id")
                ?? throw new InvalidDataException("Anthropic file result has no file_id.");
        }
        else if (block.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.Object)
            {
                foreach (var id in GetFileIds(content))
                {
                    yield return id;
                }
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    foreach (var id in GetFileIds(part))
                    {
                        yield return id;
                    }
                }
            }
        }
    }

    private static async Task<ProviderOutputFile> DownloadFileAsync(
        HttpClient httpClient,
        string apiKey,
        Uri baseUri,
        string fileId,
        long remaining,
        CancellationToken ct)
    {
        if (fileId.Length is 0 or > 256
            || fileId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
        {
            throw new InvalidDataException("Invalid Anthropic file identifier.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        using var metadata = await GetFileAsync(httpClient, apiKey, baseUri, $"v1/files/{fileId}", token).ConfigureAwait(false);
        var metadataBytes = await ReadBoundedAsync(metadata.Content, 64 * 1024, null, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(metadataBytes);
        var root = document.RootElement;
        if (GetString(root, "id") != fileId
            || !root.TryGetProperty("downloadable", out var downloadable) || downloadable.ValueKind != JsonValueKind.True)
        {
            throw new InvalidDataException("Anthropic file is not downloadable.");
        }

        var length = root.TryGetProperty("size_bytes", out var size) && size.TryGetInt64(out var sizeValue)
            ? sizeValue
            : throw new InvalidDataException("Anthropic file metadata has no size_bytes.");
        if (length < 0 || length > remaining)
        {
            throw new InvalidDataException("Anthropic generated files exceed the invocation quota.");
        }

        var mime = GetString(root, "mime_type");
        if (string.IsNullOrWhiteSpace(mime) || mime.Length > 128
            || !MediaTypeHeaderValue.TryParse(mime, out var parsed)
            || parsed.Parameters.Count != 0)
        {
            throw new InvalidDataException("Invalid Anthropic file MIME type.");
        }

        using var content = await GetFileAsync(httpClient, apiKey, baseUri, $"v1/files/{fileId}/content", token).ConfigureAwait(false);
        var responseMime = content.Content.Headers.ContentType?.MediaType;
        if (responseMime is not null && responseMime != "application/octet-stream"
            && !responseMime.Equals(mime, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Anthropic file MIME type mismatch.");
        }

        var bytes = await ReadBoundedAsync(content.Content, remaining, length, token).ConfigureAwait(false);
        return new ProviderOutputFile(bytes, mime, GetString(root, "filename"));
    }

    private static async Task<HttpResponseMessage> GetFileAsync(
        HttpClient httpClient,
        string apiKey,
        Uri baseUri,
        string path,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, path));
        request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        request.Headers.TryAddWithoutValidation("anthropic-beta", "files-api-2025-04-14");
        var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new InvalidDataException("Anthropic file request failed.");
        }

        return response;
    }

    /// <summary>读取有限长度的响应体；声明长度或实际长度超出限额即失败。</summary>
    private static async Task<byte[]> ReadBoundedAsync(
        HttpContent content,
        long limit,
        long? expected,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } declared && (declared > limit || expected is { } size && declared != size))
        {
            throw new InvalidDataException("Anthropic file length exceeds quota or metadata length.");
        }

        await using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var target = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (count > limit - target.Length || expected is { } length && count > length - target.Length)
            {
                throw new InvalidDataException("Anthropic file length exceeds quota or metadata length.");
            }

            await target.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
        }

        if (expected is { } actual && target.Length != actual)
        {
            throw new InvalidDataException("Anthropic file length mismatch.");
        }

        return target.ToArray();
    }

    private async Task<string> ReadNonStreamingAsync(
        WorkerInvocation invocation,
        HttpResponseMessage response,
        InvokeContext context,
        CancellationToken ct)
    {
        var content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        if (root.TryGetProperty("usage", out var usage))
        {
            await TryWriteUsageAsync(invocation, usage, ct).ConfigureAwait(false);
        }

        if (root.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            long storedBytes = 0;
            foreach (var block in blocks.EnumerateArray())
            {
                switch (GetString(block, "type"))
                {
                    case "text":
                        await invocation.SendEventAsync(
                                EventWriter.Text(
                                    context.InvocationId,
                                    context.Generation,
                                    GetString(block, "text") ?? string.Empty),
                                ct)
                            .ConfigureAwait(false);
                        break;
                    case "thinking":
                        var thinking = GetString(block, "thinking") ?? string.Empty;
                        if (thinking.Length > 0)
                        {
                            await invocation.SendEventAsync(
                                    EventWriter.Reasoning(context.InvocationId, context.Generation, thinking),
                                    ct)
                                .ConfigureAwait(false);
                        }

                        var signature = GetString(block, "signature");
                        if (!string.IsNullOrEmpty(signature))
                        {
                            Signatures[$"{context.ProviderId}\n{thinking}"] = signature;
                        }

                        break;
                    case "tool_use":
                        var name = GetString(block, "name") ?? string.Empty;
                        var input = block.TryGetProperty("input", out var inputElement) ? inputElement.GetRawText() : "{}";
                        await invocation.SendEventAsync(
                                EventWriter.ToolCallComplete(
                                    context.InvocationId,
                                    context.Generation,
                                    GetString(block, "id") ?? string.Empty,
                                    ToolNamePolicy.ResolveToolId(context.Tools, name),
                                    name,
                                    input),
                                ct)
                            .ConfigureAwait(false);
                        break;
                    case "container_upload":
                    case "code_execution_tool_result":
                    case "bash_code_execution_tool_result":
                    case "text_editor_code_execution_tool_result":
                        storedBytes += await StoreFileResultsAsync(
                                invocation, _httpClient, response, block, context.MaximumBufferedBlobBytes - storedBytes, ct)
                            .ConfigureAwait(false);
                        break;
                }
            }
        }

        return MapFinishReason(GetString(root, "stop_reason"));
    }

    /// <summary>把 Anthropic stop_reason 映射为宿主识别的 finishReason。</summary>
    private static string MapFinishReason(string? stopReason) => stopReason switch
    {
        "tool_use" => "tool_calls",
        "max_tokens" => "length",
        "end_turn" or "stop_sequence" or "refusal" => "stop",
        _ => "stop"
    };

    private static string? GetString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? GetString(JsonElement element, string objectName, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(objectName, out var child)
        ? GetString(child, propertyName)
        : null;

    private static async Task SendFailureAsync(
        WorkerInvocation invocation,
        string code,
        string message,
        bool retryable)
    {
        if (invocation.TerminalSent)
        {
            return;
        }

        await invocation.SendTerminalAsync(
                EventWriter.FailedWithMessage(
                    invocation.Context.InvocationId,
                    invocation.Context.Generation,
                    code,
                    message,
                    retryable,
                    code == "AuthenticationFailed" ? "authentication" : "provider"),
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed class BlockState(string type, string id, string name, JsonElement rawBlock)
    {
        public string Type { get; } = type;

        public string Id { get; } = id;

        public string Name { get; } = name;

        public StringBuilder Thinking { get; } = new();

        public StringBuilder Signature { get; } = new();

        public StringBuilder Input { get; } = new();

        public JsonElement RawBlock { get; } = rawBlock;
    }

    private sealed record ProviderOutputFile(byte[] Data, string Mime, string? Name);
}
