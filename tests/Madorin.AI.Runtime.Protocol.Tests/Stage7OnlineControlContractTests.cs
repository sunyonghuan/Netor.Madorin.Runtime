using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Contracts.Serialization;
using Madorin.AI.Runtime.Entities;

namespace Madorin.AI.Runtime.Protocol.Tests;

[TestClass]
public sealed class Stage7OnlineControlContractTests
{
    [TestMethod]
    public void MessageTypes_OnlineControlMethods_AreStable()
    {
        Assert.AreEqual("runtime.status", GetMessageType(nameof(MessageTypes.RuntimeStatus)));
        Assert.AreEqual("run.list", GetMessageType(nameof(MessageTypes.RunList)));
        Assert.AreEqual("run.cancel", GetMessageType(nameof(MessageTypes.RunCancel)));
    }

    [TestMethod]
    public void RuntimeStatus_SourceGeneratedJson_RoundTrips()
    {
        var expected = new RuntimeStatusResult(
            "runtime-1",
            "1.2.3",
            "1.1",
            @"E:\workspace 中文",
            4242,
            new DateTimeOffset(2026, 7, 25, 1, 2, 3, TimeSpan.Zero),
            ActiveRunCount: 2,
            ConnectedHostCount: 3,
            ConnectedEventChannelCount: 1);

        var json = JsonSerializer.Serialize(
            expected,
            RuntimeJsonContext.Default.RuntimeStatusResult);
        var actual = JsonSerializer.Deserialize(
            json,
            RuntimeJsonContext.Default.RuntimeStatusResult);

        Assert.AreEqual(expected, actual);
        Assert.Contains("\"runtimeInstanceId\"", json, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        Assert.AreEqual(
            @"E:\workspace 中文",
            document.RootElement.GetProperty("workspace").GetString());
    }

    [TestMethod]
    public void RunListAndCancel_SourceGeneratedJson_RoundTrip()
    {
        var startedAt = new DateTimeOffset(2026, 7, 25, 4, 5, 6, TimeSpan.Zero);
        var expected = new RunListResult(
        [
            new RunListItem("run-1", "session-1", RunStatus.WaitingForCredentials, startedAt)
        ]);

        var json = JsonSerializer.Serialize(expected, RuntimeJsonContext.Default.RunListResult);
        var actual = JsonSerializer.Deserialize(json, RuntimeJsonContext.Default.RunListResult);
        Assert.IsNotNull(actual);
        var run = Assert.ContainsSingle(actual.Runs);

        Assert.AreEqual("run-1", run.RunId);
        Assert.AreEqual(RunStatus.WaitingForCredentials, run.Status);
        Assert.AreEqual(startedAt, run.StartedAt);

        var cancel = new RunCancelParameters("run-1", "用户请求取消");
        var cancelJson = JsonSerializer.Serialize(
            cancel,
            RuntimeJsonContext.Default.RunCancelParameters);
        Assert.AreEqual(
            cancel,
            JsonSerializer.Deserialize(
                cancelJson,
                RuntimeJsonContext.Default.RunCancelParameters));
    }

    [TestMethod]
    public void OnlineControlParameters_SourceGeneratedMetadata_IsAvailable()
    {
        Assert.IsNotNull(RuntimeJsonContext.Default.RuntimeStatusParameters);
        Assert.IsNotNull(RuntimeJsonContext.Default.RunListParameters);
        Assert.IsNotNull(RuntimeJsonContext.Default.RunListItemArray);
    }

    [TestMethod]
    public void RunInvocationsList_SourceGeneratedJson_RoundTrip()
    {
        Assert.AreEqual("run.invocations.list", GetMessageType(nameof(MessageTypes.RunInvocationsList)));

        var startedAt = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var expected = new RunInvocationsListResult(
        [
            new RunInvocationItem("run-1", "session-1", "inv-1", null, "primary", "expert", "started", startedAt),
            new RunInvocationItem("run-1", "session-1", "inv-2", "inv-1", "child", "expert", "started", startedAt)
        ],
        NextCursor: 7,
        RunLastSequence: 42);

        var json = JsonSerializer.Serialize(expected, RuntimeJsonContext.Default.RunInvocationsListResult);
        var actual = JsonSerializer.Deserialize(json, RuntimeJsonContext.Default.RunInvocationsListResult);
        Assert.IsNotNull(actual);
        Assert.AreEqual(7, actual.NextCursor);
        Assert.AreEqual(42, actual.RunLastSequence);
        Assert.HasCount(2, actual.Items);
        Assert.AreEqual("inv-2", actual.Items[1].InvocationId);
        Assert.AreEqual("inv-1", actual.Items[1].ParentInvocationId);
        Assert.AreEqual("child", actual.Items[1].Kind);
        Assert.AreEqual("started", actual.Items[0].Status);
        Assert.IsNull(actual.Items[0].ParentInvocationId);

        var parameters = new RunInvocationsListParameters("run-1", Cursor: 3, PageSize: 50);
        Assert.AreEqual(
            parameters,
            JsonSerializer.Deserialize(
                JsonSerializer.Serialize(parameters, RuntimeJsonContext.Default.RunInvocationsListParameters),
                RuntimeJsonContext.Default.RunInvocationsListParameters));
    }

    [TestMethod]
    public void RuntimeCapabilities_RunInvocationsList_OmitsWhenNull()
    {
        var json = JsonSerializer.Serialize(new RuntimeCapabilities(), RuntimeJsonContext.Default.RuntimeCapabilities);
        Assert.DoesNotContain("runInvocationsList", json, StringComparison.OrdinalIgnoreCase);

        var withFlag = JsonSerializer.Serialize(
            new RuntimeCapabilities() { RunInvocationsList = true },
            RuntimeJsonContext.Default.RuntimeCapabilities);
        StringAssert.Contains(withFlag, "\"runInvocationsList\":true");
    }
    private static object? GetMessageType(string fieldName) =>
        typeof(MessageTypes).GetField(fieldName)?.GetRawConstantValue();
}
