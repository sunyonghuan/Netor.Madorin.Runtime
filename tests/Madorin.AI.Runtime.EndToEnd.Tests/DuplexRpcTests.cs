using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Transport.NamedPipes;
using System.Security.Cryptography;

namespace Madorin.AI.Runtime.EndToEnd.Tests;

[TestClass]
public sealed class DuplexRpcTests
{
    [TestMethod]
    public async Task AuthenticatedFrame_RejectedWritePreservesSequenceAtExactPayloadLimit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        const int frameLimit = 256;
        var pipe = $"madorin.tests.frame-budget.{Guid.NewGuid():N}";
        var accept = NamedPipeTransport.CreateServerAsync(pipe, frameLimit, timeout.Token);
        await using var client = await NamedPipeTransport.ConnectAsync(pipe, frameLimit, timeout.Token);
        await using var server = await accept;
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var sender = new AuthenticatedFrameChannel(server, key, "runtime", "host");
        using var receiver = new AuthenticatedFrameChannel(client, key, "host", "runtime");
        var largest = new byte[frameLimit - AuthenticatedFrameChannel.EnvelopeOverhead];
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await sender.SendFrameAsync(new byte[largest.Length + 1], timeout.Token));
        var received = receiver.ReceiveFrameAsync(timeout.Token).AsTask();
        await sender.SendFrameAsync(largest, timeout.Token);
        CollectionAssert.AreEqual(largest, (await received).ToArray());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AuthenticatedFrame_ConcurrentReceiversRespectSequence()
    {
        var pipeName = $"madorin.tests.auth-frame.{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTransportTask = NamedPipeTransport.CreateServerAsync(pipeName, timeout.Token);
        await using var senderTransport = await NamedPipeTransport.ConnectAsync(
            pipeName,
            timeout.Token);
        await using var receiverTransport = await serverTransportTask;
        var key = RandomNumberGenerator.GetBytes(32);
        var keyText = Convert.ToBase64String(key);
        using var sender = new AuthenticatedFrameChannel(
            senderTransport,
            keyText,
            "client",
            "server");
        using var receiver = new AuthenticatedFrameChannel(
            receiverTransport,
            keyText,
            "server",
            "client");
        var payloads = Enumerable.Range(0, 64)
            .Select(static value => BitConverter.GetBytes(value))
            .ToArray();
        var receiveTasks = payloads
            .Select(_ => receiver.ReceiveFrameAsync(timeout.Token).AsTask())
            .ToArray();
        var sendTasks = payloads
            .Select(payload => sender.SendFrameAsync(payload, timeout.Token).AsTask())
            .ToArray();

        await Task.WhenAll(sendTasks).ConfigureAwait(false);
        var received = await Task.WhenAll(receiveTasks).ConfigureAwait(false);

        CollectionAssert.AreEquivalent(
            payloads.Select(static value => BitConverter.ToInt32(value)).ToArray(),
            received.Select(static frame => BitConverter.ToInt32(frame.Span)).ToArray());
    }

    [TestMethod]
    public async Task DuplexPeer_NestedReverseRequest_DoesNotDeadlock()
    {
        var (client, server) = await CreatePeersAsync().ConfigureAwait(false);
        await using var clientScope = client;
        await using var serverScope = server;

        client.SetRequestHandler((request, _) => ValueTask.FromResult(
            new JsonRpcResponse(
                "2.0",
                request.Id,
                ParseElement("""{"answer":"from-client"}"""))));
        server.SetRequestHandler(async (request, ct) =>
        {
            var reverse = await server.SendRequestAsync(
                "host.reverse",
                ParseElement("""{"value":7}"""),
                TimeSpan.FromSeconds(2),
                ct).ConfigureAwait(false);
            return new JsonRpcResponse("2.0", request.Id, reverse.Result);
        });

        var response = await client.SendRequestAsync(
            "runtime.outer",
            ParseElement("""{"value":1}"""),
            TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        Assert.IsNull(response.Error);
        Assert.AreEqual("from-client", response.Result?.GetProperty("answer").GetString());
    }

    [TestMethod]
    public async Task DuplexPeer_ConcurrentRequests_AreCorrelatedById()
    {
        var (client, server) = await CreatePeersAsync().ConfigureAwait(false);
        await using var clientScope = client;
        await using var serverScope = server;

        server.SetRequestHandler(async (request, ct) =>
        {
            var value = request.Params?.GetProperty("value").GetInt32() ?? -1;
            await Task.Delay(value % 3, ct).ConfigureAwait(false);
            return new JsonRpcResponse(
                "2.0",
                request.Id,
                ParseElement($$"""{"value":{{value}}}"""));
        });

        var tasks = Enumerable.Range(0, 32)
            .Select(value => client.SendRequestAsync(
                    "runtime.echo",
                    ParseElement($$"""{"value":{{value}}}"""),
                    TimeSpan.FromSeconds(2))
                .AsTask())
            .ToArray();
        var responses = await Task.WhenAll(tasks).ConfigureAwait(false);

        CollectionAssert.AreEquivalent(
            Enumerable.Range(0, 32).ToArray(),
            responses.Select(response => response.Result!.Value.GetProperty("value").GetInt32())
                .ToArray());
    }

    [TestMethod]
    public async Task DuplexPeer_RequestTimeout_CompletesDeterministically()
    {
        var (client, server) = await CreatePeersAsync().ConfigureAwait(false);
        await using var clientScope = client;
        await using var serverScope = server;

        server.SetRequestHandler(async (request, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new JsonRpcResponse("2.0", request.Id);
        });

        await Assert.ThrowsExactlyAsync<TimeoutException>(async () =>
            await client.SendRequestAsync(
                "runtime.timeout",
                null,
                TimeSpan.FromMilliseconds(50)).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task CancelledChunkedResponse_DoesNotAffectNextRequest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pipe = $"madorin.tests.chunks.{Guid.NewGuid():N}";
        var accept = NamedPipeTransport.CreateServerAsync(pipe, timeout.Token);
        await using var client = new FramedControlChannel(await NamedPipeTransport.ConnectAsync(pipe, timeout.Token));
        await using var server = await accept;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var abandoned = client.SendRequestAcceptingChunksAsync("history", null, cancel.Token).AsTask();
        var id = await ReadRequestIdAsync(server, timeout.Token);
        var bytes = Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id}},"result":true}""");
        await server.SendFrameAsync(EncodeChunk(id, bytes.Length, 0, bytes.AsSpan(0, 8)), timeout.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => abandoned);
        var next = client.SendRequestAsync("heartbeat", null, timeout.Token).AsTask();
        var nextId = await ReadRequestIdAsync(server, timeout.Token);
        await server.SendFrameAsync(EncodeChunk(id, bytes.Length, 8, bytes.AsSpan(8)), timeout.Token);
        await server.SendFrameAsync(Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{nextId}},"result":true}"""), timeout.Token);
        Assert.IsTrue((await next).Result!.Value.GetBoolean());
    }

    [TestMethod]
    public async Task DiscontinuousResponseChunk_FailsPendingRequest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pipe = $"madorin.tests.chunks.{Guid.NewGuid():N}";
        var accept = NamedPipeTransport.CreateServerAsync(pipe, timeout.Token);
        await using var client = new FramedControlChannel(await NamedPipeTransport.ConnectAsync(pipe, timeout.Token));
        await using var server = await accept;
        var request = client.SendRequestAcceptingChunksAsync("history", null, timeout.Token).AsTask();
        var id = await ReadRequestIdAsync(server, timeout.Token);
        await server.SendFrameAsync(EncodeChunk(id, 12, 1, "{}"u8), timeout.Token);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => request);
    }

    private static async Task<long> ReadRequestIdAsync(NamedPipeTransport server, CancellationToken ct)
    {
        using var request = JsonDocument.Parse(await server.ReceiveFrameAsync(ct));
        return request.RootElement.GetProperty("id").GetInt64();
    }

    private static byte[] EncodeChunk(long id, int total, int offset, ReadOnlySpan<byte> data)
    {
        var frame = new byte[20 + data.Length];
        "MRC1"u8.CopyTo(frame);
        BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(4), id);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(12), total);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(16), offset);
        data.CopyTo(frame.AsSpan(20));
        return frame;
    }

    private static async Task<(FramedControlChannel Client, FramedControlChannel Server)>
        CreatePeersAsync()
    {
        var pipeName = $"madorin.tests.duplex.{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTransportTask = NamedPipeTransport.CreateServerAsync(pipeName, timeout.Token);
        var clientTransport = await NamedPipeTransport.ConnectAsync(pipeName, timeout.Token)
            .ConfigureAwait(false);
        var serverTransport = await serverTransportTask.ConfigureAwait(false);
        return (new FramedControlChannel(clientTransport), new FramedControlChannel(serverTransport));
    }

    private static JsonElement ParseElement(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
