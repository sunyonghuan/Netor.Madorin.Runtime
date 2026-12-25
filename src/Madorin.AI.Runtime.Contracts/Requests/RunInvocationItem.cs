namespace Madorin.AI.Runtime.Contracts;

/// <summary>一个 Run 内已持久化的 Invocation 快照的查询视图。</summary>
public sealed record RunInvocationItem(
    string RunId,
    string SessionId,
    string InvocationId,
    string? ParentInvocationId,
    string Kind,
    string Mode,
    string Status,
    DateTimeOffset? StartedAt);