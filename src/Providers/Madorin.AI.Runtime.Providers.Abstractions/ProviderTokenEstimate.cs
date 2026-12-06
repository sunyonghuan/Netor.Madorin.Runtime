using System.Text;
using Madorin.AI.Runtime.Contracts;

namespace Madorin.AI.Runtime.Providers.Abstractions;

public sealed record ProviderTokenEstimate(
    int? InputTokens,
    int? OutputTokens,
    ProviderUsageAccuracy Accuracy);

public static class ProviderTokenEstimator
{
    public static ProviderTokenEstimate Estimate(RuntimeProviderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        long bytes = 0;
        foreach (var message in request.Messages)
        {
            bytes += Encoding.UTF8.GetByteCount(message.Role);
            foreach (var block in message.Content)
            {
                bytes += CountBytes(block);
            }
        }

        if (request.Tools is not null)
        {
            foreach (var tool in request.Tools)
            {
                bytes += Encoding.UTF8.GetByteCount(tool.ToolId);
                bytes += Encoding.UTF8.GetByteCount(tool.DisplayName);
                // Older hosts may omit optional tool descriptions.
                bytes += Encoding.UTF8.GetByteCount(tool.Description ?? string.Empty);
                bytes += Encoding.UTF8.GetByteCount(tool.InputSchemaJson);
            }
        }

        var estimatedTokens = (int)Math.Clamp((bytes + 3) / 4, 0, int.MaxValue);
        return new ProviderTokenEstimate(estimatedTokens, null, ProviderUsageAccuracy.Estimated);
    }

    private static long CountBytes(ContentBlock block) => block switch
    {
        TextContentBlock text => Encoding.UTF8.GetByteCount(text.Text),
        ReasoningContentBlock reasoning => Encoding.UTF8.GetByteCount(reasoning.Content),
        ToolCallContentBlock toolCall => (long)Encoding.UTF8.GetByteCount(toolCall.CallId)
            + Encoding.UTF8.GetByteCount(toolCall.Name) + Encoding.UTF8.GetByteCount(toolCall.Arguments.GetRawText()),
        ToolResultContentBlock toolResult => Encoding.UTF8.GetByteCount(toolResult.CallId) + toolResult.Content.Sum(CountBytes),
        BlobRefContentBlock blob when IsTextualContentType(blob.Blob.ContentType) => Math.Clamp(blob.Blob.Length, 0, 4L * int.MaxValue),
        _ => 0
    };

    public static bool IsTextualContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) { return false; }
        var separator = contentType.IndexOf(';');
        var mediaType = (separator < 0 ? contentType.AsSpan() : contentType.AsSpan(0, separator)).Trim();
        return mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);
    }
}
