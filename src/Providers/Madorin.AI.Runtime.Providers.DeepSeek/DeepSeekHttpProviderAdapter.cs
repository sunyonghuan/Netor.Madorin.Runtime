using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Contracts.Serialization;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Providers.DeepSeek.Models;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Providers.DeepSeek;

/// <summary>
/// 不依赖 Microsoft.Extensions.AI 和 OpenAI SDK 的 DeepSeek 适配器。
/// 直接按 OpenAI Chat Completions 协议构造请求体、解析 SSE 流，
/// 并在请求体中为 assistant 消息补写 reasoning_content。
/// </summary>
public sealed partial class DeepSeekHttpProviderAdapter : IRuntimeProviderAdapter, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private readonly Uri _endpoint;
    private readonly IProviderBlobResolver? _blobResolver;

    public DeepSeekHttpProviderAdapter(
        string baseUrl,
        string apiKey,
        IReadOnlyList<ProviderModel>? models = null,
        string providerId = "deepseek",
        IProviderBlobResolver? blobResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);

        ProviderId = providerId;
        Models = models ?? DeepSeekModelCatalog.All;
        _apiKey = apiKey;
        _endpoint = new Uri(baseUrl.TrimEnd('/') + "/chat/completions");
        _blobResolver = blobResolver;
        _httpClient = new HttpClient(new HttpClientHandler(), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public string ProviderId { get; }

    public ProviderCapabilities Capabilities { get; } = new(
        Streaming: true,
        ToolCalling: true,
        Reasoning: true,
        Usage: true);

    public IReadOnlyList<ProviderModel> Models { get; }

    public Task ValidateCapabilitiesAsync(ContentBlock[] input, CancellationToken ct = default) =>
        ProviderCapabilityValidator.ValidateAsync(Capabilities, input, ct);

    public async IAsyncEnumerable<RuntimeProviderEvent> CompleteStreamingAsync(
        RuntimeProviderRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ProviderCapabilityValidator.ValidateSkillsSupport(Capabilities, request.Skills, ct);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, request.CancellationToken);
        var effectiveCt = linkedCts.Token;
        await ValidateCapabilitiesAsync(FlattenContent(request.Messages), effectiveCt).ConfigureAwait(false);

        RuntimeError? requestFailure = null;
        string? requestBody = null;
        try
        {
            requestBody = await BuildRequestBodyAsync(request, effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            requestFailure = ex is RuntimeProviderException runtimeException
                ? runtimeException.Error
                : ProviderErrorFactory.Create("DeepSeek", ex);
        }

        if (requestFailure is not null || requestBody is null)
        {
            yield return new InvocationFailedProviderEvent(request.InvocationId, requestFailure!);
            yield break;
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        httpRequest.Headers.Accept.ParseAdd("text/event-stream");

        HttpResponseMessage? response = null;
        RuntimeError? sendFailure = null;
        try
        {
            response = await _httpClient.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                effectiveCt).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            sendFailure = ProviderErrorFactory.Create("DeepSeek", ex);
        }

        if (response is null)
        {
            yield return new InvocationFailedProviderEvent(request.InvocationId, sendFailure!);
            yield break;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                RuntimeError failure;
                try
                {
                    var body = await response.Content.ReadAsStringAsync(effectiveCt).ConfigureAwait(false);
                    failure = ProviderErrorFactory.Create(
                        "DeepSeek",
                        new HttpRequestException($"DeepSeek returned {(int)response.StatusCode}."),
                        statusCode: (int)response.StatusCode,
                        isProtocolError: true);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException)
                {
                    failure = ProviderErrorFactory.Create(
                        "DeepSeek",
                        new HttpRequestException($"DeepSeek returned {(int)response.StatusCode}."),
                        statusCode: (int)response.StatusCode,
                        isProtocolError: true);
                }

                yield return new InvocationFailedProviderEvent(request.InvocationId, failure);
                yield break;
            }

            await foreach (var providerEvent in ReadStreamAsync(request, response, effectiveCt)
                               .WithCancellation(effectiveCt).ConfigureAwait(false))
            {
                yield return providerEvent;
            }
        }
    }


    public void Dispose() => _httpClient.Dispose();

    private async Task<string> BuildRequestBodyAsync(RuntimeProviderRequest request, CancellationToken ct)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("model", request.ModelId);
            writer.WriteStartArray("messages");

            // 与原 DeepSeekOverrideHandler 一致：只有最后一条带 tool_calls 的 assistant 消息写入真实 reasoning，其余写空。
            var lastAssistantToolCallIndex = FindLastAssistantToolCallIndex(request.Messages);
            var reasoning = ExtractLastReasoning(request.Messages);
            for (var index = 0; index < request.Messages.Length; index++)
            {
                await WriteMessageAsync(
                    writer,
                    request.Messages[index],
                    request.Tools,
                    index == lastAssistantToolCallIndex ? reasoning : null,
                    ct).ConfigureAwait(false);
            }

            writer.WriteEndArray();
            if (request.Temperature is { } temperature)
            {
                writer.WriteNumber("temperature", temperature);
            }

            if (request.MaxTokens is { } maxTokens)
            {
                writer.WriteNumber("max_tokens", maxTokens);
            }

            if (request.Tools is { Length: > 0 } tools)
            {
                ProviderToolNamePolicy.ValidateUniqueNames(tools);
                writer.WriteStartArray("tools");
                foreach (var tool in tools)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "function");
                    writer.WriteStartObject("function");
                    writer.WriteString("name", ProviderToolNamePolicy.GetName(tool));
                    if (!string.IsNullOrEmpty(tool.Description))
                    {
                        writer.WriteString("description", tool.Description);
                    }

                    writer.WritePropertyName("parameters");
                    using (var schema = JsonDocument.Parse(tool.InputSchemaJson))
                    {
                        schema.RootElement.WriteTo(writer);
                    }

                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (request.StructuredOutput is { } structured)
            {
                writer.WriteStartObject("response_format");
                writer.WriteString("type", "json_schema");
                writer.WriteStartObject("json_schema");
                writer.WriteString("name", structured.Name);
                writer.WriteBoolean("strict", true);
                writer.WritePropertyName("schema");
                structured.Schema.WriteTo(writer);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteBoolean("stream", true);
            writer.WriteStartObject("stream_options");
            writer.WriteBoolean("include_usage", true);
            writer.WriteEndObject();
            writer.WriteEndObject();
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private async Task WriteMessageAsync(
        Utf8JsonWriter writer,
        RuntimeProviderMessage message,
        ToolDescriptor[]? tools,
        string? reasoning,
        CancellationToken ct)
    {
        writer.WriteStartObject();
        writer.WriteString("role", message.Role);
        switch (message.Role)
        {
            case RuntimeProviderRoles.Tool:
                await WriteToolMessageAsync(writer, message, ct).ConfigureAwait(false);
                break;
            case RuntimeProviderRoles.Assistant:
                await WriteAssistantMessageAsync(writer, message, tools, reasoning, ct).ConfigureAwait(false);
                break;
            default:
                await WriteUserOrSystemMessageAsync(writer, message, ct).ConfigureAwait(false);
                break;
        }

        writer.WriteEndObject();
    }

    private async Task WriteUserOrSystemMessageAsync(
        Utf8JsonWriter writer,
        RuntimeProviderMessage message,
        CancellationToken ct)
    {
        if (message.Content.All(static block => block is TextContentBlock))
        {
            writer.WriteString("content", JoinText(message.Content));
            return;
        }

        writer.WriteStartArray("content");
        foreach (var block in message.Content)
        {
            switch (block)
            {
                case TextContentBlock text:
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", text.Text);
                    writer.WriteEndObject();
                    break;
                case BlobRefContentBlock blob:
                    var (data, mediaType) = await ResolveBlobAsync(blob.Blob, ct).ConfigureAwait(false);
                    writer.WriteStartObject();
                    writer.WriteString("type", "image_url");
                    writer.WriteStartObject("image_url");
                    writer.WriteString("url", $"data:{mediaType};base64,{Convert.ToBase64String(data)}");
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    break;
                default:
                    throw new NotSupportedException(
                        $"Unsupported content block '{block.GetType().Name}' for role '{message.Role}'.");
            }
        }

        writer.WriteEndArray();
    }

    private static async Task WriteAssistantMessageAsync(
        Utf8JsonWriter writer,
        RuntimeProviderMessage message,
        ToolDescriptor[]? tools,
        string? reasoning,
        CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        var text = JoinText(message.Content);
        var toolCalls = message.Content.OfType<ToolCallContentBlock>().ToArray();
        writer.WriteString("content", text.Length == 0 && toolCalls.Length > 0 ? string.Empty : text);
        if (toolCalls.Length > 0)
        {
            writer.WriteStartArray("tool_calls");
            foreach (var call in toolCalls)
            {
                writer.WriteStartObject();
                writer.WriteString("id", call.CallId);
                writer.WriteString("type", "function");
                writer.WriteStartObject("function");
                writer.WriteString("name", ProviderToolNamePolicy.GetHistoryName(tools, call.ToolId, call.Name));
                writer.WriteString("arguments", call.Arguments.ValueKind == JsonValueKind.Object
                    ? call.Arguments.GetRawText()
                    : "{}");
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteString("reasoning_content", reasoning ?? string.Empty);
    }

    private static async Task WriteToolMessageAsync(
        Utf8JsonWriter writer,
        RuntimeProviderMessage message,
        CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var block in message.Content)
        {
            if (block is not ToolResultContentBlock result)
            {
                continue;
            }

            writer.WriteString("tool_call_id", result.CallId);
            writer.WriteString("content", ToToolResultText(result));
        }
    }

    private static string ToToolResultText(ToolResultContentBlock result)
    {
        if (result.Content.All(static block => block is TextContentBlock))
        {
            return string.Join("\n", result.Content.Cast<TextContentBlock>().Select(static block => block.Text));
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            JsonSerializer.Serialize(writer, result.Content, RuntimeJsonContext.Default.ContentBlockArray);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private async Task<(byte[] Data, string MediaType)> ResolveBlobAsync(BlobReference blob, CancellationToken ct)
    {
        if (_blobResolver is null)
        {
            throw new InvalidOperationException("No Provider Blob resolver is configured.");
        }

        if (blob.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            throw new InvalidDataException("The Provider Blob reference has expired.");
        }

        var resolved = await _blobResolver.ResolveAsync(blob, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (resolved.Data.Length != blob.Length
            || !string.Equals(resolved.ContentType, blob.ContentType, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Convert.ToHexString(SHA256.HashData(resolved.Data.Span)), blob.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Provider Blob length, SHA-256 or content type does not match its descriptor.");
        }

        return (resolved.Data.ToArray(), resolved.ContentType);
    }

    private static string JoinText(ContentBlock[] content)
    {
        var builder = new StringBuilder();
        foreach (var block in content)
        {
            if (block is TextContentBlock text)
            {
                builder.Append(text.Text);
            }
        }

        return builder.ToString();
    }

    private static string? ExtractLastReasoning(RuntimeProviderMessage[] messages)
    {
        for (var index = messages.Length - 1; index >= 0; index--)
        {
            if (messages[index].Role != RuntimeProviderRoles.Assistant)
            {
                continue;
            }

            foreach (var block in messages[index].Content)
            {
                if (block is ReasoningContentBlock reasoning && !string.IsNullOrWhiteSpace(reasoning.Content))
                {
                    return reasoning.Content;
                }
            }

            return null;
        }

        return null;
    }

    private static int FindLastAssistantToolCallIndex(RuntimeProviderMessage[] messages)
    {
        var target = -1;
        for (var index = 0; index < messages.Length; index++)
        {
            if (messages[index].Role == RuntimeProviderRoles.Assistant
                && messages[index].Content.OfType<ToolCallContentBlock>().Any())
            {
                target = index;
            }
        }

        return target;
    }

    private static ContentBlock[] FlattenContent(RuntimeProviderMessage[] messages) =>
        [.. messages.SelectMany(static message => message.Content)];
}
