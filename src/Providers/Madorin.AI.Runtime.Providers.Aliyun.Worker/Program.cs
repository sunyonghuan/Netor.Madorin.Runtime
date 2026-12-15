using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.Aliyun.Worker;

internal static class Program
{
    private static readonly ChatCompletionsProfile Profile = new(
        Slug: "aliyun",
        Protocol: "Aliyun",
        DisplayName: "Aliyun",
        DefaultBaseUrl: "https://dashscope.aliyuncs.com/compatible-mode/v1",
        RequireApiKey: true,
        IncludeUsageInStream: true,
        UseVideoUrlContent: true,
        MaximumInlineVideoEncodedBytes: 10_000_000);

    public static Task<int> Main(string[] args) =>
        ChatCompletionsWorkerHost.RunAsync(args, Profile);
}
