using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Madorin.AI.Runtime.Persistence.Sqlite;

/// <summary>
/// 清理不再需要热保留的历史索引。消息正文仍以文件为权威来源，此处只删除
/// SQLite 中的过期回放事件、过期幂等键、旧终态 Run 的附属索引。
/// </summary>
public static class SqliteHistoryCleanup
{
    public static Task<SqliteHistoryCleanupResult> CleanupAsync(
        string connectionString,
        TimeSpan outboxRetention,
        TimeSpan runRetention,
        CancellationToken ct = default) =>
        CleanupAsync(connectionString, outboxRetention, runRetention, writeQueue: null, ct);

    public static async Task<SqliteHistoryCleanupResult> CleanupAsync(
        string connectionString,
        TimeSpan outboxRetention,
        TimeSpan runRetention,
        SqliteWriteChannel? writeQueue,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(outboxRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(runRetention, TimeSpan.Zero);
        var now = DateTimeOffset.UtcNow;
        var outboxCutoff = FormatTimestamp(now - outboxRetention);
        var runCutoff = FormatTimestamp(now - runRetention);
        var nowText = FormatTimestamp(now);

        if (writeQueue is not null)
        {
            return await writeQueue.ExecuteAsync(
                    (connection, transaction, token) => CleanupCoreAsync(
                        connection,
                        transaction,
                        outboxCutoff,
                        runCutoff,
                        nowText,
                        token),
                    ct)
                .ConfigureAwait(false);
        }

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await SqliteSchema.ConfigureConnectionAsync(connection, ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        var result = await CleanupCoreAsync(
                connection,
                transaction,
                outboxCutoff,
                runCutoff,
                nowText,
                ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    private static async ValueTask<SqliteHistoryCleanupResult> CleanupCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string outboxCutoff,
        string runCutoff,
        string nowText,
        CancellationToken ct)
    {
        var events = await DeleteAsync(
            connection,
            transaction,
            """
            DELETE FROM event_outbox
            WHERE acked_at IS NOT NULL
              AND created_at <= $cutoff;
            """,
            ("$cutoff", outboxCutoff),
            ct).ConfigureAwait(false);

        var idempotency = await DeleteAsync(
            connection,
            transaction,
            """
            DELETE FROM session_idempotency
            WHERE expires_at <= $now;
            DELETE FROM run_idempotency
            WHERE expires_at <= $now;
            """,
            ("$now", nowText),
            ct).ConfigureAwait(false);

        var runs = await DeleteAsync(
            connection,
            transaction,
            """
            DELETE FROM tool_audit
            WHERE run_id IN (
                SELECT run_id FROM runs
                WHERE LOWER(status) IN ('completed', 'failed', 'cancelled', 'interrupted')
                  AND updated_at <= $runCutoff);
            DELETE FROM tool_approvals
            WHERE run_id IN (
                SELECT run_id FROM runs
                WHERE LOWER(status) IN ('completed', 'failed', 'cancelled', 'interrupted')
                  AND updated_at <= $runCutoff);
            DELETE FROM tool_intents
            WHERE run_id IN (
                SELECT run_id FROM runs
                WHERE LOWER(status) IN ('completed', 'failed', 'cancelled', 'interrupted')
                  AND updated_at <= $runCutoff);
            DELETE FROM invocation_snapshots
            WHERE run_id IN (
                SELECT run_id FROM runs
                WHERE LOWER(status) IN ('completed', 'failed', 'cancelled', 'interrupted')
                  AND updated_at <= $runCutoff);
            """,
            ("$runCutoff", runCutoff),
            ct).ConfigureAwait(false);

        return new SqliteHistoryCleanupResult(events, idempotency, runs);
    }

    private static async Task<int> DeleteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        (string Name, string Value) parameter,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}

public sealed record SqliteHistoryCleanupResult(
    int DeletedOutboxRows,
    int DeletedIdempotencyRows,
    int DeletedRunIndexRows);
