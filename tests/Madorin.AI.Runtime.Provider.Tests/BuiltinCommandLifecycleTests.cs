using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Services.Skills;
using Madorin.AI.Runtime.Tools.Abstractions;
using Madorin.AI.Runtime.Tools.Builtin;

namespace Madorin.AI.Runtime.Provider.Tests;

/// <summary>命令工具的超时、输出预算、stdin 断管与进程树约束。</summary>
[TestClass]
public sealed class BuiltinCommandLifecycleTests
{
    private string _root = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Join(Path.GetTempPath(), $"madorin-command-lifecycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        for (var attempt = 0; attempt < 5 && Directory.Exists(_root); attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(300);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                Thread.Sleep(300);
            }
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Command_Timeout_StopsProcessAndKeepsCapturedOutput()
    {
        // 先打印一行再长睡，超时后已打印的内容必须保留。
        var script = OperatingSystem.IsWindows()
            ? "Write-Output before-timeout; Start-Sleep -Seconds 30"
            : "echo before-timeout; sleep 30";
        var started = Stopwatch.StartNew();

        var result = await ExecuteAsync(
            $$"""{"shell":"{{DefaultShell}}","script":"{{script}}","timeoutMs":3000}""");

        Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(20), $"Timeout took {started.Elapsed}.");
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "timed out");
        using var output = JsonDocument.Parse(result.OutputJson!);
        Assert.AreEqual(-1, output.RootElement.GetProperty("exitCode").GetInt32());
        StringAssert.Contains(output.RootElement.GetProperty("stdout").GetString(), "before-timeout");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Command_StdinNotConsumed_DoesNotFailWhenProcessExits()
    {
        // 不读 stdin 的进程，传入超过管道缓冲区的输入，退出时写端会断管，不应被误判为执行失败。
        var script = OperatingSystem.IsWindows()
            ? "Write-Output stdin-ignored"
            : "echo stdin-ignored";
        var result = await ExecuteAsync(
            $$"""{"shell":"{{DefaultShell}}","script":"{{script}}","stdin":"{{new string('x', 256 * 1024)}}"}""");

        Assert.IsTrue(result.Success, result.Error);
        using var output = JsonDocument.Parse(result.OutputJson!);
        Assert.AreEqual(0, output.RootElement.GetProperty("exitCode").GetInt32());
        StringAssert.Contains(output.RootElement.GetProperty("stdout").GetString(), "stdin-ignored");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Command_OutputBudgetExhausted_TerminatesProcessAndMarksTruncated()
    {
        // 持续输出，远超 1 MiB 预算；预算耗尽后进程应被结束，而不是等到自然结束。
        var script = OperatingSystem.IsWindows()
            ? "1..100000 | ForEach-Object { Write-Output ('x' * 200) }"
            : "for i in $(seq 1 100000); do printf '%200s\\n' x; done";
        var started = Stopwatch.StartNew();

        var result = await ExecuteAsync($$"""{"shell":"{{DefaultShell}}","script":"{{script}}","timeoutMs":30000}""");

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(20), $"Output overflow took {started.Elapsed}.");
        using var output = JsonDocument.Parse(result.OutputJson!);
        Assert.IsTrue(
            output.RootElement.GetProperty("stdoutTruncated").GetBoolean()
            || output.RootElement.GetProperty("stderrTruncated").GetBoolean());
        Assert.AreNotEqual(0, output.RootElement.GetProperty("exitCode").GetInt32());
    }

    [TestMethod]
    public async Task Command_TimeoutArgument_IsValidated()
    {
        foreach (var arguments in new[]
                 {
                     """{"script":"echo ok","timeoutMs":999}""",
                     """{"script":"echo ok","timeoutMs":300001}""",
                     """{"script":"echo ok","timeoutMs":"1000"}"""
                 })
        {
            var result = await ExecuteAsync(arguments);
            Assert.IsFalse(result.Success, arguments);
            StringAssert.Contains(result.Error, "timeoutMs");
        }
    }

    [TestMethod]
    public void Command_Descriptor_DeclaresTimeoutAndParameter()
    {
        var descriptor = new BuiltinToolRegistry().GetTools()
            .Single(tool => tool.ToolId == BuiltinToolRegistry.CommandToolId);
        Assert.AreEqual(300, descriptor.TimeoutSeconds);
        using var schema = JsonDocument.Parse(descriptor.InputSchemaJson);
        var timeout = schema.RootElement.GetProperty("properties").GetProperty("timeoutMs");
        Assert.AreEqual(1000, timeout.GetProperty("minimum").GetInt32());
        Assert.AreEqual(300000, timeout.GetProperty("maximum").GetInt32());
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task Command_WindowsDetachedChild_IsTerminatedWithJobOnTimeout()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Job object containment is Windows-only.");
            return;
        }

        // 派生一个脱离父进程的常驻子进程并把 PID 写到文件；父进程随后长睡触发超时。
        var marker = Path.Combine(_root, "child.pid");
        var script = "$p = Start-Process -FilePath powershell -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 120' "
            + "-WindowStyle Hidden -PassThru; Set-Content -LiteralPath ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('"
            + Convert.ToBase64String(Encoding.UTF8.GetBytes(marker))
            + "'))) -Value $p.Id; Start-Sleep -Seconds 30";
        var result = await ExecuteAsync(WriteArguments("powershell", script, timeoutMs: 4000));

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "timed out");
        Assert.IsTrue(File.Exists(marker), "Child process marker was not written.");
        var childId = int.Parse(
            await File.ReadAllTextAsync(marker, TestContext.CancellationToken),
            CultureInfo.InvariantCulture);
        await Task.Delay(500, TestContext.CancellationToken);
        Assert.IsFalse(IsProcessAlive(childId), $"Detached child {childId} survived the job termination.");
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string DefaultShell => OperatingSystem.IsWindows() ? "powershell" : "sh";

    private static string WriteArguments(string shell, string script, int? timeoutMs = null, string? stdin = null)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("shell", shell);
            writer.WriteString("script", script);
            if (timeoutMs is not null)
            {
                writer.WriteNumber("timeoutMs", timeoutMs.Value);
            }

            if (stdin is not null)
            {
                writer.WriteString("stdin", stdin);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private Task<ToolResult> ExecuteAsync(string argumentsJson)
    {
        var permission = new ToolPermissionContext(
            "grant-lifecycle",
            "run-lifecycle",
            _root,
            [_root],
            [_root],
            AllowedExecutables: OperatingSystem.IsWindows() ? ["pwsh", "powershell", "cmd"] : ["sh", "bash", "zsh"],
            AllowedEnvironmentVariables: SkillScriptEnvironmentPolicy.InheritedVariableNames.ToArray(),
            CommandWorkingDirectory: _root);
        return new BuiltinCommandToolExecutor().ExecuteAsync(
            new ToolInvocation(
                Guid.NewGuid().ToString("N"),
                BuiltinToolRegistry.CommandToolId,
                "agent-lifecycle",
                null,
                argumentsJson,
                "run-lifecycle",
                "session-lifecycle",
                PermissionContext: permission),
            TestContext.CancellationToken);
    }
}
