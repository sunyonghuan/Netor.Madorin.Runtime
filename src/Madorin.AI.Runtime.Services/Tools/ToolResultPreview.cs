using System.Text;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Services.Tools;

/// <summary>
/// 把超过内联上限的工具正文收成模型一定能看见的预览。
/// 完整正文留在 Blob，预览写明总长度和截断位置。
/// </summary>
public static class ToolResultPreview
{
    /// <summary>
    /// 附件保留原始引用；普通过大文本结果生成有界预览。
    /// </summary>
    public static Task<ToolResultContentBlock> MaterializeAsync(
        ToolResultContentBlock result, bool supportsFileBlobs, IToolResultBlobStore? blobStore, int maxInlineBytes,
        CancellationToken ct = default) => MaterializeAsync(result, supportsFileBlobs, blobStore, maxInlineBytes, null, ct);

    public static async Task<ToolResultContentBlock> MaterializeAsync(
        ToolResultContentBlock result,
        bool supportsFileBlobs,
        IToolResultBlobStore? blobStore,
        int maxInlineBytes,
        string? runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInlineBytes, 1);

        var content = new List<ContentBlock>(result.Content.Length);
        foreach (var block in result.Content)
        {
            switch (block)
            {
                case BlobRefContentBlock blob when result.ToolId == "mcli_fs_attach":
                    content.Add(blob);
                    break;
                case ToolResultContentBlock nested:
                    content.Add(await MaterializeAsync(nested, supportsFileBlobs, blobStore, maxInlineBytes, runId, ct)
                        .ConfigureAwait(false));
                    break;
                case TextContentBlock text when Encoding.UTF8.GetByteCount(text.Text) > maxInlineBytes:
                    var totalBytes = Encoding.UTF8.GetByteCount(text.Text);
                    string? blobId = null;
                    if (blobStore is not null && runId is not null)
                    {
                        var stored = await blobStore.StoreAsync(runId, Encoding.UTF8.GetBytes(text.Text), "text/plain; charset=utf-8",
                            "run", DateTimeOffset.UtcNow.AddDays(7), ct).ConfigureAwait(false);
                        blobId = stored.BlobId;
                    }
                    content.Add(new TextContentBlock(FitUtf8(text.Text, maxInlineBytes, totalBytes, blobId)));
                    break;
                case BlobRefContentBlock blob when ProviderTokenEstimator.IsTextualContentType(blob.Blob.ContentType):
                    content.Add(new TextContentBlock(
                        await ReadTextPreviewAsync(blob.Blob, blobStore, maxInlineBytes, ct)
                            .ConfigureAwait(false)));
                    break;
                default:
                    content.Add(block);
                    break;
            }
        }

        return result with { Content = [.. content] };
    }

    private static async Task<string> ReadTextPreviewAsync(
        BlobReference reference,
        IToolResultBlobStore? blobStore,
        int maxInlineBytes,
        CancellationToken ct)
    {
        if (blobStore is null)
        {
            return TrimToUtf8Bytes(DescribeUntypedBlob(reference), maxInlineBytes);
        }

        ReadOnlyMemory<byte> bytes;
        try
        {
            bytes = await blobStore.ReadAsync(reference, maxInlineBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return TrimToUtf8Bytes($"[Tool result is stored as blob {reference.BlobId} ({reference.Length} bytes) but could not be read: {ex.Message}]", maxInlineBytes);
        }

        var text = Encoding.UTF8.GetString(bytes.Span);
        return FitUtf8(text, maxInlineBytes, reference.Length, reference.BlobId);
    }

    private static string FitUtf8(string text, int maxInlineBytes, long totalBytes, string? blobId = null)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxInlineBytes && totalBytes <= maxInlineBytes)
        {
            return text;
        }

        var notice = blobId is null ? $"\n[truncated: inline tool result, {totalBytes} bytes total.]"
            : $"\n[truncated: {totalBytes} bytes total. The complete tool result is stored as a blob: {blobId}.]";
        var noticeBytes = Encoding.UTF8.GetByteCount(notice);
        if (noticeBytes > maxInlineBytes) { return TrimToUtf8Bytes("[truncated]", maxInlineBytes); }
        var budget = maxInlineBytes - noticeBytes;
        var kept = TrimToUtf8Bytes(text, budget);
        return kept + notice;
    }

    private static string TrimToUtf8Bytes(string text, int budget)
    {
        if (budget == 0 || text.Length == 0)
        {
            return string.Empty;
        }

        var count = 0;
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            int size;
            if (char.IsHighSurrogate(character)
                && index + 1 < text.Length
                && char.IsLowSurrogate(text[index + 1]))
            {
                size = Encoding.UTF8.GetByteCount(text.AsSpan(index, 2));
                if (count + size > budget)
                {
                    break;
                }

                count += size;
                index += 2;
                continue;
            }

            size = Encoding.UTF8.GetByteCount(text.AsSpan(index, 1));
            if (count + size > budget)
            {
                break;
            }

            count += size;
            index++;
        }

        return text[..index];
    }

    private static string DescribeUntypedBlob(BlobReference reference) =>
        $"[Tool result stored as blob {reference.BlobId}, content type {reference.ContentType}, {reference.Length} bytes. This provider cannot read the blob.]";

}
