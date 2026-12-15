using System.Security.Cryptography;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 把调用缓冲的二进制输出按 128 KiB 分片写成 blob.write 帧，并等待宿主逐片确认。
/// </summary>
internal static class WorkerBlobWriter
{
    private const int MaximumChunkBytes = 128 * 1024;

    public static async Task<byte[]> StoreAsync(
        WorkerInvocation invocation,
        ReadOnlyMemory<byte> data,
        string contentType,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        var context = invocation.Context;
        var length = data.Length;
        var hash = Convert.ToHexString(SHA256.HashData(data.Span)).ToLowerInvariant();
        var transferId = Guid.NewGuid().ToString("N");

        var beginFrame = BuildFrame(
            context,
            transferId,
            "begin",
            0,
            ReadOnlyMemory<byte>.Empty,
            contentType,
            length,
            hash);
        var ack = await invocation.ExchangeBlobWriteAsync(beginFrame, transferId, "begin", 0, ct)
            .ConfigureAwait(false);
        EnsureAck(ack);

        long offset = 0;
        while (offset < length)
        {
            var count = (int)Math.Min(MaximumChunkBytes, length - offset);
            var frame = BuildFrame(
                context,
                transferId,
                "chunk",
                offset,
                data.Slice((int)offset, count));
            ack = await invocation.ExchangeBlobWriteAsync(frame, transferId, "chunk", offset, ct)
                .ConfigureAwait(false);
            EnsureAck(ack);
            offset += count;
        }

        var completeFrame = BuildFrame(
            context,
            transferId,
            "complete",
            offset,
            ReadOnlyMemory<byte>.Empty);
        ack = await invocation.ExchangeBlobWriteAsync(completeFrame, transferId, "complete", offset, ct)
            .ConfigureAwait(false);
        EnsureAck(ack);
        return ack.BlobJson
            ?? throw new InvalidDataException("Provider output completion has no Blob reference.");
    }

    private static void EnsureAck(WorkerBlobWriteAck ack)
    {
        if (ack.Error is not null)
        {
            throw new InvalidDataException(ack.Error);
        }
    }

    private static byte[] BuildFrame(
        InvokeContext context,
        string transferId,
        string operation,
        long offset,
        ReadOnlyMemory<byte> data,
        string? contentType = null,
        long? length = null,
        string? sha256 = null)
    {
        using var stream = new MemoryStream(data.Length + (data.Length / 3) + 256);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", FrameTypes.BlobWrite);
            writer.WriteString("invocationId", context.InvocationId);
            if (context.Generation is not null)
            {
                writer.WriteString("generation", context.Generation);
            }

            writer.WriteString("transferId", transferId);
            writer.WriteString("operation", operation);
            writer.WriteNumber("offset", offset);
            writer.WritePropertyName("data");
            writer.WriteBase64StringValue(data.Span);
            if (contentType is not null)
            {
                writer.WriteString("contentType", contentType);
            }

            if (length is not null)
            {
                writer.WriteNumber("length", length.Value);
            }

            if (sha256 is not null)
            {
                writer.WriteString("sha256", sha256);
            }

            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }
}
