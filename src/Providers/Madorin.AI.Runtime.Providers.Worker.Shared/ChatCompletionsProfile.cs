using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

internal sealed record ChatCompletionsProfile(
    string Slug,
    string Protocol,
    string DisplayName,
    string? DefaultBaseUrl,
    bool RequireApiKey,
    bool IncludeUsageInStream)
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
            writer.WriteBoolean("usage", true);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }
}
