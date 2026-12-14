using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Worker.Lite;

/// <summary>
/// 用 Utf8JsonReader 顺序扫描帧体，只提取 Worker 必需的字段，不构建对象树。
/// request 对象以原始 JSON 片段保留，由请求构造器按需搬运。
/// </summary>
internal static class FrameReader
{
    public static string? ReadType(ReadOnlySpan<byte> frame)
    {
        var reader = new Utf8JsonReader(frame);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType == JsonTokenType.PropertyName
                && reader.ValueTextEquals("type"))
            {
                reader.Read();
                return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }

            reader.Skip();
        }

        return null;
    }

    public static string? ReadStringProperty(ReadOnlySpan<byte> frame, string name)
    {
        var reader = new Utf8JsonReader(frame);
        if (!reader.Read())
        {
            return null;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals(name))
            {
                reader.Read();
                return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }

            reader.Skip();
        }

        return null;
    }

    /// <summary>解析 invoke 帧：提取连接信息和 request 的原始 JSON，不展开消息数组。</summary>
    public static InvokeContext? ReadInvoke(ReadOnlySpan<byte> frame)
    {
        var reader = new Utf8JsonReader(frame);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        string? invocationId = null;
        string? generation = null;
        string? apiKey = null;
        string? baseUrl = null;
        string? modelId = null;
        var requestStart = -1;
        var requestLength = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("invocationId"))
            {
                reader.Read();
                invocationId = reader.GetString();
            }
            else if (reader.ValueTextEquals("generation"))
            {
                reader.Read();
                generation = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }
            else if (reader.ValueTextEquals("connection"))
            {
                (apiKey, baseUrl) = ReadConnection(ref reader);
            }
            else if (reader.ValueTextEquals("request"))
            {
                // 进入 request 对象后记录起点，再把 modelId 读出来；整个对象随后以原始片段保留。
                reader.Read();
                var start = (int)reader.TokenStartIndex;
                requestStart = start;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("modelId"))
                    {
                        reader.Read();
                        modelId = reader.GetString();
                    }
                    else
                    {
                        reader.Skip();
                    }
                }

                requestLength = (int)(reader.BytesConsumed - start);
            }
            else
            {
                reader.Skip();
            }
        }

        if (invocationId is null || requestStart < 0 || string.IsNullOrEmpty(modelId))
        {
            return null;
        }

        return new InvokeContext(
            invocationId,
            generation,
            ModelId: modelId,
            ApiKey: apiKey,
            BaseUrl: baseUrl ?? string.Empty,
            RequestJson: Encoding.UTF8.GetString(frame.Slice(requestStart, requestLength)));
    }

    private static (string? ApiKey, string? BaseUrl) ReadConnection(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return (null, null);
        }

        string? apiKey = null;
        string? baseUrl = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("apiKey"))
            {
                reader.Read();
                apiKey = reader.GetString();
            }
            else if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("baseUrl"))
            {
                reader.Read();
                baseUrl = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        return (apiKey, baseUrl);
    }
}
