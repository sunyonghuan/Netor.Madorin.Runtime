namespace Madorin.AI.Runtime.Entities;

/// <summary>invocation_snapshots 表的一行；Snapshot 反序列化失败时为 null。</summary>
public sealed record RunInvocationSnapshotEntry(
    string InvocationId,
    string RunId,
    string SessionId,
    InvocationSnapshot? Snapshot,
    DateTimeOffset StartedAt,
    long RowId);