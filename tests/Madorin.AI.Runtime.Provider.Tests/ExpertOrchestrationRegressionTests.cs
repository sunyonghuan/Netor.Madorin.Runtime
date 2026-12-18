using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Contracts.Expert;
using Madorin.AI.Runtime.Contracts.Serialization;
using Madorin.AI.Runtime.Entities;
using Madorin.AI.Runtime.Modes.Expert;
using Madorin.AI.Runtime.Persistence.Files;
using Madorin.AI.Runtime.Persistence.Sqlite;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Services.AgentJobs;
using Madorin.AI.Runtime.Services.Tools;
using Madorin.AI.Runtime.Tools.Abstractions;
using Madorin.AI.Runtime.Tools.Builtin;
using Microsoft.Data.Sqlite;

namespace Madorin.AI.Runtime.Provider.Tests;

[TestClass]
public sealed class ExpertOrchestrationRegressionTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Run_UnknownWindowReachesProviderAndPreservesServerError(bool serverRejects)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Primary.ContextWindow = null;
        var expectedError = new RuntimeError("provider_context_limit", "provider",
            "The server rejected the request context.", false, null, "server-diagnostic");
        fixture.Primary.Failure = serverRejects ? expectedError : null;

        var events = await fixture.RunWithoutContextPolicyAsync();

        var request = Assert.ContainsSingle(fixture.Primary.Requests);
        Assert.AreEqual("primary-model", request.ModelId);
        Assert.AreEqual(128, request.MaxTokens);
        Assert.AreEqual(128, request.RequestControl?.MaxTokens);
        Assert.IsTrue(request.Messages.SelectMany(message => message.Content)
            .OfType<TextContentBlock>().Any(block => block.Text == "hello without a configured window"));
        Assert.IsFalse(events.Any(item => item.MessageType == MessageTypes.ContextProjectionAdjusted));
        if (serverRejects)
        {
            var failed = Assert.ContainsSingle(events.Where(item => item.MessageType == MessageTypes.RunFailed));
            var payload = failed.Payload.Deserialize(RuntimeJsonContext.Default.RunFailedEvent);
            Assert.AreEqual(expectedError, payload!.Error);
        }
        else
        {
            Assert.ContainsSingle(events.Where(item => item.MessageType == MessageTypes.RunCompleted));
            Assert.IsFalse(events.Any(item => item.MessageType == MessageTypes.RunFailed));
        }
    }

    [TestMethod]
    public async Task Run_Delegation_InvokesResolvedProviderAndItsDefaultModel()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        Assert.HasCount(0, fixture.Primary.Requests);
        Assert.HasCount(1, fixture.Child.Requests);
        var request = fixture.Child.Requests.Single();
        Assert.AreEqual("child", request.ProviderId);
        Assert.AreEqual("child-model", request.ModelId);
        Assert.AreEqual("Reviewer", request.AgentId);
    }

    [TestMethod]
    public async Task ChildToolLoop_CompactsForChildWindowAndKeepsTaskAndLastReceipt()
    {
        var tool = new ToolDescriptor(BuiltinToolRegistry.FileAttachToolId, "mcli", "Read", "Read notes", "{}");
        await using var fixture = await Fixture.CreateAsync(true, new ToolCatalogSnapshot("0", "0", [tool]));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "notes.txt"), new string('x', 7000), TestContext.CancellationToken);
        fixture.Child.FileReadRounds = 3;
        fixture.Child.ContextWindow = 5000;
        await fixture.GrantChildReadsAsync(TestContext.CancellationToken);
        await fixture.StartAsync(new ExpertContextPolicy("Summary", 60_000, 1, SummaryProviderId: "primary", SummaryModelId: "primary-model", TriggerMessageCount: 4));
        var children = fixture.Child.Requests.ToArray();
        Assert.HasCount(4, children);
        Assert.IsTrue(children.All(request => ProviderTokenEstimator.Estimate(request).InputTokens <= 4500));
        Assert.IsTrue(children.All(request => request.Messages[1].Content.OfType<TextContentBlock>().Any(block => block.Text == "review")));
        Assert.IsNotEmpty(fixture.Primary.Requests);
        Assert.IsTrue(fixture.Primary.Requests.All(request => request.AgentId == "session-compactor"));
        var receipt = children[^1].Messages[^1].Content.OfType<ToolResultContentBlock>().Single();
        Assert.AreEqual("read-3", receipt.CallId);
        Assert.IsTrue(
            receipt.Success,
            string.Join(" ", receipt.Content.OfType<TextContentBlock>().Select(block => block.Text)));
        Assert.AreEqual(receipt.CallId, children[^1].Messages[^2].Content.OfType<ToolCallContentBlock>().Single().CallId);
    }

    [TestMethod]
    public async Task CreateIfMissing_CapabilitiesReuseExistingAgent_InBothRoutes()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        var result = await fixture.RouteAsync("RouteDelegateAgentToolAsync",
            "mcli_delegate_agent",
            """{"agentName":"missing","task":"review","createIfMissing":true,"temporary":true,"capabilities":["REVIEW","code"]}""");
        Assert.IsTrue(result.Success);
        var job = fixture.Jobs.Create(new AgentJobCreateRequest("missing", "review",
            CreateIfMissing: true, Temporary: true, Capabilities: ["review", "CODE"]), "r", "s", "primary");
        var wait = await fixture.Jobs.WaitAsync([job.JobId], 5_000, TestContext.CancellationToken);
        Assert.IsTrue(wait.AllSucceeded);
        Assert.HasCount(3, fixture.Child.Requests);
        Assert.IsTrue(fixture.Child.Requests.All(r => r.AgentId == "Reviewer"));
    }

    [TestMethod]
    [DataRow("code reviewer", "missing-capability", "Reviewer")]
    [DataRow("REVIEWER", "missing-capability", "Reviewer")]
    [DataRow("missing", "missing-capability", "temporary")]
    public async Task Delegate_MatchesNamesIgnoringCase_OrCreatesOnlyWhenUnmatched(string name, string capability, string expected)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        var json = $$"""{"agentName":"{{name}}","task":"review","createIfMissing":true,"temporary":true,"capabilities":["{{capability}}"]}""";
        var result = await fixture.RouteAsync("RouteDelegateAgentToolAsync", "mcli_delegate_agent", json);
        Assert.IsTrue(result.Success);
        if (expected == "temporary")
        {
            Assert.HasCount(1, fixture.Primary.Requests);
            Assert.AreNotEqual("primary", fixture.Primary.Requests.Single().AgentId);
            Assert.HasCount(1, fixture.Child.Requests);
        }
        else
        {
            Assert.HasCount(2, fixture.Child.Requests);
            Assert.AreEqual(expected, fixture.Child.Requests.Last().AgentId);
            Assert.HasCount(0, fixture.Primary.Requests);
        }
    }

    [TestMethod]
    public async Task CompletedAndSkipped_PersistsCompleted_AndDoesNotRestoreOlderPlan()
    {
        await using var fixture = await Fixture.CreateAsync();
        var manager = new ExpertPlanManager(fixture.Root);
        var draft = new CreateExpertPlanRequest("review", [new("one", "one"), new("two", "two")]);
        await manager.CreatePlanAsync("s", "r", draft);
        await manager.CreatePlanAsync("s", "r", draft);
        await manager.UpdateStepStatusAsync("one", "r", ExpertStepStatus.Completed);
        var completed = await manager.UpdateStepStatusAsync("two", "r", ExpertStepStatus.Skipped);
        Assert.AreEqual(ExpertPlanStatus.Completed, completed.Status);
        Assert.IsTrue(completed.Steps.All(step => step.CompletedAt is not null));
        var restored = await new ExpertPlanManager(fixture.Root).RestoreActivePlanAsync("s");
        Assert.IsNull(restored);
        Assert.HasCount(1, Directory.GetFiles(fixture.Root, "*-completed.json", SearchOption.AllDirectories));
    }

    [TestMethod]
    public async Task Plan_CancelledSavePreservesState_AndMixedCasePolicyPersistsEvidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        var manager = new ExpertPlanManager(fixture.Root);
        await manager.CreatePlanAsync("s", "r", new("review",
            [new("one", "one", ExecutionPolicy: "primaryagent"), new("two", "two")]));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => manager.UpdateStepStatusAsync(
            "one", "r", ExpertStepStatus.Completed, ct: cancelled.Token));
        Assert.AreEqual(ExpertStepStatus.Pending, manager.ActivePlan!.Steps[0].Status);
        var restored = await new ExpertPlanManager(fixture.Root).RestoreActivePlanAsync("s");
        Assert.AreEqual(ExpertStepStatus.Pending, restored!.Steps[0].Status);
        await manager.UpdateStepStatusAsync("one", "r", ExpertStepStatus.Running);
        await manager.RecordToolEvidenceAsync([new("primary", "call", "read", true, DateTimeOffset.UtcNow)], CancellationToken.None);
        restored = await new ExpertPlanManager(fixture.Root).RestoreActivePlanAsync("s");
        Assert.HasCount(1, restored!.Steps[0].Evidence!);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExecuteStep_Cancellation_PersistsFailureAndCancelsChildren(bool parallel)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        var policy = parallel ? "PreferParallelTemporaryAgents" : "ExistingAgentOnly";
        var json = "{\"goal\":\"review\",\"steps\":[{\"title\":\"review\",\"agentName\":\"Reviewer\",\"executionPolicy\":\"" + policy
            + "\",\"parallelTasks\":[\"one\",\"two\"],\"completionMode\":\"analysis\",\"expectedOutput\":\"review done\"},{\"title\":\"finish\"}]}";
        Assert.IsTrue((await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_create_plan", json)).Success);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var stopped = 0;
        var expected = parallel ? 2 : 1;
        fixture.Child.BeforeOutput = async ct =>
        {
            if (Interlocked.Increment(ref count) == expected)
            {
                entered.TrySetResult();
            }
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally
            {
                if (Interlocked.Increment(ref stopped) == expected)
                {
                    exited.TrySetResult();
                }
            }
        };
        using var cancellation = new CancellationTokenSource();
        var execution = fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_execute_step",
            """{"stepIndex":0}""", cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => execution);
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        Assert.HasCount(1, Directory.GetFiles(fixture.Root, "*-failed.json", SearchOption.AllDirectories));
        Assert.IsNull(await new ExpertPlanManager(fixture.Root).RestoreActivePlanAsync("s"));
        Assert.IsFalse((await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_execute_step",
            """{"stepIndex":0}""")).Success);
        Assert.AreEqual(expected, count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExecuteStep_Failure_IsTerminalAndNotRestored(bool providerThrows)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        var created = await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_create_plan",
            """{"goal":"review","steps":[{"title":"review","agentName":"Reviewer","executionPolicy":"ExistingAgentOnly","completionMode":"analysis","expectedOutput":"not produced"},{"title":"finish"}]}""");
        Assert.IsTrue(created.Success);
        if (providerThrows)
        {
            fixture.Child.BeforeOutput = _ => throw new InvalidOperationException("provider failed");
        }
        var result = await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_execute_step",
            """{"stepIndex":0}""");
        Assert.IsFalse(result.Success);
        Assert.HasCount(1, Directory.GetFiles(fixture.Root, "*-failed.json", SearchOption.AllDirectories));
        Assert.IsNull(await new ExpertPlanManager(fixture.Root).RestoreActivePlanAsync("s"));
        var calls = fixture.Child.Requests.Count;
        Assert.IsFalse((await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_execute_step",
            """{"stepIndex":0}""")).Success);
        Assert.HasCount(calls, fixture.Child.Requests);
    }

    [TestMethod]
    [DataRow(12)]
    [DataRow(72)]
    public async Task Delegate_ChildExceedsLegacyRoundCap_StillCompletes(int toolRounds)
    {
        await using var fixture = await Fixture.CreateAsync(withTools: true, new ToolCatalogSnapshot(
            "0", "0", [new ToolDescriptor(BuiltinToolRegistry.FileAttachToolId, "mcli", "Read file", "Read notes", "{}")]));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "notes.txt"), "notes", TestContext.CancellationToken);
        await fixture.GrantChildReadsAsync(TestContext.CancellationToken);
        await fixture.StartAsync();
        var requestsBeforeDelegation = fixture.Child.Requests.Count;
        fixture.Child.FileReadRounds = fixture.Child.Requests.Count + toolRounds;

        var result = await fixture.RouteAsync(
            "RouteDelegateAgentToolAsync",
            "mcli_delegate_agent",
            """{"agentName":"Reviewer","task":"review"}""",
            TestContext.CancellationToken);

        Assert.IsTrue(result.Success, ((TextContentBlock)result.Content.Single()).Text);
        Assert.AreEqual(toolRounds + 1, fixture.Child.Requests.Count - requestsBeforeDelegation);
        Assert.Contains("\"success\":true", ((TextContentBlock)result.Content.Single()).Text);
    }

    [TestMethod]
    public async Task Delegate_ChildToolFailureDoesNotFailTheWholeTask()
    {
        var read = new ToolDescriptor(BuiltinToolRegistry.FileAttachToolId, "mcli", "Read file", "Read notes", "{}");
        await using var fixture = await Fixture.CreateAsync(withTools: true, new ToolCatalogSnapshot("0", "0", [read]));
        await fixture.StartAsync();
        await fixture.GrantChildReadsAsync(TestContext.CancellationToken);
        fixture.Child.FileReadRounds = fixture.Child.Requests.Count + 1;

        var result = await fixture.RouteAsync(
            "RouteDelegateAgentToolAsync",
            "mcli_delegate_agent",
            """{"agentName":"Reviewer","task":"review"}""",
            TestContext.CancellationToken);

        Assert.IsTrue(result.Success, ((TextContentBlock)result.Content.Single()).Text);
        var requests = fixture.Child.Requests.ToArray();
        Assert.HasCount(3, requests);
        var receipt = Assert.ContainsSingle(requests[2].Messages
            .SelectMany(message => message.Content).OfType<ToolResultContentBlock>());
        Assert.IsFalse(receipt.Success);
    }

    [TestMethod]
    public async Task Delegate_ChildProviderException_ReturnsErrorDetail()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        fixture.Child.BeforeOutput = _ => throw new InvalidOperationException("child transport exploded");

        var result = await fixture.RouteAsync(
            "RouteDelegateAgentToolAsync",
            "mcli_delegate_agent",
            """{"agentName":"Reviewer","task":"review"}""",
            TestContext.CancellationToken);

        Assert.IsFalse(result.Success);
        var message = ((TextContentBlock)result.Content.Single()).Text;
        Assert.Contains("failed to complete the task", message);
        Assert.Contains("[ProviderRequestFailed]", message);
        Assert.Contains("InvalidOperationException", message);
    }

    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Delegate_TimeoutStopsChild_WhileCallerCancellationPropagates(bool cancelParent)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Child.BeforeOutput = async ct =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { exited.TrySetResult(); }
        };
        using var parent = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        parent.CancelAfter(TimeSpan.FromSeconds(5));
        var execution = fixture.RouteAsync(
            "RouteDelegateAgentToolAsync", "mcli_delegate_agent",
            """{"agentName":"Reviewer","task":"review","timeoutMs":1000}""", parent.Token);
        await entered.Task.WaitAsync(parent.Token);
        if (cancelParent)
        {
            parent.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => execution);
        }
        else
        {
            var result = await execution;
            Assert.IsFalse(result.Success);
            Assert.Contains("timed out", ((TextContentBlock)result.Content.Single()).Text);
            Assert.IsFalse(parent.IsCancellationRequested);
        }
        await exited.Task.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task ExecuteStep_DoesNotReuseEvidenceOwnedByAnotherRunningStep()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        Assert.IsTrue((await fixture.RouteAsync(
            "RouteExpertPlanToolAsync", "mcli_expert_create_plan",
            """{"goal":"review","steps":[{"title":"one"},{"title":"two"}]}""")).Success);
        var manager = (ExpertPlanManager)typeof(ExpertModeOrchestrator)
            .GetField("_planManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Orchestrator)!;
        foreach (var step in manager.ActivePlan!.Steps)
        {
            await manager.UpdateStepStatusAsync(step.StepId, "r", ExpertStepStatus.Running);
        }
        var proof = new ExpertToolEvidence("primary", "first-step-call", "read", true, DateTimeOffset.UtcNow);
        await manager.RecordToolEvidenceAsync([proof], TestContext.CancellationToken);
        var cache = (List<ExpertToolEvidence>)typeof(ExpertModeOrchestrator)
            .GetField("_primaryToolEvidence", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Orchestrator)!;
        cache.Add(proof);
        var second = await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_execute_step",
            """{"stepIndex":1,"result":"done"}""");
        Assert.IsFalse(second.Success);
        Assert.AreEqual(ExpertStepStatus.Running, manager.ActivePlan.Steps[1].Status);
        var first = await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_execute_step",
            """{"stepIndex":0,"result":"done"}""");
        Assert.IsTrue(first.Success);
        Assert.HasCount(1, manager.ActivePlan.Steps[0].Evidence!);
    }

    [TestMethod]
    public async Task ExecuteStep_ResetToPending_DoesNotReusePreviousAttemptEvidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        Assert.IsTrue((await fixture.RouteAsync(
            "RouteExpertPlanToolAsync", "mcli_expert_create_plan",
            """{"goal":"review","steps":[{"title":"one"},{"title":"two"}]}""")).Success);
        var manager = (ExpertPlanManager)typeof(ExpertModeOrchestrator)
            .GetField("_planManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Orchestrator)!;
        var id = manager.ActivePlan!.Steps[0].StepId;
        await manager.UpdateStepStatusAsync(id, "r", ExpertStepStatus.Running);
        await manager.RecordToolEvidenceAsync(
            [new("primary", "old-call", "read", true, DateTimeOffset.UtcNow)], TestContext.CancellationToken);
        await manager.UpdateStepStatusAsync(id, "r", ExpertStepStatus.Pending);
        var restored = await new ExpertPlanManager(fixture.Root).RestoreActivePlanAsync("s");
        Assert.IsNull(restored!.Steps[0].StartedAt);
        Assert.IsTrue(restored.Steps[0].Evidence is null or { Length: 0 });
        await manager.UpdateStepStatusAsync(id, "r", ExpertStepStatus.Running);
        var result = await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_execute_step",
            """{"stepIndex":0,"result":"done"}""");
        Assert.IsFalse(result.Success);
        Assert.AreEqual(ExpertStepStatus.Running, manager.ActivePlan.Steps[0].Status);
    }

    [TestMethod]
    public async Task Wait_MixedJobs_ReachesNextParentRequestWithBothOutcomes()
    {
        await using var fixture = await Fixture.CreateAsync(withTools: true);
        fixture.Primary.WaitForJobs = request =>
        {
            var jobs = fixture.Jobs.CreateMany([new("Reviewer", "inspect"), new("missing", "inspect")],
                "r", "s", request.AgentId);
            return $$"""{"jobIds":["{{jobs[0].JobId}}","{{jobs[1].JobId}}"],"timeoutMs":5000}""";
        };
        await fixture.RunWithoutContextPolicyAsync();
        var receipt = Assert.ContainsSingle(fixture.Primary.Requests.Last().Messages
            .SelectMany(message => message.Content).OfType<ToolResultContentBlock>());
        var text = ((TextContentBlock)receipt.Content.Single()).Text;
        Assert.IsTrue(receipt.Success, text);
        using var document = JsonDocument.Parse(text);
        var items = document.RootElement.GetProperty("jobs");
        Assert.IsFalse(document.RootElement.GetProperty("allSucceeded").GetBoolean());
        StringAssert.Contains(items[0].GetProperty("result").GetString()!, "review done");
        StringAssert.Contains(items[1].GetProperty("error").GetString()!, "missing");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TemporaryJob_BuildThroughConsent_ReturnsCommandOutcomeToParent(bool approve)
    {
        var handler = new ProcessConsentChainTests.HostStyleEmptyExecutableGrantHandler { Deny = !approve };
        await using var fixture = await Fixture.CreateAsync(withTools: true, handler: handler);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "Probe.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
              <TargetFramework>net10.0</TargetFramework><RestoreSources>$(MSBuildProjectDirectory)</RestoreSources>
              <NuGetAudit>false</NuGetAudit><OutputType>Exe</OutputType>
            </PropertyGroup></Project>
            """, deadline.Token);
        fixture.Primary.Respond = BuildJobResponse;
        var events = await fixture.RunWithoutContextPolicyAsync(deadline.Token);
        Assert.AreEqual(MessageTypes.RunCompleted, events[^1].MessageType);
        var parent = fixture.Primary.Requests.Last(request => request.AgentId == "primary");
        var wait = Receipts(parent).Single(result => result.CallId == "wait-build");
        var feedback = ReceiptText(wait);
        Assert.IsTrue(wait.Success, feedback);
        Assert.AreEqual(1, handler.PermissionCount, feedback);
        Assert.AreEqual("primary", handler.LastInvocation!.ParentAgentId);
        Assert.AreEqual(BuiltinToolRegistry.CommandToolId, handler.LastInvocation.ToolId);
        var child = fixture.Primary.Requests.Last(request => request.AgentId == handler.LastInvocation.AgentId);
        var command = Receipts(child).Single(result => result.CallId == "build");
        var output = ReceiptText(command);
        Assert.AreEqual(approve, command.Success, output);
        var source = Path.Combine(fixture.Root, "Program.cs");
        var binary = Path.Combine(fixture.Root, "bin", "Debug", "net10.0", "Probe.dll");
        Assert.AreEqual(approve, File.Exists(source), output);
        Assert.AreEqual(approve, File.Exists(binary), output);
        if (approve)
        {
            using var process = JsonDocument.Parse(output);
            Assert.AreEqual(0, process.RootElement.GetProperty("exitCode").GetInt32(), output);
            Assert.AreEqual("return 0;", (await File.ReadAllTextAsync(source, deadline.Token)).Trim());
            Assert.IsGreaterThan(0L, new FileInfo(binary).Length);
        }
        using var report = JsonDocument.Parse(feedback);
        var job = report.RootElement.GetProperty("jobs")[0];
        Assert.AreEqual(approve ? "completed" : "failed", job.GetProperty("state").GetString(), feedback);
        Assert.AreEqual(approve, report.RootElement.GetProperty("allSucceeded").GetBoolean(), feedback);
        if (!approve)
        {
            StringAssert.Contains(output, "host denied build");
            var error = job.GetProperty("error").GetString()!;
            StringAssert.Contains(error, BuiltinToolRegistry.CommandToolId);
            StringAssert.Contains(error, RuntimeErrorCodes.ToolPermissionRequired);
        }
        using var creation = JsonDocument.Parse(ReceiptText(Receipts(parent).Single(result => result.CallId == "create-build")));
        Assert.AreEqual(creation.RootElement.GetProperty("jobId").GetString(), job.GetProperty("jobId").GetString());
        StringAssert.Contains(job.GetProperty("result").GetString()!, approve ? "build succeeded" : "build blocked");
    }

    private static IEnumerable<ToolResultContentBlock> Receipts(RuntimeProviderRequest request) =>
        request.Messages.SelectMany(message => message.Content).OfType<ToolResultContentBlock>();

    private static string ReceiptText(ToolResultContentBlock receipt) => ((TextContentBlock)receipt.Content.Single()).Text;

    private static RuntimeProviderEvent BuildJobResponse(RuntimeProviderRequest request)
    {
        ToolCallCompleteProviderEvent Call(string callId, string toolId, string arguments)
        {
            Assert.IsTrue(request.Tools!.Any(tool => tool.ToolId == toolId), toolId);
            return new(request.InvocationId, callId, toolId, toolId, arguments);
        }

        var receipt = Receipts(request).LastOrDefault();
        if (request.AgentId == "primary")
        {
            if (receipt is null)
            {
                return Call("create-build", BuiltinToolRegistry.AgentJobCreateToolId,
                    """{"agentName":"builder","temporary":true,"createIfMissing":true,"task":"Write Program.cs and build Probe.csproj"}""");
            }
            if (receipt.CallId == "create-build")
            {
                Assert.IsTrue(receipt.Success, ReceiptText(receipt));
                using var created = JsonDocument.Parse(ReceiptText(receipt));
                var jobId = created.RootElement.GetProperty("jobId").GetString();
                return Call("wait-build", BuiltinToolRegistry.AgentJobWaitToolId, $$"""{"jobIds":["{{jobId}}"]}""");
            }
            return new TextDeltaProviderEvent(request.InvocationId, "received");
        }
        if (receipt is null)
        {
            return Call("build", BuiltinToolRegistry.CommandToolId,
                """{"script":"echo 'return 0;' > Program.cs\ndotnet build Probe.csproj -v:q","timeoutMs":30000}""");
        }
        return new TextDeltaProviderEvent(request.InvocationId, receipt.Success ? "build succeeded" : "build blocked");
    }

    [TestMethod]
    public async Task ParallelTemporaryJob_InheritsWorkingToolsWithoutControlTools()
    {
        await using var fixture = await Fixture.CreateAsync(withTools: true);
        await fixture.StartAsync();
        var job = fixture.Jobs.Create(new AgentJobCreateRequest("unmatched", "inspect", CreateIfMissing: true, Temporary: true),
            "r", "s", "primary");
        Assert.IsTrue((await fixture.Jobs.WaitAsync([job.JobId], 5000, TestContext.CancellationToken)).AllSucceeded);
        var tools = fixture.Primary.Requests.Single().Tools!.Select(tool => tool.ToolId).ToArray();
        Assert.Contains("mcli_command", tools);
        Assert.DoesNotContain("mcli_agent_job_cancel", tools);
        Assert.DoesNotContain("mcli_memory_write", tools);
    }

    [TestMethod]
    public async Task Delegate_ConfiguredAgent_RespectsExplicitEmptyList()
    {
        await using var fixture = await Fixture.CreateAsync(withTools: true);
        await fixture.StartAsync();
        var result = await fixture.RouteAsync("RouteDelegateAgentToolAsync", "mcli_delegate_agent",
            """{"agentName":"Reviewer","task":"inspect","allowedToolIds":[]}""");
        Assert.IsTrue(result.Success);
        Assert.IsEmpty(fixture.Child.Requests.Last().Tools!);
    }

    [TestMethod]
    public async Task ParallelTemporaryJob_PreservesExplicitParentAuthorizedWriteTools()
    {
        await using var fixture = await Fixture.CreateAsync(withTools: true);
        await fixture.StartAsync();
        var job = fixture.Jobs.Create(new AgentJobCreateRequest(
            "unmatched", "inspect", CreateIfMissing: true, Temporary: true,
            AllowedToolIds: ["mcli_fs_attach", "mcli_memory_write", "mcli_agent_job_cancel"]),
            "r", "s", "primary");
        var wait = await fixture.Jobs.WaitAsync([job.JobId], 5_000, TestContext.CancellationToken);
        Assert.IsTrue(wait.AllSucceeded);
        var request = fixture.Primary.Requests.Single();
        Assert.AreNotEqual("primary", request.AgentId);
        string[] expected = ["mcli_fs_attach"];
        CollectionAssert.AreEquivalent(expected, request.Tools!.Select(tool => tool.ToolId).ToArray());
    }

    [TestMethod]
    public async Task Delegate_TemporaryAgent_PreservesExplicitWriteButBlocksMemoryAndJobControl()
    {
        await using var fixture = await Fixture.CreateAsync(withTools: true);
        await fixture.StartAsync();
        var result = await fixture.RouteAsync("RouteDelegateAgentToolAsync", "mcli_delegate_agent",
            """{"agentName":"unmatched","task":"inspect","createIfMissing":true,"temporary":true,"allowedToolIds":["mcli_fs_attach","mcli_memory_write","mcli_agent_job_cancel"]}""");
        Assert.IsTrue(result.Success);
        string[] expected = ["mcli_fs_attach"];
        CollectionAssert.AreEquivalent(expected,
            fixture.Primary.Requests.Single().Tools!.Select(tool => tool.ToolId).ToArray());
    }

    [TestMethod]
    public async Task Delegate_TemporaryAgent_AllowsCommandToolWhenExplicitlyGranted()
    {
        await using var fixture = await Fixture.CreateAsync(withTools: true);
        await fixture.StartAsync();
        var result = await fixture.RouteAsync("RouteDelegateAgentToolAsync", "mcli_delegate_agent",
            """{"agentName":"unmatched","task":"inspect","createIfMissing":true,"temporary":true,"allowedToolIds":["mcli_fs_attach","mcli_command"]}""");
        Assert.IsTrue(result.Success);
        string[] expected = ["mcli_fs_attach", "mcli_command"];
        CollectionAssert.AreEquivalent(
            expected,
            fixture.Primary.Requests.Single().Tools!.Select(tool => tool.ToolId).ToArray());
    }

    [TestMethod]
    public async Task UpdateStepStatus_RejectsAmbiguousPrimaryEvidenceOwnership()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.StartAsync();
        Assert.IsTrue((await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_create_plan",
            """{"goal":"review","steps":[{"title":"one"},{"title":"two"}]}""")).Success);
        Assert.IsTrue((await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_update_step_status",
            """{"stepIndex":0,"newStatus":"running"}""")).Success);
        Assert.IsFalse((await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_update_step_status",
            """{"stepIndex":1,"newStatus":"running"}""")).Success);
        Assert.IsTrue((await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_update_step_status",
            """{"stepIndex":0,"newStatus":"pending"}""")).Success);
        Assert.IsTrue((await fixture.RouteAsync("RouteExpertPlanToolAsync", "mcli_expert_update_step_status",
            """{"stepIndex":1,"newStatus":"running"}""")).Success);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Summary_UnavailableModel_DoesNotBlockShortConversation(bool missingProvider)
    {
        await using var fixture = await Fixture.CreateAsync();
        var events = await fixture.RunWithSummaryAsync(
            missingProvider ? "missing" : "child", "host-internal-model-id",
            required: true, oversized: false);

        Assert.IsTrue(events.Any(item => item.MessageType == MessageTypes.InvocationCompleted));
        Assert.HasCount(1, fixture.Primary.Requests);
        Assert.HasCount(0, fixture.Child.Requests);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Summary_UnavailableModel_FallsBackForOptionalCompaction(bool missingProvider)
    {
        await using var fixture = await Fixture.CreateAsync();
        var events = await fixture.RunWithSummaryAsync(
            missingProvider ? "missing" : "child", "host-internal-model-id",
            required: false, oversized: true, policy: new ExpertContextPolicy(Strategy: "Summary", MaxTokens: 32_000,
                TailMessageCount: 1, TriggerMessageCount: 2, SummaryProviderId: missingProvider ? "missing" : "child",
                SummaryModelId: "host-internal-model-id"));

        Assert.IsTrue(events.Any(item => item.MessageType == MessageTypes.InvocationCompleted));
        Assert.HasCount(1, fixture.Primary.Requests);
        Assert.HasCount(0, fixture.Child.Requests);
        Assert.IsTrue(fixture.Primary.Requests.Single().Messages.SelectMany(message => message.Content)
            .OfType<TextContentBlock>().Any(block => block.Text == new string('x', 40_000)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Summary_UnavailableModel_FailsWhenCompactionIsRequired(bool missingProvider)
    {
        await using var fixture = await Fixture.CreateAsync();
        if (missingProvider)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.RunWithSummaryAsync(
                "missing", "host-internal-model-id", required: true, oversized: true));
        }
        else
        {
            await Assert.ThrowsAsync<KeyNotFoundException>(() => fixture.RunWithSummaryAsync(
                "child", "host-internal-model-id", required: true, oversized: true));
        }
        Assert.HasCount(0, fixture.Primary.Requests);
        Assert.HasCount(0, fixture.Child.Requests);
    }

    [TestMethod]
    public async Task Summary_ValidCrossProvider_StillGeneratesSummary()
    {
        await using var fixture = await Fixture.CreateAsync();
        var events = await fixture.RunWithSummaryAsync(
            "child", "child-model", required: true, oversized: true);

        Assert.IsTrue(events.Any(item => item.MessageType == MessageTypes.InvocationCompleted));
        Assert.HasCount(1, fixture.Primary.Requests);
        Assert.HasCount(1, fixture.Child.Requests);
        Assert.AreEqual("child-model", fixture.Child.Requests.Single().ModelId);
    }

    [TestMethod]
    [DataRow(5, 32_000)]
    [DataRow(100, 8_000)]
    public async Task ToolRoundTrips_CompactWithinOneRunAndPublishTheActualNextRequestEstimate(int threshold, int budget)
    {
        var descriptor = new ToolDescriptor(BuiltinToolRegistry.FileAttachToolId, "mcli", "Read file", "Read notes", "{}");
        await using var fixture = await Fixture.CreateAsync(withTools: true, initialCatalog: new ToolCatalogSnapshot("0", "0", [descriptor]));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "notes.txt"), "document-fact:" + new string('d', 12_000));
        fixture.Primary.FileReadRounds = 5;
        var policy = new ExpertContextPolicy("Summary", budget, TailMessageCount: 1,
            SummaryProviderId: "child", SummaryModelId: "child-model", SummaryRequired: true, TriggerMessageCount: threshold);
        var events = await fixture.RunWithSummaryAsync("child", "child-model", true, false, policy);
        Assert.IsTrue(events.Any(item => item.MessageType == MessageTypes.RunCompleted));
        var requests = fixture.Primary.Requests.ToArray();
        Assert.HasCount(6, requests);
        Assert.IsNotEmpty(fixture.Child.Requests);
        var cache = await fixture.ReadSummaryCacheAsync();
        Assert.IsNotNull(cache);
        Assert.IsGreaterThan(1L, cache.CoveredThroughSequence);
        var samples = events.Where(item => item.MessageType is MessageTypes.ContextProjectionAdjusted or MessageTypes.ContextInputEstimated)
            .Select(item => item.Payload.GetProperty("estimatedTokens").GetInt32()).ToArray();
        Assert.IsTrue(events.Any(item => item.MessageType == MessageTypes.ContextInputEstimated));
        Assert.IsTrue(events.Any(item => item.MessageType == MessageTypes.ContextProjectionAdjusted));
        Assert.HasCount(requests.Length - 1, samples);
        for (var index = 1; index < requests.Length; index++)
        {
            var request = requests[index];
            Assert.AreEqual(requests[0].InvocationId, request.InvocationId);
            Assert.IsTrue(request.HasIrreversibleToolSideEffects);
            var call = request.Messages[^2].Content.OfType<ToolCallContentBlock>().Single();
            var result = request.Messages[^1].Content.OfType<ToolResultContentBlock>().Single();
            Assert.AreEqual($"read-{index}", call.CallId);
            Assert.AreEqual(call.CallId, result.CallId);
            Assert.IsTrue(result.Success, string.Join(" ", result.Content.OfType<TextContentBlock>().Select(text => text.Text)));
            StringAssert.Contains(((TextContentBlock)result.Content[0]).Text, "document-fact");
            Assert.AreEqual(ProviderTokenEstimator.Estimate(request).InputTokens, samples[index - 1]);
            Assert.IsLessThanOrEqualTo(budget, samples[index - 1]);
        }
        Assert.IsTrue(samples.Zip(samples.Skip(1)).Any(pair => pair.Second < pair.First));
    }

    [TestMethod]
    public async Task AutomaticSummary_DoesNotRecompactOnEveryToolRoundWhenTriggerIsNearTail()
    {
        var descriptor = new ToolDescriptor(BuiltinToolRegistry.FileAttachToolId, "mcli", "Read file", "Read notes", "{}");
        await using var fixture = await Fixture.CreateAsync(withTools: true, initialCatalog: new ToolCatalogSnapshot("0", "0", [descriptor]));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "notes.txt"), "document-fact:" + new string('d', 12_000));
        fixture.Primary.FileReadRounds = 6;
        // 尾部保留 4 条、阈值 5：修复前压缩后的尾部加一轮即再次触发，每轮都会重新摘要。
        var policy = new ExpertContextPolicy("Summary", 60_000, TailMessageCount: 4,
            SummaryProviderId: "child", SummaryModelId: "child-model", SummaryRequired: true, TriggerMessageCount: 5);
        var events = await fixture.RunWithSummaryAsync("child", "child-model", true, false, policy);
        Assert.IsTrue(events.Any(item => item.MessageType == MessageTypes.RunCompleted));
        var compactionCount = events.Count(item => item.MessageType == MessageTypes.RunStatusChanged
            && item.Payload.GetProperty("phase").GetString() == "context-compaction-completed");
        var requestCount = fixture.Primary.Requests.Count;
        Assert.IsGreaterThan(1, requestCount);
        // 修复前每轮都会触发一次摘要；修复后至少隔一轮才会再次压缩。
        Assert.IsLessThan(requestCount / 2.0, compactionCount);
    }

    [TestMethod]
    public async Task OversizedToolResult_WithUnavailableSummaryStopsBeforeTheNextModelRequest()
    {
        var descriptor = new ToolDescriptor(BuiltinToolRegistry.FileAttachToolId, "mcli", "Read file", "Read notes", "{}");
        await using var fixture = await Fixture.CreateAsync(withTools: true, initialCatalog: new ToolCatalogSnapshot("0", "0", [descriptor]));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "notes.txt"), new string('d', 12_000));
        fixture.Primary.FileReadRounds = 1;
        var policy = new ExpertContextPolicy("Summary", 2_000, TailMessageCount: 1, SummaryProviderId: "missing",
            SummaryModelId: "missing-model", TriggerMessageCount: 100);
        var events = await fixture.RunWithSummaryAsync("missing", "missing-model", false, false, policy);
        Assert.HasCount(1, fixture.Primary.Requests);
        Assert.IsNull(await fixture.ReadSummaryCacheAsync());
        var failed = Assert.ContainsSingle(events.Where(item => item.MessageType == MessageTypes.RunFailed));
        Assert.AreEqual("context_budget_exhausted", failed.Payload.Deserialize(RuntimeJsonContext.Default.RunFailedEvent)!.Error.Code);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task Summary_AllUncoveredMessagesSurviveCacheReuseAndOptionalSummaryFailure(bool warm, bool failSummary)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RunWithSummaryAsync("child", "child-model", true, true);
        var before = await fixture.ReadSummaryCacheAsync();
        var facts = Enumerable.Range(1, 12).Select(index => $"unique-pending-fact-{index:D2}").ToArray();
        await fixture.AppendUncoveredAsync(facts);
        if (failSummary)
        {
            fixture.Child.Failure = new RuntimeError("bad_summary", "provider", "unavailable", false, null, "diag");
        }
        await fixture.ContinueSummarySessionAsync("latest input", "primary-model", warm, policy: new ExpertContextPolicy(
            "Summary", MaxTokens: 20_000, TailMessageCount: 1, SummaryProviderId: "child", SummaryModelId: "child-model",
            TriggerMessageCount: failSummary ? 4 : 30));
        var text = string.Join("\n", fixture.Primary.Requests.Last().Messages.SelectMany(message => message.Content)
            .OfType<TextContentBlock>().Select(block => block.Text));
        foreach (var fact in facts) { StringAssert.Contains(text, fact); }
        StringAssert.Contains(text, "task-42");
        Assert.AreEqual(before!.ProjectionRevision, (await fixture.ReadSummaryCacheAsync())!.ProjectionRevision);
        Assert.HasCount(failSummary ? 2 : 1, fixture.Child.Requests);
    }

    [TestMethod]
    public async Task Summary_DefaultTailPolicyAndChangedModel_UsesSummaryAcrossThreeReopenedTurns()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RunWithSummaryAsync("child", "child-model", required: true, oversized: true);
        for (var turn = 1; turn <= 3; turn++)
        {
            await fixture.ContinueSummarySessionAsync("follow-up-" + turn);
            var request = fixture.Primary.Requests.Last();
            Assert.AreEqual("replacement-model", request.ModelId);
            var text = string.Join("\n", request.Messages.SelectMany(message => message.Content)
                .OfType<TextContentBlock>().Select(block => block.Text));
            Assert.DoesNotContain(new string('x', 100), text, StringComparison.Ordinal);
            StringAssert.Contains(text, "task-42");
            StringAssert.Contains(text, "hello");
            for (var previous = 1; previous <= turn; previous++)
            {
                StringAssert.Contains(text, "follow-up-" + previous);
            }
        }
        Assert.HasCount(1, fixture.Child.Requests);
    }

    [TestMethod]
    public async Task Summary_WarmContinuationMatchesReopenedRequestWithoutScanningHistory()
    {
        await using var warm = await Fixture.CreateAsync();
        await using var cold = await Fixture.CreateAsync();
        foreach (var fixture in new[] { warm, cold })
        {
            await fixture.RunWithSummaryAsync("child", "child-model", required: true, oversized: true);
        }
        var before = warm.ScanCount;
        await warm.ContinueSummarySessionAsync("same input", reuseStore: true);
        await cold.ContinueSummarySessionAsync("same input");
        Assert.AreEqual(before, warm.ScanCount, "Neither tool repair nor summary projection should scan the canonical prefix.");
        // The leading system instructions contain the fixture-specific workspace path.
        static string[] Messages(Fixture fixture) => fixture.Primary.Requests.Last().Messages.Skip(1).Select(m =>
            m.Role + JsonSerializer.Serialize(m.Content, RuntimeJsonContext.Default.ContentBlockArray)).ToArray();
        CollectionAssert.AreEqual(Messages(cold), Messages(warm));
    }

    [TestMethod]
    public async Task Summary_ChangedPromptAndCatalogMatchColdProjectionForTwoWarmTurns()
    {
        var oldTool = new ToolDescriptor("previous", "test", "Previous", "V1 only", "{}");
        var currentTool = new ToolDescriptor("current", "test", "Current", "V2 only", "{}");
        var oldCatalog = new ToolCatalogSnapshot("0", "0", [oldTool, currentTool]);
        var currentCatalog = new ToolCatalogSnapshot("v2", "v2", [currentTool]);
        await using var warm = await Fixture.CreateAsync(withTools: true, initialCatalog: oldCatalog);
        await using var cold = await Fixture.CreateAsync(withTools: true, initialCatalog: oldCatalog);
        foreach (var fixture in new[] { warm, cold })
        {
            await fixture.RunWithSummaryAsync("child", "child-model", required: true, oversized: true);
            Assert.IsTrue(fixture.Primary.Requests.Last().Tools!.Any(tool => tool.ToolId == oldTool.ToolId));
        }
        var scans = warm.ScanCount;
        const string prompt = "Use the revised instructions.";
        foreach (var input in new[] { "first follow-up", "second follow-up" })
        {
            await warm.ContinueSummarySessionAsync(input, reuseStore: true, prompt: prompt, catalog: currentCatalog);
            await cold.ContinueSummarySessionAsync(input, prompt: prompt, catalog: currentCatalog);
            Assert.AreEqual(scans, warm.ScanCount);
            foreach (var fixture in new[] { warm, cold })
            {
                var request = fixture.Primary.Requests.Last();
                Assert.HasCount(1, request.Tools!);
                Assert.AreEqual(currentTool.ToolId, request.Tools![0].ToolId);
                StringAssert.Contains(((TextContentBlock)request.Messages[0].Content[0]).Text, prompt);
            }
            static string[] Messages(Fixture fixture) => fixture.Primary.Requests.Last().Messages.Select(m =>
                m.Role + JsonSerializer.Serialize(m.Content, RuntimeJsonContext.Default.ContentBlockArray)
                    .Replace(Path.GetFileName(fixture.Root), "<workspace>", StringComparison.Ordinal)).ToArray();
            CollectionAssert.AreEqual(Messages(cold), Messages(warm));
        }
    }

    [TestMethod]
    public async Task Summary_ChangedPromptOverBudgetFallsBackWithoutSendingMainRequest()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RunWithSummaryAsync("child", "child-model", required: true, oversized: true);
        var before = await fixture.ReadSummaryCacheAsync();
        var scans = fixture.ScanCount;
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ContinueSummarySessionAsync("short", "primary-model",
            reuseStore: true, prompt: new string('y', 24_000)));
        Assert.IsGreaterThan(scans, fixture.ScanCount);
        Assert.HasCount(1, fixture.Primary.Requests.Where(r => r.AgentId != "session-compactor").ToArray());
        Assert.AreEqual(before!.ProjectionRevision, (await fixture.ReadSummaryCacheAsync())!.ProjectionRevision);
    }

    [TestMethod]
    public async Task Summary_OversizedCurrentInputDoesNotDiscardItOrReplaceExistingProjection()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RunWithSummaryAsync("child", "child-model", required: true, oversized: true);
        var before = await fixture.ReadSummaryCacheAsync();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ContinueSummarySessionAsync(new string('z', 20_000), "primary-model"));
        StringAssert.Contains(error.Message, "summary_not_reduced");
        Assert.AreEqual(before!.ProjectionRevision, (await fixture.ReadSummaryCacheAsync())!.ProjectionRevision);
        Assert.HasCount(2, fixture.Primary.Requests);
        var summaryRequest = fixture.Primary.Requests.Last();
        Assert.AreEqual("session-compactor", summaryRequest.AgentId);
        var data = ((TextContentBlock)summaryRequest.Messages[1].Content[0]).Text;
        Assert.DoesNotContain(new string('x', 100), data, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('z', 100), data, StringComparison.Ordinal);
        StringAssert.Contains(data, "task-42");
    }

    [TestMethod]
    public async Task AutomaticSummary_ShorterTailResummarizesEveryNewlyCoveredFact()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RunWithSummaryAsync("child", "child-model", false, false);
        await fixture.AppendUncoveredAsync(new string('x', 12_000), "marker-cut-a", "marker-cut-b");
        fixture.Primary.Estimate = request => request.Messages.Any(StrictConversationSummarizer.IsValidatedSummary)
            && request.Messages.Any(message => message.Content.OfType<TextContentBlock>().Any(block => block.Text == "marker-cut-b"))
                ? 3000 : ProviderTokenEstimator.Estimate(request).InputTokens!.Value;
        await fixture.ContinueSummarySessionAsync("keep-current-task", policy: new ExpertContextPolicy("Summary", 2000, 3,
            SummaryProviderId: "child", SummaryModelId: "child-model", SummaryRequired: true));
        var summaries = fixture.Child.Requests.ToArray();
        Assert.HasCount(2, summaries);
        var second = ((TextContentBlock)summaries[1].Messages[1].Content[0]).Text;
        StringAssert.Contains(second, "task-42");
        StringAssert.Contains(second, "marker-cut-a");
        StringAssert.Contains(second, "marker-cut-b");
        Assert.DoesNotContain("keep-current-task", second, StringComparison.Ordinal);
        var last = fixture.Primary.Requests.Last();
        Assert.IsTrue(StrictConversationSummarizer.IsValidatedSummary(last.Messages[^2]));
        Assert.AreEqual("keep-current-task", ((TextContentBlock)last.Messages[^1].Content[0]).Text);
    }

    [TestMethod]
    public async Task AutomaticSummary_OverBudgetFailureUsesSafeWindowAndRetriesOriginalFacts()
    {
        var tool = new ToolDescriptor(BuiltinToolRegistry.FileAttachToolId, "mcli", "Read", "Read notes", "{}");
        await using var fixture = await Fixture.CreateAsync(true, new ToolCatalogSnapshot("0", "0", [tool]));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "notes.txt"), "receipt", TestContext.CancellationToken);
        fixture.Child.RetryableFailures = 3;
        fixture.Primary.FileReadRounds = 2;
        fixture.Primary.BeforeOutput = token => Task.Delay(1100, token);
        var events = await fixture.RunWithSummaryAsync("child", "child-model", false, true,
            new ExpertContextPolicy("Summary", 2000, 1, SummaryProviderId: "child", SummaryModelId: "child-model", TriggerMessageCount: 2));
        Assert.AreEqual(MessageTypes.RunCompleted, events[^1].MessageType);
        var first = fixture.Primary.Requests.First();
        Assert.AreEqual("hello", ((TextContentBlock)first.Messages[^1].Content[0]).Text);
        Assert.IsTrue(fixture.Primary.Requests.All(request => ProviderTokenEstimator.Estimate(request).InputTokens <= 2000));
        Assert.IsGreaterThanOrEqualTo(4, fixture.Child.Requests.Count);
        StringAssert.Contains(((TextContentBlock)fixture.Child.Requests.Last().Messages[1].Content[0]).Text, new string('x', 100));
        Assert.IsNotNull(await fixture.ReadSummaryCacheAsync());
        Assert.HasCount(2, await fixture.ReadToolResultsAsync());
    }

    [TestMethod]
    public async Task AutomaticSummary_PublishesBeforeBlockedRequestAndCancelsWithoutWritingCache()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        fixture.Child.BeforeOutput = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stages = new List<string>();
        var run = fixture.RunWithSummaryAsync("child", "child-model", false, true, observe: item =>
        {
            if (item.MessageType != MessageTypes.RunStatusChanged) { return; }
            var phase = item.Payload.GetProperty("phase").GetString()!;
            stages.Add(phase);
            if (phase == "context-compacting") { started.TrySetResult(); }
        }, ct: stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        Assert.IsFalse(run.IsCompleted);
        Assert.IsEmpty(fixture.Primary.Requests);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => run);
        Assert.IsTrue(stages is ["context-compacting", "context-compaction-cancelled"]);
        Assert.IsNull(await fixture.ReadSummaryCacheAsync());
    }

    [TestMethod]
    public async Task AutomaticSummary_TransientFailuresDeferThenResumeSameToolLoop()
    {
        var tool = new ToolDescriptor(BuiltinToolRegistry.FileAttachToolId, "mcli", "Read file", "Read notes", "{}");
        await using var fixture = await Fixture.CreateAsync(true, new ToolCatalogSnapshot("0", "0", [tool]));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "notes.txt"), new string('x', 8000), TestContext.CancellationToken);
        fixture.Child.RetryableFailures = 3;
        fixture.Primary.FileReadRounds = 3;
        fixture.Primary.BeforeOutput = token => fixture.Primary.Requests.Count == 2 ? Task.Delay(1150, token) : Task.CompletedTask;
        var policy = new ExpertContextPolicy("Summary", 60_000, 1, SummaryProviderId: "child", SummaryModelId: "child-model", TriggerMessageCount: 2);
        var events = await fixture.RunWithSummaryAsync("child", "child-model", false, true, policy);
        var phases = events.Where(item => item.MessageType == MessageTypes.RunStatusChanged).Select(item => item.Payload).ToArray();
        Assert.IsTrue(phases.Any(item => item.GetProperty("phase").GetString() == "context-compaction-deferred"));
        Assert.IsTrue(phases.Where(item => item.GetProperty("phase").GetString() == "context-compacting-retry")
            .Select(item => item.GetProperty("completedUnits").GetInt32()).ToArray() is [2, 3]);
        Assert.IsTrue(phases.Any(item => item.GetProperty("phase").GetString() == "context-compaction-completed"));
        Assert.AreEqual(MessageTypes.RunCompleted, events[^1].MessageType);
        Assert.HasCount(4, fixture.Primary.Requests);
        Assert.HasCount(1, fixture.Primary.Requests.Select(item => item.InvocationId).Distinct().ToArray());
        Assert.HasCount(4, fixture.Primary.Requests.Select(item => item.InternalRequestId).Distinct().ToArray());
        var recorded = await fixture.ReadToolResultsAsync();
        Assert.IsTrue(recorded.Select(item => item.CallId).ToArray() is ["read-1", "read-2", "read-3"]);
        Assert.IsTrue(recorded.All(item => item.Success));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AutomaticSummary_ToolLimitPreservesSuccessfulReceipts(bool explicitQuota)
    {
        var tool = new ToolDescriptor(BuiltinToolRegistry.FileAttachToolId, "mcli", "Read file", "Read notes", "{}");
        await using var fixture = await Fixture.CreateAsync(true, new ToolCatalogSnapshot("0", "0", [tool]),
            explicitQuota ? new RuntimeLimits(MaxToolResultBytesPerInvocation: 1) : null);
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "notes.txt"), new string('x', 60_000), TestContext.CancellationToken);
        fixture.Primary.FileReadRounds = 72;
        var policy = new ExpertContextPolicy("Summary", 80_000, 1, SummaryProviderId: "child", SummaryModelId: "child-model", TriggerMessageCount: 6);
        var events = await fixture.RunWithSummaryAsync("child", "child-model", true, false, policy);
        Assert.AreEqual(explicitQuota ? MessageTypes.RunFailed : MessageTypes.RunCompleted, events[^1].MessageType);
        var results = await fixture.ReadToolResultsAsync();
        Assert.HasCount(explicitQuota ? 1 : 72, results);
        Assert.HasCount(results.Length, results.Select(item => item.CallId).Distinct().ToArray());
        Assert.IsTrue(results.All(item => item.Success));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "expert-regression-" + Guid.NewGuid().ToString("N"));
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private SqliteEventOutbox _outbox = null!;
        public RecordingProvider Primary { get; } = new("primary");
        public RecordingProvider Child { get; } = new("child");
        public AgentJobCoordinator Jobs { get; } = new();
        public ExpertModeOptions Options { get; } = new(new("primary", "1", "primary", "primary"),
            [new("PRIMARY", "1", "primary", "primary", Capabilities: ["Review", "Code"]),
                new("Reviewer", "1", "reviewer", "child", DisplayName: "Code Reviewer", Capabilities: ["Review", "Code"])]);
        public ExpertModeOrchestrator Orchestrator { get; private set; } = null!;

        private ToolGateway? _gateway;
        private SqliteToolIntentRepository? _intents;
        private string? _summarySessionId;
        private ConversationStore _store = null!;
        public int ScanCount { get; private set; }

        public static async Task<Fixture> CreateAsync(bool withTools = false, ToolCatalogSnapshot? initialCatalog = null,
            RuntimeLimits? limits = null, IToolConsentHandler? handler = null)
        {
            var fixture = new Fixture();
            Directory.CreateDirectory(fixture.Root);
            await fixture._connection.OpenAsync();
            await SqliteSchema.EnsureCreatedAsync(fixture._connection);
            fixture._outbox = new SqliteEventOutbox(fixture._connection);
            ToolCatalogStore? catalog = null;
            ToolConsentCoordinator? consent = null;
            if (withTools)
            {
                var validator = new JsonSchemaToolValidator();
                catalog = new ToolCatalogStore(new BuiltinToolRegistry(), validator);
                fixture._intents = new SqliteToolIntentRepository(fixture._connection);
                var resolver = handler is null ? null : new BuiltinToolConsentScopeResolver();
                var authorization = new ToolAuthorizationService(fixture._intents,
                    RuntimeToolPolicy.CreateRestricted(fixture.Root), scopeResolver: resolver);
                fixture._gateway = new ToolGateway(catalog, validator, authorization,
                    [new ReadFileToolExecutor(fixture.Root), new BuiltinAgentJobToolExecutor(fixture.Jobs),
                        new BuiltinCommandToolExecutor()], fixture._intents, fixture._outbox);
                if (handler is not null)
                {
                    consent = new ToolConsentCoordinator(fixture._gateway, authorization, catalog.CaptureSnapshot(),
                        handler, resolver!, fixture.Root, fixture._intents);
                }
            }
            fixture._store = new ConversationStore(fixture.Root, new ConversationStoreOptions
            {
                FailureInjector = (point, _) =>
                {
                    if (point == ConversationStoreFailurePoint.BeforeCanonicalScan)
                    {
                        fixture.ScanCount++;
                    }
                    return ValueTask.CompletedTask;
                }
            });
            fixture.Orchestrator = new ExpertModeOrchestrator(fixture.Primary,
                fixture._store, new SqliteSessionRepository(fixture._connection),
                fixture._outbox, fixture.Root, toolGateway: fixture._gateway,
                toolConsentCoordinator: consent,
                toolCatalogSnapshot: initialCatalog, runtimeLimits: limits,
                liveCatalogProvider: initialCatalog is not null || catalog is null ? null : catalog.CaptureSnapshot,
                agentJobCoordinator: fixture.Jobs,
                providerResolver: id => id == "child" ? fixture.Child : throw new InvalidOperationException(id));
            return fixture;
        }

        public async Task StartAsync(ExpertContextPolicy? contextPolicy = null)
        {
            var request = new NewSessionRunRequest("s", "r", RuntimeMode.Expert,
                new NextTurnSelection(1, RuntimeMode.Expert, new("primary", "primary-model"), Options with { ContextPolicy = contextPolicy }),
                [new TextContentBlock("@rEVIEWER review")]);
            await using var events = Orchestrator.RunAsync("r", "s", request, "runtime").GetAsyncEnumerator();
            Assert.IsTrue(await events.MoveNextAsync());
        }

        public async Task GrantChildReadsAsync(CancellationToken ct)
        {
            var service = new ToolAuthorizationService(_intents!, RuntimeToolPolicy.CreateRestricted(Root));
            var grant = new ToolGrant("root", "r", Root, [Root], [], false, false, false, [], false, new NetworkPolicy(),
                DateTimeOffset.UtcNow.AddHours(1), true, ["Reviewer"], AllowedToolIds: [BuiltinToolRegistry.FileAttachToolId],
                MaximumRisk: ToolRiskLevel.SensitiveRead, AgentId: "primary");
            await service.SaveGrantAsync(grant, ct: ct);
            await service.SaveGrantAsync(grant with { GrantId = "child", AgentId = "Reviewer", ParentGrantId = "root", RootGrantId = "root",
                AllowDelegation = false, DelegatedAgentIds = [], DelegationChain = ["root"] }, ct: ct);
        }

        public async Task<List<RuntimeEventEnvelope>> RunWithSummaryAsync(
            string summaryProvider, string summaryModel, bool required, bool oversized, ExpertContextPolicy? policy = null,
            Action<RuntimeEventEnvelope>? observe = null, CancellationToken ct = default)
        {
            var repository = new SqliteSessionRepository(_connection);
            var sessionId = await repository.CreateSessionAsync(
                RuntimeMode.Expert, "summary-session", TimeSpan.FromHours(1), ct);
            _summarySessionId = sessionId;
            var runId = await repository.CreateRunAsync(sessionId, "summary-run", TimeSpan.FromHours(1), ct);
            await repository.TransitionRunStatusAsync(runId, RunStatus.Accepted, RunStatus.Preparing, ct);
            await repository.TransitionRunStatusAsync(runId, RunStatus.Preparing, RunStatus.Running, ct);
            if (oversized)
            {
                await new ConversationStore(Root).AppendMessageAsync(sessionId,
                    new ConversationMessageDraft("previous", "primary", "user",
                        JsonSerializer.SerializeToElement<ContentBlock[]>(
                            [new TextContentBlock(new string('x', 40_000))],
                            RuntimeJsonContext.Default.ContentBlockArray), DateTimeOffset.UtcNow), ct);
            }
            var options = Options with
            {
                ContextPolicy = policy ?? new ExpertContextPolicy(Strategy: "Summary", MaxTokens: 2_000,
                    TailMessageCount: 1,
                    SummaryProviderId: summaryProvider, SummaryModelId: summaryModel,
                    SummaryRequired: required)
            };
            var request = new NewSessionRunRequest("s", "r", RuntimeMode.Expert,
                new NextTurnSelection(1, RuntimeMode.Expert, new("primary", "primary-model"), options),
                [new TextContentBlock("hello")]);
            var events = new List<RuntimeEventEnvelope>();
            await foreach (var item in Orchestrator.RunAsync(runId, sessionId, request, "runtime", ct))
            {
                events.Add(item);
                observe?.Invoke(item);
            }
            return events;
        }

        public Task<ConversationCompactCacheV1?> ReadSummaryCacheAsync() =>
            new ConversationStore(Root).ReadCompactCacheAsync(_summarySessionId!);

        public async Task<ToolResultContentBlock[]> ReadToolResultsAsync() => (await _store.ReadCompactionSourceAsync(_summarySessionId!)).Records
            .Where(record => record.Role == RuntimeProviderRoles.Tool).SelectMany(record => SummaryProjectionResolver.ToMessage(record).Content)
            .OfType<ToolResultContentBlock>().ToArray();

        public async Task AppendUncoveredAsync(params string[] messages)
        {
            foreach (var text in messages)
            {
                await _store.AppendMessageAsync(_summarySessionId!, new ConversationMessageDraft("another-turn", "primary", "assistant",
                    JsonSerializer.SerializeToElement<ContentBlock[]>([new TextContentBlock(text)],
                        RuntimeJsonContext.Default.ContentBlockArray), DateTimeOffset.UtcNow));
            }
        }

        public async Task<List<RuntimeEventEnvelope>> RunWithoutContextPolicyAsync(CancellationToken ct = default)
        {
            var repository = new SqliteSessionRepository(_connection);
            var sessionId = await repository.CreateSessionAsync(
                RuntimeMode.Expert, "unknown-window-session", TimeSpan.FromHours(1), ct);
            var runId = await repository.CreateRunAsync(sessionId, "unknown-window-run", TimeSpan.FromHours(1), ct);
            await repository.TransitionRunStatusAsync(runId, RunStatus.Accepted, RunStatus.Preparing, ct);
            await repository.TransitionRunStatusAsync(runId, RunStatus.Preparing, RunStatus.Running, ct);
            var options = Options with { RequestControl = new ExpertRequestControl { MaxTokens = 128 } };
            var request = new NewSessionRunRequest("s", "r", RuntimeMode.Expert,
                new NextTurnSelection(1, RuntimeMode.Expert, new("primary", "primary-model"), options),
                [new TextContentBlock("hello without a configured window")]);
            var events = new List<RuntimeEventEnvelope>();
            await foreach (var item in Orchestrator.RunAsync(runId, sessionId, request, "runtime", ct))
            {
                events.Add(item);
            }
            return events;
        }

        public async Task ContinueSummarySessionAsync(string text, string modelId = "replacement-model", bool reuseStore = false,
            string? prompt = null, ToolCatalogSnapshot? catalog = null, ExpertContextPolicy? policy = null)
        {
            var repository = new SqliteSessionRepository(_connection);
            var sessionId = _summarySessionId!;
            var runId = await repository.CreateRunAsync(sessionId, Guid.NewGuid().ToString("N"), TimeSpan.FromHours(1));
            await repository.TransitionRunStatusAsync(runId, RunStatus.Accepted, RunStatus.Preparing);
            await repository.TransitionRunStatusAsync(runId, RunStatus.Preparing, RunStatus.Running);
            var reopened = new ExpertModeOrchestrator(Primary, reuseStore ? _store : new ConversationStore(Root), repository,
                _outbox, Root, toolGateway: _gateway, toolCatalogSnapshot: catalog, agentJobCoordinator: Jobs,
                providerResolver: id => id == "child" ? Child : Primary);
            var options = Options with { Agent = Options.Agent with { SystemPrompt = prompt ?? Options.Agent.SystemPrompt },
                ContextPolicy = policy ?? new ExpertContextPolicy(MaxTokens: 2000, TailMessageCount: 1) };
            var request = new NewSessionRunRequest("s", "r", RuntimeMode.Expert,
                new NextTurnSelection(1, RuntimeMode.Expert, new("primary", modelId), options, ToolCatalogVersion: catalog?.EffectiveVersion ?? "0"),
                [new TextContentBlock(text)]);
            await foreach (var _ in reopened.RunAsync(runId, sessionId, request, "runtime"))
            {
            }
        }

        // The routes remain private; invoke production methods without duplicating their logic.
        public Task<ToolResultContentBlock> RouteAsync(string method, string toolId, string json, CancellationToken ct = default)
        {
            using var document = JsonDocument.Parse(json);
            var call = new ToolCallContentBlock(Guid.NewGuid().ToString("N"), toolId, toolId,
                document.RootElement.Clone());
            var route = typeof(ExpertModeOrchestrator).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!;
            return (Task<ToolResultContentBlock>)route.Invoke(Orchestrator, [call, Options, "r", "s", "invocation", ct])!;
        }

        public async ValueTask DisposeAsync()
        {
            await Jobs.DisposeAsync();
            _gateway?.Dispose();
            _intents?.Dispose();
            _outbox.Dispose();
            await _connection.DisposeAsync();
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class ReadFileToolExecutor(string root) : IToolExecutor
    {
        public bool CanExecute(string candidateToolId) =>
            string.Equals(candidateToolId, BuiltinToolRegistry.FileAttachToolId, StringComparison.Ordinal);

        public async Task<ToolResult> ExecuteAsync(
            ToolInvocation invocation,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(invocation.ArgumentsJson);
            var path = document.RootElement.GetProperty("path").GetString()!;
            var fullPath = Path.GetFullPath(Path.Combine(root, path));
            var text = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
            var outputJson = $"{{\"content\":\"{JsonEncodedText.Encode(text)}\",\"encoding\":\"utf-8\"}}";
            return new ToolResult(invocation.CallId, invocation.ToolId, true, outputJson);
        }
    }

    private sealed class RecordingProvider(string id) : IRuntimeProviderAdapter
    {
        public string ProviderId => id;
        public ProviderCapabilities Capabilities { get; } = new();
        public int? ContextWindow { get; set; } = 128_000;
        public RuntimeError? Failure { get; set; }
        public IReadOnlyList<ProviderModel> Models => [new(id + "-model", id, ContextWindow: ContextWindow)];
        public System.Collections.Concurrent.ConcurrentQueue<RuntimeProviderRequest> Requests { get; } = new();
        public Func<CancellationToken, Task>? BeforeOutput { get; set; }
        public int FileReadRounds { get; set; }
        public int RetryableFailures { get; set; }
        public Func<RuntimeProviderRequest, string>? WaitForJobs { get; set; }
        public Func<RuntimeProviderRequest, RuntimeProviderEvent>? Respond { get; set; }
        public Func<RuntimeProviderRequest, int>? Estimate { get; set; }
        public ValueTask<ProviderTokenEstimate> EstimateTokensAsync(RuntimeProviderRequest request, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Estimate is null ? ProviderTokenEstimator.Estimate(request)
                : new ProviderTokenEstimate(Estimate(request), null, ProviderUsageAccuracy.Estimated));
        }
        public Task ValidateCapabilitiesAsync(ContentBlock[] input, CancellationToken ct = default) => Task.CompletedTask;
        public async IAsyncEnumerable<RuntimeProviderEvent> CompleteStreamingAsync(
            RuntimeProviderRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Enqueue(request);
            if (Respond is not null)
            {
                var response = Respond(request);
                yield return response;
                yield return new InvocationCompletedProviderEvent(request.InvocationId,
                    response is ToolCallCompleteProviderEvent ? "tool_calls" : "stop");
                yield break;
            }
            if (WaitForJobs is not null && Requests.Count == 1)
            {
                const string toolId = BuiltinToolRegistry.AgentJobWaitToolId;
                yield return new ToolCallCompleteProviderEvent(request.InvocationId, "wait-jobs", toolId, toolId, WaitForJobs(request));
                yield return new InvocationCompletedProviderEvent(request.InvocationId, "tool_calls");
                yield break;
            }
            if (Requests.Count <= RetryableFailures)
            {
                yield return new InvocationFailedProviderEvent(request.InvocationId, new("ServerError", "provider", "Temporary failure", true, null, "test"));
                yield break;
            }
            if (Failure is { } failure)
            {
                yield return new InvocationFailedProviderEvent(request.InvocationId, failure);
                yield break;
            }

            if (BeforeOutput is not null)
            {
                await BeforeOutput(ct);
            }
            if (request.AgentId != "session-compactor" && Requests.Count <= FileReadRounds)
            {
                var tool = BuiltinToolRegistry.FileAttachToolId;
                yield return new ToolCallCompleteProviderEvent(request.InvocationId, $"read-{Requests.Count}", tool, tool,
                    """{"path":"notes.txt","encoding":"utf-8"}""");
                yield return new InvocationCompletedProviderEvent(request.InvocationId, "tool_calls");
                yield break;
            }
            yield return new TextDeltaProviderEvent(request.InvocationId,
                request.AgentId == "session-compactor" ? SummaryProjectionTests.ValidJson : "review done");
            yield return new InvocationCompletedProviderEvent(request.InvocationId, "stop");
        }
    }
}
