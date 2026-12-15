using System.Buffers.Binary;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>帧类型判别值，与宿主 ProviderWorkerFrames 的 type 字段保持一致。</summary>
internal static class FrameTypes
{
    public const string Hello = "hello";
    public const string HelloOk = "hello.ok";
    public const string HelloRejected = "hello.rejected";
    public const string Invoke = "invoke";
    public const string Event = "event";
    public const string Cancel = "cancel";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Shutdown = "shutdown";
    public const string Error = "error";
    public const string BlobRead = "blob.read";
    public const string BlobWrite = "blob.write";
    public const string BlobChunk = "blob.chunk";
    public const string BlobWriteAck = "blob.write.ack";
}

/// <summary>单次 invoke 连接声明的必要能力子集，用于请求边界校验。</summary>
internal readonly record struct InvokeCapabilities(bool Reasoning, bool ToolCalling);

/// <summary>
/// 从 invoke 帧中提取出的调用上下文。请求体其余部分在 <see cref="RequestJson"/> 中原样保留，
/// 不做完整反序列化；仅解析 Worker 必需的连接与请求字段。
/// </summary>
internal sealed record InvokeContext(
    string InvocationId,
    string? Generation,
    string ModelId,
    string? ApiKey,
    string BaseUrl,
    string RequestJson,
    bool UseNonStreamingResponse)
{
    public string ProviderId { get; init; } = string.Empty;

    public string Protocol { get; init; } = string.Empty;

    public string? AuthenticationHeader { get; init; }

    public string? AuthenticationScheme { get; init; }

    public string? ApiVersion { get; init; }

    public string? ConfigurationVersion { get; init; }

    public string? UserAgent { get; init; }

    public string? ProbePath { get; init; }

    public int? MaxTools { get; init; }

    /// <summary>连接配置显式声明的能力；未提供时回落到 Worker profile 默认值。</summary>
    public InvokeCapabilities? ConnectionCapabilities { get; init; }

    /// <summary>宿主标记的规范历史前缀长度；用于区分可过滤历史与必须校验的当前调用。</summary>
    public int HistoryMessageCount { get; init; }

    /// <summary>工具 ID 与展示名的映射，用于把模型返回的函数名还原为 Runtime 工具 ID。</summary>
    public IReadOnlyList<(string ToolId, string? DisplayName)> Tools { get; init; } = [];

    /// <summary>宿主允许本次调用缓冲的输出附件上限，Worker 在落盘前同样执行配额保护。</summary>
    public int MaximumBufferedBlobBytes { get; init; } = 64 * 1024 * 1024;
}

/// <summary>长度前缀（大端 uint32）JSON 帧的读写。</summary>
internal static class FrameCodec
{
    public const int MaximumFrameLength = 16 * 1024 * 1024;

    /// <summary>读取一帧。返回的缓冲区归调用方所有。</summary>
    public static async Task<(byte[] Buffer, int Length)?> ReadAsync(
        Stream stream,
        CancellationToken ct)
    {
        var header = new byte[4];
        var headerRead = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        if (headerRead < 4)
        {
            return null;
        }

        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length == 0 || length > MaximumFrameLength)
        {
            throw new InvalidDataException($"Worker frame length {length} is out of range.");
        }

        var buffer = new byte[length];
        var bodyRead = await ReadExactAsync(stream, buffer, ct).ConfigureAwait(false);
        if (bodyRead < length)
        {
            throw new EndOfStreamException("Worker frame body was truncated.");
        }

        return (buffer, (int)length);
    }

    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)body.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>读取下一帧，直到读到指定类型或流结束；其他类型被消费并忽略。</summary>
    public static async Task<(byte[] Buffer, int Length)?> ReadOfTypeAsync(
        Stream stream,
        string frameType,
        CancellationToken ct)
    {
        while (true)
        {
            var frame = await ReadAsync(stream, ct).ConfigureAwait(false);
            if (frame is null)
            {
                return null;
            }

            var type = FrameReader.ReadType(frame.Value.Buffer.AsSpan(0, frame.Value.Length));
            if (string.Equals(type, frameType, StringComparison.Ordinal))
            {
                return frame;
            }
        }
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return offset;
            }

            offset += read;
        }

        return offset;
    }
}
