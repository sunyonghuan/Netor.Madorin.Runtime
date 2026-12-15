namespace Madorin.AI.Runtime.Providers.Worker.Shared;

/// <summary>
/// 单次调用的取消令牌与 Blob 传输状态。所有并发调用共享帧写锁，但 Blob 分片按调用隔离路由。
/// </summary>
internal sealed class WorkerInvocation : IWorkerBlobTransport, IDisposable
{
    private readonly WorkerSession _session;
    private readonly CancellationTokenSource _cts;
    private readonly object _sync = new();
    private PendingBlobChunk? _pendingChunk;
    private PendingBlobWrite? _pendingWrite;
    private int _terminalSent;
    private int _disposed;

    public WorkerInvocation(
        WorkerSession session,
        InvokeContext context,
        CancellationTokenSource cts)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(cts);
        _session = session;
        Context = context;
        _cts = cts;
    }

    public InvokeContext Context { get; }

    public CancellationToken CancellationToken => _cts.Token;

    public bool IsCancellationRequested => _cts.IsCancellationRequested;

    public bool TerminalSent => Volatile.Read(ref _terminalSent) != 0;

    public void Cancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public Task SendEventAsync(ReadOnlyMemory<byte> frame, CancellationToken ct) =>
        _session.WriteFrameAsync(frame, ct);

    public async Task SendTerminalAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _terminalSent, 1) != 0)
        {
            return;
        }

        _session.Unregister(this);
        await _session.WriteFrameAsync(frame, ct).ConfigureAwait(false);
    }

    public async Task<WorkerBlobChunk> RequestBlobChunkAsync(
        byte[] requestFrame,
        string transferId,
        long offset,
        CancellationToken ct)
    {
        var completion = new TaskCompletionSource<WorkerBlobChunk>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            if (_pendingChunk is not null)
            {
                throw new InvalidOperationException("Concurrent blob reads are not supported for one invocation.");
            }

            _pendingChunk = new PendingBlobChunk(transferId, offset, completion);
        }

        try
        {
            await _session.WriteFrameAsync(requestFrame, ct).ConfigureAwait(false);
            return await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (_pendingChunk is { } current && ReferenceEquals(current.Completion, completion))
                {
                    _pendingChunk = null;
                }
            }
        }
    }

    public void AcceptBlobChunk(WorkerBlobChunk chunk)
    {
        TaskCompletionSource<WorkerBlobChunk>? completion = null;
        lock (_sync)
        {
            var pending = _pendingChunk;
            if (pending is not null
                && GenerationMatches(chunk.Generation)
                && string.Equals(chunk.TransferId, pending.TransferId, StringComparison.Ordinal)
                && chunk.Offset == pending.Offset)
            {
                _pendingChunk = null;
                completion = pending.Completion;
            }
        }

        completion?.TrySetResult(chunk);
    }

    public async Task<WorkerBlobWriteAck> ExchangeBlobWriteAsync(
        byte[] writeFrame,
        string transferId,
        string operation,
        long offset,
        CancellationToken ct)
    {
        var completion = new TaskCompletionSource<WorkerBlobWriteAck>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            if (_pendingWrite is not null)
            {
                throw new InvalidOperationException("Concurrent blob writes are not supported for one invocation.");
            }

            _pendingWrite = new PendingBlobWrite(transferId, operation, offset, completion);
        }

        try
        {
            await _session.WriteFrameAsync(writeFrame, ct).ConfigureAwait(false);
            return await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (_pendingWrite is { } current && ReferenceEquals(current.Completion, completion))
                {
                    _pendingWrite = null;
                }
            }
        }
    }

    public void AcceptBlobWriteAck(WorkerBlobWriteAck ack)
    {
        TaskCompletionSource<WorkerBlobWriteAck>? completion = null;
        lock (_sync)
        {
            var pending = _pendingWrite;
            if (pending is not null
                && GenerationMatches(ack.Generation)
                && string.Equals(ack.TransferId, pending.TransferId, StringComparison.Ordinal)
                && string.Equals(ack.Operation, pending.Operation, StringComparison.Ordinal)
                && ack.Offset == pending.Offset)
            {
                _pendingWrite = null;
                completion = pending.Completion;
            }
        }

        completion?.TrySetResult(ack);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TaskCompletionSource<WorkerBlobChunk>? chunk = null;
        TaskCompletionSource<WorkerBlobWriteAck>? write = null;
        lock (_sync)
        {
            chunk = _pendingChunk?.Completion;
            write = _pendingWrite?.Completion;
            _pendingChunk = null;
            _pendingWrite = null;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        chunk?.TrySetCanceled();
        write?.TrySetCanceled();
        _cts.Dispose();
    }

    private bool GenerationMatches(string? generation) =>
        string.Equals(
            generation ?? string.Empty,
            Context.Generation ?? string.Empty,
            StringComparison.Ordinal);

    private sealed record PendingBlobChunk(
        string TransferId,
        long Offset,
        TaskCompletionSource<WorkerBlobChunk> Completion);

    private sealed record PendingBlobWrite(
        string TransferId,
        string Operation,
        long Offset,
        TaskCompletionSource<WorkerBlobWriteAck> Completion);
}
