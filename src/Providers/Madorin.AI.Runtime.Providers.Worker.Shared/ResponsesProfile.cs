using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>OpenAI Responses Worker 的连接、认证与能力声明。</summary>
internal sealed record ResponsesProfile(
    string Slug,
    string Protocol,
    string DisplayName,
    string DefaultBaseUrl,
    bool RequireApiKey,
    bool Reasoning = true,
    bool ToolCalling = true,
    bool Vision = true,
    bool StructuredOutput = true,
    bool Files = true,
    bool Usage = true,
    string DefaultAuthenticationHeader = "Authorization",
    string DefaultAuthenticationScheme = "Bearer")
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
            writer.WriteBoolean("toolCalling", ToolCalling);
            writer.WriteBoolean("vision", Vision);
            writer.WriteBoolean("structuredOutput", StructuredOutput);
            writer.WriteBoolean("reasoning", Reasoning);
            writer.WriteBoolean("files", Files);
            writer.WriteBoolean("usage", Usage);
            writer.WriteBoolean("remoteCancellation", false);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }
}
