using System.Text.Json.Serialization;

namespace Madorin.AI.Runtime.Contracts;

public sealed record RuntimeLimits(
    int MaxControlMessageBytes = 1048576,
    int MaxEventFrameBytes = 4194304,
    int MaxInlineContentBytes = 65536,
    long MaxBlobBytes = 1073741824L,
    long MaxBlobBytesPerRun = 4294967296L,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? MaxToolRounds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? MaxToolCallsPerRound = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? MaxToolResultBytesPerInvocation = null,
    /// <summary>并行子 Agent 作业池的并发上限；null 使用默认值。</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? MaxParallelAgentJobs = null,
    /// <summary>并行子 Agent 作业允许的最大超时毫秒数；null 表示不限制。</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? MaxAgentJobTimeoutMs = null);
