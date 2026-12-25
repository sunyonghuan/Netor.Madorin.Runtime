namespace Madorin.AI.Runtime.Contracts;

public sealed record RunInvocationsListResult(
    RunInvocationItem[] Items,
    long? NextCursor,
    long RunLastSequence);