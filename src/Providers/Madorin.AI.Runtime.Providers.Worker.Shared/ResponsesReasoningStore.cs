using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 在 Worker 进程内按连接和思考文本保存 Responses 推理签名，供后续请求原样回传。
/// 只缓存加密内容，不把签名写入普通文本事件。
/// </summary>
internal static class ResponsesReasoningStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(6);
    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.Ordinal);

    public static string? TryGet(string providerId, string reasoningText)
    {
        if (string.IsNullOrEmpty(providerId))
        {
            return null;
        }

        var key = CreateKey(providerId, reasoningText);
        if (!Entries.TryGetValue(key, out var entry))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow.UtcTicks;
        Entries.TryUpdate(key, entry with { LastSeenTicks = now }, entry);
        return entry.Signature;
    }

    public static void Store(string providerId, string? reasoningText, string? signature)
    {
        if (string.IsNullOrEmpty(providerId) || string.IsNullOrEmpty(signature))
        {
            return;
        }

        var key = CreateKey(providerId, reasoningText ?? string.Empty);
        Entries[key] = new Entry(signature, DateTimeOffset.UtcNow.UtcTicks);
    }

    public static void Sweep()
    {
        var cutoff = DateTimeOffset.UtcNow.UtcTicks - Retention.Ticks;
        foreach (var pair in Entries)
        {
            if (pair.Value.LastSeenTicks < cutoff)
            {
                Entries.TryRemove(pair);
            }
        }
    }

    private static string CreateKey(string providerId, string reasoningText)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(reasoningText));
        return string.Concat(providerId, "\u001f", Convert.ToHexString(hash));
    }

    private readonly record struct Entry(string Signature, long LastSeenTicks);
}
