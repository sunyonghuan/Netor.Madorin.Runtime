using System.Text.Json;
using System.Threading.Channels;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Contracts.Serialization;
using Madorin.AI.Runtime.Entities;
using Madorin.AI.Runtime.Persistence.Files;
using Madorin.AI.Runtime.Providers.Abstractions;

namespace Madorin.AI.Runtime.Modes.Expert;

public sealed partial class ExpertModeOrchestrator
{
    private sealed record PreparedProjection(ContextProjectionBuilder.Result Projection, int UncoveredCount,
        bool CacheHit, string? Reason, long RetryAfter = 0)
    {
        /// <summary>摘要遇到可重试 Provider 错误时的退避时长。</summary>
        public static readonly TimeSpan TransientSummaryFailureBackoff = TimeSpan.FromSeconds(1);

        /// <summary>摘要遇到确定性失败时的退避时长；避免每轮工具调用都重试注定失败的摘要请求。</summary>
        public static readonly TimeSpan SummaryFailureBackoff = TimeSpan.FromSeconds(60);

        /// <summary>
        /// 再次触发压缩前至少要再累积到阈值所需的增量。
        /// 每轮工具调用至少新增 assistant + tool result 两条，因此检查点至少要高出 3 条，
        /// 才能保证两次压缩之间至少隔一轮；摘要失败后的重试同样受此约束。
        /// </summary>
        public long NextCountCheck(int threshold)
        {
            var safeThreshold = Math.Max(threshold, 1);
            var increment = Math.Max(3, safeThreshold - Math.Max(0, UncoveredCount));
            return (long)UncoveredCount + increment;
        }
    }

    private sealed record CompactionStage(string Phase, int Attempt = 1);

    private sealed class ProjectionOperation : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly Channel<CompactionStage> _events = Channel.CreateUnbounded<CompactionStage>(new() { SingleReader = true, SingleWriter = true });
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public ChannelReader<CompactionStage> Stages => _events.Reader;
        public Task<PreparedProjection> Result { get; }

        public ProjectionOperation(Func<Action<CompactionStage>, CancellationToken, Task<PreparedProjection>> prepare, CancellationToken ct)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Result = ExecuteAsync(prepare);
        }

        private async Task<PreparedProjection> ExecuteAsync(Func<Action<CompactionStage>, CancellationToken, Task<PreparedProjection>> prepare)
        {
            var started = false;
            try
            {
                var result = await prepare(stage => { started = true; _events.Writer.TryWrite(stage); }, _stop.Token).ConfigureAwait(false);
                if (started) { _events.Writer.TryWrite(new(result.RetryAfter != 0 ? "context-compaction-deferred" : "context-compaction-completed")); }
                return result;
            }
            catch
            {
                if (started) { _events.Writer.TryWrite(new(_stop.IsCancellationRequested ? "context-compaction-cancelled" : "context-compaction-failed")); }
                throw;
            }
            finally { _events.Writer.TryComplete(); }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                await ((Task)Result).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally { _stop.Dispose(); }
        }
    }

    private Task<RuntimeEventEnvelope> CreateCompactionStageAsync(string instanceId, string runId, long sequence,
        string operationId, CompactionStage stage) => CreateEnvelopeAsync(instanceId, runId, sequence, MessageTypes.RunStatusChanged,
            JsonSerializer.SerializeToElement(new RunStatusChangedEvent(runId, "Running") { Mode = RuntimeMode.Expert,
                Phase = stage.Phase, CurrentStep = operationId, CompletedUnits = stage.Attempt, TotalUnits = 3, UpdatedAt = DateTimeOffset.UtcNow },
                RuntimeJsonContext.Default.RunStatusChangedEvent), CancellationToken.None);

    private static string? FrameLimit(IRuntimeProviderAdapter provider, RuntimeProviderRequest request) =>
        provider is IProviderRequestSizeLimit limit ? limit.GetSizeViolation(request) : null;

    private async ValueTask<int> GetToolPreviewLimitAsync(IRuntimeProviderAdapter provider, RuntimeProviderRequest request,
        RuntimeProviderMessage system, RuntimeProviderMessage task, RuntimeProviderMessage calls, int inputLimit, int count, CancellationToken ct)
    {
        if (_toolResultBlobStore is null || inputLimit == int.MaxValue) { return _runtimeLimits.MaxInlineContentBytes; }
        var fixedInput = request with { Messages = [system, task, calls], HistoryMessageCount = 0 };
        var estimate = await provider.EstimateTokensAsync(fixedInput, ct).ConfigureAwait(false);
        var tokens = estimate.InputTokens ?? ProviderTokenEstimator.Estimate(fixedInput).InputTokens!.Value;
        var share = ((long)inputLimit - tokens - 64) * 2 / count;
        return (int)Math.Clamp(share, 1, _runtimeLimits.MaxInlineContentBytes);
    }

    private async ValueTask<(int Tokens, string Source)> EstimateInputAsync(RuntimeProviderRequest request, CancellationToken ct)
    {
        var estimate = await _provider.EstimateTokensAsync(request, ct).ConfigureAwait(false);
        return estimate.InputTokens is { } tokens
            ? (tokens, $"provider.{estimate.Accuracy.ToString().ToLowerInvariant()}")
            : (ProviderTokenEstimator.Estimate(request).InputTokens!.Value, "runtime.utf8-bytes/4");
    }

    private async Task<PreparedProjection> PrepareProjectionAsync(string sessionId, ExpertContextPolicy policy,
        int threshold, int triggerTokens, int tokenLimit, RuntimeProviderRequest request, string promptHash, string catalogVersion,
        Action<CompactionStage> report, CancellationToken ct)
    {
        var useSummary = IsSummaryStrategy(policy.Strategy);
        var system = request.Messages[0];
        RuntimeProviderRequest WithHistory(RuntimeProviderMessage[] messages) => request with
        {
            Messages = [system, .. messages],
            HistoryMessageCount = request.HistoryMessageCount == 0 ? messages.Length : messages.Length + 1
        };
        var cache = await _store.ReadCompactCacheAsync(sessionId, ct).ConfigureAwait(false);
        if (cache is not null && await _store.TryReadSummaryTailAsync(sessionId, cache, ct).ConfigureAwait(false) is { } tail
            && (!useSummary || tail.Count < threshold) && SummaryProjectionResolver.TryDecodeSummary(cache) is { } summary)
        {
            RuntimeProviderMessage[] all = [summary, .. tail.Select(SummaryProjectionResolver.ToMessage)];
            var estimate = await EstimateInputAsync(WithHistory(all), ct).ConfigureAwait(false);
            if (estimate.Tokens <= tokenLimit && FrameLimit(_provider, WithHistory(all)) is null)
            {
                return new(new(all, "Summary", checked((int)cache.CoveredThroughSequence), estimate.Tokens, estimate.Source),
                    tail.Count, true, null);
            }
        }

        var source = await _store.ReadCompactionSourceAsync(sessionId, cache, ct).ConfigureAwait(false);
        var resolved = SummaryProjectionResolver.Resolve(source, cache, promptHash, catalogVersion);
        var covered = checked((int)(resolved.Cache?.CoveredThroughSequence ?? 0));
        var uncovered = source.Records.Count - covered;
        var before = await EstimateInputAsync(WithHistory(resolved.Messages), ct).ConfigureAwait(false);
        var original = new ContextProjectionBuilder.Result(resolved.Messages, resolved.IsApplied ? "Summary" : "Full",
            covered, before.Tokens, before.Source);
        var frameViolation = FrameLimit(_provider, WithHistory(resolved.Messages));
        var overBudget = before.Tokens > tokenLimit || frameViolation is not null;
        var exceedsTriggerTokens = useSummary && before.Tokens >= triggerTokens;
        if (!overBudget && !exceedsTriggerTokens && (!useSummary || uncovered < threshold))
        {
            return new(original, uncovered, resolved.IsApplied, resolved.CacheMissReason);
        }

        if (!useSummary && !resolved.IsApplied)
        {
            var window = await ContextProjectionBuilder.BuildAsync(source.Records, tokenLimit,
                async (messages, token) =>
                {
                    var candidate = WithHistory(messages);
                    var count = await _provider.EstimateTokensAsync(candidate, token).ConfigureAwait(false);
                    return count.InputTokens is null ? ProviderTokenEstimator.Estimate(candidate) : count;
                }, messages => FrameLimit(_provider, WithHistory(messages)) is null, ct).ConfigureAwait(false);
            var estimate = await EstimateInputAsync(WithHistory(window.Messages), ct).ConfigureAwait(false);
            if (estimate.Tokens > tokenLimit || FrameLimit(_provider, WithHistory(window.Messages)) is not null)
            {
                throw new InvalidDataException($"context_budget_exhausted: The latest complete message/tool unit cannot fit ({estimate.Tokens}/{tokenLimit} tokens; {FrameLimit(_provider, WithHistory(window.Messages)) ?? "within transport limit"}).");
            }
            return new(window with { EstimatedTokens = estimate.Tokens, EstimateSource = estimate.Source }, uncovered, false, resolved.CacheMissReason);
        }

        var prefix = ResolveCompressiblePrefix(source, policy, tokenLimit);
        if (overBudget)
        {
            var tailExhaustsBudget = prefix <= covered;
            if (!tailExhaustsBudget)
            {
                var rawTail = resolved.Messages[^(source.Records.Count - prefix)..];
                tailExhaustsBudget = (await EstimateInputAsync(WithHistory(rawTail), ct).ConfigureAwait(false)).Tokens >= tokenLimit;
            }
            if (tailExhaustsBudget)
            {
                var minimalPrefix = SummaryProjectionResolver.GetCompressiblePrefixCount(source, 1);
                if (minimalPrefix > prefix)
                {
                    prefix = minimalPrefix;
                }
            }
        }
        if (prefix <= covered)
        {
            if (overBudget)
            {
                throw new InvalidDataException($"context_budget_exhausted: No additional historical prefix can be compacted safely ({before.Tokens}/{tokenLimit} tokens; {frameViolation ?? "within transport limit"}).");
            }
            return new(original, uncovered, resolved.IsApplied, resolved.CacheMissReason);
        }

        report(new("context-compacting"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(StrictConversationSummarizer.TotalTimeout);
        try
        {
            var providerId = string.IsNullOrWhiteSpace(policy.SummaryProviderId) ? request.ProviderId : policy.SummaryProviderId;
            var modelId = string.IsNullOrWhiteSpace(policy.SummaryModelId) ? request.ModelId : policy.SummaryModelId;
            var provider = providerId == request.ProviderId ? _provider : _providerResolver(providerId);
            ValidateCompactionModel(provider, modelId);
            var input = SummaryProjectionResolver.CreateSummaryInput(source, resolved, prefix);
            var attempts = new StrictConversationSummarizer.GenerationState(attempt => report(new("context-compacting-retry", attempt)), _nestedUsage.Enqueue);
            RuntimeProviderMessage[] messages;
            (int Tokens, string Source) after;
            while (true)
            {
                var nextSummary = await StrictConversationSummarizer.GenerateCoreAsync(provider, providerId, modelId,
                    input, null, attempts, deadline.Token).ConfigureAwait(false);
                messages = [nextSummary, .. source.Records.Skip(prefix).Select(SummaryProjectionResolver.ToMessage)];
                var candidate = WithHistory(messages);
                after = await EstimateInputAsync(candidate, deadline.Token).ConfigureAwait(false);
                var violation = FrameLimit(_provider, candidate);
                if (after.Tokens <= tokenLimit && violation is null && (after.Tokens < before.Tokens || frameViolation is not null)) { break; }
                var nextPrefix = SummaryProjectionResolver.GetCompressiblePrefixCount(source, 1);
                if (nextPrefix <= prefix)
                {
                    throw new InvalidDataException($"summary_not_reduced: The summary and latest complete unit cannot reduce the input enough ({after.Tokens}/{tokenLimit} tokens; {violation ?? "within transport limit"}).");
                }
                input = [nextSummary, .. source.Records.Skip(prefix).Take(nextPrefix - prefix).Select(SummaryProjectionResolver.ToMessage)];
                prefix = nextPrefix;
            }

            var projection = new ContextProjectionBuilder.Result(messages, "Summary", prefix, after.Tokens, after.Source);
            var historyRequest = new RuntimeProviderRequest(request.InvocationId, request.AgentId, request.ProviderId,
                request.ModelId, resolved.Messages, CancellationToken: deadline.Token);
            var oldHistory = await EstimateInputAsync(historyRequest, deadline.Token).ConfigureAwait(false);
            var newHistory = await EstimateInputAsync(historyRequest with { Messages = messages }, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            await WriteProjectionCacheAsync(sessionId, source,
                projection with { EstimatedTokens = newHistory.Tokens, EstimateSource = newHistory.Source }, oldHistory.Tokens,
                provider, providerId, modelId, CompactionCacheKeyFactory.ComputeContextPolicyHash(policy), promptHash,
                catalogVersion, resolved.CacheMissReason, deadline.Token).ConfigureAwait(false);
            return new(projection, source.Records.Count - prefix, false, "projection-rebuilt");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !policy.SummaryRequired && IsSummaryFailure(ex))
        {
            // 可重试的 Provider 错误保持短退避以便尽快恢复；确定性失败按长间隔退避，
            // 避免每次工具调用都重新发起注定失败的摘要请求。
            var backoff = IsRetryableSummaryFailure(ex)
                ? PreparedProjection.TransientSummaryFailureBackoff
                : PreparedProjection.SummaryFailureBackoff;
            var retryAfter = Environment.TickCount64 + (long)backoff.TotalMilliseconds;
            var reason = $"summary-failed:{DescribeSummaryFailure(ex)}";
            if (!overBudget) { return new(original, uncovered, resolved.IsApplied, reason, retryAfter); }
            var latestUser = source.Records.LastOrDefault(record => record.Role == RuntimeProviderRoles.User);
            var pinnedUser = latestUser is null ? null : SummaryProjectionResolver.ToMessage(latestUser);
            var history = resolved.IsApplied ? resolved.Messages[1..] : resolved.Messages;
            var window = await TryDeferredWindowAsync(_provider, request, [system], history, pinnedUser,
                resolved.IsApplied ? resolved.Messages[0] : null, tokenLimit, false, ct).ConfigureAwait(false);
            if (window is null)
            {
                throw new InvalidDataException($"context_budget_exhausted: The current task and latest complete unit cannot fit ({before.Tokens}/{tokenLimit} tokens; {frameViolation ?? "within transport limit"}). {ex.Message}", ex);
            }
            var after = await EstimateInputAsync(window, ct).ConfigureAwait(false);
            var kept = window.Messages.Skip(1).Count(message => !StrictConversationSummarizer.IsValidatedSummary(message));
            var projection = new ContextProjectionBuilder.Result(window.Messages[1..], "TailWindow", source.Records.Count - kept,
                after.Tokens, after.Source);
            // 安全窗口实际只保留了 kept 条，未覆盖数必须如实反映，否则下次检查点会被抬得过高而迟迟不再重试摘要。
            return new(projection, kept, false, $"summary-deferred-window:{DescribeSummaryFailure(ex)}", retryAfter);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The automatic compaction deadline elapsed.", ex);
        }
    }

    /// <summary>
    /// 优先按 token 预算保留尾部完整单元；显式配置尾部条数时退回按条数。
    /// token 预算默认取上下文窗口的 <see cref="ExpertContextPolicy.DefaultTailRatio"/>。
    /// </summary>
    private static int ResolveCompressiblePrefix(ConversationCompactionSource source, ExpertContextPolicy policy, int tokenLimit)
    {
        if (policy.TailMessageCount is > 0 && policy.TailTokens is null && policy.TailRatio is null)
        {
            return SummaryProjectionResolver.GetCompressiblePrefixCount(source, policy.TailMessageCount.Value);
        }

        var ratio = policy.TailRatio ?? ExpertContextPolicy.DefaultTailRatio;
        var budget = policy.TailTokens ?? (long)(tokenLimit * ratio);
        return SummaryProjectionResolver.GetCompressiblePrefixCountByTokens(
            source, Math.Max(0, budget), messages => ProviderTokenEstimator.Estimate(
                new RuntimeProviderRequest("tail-estimate", "session-compactor", "p", "m", messages)));
    }

    private static bool IsSummaryFailure(Exception error) => error is InvalidOperationException or InvalidDataException
        or KeyNotFoundException or TimeoutException or OperationCanceledException or HttpRequestException or IOException or RuntimeProviderException;

    private static bool IsRetryableSummaryFailure(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is SummaryProviderFailedException providerFailure)
            {
                return providerFailure.ProviderError.IsRetryable;
            }
        }
        return error is TimeoutException or OperationCanceledException or HttpRequestException or IOException;
    }

    /// <summary>提取摘要失败类别供诊断回显，不包含对话正文或凭证。</summary>
    private static string DescribeSummaryFailure(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is SummaryProviderFailedException providerFailure)
            {
                return $"provider:{providerFailure.ProviderError.Code}";
            }
        }
        var message = error.Message;
        var separator = message.IndexOf(':');
        var code = separator > 0 ? message[..separator] : message;
        return code.Length > 64 ? code[..64] : code;
    }

    private static async Task<RuntimeProviderRequest?> TryDeferredWindowAsync(IRuntimeProviderAdapter provider,
        RuntimeProviderRequest request, RuntimeProviderMessage[] fixedMessages, RuntimeProviderMessage[] history,
        RuntimeProviderMessage? pinnedUser, RuntimeProviderMessage? previousSummary, int limit, bool preserveHistoryCount, CancellationToken ct)
    {
        var units = ContextProjectionBuilder.BuildAtomicMessageUnits(history);
        var latestUserIndex = -1;
        for (var index = units.Count - 1; index >= 0; index--)
        {
            if (units[index][0].Role == RuntimeProviderRoles.User) { latestUserIndex = index; break; }
        }
        RuntimeProviderRequest Candidate(int start, RuntimeProviderMessage? summary)
        {
            var messages = new List<RuntimeProviderMessage>(fixedMessages);
            if (summary is not null) { messages.Add(summary); }
            if (pinnedUser is not null && start > latestUserIndex) { messages.Add(pinnedUser); }
            for (var index = start; index < units.Count; index++) { messages.AddRange(units[index]); }
            var historyCount = preserveHistoryCount ? request.HistoryMessageCount
                : request.HistoryMessageCount == 0 ? messages.Count - 1 : messages.Count;
            return request with { Messages = [.. messages], HistoryMessageCount = historyCount };
        }
        async ValueTask<bool> FitsAsync(RuntimeProviderRequest candidate)
        {
            var estimate = await provider.EstimateTokensAsync(candidate, ct).ConfigureAwait(false);
            return (estimate.InputTokens ?? ProviderTokenEstimator.Estimate(candidate).InputTokens) <= limit && FrameLimit(provider, candidate) is null;
        }

        var last = Math.Max(0, units.Count - 1);
        var best = Candidate(last, previousSummary);
        if (!await FitsAsync(best).ConfigureAwait(false))
        {
            if (previousSummary is null) { return null; }
            previousSummary = null;
            best = Candidate(last, null);
            if (!await FitsAsync(best).ConfigureAwait(false)) { return null; }
        }
        var low = 0;
        var high = last - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var candidate = Candidate(middle, previousSummary);
            if (await FitsAsync(candidate).ConfigureAwait(false)) { best = candidate; high = middle - 1; }
            else { low = middle + 1; }
        }
        return best;
    }
}
