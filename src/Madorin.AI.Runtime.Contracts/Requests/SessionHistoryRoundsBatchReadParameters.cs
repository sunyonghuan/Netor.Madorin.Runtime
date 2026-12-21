namespace Madorin.AI.Runtime.Contracts;

/// <summary>
/// Reads the latest round of several sessions in one call. Each session returns at most one
/// round and only carries text content, so reasoning and tool bodies are not transferred.
/// </summary>
public sealed record SessionHistoryRoundsBatchReadParameters(
    string[] SessionIds);
