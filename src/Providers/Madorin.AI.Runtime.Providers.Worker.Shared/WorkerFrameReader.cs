using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 用 Utf8JsonReader 顺序扫描帧体，只提取 Worker 必需的字段，不构建对象树。
/// request 对象以原始 JSON 片段保留，由各 Provider 的请求构造器按需搬运。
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
        ConnectionSnapshot connection = default;
        string? modelId = null;
        var useNonStreamingResponse = false;
        List<(string ToolId, string? DisplayName)>? tools = null;
        var maximumBufferedBlobBytes = 64 * 1024 * 1024;
        var historyMessageCount = 0;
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
                invocationId = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("generation"))
            {
                generation = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("connection"))
            {
                connection = ReadConnection(ref reader);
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
                        modelId = ReadNullableString(ref reader);
                    }
                    else if (reader.TokenType == JsonTokenType.PropertyName
                             && reader.ValueTextEquals("useNonStreamingResponse"))
                    {
                        reader.Read();
                        useNonStreamingResponse = reader.TokenType == JsonTokenType.True;
                    }
                    else if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("tools"))
                    {
                        tools = ReadTools(ref reader);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }

                requestLength = (int)(reader.BytesConsumed - start);
            }
            else if (reader.ValueTextEquals("maximumBufferedBlobBytes"))
            {
                maximumBufferedBlobBytes = ReadNullableInt32(ref reader) ?? maximumBufferedBlobBytes;
            }
            else if (reader.ValueTextEquals("historyMessageCount"))
            {
                historyMessageCount = ReadNullableInt32(ref reader) ?? 0;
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
            ApiKey: connection.ApiKey,
            BaseUrl: connection.BaseUrl ?? string.Empty,
            RequestJson: Encoding.UTF8.GetString(frame.Slice(requestStart, requestLength)),
            UseNonStreamingResponse: useNonStreamingResponse)
        {
            ProviderId = connection.ProviderId ?? string.Empty,
            Protocol = connection.Protocol ?? string.Empty,
            AuthenticationHeader = connection.AuthenticationHeader,
            AuthenticationScheme = connection.AuthenticationScheme,
            ApiVersion = connection.ApiVersion,
            ConfigurationVersion = connection.ConfigurationVersion,
            UserAgent = connection.UserAgent,
            ProbePath = connection.ProbePath,
            MaxTools = connection.MaxTools,
            Tools = tools ?? [],
            MaximumBufferedBlobBytes = maximumBufferedBlobBytes,
            ConnectionCapabilities = connection.Capabilities,
            HistoryMessageCount = historyMessageCount
        };
    }

    public static int? ReadIntProperty(ReadOnlySpan<byte> frame, string name)
    {
        var reader = new Utf8JsonReader(frame);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals(name))
            {
                if (!reader.Read())
                {
                    return null;
                }

                return reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value)
                    ? value
                    : null;
            }

            reader.Skip();
        }

        return null;
    }

    public static (string? InvocationId, string? Generation) ReadInvocationReference(
        ReadOnlySpan<byte> frame)
    {
        var reader = new Utf8JsonReader(frame);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return (null, null);
        }

        string? invocationId = null;
        string? generation = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("invocationId"))
            {
                invocationId = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("generation"))
            {
                generation = ReadNullableString(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return (invocationId, generation);
    }

    public static WorkerBlobChunk? ReadBlobChunkMessage(ReadOnlySpan<byte> frame)
    {
        try
        {
            var reader = new Utf8JsonReader(frame);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            string? invocationId = null;
            string? generation = null;
            string? transferId = null;
            string? error = null;
            long offset = 0;
            byte[] data = [];
            var endOfBlob = false;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("invocationId"))
                {
                    invocationId = ReadNullableString(ref reader);
                }
                else if (reader.ValueTextEquals("generation"))
                {
                    generation = ReadNullableString(ref reader);
                }
                else if (reader.ValueTextEquals("transferId"))
                {
                    transferId = ReadNullableString(ref reader);
                }
                else if (reader.ValueTextEquals("offset"))
                {
                    offset = ReadNullableInt64(ref reader) ?? 0;
                }
                else if (reader.ValueTextEquals("data"))
                {
                    if (!reader.Read())
                    {
                        return null;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        data = reader.ValueSpan.Length == 0 ? [] : reader.GetBytesFromBase64();
                    }
                    else if (reader.TokenType == JsonTokenType.Null)
                    {
                        data = [];
                    }
                    else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("endOfBlob"))
                {
                    if (!reader.Read())
                    {
                        return null;
                    }

                    endOfBlob = reader.TokenType == JsonTokenType.True;
                }
                else if (reader.ValueTextEquals("error"))
                {
                    error = ReadNullableString(ref reader);
                }
                else
                {
                    reader.Skip();
                }
            }

            return invocationId is null || transferId is null
                ? null
                : new WorkerBlobChunk(
                    invocationId,
                    generation,
                    transferId,
                    offset,
                    data,
                    endOfBlob,
                    error);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static WorkerBlobWriteAck? ReadBlobWriteAckMessage(ReadOnlySpan<byte> frame)
    {
        try
        {
            var reader = new Utf8JsonReader(frame);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            string? invocationId = null;
            string? generation = null;
            string? transferId = null;
            string? operation = null;
            string? error = null;
            long offset = 0;
            byte[]? blobJson = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("invocationId"))
                {
                    invocationId = ReadNullableString(ref reader);
                }
                else if (reader.ValueTextEquals("generation"))
                {
                    generation = ReadNullableString(ref reader);
                }
                else if (reader.ValueTextEquals("transferId"))
                {
                    transferId = ReadNullableString(ref reader);
                }
                else if (reader.ValueTextEquals("operation"))
                {
                    operation = ReadNullableString(ref reader);
                }
                else if (reader.ValueTextEquals("offset"))
                {
                    offset = ReadNullableInt64(ref reader) ?? 0;
                }
                else if (reader.ValueTextEquals("blob"))
                {
                    blobJson = ReadRawObject(ref reader, frame);
                }
                else if (reader.ValueTextEquals("error"))
                {
                    error = ReadNullableString(ref reader);
                }
                else
                {
                    reader.Skip();
                }
            }

            return invocationId is null || transferId is null || operation is null
                ? null
                : new WorkerBlobWriteAck(
                    invocationId,
                    generation,
                    transferId,
                    operation,
                    offset,
                    blobJson,
                    error);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadNullableString(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return null;
    }

    private static int? ReadNullableInt32(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value))
        {
            return value;
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return null;
    }

    private static long? ReadNullableInt64(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var value))
        {
            return value;
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return null;
    }

    private static byte[]? ReadRawObject(ref Utf8JsonReader reader, ReadOnlySpan<byte> frame)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            if (reader.TokenType is JsonTokenType.StartArray)
            {
                reader.Skip();
            }

            return null;
        }

        var start = (int)reader.TokenStartIndex;
        reader.Skip();
        var length = (int)(reader.BytesConsumed - start);
        return frame.Slice(start, length).ToArray();
    }

    private static List<(string ToolId, string? DisplayName)> ReadTools(ref Utf8JsonReader reader)
    {
        var tools = new List<(string ToolId, string? DisplayName)>();
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            return tools;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }

                continue;
            }

            string toolId = string.Empty;
            string? displayName = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("toolId"))
                {
                    toolId = ReadNullableString(ref reader) ?? string.Empty;
                }
                else if (reader.ValueTextEquals("displayName"))
                {
                    displayName = ReadNullableString(ref reader);
                }
                else
                {
                    reader.Skip();
                }
            }

            tools.Add((toolId, displayName));
        }

        return tools;
    }

    private static ConnectionSnapshot ReadConnection(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return default;
        }

        string? providerId = null;
        string? protocol = null;
        string? apiKey = null;
        string? baseUrl = null;
        string? authenticationHeader = null;
        string? authenticationScheme = null;
        string? apiVersion = null;
        string? configurationVersion = null;
        string? userAgent = null;
        string? probePath = null;
        int? maxTools = null;
        InvokeCapabilities? capabilities = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("providerId"))
            {
                providerId = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("protocol"))
            {
                protocol = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("apiKey"))
            {
                apiKey = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("baseUrl"))
            {
                baseUrl = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("authenticationHeader"))
            {
                authenticationHeader = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("authenticationScheme"))
            {
                authenticationScheme = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("apiVersion"))
            {
                apiVersion = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("configurationVersion"))
            {
                configurationVersion = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("userAgent"))
            {
                userAgent = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("probePath"))
            {
                probePath = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("maxTools"))
            {
                maxTools = ReadNullableInt32(ref reader);
            }
            else if (reader.ValueTextEquals("capabilities"))
            {
                capabilities = ReadCapabilities(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return new ConnectionSnapshot(
            providerId,
            protocol,
            apiKey,
            baseUrl,
            authenticationHeader,
            authenticationScheme,
            apiVersion,
            configurationVersion,
            userAgent,
            probePath,
            maxTools,
            capabilities);
    }

    private static InvokeCapabilities? ReadCapabilities(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            if (reader.TokenType == JsonTokenType.StartArray)
            {
                reader.Skip();
            }

            return null;
        }

        var reasoning = false;
        var toolCalling = true;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("reasoning"))
            {
                if (!reader.Read())
                {
                    break;
                }

                reasoning = reader.TokenType == JsonTokenType.True;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("toolCalling"))
            {
                if (!reader.Read())
                {
                    break;
                }

                toolCalling = reader.TokenType != JsonTokenType.False;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
            }
            else
            {
                reader.Skip();
            }
        }

        return new InvokeCapabilities(reasoning, toolCalling);
    }

    private readonly record struct ConnectionSnapshot(
        string? ProviderId,
        string? Protocol,
        string? ApiKey,
        string? BaseUrl,
        string? AuthenticationHeader,
        string? AuthenticationScheme,
        string? ApiVersion,
        string? ConfigurationVersion,
        string? UserAgent,
        string? ProbePath,
        int? MaxTools,
        InvokeCapabilities? Capabilities);

    /// <summary>读取 blob.chunk 帧：返回字节片段，失败时返回 error 文本。</summary>
    public static (byte[]? Data, bool EndOfBlob, string? Error) ReadBlobChunk(ReadOnlySpan<byte> frame)
    {
        var reader = new Utf8JsonReader(frame);
        if (!reader.Read())
        {
            return (null, false, "Malformed blob chunk.");
        }

        byte[]? data = null;
        var endOfBlob = false;
        string? error = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("data"))
            {
                reader.Read();
                if (reader.ValueSpan.Length > 0)
                {
                    data = reader.GetBytesFromBase64();
                }
                else
                {
                    data = [];
                }
            }
            else if (reader.ValueTextEquals("endOfBlob"))
            {
                reader.Read();
                endOfBlob = reader.GetBoolean();
            }
            else if (reader.ValueTextEquals("error"))
            {
                error = ReadNullableString(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return (data, endOfBlob, error);
    }

    /// <summary>构造 blob.read 请求帧；count 必须与宿主的分片规则一致。</summary>
    public static byte[] BuildBlobRead(
        string invocationId,
        string? generation,
        string transferId,
        ReadOnlySpan<byte> blobJson,
        long offset,
        int count)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "blob.read");
            writer.WriteString("invocationId", invocationId);
            if (generation is not null)
            {
                writer.WriteString("generation", generation);
            }

            writer.WriteString("transferId", transferId);
            writer.WritePropertyName("blob");
            writer.WriteRawValue(blobJson, skipInputValidation: true);
            writer.WriteNumber("offset", offset);
            writer.WriteNumber("count", count);
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }
}
