using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 通过 blob.read 帧向宿主请求附件字节，按 128 KiB 分片读取并拼成 data URI。
/// 并发 Worker 由会话按 invocationId 路由 blob.chunk；旧单循环构造保留兼容。
/// </summary>
internal sealed class BlobReader
{
    private const int MaximumChunkBytes = 128 * 1024;
    private readonly InvokeContext _context;
    private readonly Func<byte[], string, long, CancellationToken, Task<WorkerBlobChunk>> _requestChunk;

    public BlobReader(InvokeContext context, IWorkerBlobTransport transport)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(transport);
        _context = context;
        _requestChunk = transport.RequestBlobChunkAsync;
    }

    public BlobReader(Stream stdin, Stream stdout, InvokeContext context)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _requestChunk = async (request, _, _, ct) =>
        {
            await FrameCodec.WriteAsync(stdout, request, ct).ConfigureAwait(false);
            var response = await FrameCodec.ReadOfTypeAsync(stdin, FrameTypes.BlobChunk, ct).ConfigureAwait(false);
            if (response is null)
            {
                throw new IOException("The host closed the stream while serving an attachment.");
            }

            var (data, endOfBlob, error) = FrameReader.ReadBlobChunk(
                response.Value.Buffer.AsSpan(0, response.Value.Length));
            return new WorkerBlobChunk(
                context.InvocationId,
                context.Generation,
                string.Empty,
                0,
                data ?? [],
                endOfBlob,
                error);
        };
    }

    public async Task<string> ReadAsDataUrlAsync(JsonElement blob, CancellationToken ct)
    {
        var blobJson = blob.GetRawText();
        var length = blob.GetProperty("length").GetInt64();
        var contentType = blob.GetProperty("contentType").GetString() ?? "application/octet-stream";
        var expectedHash = string.Empty;
        if (blob.TryGetProperty("sha256", out var hashElement))
        {
            expectedHash = hashElement.ValueKind == JsonValueKind.String
                ? hashElement.GetString() ?? string.Empty
                : string.Empty;
            if (expectedHash.Length != 64)
            {
                throw new InvalidDataException("Attachment descriptor has an invalid SHA-256.");
            }
        }

        if (length < 0)
        {
            throw new InvalidDataException("Attachment descriptor has an invalid length.");
        }

        using var output = new MemoryStream((int)Math.Min(length, int.MaxValue));
        // 同一次传输的所有分片必须共用 transferId，宿主按它校验传输序列。
        var transferId = Guid.NewGuid().ToString("N");
        long offset = 0;
        while (offset < length)
        {
            var count = (int)Math.Min(MaximumChunkBytes, length - offset);
            var request = FrameReader.BuildBlobRead(
                _context.InvocationId,
                _context.Generation,
                transferId,
                Encoding.UTF8.GetBytes(blobJson),
                offset,
                count);
            var response = await _requestChunk(request, transferId, offset, ct).ConfigureAwait(false);
            if (response.Error is not null)
            {
                throw new IOException($"Attachment read failed: {response.Error}");
            }

            if (response.Data.Length > 0)
            {
                if (response.Data.Length > length - offset)
                {
                    throw new InvalidDataException("Attachment data exceeds its declared length.");
                }

                await output.WriteAsync(response.Data, ct).ConfigureAwait(false);
                offset += response.Data.Length;
            }
            else
            {
                // 宿主返回空分片且未报错，说明已到末尾；避免无限循环。
                break;
            }
        }

        if (offset != length)
        {
            throw new InvalidDataException("Attachment data length does not match its descriptor.");
        }

        var bytes = output.ToArray();
        if (expectedHash.Length > 0)
        {
            var actualHash = Convert.ToHexString(SHA256.HashData(bytes));
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Attachment SHA-256 does not match its descriptor.");
            }
        }

        return $"data:{contentType};base64,{Convert.ToBase64String(bytes)}";
    }
}
