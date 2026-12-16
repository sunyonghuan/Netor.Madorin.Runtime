using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>Anthropic Messages Lite Worker 的启动、slug 校验、会话与请求准备编排。</summary>
internal static class AnthropicMessagesWorkerHost
{
    public static async Task<int> RunAsync(string[] args, AnthropicMessagesProfile profile)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(profile);
        var slug = profile.Slug;
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], "--slug", StringComparison.Ordinal))
            {
                slug = args[index + 1];
                break;
            }
        }

        if (!string.Equals(slug, profile.Slug, StringComparison.Ordinal))
        {
            await Console.Error.WriteLineAsync($"slug '{slug}' is not '{profile.Slug}'.")
                .ConfigureAwait(false);
            return 1;
        }

        using var client = new AnthropicMessagesClient();
        using var cancellation = new CancellationTokenSource();
        void HandleCancel(object? sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        }

        Console.CancelKeyPress += HandleCancel;
        try
        {
            using var session = new WorkerSession(
                Console.OpenStandardInput(),
                Console.OpenStandardOutput(),
                profile.Slug,
                profile.DisplayName,
                profile.BuildHelloOk(),
                invocation => InvokeAsync(invocation, client, profile),
                cancellation.Token);
            return await session.RunAsync().ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= HandleCancel;
        }
    }

    private static async Task InvokeAsync(
        WorkerInvocation invocation,
        AnthropicMessagesClient client,
        AnthropicMessagesProfile profile)
    {
        var ct = invocation.CancellationToken;
        byte[] requestBody;
        try
        {
            var blobReader = new BlobReader(invocation.Context, invocation);
            requestBody = await AnthropicMessagesRequestBuilder.BuildAsync(
                    invocation.Context,
                    profile,
                    blobReader,
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is JsonException
            or InvalidDataException
            or NotSupportedException
            or InvalidOperationException
            or ArgumentException
            or IOException)
        {
            if (!ct.IsCancellationRequested)
            {
                await invocation.SendTerminalAsync(
                        EventWriter.FailedWithMessage(
                            invocation.Context.InvocationId,
                            invocation.Context.Generation,
                            "ProviderRequestFailed",
                            $"{profile.DisplayName} request could not be prepared.",
                            retryable: false),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return;
        }

        await client.InvokeAsync(invocation, profile, requestBody, ct).ConfigureAwait(false);
    }
}
