using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.OpenAI.Worker;

internal static class Program
{
    private static readonly ResponsesProfile Profile = new(
        Slug: "openai",
        Protocol: "OpenAI",
        DisplayName: "OpenAI",
        DefaultBaseUrl: "https://api.openai.com/v1",
        RequireApiKey: true);

    public static Task<int> Main(string[] args) =>
        ResponsesWorkerHost.RunAsync(args, Profile);
}
