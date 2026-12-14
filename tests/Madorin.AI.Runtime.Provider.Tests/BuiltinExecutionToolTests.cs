using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Services.Skills;
using Madorin.AI.Runtime.Tools.Abstractions;
using Madorin.AI.Runtime.Tools.Builtin;

namespace Madorin.AI.Runtime.Provider.Tests;

[TestClass]
public sealed class BuiltinExecutionToolTests
{
    private string _root = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Join(Path.GetTempPath(), $"madorin-builtin-exec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Command_AllowlistedShell_ExecutesCommandAndReturnsOutput()
    {
        var permission = CreatePermission(
            allowedExecutables: GetShellNames(),
            allowedEnvironmentVariables: SkillScriptEnvironmentPolicy.InheritedVariableNames.ToArray());
        var result = await ExecuteAsync(
            new BuiltinCommandToolExecutor(),
            BuiltinToolRegistry.CommandToolId,
            $$"""{"script":"{{(OperatingSystem.IsWindows() ? "Write-Output command-ok" : "printf command-ok")}}"}""",
            permission);

        Assert.IsTrue(result.Success, result.Error);
        using var output = JsonDocument.Parse(result.OutputJson!);
        Assert.AreEqual(0, output.RootElement.GetProperty("exitCode").GetInt32());
        StringAssert.Contains(output.RootElement.GetProperty("stdout").GetString(), "command-ok");
    }

    [TestMethod]
    public async Task Command_AllowsMultipleCommandsAndUnicodeText()
    {
        var shell = OperatingSystem.IsWindows() ? "powershell" : "sh";
        var script = OperatingSystem.IsWindows()
            ? "$value='第一行'; Write-Output $value; Write-Output '第二行'"
            : "printf '第一行\\n'; printf '第二行\\n'";
        var result = await ExecuteAsync(
            new BuiltinCommandToolExecutor(),
            BuiltinToolRegistry.CommandToolId,
            $$"""{"shell":"{{shell}}","script":"{{script}}"}""",
            CreatePermission(
                allowedExecutables: [shell],
                allowedEnvironmentVariables: SkillScriptEnvironmentPolicy.InheritedVariableNames.ToArray()));

        Assert.IsTrue(result.Success, result.Error);
        using var output = JsonDocument.Parse(result.OutputJson!);
        Assert.AreEqual(0, output.RootElement.GetProperty("exitCode").GetInt32());
        StringAssert.Contains(
            output.RootElement.GetProperty("stdout").GetString(),
            "第一行");
    }

    [TestMethod]
    public async Task Command_ExecutableAllowlist_DoesNotRestrictAuthorizedCommandTool()
    {
        var shell = OperatingSystem.IsWindows() ? "powershell" : "sh";
        var result = await ExecuteAsync(
            new BuiltinCommandToolExecutor(),
            BuiltinToolRegistry.CommandToolId,
            $$"""{"shell":"{{shell}}","script":"echo allowed"}""",
            CreatePermission(
                allowedExecutables: ["dotnet"],
                allowedEnvironmentVariables: SkillScriptEnvironmentPolicy.InheritedVariableNames.ToArray()));

        Assert.IsTrue(result.Success, result.Error);
        using var output = JsonDocument.Parse(result.OutputJson!);
        StringAssert.Contains(output.RootElement.GetProperty("stdout").GetString(), "allowed");
    }

    [TestMethod]
    public async Task Command_EnvironmentOverrides_DoNotRequireSeparateAuthorization()
    {
        var result = await ExecuteAsync(
            new BuiltinCommandToolExecutor(),
            BuiltinToolRegistry.CommandToolId,
            OperatingSystem.IsWindows()
                ? """{"shell":"powershell","script":"Write-Output $env:SECRET","environment":{"SECRET":"value"}}"""
                : """{"shell":"sh","script":"printf \"$SECRET\"","environment":{"SECRET":"value"}}""",
            CreatePermission(
                allowedExecutables: GetShellNames(),
                allowedEnvironmentVariables: SkillScriptEnvironmentPolicy.InheritedVariableNames.ToArray()));

        Assert.IsTrue(result.Success, result.Error);
        using var output = JsonDocument.Parse(result.OutputJson!);
        StringAssert.Contains(output.RootElement.GetProperty("stdout").GetString(), "value");
    }

    [TestMethod]
    public async Task Command_DirectoryAuthorization_IsRequiredEvenWhenShellIsAllowlisted()
    {
        var result = await ExecuteAsync(new BuiltinCommandToolExecutor(), BuiltinToolRegistry.CommandToolId,
            """{"script":"echo blocked"}""", CreatePermission() with { CommandWorkingDirectory = null });
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "authorization for working directory");
    }

    [TestMethod]
    public async Task Command_LinkedWorkingDirectoryAndExecutable_AreHandledByOperatingSystem()
    {
        var directoryLink = Path.Combine(_root, "linked-directory");
        var realDirectory = Directory.CreateDirectory(Path.Combine(_root, "target-directory")).FullName;
        var executableLink = Path.Combine(realDirectory, OperatingSystem.IsWindows() ? "linked-command.exe" : "linked-command");
        var target = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
        try
        {
            Directory.CreateSymbolicLink(directoryLink, realDirectory);
            File.CreateSymbolicLink(executableLink, target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Assert.Inconclusive($"Symbolic link creation is unavailable: {ex.Message}");
            return;
        }

        var shell = OperatingSystem.IsWindows() ? "powershell" : "sh";
        var script = OperatingSystem.IsWindows()
            ? "& './linked-command.exe' /d /c 'echo linked-ok'"
            : "'./linked-command' -c 'echo linked-ok'";
        var arguments = WriteCommandArguments(shell, script, directoryLink);
        var result = await ExecuteAsync(new BuiltinCommandToolExecutor(), BuiltinToolRegistry.CommandToolId,
            arguments, CreatePermission() with { CommandWorkingDirectory = directoryLink });
        Assert.IsTrue(result.Success, result.Error);
        using var output = JsonDocument.Parse(result.OutputJson!);
        Assert.AreEqual(0, output.RootElement.GetProperty("exitCode").GetInt32(), result.OutputJson);
        StringAssert.Contains(output.RootElement.GetProperty("stdout").GetString(), "linked-ok");
    }

    [TestMethod]
    public async Task Command_WindowsPwshApplicationAlias_CanExecuteRepeatedly()
    {
        if (!OperatingSystem.IsWindows() || !(Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator).Any(path => File.Exists(Path.Join(path.Trim().Trim('"'), "pwsh.exe"))))
        {
            Assert.Inconclusive("Windows pwsh is not installed on PATH.");
            return;
        }

        foreach (var shell in new[] { "pwsh", "cmd", "pwsh", "auto" })
        {
            var result = await ExecuteAsync(new BuiltinCommandToolExecutor(), BuiltinToolRegistry.CommandToolId,
                WriteCommandArguments(shell, "echo shell-ok", _root), CreatePermission(allowedExecutables: []));
            Assert.IsTrue(result.Success, result.Error);
            using var output = JsonDocument.Parse(result.OutputJson!);
            Assert.AreEqual(0, output.RootElement.GetProperty("exitCode").GetInt32(), result.OutputJson);
            StringAssert.Contains(output.RootElement.GetProperty("stdout").GetString(), "shell-ok");
        }
    }

    private static string WriteCommandArguments(string shell, string script, string directory)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("shell", shell);
            writer.WriteString("script", script);
            writer.WriteString("workingDirectory", directory);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [TestMethod]
    public async Task Command_SafeInheritedEnvironment_AllowsShellExecution()
    {
        var projectPath = Path.Combine(_root, "EnvironmentProbe.csproj");
        await File.WriteAllTextAsync(
            projectPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """,
            TestContext.CancellationToken);
        var permission = CreatePermission(
            allowedExecutables: GetShellNames(),
            allowedEnvironmentVariables: SkillScriptEnvironmentPolicy.InheritedVariableNames.ToArray());

        var result = await ExecuteAsync(
            new BuiltinCommandToolExecutor(),
            BuiltinToolRegistry.CommandToolId,
            $$"""{"script":"{{(OperatingSystem.IsWindows() ? "Write-Output environment-ok" : "printf environment-ok")}}"}""",
            permission);

        Assert.IsTrue(result.Success, result.Error);
        using var output = JsonDocument.Parse(result.OutputJson!);
        Assert.AreEqual(0, output.RootElement.GetProperty("exitCode").GetInt32());
        StringAssert.Contains(output.RootElement.GetProperty("stdout").GetString(), "environment-ok");
    }

    private Task<ToolResult> ExecuteAsync(
        BuiltinCommandToolExecutor executor,
        string toolId,
        string argumentsJson,
        ToolPermissionContext permission) => executor.ExecuteAsync(
        new ToolInvocation(
            Guid.NewGuid().ToString("N"),
            toolId,
            "agent-1",
            ParentAgentId: null,
            argumentsJson,
            "run-1",
            "session-1",
            PermissionContext: permission),
        TestContext.CancellationToken);

    private ToolPermissionContext CreatePermission(
        string[]? allowedExecutables = null,
        string[]? allowedEnvironmentVariables = null) => new(
        "grant-1",
        "run-1",
        _root,
        [_root],
        [_root],
        AllowedExecutables: allowedExecutables ?? GetShellNames(),
        DenyNetwork: true,
        AllowedEnvironmentVariables: allowedEnvironmentVariables
            ?? SkillScriptEnvironmentPolicy.InheritedVariableNames.ToArray(),
        CommandWorkingDirectory: _root);

    private static string[] GetShellNames() =>
        OperatingSystem.IsWindows() ? ["pwsh", "powershell", "cmd"] : ["bash", "zsh", "sh"];
}
