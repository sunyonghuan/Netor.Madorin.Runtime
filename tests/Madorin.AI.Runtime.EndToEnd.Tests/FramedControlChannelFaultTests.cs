using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Transport.NamedPipes;

namespace Madorin.AI.Runtime.EndToEnd.Tests;

[TestClass]
public sealed class FramedControlChannelFaultTests
{
    [TestMethod]
    public async Task RemoteClose_CompletesPendingAndSetsTerminalError()
    {
        var (client, server) = await CreatePeersAsync().ConfigureAwait(false);
        await using var clientScope = client;

        server.SetRequestHandler(async (request, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new JsonRpcResponse("2.0", request.Id);
        });

        var pending = client.SendRequestAsync(
            "runtime.hang",
            null,
            TimeSpan.FromSeconds(5)).AsTask();
        await server.DisposeAsync().ConfigureAwait(false);

        try
        {
            await pending.ConfigureAwait(false);
            Assert.Fail("Expected the pending request to fail after the remote close.");
        }
        catch (Exception error)
        {
            Assert.IsTrue(IsTransportFailure(error), error.ToString());
        }

        await client.Completion.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        Assert.IsTrue(client.IsCompleted);
        Assert.IsNotNull(client.TerminalError);
    }

    [TestMethod]
    public async Task SendAfterRemoteClose_FailsWithoutHanging()
    {
        var (client, server) = await CreatePeersAsync().ConfigureAwait(false);
        await using var clientScope = client;
        await server.DisposeAsync().ConfigureAwait(false);

        try
        {
            await client.SendRequestAsync(
                "runtime.echo",
                null,
                TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            Assert.Fail("Expected send to fail after the remote close.");
        }
        catch (Exception error)
        {
            Assert.IsTrue(IsTransportFailure(error), error.ToString());
        }

        await client.Completion.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        Assert.IsTrue(client.IsCompleted);
    }

    private static bool IsTransportFailure(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is EndOfStreamException or IOException or ObjectDisposedException or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<(FramedControlChannel Client, FramedControlChannel Server)>
        CreatePeersAsync()
    {
        var pipeName = $"madorin.tests.fault.{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTransportTask = NamedPipeTransport.CreateServerAsync(pipeName, timeout.Token);
        var clientTransport = await NamedPipeTransport.ConnectAsync(pipeName, timeout.Token)
            .ConfigureAwait(false);
        var serverTransport = await serverTransportTask.ConfigureAwait(false);
        return (new FramedControlChannel(clientTransport), new FramedControlChannel(serverTransport));
    }
}
