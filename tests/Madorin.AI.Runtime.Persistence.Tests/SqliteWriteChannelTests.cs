using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Entities;
using Madorin.AI.Runtime.Persistence.Abstractions;
using Madorin.AI.Runtime.Persistence.Files;
using Madorin.AI.Runtime.Persistence.Sqlite;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Madorin.AI.Runtime.Persistence.Tests;

[TestClass]
public sealed class SqliteWriteChannelTests
{
    public TestContext TestContext { get; set; }

    [TestMethod]
    public async Task EnqueueAsync_WithManyWrites_CommitsInBatchesAndNeverThrows()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
            }

            var channel = SqliteWriteChannel.GetOrCreate(
                $"Data Source={path};Pooling=False",
                batchSize: 32,
                flushInterval: TimeSpan.FromMilliseconds(10));
            for (var i = 0; i < 100; i++)
            {
                Assert.IsTrue(channel.TryEnqueue(new TestWriteWork(i)));
            }

            await channel.EnqueueAsync(new TestWriteWork(100));
            await Task.Delay(500, TestContext.CancellationToken);
            Assert.AreEqual(
                101,
                CountRows(path),
                $"failed={channel.FailedBatchCount}, dropped={channel.DroppedCount}, enqueued={channel.EnqueuedCount}");
            Assert.AreEqual(0L, channel.FailedBatchCount);
            Assert.AreEqual(101L, channel.EnqueuedCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    public async Task EnqueueAsync_WhenWorkThrows_DropsBatchWithoutPropagating()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
            }

            var channel = SqliteWriteChannel.GetOrCreate(
                $"Data Source={path};Pooling=False",
                batchSize: 1,
                flushInterval: TimeSpan.FromMilliseconds(10));
            Assert.IsTrue(channel.TryEnqueue(new ThrowingWriteWork()));
            await WaitUntilAsync(
                () => channel.FailedBatchCount >= 1,
                TestContext.CancellationToken);
            Assert.IsGreaterThanOrEqualTo(1L, channel.DroppedCount);
            await Task.Delay(50, TestContext.CancellationToken);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    public void Overlay_ReturnsLatestValueAndExpires()
    {
        var overlay = SqliteMemoryOverlay.ForDataSource(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db"));
        overlay.Set("key", "first", TimeSpan.FromMilliseconds(50));
        Assert.IsTrue(overlay.TryGet("key", out string? value));
        Assert.AreEqual("first", value);
        overlay.Set("key", "second", TimeSpan.FromSeconds(5));
        Assert.IsTrue(overlay.TryGet("key", out value));
        Assert.AreEqual("second", value);
        overlay.Set("expiring", "value", TimeSpan.FromMilliseconds(20));
        overlay.Set("background-prune", "value", TimeSpan.FromMilliseconds(20));
        Thread.Sleep(80);
        Assert.IsFalse(overlay.TryGet("expiring", out value));
        Assert.AreEqual(1, overlay.PruneExpired());
        Assert.IsFalse(overlay.TryGet("background-prune", out value));
    }

    [TestMethod]
    public async Task ExecuteAsync_ReturnsResultAndContinuesAfterFailure()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
            }

            var channel = SqliteWriteChannel.GetOrCreate(
                connectionString,
                batchSize: 16,
                flushInterval: TimeSpan.FromMilliseconds(10));
            var count = await channel.ExecuteAsync(
                async (connection, transaction, ct) =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "SELECT COUNT(*) FROM event_outbox;";
                    return Convert.ToInt64(
                        await command.ExecuteScalarAsync(ct),
                        System.Globalization.CultureInfo.InvariantCulture);
                },
                TestContext.CancellationToken);
            Assert.AreEqual(0L, count);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                await channel.ExecuteAsync<bool>(
                    (_, _, _) => throw new InvalidOperationException("injected"),
                    TestContext.CancellationToken));

            var inserted = await channel.ExecuteAsync(
                async (connection, transaction, ct) =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = """
                        INSERT INTO event_outbox(
                            gsn, run_id, run_sequence, message_type, payload, status, created_at)
                        VALUES(1, 'run', 0, 'x', '{}', 'pending', '2020-01-01T00:00:00.0000000+00:00');
                        """;
                    return await command.ExecuteNonQueryAsync(ct);
                },
                TestContext.CancellationToken);
            Assert.AreEqual(1, inserted);
            Assert.AreEqual(1L, CountRows(path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    public async Task EnqueueAsync_WhenQueueIsFull_WaitsForCapacity()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        BlockingWriteWork? blocker = null;
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
            }

            var channel = SqliteWriteChannel.GetOrCreate(
                connectionString,
                capacity: 1,
                batchSize: 1,
                flushInterval: TimeSpan.FromMilliseconds(10));
            blocker = new BlockingWriteWork(gsn: 1000);
            Assert.IsTrue(channel.TryEnqueue(blocker));
            await blocker.Started.WaitAsync(TestContext.CancellationToken);
            Assert.IsTrue(channel.TryEnqueue(new TestWriteWork(0)));

            var waiting = channel.EnqueueAsync(
                new TestWriteWork(1),
                TestContext.CancellationToken);
            await Task.Delay(50, TestContext.CancellationToken);
            Assert.IsFalse(waiting.IsCompleted);

            blocker.Release();
            Assert.IsTrue(await waiting.WaitAsync(TestContext.CancellationToken));
            await WaitUntilAsync(
                () => CountRows(path) == 2,
                TestContext.CancellationToken);
        }
        finally
        {
            blocker?.Release();
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    public async Task Outboxes_UsingSharedChannel_AllocateUniqueGsnAndPersistWatermark()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using var connectionA = new SqliteConnection(connectionString);
            await connectionA.OpenAsync(TestContext.CancellationToken);
            await SqliteSchema.EnsureCreatedAsync(connectionA, TestContext.CancellationToken);
            await using var connectionB = new SqliteConnection(connectionString);
            await connectionB.OpenAsync(TestContext.CancellationToken);

            var channel = SqliteWriteChannel.GetOrCreate(
                connectionString,
                batchSize: 64,
                flushInterval: TimeSpan.FromMilliseconds(10));
            using var outboxA = new SqliteEventOutbox(connectionA, writeQueue: channel);
            using var outboxB = new SqliteEventOutbox(connectionB, writeQueue: channel);

            var appends = Enumerable.Range(0, 100)
                .Select(index => (index & 1) == 0
                    ? outboxA.AppendAsync(
                        "run-a",
                        index,
                        "output.delta",
                        "{}",
                        TestContext.CancellationToken)
                    : outboxB.AppendAsync(
                        "run-b",
                        index,
                        "output.delta",
                        "{}",
                        TestContext.CancellationToken));
            var gsns = await Task.WhenAll(appends);

            Assert.AreEqual(100, gsns.Distinct().Count());
            await WaitUntilAsync(
                () => Scalar(path, "SELECT COUNT(*) FROM event_outbox;") == 100,
                TestContext.CancellationToken);
            Assert.AreEqual(101L, Scalar(path, "SELECT next_gsn FROM gsn_sequence WHERE id = 1;"));

            var sequences = await Task.WhenAll(
                Enumerable.Range(0, 40)
                    .Select(index => (index & 1) == 0
                        ? outboxA.GetNextRunSequenceAsync(
                            "run-shared",
                            TestContext.CancellationToken)
                        : outboxB.GetNextRunSequenceAsync(
                            "run-shared",
                            TestContext.CancellationToken)));
            CollectionAssert.AreEqual(
                Enumerable.Range(0, 40).Select(static value => (long)value).ToArray(),
                sequences.Order().ToArray());
            Assert.AreEqual(0L, channel.FailedBatchCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    public async Task ToolRepositories_SharingChannel_CommitConcurrentWrites()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
            }

            var channel = SqliteWriteChannel.GetOrCreate(
                connectionString,
                batchSize: 64,
                flushInterval: TimeSpan.FromMilliseconds(10));
            var workers = Enumerable.Range(0, 4)
                .Select(async worker =>
                {
                    await using var connection = new SqliteConnection(connectionString);
                    await connection.OpenAsync(TestContext.CancellationToken);
                    using var repository = new SqliteToolIntentRepository(connection, channel);
                    for (var index = 0; index < 25; index++)
                    {
                        var callId = $"call-{worker}-{index}";
                        Assert.IsTrue(await repository.InsertPendingAsync(
                            callId,
                            $"invocation-{worker}-{index}",
                            $"run-{worker}",
                            $"session-{worker}",
                            "test.tool",
                            "hash",
                            TestContext.CancellationToken));
                        await repository.UpdateStatusAsync(
                            callId,
                            "succeeded",
                            resultJson: "{}",
                            errorMessage: null,
                            TestContext.CancellationToken);
                    }
                });
            await Task.WhenAll(workers);

            Assert.AreEqual(
                100L,
                Scalar(path, "SELECT COUNT(*) FROM tool_intents WHERE status = 'succeeded';"));
            Assert.AreEqual(0L, channel.FailedBatchCount);
            Assert.AreEqual(0L, channel.DroppedCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    public async Task SessionToolAndOutbox_SharedChannel_HandleConcurrentHighLoad()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
            }

            var channel = SqliteWriteChannel.GetOrCreate(
                connectionString,
                capacity: 512,
                batchSize: 128,
                flushInterval: TimeSpan.FromMilliseconds(10));
            string[] runIds;
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                var repository = new SqliteSessionRepository(connection, writeQueue: channel);
                var sessionId = await repository.CreateSessionAsync(
                    RuntimeMode.Expert,
                    "session-key",
                    TimeSpan.FromHours(1),
                    TestContext.CancellationToken);
                runIds = new string[20];
                for (var index = 0; index < runIds.Length; index++)
                {
                    runIds[index] = await repository.CreateRunAsync(
                        sessionId,
                        $"run-key-{index}",
                        TimeSpan.FromHours(1),
                        TestContext.CancellationToken);
                }
            }

            var workers = runIds.Select(async (runId, index) =>
            {
                await using var sessionConnection = new SqliteConnection(connectionString);
                await sessionConnection.OpenAsync(TestContext.CancellationToken);
                var sessionRepository = new SqliteSessionRepository(
                    sessionConnection,
                    writeQueue: channel);
                await sessionRepository.TransitionRunStatusAsync(
                    runId,
                    RunStatus.Accepted,
                    RunStatus.Preparing,
                    TestContext.CancellationToken);
                await sessionRepository.TransitionRunStatusAsync(
                    runId,
                    RunStatus.Preparing,
                    RunStatus.Running,
                    TestContext.CancellationToken);
                await sessionRepository.UpdateRunProgressAsync(
                    runId,
                    RunStatus.Running,
                    phase: "running",
                    currentStep: $"step-{index}",
                    completedUnits: 1,
                    totalUnits: 2,
                    lastRunSequence: 0,
                    errorJson: null,
                    TestContext.CancellationToken);

                await using var toolConnection = new SqliteConnection(connectionString);
                await toolConnection.OpenAsync(TestContext.CancellationToken);
                using var toolRepository = new SqliteToolIntentRepository(
                    toolConnection,
                    channel);
                var callId = $"call-{index}";
                Assert.IsTrue(await toolRepository.InsertPendingAsync(
                    callId,
                    $"invocation-{index}",
                    runId,
                    "session",
                    "test.tool",
                    "hash",
                    TestContext.CancellationToken));
                await toolRepository.UpdateStatusAsync(
                    callId,
                    "succeeded",
                    resultJson: "{}",
                    errorMessage: null,
                    TestContext.CancellationToken);

                await using var outboxConnection = new SqliteConnection(connectionString);
                await outboxConnection.OpenAsync(TestContext.CancellationToken);
                using var outbox = new SqliteEventOutbox(
                    outboxConnection,
                    writeQueue: channel);
                await outbox.AppendAsync(
                    runId,
                    runSequence: 0,
                    "output.delta",
                    "{}",
                    TestContext.CancellationToken);
            });
            await Task.WhenAll(workers);

            Assert.AreEqual(
                20L,
                Scalar(path, "SELECT COUNT(*) FROM runs WHERE status = 'Running';"));
            Assert.AreEqual(
                20L,
                Scalar(path, "SELECT COUNT(*) FROM tool_intents WHERE status = 'succeeded';"));
            await WaitUntilAsync(
                () => Scalar(path, "SELECT COUNT(*) FROM event_outbox;") == 20,
                TestContext.CancellationToken);
            Assert.AreEqual(0L, channel.FailedBatchCount);
            Assert.AreEqual(0L, channel.DroppedCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    public async Task RunProgress_IsImmediatelyVisibleAndPersistedAsynchronously()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        BlockingWriteWork? blocker = null;
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(TestContext.CancellationToken);
            await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
            var channel = SqliteWriteChannel.GetOrCreate(
                connectionString,
                capacity: 16,
                batchSize: 16,
                flushInterval: TimeSpan.FromMilliseconds(10));
            var repository = new SqliteSessionRepository(connection, writeQueue: channel);
            var sessionId = await repository.CreateSessionAsync(
                RuntimeMode.Expert,
                "overlay-session",
                TimeSpan.FromHours(1),
                TestContext.CancellationToken);
            var runId = await repository.CreateRunAsync(
                sessionId,
                "overlay-run",
                TimeSpan.FromHours(1),
                TestContext.CancellationToken);

            await repository.UpdateRunProgressAsync(
                runId,
                RunStatus.Running,
                phase: "running",
                currentStep: "step-overlay",
                completedUnits: 2,
                totalUnits: 5,
                lastRunSequence: 3,
                errorJson: null,
                TestContext.CancellationToken);

            var status = await repository.GetRunStatusAsync(runId, TestContext.CancellationToken);
            var snapshot = await repository.GetRunSnapshotAsync(runId, TestContext.CancellationToken);
            Assert.AreEqual(RunStatus.Running, status);
            Assert.IsNotNull(snapshot);
            Assert.AreEqual("step-overlay", snapshot.CurrentStep);
            Assert.AreEqual(2, snapshot.CompletedUnits);
            Assert.AreEqual(5, snapshot.TotalUnits);
            Assert.AreEqual(3, snapshot.LastRunSequence);

            blocker = new BlockingWriteWork(gsn: 1001);
            Assert.IsTrue(channel.TryEnqueue(blocker));
            await blocker.Started.WaitAsync(TestContext.CancellationToken);
            await repository.UpdateRunProgressAsync(
                runId,
                RunStatus.Running,
                phase: "running",
                currentStep: "step-overlay-pending",
                completedUnits: 3,
                totalUnits: 5,
                lastRunSequence: 4,
                errorJson: null,
                TestContext.CancellationToken);
            var pending = await repository.GetRunSnapshotAsync(runId, TestContext.CancellationToken);
            Assert.IsNotNull(pending);
            Assert.AreEqual("step-overlay-pending", pending.CurrentStep);
            Assert.AreEqual(3, pending.CompletedUnits);
            Assert.AreEqual(4, pending.LastRunSequence);
            Assert.AreNotEqual(
                "step-overlay-pending",
                ScalarText(
                    path,
                    "SELECT current_step FROM runs WHERE run_id = '" + runId + "';"));

            blocker.Release();
            blocker = null;
            await WaitUntilAsync(
                () => ScalarText(
                    path,
                    "SELECT current_step FROM runs WHERE run_id = '" + runId + "';")
                    == "step-overlay-pending",
                TestContext.CancellationToken);
            Assert.AreEqual(0L, channel.FailedBatchCount);
        }
        finally
        {
            blocker?.Release();
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    public async Task CleanupAsync_RemovesOnlyAcknowledgedOldOutboxRows()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-history-cleanup-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO event_outbox(gsn, run_id, run_sequence, message_type, payload, status, created_at, acked_at)
                    VALUES(1, 'run-old', 0, 'x', '{}', 'acknowledged', '2020-01-01T00:00:00.0000000+00:00', '2020-01-01T00:00:00.0000000+00:00'),
                          (2, 'run-new', 0, 'x', '{}', 'acknowledged', '2099-01-01T00:00:00.0000000+00:00', '2099-01-01T00:00:00.0000000+00:00'),
                          (3, 'run-pending', 0, 'x', '{}', 'pending', '2020-01-01T00:00:00.0000000+00:00', NULL),
                          (4, 'run-created-old-acked-new', 0, 'x', '{}', 'acknowledged', '2020-01-01T00:00:00.0000000+00:00', '2099-01-01T00:00:00.0000000+00:00'),
                          (5, 'run-created-new-acked-old', 0, 'x', '{}', 'acknowledged', '2099-01-01T00:00:00.0000000+00:00', '2020-01-01T00:00:00.0000000+00:00');
                    """;
                await command.ExecuteNonQueryAsync(TestContext.CancellationToken);
            }

            var result = await SqliteHistoryCleanup.CleanupAsync(
                connectionString,
                TimeSpan.FromDays(1),
                TimeSpan.FromDays(1),
                TestContext.CancellationToken);

            Assert.AreEqual(2, result.DeletedOutboxRows);
            Assert.AreEqual(3, CountRows(path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task AcknowledgedWatermark_IsPersistedByQueueAndSurvivesCleanup()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(TestContext.CancellationToken);
            await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
            var channel = SqliteWriteChannel.GetOrCreate(
                connectionString,
                batchSize: 32,
                flushInterval: TimeSpan.FromMilliseconds(10));
            using var outbox = new SqliteEventOutbox(
                connection,
                writeQueue: channel);

            var first = await outbox.AppendAsync(
                "ack-run",
                0,
                "run.accepted",
                "{}",
                TestContext.CancellationToken);
            var second = await outbox.AppendAsync(
                "ack-run",
                1,
                "run.completed",
                "{}",
                TestContext.CancellationToken);
            await outbox.AcknowledgeAsync(second, TestContext.CancellationToken);
            await channel.FlushAsync(TestContext.CancellationToken);

            Assert.AreEqual(
                second,
                Scalar(path, "SELECT last_acked_gsn FROM gsn_sequence WHERE id = 1;"));
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    UPDATE event_outbox
                    SET acked_at = '2020-01-01T00:00:00.0000000+00:00'
                    WHERE gsn <= $lastAcked;
                    """;
                command.Parameters.AddWithValue("$lastAcked", second);
                await command.ExecuteNonQueryAsync(TestContext.CancellationToken);
            }

            var cleanup = await SqliteHistoryCleanup.CleanupAsync(
                connectionString,
                TimeSpan.FromMinutes(2),
                TimeSpan.FromDays(30),
                channel,
                TestContext.CancellationToken);
            Assert.AreEqual(2, cleanup.DeletedOutboxRows);
            Assert.AreEqual(0L, CountRows(path));

            using var restarted = new SqliteEventOutbox(connection);
            Assert.AreEqual(
                second,
                await restarted.GetAcknowledgedGsnAsync(TestContext.CancellationToken));
            Assert.AreEqual(
                checked(second + 1),
                await restarted.AppendAsync(
                    "after-cleanup",
                    0,
                    "run.accepted",
                    "{}",
                    TestContext.CancellationToken));
            Assert.IsGreaterThan(first, second);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task SchemaVersion24_InitializesAcknowledgedWatermarkFromAcknowledgedOutbox()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(TestContext.CancellationToken);
            await SqliteSchema.MigrateAsync(
                connection,
                0,
                23,
                TestContext.CancellationToken);
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    UPDATE gsn_sequence
                    SET next_gsn = 10
                    WHERE id = 1;

                    INSERT INTO event_outbox(
                        gsn,
                        run_id,
                        run_sequence,
                        message_type,
                        payload,
                        status,
                        created_at,
                        acked_at)
                    VALUES(
                        7,
                        'acknowledged-run',
                        0,
                        'run.completed',
                        '{}',
                        'acknowledged',
                        '2026-01-01T00:00:00.0000000+00:00',
                        '2026-01-01T00:01:00.0000000+00:00'),
                        (
                        9,
                        'pending-run',
                        0,
                        'run.accepted',
                        '{}',
                        'pending',
                        '2026-01-01T00:02:00.0000000+00:00',
                        NULL);
                    """;
                await command.ExecuteNonQueryAsync(TestContext.CancellationToken);
            }

            await SqliteSchema.MigrateAsync(
                connection,
                23,
                24,
                TestContext.CancellationToken);

            Assert.AreEqual(
                24,
                await SqliteSchema.ValidateReadOnlyAsync(
                    connection,
                    TestContext.CancellationToken));
            Assert.AreEqual(
                7L,
                Scalar(path, "SELECT last_acked_gsn FROM gsn_sequence WHERE id = 1;"));
            Assert.AreEqual(
                10L,
                Scalar(path, "SELECT next_gsn FROM gsn_sequence WHERE id = 1;"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CleanupAsync_DeletesOutboxInBatches_WithOrWithoutQueue(bool useQueue)
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-history-cleanup-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(connection, TestContext.CancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    WITH digits(value) AS (
                        VALUES(0), (1), (2), (3), (4), (5), (6), (7), (8), (9)
                    ),
                    numbers(value) AS (
                        SELECT a.value + b.value * 10 + c.value * 100 + d.value * 1000
                        FROM digits AS a
                        CROSS JOIN digits AS b
                        CROSS JOIN digits AS c
                        CROSS JOIN digits AS d
                    )
                    INSERT INTO event_outbox(
                        gsn,
                        run_id,
                        run_sequence,
                        message_type,
                        payload,
                        status,
                        created_at,
                        acked_at)
                    SELECT
                        value + 1,
                        'batch-old-' || value,
                        0,
                        'x',
                        '{}',
                        'acknowledged',
                        '2020-01-01T00:00:00.0000000+00:00',
                        '2020-01-01T00:00:00.0000000+00:00'
                    FROM numbers
                    WHERE value < 5001;

                    INSERT INTO event_outbox(
                        gsn,
                        run_id,
                        run_sequence,
                        message_type,
                        payload,
                        status,
                        created_at,
                        acked_at)
                    VALUES(
                        100000,
                        'batch-new',
                        0,
                        'x',
                        '{}',
                        'acknowledged',
                        '2099-01-01T00:00:00.0000000+00:00',
                        '2099-01-01T00:00:00.0000000+00:00');
                    """;
                await command.ExecuteNonQueryAsync(TestContext.CancellationToken);
            }

            var writeQueue = useQueue
                ? SqliteWriteChannel.GetOrCreate(
                    connectionString,
                    batchSize: 64,
                    flushInterval: TimeSpan.FromMilliseconds(10))
                : null;
            var result = await SqliteHistoryCleanup.CleanupAsync(
                connectionString,
                TimeSpan.FromDays(1),
                TimeSpan.FromDays(1),
                writeQueue,
                TestContext.CancellationToken);

            Assert.AreEqual(5001, result.DeletedOutboxRows);
            Assert.AreEqual(
                1L,
                Scalar(
                    path,
                    "SELECT COUNT(*) FROM event_outbox WHERE run_id = 'batch-new';"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task ConversationStore_IndexWritesUseChannelWithoutBlockingAppend()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(root, "data");
        var path = Path.Combine(dataDirectory, "state.db");
        Directory.CreateDirectory(dataDirectory);
        BlockingWriteWork? blocker = null;
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(
                    connection,
                    TestContext.CancellationToken);
            }

            var channel = SqliteWriteChannel.GetOrCreate(
                connectionString,
                batchSize: 32,
                flushInterval: TimeSpan.FromMilliseconds(10));
            blocker = new BlockingWriteWork();
            Assert.IsTrue(channel.TryEnqueue(blocker));
            await blocker.Started.WaitAsync(TestContext.CancellationToken);
            var store = new ConversationStore(
                dataDirectory,
                indexWriteChannel: channel);

            var record = await store.AppendMessageAsync(
                    "queued-index-session",
                    CreateDraft("queued index write"),
                    TestContext.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken);

            Assert.AreEqual(1L, record.Sequence);
            Assert.AreEqual(
                0L,
                Scalar(
                    path,
                    "SELECT COUNT(*) FROM message_index WHERE session_id = 'queued-index-session';"));
            blocker.Release();
            blocker = null;
            await WaitUntilAsync(
                () => Scalar(
                    path,
                    "SELECT COUNT(*) FROM message_index WHERE session_id = 'queued-index-session';") == 1L,
                TestContext.CancellationToken);
            Assert.AreEqual(0L, channel.FailedBatchCount);
        }
        finally
        {
            blocker?.Release();
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task FlushAsync_WaitsForQueuedWritesAndReleasesConnection()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        BlockingWriteWork? blocker = null;
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(
                    connection,
                    TestContext.CancellationToken);
            }

            var channel = SqliteWriteChannel.GetOrCreate(
                connectionString,
                batchSize: 32,
                flushInterval: TimeSpan.FromMilliseconds(10));
            blocker = new BlockingWriteWork(insertsRow: true, gsn: 42);
            Assert.IsTrue(channel.TryEnqueue(blocker));
            await blocker.Started.WaitAsync(TestContext.CancellationToken);
            var flush = channel.FlushAsync(TestContext.CancellationToken);
            await Task.Delay(20, TestContext.CancellationToken);
            Assert.IsFalse(flush.IsCompleted);

            blocker.Release();
            blocker = null;
            await flush.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken);
            Assert.AreEqual(1L, CountRows(path));

            File.Delete(path);
            Assert.IsFalse(File.Exists(path));
        }
        finally
        {
            blocker?.Release();
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ConversationStore_ConcurrentIndexRepairAndAppend_DoesNotLockDatabase()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "madorin-write-channel-tests",
            Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(root, "data");
        var path = Path.Combine(dataDirectory, "state.db");
        Directory.CreateDirectory(dataDirectory);
        try
        {
            var connectionString = $"Data Source={path};Pooling=False";
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.CancellationToken);
                await SqliteSchema.EnsureCreatedAsync(
                    connection,
                    TestContext.CancellationToken);
            }

            var channel = SqliteWriteChannel.GetOrCreate(connectionString);
            var seedStore = new ConversationStore(
                dataDirectory,
                indexWriteChannel: channel);
            const string session = "concurrent-index-session";
            for (var index = 0; index < 100; index++)
            {
                await seedStore.AppendMessageAsync(
                    session,
                    CreateDraft($"seed-{index}"),
                    TestContext.CancellationToken);
            }

            await channel.FlushAsync(TestContext.CancellationToken);
            var before = Scalar(
                path,
                $"SELECT COUNT(*) FROM message_index WHERE session_id = '{session}';");
            Assert.AreEqual(100L, before);

            using var start = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, 4)
                .Select(index => Task.Run(
                    async () =>
                    {
                        var store = new ConversationStore(
                            dataDirectory,
                            indexWriteChannel: channel);
                        start.Wait(TestContext.CancellationToken);
                        for (var attempt = 0; attempt < 8; attempt++)
                        {
                            await store.ReadAllAsync(
                                session,
                                TestContext.CancellationToken);
                            await store.AppendMessageAsync(
                                session,
                                CreateDraft($"writer-{index}-{attempt}"),
                                TestContext.CancellationToken);
                        }
                    },
                    TestContext.CancellationToken))
                .ToArray();

            start.Set();
            await Task.WhenAll(tasks);
            await channel.FlushAsync(TestContext.CancellationToken);

            Assert.AreEqual(
                132L,
                Scalar(
                    path,
                    $"SELECT COUNT(*) FROM message_index WHERE session_id = '{session}';"));
            Assert.HasCount(
                132,
                await new ConversationStore(dataDirectory).ReadAllAsync(
                    session,
                    TestContext.CancellationToken));
            Assert.AreEqual(0L, channel.FailedBatchCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 100; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20, ct);
        }

        Assert.Fail("Timed out waiting for the write channel to flush.");
    }

    private static long CountRows(string path)
    {
        return Scalar(path, "SELECT COUNT(*) FROM event_outbox;");
    }

    private static long Scalar(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(command.ExecuteScalar() ?? 0L);
    }

    private static string? ScalarText(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }

    private static ConversationMessageDraft CreateDraft(string text)
    {
        var encodedText = JsonEncodedText.Encode(text).ToString();
        using var document = JsonDocument.Parse(
            $"[{{\"type\":\"text\",\"text\":\"{encodedText}\"}}]");
        return new ConversationMessageDraft(
            "invocation-channel",
            "agent-channel",
            "user",
            document.RootElement.Clone(),
            DateTimeOffset.UtcNow);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class TestWriteWork(int sequence) : SqliteWriteWork
    {
        public override async ValueTask ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            CancellationToken ct = default)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO event_outbox(gsn, run_id, run_sequence, message_type, payload, status, created_at)
                VALUES($gsn, 'run', $sequence, 'x', '{}', 'pending', '2020-01-01T00:00:00.0000000+00:00');
                """;
            command.Parameters.AddWithValue("$gsn", sequence + 1);
            command.Parameters.AddWithValue("$sequence", sequence);
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    private sealed class ThrowingWriteWork : SqliteWriteWork
    {
        public override ValueTask ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            CancellationToken ct = default) =>
            throw new InvalidOperationException("injected");
    }

    private sealed class BlockingWriteWork(bool insertsRow = false, int gsn = 1) : SqliteWriteWork
    {
        private readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Release() => _release.TrySetResult(true);

        public override async ValueTask ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            CancellationToken ct = default)
        {
            if (insertsRow)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO event_outbox(
                        gsn, run_id, run_sequence, message_type, payload, status, created_at)
                    VALUES($gsn, 'blocker', 0, 'x', '{}', 'pending', '2020-01-01T00:00:00.0000000+00:00');
                    """;
                command.Parameters.AddWithValue("$gsn", gsn);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            _started.TrySetResult(true);
            await _release.Task.WaitAsync(ct).ConfigureAwait(false);
        }
    }
}
