using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>OpenAI 兼容和专用兼容 Worker 共用的入口编排。</summary>
internal static class ChatCompletionsWorkerHost
{
    public static async Task<int> RunAsync(string[] args, ChatCompletionsProfile profile)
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

        using var client = new ChatCompletionsClient();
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
        ChatCompletionsClient client,
        ChatCompletionsProfile profile)
    {
        var ct = invocation.CancellationToken;
        byte[] requestBody;
        try
        {
            var blobReader = new BlobReader(invocation.Context, invocation);
            requestBody = await ChatCompletionsRequestBuilder.BuildAsync(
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
        catch (CapabilityNotSupportedException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                await invocation.SendTerminalAsync(
                        EventWriter.FailedWithMessage(
                            invocation.Context.InvocationId,
                            invocation.Context.Generation,
                            "CapabilityNotSupported",
                            ex.Message,
                            retryable: false,
                            category: "capability"),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }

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
