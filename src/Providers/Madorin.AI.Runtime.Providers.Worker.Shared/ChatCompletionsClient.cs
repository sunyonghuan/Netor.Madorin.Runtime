using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 只负责 Chat Completions 的 HTTP 调用与响应搬运，不构造领域对象。
/// HTTP 超时交给调用方取消令牌控制，以支持长时间任务。
/// </summary>
internal sealed class ChatCompletionsClient : IDisposable
{
    private const string DefaultUserAgent = "Madorin-AI-Runtime/1.0";
    private readonly HttpClient _httpClient;

    public ChatCompletionsClient()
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

    public async Task InvokeAsync(
        WorkerInvocation invocation,
        ChatCompletionsProfile profile,
        byte[] requestBody,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(requestBody);
        ct.ThrowIfCancellationRequested();

        var context = invocation.Context;
        var baseUrl = string.IsNullOrWhiteSpace(context.BaseUrl)
            ? profile.DefaultBaseUrl
            : context.BaseUrl.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            await SendFailureAsync(
                    invocation,
                    "ProviderRequestFailed",
                    $"{profile.DisplayName} base URL is not configured.",
                    retryable: false)
                .ConfigureAwait(false);
            return;
        }

        if (profile.RequireApiKey && string.IsNullOrWhiteSpace(context.ApiKey))
        {
            await SendFailureAsync(
                    invocation,
                    "AuthenticationFailed",
                    $"{profile.DisplayName} API key is required.",
                    retryable: false)
                .ConfigureAwait(false);
            return;
        }

        var (endpoint, endpointError) = BuildEndpoint(baseUrl, context, profile);
        if (endpoint is null)
        {
            await SendFailureAsync(
                    invocation,
                    "ProviderRequestFailed",
                    endpointError ?? $"{profile.DisplayName} base URL is invalid.",
                    retryable: false)
                .ConfigureAwait(false);
            return;
        }

        var streaming = !context.UseNonStreamingResponse;
        using var request = CreateRequest(context, profile, endpoint, requestBody, streaming);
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
                ? await ReadStreamAsync(invocation, response, ct).ConfigureAwait(false)
                : await ReadNonStreamingAsync(invocation, response, ct).ConfigureAwait(false);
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
            await SendFailureAsync(
                    invocation,
                    "ProviderRequestFailed",
                    $"{profile.DisplayName} request timed out.",
                    retryable: true)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            await SendFailureAsync(
                    invocation,
                    "ProviderRequestFailed",
                    $"{profile.DisplayName} request failed.",
                    retryable: true)
                .ConfigureAwait(false);
        }
        catch (IOException)
        {
            await SendFailureAsync(
                    invocation,
                    "ProviderRequestFailed",
                    $"{profile.DisplayName} response stream ended unexpectedly.",
                    retryable: true)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await SendFailureAsync(
                    invocation,
                    "ProviderProtocolError",
                    $"{profile.DisplayName} returned malformed response data.",
                    retryable: false)
                .ConfigureAwait(false);
        }
        catch (FormatException)
        {
            await SendFailureAsync(
                    invocation,
                    "ProviderProtocolError",
                    $"{profile.DisplayName} returned malformed response data.",
                    retryable: false)
                .ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            await SendFailureAsync(
                    invocation,
                    "ProviderProtocolError",
                    $"{profile.DisplayName} response output could not be stored.",
                    retryable: false)
                .ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            await SendFailureAsync(
                    invocation,
                    "ProviderProtocolError",
                    $"{profile.DisplayName} returned unsupported response content.",
                    retryable: false)
                .ConfigureAwait(false);
        }
    }

    public void Dispose() => _httpClient.Dispose();

    private static HttpRequestMessage CreateRequest(
        InvokeContext context,
        ChatCompletionsProfile profile,
        Uri endpoint,
        byte[] requestBody,
        bool streaming)
    {
        var content = new ByteArrayContent(requestBody);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
        {
            CharSet = "utf-8"
        };
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = content
        };
        if (streaming)
        {
            request.Headers.Accept.ParseAdd("text/event-stream");
        }

        var userAgent = string.IsNullOrWhiteSpace(context.UserAgent)
            ? DefaultUserAgent
            : context.UserAgent.Trim();
        request.Headers.UserAgent.ParseAdd(userAgent);
        ApplyAuthentication(request, context, profile);
        return request;
    }

    private static (Uri? Endpoint, string? Error) BuildEndpoint(
        string baseUrl,
        InvokeContext context,
        ChatCompletionsProfile profile)
    {
        if (profile.EndpointMode != ChatCompletionsEndpointMode.AzureDeployment)
        {
            return Uri.TryCreate(
                baseUrl.TrimEnd('/') + "/chat/completions",
                UriKind.Absolute,
                out var standardEndpoint)
                ? (standardEndpoint, null)
                : (null, $"{profile.DisplayName} base URL is invalid.");
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var resourceEndpoint)
            || resourceEndpoint.Scheme is not ("http" or "https"))
        {
            return (null, $"{profile.DisplayName} base URL is invalid.");
        }

        if (!string.IsNullOrEmpty(resourceEndpoint.Query)
            || !string.IsNullOrEmpty(resourceEndpoint.Fragment))
        {
            return (null, $"{profile.DisplayName} base URL cannot contain a query or fragment.");
        }

        var apiVersion = string.IsNullOrWhiteSpace(context.ApiVersion)
            ? profile.DefaultApiVersion
            : context.ApiVersion.Trim();
        if (apiVersion is null || !IsValidApiVersion(apiVersion))
        {
            return (null, $"{profile.DisplayName} API version is invalid.");
        }

        var builder = new UriBuilder(resourceEndpoint)
        {
            Query = string.Empty,
            Fragment = string.Empty
        };
        var basePath = builder.Path.TrimEnd('/');
        builder.Path =
            $"{basePath}/openai/deployments/{Uri.EscapeDataString(context.ModelId)}/chat/completions";
        builder.Query = "api-version=" + Uri.EscapeDataString(apiVersion);
        return (builder.Uri, null);
    }

    private static bool IsValidApiVersion(string apiVersion) =>
        !string.IsNullOrWhiteSpace(apiVersion)
        && apiVersion.Length <= 128
        && apiVersion.All(static character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '-');

    private static void ApplyAuthentication(
        HttpRequestMessage request,
        InvokeContext context,
        ChatCompletionsProfile profile)
    {
        var apiKey = context.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return;
        }

        var header = "Authorization";
        if (!string.IsNullOrWhiteSpace(context.AuthenticationHeader))
        {
            header = context.AuthenticationHeader.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(profile.DefaultAuthenticationHeader))
        {
            header = profile.DefaultAuthenticationHeader;
        }

        var scheme = string.IsNullOrWhiteSpace(context.AuthenticationScheme)
            ? profile.DefaultAuthenticationScheme
            : context.AuthenticationScheme.Trim();
        if (string.Equals(header, "Authorization", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(scheme ?? "Bearer", apiKey);
            return;
        }

        var value = scheme is null ? apiKey : $"{scheme} {apiKey}";
        request.Headers.TryAddWithoutValidation(header, value);
    }

    private static async Task<string> ReadStreamAsync(
        WorkerInvocation invocation,
        HttpResponseMessage response,
        CancellationToken ct)
    {
        var context = invocation.Context;
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024,
            leaveOpen: true);
        var finishReason = "stop";
        var toolCalls = new SortedDictionary<int, ToolCallAccumulator>();
        using var audio = new MemoryStream();
        long storedBytes = 0;

        async Task FlushAudioAsync()
        {
            if (audio.Length == 0)
            {
                return;
            }

            var bytes = audio.ToArray();
            audio.SetLength(0);
            if (bytes.LongLength > context.MaximumBufferedBlobBytes - storedBytes)
            {
                throw new InvalidDataException("Provider output exceeds the invocation quota.");
            }

            var blobJson = await WorkerBlobWriter.StoreAsync(invocation, bytes, "audio/pcm", ct)
                .ConfigureAwait(false);
            storedBytes += bytes.LongLength;
            await invocation.SendEventAsync(
                    EventWriter.AttachmentCompleted(
                        context.InvocationId,
                        context.Generation,
                        blobJson,
                        fileName: null),
                    ct)
                .ConfigureAwait(false);
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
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
            if (payload.Length == 0)
            {
                continue;
            }

            if (string.Equals(payload, "[DONE]", StringComparison.Ordinal))
            {
                break;
            }

            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Chat Completions response chunk must be an object.");
            }

            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
            {
                foreach (var choice in choices.EnumerateArray())
                {
                    if (choice.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (choice.TryGetProperty("finish_reason", out var reason)
                        && reason.ValueKind == JsonValueKind.String)
                    {
                        finishReason = reason.GetString() ?? finishReason;
                    }

                    if (!choice.TryGetProperty("delta", out var delta)
                        || delta.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    AppendAudio(delta, audio, context.MaximumBufferedBlobBytes - storedBytes);

                    if (TryGetNonEmptyString(delta, "reasoning_content", out var reasoning)
                        || TryGetNonEmptyString(delta, "reasoning", out reasoning))
                    {
                        await FlushAudioAsync().ConfigureAwait(false);
                        await invocation.SendEventAsync(
                                EventWriter.Reasoning(context.InvocationId, context.Generation, reasoning),
                                ct)
                            .ConfigureAwait(false);
                    }

                    if (TryGetNonEmptyString(delta, "content", out var text))
                    {
                        await FlushAudioAsync().ConfigureAwait(false);
                        await invocation.SendEventAsync(
                                EventWriter.Text(context.InvocationId, context.Generation, text),
                                ct)
                            .ConfigureAwait(false);
                    }

                    if (delta.TryGetProperty("tool_calls", out var calls)
                        && calls.ValueKind == JsonValueKind.Array
                        && calls.GetArrayLength() > 0)
                    {
                        await FlushAudioAsync().ConfigureAwait(false);
                        await ReadStreamingToolCallsAsync(invocation, context, calls, toolCalls, ct)
                            .ConfigureAwait(false);
                    }
                }
            }

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                await SendUsageAsync(invocation, usage, ct).ConfigureAwait(false);
            }
        }

        await FlushAudioAsync().ConfigureAwait(false);
        foreach (var accumulator in toolCalls.Values)
        {
            await invocation.SendEventAsync(
                    EventWriter.ToolCallComplete(
                        context.InvocationId,
                        context.Generation,
                        accumulator.CallId,
                        ToolNamePolicy.ResolveToolId(context.Tools, accumulator.Name),
                        accumulator.Name,
                        accumulator.Arguments.Length == 0 ? "{}" : accumulator.Arguments.ToString()),
                    ct)
                .ConfigureAwait(false);
        }

        return finishReason;
    }

    private static async Task<string> ReadNonStreamingAsync(
        WorkerInvocation invocation,
        HttpResponseMessage response,
        CancellationToken ct)
    {
        var context = invocation.Context;
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Chat Completions response must be an object.");
        }

        var finishReason = "stop";
        using var audio = new MemoryStream();
        long storedBytes = 0;

        async Task FlushAudioAsync()
        {
            if (audio.Length == 0)
            {
                return;
            }

            var bytes = audio.ToArray();
            audio.SetLength(0);
            if (bytes.LongLength > context.MaximumBufferedBlobBytes - storedBytes)
            {
                throw new InvalidDataException("Provider output exceeds the invocation quota.");
            }

            var blobJson = await WorkerBlobWriter.StoreAsync(invocation, bytes, "audio/pcm", ct)
                .ConfigureAwait(false);
            storedBytes += bytes.LongLength;
            await invocation.SendEventAsync(
                    EventWriter.AttachmentCompleted(
                        context.InvocationId,
                        context.Generation,
                        blobJson,
                        fileName: null),
                    ct)
                .ConfigureAwait(false);
        }

        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
        {
            foreach (var choice in choices.EnumerateArray())
            {
                if (choice.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (choice.TryGetProperty("finish_reason", out var reason)
                    && reason.ValueKind == JsonValueKind.String)
                {
                    finishReason = reason.GetString() ?? finishReason;
                }

                if (!choice.TryGetProperty("message", out var message)
                    || message.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                AppendAudio(message, audio, context.MaximumBufferedBlobBytes - storedBytes);

                if (TryGetNonEmptyString(message, "reasoning_content", out var reasoning)
                    || TryGetNonEmptyString(message, "reasoning", out reasoning))
                {
                    await FlushAudioAsync().ConfigureAwait(false);
                    await invocation.SendEventAsync(
                            EventWriter.Reasoning(context.InvocationId, context.Generation, reasoning),
                            ct)
                        .ConfigureAwait(false);
                }

                if (TryGetNonEmptyString(message, "content", out var text))
                {
                    await FlushAudioAsync().ConfigureAwait(false);
                    await invocation.SendEventAsync(
                            EventWriter.Text(context.InvocationId, context.Generation, text),
                            ct)
                        .ConfigureAwait(false);
                }

                if (message.TryGetProperty("tool_calls", out var calls)
                    && calls.ValueKind == JsonValueKind.Array
                    && calls.GetArrayLength() > 0)
                {
                    await FlushAudioAsync().ConfigureAwait(false);
                    foreach (var call in calls.EnumerateArray())
                    {
                        if (call.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var callId = GetStringOrEmpty(call, "id");
                        var name = string.Empty;
                        var arguments = "{}";
                        if (call.TryGetProperty("function", out var function)
                            && function.ValueKind == JsonValueKind.Object)
                        {
                            name = GetStringOrEmpty(function, "name");
                            if (function.TryGetProperty("arguments", out var argumentsElement))
                            {
                                arguments = argumentsElement.ValueKind == JsonValueKind.String
                                    ? argumentsElement.GetString() ?? "{}"
                                    : argumentsElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                                        ? argumentsElement.GetRawText()
                                        : "{}";
                            }
                        }

                        await invocation.SendEventAsync(
                                EventWriter.ToolCallComplete(
                                    context.InvocationId,
                                    context.Generation,
                                    callId,
                                    ToolNamePolicy.ResolveToolId(context.Tools, name),
                                    name,
                                    arguments),
                                ct)
                            .ConfigureAwait(false);
                    }
                }
            }
        }

        await FlushAudioAsync().ConfigureAwait(false);
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            await SendUsageAsync(invocation, usage, ct).ConfigureAwait(false);
        }

        return finishReason;
    }

    private static async Task ReadStreamingToolCallsAsync(
        WorkerInvocation invocation,
        InvokeContext context,
        JsonElement calls,
        SortedDictionary<int, ToolCallAccumulator> toolCalls,
        CancellationToken ct)
    {
        foreach (var call in calls.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var index = call.TryGetProperty("index", out var indexElement)
                && indexElement.ValueKind == JsonValueKind.Number
                && indexElement.TryGetInt32(out var parsedIndex)
                    ? parsedIndex
                    : 0;
            if (!toolCalls.TryGetValue(index, out var accumulator))
            {
                accumulator = new ToolCallAccumulator();
                toolCalls.Add(index, accumulator);
            }

            if (TryGetNonEmptyString(call, "id", out var callId))
            {
                accumulator.CallId = callId;
            }

            if (!call.TryGetProperty("function", out var function)
                || function.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (TryGetNonEmptyString(function, "name", out var name))
            {
                accumulator.Name = name;
            }

            if (function.TryGetProperty("arguments", out var arguments)
                && arguments.ValueKind == JsonValueKind.String)
            {
                var deltaText = arguments.GetString() ?? string.Empty;
                accumulator.Arguments.Append(deltaText);
                await invocation.SendEventAsync(
                        EventWriter.ToolCallDelta(
                            context.InvocationId,
                            context.Generation,
                            accumulator.CallId,
                            accumulator.Name,
                            deltaText),
                        ct)
                    .ConfigureAwait(false);
            }
        }
    }

    private static void AppendAudio(
        JsonElement owner,
        MemoryStream audio,
        long remainingQuota)
    {
        if (!owner.TryGetProperty("audio", out var node)
            || node.ValueKind != JsonValueKind.Object
            || !TryGetNonEmptyString(node, "data", out var encoded))
        {
            return;
        }

        var bytes = Convert.FromBase64String(encoded);
        if (bytes.LongLength > remainingQuota - audio.Length)
        {
            throw new InvalidDataException("Provider output exceeds the invocation quota.");
        }

        audio.Write(bytes);
    }

    private static async Task SendUsageAsync(
        WorkerInvocation invocation,
        JsonElement usage,
        CancellationToken ct)
    {
        var context = invocation.Context;
        int? inputTokens = TryGetInt32(usage, "prompt_tokens", out var input) ? input : null;
        int? outputTokens = TryGetInt32(usage, "completion_tokens", out var output) ? output : null;
        await invocation.SendEventAsync(
                EventWriter.Usage(
                    context.InvocationId,
                    context.Generation,
                    inputTokens,
                    outputTokens),
                ct)
            .ConfigureAwait(false);
    }

    private static async Task SendFailureAsync(
        WorkerInvocation invocation,
        string code,
        string message,
        bool retryable)
    {
        var context = invocation.Context;
        await invocation.SendTerminalAsync(
                EventWriter.FailedWithMessage(
                    context.InvocationId,
                    context.Generation,
                    code,
                    message,
                    retryable),
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static bool TryGetNonEmptyString(JsonElement element, string name, out string value)
    {
        if (element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString() ?? string.Empty;
            return value.Length > 0;
        }

        value = string.Empty;
        return false;
    }

    private static string GetStringOrEmpty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    private static bool TryGetInt32(JsonElement element, string name, out int value)
    {
        if (element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private sealed class ToolCallAccumulator
    {
        public string CallId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public StringBuilder Arguments { get; } = new();
    }
}
