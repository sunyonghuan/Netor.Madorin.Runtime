using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 直接写出宿主可识别的 event 帧 JSON，不经过事件对象再序列化。
/// 字段名与宿主 ProviderWorkerJsonContext 的 camelCase 约定一致。
/// </summary>
internal static class EventWriter
{
    // 宿主 ProviderUsageAccuracy.Exact 的枚举值；宿主源生成上下文按数值序列化枚举。
    private const int ExactUsageAccuracy = 2;
    private const int UnknownUsageAccuracy = 0;

    private static readonly JsonWriterOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static byte[] Text(string invocationId, string? generation, string delta) =>
        Delta("text_delta", "delta", invocationId, generation, delta);

    public static byte[] Reasoning(string invocationId, string? generation, string delta) =>
        Delta("reasoning_delta", "delta", invocationId, generation, delta);

    public static byte[] ReasoningCompleted(string invocationId, string? generation) =>
        Write(invocationId, generation, static (writer, _) =>
        {
            writer.WriteString("type", "reasoning_completed");
        }, 0);

    public static byte[] ProjectionAdjusted(
        string invocationId,
        string? generation,
        string code,
        string extensionNamespace,
        string extensionName) =>
        Write(invocationId, generation, static (writer, state) =>
        {
            writer.WriteString("type", "projection_adjusted");
            writer.WriteString("code", state.Code);
            writer.WriteString("extensionNamespace", state.ExtensionNamespace);
            writer.WriteString("extensionName", state.ExtensionName);
        }, (Code: code, ExtensionNamespace: extensionNamespace, ExtensionName: extensionName));

    public static byte[] ToolCallDelta(string invocationId, string? generation, string callId, string name, string argumentsDelta) =>
        Write(invocationId, generation, static (writer, state) =>
        {
            writer.WriteString("type", "tool_call_delta");
            writer.WriteString("callId", state.CallId);
            writer.WriteString("name", state.Name);
            writer.WriteString("argumentsDelta", state.ArgumentsDelta);
        }, (CallId: callId, Name: name, ArgumentsDelta: argumentsDelta));

    public static byte[] ToolCallComplete(
        string invocationId,
        string? generation,
        string callId,
        string toolId,
        string name,
        string argumentsJson) =>
        Write(invocationId, generation, static (writer, state) =>
        {
            writer.WriteString("type", "tool_call_complete");
            writer.WriteString("callId", state.CallId);
            writer.WriteString("toolId", state.ToolId);
            writer.WriteString("name", state.Name);
            writer.WriteString("argumentsJson", state.ArgumentsJson);
        }, (CallId: callId, ToolId: toolId, Name: name, ArgumentsJson: argumentsJson));

    public static byte[] Usage(string invocationId, string? generation, int? inputTokens, int? outputTokens) =>
        WriteUsage(invocationId, generation, inputTokens, outputTokens, ExactUsageAccuracy);

    public static byte[] UsageUnknown(string invocationId, string? generation) =>
        WriteUsage(invocationId, generation, inputTokens: null, outputTokens: null, UnknownUsageAccuracy);

    private static byte[] WriteUsage(
        string invocationId,
        string? generation,
        int? inputTokens,
        int? outputTokens,
        int accuracy) =>
        Write(invocationId, generation, static (writer, state) =>
        {
            writer.WriteString("type", "usage_updated");
            writer.WritePropertyName("inputTokens");
            if (state.InputTokens is { } inputTokens)
            {
                writer.WriteNumberValue(inputTokens);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WritePropertyName("outputTokens");
            if (state.OutputTokens is { } outputTokens)
            {
                writer.WriteNumberValue(outputTokens);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteNumber("accuracy", state.Accuracy);
        }, (InputTokens: inputTokens, OutputTokens: outputTokens, Accuracy: accuracy));

    public static byte[] AttachmentCompleted(
        string invocationId,
        string? generation,
        ReadOnlySpan<byte> blobJson,
        string? fileName) =>
        Write(invocationId, generation, static (writer, state) =>
        {
            writer.WriteString("type", "attachment_completed");
            writer.WritePropertyName("blob");
            writer.WriteRawValue(state.BlobJson, skipInputValidation: true);
            if (state.FileName is not null)
            {
                writer.WriteString("fileName", state.FileName);
            }
        }, (BlobJson: blobJson.ToArray(), FileName: fileName));

    public static byte[] Completed(string invocationId, string? generation, string finishReason) =>
        Write(invocationId, generation, static (writer, reason) =>
        {
            writer.WriteString("type", "invocation_completed");
            writer.WriteString("finishReason", reason);
        }, finishReason);

    public static byte[] Failed(
        string invocationId,
        string? generation,
        int statusCode,
        string? reasonPhrase,
        string providerDisplayName = "Provider")
    {
        var code = statusCode switch
        {
            401 or 403 => "AuthenticationFailed",
            429 => "ProviderRateLimited",
            _ => "ProviderRequestFailed"
        };
        var category = statusCode switch
        {
            401 or 403 => "authentication",
            429 => "rate_limit",
            _ => "provider"
        };
        var retryable = statusCode is 408 or 409 or 429 or >= 500;
        var message = $"{providerDisplayName} returned {statusCode} {reasonPhrase}".Trim();
        var diagnosticId = Guid.NewGuid().ToString("N");
        return Write(invocationId, generation, static (writer, state) =>
        {
            writer.WriteString("type", "invocation_failed");
            writer.WriteStartObject("error");
            writer.WriteString("code", state.Code);
            writer.WriteString("category", state.Category);
            writer.WriteString("message", state.Message);
            writer.WriteBoolean("isRetryable", state.Retryable);
            writer.WriteString("diagnosticId", state.DiagnosticId);
            writer.WriteEndObject();
        }, (Code: code, Category: category, Message: message, Retryable: retryable, DiagnosticId: diagnosticId));
    }

    public static byte[] FailedWithMessage(
        string invocationId,
        string? generation,
        string code,
        string message,
        bool retryable = false,
        string category = "provider")
    {
        var diagnosticId = Guid.NewGuid().ToString("N");
        return Write(invocationId, generation, static (writer, state) =>
        {
            writer.WriteString("type", "invocation_failed");
            writer.WriteStartObject("error");
            writer.WriteString("code", state.Code);
            writer.WriteString("category", state.Category);
            writer.WriteString("message", state.Message);
            writer.WriteBoolean("isRetryable", state.Retryable);
            writer.WriteString("diagnosticId", state.DiagnosticId);
            writer.WriteEndObject();
        }, (Code: code, Category: category, Message: message, Retryable: retryable, DiagnosticId: diagnosticId));
    }

    private static byte[] Delta(string type, string propertyName, string invocationId, string? generation, string delta) =>
        Write(invocationId, generation, static (writer, state) =>
        {
            writer.WriteString("type", state.Type);
            writer.WriteString(state.PropertyName, state.Delta);
        }, (Type: type, PropertyName: propertyName, Delta: delta));

    /// <summary>写出完整 event 帧：外层 type 与 invocationId 由帧协议要求，事件对象嵌在 event 字段。</summary>
    private static byte[] Write<TState>(string invocationId, string? generation, Action<Utf8JsonWriter, TState> writeEvent, TState state)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Options))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "event");
            writer.WriteString("invocationId", invocationId);
            if (generation is not null)
            {
                writer.WriteString("generation", generation);
            }

            writer.WritePropertyName("event");
            writer.WriteStartObject();
            writeEvent(writer, state);
            writer.WriteString("invocationId", invocationId);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }
}
