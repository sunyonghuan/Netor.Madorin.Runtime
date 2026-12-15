using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.OpenAICompatible.Worker;

internal static class Program
{
    private static readonly ChatCompletionsProfile Profile = new(
        Slug: "openai-compatible",
        Protocol: "OpenAI Compatible",
        DisplayName: "OpenAI Compatible",
        DefaultBaseUrl: "https://api.openai.com/v1",
        RequireApiKey: true,
        IncludeUsageInStream: true);

    public static Task<int> Main(string[] args) =>
        ChatCompletionsWorkerHost.RunAsync(args, Profile);
}
