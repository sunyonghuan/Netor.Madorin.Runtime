using System.Text;
using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Worker.Lite;

/// <summary>
/// 通过 blob.read 帧向宿主请求附件字节，按 128 KiB 分片读取并拼成 data URI。
/// 附件字节不经过 Base64 之外的任何转换。
/// </summary>
internal sealed class BlobReader(Stream stdin, Stream stdout, InvokeContext context)
{
    private const int MaximumChunkBytes = 128 * 1024;

    public async Task<string> ReadAsDataUrlAsync(JsonElement blob, CancellationToken ct)
    {
        var blobJson = blob.GetRawText();
        var length = blob.GetProperty("length").GetInt64();
        var contentType = blob.GetProperty("contentType").GetString() ?? "application/octet-stream";
        using var output = new MemoryStream((int)Math.Min(length, int.MaxValue));
        // 同一次传输的所有分片必须共用 transferId，宿主按它校验传输序列。
        var transferId = Guid.NewGuid().ToString("N");
        long offset = 0;
        while (offset < length)
        {
            var count = (int)Math.Min(MaximumChunkBytes, length - offset);
            var request = FrameReader.BuildBlobRead(
                context.InvocationId,
                context.Generation,
                transferId,
                Encoding.UTF8.GetBytes(blobJson),
                offset,
                count);
            await FrameCodec.WriteAsync(stdout, request, ct).ConfigureAwait(false);
            var response = await FrameCodec.ReadOfTypeAsync(stdin, FrameTypes.BlobChunk, ct).ConfigureAwait(false);
            if (response is null)
            {
                throw new IOException("The host closed the stream while serving an attachment.");
            }

            var (data, _, error) = FrameReader.ReadBlobChunk(
                response.Value.Buffer.AsSpan(0, response.Value.Length));
            if (error is not null)
            {
                throw new IOException($"Attachment read failed: {error}");
            }

            if (data is { Length: > 0 })
            {
                await output.WriteAsync(data, ct).ConfigureAwait(false);
                offset += data.Length;
            }
            else
            {
                // 宿主返回空分片且未报错，说明已到末尾；避免无限循环。
                break;
            }
        }

        return $"data:{contentType};base64,{Convert.ToBase64String(output.ToArray())}";
    }
}
