using System.Text.Json;

namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// Worker 的并发帧会话：单一 stdin 读循环分发 hello/ping/invoke/cancel/blob/shutdown，
/// 各调用独立执行与取消，出站帧经同一写锁串行化。
/// </summary>
internal sealed class WorkerSession : IDisposable
{
    private const int SupportedIpcVersion = 3;

    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private readonly string _slug;
    private readonly string _displayName;
    private readonly byte[] _helloOk;
    private readonly Func<WorkerInvocation, Task> _handler;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _invocationsLock = new();
    private readonly Dictionary<string, WorkerInvocation> _invocations = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdownCts;
    private bool _helloCompleted;
    private int _disposed;

    public WorkerSession(
        Stream stdin,
        Stream stdout,
        string slug,
        string displayName,
        byte[] helloOk,
        Func<WorkerInvocation, Task> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentNullException.ThrowIfNull(helloOk);
        ArgumentNullException.ThrowIfNull(handler);
        _stdin = stdin;
        _stdout = stdout;
        _slug = slug;
        _displayName = displayName;
        _helloOk = helloOk;
        _handler = handler;
        _shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    public async Task<int> RunAsync()
    {
        try
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                (byte[] Buffer, int Length)? frame;
                try
                {
                    frame = await FrameCodec.ReadAsync(_stdin, _shutdownCts.Token).ConfigureAwait(false);
                }
                catch (EndOfStreamException)
                {
                    CancelAllInvocations();
                    return _helloCompleted ? 0 : 1;
                }
                catch (IOException)
                {
                    CancelAllInvocations();
                    return _helloCompleted ? 0 : 1;
                }
                catch (InvalidDataException)
                {
                    CancelAllInvocations();
                    return 2;
                }
                catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
                {
                    CancelAllInvocations();
                    return 0;
                }

                if (frame is null)
                {
                    CancelAllInvocations();
                    return _helloCompleted ? 0 : 1;
                }

                var body = frame.Value.Buffer.AsMemory(0, frame.Value.Length);
                string? type;
                try
                {
                    type = FrameReader.ReadType(body.Span);
                }
                catch (JsonException)
                {
                    CancelAllInvocations();
                    return 2;
                }

                switch (type)
                {
                    case FrameTypes.Hello:
                        await HandleHelloAsync(body).ConfigureAwait(false);
                        break;
                    case FrameTypes.Ping:
                        if (_helloCompleted)
                        {
                            await WriteFrameAsync(BuildPong(body.Span), _shutdownCts.Token).ConfigureAwait(false);
                        }

                        break;
                    case FrameTypes.Invoke:
                        if (_helloCompleted)
                        {
                            await HandleInvokeAsync(body).ConfigureAwait(false);
                        }
                        else
                        {
                            await WriteNotReadyAsync(body).ConfigureAwait(false);
                        }

                        break;
                    case FrameTypes.Cancel:
                        if (_helloCompleted)
                        {
                            HandleCancel(body.Span);
                        }

                        break;
                    case FrameTypes.BlobChunk:
                        if (_helloCompleted)
                        {
                            HandleBlobChunk(body.Span);
                        }

                        break;
                    case FrameTypes.BlobWriteAck:
                        if (_helloCompleted)
                        {
                            HandleBlobWriteAck(body.Span);
                        }

                        break;
                    case FrameTypes.Shutdown:
                        CancelAllInvocations();
                        _shutdownCts.Cancel();
                        return 0;
                    default:
                        break;
                }
            }

            return 0;
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            CancelAllInvocations();
            return 0;
        }
    }

    public async Task WriteFrameAsync(ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 拿到写锁后使用会话令牌完成整帧写入，避免取消发生在帧中途导致协议流失步。
            await FrameCodec.WriteAsync(_stdout, body, _shutdownCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Unregister(WorkerInvocation invocation)
    {
        lock (_invocationsLock)
        {
            if (_invocations.TryGetValue(invocation.Context.InvocationId, out var current)
                && ReferenceEquals(current, invocation))
            {
                _invocations.Remove(invocation.Context.InvocationId);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelAllInvocations();
        _writeLock.Dispose();
        _shutdownCts.Dispose();
    }

    private async Task HandleHelloAsync(ReadOnlyMemory<byte> frame)
    {
        if (_helloCompleted)
        {
            return;
        }

        var ipcVersion = FrameReader.ReadIntProperty(frame.Span, "ipcVersion");
        if (ipcVersion is not null && ipcVersion.Value != SupportedIpcVersion)
        {
            await WriteFrameAsync(
                    BuildHelloRejected(
                        "IpcVersionMismatch",
                        $"ipcVersion {ipcVersion.Value} is not {SupportedIpcVersion}."),
                    CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        var slug = FrameReader.ReadStringProperty(frame.Span, "slug");
        if (slug is not null && !string.Equals(slug, _slug, StringComparison.Ordinal))
        {
            await WriteFrameAsync(
                    BuildHelloRejected("SlugMismatch", $"slug '{slug}' is not '{_slug}'."),
                    CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        _helloCompleted = true;
        await WriteFrameAsync(_helloOk, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task HandleInvokeAsync(ReadOnlyMemory<byte> frame)
    {
        InvokeContext? context;
        try
        {
            context = FrameReader.ReadInvoke(frame.Span);
        }
        catch (JsonException)
        {
            context = null;
        }

        if (context is null)
        {
            await WriteFrameAsync(
                    EventWriter.Failed("unknown", null, 400, "Malformed invoke frame.", _displayName),
                    CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        var invocation = new WorkerInvocation(this, context, cts);
        var duplicate = false;
        lock (_invocationsLock)
        {
            if (!_invocations.TryAdd(context.InvocationId, invocation))
            {
                duplicate = true;
            }
        }

        if (duplicate)
        {
            invocation.Dispose();
            await WriteFrameAsync(
                    BuildErrorFrame(
                        context.InvocationId,
                        context.Generation,
                        "InvokeFailed",
                        "Duplicate invocationId."),
                    CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        _ = RunInvocationAsync(invocation);
    }

    private async Task RunInvocationAsync(WorkerInvocation invocation)
    {
        try
        {
            await _handler(invocation).ConfigureAwait(false);
            if (!invocation.TerminalSent
                && !invocation.IsCancellationRequested
                && !_shutdownCts.IsCancellationRequested)
            {
                await SendInternalFailureAsync(invocation, "Provider returned no terminal event.")
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (invocation.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_shutdownCts.IsCancellationRequested)
        {
        }
        catch (IOException) when (_shutdownCts.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!invocation.IsCancellationRequested && !_shutdownCts.IsCancellationRequested)
            {
                await SendInternalFailureAsync(invocation, $"{_displayName} request failed.")
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            Unregister(invocation);
            invocation.Dispose();
        }
    }

    private static async Task SendInternalFailureAsync(WorkerInvocation invocation, string message)
    {
        try
        {
            await invocation.SendTerminalAsync(
                    EventWriter.FailedWithMessage(
                        invocation.Context.InvocationId,
                        invocation.Context.Generation,
                        "ProviderRequestFailed",
                        message),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private void HandleCancel(ReadOnlySpan<byte> frame)
    {
        var (invocationId, generation) = FrameReader.ReadInvocationReference(frame);
        if (invocationId is null)
        {
            return;
        }

        WorkerInvocation? invocation;
        lock (_invocationsLock)
        {
            _invocations.TryGetValue(invocationId, out invocation);
        }

        if (invocation is not null
            && (generation is null
                || string.Equals(generation, invocation.Context.Generation, StringComparison.Ordinal)))
        {
            invocation.Cancel();
        }
    }

    private void HandleBlobChunk(ReadOnlySpan<byte> frame)
    {
        var chunk = FrameReader.ReadBlobChunkMessage(frame);
        if (chunk is not { } value)
        {
            return;
        }

        WorkerInvocation? invocation;
        lock (_invocationsLock)
        {
            _invocations.TryGetValue(value.InvocationId, out invocation);
        }

        invocation?.AcceptBlobChunk(value);
    }

    private void HandleBlobWriteAck(ReadOnlySpan<byte> frame)
    {
        var ack = FrameReader.ReadBlobWriteAckMessage(frame);
        if (ack is not { } value)
        {
            return;
        }

        WorkerInvocation? invocation;
        lock (_invocationsLock)
        {
            _invocations.TryGetValue(value.InvocationId, out invocation);
        }

        invocation?.AcceptBlobWriteAck(value);
    }

    private void CancelAllInvocations()
    {
        WorkerInvocation[] snapshot;
        lock (_invocationsLock)
        {
            if (_invocations.Count == 0)
            {
                return;
            }

            snapshot = [.. _invocations.Values];
        }

        foreach (var invocation in snapshot)
        {
            invocation.Cancel();
        }
    }

    private async Task WriteNotReadyAsync(ReadOnlyMemory<byte> frame)
    {
        var (invocationId, generation) = FrameReader.ReadInvocationReference(frame.Span);
        await WriteFrameAsync(
                BuildErrorFrame(
                    invocationId,
                    generation,
                    "InvokeFailed",
                    "hello is not completed."),
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static byte[] BuildPong(ReadOnlySpan<byte> pingFrame)
    {
        var id = FrameReader.ReadStringProperty(pingFrame, "id") ?? string.Empty;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", FrameTypes.Pong);
            writer.WriteString("id", id);
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }

    private static byte[] BuildHelloRejected(string code, string message)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", FrameTypes.HelloRejected);
            writer.WriteString("code", code);
            writer.WriteString("message", message);
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }

    private static byte[] BuildErrorFrame(
        string? invocationId,
        string? generation,
        string code,
        string message)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", FrameTypes.Error);
            if (invocationId is not null)
            {
                writer.WriteString("invocationId", invocationId);
            }

            if (generation is not null)
            {
                writer.WriteString("generation", generation);
            }

            writer.WriteString("code", code);
            writer.WriteString("message", message);
            writer.WriteEndObject();
            writer.Flush();
        }

        return stream.ToArray();
    }
}
