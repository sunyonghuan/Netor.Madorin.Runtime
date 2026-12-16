using System.Text.Json;
using Madorin.AI.Runtime.Contracts.Serialization;
using Madorin.AI.Runtime.Persistence.Files;
using Madorin.AI.Runtime.Providers.Abstractions;

namespace Madorin.AI.Runtime.Modes.Expert;

/// <summary>Resolves a validated summary and every canonical message after its coverage boundary.</summary>
public static class SummaryProjectionResolver
{
    public static Resolution Resolve(
        ConversationCompactionSource source,
        ConversationCompactCacheV1? cache,
        string? agentPromptHash = null,
        string? toolCatalogVersion = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var reason = CompactionCacheKeyFactory.ValidateSummaryPrefix(
            cache, source, agentPromptHash, toolCatalogVersion);
        if (reason is not null)
        {
            return new Resolution(null, source.Records.Select(ToMessage).ToArray(), reason);
        }

        var summary = TryDecodeSummary(cache!);
        return summary is null
            ? new Resolution(null, source.Records.Select(ToMessage).ToArray(), "summary-invalid")
            : new Resolution(cache, [summary, .. source.Records.Where(record => record.Sequence > cache!.CoveredThroughSequence).Select(ToMessage)], null);
    }

    internal static RuntimeProviderMessage? TryDecodeSummary(ConversationCompactCacheV1 cache)
    {
        try
        {
            var summary = cache.ProjectionMessages.Select(message => new RuntimeProviderMessage(
                message.Role,
                message.Content.Deserialize(RuntimeJsonContext.Default.ContentBlockArray)
                    ?? throw new JsonException("Summary content is missing."))).ToArray();
            return summary.Length == 1 && StrictConversationSummarizer.IsValidatedSummary(summary[0]) ? summary[0] : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Expands the raw tail outward so tool calls and their results cannot be split.</summary>
    public static int GetCompressiblePrefixCount(ConversationCompactionSource source, int rawTailSize)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(rawTailSize);
        var tailCount = rawTailSize == 0 ? 0
            : ContextProjectionBuilder.BuildTailWindow(source.Records, rawTailSize).Length;
        return Math.Max(0, source.Records.Count - tailCount);
    }

    /// <summary>
    /// 按 token 预算从后往前保留完整的工具单元，返回可压缩的前缀条数。
    /// 至少保留最后一个单元，避免把当前任务整体压进摘要。
    /// </summary>
    public static int GetCompressiblePrefixCountByTokens(
        ConversationCompactionSource source,
        long tailTokenBudget,
        Func<RuntimeProviderMessage[], ProviderTokenEstimate> estimator)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(estimator);
        ArgumentOutOfRangeException.ThrowIfNegative(tailTokenBudget);
        var records = source.Records.Select(ToMessage).ToArray();
        var units = ContextProjectionBuilder.BuildAtomicMessageUnits(records);
        var keptMessages = new List<RuntimeProviderMessage>();
        for (var index = units.Count - 1; index >= 0; index--)
        {
            var unitMessages = units[index];
            var candidate = new RuntimeProviderMessage[keptMessages.Count + unitMessages.Length];
            unitMessages.CopyTo(candidate, 0);
            keptMessages.CopyTo(candidate, unitMessages.Length);
            var tokens = estimator(candidate).InputTokens ?? 0;
            if (keptMessages.Count > 0 && tokens > tailTokenBudget)
            {
                break;
            }

            keptMessages.InsertRange(0, unitMessages);
            if (tokens >= tailTokenBudget)
            {
                break;
            }
        }

        return Math.Max(0, source.Records.Count - keptMessages.Count);
    }

    public static RuntimeProviderMessage[] CreateSummaryInput(
        ConversationCompactionSource source, Resolution resolution, int prefixCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(prefixCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefixCount, source.Records.Count);
        var covered = resolution.Cache?.CoveredThroughSequence ?? 0;
        if (prefixCount == 0 || source.Records[prefixCount - 1].Sequence < covered)
        {
            return source.Records.Take(prefixCount).Select(ToMessage).ToArray();
        }
        return [.. resolution.IsApplied ? resolution.Messages.Take(1) : [],
            .. source.Records.Take(prefixCount).Where(record => record.Sequence > covered).Select(ToMessage)];
    }

    public static RuntimeProviderMessage ToMessage(ConversationRecordV1 record) => new(record.Role,
        record.Content.Deserialize(RuntimeJsonContext.Default.ContentBlockArray)
            ?? throw new InvalidDataException("A conversation record has no content."));

    public sealed record Resolution(ConversationCompactCacheV1? Cache,
        RuntimeProviderMessage[] Messages, string? CacheMissReason)
    {
        public bool IsApplied => Cache is not null;
    }
}
