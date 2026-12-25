using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Madorin.AI.Runtime.Client;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Contracts.Serialization;
using Madorin.AI.Runtime.Entities;
using Madorin.AI.Runtime.Persistence.Files;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Server;
using Madorin.AI.Runtime.Transport.NamedPipes;

namespace Madorin.AI.Runtime.EndToEnd.Tests;

[TestClass]
public sealed class RuntimeControlTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(90_000, CooperativeCancellation = true)]
    public async Task ReleasedCli_HistoryLimitDoesNotDisconnectTheOwningClient()
    {
        var cli = Environment.GetEnvironmentVariable("MADORIN_COMPAT_TEST_CLI");
        if (string.IsNullOrWhiteSpace(cli)) { Assert.Inconclusive("Set MADORIN_COMPAT_TEST_CLI to a released Runtime executable."); }
        var workspace = CreateTemporaryDirectory();
        try
        {
            var data = Path.Combine(workspace, ".madorin");
            var ct = TestContext.CancellationToken;
            var options = new RuntimeClientOptions("isolated", Guid.NewGuid().ToString("N"), RuntimeExecutablePath: cli,
                WorkspaceDirectory: workspace, DataDirectory: data, StartPolicy: RuntimeStartPolicy.AlwaysStart);
            await using var client = await RuntimeClient.CreateAsync(options, ct);
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(data, "state.db")};Pooling=False");
            await connection.OpenAsync(ct);
            var session = await new Madorin.AI.Runtime.Persistence.Sqlite.SqliteSessionRepository(connection)
                .CreateSessionAsync(RuntimeMode.Expert, "compat", TimeSpan.FromMinutes(1), ct);
            var store = new ConversationStore(data);
            var size = 0;
            async Task AddAsync(string role, int characters)
            {
                var content = JsonSerializer.SerializeToElement<ContentBlock[]>([new TextContentBlock(new string('界', characters))], RuntimeJsonContext.Default.ContentBlockArray);
                await store.AppendMessageAsync(session, "expert", new ConversationMessageDraft("round", "agent", role, content, DateTimeOffset.UtcNow), ct);
                size += characters;
            }
            await AddAsync("user", 1);
            for (var index = 0; index < 8; index++) { await AddAsync("assistant", 25_000); }
            var page = await client.ReadSessionHistoryRoundsAsync(new(session, 1), ct);
            Assert.HasCount(9, page.Messages);
            Assert.AreEqual(size, page.Messages.SelectMany(item => item.Content).OfType<TextContentBlock>().Sum(block => block.Text.Length));
            await AddAsync("user", 200_000);
            if (Environment.GetEnvironmentVariable("MADORIN_COMPAT_SINGLE_RECORD_UNSUPPORTED") == "1")
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.ReadSessionHistoryAsync(new(session, 9, 1), ct));
                StringAssert.Contains(error.Message, "-32099");
            }
            else
            {
                var large = await client.ReadSessionHistoryAsync(new(session, 9, 1), ct);
                Assert.AreEqual(200_000, ((TextContentBlock)large.Messages.Single().Content.Single()).Text.Length);
            }
            await client.HeartbeatAsync(ct);
            Assert.AreEqual(RuntimeClientState.Connected, client.State);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OversizedHistory_RestoresCompleteRoundAndKeepsControlConnection()
    {
        var workspace = CreateTemporaryDirectory();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var ct = shutdown.Token;
        var options = new RuntimeServerOptions(workspace)
        {
            HandshakeSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ProviderResolver = _ => new CompletingProviderAdapter(),
            MemoryUserHome = Path.Combine(workspace, "home")
        };
        try
        {
            await using var server = await RuntimeServer.StartAsync(options, ct);
            var serverTask = server.RunAsync(ct);
            try
            {
                await using var client = new RuntimeClient(new RuntimeClientOptions(server.PipeName,
                    Guid.NewGuid().ToString("N"), HandshakeSecret: options.HandshakeSecret));
                await client.ConnectAsync(ct);
                var run = await client.StartNewSessionRunAsync(CreateRequest("history", "history-run"), ct);
                await ReadRunEventAsync(client, run, MessageTypes.RunCompleted, ct);
                var session = (await client.QueryRunAsync(run, ct)).SessionId;
                var store = new ConversationStore(options.DataDirectory);
                var text = new string('界', 200_000);
                var content = JsonSerializer.SerializeToElement<ContentBlock[]>([new TextContentBlock(text)],
                    RuntimeJsonContext.Default.ContentBlockArray);
                var record = await store.AppendMessageAsync(session, "expert", new ConversationMessageDraft(
                    "large-round", "agent", "user", content, DateTimeOffset.UtcNow), ct);
                var parameters = new SessionHistoryRoundsReadParameters(session, RoundCount: 1);
                var legacy = await client.ControlPeer.SendRequestAsync(MessageTypes.SessionHistoryRoundsRead,
                    JsonSerializer.SerializeToElement(parameters, RuntimeJsonContext.Default.SessionHistoryRoundsReadParameters), ct);
                Assert.AreEqual(-32099, legacy.Error?.Code);

                var roundsTask = client.ReadSessionHistoryRoundsAsync(parameters, ct).AsTask();
                var recordsTask = client.ReadSessionHistoryAsync(new SessionHistoryReadParameters(session,
                    Cursor: record.Sequence - 1, PageSize: 1), ct).AsTask();
                await Task.WhenAll(roundsTask, recordsTask, client.HeartbeatAsync(ct).AsTask());
                var rounds = await roundsTask;
                Assert.AreEqual(record.Sequence, rounds.OldestUserSequence);
                Assert.IsTrue(rounds.HasOlder);
                Assert.AreEqual(text, ((TextContentBlock)rounds.Messages.Single().Content.Single()).Text);
                var records = await recordsTask;
                Assert.AreEqual(text, ((TextContentBlock)records.Messages.Single().Content.Single()).Text);
                Assert.IsNull(records.NextCursor);
                var older = await client.ReadSessionHistoryRoundsAsync(parameters with { BeforeSequence = record.Sequence }, ct);
                Assert.IsTrue(older.Messages.All(message => message.Sequence < record.Sequence));
                Assert.IsNotEmpty(older.Messages);

                var medium = JsonSerializer.SerializeToElement<ContentBlock[]>([new TextContentBlock(new string('界', 55_000))],
                    RuntimeJsonContext.Default.ContentBlockArray);
                var sequences = new List<long>();
                for (var index = 0; index < 5; index++)
                {
                    var added = await store.AppendMessageAsync(session, "expert", new ConversationMessageDraft(
                        "small-round-" + index, "agent", "user", medium, DateTimeOffset.UtcNow), ct);
                    sequences.Add(added.Sequence);
                }
                var newest = await client.ControlPeer.SendRequestAsync(MessageTypes.SessionHistoryRoundsRead,
                    JsonSerializer.SerializeToElement(parameters with { RoundCount = 5 }, RuntimeJsonContext.Default.SessionHistoryRoundsReadParameters), ct);
                var slice = newest.Result!.Value.Deserialize(RuntimeJsonContext.Default.SessionHistoryRoundsReadResult)!;
                Assert.IsTrue(slice.HasOlder);
                Assert.IsTrue(slice.Messages.Length is > 0 and < 5);
                CollectionAssert.AreEqual(sequences.TakeLast(slice.Messages.Length).ToArray(), slice.Messages.Select(message => message.Sequence).ToArray());
                var previous = await client.ControlPeer.SendRequestAsync(MessageTypes.SessionHistoryRoundsRead,
                    JsonSerializer.SerializeToElement(parameters with { BeforeSequence = slice.OldestUserSequence }, RuntimeJsonContext.Default.SessionHistoryRoundsReadParameters), ct);
                var preceding = previous.Result!.Value.Deserialize(RuntimeJsonContext.Default.SessionHistoryRoundsReadResult)!;
                Assert.AreEqual(slice.OldestUserSequence - 1, preceding.Messages.Single().Sequence);
                Assert.AreEqual(RuntimeClientState.Connected, client.State);
            }
            finally
            {
                await shutdown.CancelAsync();
                await serverTask;
            }
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task BlockingRun_ReturnsImmediately_EnforcesCapacity_AndCancels()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var pipePrefix = $"madorin.ai.runtime.test.{Guid.NewGuid():N}";
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var provider = new BlockingProviderAdapter();
        using var serverCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);

        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = pipePrefix,
                    MaxConcurrentRuns = 1,
                    HandshakeSecret = secret,
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = _ => provider
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(serverCancellation.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);

            var responseStopwatch = Stopwatch.StartNew();
            var runId = await client.StartNewSessionRunAsync(
                CreateRequest("session-1", "run-1"),
                timeout.Token);
            responseStopwatch.Stop();
            Assert.IsLessThan(TimeSpan.FromSeconds(1), responseStopwatch.Elapsed);
            await provider.Started.WaitAsync(timeout.Token);

            var repeatedRunId = await client.StartNewSessionRunAsync(
                CreateRequest("session-1", "run-1"),
                timeout.Token);
            Assert.AreEqual(runId, repeatedRunId);
            var conflict = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await client.StartNewSessionRunAsync(
                    CreateRequest("session-1", "run-1", "different"),
                    timeout.Token));
            StringAssert.Contains(conflict.Message, "different request payload");

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await client.StartNewSessionRunAsync(
                    CreateRequest("session-2", "run-2"),
                    timeout.Token));

            var cancelStopwatch = Stopwatch.StartNew();
            Assert.IsTrue(await client.CancelRunAsync(runId, timeout.Token));
            RuntimeEventEnvelope? cancelled = null;
            await foreach (var envelope in client.ReadEventsAsync(0, timeout.Token))
            {
                if (envelope.RunId == runId
                    && envelope.MessageType == MessageTypes.RunCancelled)
                {
                    cancelled = envelope;
                    break;
                }
            }

            cancelStopwatch.Stop();
            Assert.IsNotNull(cancelled);
            Assert.AreEqual(instanceId, cancelled.RuntimeInstanceId);
            Assert.IsLessThan(TimeSpan.FromSeconds(1), cancelStopwatch.Elapsed);
            await client.AcknowledgeEventsAsync(cancelled.Gsn, timeout.Token);
            await client.QueryRunAsync(runId, timeout.Token);
            Assert.IsFalse(await client.CancelRunAsync(runId, timeout.Token));

            serverCancellation.Cancel();
            await serverTask;
        }
        finally
        {
            serverCancellation.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ProviderCapacity_WhenOneProviderIsFull_AllowsAnotherProvider()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var providerA = new BlockingProviderAdapter("provider-a");
        var providerB = new BlockingProviderAdapter("provider-b");
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.provider-capacity.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    MaxConcurrentRuns = 2,
                    MaxConcurrentRunsPerProvider = 1,
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = selection =>
                        selection.DefaultSelection.ProviderId == providerA.ProviderId
                            ? providerA
                            : providerB
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);

            var runA = await client.StartNewSessionRunAsync(
                CreateRequest("provider-a-session", "provider-a-run", providerId: "provider-a"),
                timeout.Token);
            await providerA.Started.WaitAsync(timeout.Token);

            var providerCapacity = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await client.StartNewSessionRunAsync(
                    CreateRequest(
                        "provider-a-session-2",
                        "provider-a-run-2",
                        providerId: "provider-a"),
                    timeout.Token));
            StringAssert.Contains(providerCapacity.Message, "Provider 'provider-a'");

            var runB = await client.StartNewSessionRunAsync(
                CreateRequest("provider-b-session", "provider-b-run", providerId: "provider-b"),
                timeout.Token);
            await providerB.Started.WaitAsync(timeout.Token);

            await client.CancelRunAsync(runA, timeout.Token);
            await client.CancelRunAsync(runB, timeout.Token);
            await providerA.CancellationObserved.WaitAsync(timeout.Token);
            await providerB.CancellationObserved.WaitAsync(timeout.Token);

            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ConcurrentRuns_CancellingOne_DoesNotCancelTheOther()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var providerA = new BlockingProviderAdapter("provider-a");
        var providerB = new BlockingProviderAdapter("provider-b");
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.run-isolation.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    MaxConcurrentRuns = 2,
                    MaxConcurrentRunsPerProvider = 1,
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = selection =>
                        selection.DefaultSelection.ProviderId == providerA.ProviderId
                            ? providerA
                            : providerB
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);

            var runA = await client.StartNewSessionRunAsync(
                CreateRequest("isolation-session-a", "isolation-run-a", providerId: "provider-a"),
                timeout.Token);
            var runB = await client.StartNewSessionRunAsync(
                CreateRequest("isolation-session-b", "isolation-run-b", providerId: "provider-b"),
                timeout.Token);
            await Task.WhenAll(
                providerA.Started.WaitAsync(timeout.Token),
                providerB.Started.WaitAsync(timeout.Token));

            await client.CancelRunAsync(runA, timeout.Token);
            await providerA.CancellationObserved.WaitAsync(timeout.Token);
            var unexpectedCancellation = await Task.WhenAny(
                providerB.CancellationObserved,
                Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token));
            Assert.AreNotSame(providerB.CancellationObserved, unexpectedCancellation);

            await client.CancelRunAsync(runB, timeout.Token);
            await providerB.CancellationObserved.WaitAsync(timeout.Token);

            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task RunTimeout_BlockingProvider_EmitsRunTimedOutAndPersistsFailedState()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var provider = new BlockingProviderAdapter();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.run-timeout.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    RunTimeout = TimeSpan.FromSeconds(1),
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = _ => provider
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);

            var runId = await client.StartNewSessionRunAsync(
                CreateRequest("timeout-session", "timeout-run"),
                timeout.Token);
            await provider.Started.WaitAsync(timeout.Token);
            var failedEnvelope = await ReadRunEventAsync(
                client,
                runId,
                MessageTypes.RunFailed,
                timeout.Token);
            var failed = JsonSerializer.Deserialize(
                failedEnvelope.Payload,
                RuntimeJsonContext.Default.RunFailedEvent);

            Assert.IsNotNull(failed);
            Assert.AreEqual(RuntimeErrorCodes.RunTimedOut, failed.Error.Code);
            await provider.CancellationObserved.WaitAsync(timeout.Token);
            var snapshot = await client.QueryRunAsync(runId, timeout.Token);
            Assert.AreEqual(RunStatus.Failed, snapshot.Status);

            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task RunInactivityTimeout_ActiveStreamingRun_CompletesBeyondTotalWindow()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var provider = new SlowStreamingProviderAdapter();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.run-inactivity.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    RunTimeout = TimeSpan.FromSeconds(1),
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = _ => provider
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await client.ConnectAsync(timeout.Token);

            var runId = await client.StartNewSessionRunAsync(
                CreateRequest("inactivity-session", "inactivity-run"),
                timeout.Token);
            await ReadRunEventAsync(
                client,
                runId,
                MessageTypes.RunCompleted,
                timeout.Token);
            var snapshot = await client.QueryRunAsync(runId, timeout.Token);
            Assert.AreEqual(RunStatus.Completed, snapshot.Status);

            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task HostLeaseTimeout_CancelsOwnedRunAndDisconnectsSession()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var provider = new BlockingProviderAdapter();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.lease.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    HeartbeatIntervalSeconds = 1,
                    HostLeaseTimeout = TimeSpan.FromMilliseconds(300),
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = _ => provider
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret,
                    EnableBackgroundHeartbeat: false));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);
            await client.StartNewSessionRunAsync(
                CreateRequest("lease-session", "lease-run"),
                timeout.Token);
            await provider.Started.WaitAsync(timeout.Token);

            await provider.CancellationObserved.WaitAsync(timeout.Token);
            await WaitUntilAsync(
                () => server.ConnectedSessionCount == 0,
                TimeSpan.FromSeconds(5),
                timeout.Token);

            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task HostLeaseTimeout_AfterControlDisconnect_CancelsOwnedRun()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var hostInstanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var provider = new BlockingProviderAdapter();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.disconnect-lease.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    HeartbeatIntervalSeconds = 1,
                    HostLeaseTimeout = TimeSpan.FromMilliseconds(300),
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = _ => provider
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    hostInstanceId,
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);
            var runId = await client.StartNewSessionRunAsync(
                CreateRequest("disconnect-lease-session", "disconnect-lease-run"),
                timeout.Token);
            await provider.Started.WaitAsync(timeout.Token);

            await server.DisconnectControlChannelsAsync();
            await WaitUntilAsync(
                () => server.ConnectedSessionCount == 0,
                TimeSpan.FromSeconds(5),
                timeout.Token);

            await provider.CancellationObserved.WaitAsync(timeout.Token);
            await client.ReconnectAsync(timeout.Token);
            RunQueryResult? run = null;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTimeOffset.UtcNow < deadline)
            {
                run = await client.QueryRunAsync(runId, timeout.Token);
                if (run.Status == RunStatus.Cancelled)
                {
                    break;
                }

                await Task.Delay(20, timeout.Token);
            }

            Assert.IsNotNull(run);
            Assert.AreEqual(RunStatus.Cancelled, run.Status);

            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task CompletedRun_CanQueryPersistedTerminalText_AndUnknownRunFails()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.query.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = _ => new CompletingProviderAdapter()
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);

            var runId = await client.StartNewSessionRunAsync(
                CreateRequest("query-session", "query-run"),
                timeout.Token);
            RuntimeEventEnvelope? completed = null;
            await foreach (var envelope in client.ReadEventsAsync(0, timeout.Token))
            {
                if (envelope.RunId == runId
                    && envelope.MessageType == MessageTypes.RunCompleted)
                {
                    completed = envelope;
                    break;
                }
            }

            Assert.IsNotNull(completed);
            var result = await client.QueryRunAsync(runId, timeout.Token);
            Assert.AreEqual(runId, result.RunId);
            Assert.AreEqual(RunStatus.Completed, result.Status);
            Assert.AreEqual("The answer is 42.", result.TerminalText);

            var unknownRun = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await client.QueryRunAsync("missing-run", timeout.Token));
            StringAssert.Contains(unknownRun.Message, "was not found");

            await client.AcknowledgeEventsAsync(completed.Gsn, timeout.Token);
            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task SessionMetadata_SelectionAndExistingRun_RoundTrip()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.session-metadata.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = _ => new CompletingProviderAdapter()
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);

            var firstRunId = await client.StartNewSessionRunAsync(
                CreateRequest("metadata-session", "metadata-run-1"),
                timeout.Token);
            var firstCompleted = await ReadRunEventAsync(
                client,
                firstRunId,
                MessageTypes.RunCompleted,
                timeout.Token);
            await client.AcknowledgeEventsAsync(firstCompleted.Gsn, timeout.Token);
            var firstRun = await client.QueryRunAsync(firstRunId, timeout.Token);

            var session = await client.GetSessionAsync(firstRun.SessionId, timeout.Token);
            Assert.AreEqual(RuntimeMode.Expert, session.Mode);
            Assert.IsNotNull(session.Selection);
            Assert.AreEqual(1, session.Selection.SelectionVersion);
            Assert.AreEqual(
                string.Empty,
                ((ExpertModeOptions)session.Selection.ModeOptions).Agent.SystemPrompt);
            Assert.IsTrue(session.IsFullyRecoverable);
            Assert.IsEmpty(session.RecoveryDiagnostics);

            var resume = await client.ResumeSessionAsync(firstRun.SessionId, timeout.Token);
            Assert.AreEqual(1, resume.LatestSelectionVersion);
            Assert.HasCount(0, resume.NeededDefinitions);
            Assert.AreEqual(firstRunId, resume.LatestRun?.RunId);

            var updatedSelection = CreateSelection(2, "Updated system prompt.");
            var persistedSelection = await client.UpdateSessionSelectionAsync(
                new SessionSelectionUpdateParameters(
                    firstRun.SessionId,
                    ExpectedSelectionVersion: 1,
                    updatedSelection),
                timeout.Token);
            Assert.AreEqual(2, persistedSelection.SelectionVersion);
            Assert.AreEqual(
                string.Empty,
                ((ExpertModeOptions)persistedSelection.ModeOptions).Agent.SystemPrompt);
            var conflict = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await client.UpdateSessionSelectionAsync(
                    new SessionSelectionUpdateParameters(
                        firstRun.SessionId,
                        ExpectedSelectionVersion: 1,
                        CreateSelection(3, "Conflicting prompt.")),
                    timeout.Token));
            StringAssert.Contains(conflict.Message, "no longer current");

            var secondRunId = await client.StartExistingSessionRunAsync(
                new ExistingSessionRunRequest(
                    firstRun.SessionId,
                    "metadata-run-2",
                    InputOverride: [new TextContentBlock("continue")],
                    ExpectedSelectionVersion: 2),
                timeout.Token);
            RuntimeEventEnvelope? secondTerminal = null;
            await foreach (var envelope in client.ReadEventsAsync(0, timeout.Token))
            {
                if (envelope.RunId == secondRunId
                    && envelope.MessageType is MessageTypes.RunCompleted
                        or MessageTypes.RunFailed
                        or MessageTypes.RunCancelled)
                {
                    secondTerminal = envelope;
                    break;
                }
            }

            Assert.IsNotNull(secondTerminal);
            Assert.AreEqual(
                MessageTypes.RunCompleted,
                secondTerminal.MessageType,
                secondTerminal.Payload.GetRawText());
            await client.AcknowledgeEventsAsync(secondTerminal.Gsn, timeout.Token);
            var secondRun = await client.QueryRunAsync(secondRunId, timeout.Token);
            Assert.AreEqual(firstRun.SessionId, secondRun.SessionId);

            var firstPage = await client.ListSessionMessagesAsync(
                new SessionMessagesListParameters(firstRun.SessionId, PageSize: 2),
                timeout.Token);
            Assert.HasCount(2, firstPage.Messages);
            Assert.IsNotNull(firstPage.NextCursor);
            var secondPage = await client.ListSessionMessagesAsync(
                new SessionMessagesListParameters(
                    firstRun.SessionId,
                    firstPage.NextCursor,
                    PageSize: 2),
                timeout.Token);
            Assert.HasCount(2, secondPage.Messages);
            Assert.IsGreaterThan(
                firstPage.Messages[^1].Sequence,
                secondPage.Messages[0].Sequence);

            var history = await client.ReadSessionHistoryAsync(
                new SessionHistoryReadParameters(firstRun.SessionId, PageSize: 100),
                timeout.Token);
            Assert.IsGreaterThanOrEqualTo(2, history.Messages.Length);
            Assert.IsTrue(
                history.Messages.Any(static message =>
                    message.Content.OfType<TextContentBlock>().Any(static block =>
                        !string.IsNullOrWhiteSpace(block.Text))),
                "session.history.read must return message text.");
            Assert.AreEqual("user", history.Messages[0].Role.ToLowerInvariant());

            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task SessionRehydrate_AfterRuntimeRestart_AcceptsChangedDefinitionBeforeExistingRun()
    {
        var workspace = CreateTemporaryDirectory();
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        const string systemPrompt = "Persisted system prompt.";

        try
        {
            string sessionId;
            using (var firstShutdown = CancellationTokenSource.CreateLinkedTokenSource(
                       TestContext.CancellationToken))
            {
                var firstInstanceId = Guid.NewGuid().ToString("N");
                await using var firstServer = await RuntimeServer.StartAsync(
                    new RuntimeServerOptions(workspace)
                    {
                        InstanceId = firstInstanceId,
                        PipePrefix = $"madorin.session-rehydrate.first.{Guid.NewGuid():N}",
                        HandshakeSecret = secret,
                        MemoryUserHome = Path.Combine(workspace, "home"),
                        ProviderResolver = _ => new CompletingProviderAdapter()
                    },
                    TestContext.CancellationToken);
                var firstServerTask = firstServer.RunAsync(firstShutdown.Token);
                await using var firstClient = new RuntimeClient(
                    new RuntimeClientOptions(
                        firstServer.PipeName,
                        Guid.NewGuid().ToString("N"),
                        ExpectedRuntimeInstanceId: firstInstanceId,
                        HandshakeSecret: secret));
                using var firstTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                    TestContext.CancellationToken);
                firstTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                await firstClient.ConnectAsync(firstTimeout.Token);

                var firstRunId = await firstClient.StartNewSessionRunAsync(
                    new NewSessionRunRequest(
                        "rehydrate-session",
                        "rehydrate-run-1",
                        RuntimeMode.Expert,
                        CreateSelection(1, systemPrompt),
                        [new TextContentBlock("start")]),
                    firstTimeout.Token);
                var firstCompleted = await ReadRunEventAsync(
                    firstClient,
                    firstRunId,
                    MessageTypes.RunCompleted,
                    firstTimeout.Token);
                await firstClient.AcknowledgeEventsAsync(
                    firstCompleted.Gsn,
                    firstTimeout.Token);
                sessionId = (await firstClient.QueryRunAsync(
                    firstRunId,
                    firstTimeout.Token)).SessionId;

                firstShutdown.Cancel();
                await firstServerTask;
            }

            using var secondShutdown = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            var secondInstanceId = Guid.NewGuid().ToString("N");
            await using var secondServer = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = secondInstanceId,
                    PipePrefix = $"madorin.session-rehydrate.second.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = _ => new CompletingProviderAdapter()
                },
                TestContext.CancellationToken);
            var secondServerTask = secondServer.RunAsync(secondShutdown.Token);
            await using var secondClient = new RuntimeClient(
                new RuntimeClientOptions(
                    secondServer.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: secondInstanceId,
                    HandshakeSecret: secret));
            using var secondTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            secondTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            await secondClient.ConnectAsync(secondTimeout.Token);

            var resume = await secondClient.ResumeSessionAsync(sessionId, secondTimeout.Token);
            Assert.IsEmpty(resume.NeededDefinitions);

            var beforeRehydrate = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await secondClient.StartExistingSessionRunAsync(
                    new ExistingSessionRunRequest(
                        sessionId,
                        "rehydrate-run-2",
                        InputOverride: [new TextContentBlock("blocked")]),
                    secondTimeout.Token));
            StringAssert.Contains(beforeRehydrate.Message, "TurnOverride");

            var mismatched = await secondClient.RehydrateSessionAsync(
                new SessionRehydrateParameters(
                    sessionId,
                    [new AgentDefinition(new AgentRef("agent-1", "v2", "updated prompt"))]),
                secondTimeout.Token);
            Assert.AreEqual("Ready", mismatched.Status);
            Assert.HasCount(0, mismatched.Mismatched);

            var secondRunId = await secondClient.StartExistingSessionRunAsync(
                new ExistingSessionRunRequest(
                    sessionId,
                    "rehydrate-run-2",
                    InputOverride: [new TextContentBlock("continue")]),
                secondTimeout.Token);
            var secondCompleted = await ReadRunEventAsync(
                secondClient,
                secondRunId,
                MessageTypes.RunCompleted,
                secondTimeout.Token);
            await secondClient.AcknowledgeEventsAsync(
                secondCompleted.Gsn,
                secondTimeout.Token);
            Assert.AreEqual(
                sessionId,
                (await secondClient.QueryRunAsync(secondRunId, secondTimeout.Token)).SessionId);

            secondShutdown.Cancel();
            await secondServerTask;
        }
        finally
        {
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ExistingSessionRun_WhenSessionIsActive_RejectsUntilLeaseIsReleased()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var provider = new BlockingProviderAdapter();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.session-capacity.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    MaxConcurrentRuns = 2,
                    MaxConcurrentRunsPerProvider = 2,
                    MaxConcurrentRunsPerSession = 1,
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = _ => provider
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);

            var firstRunId = await client.StartNewSessionRunAsync(
                CreateRequest("serial-session", "serial-run-1"),
                timeout.Token);
            await provider.Started.WaitAsync(timeout.Token);
            var firstRun = await client.QueryRunAsync(firstRunId, timeout.Token);
            var blocked = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await client.StartExistingSessionRunAsync(
                    new ExistingSessionRunRequest(
                        firstRun.SessionId,
                        "serial-run-2",
                        InputOverride: [new TextContentBlock("blocked")]),
                    timeout.Token));
            StringAssert.Contains(blocked.Message, "Session");

            await client.CancelRunAsync(firstRunId, timeout.Token);
            var cancelled = await ReadRunEventAsync(
                client,
                firstRunId,
                MessageTypes.RunCancelled,
                timeout.Token);
            await client.AcknowledgeEventsAsync(cancelled.Gsn, timeout.Token);

            string? secondRunId = null;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
            while (secondRunId is null && DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    secondRunId = await client.StartExistingSessionRunAsync(
                        new ExistingSessionRunRequest(
                            firstRun.SessionId,
                            "serial-run-2",
                            InputOverride: [new TextContentBlock("accepted")]),
                        timeout.Token);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains(
                    "Session",
                    StringComparison.Ordinal))
                {
                    await Task.Delay(20, timeout.Token);
                }
            }

            Assert.IsNotNull(secondRunId);
            await client.CancelRunAsync(secondRunId, timeout.Token);
            var secondCancelled = await ReadRunEventAsync(
                client,
                secondRunId,
                MessageTypes.RunCancelled,
                timeout.Token);
            await client.AcknowledgeEventsAsync(secondCancelled.Gsn, timeout.Token);

            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ExistingSessionRun_TurnOverride_DoesNotPersistNextTurnSelection()
    {
        var workspace = CreateTemporaryDirectory();
        var instanceId = Guid.NewGuid().ToString("N");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.CancellationToken);
        try
        {
            await using var server = await RuntimeServer.StartAsync(
                new RuntimeServerOptions(workspace)
                {
                    InstanceId = instanceId,
                    PipePrefix = $"madorin.turn-override.{Guid.NewGuid():N}",
                    HandshakeSecret = secret,
                    MemoryUserHome = Path.Combine(workspace, "home"),
                    ProviderResolver = selection => new CompletingProviderAdapter(
                        selection.DefaultSelection.ProviderId,
                        selection.DefaultSelection.ModelId)
                },
                TestContext.CancellationToken);
            var serverTask = server.RunAsync(shutdown.Token);
            await using var client = new RuntimeClient(
                new RuntimeClientOptions(
                    server.PipeName,
                    Guid.NewGuid().ToString("N"),
                    ExpectedRuntimeInstanceId: instanceId,
                    HandshakeSecret: secret));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(timeout.Token);

            var firstRunId = await client.StartNewSessionRunAsync(
                CreateRequest(
                    "turn-override-session",
                    "turn-override-run-1",
                    providerId: "persisted-provider"),
                timeout.Token);
            var firstCompleted = await ReadRunEventAsync(
                client,
                firstRunId,
                MessageTypes.RunCompleted,
                timeout.Token);
            await client.AcknowledgeEventsAsync(firstCompleted.Gsn, timeout.Token);
            var firstRun = await client.QueryRunAsync(firstRunId, timeout.Token);
            var sessionId = firstRun.SessionId;

            var initialSession = await client.GetSessionAsync(sessionId, timeout.Token);
            Assert.IsNotNull(initialSession.Selection);
            Assert.AreEqual(1, initialSession.Selection.SelectionVersion);
            Assert.AreEqual(
                "persisted-provider",
                initialSession.Selection.DefaultSelection.ProviderId);

            var turnOverride = new NextTurnSelection(
                99,
                RuntimeMode.Expert,
                new DefaultSelection("override-provider", "override-model"),
                new ExpertModeOptions(
                    new AgentRef("agent-2", "v2", "Wait until cancelled.")));

            var secondRunId = await client.StartExistingSessionRunAsync(
                new ExistingSessionRunRequest(
                    sessionId,
                    "turn-override-run-2",
                    TurnOverride: turnOverride,
                    InputOverride: [new TextContentBlock("continue")],
                    ExpectedSelectionVersion: 1),
                timeout.Token);
            var secondCompleted = await ReadRunEventAsync(
                client,
                secondRunId,
                MessageTypes.RunCompleted,
                timeout.Token);
            await client.AcknowledgeEventsAsync(secondCompleted.Gsn, timeout.Token);

            var finalSession = await client.GetSessionAsync(sessionId, timeout.Token);
            Assert.IsNotNull(finalSession.Selection);
            Assert.AreEqual(1, finalSession.Selection.SelectionVersion);
            Assert.AreEqual(
                "persisted-provider",
                finalSession.Selection.DefaultSelection.ProviderId);
            Assert.AreEqual(
                "blocking-model",
                finalSession.Selection.DefaultSelection.ModelId);
            Assert.AreNotEqual(99, finalSession.Selection.SelectionVersion);
            Assert.AreNotEqual(
                "override-provider",
                finalSession.Selection.DefaultSelection.ProviderId);

            shutdown.Cancel();
            await serverTask;
        }
        finally
        {
            shutdown.Cancel();
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }


    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task RunInvocationsList_ReturnsSnapshotBeforeFirstDeltaAndPaginates()
    {
        var workspace = CreateTemporaryDirectory();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var ct = shutdown.Token;
        var adapter = new GatedDeltaProviderAdapter();
        var options = new RuntimeServerOptions(workspace)
        {
            HandshakeSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ProviderResolver = _ => adapter,
            MemoryUserHome = Path.Combine(workspace, "home")
        };
        try
        {
            await using var server = await RuntimeServer.StartAsync(options, ct);
            var serverTask = server.RunAsync(ct);
            try
            {
                await using var client = new RuntimeClient(new RuntimeClientOptions(server.PipeName,
                    Guid.NewGuid().ToString("N"), HandshakeSecret: options.HandshakeSecret));
                await client.ConnectAsync(ct);
                Assert.IsTrue(client.NegotiatedCapabilities?.RunInvocationsList);

                var run = await client.StartNewSessionRunAsync(CreateRequest("inv-list", "inv-list-run", providerId: adapter.ProviderId), ct);
                // Provider 已进入流式但尚未产出任何 delta：快照必须在 invocation.started 之前已可查。
                await adapter.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

                var first = await client.ListRunInvocationsAsync(new(run, PageSize: 1), ct);
                Assert.HasCount(1, first.Items);
                var item = first.Items[0];
                Assert.AreEqual(run, item.RunId);
                Assert.AreEqual("primary", item.Kind);
                Assert.AreEqual("expert", item.Mode);
                Assert.AreEqual("started", item.Status);
                Assert.IsNotNull(item.StartedAt);

                // 单次顶层调用只产生一个快照：PageSize=1 时已到末尾，不应再给出下一页游标。
                Assert.IsNull(first.NextCursor);

                adapter.Release.TrySetResult();
                // 同一次事件读取里取 invocation.started 与运行终态；SDK 同一时刻只允许一个事件读取者。
                InvocationStartedEvent? startedPayload = null;
                await foreach (var envelope in client.ReadEventsAsync(0, ct))
                {
                    if (envelope.RunId != run)
                    {
                        continue;
                    }

                    if (string.Equals(envelope.MessageType, MessageTypes.InvocationStarted, StringComparison.Ordinal))
                    {
                        startedPayload = envelope.Payload.Deserialize(RuntimeJsonContext.Default.InvocationStartedEvent);
                    }
                    else if (string.Equals(envelope.MessageType, MessageTypes.RunCompleted, StringComparison.Ordinal))
                    {
                        break;
                    }
                }

                // 事件通道随后给出的 invocation.started 必须与控制面返回的 InvocationId 一致。
                Assert.IsNotNull(startedPayload);
                Assert.AreEqual(item.InvocationId, startedPayload.InvocationId);


            }
            finally
            {
                adapter.Release.TrySetResult();
                shutdown.Cancel();
                try { await serverTask; }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task RunInvocationsList_UnknownRun_ReturnsNotFoundAndInvalidParametersRejected()
    {
        var workspace = CreateTemporaryDirectory();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var ct = shutdown.Token;
        var options = new RuntimeServerOptions(workspace)
        {
            HandshakeSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ProviderResolver = _ => new CompletingProviderAdapter(),
            MemoryUserHome = Path.Combine(workspace, "home")
        };
        try
        {
            await using var server = await RuntimeServer.StartAsync(options, ct);
            var serverTask = server.RunAsync(ct);
            try
            {
                await using var client = new RuntimeClient(new RuntimeClientOptions(server.PipeName,
                    Guid.NewGuid().ToString("N"), HandshakeSecret: options.HandshakeSecret));
                await client.ConnectAsync(ct);

                var missing = await client.ControlPeer.SendRequestAsync(MessageTypes.RunInvocationsList,
                    JsonSerializer.SerializeToElement(new RunInvocationsListParameters("missing-run"), RuntimeJsonContext.Default.RunInvocationsListParameters), ct);
                Assert.AreEqual(-32004, missing.Error?.Code);

                var invalid = await client.ControlPeer.SendRequestAsync(MessageTypes.RunInvocationsList,
                    JsonSerializer.SerializeToElement(new RunInvocationsListParameters("x", PageSize: 501), RuntimeJsonContext.Default.RunInvocationsListParameters), ct);
                Assert.AreEqual(-32602, invalid.Error?.Code);
            }
            finally
            {
                shutdown.Cancel();
                try { await serverTask; }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(workspace, recursive: true);
        }
    }

    /// <summary>进入流式后先停住，直到测试放行才产出 delta；用于证明快照早于首个增量可查。</summary>
    private sealed class GatedDeltaProviderAdapter : IRuntimeProviderAdapter
    {
        public string ProviderId => "gated";

        public ProviderCapabilities Capabilities { get; } = new(Streaming: true);

        public IReadOnlyList<ProviderModel> Models { get; } =
            [new("gated-model", "Gated Model", ContextWindow: 8192)];

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<RuntimeProviderEvent> CompleteStreamingAsync(
            RuntimeProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            yield return new TextDeltaProviderEvent(request.InvocationId, "released");
            yield return new InvocationCompletedProviderEvent(request.InvocationId, "stop");
        }

        public Task ValidateCapabilitiesAsync(ContentBlock[] input, CancellationToken ct = default) => Task.CompletedTask;
    }
    private static NewSessionRunRequest CreateRequest(
        string sessionIdempotencyKey,
        string runIdempotencyKey,
        string input = "start",
        string providerId = "blocking") =>
        new(
            sessionIdempotencyKey,
            runIdempotencyKey,
            RuntimeMode.Expert,
            CreateSelection(1, "Wait until cancelled.", providerId),
            [new TextContentBlock(input)]);

    private static NextTurnSelection CreateSelection(
        int version,
        string systemPrompt,
        string providerId = "blocking") =>
        new(
            version,
            RuntimeMode.Expert,
            new DefaultSelection(providerId, "blocking-model"),
            new ExpertModeOptions(
                new AgentRef("agent-1", $"v{version}", systemPrompt)));

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "madorin-runtime-control-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task WaitUntilAsync(
        Func<bool> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!predicate() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20, cancellationToken);
        }

        Assert.IsTrue(predicate(), "The expected server state was not reached before timeout.");
    }

    private static async Task<RuntimeEventEnvelope> ReadRunEventAsync(
        RuntimeClient client,
        string runId,
        string messageType,
        CancellationToken cancellationToken)
    {
        await foreach (var envelope in client.ReadEventsAsync(0, cancellationToken))
        {
            if (envelope.RunId == runId
                && string.Equals(envelope.MessageType, messageType, StringComparison.Ordinal))
            {
                return envelope;
            }
        }

        throw new InvalidOperationException(
            $"Run '{runId}' did not emit '{messageType}'.");
    }

    private sealed class BlockingProviderAdapter(string providerId = "blocking")
        : IRuntimeProviderAdapter
    {
        private readonly TaskCompletionSource _started = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancellationObserved = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public string ProviderId { get; } = providerId;

        public ProviderCapabilities Capabilities { get; } = new(Streaming: true);

        public IReadOnlyList<ProviderModel> Models { get; } =
            [new("blocking-model", "Blocking Model", ContextWindow: 8192)];

        public Task Started => _started.Task;

        public Task CancellationObserved => _cancellationObserved.Task;

        public async IAsyncEnumerable<RuntimeProviderEvent> CompleteStreamingAsync(
            RuntimeProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            _started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _cancellationObserved.TrySetResult();
                throw;
            }

            yield break;
        }

        public Task ValidateCapabilitiesAsync(
            ContentBlock[] input,
            CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class SlowStreamingProviderAdapter(string providerId = "blocking")
        : IRuntimeProviderAdapter
    {
        public string ProviderId { get; } = providerId;

        public ProviderCapabilities Capabilities { get; } = new(Streaming: true);

        public IReadOnlyList<ProviderModel> Models { get; } =
            [new("blocking-model", "Slow Streaming Model", ContextWindow: 8192)];

        public async IAsyncEnumerable<RuntimeProviderEvent> CompleteStreamingAsync(
            RuntimeProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var index = 0; index < 10; index++)
            {
                await Task.Delay(250, ct);
                yield return new TextDeltaProviderEvent(request.InvocationId, $"chunk-{index} ");
            }

            yield return new InvocationCompletedProviderEvent(request.InvocationId, "stop");
        }

        public Task ValidateCapabilitiesAsync(
            ContentBlock[] input,
            CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class CompletingProviderAdapter(
        string providerId = "blocking",
        string modelId = "blocking-model") : IRuntimeProviderAdapter
    {
        public string ProviderId => providerId;

        public ProviderCapabilities Capabilities { get; } = new(Streaming: true);

        public IReadOnlyList<ProviderModel> Models { get; } =
            [new(modelId, "Completing Model", ContextWindow: 8192)];

        public async IAsyncEnumerable<RuntimeProviderEvent> CompleteStreamingAsync(
            RuntimeProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();

            // 支持工作模式：总经理返回计划，Worker 返回结果
            if (string.Equals(request.AgentId, "gm-agent", StringComparison.Ordinal))
            {
                // 总经理生成计划（新格式：二级步骤结构）
                yield return new TextDeltaProviderEvent(
                    request.InvocationId,
                    """{"planVersion":"1","goal":"Complete the work","steps":[{"stepId":"step-1","title":"Main Step","description":"Execute the task","subSteps":[{"subStepId":"step-1.1","goal":"Execute the task","instruction":"Complete the work","targetAgentId":"worker-agent","expectedOutput":"Task result"}]}]}""");
                yield return new InvocationCompletedProviderEvent(request.InvocationId, "stop");
                yield break;
            }

            if (string.Equals(request.AgentId, "worker-agent", StringComparison.Ordinal))
            {
                // Worker Agent 执行步骤
                yield return new TextDeltaProviderEvent(request.InvocationId, "Task completed successfully.");
                yield return new InvocationCompletedProviderEvent(request.InvocationId, "stop");
                yield break;
            }

            // 默认行为（用于非工作模式）
            yield return new TextDeltaProviderEvent(request.InvocationId, "The answer is ");
            yield return new TextDeltaProviderEvent(request.InvocationId, "42.");
            yield return new InvocationCompletedProviderEvent(request.InvocationId, "stop");
        }

        public Task ValidateCapabilitiesAsync(
            ContentBlock[] input,
            CancellationToken ct = default) => Task.CompletedTask;
    }
}
