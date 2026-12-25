namespace Madorin.AI.Runtime.Contracts;

/// <summary>按 Run 分页列出已持久化的 Invocation 快照。</summary>
public sealed record RunInvocationsListParameters(
    string RunId,
    long? Cursor = null,
    int PageSize = 100);