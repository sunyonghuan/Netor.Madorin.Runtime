using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Providers.Worker.Shared;

namespace Madorin.AI.Runtime.Providers.DeepSeek.Worker;

internal static class Program
{
    private const string Protocol = "DeepSeek";
    private const string Slug = "deepseek";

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

        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
        var helloCompleted = false;
        while (!cancellation.IsCancellationRequested)
        {
            (byte[] Buffer, int Length)? frame;
            try
            {
                frame = await FrameCodec.ReadAsync(stdin, cancellation.Token).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                return helloCompleted ? 0 : 1;
            }
            catch (IOException)
            {
                return helloCompleted ? 0 : 1;
            }
            catch (InvalidDataException)
            {
                return 2;
            }

            if (frame is null)
            {
                return helloCompleted ? 0 : 1;
            }

            var body = frame.Value.Buffer.AsMemory(0, frame.Value.Length);
            switch (FrameReader.ReadType(body.Span))
            {
                case FrameTypes.Hello:
                    await WriteAsync(stdout, HelloOk(), CancellationToken.None).ConfigureAwait(false);
                    helloCompleted = true;
                    break;
                case FrameTypes.Ping:
                    await WriteAsync(stdout, Pong(body.Span), CancellationToken.None).ConfigureAwait(false);
                    break;
                case FrameTypes.Invoke:
                    await InvokeAsync(client, stdin, stdout, body, cancellation.Token).ConfigureAwait(false);
                    break;
                case FrameTypes.Shutdown:
                    return 0;
                default:
                    // cancel、blob.read、blob.write 等帧由宿主控制流使用，Lite 模式下不需要回复。
                    break;
            }
        }

        return 0;
    }

    private static async Task InvokeAsync(
        DeepSeekClient client,
        Stream stdin,
        Stream stdout,
        ReadOnlyMemory<byte> frame,
        CancellationToken ct)
    {
        InvokeContext? context;
        string requestBody;
        try
        {
            context = FrameReader.ReadInvoke(frame.Span);
            if (context is null)
            {
                await WriteAsync(stdout, EventWriter.Failed("unknown", null, 400, "Malformed invoke frame.", "DeepSeek"), ct).ConfigureAwait(false);
                return;
            }

            requestBody = await RequestBuilder.BuildAsync(
                    context.ModelId,
                    context.RequestJson,
                    new BlobReader(stdin, stdout, context),
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or IOException or NotSupportedException)
        {
            await WriteAsync(stdout, EventWriter.Failed("unknown", null, 400, "Malformed invoke frame.", "DeepSeek"), ct).ConfigureAwait(false);
            return;
        }

        try
        {
            var outputs = context.UseNonStreamingResponse
                ? client.InvokeNonStreamingAsync(context, requestBody, ct)
                : client.StreamAsync(context, requestBody, ct);
            await foreach (var output in outputs.ConfigureAwait(false))
            {
                await WriteAsync(stdout, output, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await WriteAsync(stdout, EventWriter.Failed(context.InvocationId, context.Generation, 0, ex.Message, "DeepSeek"), CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private static byte[] HelloOk() =>
        Encoding.UTF8.GetBytes(
            """{"type":"hello.ok","ipcVersion":3,"slug":"deepseek","protocol":"DeepSeek","capabilities":{"streaming":true,"toolCalling":true,"reasoning":true,"usage":true}}""");

    private static byte[] Pong(ReadOnlySpan<byte> pingFrame)
    {
        var id = FrameReader.ReadStringProperty(pingFrame, "id") ?? string.Empty;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "pong");
            writer.WriteString("id", id);
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }

    private static async Task WriteAsync(Stream stdout, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        await FrameCodec.WriteAsync(stdout, body, ct).ConfigureAwait(false);
    }
}
