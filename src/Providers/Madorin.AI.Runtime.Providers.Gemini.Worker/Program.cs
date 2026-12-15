using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.Gemini.Worker;

internal static class Program
{
    private static readonly ChatCompletionsProfile Profile = new(
        Slug: "gemini",
        Protocol: "Gemini",
        DisplayName: "Gemini",
        DefaultBaseUrl: "https://generativelanguage.googleapis.com/v1beta/openai",
        RequireApiKey: true,
        IncludeUsageInStream: true);

    public static Task<int> Main(string[] args) =>
        ChatCompletionsWorkerHost.RunAsync(args, Profile);
}
