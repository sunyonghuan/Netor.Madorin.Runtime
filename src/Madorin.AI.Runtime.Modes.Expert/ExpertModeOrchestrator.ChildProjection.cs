using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;

namespace Madorin.AI.Runtime.Modes.Expert;

public sealed partial class ExpertModeOrchestrator
{
    private async Task<(RuntimeProviderRequest Request, long RetryAfter)> PrepareChildRequestAsync(
        IRuntimeProviderAdapter provider, RuntimeProviderRequest request, ExpertContextPolicy policy,
        ContextTokenBudget budget, long retryAfter, CancellationToken ct)
    {
        async ValueTask<(int Tokens, string? Frame)> MeasureAsync(RuntimeProviderRequest candidate, CancellationToken token)
        {
            var estimate = await provider.EstimateTokensAsync(candidate, token).ConfigureAwait(false);
            return (estimate.InputTokens ?? ProviderTokenEstimator.Estimate(candidate).InputTokens!.Value, FrameLimit(provider, candidate));
        }

        var before = await MeasureAsync(request, ct).ConfigureAwait(false);
        var exceeds = before.Tokens > budget.InputLimit || before.Frame is not null;
        var useSummary = IsSummaryStrategy(policy.Strategy);
        var history = request.Messages[2..];
        var threshold = policy.TriggerMessageCount is > 0 ? policy.TriggerMessageCount.Value : ExpertContextPolicy.DefaultTriggerMessageCount;
        if (!exceeds && (!useSummary || (history.Length < threshold && retryAfter == 0) || Environment.TickCount64 < retryAfter))
        {
            return (request, retryAfter);
        }
        var units = ContextProjectionBuilder.BuildAtomicMessageUnits(history);
        var minimumTail = units.Count > 0 ? units[^1].Length : 0;
        var tail = minimumTail;
        for (var index = units.Count - 2; index >= 0 && tail < (policy.TailMessageCount ?? 8); index--)
        {
            tail += units[index].Length;
        }
        if (exceeds && tail == history.Length) { tail = minimumTail; }
        RuntimeProviderRequest WithTail(int count, RuntimeProviderMessage? summary = null) => request with
        {
            Messages = [.. request.Messages.Take(2), .. summary is null ? Array.Empty<RuntimeProviderMessage>() : [summary], .. history.TakeLast(count)]
        };
        if (useSummary && tail < history.Length)
        {
            try
            {
                var providerId = string.IsNullOrWhiteSpace(policy.SummaryProviderId) ? request.ProviderId : policy.SummaryProviderId;
                var modelId = string.IsNullOrWhiteSpace(policy.SummaryModelId) ? request.ModelId : policy.SummaryModelId;
                var summarizer = providerId == request.ProviderId ? provider
                    : providerId == _provider.ProviderId ? _provider : _providerResolver(providerId);
                ValidateCompactionModel(summarizer, modelId);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(StrictConversationSummarizer.TotalTimeout);
                var state = new StrictConversationSummarizer.GenerationState(static _ => { }, _nestedUsage.Enqueue);
                var material = history[..^tail];
                while (true)
                {
                    var summary = await StrictConversationSummarizer.GenerateCoreAsync(summarizer, providerId, modelId,
                        material, null, state, deadline.Token).ConfigureAwait(false);
                    var candidate = WithTail(tail, summary);
                    var after = await MeasureAsync(candidate, deadline.Token).ConfigureAwait(false);
                    if (after.Tokens <= budget.InputLimit && after.Frame is null && (after.Tokens < before.Tokens || before.Frame is not null))
                    {
                        return (candidate, 0);
                    }
                    if (tail == minimumTail) { break; }
                    material = [summary, .. history.AsSpan(history.Length - tail, tail - minimumTail)];
                    tail = minimumTail;
                }
                throw new InvalidDataException("summary_not_reduced: Child summary and its latest tool unit did not fit.");
            }
            catch (Exception ex) when (!policy.SummaryRequired && !ct.IsCancellationRequested && IsSummaryFailure(ex))
            {
                var backoff = IsRetryableSummaryFailure(ex)
                    ? PreparedProjection.TransientSummaryFailureBackoff
                    : PreparedProjection.SummaryFailureBackoff;
                var deferred = Environment.TickCount64 + (long)backoff.TotalMilliseconds;
                if (!exceeds) { return (request, deferred); }
                var window = await TryDeferredWindowAsync(provider, request, request.Messages[..2], history,
                    null, null, budget.InputLimit, true, ct).ConfigureAwait(false);
                if (window is not null) { return (window, deferred); }
            }
        }
        if (!exceeds) { return (request, retryAfter); }
        if (!useSummary && units.Count > 1)
        {
            var remaining = history.Length;
            foreach (var unit in units.Take(units.Count - 1))
            {
                remaining -= unit.Length;
                var candidate = WithTail(remaining);
                var measured = await MeasureAsync(candidate, ct).ConfigureAwait(false);
                if (measured.Tokens <= budget.InputLimit && measured.Frame is null) { return (candidate, 0); }
            }
        }
        throw new InvalidDataException($"context_budget_exhausted: The child task and latest complete unit do not fit ({before.Tokens}/{budget.InputLimit} tokens; {before.Frame ?? "within transport limit"}).");
    }
}
