using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.Kimi.Worker;

internal static class Program
{
    private static readonly ChatCompletionsProfile Profile = new(
        Slug: "kimi",
        Protocol: "Kimi",
        DisplayName: "Kimi",
        DefaultBaseUrl: "https://api.moonshot.cn/v1",
        RequireApiKey: true,
        IncludeUsageInStream: true,
        Reasoning: true,
        InjectThinkingEnabled: true,
        MarkAssistantToolCallsPartial: true,
        OmitEmptyTextParts: true,
        DefaultMaxTools: 128);

    public static Task<int> Main(string[] args) =>
        ChatCompletionsWorkerHost.RunAsync(args, Profile);
}
