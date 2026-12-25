using System.Text.Json.Serialization;

namespace Madorin.AI.Runtime.Contracts;

public sealed record RuntimeCapabilities(
    bool Streaming = true,
    bool ToolCalling = true,
    bool BlobTransfer = true,
    bool MultiRun = true,
    bool SessionResume = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? ReverseRpc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? ToolCatalog = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? ToolPermissions = null,
    SkillsCapabilities? Skills = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HistoryResponseChunks { get; init; }

    /// <summary>为 true 时支持 run.invocations.list 控制面查询。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RunInvocationsList { get; init; }
}