using System.Text;
using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Worker;

internal static class Program
{
    private const string Slug = "deepseek";
    private const string DisplayName = "DeepSeek";

    public static async Task<int> Main(string[] args)
    {
        var slug = Slug;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--slug")
            {
                slug = args[i + 1];
                break;
            }
        }

        if (!string.Equals(slug, Slug, StringComparison.Ordinal))
        {
            await Console.Error.WriteLineAsync($"slug '{slug}' is not '{Slug}'.").ConfigureAwait(false);
            return 1;
        }

        using var client = new DeepSeekClient();
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        using var session = new WorkerSession(
            Console.OpenStandardInput(),
            Console.OpenStandardOutput(),
            Slug,
            DisplayName,
            HelloOk(),
            invocation => InvokeAsync(invocation, client),
            cancellation.Token);
        return await session.RunAsync().ConfigureAwait(false);
    }

    private static async Task InvokeAsync(WorkerInvocation invocation, DeepSeekClient client)
    {
        var ct = invocation.CancellationToken;
        string requestBody;
        try
        {
            var blobReader = new BlobReader(invocation.Context, invocation);
            requestBody = await RequestBuilder.BuildAsync(
                    invocation.Context.ModelId,
                    invocation.Context.RequestJson,
                    blobReader,
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException
            or ArgumentException or IOException or NotSupportedException)
        {
            if (!ct.IsCancellationRequested)
            {
                await invocation.SendTerminalAsync(
                        EventWriter.FailedWithMessage(
                            invocation.Context.InvocationId,
                            invocation.Context.Generation,
                            "ProviderRequestFailed",
                            "DeepSeek request could not be prepared."),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return;
        }

        try
        {
            var outputs = invocation.Context.UseNonStreamingResponse
                ? client.InvokeNonStreamingAsync(invocation.Context, requestBody, ct)
                : client.StreamAsync(invocation.Context, requestBody, ct);
            await foreach (var output in outputs.WithCancellation(ct).ConfigureAwait(false))
            {
                await invocation.SendEventAsync(output, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!invocation.TerminalSent && !ct.IsCancellationRequested)
            {
                await invocation.SendTerminalAsync(
                        EventWriter.Failed(
                            invocation.Context.InvocationId,
                            invocation.Context.Generation,
                            0,
                            ex.Message,
                            DisplayName),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    private static byte[] HelloOk() =>
        Encoding.UTF8.GetBytes(
            """{"type":"hello.ok","ipcVersion":3,"slug":"deepseek","protocol":"DeepSeek","capabilities":{"streaming":true,"toolCalling":true,"reasoning":true,"usage":true}}""");
}
