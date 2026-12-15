using System.Net;
using System.Net.Http.Headers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 负责 OpenAI Responses API 的 HTTP 调用、SSE/非流式响应搬运与错误归一。
/// HTTP 超时交给调用方取消令牌控制，以支持长时间任务。
/// </summary>
internal sealed class ResponsesClient : IDisposable
{
    private const string DefaultUserAgent = "Madorin-AI-Runtime/1.0";
    private readonly HttpClient _httpClient;

    public ResponsesClient()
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
        ResponsesProfile profile,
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

        var (endpoint, endpointError) = BuildEndpoint(baseUrl, profile);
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
                ? await ReadStreamAsync(invocation, profile, response, ct).ConfigureAwait(false)
                : await ReadNonStreamingAsync(invocation, profile, response, ct).ConfigureAwait(false);
            await invocation.SendTerminalAsync(
                    EventWriter.Completed(context.InvocationId, context.Generation, finishReason),
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ResponsesStreamFailureException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                await SendFailureAsync(invocation, ex.Code, ex.Message, ex.Retryable, ex.Category)
                    .ConfigureAwait(false);
            }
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
        ResponsesProfile profile,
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
        ResponsesProfile profile)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(baseUri.Query)
            || !string.IsNullOrEmpty(baseUri.Fragment))
        {
            return (null, $"{profile.DisplayName} base URL is invalid.");
        }

        var builder = new UriBuilder(baseUri)
        {
            Query = string.Empty,
            Fragment = string.Empty,
            Path = baseUri.AbsolutePath.TrimEnd('/') + "/responses"
        };
        return (builder.Uri, null);
    }

    private static void ApplyAuthentication(
        HttpRequestMessage request,
        InvokeContext context,
        ResponsesProfile profile)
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

    private static async Task SendFailureAsync(
        WorkerInvocation invocation,
        string code,
        string message,
        bool retryable,
        string category = "provider")
    {
        var context = invocation.Context;
        await invocation.SendTerminalAsync(
                EventWriter.FailedWithMessage(
                    context.InvocationId,
                    context.Generation,
                    code,
                    message,
                    retryable,
                    category),
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static async Task<string> ReadStreamAsync(
        WorkerInvocation invocation,
        ResponsesProfile profile,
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
        var projection = new ResponseProjection(invocation, profile);
        var sawTerminal = false;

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

            var payload = line[5..].Trim();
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
                throw new JsonException("Responses stream event must be an object.");
            }

            var eventType = GetString(root, "type");
            if (string.IsNullOrEmpty(eventType))
            {
                throw new JsonException("Responses stream event is missing a type.");
            }

            if (await projection.ProcessEventAsync(eventType, root, ct).ConfigureAwait(false))
            {
                sawTerminal = true;
                break;
            }
        }

        if (sawTerminal)
        {
            await projection.FinalizeToolCallsAsync(ct).ConfigureAwait(false);
            await projection.SendUsageAsync(ct).ConfigureAwait(false);
            return projection.ResolveFinishReason();
        }

        if (!projection.HasUpdates)
        {
            throw new ResponsesStreamFailureException(
                "ProviderProtocolError",
                $"{profile.DisplayName} stream ended before a terminal event.",
                retryable: false);
        }

        await projection.FinalizeToolCallsAsync(ct).ConfigureAwait(false);
        await invocation.SendEventAsync(
                EventWriter.ProjectionAdjusted(
                    context.InvocationId,
                    context.Generation,
                    "stream_ended_without_finish_reason",
                    "openai",
                    "finish_reason"),
                ct)
            .ConfigureAwait(false);
        await projection.SendUsageAsync(ct).ConfigureAwait(false);
        return "stop";
    }

    private static async Task<string> ReadNonStreamingAsync(
        WorkerInvocation invocation,
        ResponsesProfile profile,
        HttpResponseMessage response,
        CancellationToken ct)
    {
        var context = invocation.Context;
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Responses response must be an object.");
        }

        if (!root.TryGetProperty("status", out var statusElement)
            && root.TryGetProperty("error", out var errorElement)
            && errorElement.ValueKind == JsonValueKind.Object)
        {
            throw CreateStreamFailure(root, profile);
        }

        var projection = new ResponseProjection(invocation, profile);
        await projection.ProcessResponseObjectAsync(root, ct).ConfigureAwait(false);
        await projection.FinalizeToolCallsAsync(ct).ConfigureAwait(false);
        await projection.SendUsageAsync(ct).ConfigureAwait(false);
        return projection.ResolveFinishReason();
    }

    private static ResponsesStreamFailureException CreateStreamFailure(
        JsonElement owner,
        ResponsesProfile profile)
    {
        var error = owner;
        if (owner.ValueKind == JsonValueKind.Object)
        {
            if (owner.TryGetProperty("response", out var responseElement)
                && responseElement.ValueKind == JsonValueKind.Object
                && responseElement.TryGetProperty("error", out var responseError)
                && responseError.ValueKind == JsonValueKind.Object)
            {
                error = responseError;
            }
            else if (owner.TryGetProperty("error", out var directError)
                && directError.ValueKind == JsonValueKind.Object)
            {
                error = directError;
            }
        }

        var code = error.ValueKind == JsonValueKind.Object
            ? GetString(error, "code") ?? GetString(error, "type") ?? string.Empty
            : string.Empty;
        if (code.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
            || code.Contains("too_many_requests", StringComparison.OrdinalIgnoreCase))
        {
            return new ResponsesStreamFailureException(
                "ProviderRateLimited",
                $"{profile.DisplayName} rate limit exceeded.",
                retryable: true,
                category: "rate_limit");
        }

        if (code.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase))
        {
            return new ResponsesStreamFailureException(
                "ProviderRequestFailed",
                $"{profile.DisplayName} quota is insufficient.",
                retryable: false);
        }

        if (code.Contains("invalid_api_key", StringComparison.OrdinalIgnoreCase)
            || code.Contains("authentication", StringComparison.OrdinalIgnoreCase)
            || code.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return new ResponsesStreamFailureException(
                "AuthenticationFailed",
                $"{profile.DisplayName} authentication failed.",
                retryable: false,
                category: "authentication");
        }

        if (code.Contains("server_error", StringComparison.OrdinalIgnoreCase)
            || code.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
        {
            return new ResponsesStreamFailureException(
                "ProviderRequestFailed",
                $"{profile.DisplayName} service is temporarily unavailable.",
                retryable: true);
        }

        return new ResponsesStreamFailureException(
            "ProviderRequestFailed",
            $"{profile.DisplayName} response failed.",
            retryable: false);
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

    private static bool TryGetInt32(JsonElement element, string propertyName, out int value)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryGetTokenCount(JsonElement element, string propertyName, out int value)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.Number)
        {
            if (property.TryGetInt32(out value))
            {
                return true;
            }

            if (property.TryGetInt64(out var wide))
            {
                value = (int)Math.Clamp(wide, 0, int.MaxValue);
                return true;
            }
        }

        value = 0;
        return false;
    }

    private sealed class ResponseProjection
    {
        private readonly WorkerInvocation _invocation;
        private readonly ResponsesProfile _profile;
        private readonly InvokeContext _context;
        private readonly List<ToolCallState> _toolCalls = [];
        private readonly Dictionary<string, ToolCallState> _toolCallsByKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, StringBuilder> _emittedTextByItem = new(StringComparer.Ordinal);
        private readonly Dictionary<string, StringBuilder> _emittedReasoningByItem = new(StringComparer.Ordinal);
        private readonly HashSet<string> _processedImageItems = new(StringComparer.Ordinal);
        private readonly StringBuilder _reasoningSegment = new();
        private long _storedBytes;
        private bool _hasUpdates;
        private bool _hasUsage;
        private bool _hasToolCalls;
        private int? _inputTokens;
        private int? _outputTokens;
        private string? _incompleteReason;

        public ResponseProjection(WorkerInvocation invocation, ResponsesProfile profile)
        {
            _invocation = invocation;
            _profile = profile;
            _context = invocation.Context;
        }

        public bool HasUpdates => _hasUpdates;

        public async Task<bool> ProcessEventAsync(
            string eventType,
            JsonElement root,
            CancellationToken ct)
        {
            switch (eventType)
            {
                case "response.output_text.delta":
                {
                    var delta = GetString(root, "delta");
                    if (!string.IsNullOrEmpty(delta))
                    {
                        RecordTextDelta(root, delta);
                        await SendTextAsync(delta, ct).ConfigureAwait(false);
                    }

                    return false;
                }
                case "response.output_text.done":
                {
                    var text = GetString(root, "text");
                    if (!string.IsNullOrEmpty(text))
                    {
                        await AppendMissingTextAsync(
                                ItemIdKey(root),
                                IndexKey(root),
                                text,
                                ct)
                            .ConfigureAwait(false);
                    }

                    return false;
                }
                case "response.reasoning_summary_text.delta":
                case "response.reasoning_text.delta":
                {
                    var delta = GetString(root, "delta");
                    if (!string.IsNullOrEmpty(delta))
                    {
                        RecordReasoningDelta(root, delta);
                        await SendReasoningAsync(delta, ct).ConfigureAwait(false);
                    }

                    return false;
                }
                case "response.reasoning_summary_text.done":
                case "response.reasoning_text.done":
                {
                    var text = GetString(root, "text");
                    if (!string.IsNullOrEmpty(text))
                    {
                        await AppendMissingReasoningAsync(
                                ItemIdKey(root),
                                IndexKey(root),
                                text,
                                ct)
                            .ConfigureAwait(false);
                    }

                    return false;
                }
                case "response.output_item.added":
                {
                    if (root.TryGetProperty("item", out var item)
                        && item.ValueKind == JsonValueKind.Object)
                    {
                        await RegisterItemAsync(root, item, ct).ConfigureAwait(false);
                    }

                    return false;
                }
                case "response.function_call_arguments.delta":
                {
                    var delta = GetString(root, "delta") ?? string.Empty;
                    if (delta.Length > 0)
                    {
                        var state = ResolveToolCall(root);
                        _ = state.Arguments.Append(delta);
                        _hasToolCalls = true;
                        _hasUpdates = true;
                        if (state.CallId.Length > 0 && state.Name.Length > 0)
                        {
                            await EmitPendingToolArgumentsAsync(state, ct).ConfigureAwait(false);
                        }
                    }

                    return false;
                }
                case "response.function_call_arguments.done":
                {
                    var arguments = GetString(root, "arguments");
                    if (arguments is not null)
                    {
                        var state = ResolveToolCall(root);
                        if (!state.EmittedDelta)
                        {
                            state.FinalArguments = arguments;
                        }

                        _hasToolCalls = true;
                        _hasUpdates = true;
                    }

                    return false;
                }
                case "response.output_item.done":
                {
                    if (root.TryGetProperty("item", out var item)
                        && item.ValueKind == JsonValueKind.Object)
                    {
                        var outputIndex = TryGetInt32(root, "output_index", out var index)
                            ? index
                            : (int?)null;
                        await ProcessItemAsync(item, outputIndex, ct).ConfigureAwait(false);
                    }

                    return false;
                }
                case "response.completed":
                case "response.incomplete":
                {
                    if (root.TryGetProperty("response", out var responseElement)
                        && responseElement.ValueKind == JsonValueKind.Object)
                    {
                        await ProcessResponseObjectAsync(responseElement, ct).ConfigureAwait(false);
                    }

                    _hasUpdates = true;
                    return true;
                }
                case "response.failed":
                case "error":
                    throw CreateStreamFailure(root, _profile);
                default:
                    return false;
            }
        }

        public async Task ProcessResponseObjectAsync(
            JsonElement response,
            CancellationToken ct)
        {
            var status = GetString(response, "status");
            if (string.Equals(status, "failed", StringComparison.Ordinal))
            {
                throw CreateStreamFailure(response, _profile);
            }

            if (response.TryGetProperty("output", out var output)
                && output.ValueKind == JsonValueKind.Array)
            {
                for (var index = 0; index < output.GetArrayLength(); index++)
                {
                    var item = output[index];
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        await ProcessItemAsync(item, index, ct).ConfigureAwait(false);
                    }
                }
            }

            if (response.TryGetProperty("incomplete_details", out var details)
                && details.ValueKind == JsonValueKind.Object)
            {
                _incompleteReason = GetString(details, "reason");
            }

            if (response.TryGetProperty("usage", out var usage)
                && usage.ValueKind == JsonValueKind.Object)
            {
                SetUsage(usage);
            }
        }

        public async Task FinalizeToolCallsAsync(CancellationToken ct)
        {
            foreach (var state in _toolCalls)
            {
                await FinalizeToolCallAsync(state, ct).ConfigureAwait(false);
            }
        }

        public async Task SendUsageAsync(CancellationToken ct)
        {
            var frame = _hasUsage
                ? EventWriter.Usage(
                    _context.InvocationId,
                    _context.Generation,
                    _inputTokens,
                    _outputTokens)
                : EventWriter.UsageUnknown(
                    _context.InvocationId,
                    _context.Generation);
            await _invocation.SendEventAsync(frame, ct).ConfigureAwait(false);
        }

        public string ResolveFinishReason()
        {
            if (string.Equals(_incompleteReason, "max_output_tokens", StringComparison.Ordinal))
            {
                return "length";
            }

            if (string.Equals(_incompleteReason, "content_filter", StringComparison.Ordinal))
            {
                return "content_filter";
            }

            return _hasToolCalls ? "tool_calls" : "stop";
        }

        private async Task ProcessItemAsync(
            JsonElement item,
            int? outputIndex,
            CancellationToken ct)
        {
            var id = GetString(item, "id");
            var idKey = string.IsNullOrEmpty(id) ? null : "id:" + id;
            var indexKey = outputIndex is int index
                ? "idx:" + index.ToString(CultureInfo.InvariantCulture)
                : null;
            var type = GetString(item, "type");
            switch (type)
            {
                case "message":
                {
                    var text = ExtractMessageText(item);
                    if (text.Length > 0)
                    {
                        await AppendMissingTextAsync(idKey, indexKey, text, ct).ConfigureAwait(false);
                    }

                    break;
                }
                case "reasoning":
                    await ProcessReasoningItemAsync(item, idKey, indexKey, ct).ConfigureAwait(false);
                    break;
                case "function_call":
                {
                    var state = GetOrCreateToolCall(idKey, indexKey);
                    UpdateToolCallMetadata(state, item);
                    var arguments = GetString(item, "arguments");
                    if (arguments is not null && !state.EmittedDelta)
                    {
                        state.FinalArguments = arguments;
                    }

                    _hasToolCalls = true;
                    await FinalizeToolCallAsync(state, ct).ConfigureAwait(false);
                    break;
                }
                case "image_generation_call":
                    await StoreImageAsync(item, idKey, indexKey, ct).ConfigureAwait(false);
                    break;
                default:
                    break;
            }

            _hasUpdates = true;
        }

        private async Task ProcessReasoningItemAsync(
            JsonElement item,
            string? idKey,
            string? indexKey,
            CancellationToken ct)
        {
            var text = ExtractReasoningText(item);
            if (text.Length > 0)
            {
                await AppendMissingReasoningAsync(idKey, indexKey, text, ct).ConfigureAwait(false);
            }

            var encryptedContent = GetString(item, "encrypted_content");
            if (string.IsNullOrEmpty(encryptedContent))
            {
                return;
            }

            var bufferedSegment = FindBuffer(_emittedReasoningByItem, idKey, indexKey)?.ToString();
            var segmentText = string.IsNullOrEmpty(bufferedSegment)
                ? _reasoningSegment.ToString()
                : bufferedSegment;
            if (segmentText.Length > 0)
            {
                ResponsesReasoningStore.Store(_context.ProviderId, segmentText, encryptedContent);
            }
        }

        private async Task StoreImageAsync(
            JsonElement item,
            string? idKey,
            string? indexKey,
            CancellationToken ct)
        {
            var status = GetString(item, "status");
            if (!string.IsNullOrEmpty(status)
                && !string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var encoded = GetString(item, "result");
            if (string.IsNullOrEmpty(encoded))
            {
                return;
            }

            if ((idKey is not null && _processedImageItems.Contains(idKey))
                || (indexKey is not null && _processedImageItems.Contains(indexKey)))
            {
                return;
            }

            var remainingBytes = _context.MaximumBufferedBlobBytes - _storedBytes;
            if (EstimateDecodedBase64Length(encoded) > remainingBytes)
            {
                throw new InvalidDataException("Provider output exceeds the invocation quota.");
            }

            var bytes = Convert.FromBase64String(encoded);
            if (bytes.LongLength > remainingBytes)
            {
                throw new InvalidDataException("Provider output exceeds the invocation quota.");
            }

            if (idKey is not null)
            {
                _ = _processedImageItems.Add(idKey);
            }

            if (indexKey is not null)
            {
                _ = _processedImageItems.Add(indexKey);
            }

            var contentType = DetectImageContentType(bytes);
            var blobJson = await WorkerBlobWriter.StoreAsync(_invocation, bytes, contentType, ct)
                .ConfigureAwait(false);
            _storedBytes += bytes.LongLength;
            _ = _reasoningSegment.Clear();
            _hasUpdates = true;
            await _invocation.SendEventAsync(
                    EventWriter.AttachmentCompleted(
                        _context.InvocationId,
                        _context.Generation,
                        blobJson,
                        fileName: null),
                    ct)
                .ConfigureAwait(false);
        }

        private async Task RegisterItemAsync(
            JsonElement root,
            JsonElement item,
            CancellationToken ct)
        {
            var outputIndex = TryGetInt32(root, "output_index", out var index)
                ? index
                : (int?)null;
            var id = GetString(item, "id");
            var idKey = string.IsNullOrEmpty(id) ? null : "id:" + id;
            var indexKey = outputIndex is int value
                ? "idx:" + value.ToString(CultureInfo.InvariantCulture)
                : null;
            var type = GetString(item, "type");
            if (string.Equals(type, "function_call", StringComparison.Ordinal))
            {
                var state = GetOrCreateToolCall(idKey, indexKey);
                UpdateToolCallMetadata(state, item);
                var arguments = GetString(item, "arguments");
                if (!string.IsNullOrEmpty(arguments) && !state.EmittedDelta)
                {
                    state.FinalArguments = arguments;
                }

                _hasToolCalls = true;
                if (state.Arguments.Length > 0)
                {
                    await EmitPendingToolArgumentsAsync(state, ct).ConfigureAwait(false);
                }
            }

            _hasUpdates = true;
        }

        private ToolCallState ResolveToolCall(JsonElement root) =>
            GetOrCreateToolCall(ItemIdKey(root), IndexKey(root));

        private ToolCallState GetOrCreateToolCall(string? idKey, string? indexKey)
        {
            ToolCallState? state = null;
            if (idKey is not null)
            {
                _ = _toolCallsByKey.TryGetValue(idKey, out state);
            }

            if (state is null && indexKey is not null)
            {
                _ = _toolCallsByKey.TryGetValue(indexKey, out state);
            }

            if (state is null)
            {
                state = new ToolCallState();
                _toolCalls.Add(state);
            }

            if (idKey is not null)
            {
                _toolCallsByKey[idKey] = state;
            }

            if (indexKey is not null)
            {
                _toolCallsByKey[indexKey] = state;
            }

            return state;
        }

        private static void UpdateToolCallMetadata(ToolCallState state, JsonElement item)
        {
            var callId = GetString(item, "call_id");
            if (string.IsNullOrEmpty(callId))
            {
                callId = GetString(item, "id");
            }

            if (!string.IsNullOrEmpty(callId))
            {
                state.CallId = callId;
            }

            var name = GetString(item, "name");
            if (!string.IsNullOrEmpty(name))
            {
                state.Name = name;
            }
        }

        private async Task FinalizeToolCallAsync(ToolCallState state, CancellationToken ct)
        {
            if (state.Completed)
            {
                return;
            }

            if (state.EmittedDelta)
            {
                await EmitPendingToolArgumentsAsync(state, ct).ConfigureAwait(false);
            }

            if (!state.EmittedDelta)
            {
                var arguments = state.Arguments.Length > 0
                    ? state.Arguments.ToString()
                    : state.FinalArguments ?? string.Empty;
                if (arguments.Length == 0)
                {
                    arguments = "{}";
                }

                await _invocation.SendEventAsync(
                        EventWriter.ToolCallDelta(
                            _context.InvocationId,
                            _context.Generation,
                            state.CallId,
                            state.Name,
                            arguments),
                        ct)
                    .ConfigureAwait(false);
                state.EmittedDelta = true;
                state.EmittedLength = state.Arguments.Length;
            }

            var finalArguments = state.Arguments.Length > 0
                ? state.Arguments.ToString()
                : state.FinalArguments;
            if (string.IsNullOrEmpty(finalArguments))
            {
                finalArguments = "{}";
            }

            await _invocation.SendEventAsync(
                    EventWriter.ToolCallComplete(
                        _context.InvocationId,
                        _context.Generation,
                        state.CallId,
                        ToolNamePolicy.ResolveToolId(_context.Tools, state.Name),
                        state.Name,
                        finalArguments),
                    ct)
                .ConfigureAwait(false);
            state.Completed = true;
            _ = _reasoningSegment.Clear();
            _hasToolCalls = true;
            _hasUpdates = true;
        }

        private async Task EmitPendingToolArgumentsAsync(
            ToolCallState state,
            CancellationToken ct)
        {
            if (state.EmittedLength >= state.Arguments.Length
                || state.CallId.Length == 0
                || state.Name.Length == 0)
            {
                return;
            }

            var pending = state.Arguments.ToString(
                state.EmittedLength,
                state.Arguments.Length - state.EmittedLength);
            state.EmittedLength = state.Arguments.Length;
            state.EmittedDelta = true;
            await _invocation.SendEventAsync(
                    EventWriter.ToolCallDelta(
                        _context.InvocationId,
                        _context.Generation,
                        state.CallId,
                        state.Name,
                        pending),
                    ct)
                .ConfigureAwait(false);
        }

        private void RecordTextDelta(JsonElement root, string delta)
        {
            var buffer = GetOrCreateBuffer(_emittedTextByItem, ItemIdKey(root), IndexKey(root));
            _ = buffer.Append(delta);
            _ = _reasoningSegment.Clear();
            _hasUpdates = true;
        }

        private void RecordReasoningDelta(JsonElement root, string delta)
        {
            var buffer = GetOrCreateBuffer(
                _emittedReasoningByItem,
                ItemIdKey(root),
                IndexKey(root));
            _ = buffer.Append(delta);
            _ = _reasoningSegment.Append(delta);
            _hasUpdates = true;
        }

        private async Task AppendMissingTextAsync(
            string? idKey,
            string? indexKey,
            string fullText,
            CancellationToken ct)
        {
            var buffer = FindBuffer(_emittedTextByItem, idKey, indexKey);
            var emitted = buffer?.ToString() ?? string.Empty;
            var missing = ComputeMissing(emitted, fullText);
            if (missing.Length == 0)
            {
                return;
            }

            buffer ??= GetOrCreateBuffer(_emittedTextByItem, idKey, indexKey);
            _ = buffer.Append(missing);
            _ = _reasoningSegment.Clear();
            _hasUpdates = true;
            await SendTextAsync(missing, ct).ConfigureAwait(false);
        }

        private async Task AppendMissingReasoningAsync(
            string? idKey,
            string? indexKey,
            string fullText,
            CancellationToken ct)
        {
            var buffer = FindBuffer(_emittedReasoningByItem, idKey, indexKey);
            var emitted = buffer?.ToString() ?? string.Empty;
            var missing = ComputeMissing(emitted, fullText);
            if (missing.Length == 0)
            {
                return;
            }

            buffer ??= GetOrCreateBuffer(_emittedReasoningByItem, idKey, indexKey);
            _ = buffer.Append(missing);
            _ = _reasoningSegment.Append(missing);
            _hasUpdates = true;
            await SendReasoningAsync(missing, ct).ConfigureAwait(false);
        }

        private Task SendTextAsync(string delta, CancellationToken ct) =>
            _invocation.SendEventAsync(
                EventWriter.Text(_context.InvocationId, _context.Generation, delta),
                ct);

        private Task SendReasoningAsync(string delta, CancellationToken ct) =>
            _invocation.SendEventAsync(
                EventWriter.Reasoning(_context.InvocationId, _context.Generation, delta),
                ct);

        private void SetUsage(JsonElement usage)
        {
            var hasInput = TryGetTokenCount(usage, "input_tokens", out var input);
            var hasOutput = TryGetTokenCount(usage, "output_tokens", out var output);
            if (!hasInput && !hasOutput)
            {
                return;
            }

            _hasUsage = true;
            _inputTokens = hasInput ? input : null;
            _outputTokens = hasOutput ? output : null;
        }

        private static StringBuilder? FindBuffer(
            Dictionary<string, StringBuilder> map,
            string? idKey,
            string? indexKey)
        {
            if (idKey is not null && map.TryGetValue(idKey, out var byId))
            {
                return byId;
            }

            if (indexKey is not null && map.TryGetValue(indexKey, out var byIndex))
            {
                return byIndex;
            }

            return null;
        }

        private static StringBuilder GetOrCreateBuffer(
            Dictionary<string, StringBuilder> map,
            string? idKey,
            string? indexKey)
        {
            var existing = FindBuffer(map, idKey, indexKey);
            if (existing is not null)
            {
                if (idKey is not null && !map.TryGetValue(idKey, out _))
                {
                    map[idKey] = existing;
                }

                if (indexKey is not null && !map.TryGetValue(indexKey, out _))
                {
                    map[indexKey] = existing;
                }

                return existing;
            }

            var key = idKey ?? indexKey ?? "id:";
            var buffer = new StringBuilder();
            map[key] = buffer;
            if (idKey is not null)
            {
                map[idKey] = buffer;
            }

            if (indexKey is not null)
            {
                map[indexKey] = buffer;
            }

            return buffer;
        }

        private static string ItemIdKey(JsonElement root)
        {
            var itemId = GetString(root, "item_id");
            return string.IsNullOrEmpty(itemId) ? string.Empty : "id:" + itemId;
        }

        private static string IndexKey(JsonElement root) =>
            TryGetInt32(root, "output_index", out var index)
                ? "idx:" + index.ToString(CultureInfo.InvariantCulture)
                : string.Empty;

        private static string ComputeMissing(string emitted, string fullText)
        {
            if (fullText.Length == 0)
            {
                return string.Empty;
            }

            if (emitted.Length == 0)
            {
                return fullText;
            }

            return fullText.Length > emitted.Length
                && fullText.StartsWith(emitted, StringComparison.Ordinal)
                    ? fullText[emitted.Length..]
                    : string.Empty;
        }

        private static string ExtractMessageText(JsonElement item)
        {
            if (!item.TryGetProperty("content", out var content))
            {
                return string.Empty;
            }

            if (content.ValueKind == JsonValueKind.String)
            {
                return content.GetString() ?? string.Empty;
            }

            if (content.ValueKind != JsonValueKind.Array)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var type = GetString(part, "type");
                if (string.Equals(type, "output_text", StringComparison.Ordinal)
                    || string.Equals(type, "text", StringComparison.Ordinal))
                {
                    _ = builder.Append(GetString(part, "text") ?? string.Empty);
                }
            }

            return builder.ToString();
        }

        private static string ExtractReasoningText(JsonElement item)
        {
            var summary = ExtractTextParts(item, "summary");
            var content = ExtractTextParts(item, "content");
            if (summary.Length == 0)
            {
                return content;
            }

            if (content.Length == 0 || string.Equals(summary, content, StringComparison.Ordinal))
            {
                return summary;
            }

            return summary + content;
        }

        private static string ExtractTextParts(JsonElement item, string propertyName)
        {
            if (!item.TryGetProperty(propertyName, out var parts)
                || parts.ValueKind != JsonValueKind.Array)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object)
                {
                    _ = builder.Append(GetString(part, "text") ?? string.Empty);
                }
            }

            return builder.ToString();
        }

        private static string DetectImageContentType(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length >= 3
                && bytes[0] == 0xFF
                && bytes[1] == 0xD8
                && bytes[2] == 0xFF)
            {
                return "image/jpeg";
            }

            if (bytes.Length >= 12
                && bytes[0] == (byte)'R'
                && bytes[1] == (byte)'I'
                && bytes[2] == (byte)'F'
                && bytes[3] == (byte)'F'
                && bytes[8] == (byte)'W'
                && bytes[9] == (byte)'E'
                && bytes[10] == (byte)'B'
                && bytes[11] == (byte)'P')
            {
                return "image/webp";
            }

            return "image/png";
        }

        private static long EstimateDecodedBase64Length(string encoded)
        {
            long nonWhitespaceLength = 0;
            foreach (var character in encoded)
            {
                if (!char.IsWhiteSpace(character))
                {
                    nonWhitespaceLength++;
                }
            }

            if (nonWhitespaceLength == 0)
            {
                return 0;
            }

            var padding = 0;
            for (var index = encoded.Length - 1; index >= 0 && padding < 2; index--)
            {
                var character = encoded[index];
                if (char.IsWhiteSpace(character))
                {
                    continue;
                }

                if (character != '=')
                {
                    break;
                }

                padding++;
            }

            return ((nonWhitespaceLength + 3) / 4 * 3) - padding;
        }
    }

    private sealed class ToolCallState
    {
        public string CallId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public StringBuilder Arguments { get; } = new();

        public string? FinalArguments { get; set; }

        public bool EmittedDelta { get; set; }

        public int EmittedLength { get; set; }

        public bool Completed { get; set; }
    }

    private sealed class ResponsesStreamFailureException(
        string code,
        string message,
        bool retryable,
        string category = "provider") : Exception(message)
    {
        public string Code { get; } = code;

        public string Category { get; } = category;

        public bool Retryable { get; } = retryable;
    }
}
