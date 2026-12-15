using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.GLM.Worker;

internal static class Program
{
    private static readonly ChatCompletionsProfile Profile = new(
        Slug: "glm",
        Protocol: "GLM",
        DisplayName: "GLM",
        DefaultBaseUrl: null,
        RequireApiKey: true,
        IncludeUsageInStream: true);

    public static Task<int> Main(string[] args) =>
        ChatCompletionsWorkerHost.RunAsync(args, Profile);
}
