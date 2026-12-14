using System.Text;
using System.Text.Json;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Tools.Builtin;

/// <summary>Executes a multi-command script through the host platform's shell.</summary>
public sealed class BuiltinCommandToolExecutor : IToolExecutor
{
    public bool CanExecute(string toolId) => string.Equals(
        toolId,
        BuiltinToolRegistry.CommandToolId,
        StringComparison.Ordinal);

    public ValueTask<IPreparedToolExecution> PrepareAsync(
        ToolInvocation invocation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ct.ThrowIfCancellationRequested();
        if (!CanExecute(invocation.ToolId))
        {
            throw new InvalidOperationException("The command executor cannot execute this tool.");
        }

        var permission = invocation.PermissionContext
            ?? throw new UnauthorizedAccessException("A tool permission grant is required.");
        if (!string.Equals(permission.RunId, invocation.RunId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("The tool permission grant belongs to another Run.");
        }

        using var document = JsonDocument.Parse(invocation.ArgumentsJson);
        var arguments = document.RootElement;
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Tool arguments must be a JSON object.");
        }

        var script = GetRequiredString(arguments, "script");
        var encoding = BuiltinCommandRunner.ResolveEncoding(GetOptionalString(arguments, "encoding"));
        var shell = BuiltinCommandRunner.NormalizeShell(GetOptionalString(arguments, "shell"));
        var timeout = BuiltinCommandRunner.ResolveTimeout(GetOptionalInt(arguments, "timeoutMs"));
        var workingDirectory = CommandToolAuthorization.ResolveWorkingDirectory(
            permission.WorkspaceRoot, arguments);
        if (!CommandToolAuthorization.MatchesDirectory(permission.CommandWorkingDirectory, workingDirectory))
        {
            throw new UnauthorizedAccessException(
                $"Command execution requires authorization for working directory '{workingDirectory}'.");
        }

        if (!Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException($"Command working directory not found: '{workingDirectory}'.");
        }

        var executable = BuiltinCommandRunner.ResolveShell(shell);
        var environment = BuiltinProcessRunner.BuildEnvironment(arguments, allowedVariables: null, inheritAll: true);
        var standardInput = BuiltinProcessRunner.ParseStandardInput(arguments);
        var processArguments = BuiltinCommandRunner.BuildArguments(executable.Name, script, encoding);
        return ValueTask.FromResult<IPreparedToolExecution>(
            new PreparedCommandExecution(
                invocation,
                executable.Path,
                workingDirectory,
                processArguments,
                environment,
                standardInput,
                encoding,
                timeout,
                $"command:{workingDirectory}; shell:{executable.Name}"));
    }

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct = default)
    {
        try
        {
            await using var prepared = await PrepareAsync(invocation, ct).ConfigureAwait(false);
            return await prepared.ExecuteAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException
            or ArgumentException
            or InvalidDataException
            or IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            return new ToolResult(invocation.CallId, invocation.ToolId, false, Error: ex.Message);
        }
    }

    internal static string GetRequiredString(JsonElement arguments, string propertyName) =>
        GetOptionalString(arguments, propertyName)
        ?? throw new ArgumentException($"Tool argument '{propertyName}' must be a string.");

    internal static string? GetOptionalString(JsonElement arguments, string propertyName)
    {
        if (!arguments.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"Tool argument '{propertyName}' must be a string.");
        }

        return property.GetString();
    }

    internal static int? GetOptionalInt(JsonElement arguments, string propertyName)
    {
        if (!arguments.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var value))
        {
            throw new ArgumentException($"Tool argument '{propertyName}' must be an integer.");
        }

        return value;
    }

    internal sealed class PreparedCommandExecution(
        ToolInvocation invocation,
        string executablePath,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string? standardInput,
        Encoding encoding,
        TimeSpan timeout,
        string targetSummary) : IPreparedToolExecution
    {
        private int _disposed;
        public string TargetSummary { get; } = targetSummary;

        public async Task<ToolResult> ExecuteAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            // 调用方的取消令牌与本次超时共同约束同一次执行；超时后由进程运行器结束整棵进程树。
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutSource.CancelAfter(timeout);
            try
            {
                var output = await BuiltinProcessRunner.RunAsync(
                    executablePath,
                    arguments,
                    workingDirectory,
                    environment,
                    standardInput,
                    encoding,
                    timeoutSource.Token).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var json = ToolJson.Write(writer =>
                {
                    WriteOutput(writer, output);
                });
                return output.TimedOut
                    ? new ToolResult(invocation.CallId, invocation.ToolId, false, OutputJson: json, Error: "Command timed out.")
                    : new ToolResult(invocation.CallId, invocation.ToolId, true, json);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return TimedOutResult();
            }
            catch (Exception ex) when (ex is IOException
                or InvalidOperationException
                or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception)
            {
                return new ToolResult(invocation.CallId, invocation.ToolId, false, Error: ex.Message);
            }
        }

        private void WriteOutput(Utf8JsonWriter writer, BuiltinProcessRunner.ProcessOutput output)
        {
            writer.WriteStartObject();
            writer.WriteNumber("exitCode", output.ExitCode);
            writer.WriteString("stdout", output.StandardOutput);
            writer.WriteString("stderr", output.StandardError);
            writer.WriteBoolean("stdoutTruncated", output.StandardOutputTruncated);
            writer.WriteBoolean("stderrTruncated", output.StandardErrorTruncated);
            writer.WriteString("shell", Path.GetFileName(executablePath));
            writer.WriteEndObject();
        }

        private ToolResult TimedOutResult()
        {
            var json = ToolJson.Write(writer =>
            {
                WriteOutput(writer, new BuiltinProcessRunner.ProcessOutput(
                    -1, string.Empty, string.Empty, false, false, TimedOut: true));
            });
            return new ToolResult(invocation.CallId, invocation.ToolId, false, OutputJson: json, Error: "Command timed out.");
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }
}
