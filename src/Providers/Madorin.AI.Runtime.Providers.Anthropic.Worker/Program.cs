using Madorin.AI.Runtime.Providers.Worker.Shared;

var profile = new AnthropicMessagesProfile(
    "anthropic",
    "Anthropic",
    "Anthropic",
    "https://api.anthropic.com");

return await AnthropicMessagesWorkerHost.RunAsync(args, profile).ConfigureAwait(false);
