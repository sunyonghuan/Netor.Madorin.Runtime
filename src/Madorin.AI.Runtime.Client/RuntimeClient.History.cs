using System.Text.Json;
using Madorin.AI.Runtime.Contracts;

namespace Madorin.AI.Runtime.Client;

public sealed partial class RuntimeClient
{
    private bool _historyReader;

    private async ValueTask<JsonRpcResponse> ReadOnIsolatedControlAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        var options = _options with
        {
            HostInstanceId = Guid.NewGuid().ToString("N"), ExpectedRuntimeInstanceId = InstanceBinding.RuntimeInstanceId,
            ExpectedServerProcessId = InstanceBinding.RuntimeProcessId, EnableBackgroundHeartbeat = false,
            HostCallbacks = null, SkillSources = null, StartPolicy = RuntimeStartPolicy.AttachExisting
        };
        await using var reader = new RuntimeClient(options) { _historyReader = true };
        await reader.ConnectAsync(ct).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var response = reader.SendControlRpcAsync(method, parameters, lifetime.Token).AsTask();
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (!response.IsCompleted)
            {
                var tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
                if (await Task.WhenAny(response, tick).ConfigureAwait(false) == response) { break; }
                await tick.ConfigureAwait(false);
                await reader.HeartbeatAsync(lifetime.Token).ConfigureAwait(false);
            }
            return await response.ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsLegacyFrameGap(ex))
        {
            return new JsonRpcResponse("2.0", 0, Error: new JsonRpcError(-32099,
                "The legacy Runtime cannot transfer this history page. Update the Runtime CLI to read oversized records."));
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await ((Task)response).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static bool IsLegacyFrameGap(Exception exception)
    {
        for (Exception? error = exception; error is not null; error = error.InnerException)
        {
            if (error is InvalidDataException && error.Message.StartsWith("Authenticated frame sequence", StringComparison.Ordinal)) { return true; }
        }
        return false;
    }

    private async Task<SessionHistoryRoundsReadResult> ReadRoundFromMessagePagesAsync(SessionHistoryRoundsReadParameters parameters, CancellationToken ct)
    {
        var rounds = new Queue<List<SessionHistoryMessage>>();
        List<SessionHistoryMessage>? current = null;
        long? cursor = null;
        var hasOlder = false;
        while (true)
        {
            var page = await ReadSessionHistoryAsync(new SessionHistoryReadParameters(parameters.SessionId, cursor, 32,
                parameters.IncludeReasoning, parameters.IncludeToolCalls, parameters.BlobMode), ct).ConfigureAwait(false);
            foreach (var message in page.Messages)
            {
                if (message.Sequence >= parameters.BeforeSequence) { break; }
                if (message.Role == "user")
                {
                    current = [];
                    rounds.Enqueue(current);
                    if (rounds.Count > parameters.RoundCount) { rounds.Dequeue(); hasOlder = true; }
                }
                current?.Add(message);
            }
            if (page.NextCursor is not { } next || next >= parameters.BeforeSequence) { break; }
            if (next <= (cursor ?? 0)) { throw new InvalidDataException("History cursor did not advance."); }
            cursor = next;
        }
        return new([.. rounds.SelectMany(round => round)], rounds.TryPeek(out var first) ? first[0].Sequence : null, hasOlder);
    }
}
