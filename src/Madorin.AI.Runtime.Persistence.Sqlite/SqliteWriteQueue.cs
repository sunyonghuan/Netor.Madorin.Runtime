using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Madorin.AI.Runtime.Persistence.Files;
using Microsoft.Data.Sqlite;

namespace Madorin.AI.Runtime.Persistence.Sqlite;

/// <summary>
/// 面向同一 SQLite 数据源的单写队列。生产者只入队，后台写入器批量提交；
/// 无结果写入失败只记录指标，有结果写入通过完成任务通知调用方。
/// </summary>
public sealed class SqliteWriteChannel : IConversationIndexWriteChannel, IAsyncDisposable
{
    private const int DefaultCapacity = 4096;
    private const int DefaultBatchSize = 256;
    private static readonly TimeSpan DefaultFlushInterval = TimeSpan.FromMilliseconds(50);
    private static readonly ConcurrentDictionary<string, QueueHolder> Queues =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Channel<SqliteWriteWork> _channel;
    private readonly Task _consumer;
    private readonly int _batchSize;
    private readonly TimeSpan _flushInterval;
    private readonly SemaphoreSlim _sequenceGate = new(1, 1);
    private readonly ConcurrentDictionary<string, long> _runSequences =
        new(StringComparer.Ordinal);
    private long _nextGsn;
    private bool _sequenceInitialized;
    private long _enqueued;
    private long _dropped;
    private long _failedBatches;
    private long _completed;
    private int _disposed;

    private SqliteWriteChannel(
        string connectionString,
        int capacity,
        int batchSize,
        TimeSpan flushInterval)
    {
        ConnectionString = connectionString;
        _batchSize = batchSize;
        _flushInterval = flushInterval;
        _channel = Channel.CreateBounded<SqliteWriteWork>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _consumer = Task.Run(ConsumeAsync, CancellationToken.None);
    }

    public string ConnectionString { get; }

    public long EnqueuedCount => Interlocked.Read(ref _enqueued);

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public long FailedBatchCount => Interlocked.Read(ref _failedBatches);

    public long CompletedCount => Interlocked.Read(ref _completed);

    public int QueuedCount => _channel.Reader.Count;

    public static SqliteWriteChannel GetOrCreate(
        string connectionString,
        int capacity = DefaultCapacity,
        int batchSize = DefaultBatchSize,
        TimeSpan? flushInterval = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var key = NormalizeKey(connectionString);
        var holder = Queues.GetOrAdd(
            key,
            static (_, args) => new QueueHolder(
                new SqliteWriteChannel(
                    args.ConnectionString,
                    args.Capacity,
                    args.BatchSize,
                    args.FlushInterval)),
            new QueueOptions(
                connectionString,
                Math.Max(1, capacity),
                Math.Max(1, batchSize),
                flushInterval ?? DefaultFlushInterval));
        return holder.Queue;
    }

    public bool TryEnqueue(SqliteWriteWork work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        if (!_channel.Writer.TryWrite(work))
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        Interlocked.Increment(ref _enqueued);
        return true;
    }

    public bool TryEnqueue(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return TryEnqueue(new BestEffortWriteWork(operation));
    }

    public Task<bool> EnqueueAsync(SqliteWriteWork work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Increment(ref _dropped);
            return Task.FromResult(false);
        }

        return EnqueueCoreAsync(work, ct);
    }

    private async Task<bool> EnqueueCoreAsync(
        SqliteWriteWork work,
        CancellationToken ct)
    {
        try
        {
            await _channel.Writer.WriteAsync(work, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _enqueued);
            return true;
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or ChannelClosedException)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }
    }

    /// <summary>
    /// 分配单调 GSN 并入队，用于需要全局顺序的 Outbox 写入。
    /// 队列满时会等待，但不会等待数据库提交完成。
    /// </summary>
    public async ValueTask<long> EnqueueSequencedAsync(
        Func<long, SqliteWriteWork> workFactory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workFactory);
        ThrowIfDisposed();
        await _sequenceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var gsn = await AllocateGsnCoreAsync(ct).ConfigureAwait(false);
            var work = workFactory(gsn);
            await _channel.Writer.WriteAsync(work, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _enqueued);
            return gsn;
        }
        finally
        {
            _sequenceGate.Release();
        }
    }

    /// <summary>
    /// 在单写事务中执行有返回值的命令。命令在提交后完成，失败异常只返回给该命令。
    /// </summary>
    public async Task<T> ExecuteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask<T>> execute,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(execute);
        ThrowIfDisposed();
        var work = new ResultWriteWork<T>(execute, allocatedGsn: null);
        await _channel.Writer.WriteAsync(work, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _enqueued);
        return await work.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public Task ExecuteAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> operation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return ExecuteAsync(
            async (connection, transaction, token) =>
            {
                await operation(connection, transaction, token).ConfigureAwait(false);
                return true;
            },
            ct);
    }

    /// <summary>等待屏障之前已入队的全部写入提交或失败后再返回。</summary>
    public Task FlushAsync(CancellationToken ct = default) =>
        ExecuteAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            ct);

    /// <summary>
    /// 分配 GSN 后在单写事务中执行有返回值的命令，并持久化 GSN 水位。
    /// </summary>
    public async Task<(long Gsn, T Result)> ExecuteSequencedAsync<T>(
        Func<long, SqliteConnection, SqliteTransaction, CancellationToken, ValueTask<T>> execute,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(execute);
        ThrowIfDisposed();
        long gsn;
        ResultWriteWork<T> work;
        await _sequenceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            gsn = await AllocateGsnCoreAsync(ct).ConfigureAwait(false);
            work = new ResultWriteWork<T>(
                (connection, transaction, token) => execute(gsn, connection, transaction, token),
                gsn);
            await _channel.Writer.WriteAsync(work, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _enqueued);
        }
        finally
        {
            _sequenceGate.Release();
        }

        var result = await work.Task.WaitAsync(ct).ConfigureAwait(false);
        return (gsn, result);
    }

    /// <summary>
    /// 同一进程共享的 Run 内事件序号。首次使用时从数据库最大序号恢复。
    /// </summary>
    public async Task<long> GetNextRunSequenceAsync(
        string runId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ThrowIfDisposed();
        await _sequenceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_runSequences.TryGetValue(runId, out var current))
            {
                await using var connection = await OpenUtilityConnectionAsync(ct)
                    .ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT COALESCE(MAX(run_sequence), -1)
                    FROM event_outbox
                    WHERE run_id = $runId;
                    """;
                command.Parameters.AddWithValue("$runId", runId);
                current = Convert.ToInt64(
                    await command.ExecuteScalarAsync(ct).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
            }

            var next = checked(current + 1);
            _runSequences[runId] = next;
            return next;
        }
        finally
        {
            _sequenceGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            await _consumer.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _sequenceGate.Dispose();
    }

    private async Task ConsumeAsync()
    {
        var reader = _channel.Reader;
        var batch = new List<SqliteWriteWork>(_batchSize);
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            while (batch.Count < _batchSize && reader.TryRead(out var item))
            {
                batch.Add(item);
            }

            if (batch.Count == 0)
            {
                continue;
            }

            if (batch.Count < _batchSize
                && !batch.Exists(static work => work.PrefersImmediateFlush))
            {
                await WaitForMoreAsync(reader, batch).ConfigureAwait(false);
            }

            await FlushAsync(batch).ConfigureAwait(false);
        }
    }

    private async Task WaitForMoreAsync(
        ChannelReader<SqliteWriteWork> reader,
        List<SqliteWriteWork> batch)
    {
        using var timeout = new CancellationTokenSource(_flushInterval);
        try
        {
            while (batch.Count < _batchSize
                && !batch.Exists(static work => work.PrefersImmediateFlush))
            {
                if (!await reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
                {
                    break;
                }

                while (batch.Count < _batchSize && reader.TryRead(out var item))
                {
                    batch.Add(item);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task FlushAsync(List<SqliteWriteWork> batch)
    {
        Exception? failure = null;
        await using (var connection = new SqliteConnection(ConnectionString))
        {
            if (!await TryOpenAsync(connection).ConfigureAwait(false))
            {
                failure = new IOException("SQLite 写通道无法打开数据库连接。");
            }
            else
            {
                try
                {
                    await using var transaction = (SqliteTransaction)await connection
                        .BeginTransactionAsync()
                        .ConfigureAwait(false);
                    long? maximumGsn = null;
                    foreach (var work in batch)
                    {
                        await work.ExecuteAsync(connection, transaction).ConfigureAwait(false);
                        if (work.AllocatedGsn is { } gsn
                            && (maximumGsn is null || gsn > maximumGsn.Value))
                        {
                            maximumGsn = gsn;
                        }
                    }

                    if (maximumGsn is { } allocatedGsn)
                    {
                        await AdvanceGsnWatermarkAsync(
                            connection,
                            transaction,
                            checked(allocatedGsn + 1)).ConfigureAwait(false);
                    }

                    await transaction.CommitAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            }
        }

        if (failure is null)
        {
            Interlocked.Add(ref _completed, batch.Count);
            CompleteBatch(batch, error: null);
            NotifyCommitted(batch);
            return;
        }

        Interlocked.Increment(ref _failedBatches);
        Interlocked.Add(ref _dropped, batch.Count);
        CompleteBatch(batch, failure);
    }

    private async Task<long> AllocateGsnCoreAsync(CancellationToken ct)
    {
        if (!_sequenceInitialized)
        {
            await using var connection = await OpenUtilityConnectionAsync(ct)
                .ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT MAX(
                    COALESCE((SELECT MAX(gsn) FROM event_outbox), 0) + 1,
                    COALESCE((SELECT next_gsn FROM gsn_sequence WHERE id = 1), 1));
                """;
            _nextGsn = Convert.ToInt64(
                await command.ExecuteScalarAsync(ct).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
            _sequenceInitialized = true;
        }

        var allocated = _nextGsn;
        _nextGsn = checked(allocated + 1);
        return allocated;
    }

    private async Task<SqliteConnection> OpenUtilityConnectionAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(ConnectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await SqliteSchema.ConfigureConnectionAsync(connection, ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task AdvanceGsnWatermarkAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long nextGsn)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE gsn_sequence
            SET next_gsn = CASE
                WHEN next_gsn < $nextGsn THEN $nextGsn
                ELSE next_gsn
            END
            WHERE id = 1;
            """;
        command.Parameters.AddWithValue("$nextGsn", nextGsn);
        if (await command.ExecuteNonQueryAsync().ConfigureAwait(false) != 1)
        {
            throw new InvalidDataException("The GSN sequence seed row is missing.");
        }
    }

    private static void CompleteBatch(List<SqliteWriteWork> batch, Exception? error)
    {
        foreach (var work in batch)
        {
            work.Complete(error);
        }
    }

    private static void NotifyCommitted(List<SqliteWriteWork> batch)
    {
        foreach (var work in batch)
        {
            try
            {
                work.Committed();
            }
            catch
            {
            }
        }
    }

    private static async Task<bool> TryOpenAsync(SqliteConnection connection)
    {
        try
        {
            if (connection.State != System.Data.ConnectionState.Open)
            {
                await connection.OpenAsync().ConfigureAwait(false);
            }

            await SqliteSchema.ConfigureConnectionAsync(connection, CancellationToken.None)
                .ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
    }

    private static string NormalizeKey(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource)
            || string.Equals(builder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return connectionString;
        }

        return Path.GetFullPath(builder.DataSource);
    }

    private sealed record QueueOptions(
        string ConnectionString,
        int Capacity,
        int BatchSize,
        TimeSpan FlushInterval);

    private sealed record QueueHolder(SqliteWriteChannel Queue);

    private sealed class ResultWriteWork<T> : SqliteWriteWork
    {
        private readonly Func<
            SqliteConnection,
            SqliteTransaction,
            CancellationToken,
            ValueTask<T>> _execute;
        private readonly TaskCompletionSource<T> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private T _result = default!;

        public ResultWriteWork(
            Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask<T>> execute,
            long? allocatedGsn)
        {
            _execute = execute;
            AllocatedGsn = allocatedGsn;
        }

        public override bool PrefersImmediateFlush => true;

        public override long? AllocatedGsn { get; }

        public Task<T> Task => _completion.Task;

        public override async ValueTask ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            CancellationToken ct = default) =>
            _result = await _execute(connection, transaction, ct).ConfigureAwait(false);

        internal override void Complete(Exception? error)
        {
            if (error is null)
            {
                _completion.TrySetResult(_result);
            }
            else
            {
                _completion.TrySetException(error);
            }
        }
    }

    private sealed class BestEffortWriteWork(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> execute)
        : SqliteWriteWork
    {
        public override ValueTask ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            CancellationToken ct = default) =>
            execute(connection, transaction, ct);
    }
}

/// <summary>一次 SQLite 写入命令，由单写队列在事务内执行。</summary>
public abstract class SqliteWriteWork
{
    public virtual bool PrefersImmediateFlush => false;

    public virtual long? AllocatedGsn => null;

    public abstract ValueTask ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct = default);

    internal virtual void Complete(Exception? error)
    {
    }

    internal virtual void Committed()
    {
    }
}
