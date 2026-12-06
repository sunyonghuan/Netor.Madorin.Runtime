namespace Madorin.AI.Runtime.Contracts;

public sealed record UsageUpdatedEvent(
    string InvocationId,
    int? InputTokens,
    int? OutputTokens)
{
    public string? RequestId { get; init; }
    public string? ModelId { get; init; }
    public int? NestingLevel { get; init; }
}
