using Madorin.AI.Runtime.Persistence.Sqlite;

namespace Madorin.AI.Runtime.Server;

/// <summary>
/// 按固定周期清理已确认 Outbox 与过期终态 Run 索引。
/// 清理通过共享单写队列分批执行，不会绕过运行中的写入协调。
/// </summary>
internal sealed class SqliteHistoryCleanupBackgroundService(
    string databaseConnectionString,
    TimeSpan outboxRetention,
    TimeSpan runIndexRetention,
    TimeSpan interval,
    RuntimeDiagnosticLog diagnosticLog)
{
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await SqliteHistoryCleanup.CleanupAsync(
                            databaseConnectionString,
                            outboxRetention,
                            runIndexRetention,
                            SqliteWriteChannel.GetOrCreate(databaseConnectionString),
                            ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    await diagnosticLog.TryWriteAsync(
                            RuntimeDiagnosticLogLevel.Warning,
                            "HistoryCleanupFailed",
                            alwaysWrite: false,
                            exception: ex)
                        .ConfigureAwait(false);
                }

                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
