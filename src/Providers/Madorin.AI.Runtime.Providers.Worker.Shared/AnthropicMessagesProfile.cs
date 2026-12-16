using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>Anthropic Messages Lite Worker 的 slug、协议、默认基址与能力声明。</summary>
internal sealed record AnthropicMessagesProfile(
    string Slug,
    string Protocol,
    string DisplayName,
    string DefaultBaseUrl,
    string ApiVersion = "2023-06-01")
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
            writer.WriteBoolean("reasoning", true);
            writer.WriteBoolean("usage", true);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }
}
