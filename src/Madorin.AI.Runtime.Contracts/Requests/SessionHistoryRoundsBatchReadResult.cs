namespace Madorin.AI.Runtime.Contracts;

/// <summary>One session's latest round inside a batch read.</summary>
public sealed record SessionHistoryRoundsBatchItem(
    string SessionId,
    SessionHistoryMessage[] Messages);

/// <summary>
/// Latest rounds keyed by session. Sessions missing from the Runtime are omitted instead of
/// failing the call; a session that exists but has no messages is returned with an empty array.
/// </summary>
public sealed record SessionHistoryRoundsBatchReadResult(
    SessionHistoryRoundsBatchItem[] Items);
