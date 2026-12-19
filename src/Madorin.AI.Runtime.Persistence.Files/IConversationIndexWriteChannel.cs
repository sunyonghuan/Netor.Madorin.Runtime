using Microsoft.Data.Sqlite;

namespace Madorin.AI.Runtime.Persistence.Files;

/// <summary>
/// 将会话语义索引写入交给共享的 SQLite 单写队列，避免文件仓储另行开启写事务。
/// </summary>
public interface IConversationIndexWriteChannel
{
    /// <summary>等待索引写入在单写事务中完成。</summary>
    public Task ExecuteAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> operation,
        CancellationToken ct = default);

    /// <summary>尽力入队索引写入；队列满或关闭时返回 false，由后续读取重建。</summary>
    public bool TryEnqueue(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> operation);
}
