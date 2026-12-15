using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.AzureOpenAI.Worker;

internal static class Program
{
    private static readonly ChatCompletionsProfile Profile = new(
        Slug: "azure-openai",
        Protocol: "Azure OpenAI",
        DisplayName: "Azure OpenAI",
        DefaultBaseUrl: null,
        RequireApiKey: true,
        IncludeUsageInStream: true,
        DefaultAuthenticationHeader: "api-key",
        EndpointMode: ChatCompletionsEndpointMode.AzureDeployment,
        DefaultApiVersion: "2024-10-21");

    public static Task<int> Main(string[] args) =>
        ChatCompletionsWorkerHost.RunAsync(args, Profile);
}
