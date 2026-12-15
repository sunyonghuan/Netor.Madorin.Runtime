using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.Ollama.Worker;

internal static class Program
{
    private static readonly ChatCompletionsProfile Profile = new(
        Slug: "ollama",
        Protocol: "Ollama",
        DisplayName: "Ollama",
        DefaultBaseUrl: "http://localhost:11434/v1",
        RequireApiKey: false,
        IncludeUsageInStream: true);

    public static Task<int> Main(string[] args) =>
        ChatCompletionsWorkerHost.RunAsync(args, Profile);
}
