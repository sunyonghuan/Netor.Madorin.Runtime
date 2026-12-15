using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

internal enum ChatCompletionsEndpointMode
{
    Standard,
    AzureDeployment
}

internal sealed record ChatCompletionsProfile(
    string Slug,
    string Protocol,
    string DisplayName,
    string? DefaultBaseUrl,
    bool RequireApiKey,
    bool IncludeUsageInStream,
    bool Reasoning = false,
    bool InjectThinkingEnabled = false,
    bool MarkAssistantToolCallsPartial = false,
    bool OmitEmptyTextParts = false,
    int? DefaultMaxTools = null,
    string? DefaultAuthenticationHeader = null,
    string? DefaultAuthenticationScheme = null,
    ChatCompletionsEndpointMode EndpointMode = ChatCompletionsEndpointMode.Standard,
    string? DefaultApiVersion = null,
    bool UseVideoUrlContent = false,
    int? MaximumInlineVideoEncodedBytes = null)
{
    public byte[] BuildHelloOk()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", FrameTypes.HelloOk);
            writer.WriteNumber("ipcVersion", 3);
            writer.WriteString("slug", Slug);
            writer.WriteString("protocol", Protocol);
            writer.WriteStartObject("capabilities");
            writer.WriteBoolean("streaming", true);
            writer.WriteBoolean("toolCalling", true);
            if (Reasoning)
            {
                writer.WriteBoolean("reasoning", true);
            }

            writer.WriteBoolean("usage", true);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }
}
