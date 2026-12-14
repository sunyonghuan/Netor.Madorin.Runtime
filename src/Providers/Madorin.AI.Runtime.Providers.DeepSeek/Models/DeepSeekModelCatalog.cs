using Madorin.AI.Runtime.Providers.Abstractions;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Models;

/// <summary>
/// DeepSeek 官方模型目录。
/// 模型信息参考：https://platform.deepseek.com/api-docs/pricing
/// </summary>
public static class DeepSeekModelCatalog
{
    // ── DeepSeek 4.1 系列（当前官方公开模型）────────────────────────────────
    public static readonly ProviderModel DeepSeekV4Pro = new(
        "deepseek-v4-pro",
        "DeepSeek 4.1 Pro",
        Capabilities: new ProviderCapabilities(
            Streaming: true,
            ToolCalling: true,
            Reasoning: true,
            Usage: true));

    public static readonly ProviderModel DeepSeekFlash = new(
        "deepseek-flash",
        "DeepSeek Flash",
        Capabilities: new ProviderCapabilities(
            Streaming: true,
            ToolCalling: true,
            Reasoning: true,
            Usage: true));

    /// <summary>所有可用模型，按能力档位降序排列。</summary>
    public static readonly IReadOnlyList<ProviderModel> All =
    [
        DeepSeekV4Pro,
        DeepSeekFlash,
    ];

    /// <summary>缺省模型。</summary>
    public static readonly ProviderModel Default = DeepSeekV4Pro;
}
