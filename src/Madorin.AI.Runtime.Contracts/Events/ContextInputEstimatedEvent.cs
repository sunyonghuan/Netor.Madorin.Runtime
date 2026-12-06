namespace Madorin.AI.Runtime.Contracts;

public sealed record ContextInputEstimatedEvent(string InvocationId, int EstimatedTokens, string EstimateSource);
