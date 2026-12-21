using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Madorin.AI.Runtime.Client;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Contracts.Serialization;
using Madorin.AI.Runtime.Entities;
using Madorin.AI.Runtime.Persistence.Files;
using Madorin.AI.Runtime.Persistence.Sqlite;
using Madorin.AI.Runtime.Server;
using Microsoft.Data.Sqlite;

namespace Madorin.AI.Runtime.EndToEnd.Tests;

/// <summary>
/// 批量读取最新一轮的端到端验证。宿主的列表摘要从批量结果取文本，
/// 因此批量结果必须与逐条读取轮次分页后只保留文本块完全相同，优化前后的摘要才不会变化。
/// </summary>
[TestClass]
public sealed class SessionHistoryRoundsBatchReadTests
{
    public TestContext TestContext { get; set; } = null!;

    [Timeout(30_000, CooperativeCancellation = true)]
    [TestMethod]
    public async Task BatchRead_MatchesPerSessionRoundRead_AndSkipsMissingSessions()
    {
        var workspace = CreateTemporaryDirectory();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var ct = shutdown.Token;
        var options = CreateServerOptions(workspace);
        try
        {
            await using var server = await RuntimeServer.StartAsync(options, ct);
            var serverTask = server.RunAsync(ct);
            try
            {
                await using var client = new RuntimeClient(new RuntimeClientOptions(server.PipeName,
                    Guid.NewGuid().ToString("N"), HandshakeSecret: options.HandshakeSecret));
                await client.ConnectAsync(ct);
                await using var connection = new SqliteConnection(
                    $"Data Source={Path.Combine(options.DataDirectory, "state.db")};Pooling=False");
                await connection.OpenAsync(ct);
                var repository = new SqliteSessionRepository(connection);
                var store = new ConversationStore(options.DataDirectory);

                // 第一条会话有两轮。最新一轮包含用户消息、一条带工具调用的助手消息，
                // 以及一条含两个文本块的助手消息，用来验证工具正文被排除、多文本块按空行拼接。
                var first = await repository.CreateSessionAsync(RuntimeMode.Expert, "batch-first", TimeSpan.FromMinutes(1), ct);
                await AppendTextAsync(store, first, "user", "第一轮提问", ct);
                await AppendTextAsync(store, first, "assistant", "第一轮回答", ct);
                await AppendTextAsync(store, first, "user", "第二轮提问", ct);
                await AppendAsync(store, first, "assistant",
                [
                    new ToolCallContentBlock("call-1", "tool", "search", JsonSerializer.SerializeToElement(new { query = "madorin" })),
                    new TextContentBlock("回答上半")
                ], ct);
                await AppendAsync(store, first, "assistant", [new TextContentBlock("回答下半"), new TextContentBlock("补充")], ct);

                // 第二条会话只有一条用户消息，没有助手回复。
                var second = await repository.CreateSessionAsync(RuntimeMode.Expert, "batch-second", TimeSpan.FromMinutes(1), ct);
                await AppendTextAsync(store, second, "user", "尚未回复", ct);

                var batch = await client.ReadSessionHistoryRoundsBatchAsync(
                    new([first, second, "missing-session"]), ct);

                // 不存在的会话被跳过，不会让整批失败。
                Assert.HasCount(2, batch.Items);
                var firstItem = batch.Items.Single(item => item.SessionId == first);
                var secondItem = batch.Items.Single(item => item.SessionId == second);

                // 只返回最新一轮：第二轮的用户消息和两条助手消息，第一轮不出现。
                Assert.HasCount(3, firstItem.Messages);
                Assert.AreEqual("第二轮提问", Text(firstItem.Messages[0]));
                Assert.AreEqual("回答上半", Text(firstItem.Messages[1]));
                Assert.HasCount(1, secondItem.Messages);
                Assert.AreEqual("尚未回复", Text(secondItem.Messages[0]));

                // 对照基准取自单条读取：宿主用同样的方式拼接多个文本块，
                // 所以批量结果里的文本必须与它逐字相同，包括换行符。
                var singleFirst = await client.ReadSessionHistoryRoundsAsync(new(first, 1), ct);
                Assert.HasCount(2, singleFirst.Messages[2].Content);
                Assert.AreEqual(Text(singleFirst.Messages[2]), Text(firstItem.Messages[2]));

                // 逐条对照单条读取的结果，文本内容也必须逐字相同。
                foreach (var (session, item) in new[] { (first, firstItem), (second, secondItem) })
                {
                    var single = await client.ReadSessionHistoryRoundsAsync(new(session, 1), ct);
                    Assert.HasCount(single.Messages.Length, item.Messages);
                    for (var index = 0; index < single.Messages.Length; index++)
                    {
                        var expected = single.Messages[index];
                        var actual = item.Messages[index];
                        Assert.AreEqual(expected.MessageId, actual.MessageId);
                        Assert.AreEqual(expected.Role, actual.Role);
                        Assert.AreEqual(expected.AgentId, actual.AgentId);
                        Assert.AreEqual(expected.Sequence, actual.Sequence);
                        Assert.AreEqual(expected.Timestamp, actual.Timestamp);
                        Assert.AreEqual(Text(expected), Text(actual));
                    }
                }
            }
            finally
            {
                await shutdown.CancelAsync();
                await serverTask;
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Timeout(30_000, CooperativeCancellation = true)]
    [TestMethod]
    public async Task BatchRead_RejectsEmptyAndOversizedRequests()
    {
        var workspace = CreateTemporaryDirectory();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var ct = shutdown.Token;
        var options = CreateServerOptions(workspace);
        try
        {
            await using var server = await RuntimeServer.StartAsync(options, ct);
            var serverTask = server.RunAsync(ct);
            try
            {
                await using var client = new RuntimeClient(new RuntimeClientOptions(server.PipeName,
                    Guid.NewGuid().ToString("N"), HandshakeSecret: options.HandshakeSecret));
                await client.ConnectAsync(ct);

                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await client.ReadSessionHistoryRoundsBatchAsync(new([]), ct));
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await client.ReadSessionHistoryRoundsBatchAsync(
                        new([.. Enumerable.Repeat("session", 201)]), ct));
            }
            finally
            {
                await shutdown.CancelAsync();
                await serverTask;
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    /// <summary>
    /// 对照测量：对话数量增多时，一次批量读取与逐条读取的耗时差异。
    /// 结果写入测试输出供人工查看，不设耗时阈值，避免机器性能波动导致测试不稳定。
    /// </summary>
    /// <summary>
    /// 批量结果超过命名管道单帧上限（1 MB）时必须仍能完整返回。
    /// 历史读取走分块传输，批量方法必须被识别为历史读取，否则大响应会直接失败。
    /// </summary>
    [Timeout(60_000, CooperativeCancellation = true)]
    [TestMethod]
    public async Task BatchRead_ReturnsCompleteResultWhenResponseExceedsSingleFrame()
    {
        // 每条对话的最新一轮含 3 条约 60 KB 的正文，8 条合计约 2.8 MB，远超 1 MB 单帧上限。
        const int conversationCount = 8;
        const int charactersPerMessage = 20_000;
        var workspace = CreateTemporaryDirectory();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var ct = shutdown.Token;
        var options = CreateServerOptions(workspace);
        try
        {
            await using var server = await RuntimeServer.StartAsync(options, ct);
            var serverTask = server.RunAsync(ct);
            try
            {
                await using var client = new RuntimeClient(new RuntimeClientOptions(server.PipeName,
                    Guid.NewGuid().ToString("N"), HandshakeSecret: options.HandshakeSecret));
                await client.ConnectAsync(ct);
                await using var connection = new SqliteConnection(
                    $"Data Source={Path.Combine(options.DataDirectory, "state.db")};Pooling=False");
                await connection.OpenAsync(ct);
                var repository = new SqliteSessionRepository(connection);
                var store = new ConversationStore(options.DataDirectory);

                var sessionIds = new string[conversationCount];
                for (var index = 0; index < conversationCount; index++)
                {
                    var session = await repository.CreateSessionAsync(
                        RuntimeMode.Expert, $"large-{index}", TimeSpan.FromMinutes(1), ct);
                    // 一轮从用户消息开始；只有先有用户记录，后面的助手消息才会被归入最新一轮。
                    await AppendTextAsync(store, session, "user", $"第 {index} 个问题", ct);
                    // 每个字符在 UTF-8 中占 3 个字节，20_000 个字符约 60 KB。
                    for (var reply = 0; reply < 3; reply++)
                    {
                        await AppendTextAsync(store, session, "assistant", new string('界', charactersPerMessage), ct);
                    }

                    sessionIds[index] = session;
                }

                var batch = await client.ReadSessionHistoryRoundsBatchAsync(new(sessionIds), ct);

                Assert.HasCount(conversationCount, batch.Items);
                foreach (var item in batch.Items)
                {
                    Assert.HasCount(4, item.Messages);
                    foreach (var message in item.Messages.Skip(1))
                    {
                        Assert.HasCount(1, message.Content);
                        Assert.AreEqual(charactersPerMessage, ((TextContentBlock)message.Content[0]).Text.Length);
                    }
                }
            }
            finally
            {
                await shutdown.CancelAsync();
                await serverTask;
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Timeout(120_000, CooperativeCancellation = true)]
    [TestMethod]
    public async Task BatchRead_TimingAgainstPerSessionRead()
    {
        const int conversationCount = 60;
        var workspace = CreateTemporaryDirectory();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var ct = shutdown.Token;
        var options = CreateServerOptions(workspace);
        try
        {
            await using var server = await RuntimeServer.StartAsync(options, ct);
            var serverTask = server.RunAsync(ct);
            try
            {
                await using var client = new RuntimeClient(new RuntimeClientOptions(server.PipeName,
                    Guid.NewGuid().ToString("N"), HandshakeSecret: options.HandshakeSecret));
                await client.ConnectAsync(ct);
                await using var connection = new SqliteConnection(
                    $"Data Source={Path.Combine(options.DataDirectory, "state.db")};Pooling=False");
                await connection.OpenAsync(ct);
                var repository = new SqliteSessionRepository(connection);
                var store = new ConversationStore(options.DataDirectory);

                var conversationIds = new List<string>(conversationCount);
                for (var index = 0; index < conversationCount; index++)
                {
                    var session = await repository.CreateSessionAsync(
                        RuntimeMode.Expert, $"timing-{index}", TimeSpan.FromMinutes(1), ct);
                    await AppendTextAsync(store, session, "user", $"第 {index} 条对话的提问", ct);
                    await AppendTextAsync(store, session, "assistant", $"第 {index} 条对话的回答", ct);
                    conversationIds.Add(session);
                }

                var ids = conversationIds.ToArray();
                _ = await MeasureAsync(() => client.ReadSessionHistoryRoundsBatchAsync(new(ids), ct).AsTask());
                _ = await MeasureAsync(() => Task.WhenAll(
                    ids.Select(id => client.ReadSessionHistoryRoundsAsync(new(id, 1), ct).AsTask())));

                var batch = new List<double>();
                var perSession = new List<double>();
                for (var round = 0; round < 7; round++)
                {
                    batch.Add(await MeasureAsync(() => client.ReadSessionHistoryRoundsBatchAsync(new(ids), ct).AsTask()));
                    perSession.Add(await MeasureAsync(
                        () => Task.WhenAll(ids.Select(id => client.ReadSessionHistoryRoundsAsync(new(id, 1), ct).AsTask()))));
                }

                TestContext.WriteLine(
                    $"BATCH_TIMING conversations={conversationCount}"
                    + $" batch_median_ms={Median(batch).ToString("F2", CultureInfo.InvariantCulture)}"
                    + $" per_session_median_ms={Median(perSession).ToString("F2", CultureInfo.InvariantCulture)}"
                    + $" batch_all=[{string.Join(", ", batch.Select(value => value.ToString("F1", CultureInfo.InvariantCulture)))}]"
                    + $" per_session_all=[{string.Join(", ", perSession.Select(value => value.ToString("F1", CultureInfo.InvariantCulture)))}]");
            }
            finally
            {
                await shutdown.CancelAsync();
                await serverTask;
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static async Task<double> MeasureAsync(Func<Task> action)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await action();
        return System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private static double Median(List<double> values)
    {
        var ordered = values.Order().ToArray();
        return ordered[ordered.Length / 2];
    }

    private static RuntimeServerOptions CreateServerOptions(string workspace)
        => new(workspace)
        {
            HandshakeSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            MemoryUserHome = Path.Combine(workspace, "home")
        };

    /// <summary>按宿主历史投影的方式拼接文本块：非空文本块之间空一行。</summary>
    private static string Text(SessionHistoryMessage message)
    {
        var text = new System.Text.StringBuilder();
        foreach (var block in message.Content.OfType<TextContentBlock>())
        {
            if (string.IsNullOrEmpty(block.Text))
            {
                continue;
            }

            if (text.Length > 0)
            {
                text.AppendLine().AppendLine();
            }

            text.Append(block.Text);
        }

        return text.ToString();
    }

    private static Task<ConversationRecordV1> AppendTextAsync(
        ConversationStore store, string session, string role, string text, CancellationToken ct)
        => AppendAsync(store, session, role, [new TextContentBlock(text)], ct);

    private static Task<ConversationRecordV1> AppendAsync(
        ConversationStore store, string session, string role, ContentBlock[] content, CancellationToken ct)
    {
        var element = JsonSerializer.SerializeToElement(content, RuntimeJsonContext.Default.ContentBlockArray);
        return store.AppendMessageAsync(
            session,
            "expert",
            new ConversationMessageDraft("round", "agent", role, element, DateTimeOffset.UtcNow),
            ct);
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "madorin-batch-read-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
